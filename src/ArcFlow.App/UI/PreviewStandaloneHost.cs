using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Flow;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Preview;
using ArcFlow.Core.Util;

namespace ArcFlow.Settings
{
    // One serial consumer owns all I/O, the tree and the password session.
    // Switching archives retires the queue AND any replies already on Dispatcher.
    internal sealed class PreviewStandaloneHost : IDisposable
    {
        private sealed class PendingPasswordTarget
        {
            internal PreviewItem Node;
            internal bool Carrier;
            internal string Scope = "inner";
        }

        private readonly List<string> archives;
        private readonly ConfigSnapshot config;
        private readonly int codePage;
        private readonly Action<string[]> receive;
        private readonly Action<Action> post;
        private readonly Action<ProcessStartInfo> launch;
        private readonly Func<VaultUnlockRequest, VaultCredential> vaultUnlock;
        private readonly object gate = new object();
        private readonly Queue<string[]> requests = new Queue<string[]>();
        private readonly List<PendingPasswordTarget> pendingTargets = new List<PendingPasswordTarget>();
        private volatile int generation;
        private volatile bool closed;
        private volatile bool hasPendingTargets;
        private int currentIndex, active;
        private volatile PreviewEngine engine;
        private PreviewProjector projector;
        private PreviewProjectionResult plan;
        private PreviewTree tree;
        private PreviewFlowTrace flowTrace;
        private readonly Dictionary<string, int> skipped = new Dictionary<string, int>();
        private readonly List<ProbeSkipDetail> examples = new List<ProbeSkipDetail>();
        private string lastExpandPasswordNotice = "";

        internal PreviewStandaloneHost(IEnumerable<string> archives, ConfigSnapshot config, int codePage,
            Action<Action> post, Action<string[]> receive,
            Action<ProcessStartInfo> launch = null,
            Func<VaultUnlockRequest, VaultCredential> vaultUnlock = null)
        {
            this.archives = archives.ToList();
            this.config = config;
            this.codePage = codePage;
            this.post = post;
            this.launch = launch ?? LaunchTask;
            this.receive = receive;
            this.vaultUnlock = vaultUnlock;
            // Keep the worker alive through WPF shutdown for owned staging cleanup.
            new Thread(Work) { Name = "ArcFlow preview", IsBackground = false }.Start();
        }

        public void Dispose()
        {
            lock (gate)
            {
                closed = true;
                requests.Clear();
                Monitor.Pulse(gate);
            }
        }

        public void SelectArchive(int index)
        {
            HandleUiMessage(new[] { "select", index.ToString() });
        }

        public void HandleUiMessage(string[] data)
        {
            if (data == null || data.Length == 0) return;
            lock (gate)
            {
                if (closed) return;
                if (data[0] == "pause-password" || data[0] == "resume-password")
                {
                    var current = engine;
                    if (current != null) current.PasswordPause.Requested = data[0] == "pause-password";
                    return;
                }
                if (data[0] == "cancel-password")
                {
                    var current = engine;
                    if (current != null) current.CancelPasswords();
                    return;
                }
                if (data[0] == "unlock" && hasPendingTargets)
                {
                    // 外层已解锁，本次输入只针对待展开的内层/内藏压缩包，不清空当前树。
                    requests.Enqueue(new[] { "unlock-target", data.Length > 1 ? data[1] ?? "" : "" });
                    Monitor.Pulse(gate);
                    return;
                }
                if (data[0] == "select" || data[0] == "unlock")
                {
                    int index = currentIndex;
                    if (data[0] == "select" && (data.Length < 2 || !Int32.TryParse(data[1], out index))) return;
                    if (index < 1 || index > archives.Count) return;
                    currentIndex = index;
                    hasPendingTargets = false;
                    generation++;
                    requests.Clear();
                    data = new[] { "load", archives[index - 1], data[0] == "unlock" && data.Length > 1 ? data[1] : "" };
                }
                requests.Enqueue(data);
                Monitor.Pulse(gate);
            }
        }

        private bool Cancelled() { return closed || active != generation; }

        private void Emit(params string[] fields)
        {
            int version = active;
            if (Cancelled()) return;
            try { post(() => { if (!closed && generation == version) receive(fields); }); }
            catch (InvalidOperationException) { } // Dispatcher shutting down
        }

        private void Retire()
        {
            pendingTargets.Clear();
            hasPendingTargets = false;
            tree = null;
            skipped.Clear();
            examples.Clear();
            plan = null;
            projector = null;
            if (engine != null) engine.Dispose();
            engine = null;
        }

        private void Work()
        {
            try
            {
                while (true)
                {
                    string[] data;
                    lock (gate)
                    {
                        while (!closed && requests.Count == 0) Monitor.Wait(gate);
                        if (closed) return;
                        active = generation;
                        data = requests.Dequeue();
                    }
                    try
                    {
                        if (data[0] == "load" || data[0] == "cancel")
                        {
                            Retire();
                            if (data[0] == "cancel") Locked(Localization.T("已取消密码尝试。"), false, true);
                            else Load(data[1], data[2]);
                            data[2] = "";
                        }
                        else if (engine != null && data[0] == "extract") StartExtraction();
                        else if (data[0] == "unlock-target")
                        {
                            if (engine != null && tree != null) UnlockPendingTarget(data.Length > 1 ? data[1] ?? "" : "");
                        }
                        else if (data[0] == "password-prompt-cancelled")
                        {
                            if (!Cancelled()) Emit("password", "0", "1", "0",
                                Localization.T("已跳过密码，保持只读预览。可点「输入密码」重试。"));
                        }
                        else if (tree != null || data[0] == "ask-password") Dispatch(data);
                    }
                    catch (OperationCanceledException)
                    {
                        if (flowTrace != null) flowTrace.Fail("已取消");
                        if (!Cancelled()) Emit("status", Localization.T("已取消。"));
                    }
                    catch (Exception ex)
                    {
                        var message = ex is IOException || ex is InvalidOperationException ? ex.Message : "预览操作失败，请检查压缩包、引擎和目标目录。";
                        if (data[0] == "load")
                        {
                            if (flowTrace != null) flowTrace.Fail(message);
                            Retire();
                            Emit("state", Localization.T("无法读取压缩包目录"), Localization.T(message), "", "0", "0", "0");
                            Emit("tree", "", Localization.T(message));
                            Emit("password", "0", "0", "0", "");
                        }
                        else
                        {
                            if (flowTrace != null) flowTrace.Fail(message);
                            Emit("error", Localization.T(message));
                        }
                    }
                }
            }
            finally
            {
                Retire();
                if (flowTrace != null) flowTrace.Close();
            }
        }

        private void Locked(string passwordHint, bool wrongPassword, bool canInput)
        {
            var summary = Localization.T("已加密 · 目录需要密码");
            var detail = Localization.T(wrongPassword
                ? "密码未能打开目录，请检查密码后重试。"
                : "将自动尝试密码库，命中后查看文件数、大小和结构。");
            var hint = Localization.T("此处输入的密码仅用于预览。");
            Emit("state", summary, detail, hint, "0", "1", "0");
            Emit("tree", "", Localization.T("需要密码才能查看目录"));
            Emit("embedded", "0", "");
            Emit("password", "0", canInput ? "1" : "0", "0", passwordHint ?? "");
        }

        private static string ScopeText(string scope)
        {
            return Localization.T(scope == "embedded" ? "内藏压缩包" : scope == "inner" ? "内层压缩包" : "外层压缩包");
        }

        private static string SourceNote(string source)
        {
            var text = Localization.T(source == "library" ? "密码来自密码库" : "密码由你输入");
            return text + (Localization.IsEnglish ? ". " : "。");
        }

        private static bool IsPasswordFailure(PreviewPasswordReport report)
        {
            if (report == null) return false;
            return report.Outcome == "missed" || report.Outcome == "none"
                || report.Outcome == "timeout" || report.Outcome == "cancelled";
        }

        private static string PasswordNotice(PreviewPasswordReport report, bool wrongManual, string scope)
        {
            if (wrongManual) return Localization.T("密码不正确，请重试；取消可继续只读预览。");
            if (report == null) return Localization.T("密码库没有可用密码（未解锁、为空或读取失败），请手动输入或取消。");
            if (report.Outcome == "cancelled") return Localization.T("已取消密码库尝试，继续只读预览。");
            if (report.Outcome == "timeout")
                return Localization.Format("密码库校验超时（已试 {1} 条），请手动输入或取消。", report.Tried);
            if (report.Outcome == "matched") return "";
            if (report.Tried > 0)
            {
                if (scope == "outer")
                    return Localization.Format("密码库未命中（已试 {1} 条），请手动输入或取消。", report.Tried);
                if (scope == "inner")
                    return Localization.Format("密码库没有解开内层压缩包（已试 {1} 条）。请输入这个压缩包的密码；取消可继续只读预览。", report.Tried);
                return Localization.Format("密码库没有解开内藏压缩包（已试 {1} 条）。请输入这个压缩包的密码；取消可继续只读预览。", report.Tried);
            }
            if (report.Issue == "disabled")
                return Localization.T("密码探测已关闭。请输入这个压缩包的密码；取消可继续只读预览。");
            if (report.Issue == "locked" || report.Issue == "unreadable")
                return Localization.T("密码库没有可用密码（未解锁、为空或读取失败），请手动输入或取消。");
            if (scope != "outer") return Localization.T("没有可用密码解开内层压缩包");
            return Localization.T("密码库没有可用密码（未解锁、为空或读取失败），请手动输入或取消。");
        }

        private void OnPasswordEvent(PreviewPasswordEvent value)
        {
            if (value == null) return;
            switch (value.Kind)
            {
                case "unlocking":
                    if (value.Scope == "outer")
                        Emit("password", "1", "0", "0", Localization.T("正在读取密码库（若开启保护会先请求解锁）…"));
                    break;
                case "trying":
                {
                    string text;
                    if (value.Scope == "outer")
                        text = Localization.Format("正在尝试密码库（第 {1}/{2} 条）", value.Index, value.Total);
                    else if (value.Scope == "inner")
                        text = Localization.Format("正在尝试用内层压缩包密码（第 {1}/{2} 条）…", value.Index, value.Total);
                    else
                        text = Localization.Format("正在尝试用密码（第 {1}/{2} 条）…", value.Index, value.Total);
                    if (value.Scope == "outer")
                        Emit("password", "1", "0", "0", text, value.Index.ToString(), value.Total.ToString());
                    else
                        Emit("status", text);
                    break;
                }
                case "matched":
                    if (!string.IsNullOrEmpty(value.Password))
                        Emit("found-password", value.Password, value.Source ?? "", value.Scope ?? "");
                    break;
            }
        }

        private void Load(string path, string password)
        {
            if (config == null) throw new InvalidOperationException("无法读取预览配置。");
            pendingTargets.Clear();
            hasPendingTargets = false;
            lastExpandPasswordNotice = "";
            Emit("found-password", "", "", "");
            flowTrace = new PreviewFlowTrace(config, path);
            var options = new PreviewProjectionOptions(config);
            projector = new PreviewProjector(options);
            engine = new PreviewEngine(config, password, codePage, Cancelled, Path.GetTempPath(), null, options);
            engine.VaultUnlock = vaultUnlock ?? (Func<VaultUnlockRequest, VaultCredential>)PromptVaultUnlock;
            engine.PasswordEvent = OnPasswordEvent;
            engine.PasswordPauseChanged = paused => Emit("password-paused", paused ? "1" : "0");
            engine.Workspace.Reap(DateTime.UtcNow);
            Emit("password", "1", "0", "0", Localization.T("正在读取目录，可取消自动尝试。"));
            var listing = engine.Load(path, false, password == "", "outer", password == "" ? null : password);
            var report = engine.LastPassword ?? new PreviewPasswordReport();
            if (listing == null)
            {
                flowTrace.Fail(password == "" ? "此压缩包已加密，需要密码" : "密码不正确，或压缩包已损坏");
                Retire();
                Locked(PasswordNotice(report, password != "", "outer"), password != "", true);
                return;
            }
            engine.PasswordPause.Requested = false;
            flowTrace.Loaded(listing.Encrypted);
            Emit("password", "0", "0", "0", "");

            PreviewListingStats stats;
            try { stats = projector.Summarize(listing); }
            catch
            {
                stats = new PreviewListingStats
                {
                    Files = listing.Files, Bytes = listing.Bytes,
                    TopItems = listing.Folders + listing.Files, TopFolders = listing.Folders, TopFiles = listing.Files
                };
            }
            var encrypted = listing.Encrypted || password != "";
            var outerVerified = engine.VerifiedPassword(engine.Archive);
            var outerLocked = listing.Encrypted && outerVerified == "";
            var size = SizeText(stats.Bytes, stats.Unknown);
            var encryptedText = Localization.T(encrypted ? "已加密" : listing.Incomplete ? "加密状态未知" : "未加密");
            var summary = Localization.Format("{1} 个文件    ·    解压后 {2}    ·    {3}",
                stats.Files, size, encryptedText);
            var detail = Localization.Format("包内顶层 {1} 项（{2} 个文件夹、{3} 个文件）",
                stats.TopItems, stats.TopFolders, stats.TopFiles);
            var hint = Localization.T("预计结构按当前解压设置计算；嵌套包会在后台逐步展开，改名规则已应用。");
            var canView = true;
            var placeholder = "";
            var destination = "";

            if (listing.Incomplete)
            {
                hint = Localization.T("压缩包可能不完整。以上统计和目录来自已读取的条目。");
                placeholder = Localization.T("无法预览此结构");
                if (flowTrace != null) flowTrace.ProbeDisabled("压缩包可能不完整");
            }
            else
            {
                try
                {
                    Emit("status", Localization.T("正在应用解压规则…"));
                    plan = projector.BuildRoot(engine.Archive, listing);
                    tree = new PreviewTree(plan, Cancelled);
                    hint = BuildHint(plan, plan.Conditional);
                    placeholder = plan.Items.Count == 0 ? Localization.T("按当前设置预计没有解压产物") : "";
                    destination = plan.TargetPath ?? plan.Destination ?? "";
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    plan = null;
                    tree = null;
                    hint = Localization.Format("无法计算预计解压结构：{1}", ex.Message);
                    placeholder = Localization.T("无法预览此结构");
                    if (flowTrace != null) flowTrace.ProbesCompleted(ex.Message);
                }
            }

            var autoProbe = config.GetBool("previewAutoProbe", true);
            var skipNesting = plan != null && plan.Items.Count == 1 &&
                !config.GetBool(plan.Items[0].Folder ? "nestingMuilt" : "nesting");
            if (plan != null)
            {
                if (autoProbe && !skipNesting)
                {
                    if (outerLocked)
                    {
                        flowTrace.ProbeDisabled("压缩包已加密，需要密码");
                    }
                    else
                    {
                        flowTrace.ProbeStarted();
                        Emit("embedded", "1", Localization.T("正在检查内层压缩包…"));
                        AutoExpand(tree.Root.Children);
                        hasPendingTargets = pendingTargets.Count > 0;
                        var budget = engine.Budget;
                        flowTrace.ProbesCompleted(budget.Attempts == 0 ? "" :
                            "已检查 " + budget.Attempts + " 个候选，展开 " + budget.Expanded + " 个压缩包");
                        hint = BuildHint(plan, plan.Conditional || projector.Conditional);
                    }
                }
                else
                {
                    flowTrace.ProbeDisabled(autoProbe ? "已按当前嵌套设置跳过自动展开" : "自动探测已关闭");
                }
            }

            if (encrypted && outerVerified != "" && report.Outcome == "matched" && !string.IsNullOrEmpty(report.Source))
                hint = SourceNote(report.Source) + hint;
            var canUnlock = outerLocked;
            Emit("state", summary, detail, hint, canView ? "1" : "0",
                canUnlock ? "1" : "0", "1");
            if (listing.Incomplete || plan == null) destination = "";
            Emit("tree", destination, placeholder);

            if (plan != null)
            {
                if (autoProbe && !skipNesting)
                {
                    if (outerLocked)
                    {
                        Emit("embedded", "0", Localization.T("压缩包已加密，输入密码后再展开内层。"));
                    }
                    else
                    {
                        var budget = engine.Budget;
                        var status = budget.Attempts == 0 && skipped.Count == 0
                            ? Localization.T("未发现内藏压缩包")
                            : Localization.Format("已检查 {1} 个候选，展开 {2} 个压缩包。", budget.Attempts, budget.Expanded);
                        Emit("embedded", "0", status + PreviewProbePolicy.SkipStatusSuffix(examples, skipped,
                            null, bytes => SizeText(bytes, false), Localization.IsEnglish));
                    }
                }
                else
                {
                    Emit("embedded", "0", Localization.T(autoProbe
                        ? "已按当前嵌套设置跳过自动展开，本次未扫描内藏压缩包"
                        : "预览后台自动探测已关闭（设置 → 解压设置 → 预览设置）"));
                }
                if (tree != null) Page("0", false);
            }
            else
            {
                Emit("embedded", "0", Localization.T("没有可扫描的预计解压结构，本次未扫描内藏压缩包"));
            }
            if (outerLocked)
            {
                Emit("password", "0", "1", "0", PasswordNotice(report, password != "", "outer"));
            }
            else if (pendingTargets.Count > 0)
            {
                hasPendingTargets = true;
                Emit("password", "0", "1", "0", Localization.T("部分内层或内藏压缩包已加密，输入密码后可预览内层。"));
            }
        }

        private string BuildHint(PreviewProjectionResult result, bool conditional)
        {
            var hint = Localization.T(conditional
                ? "目录为预计结果。需读取文件内容的改名、嵌套解压及同名冲突以实际结果为准。"
                : "预计结构按当前解压设置计算，改名规则已应用。");
            if (result != null && result.Renames != null && result.Renames.Count > 0)
            {
                var parts = new List<string>();
                var count = Math.Min(3, result.Renames.Count);
                for (var i = 0; i < count; i++)
                    parts.Add(result.Renames[i].From + " → " + result.Renames[i].To);
                var text = String.Join(Localization.IsEnglish ? "; " : "；", parts);
                if (result.Renames.Count > 3)
                    text += Localization.Format("；等 {1} 项", result.Renames.Count);
                hint += " " + Localization.Format("已应用改名：{1}", text);
            }
            return hint;
        }

        private VaultCredential PromptVaultUnlock(VaultUnlockRequest request)
        {
            if (Cancelled()) return null;
            VaultCredential result = null;
            var thread = new Thread(() =>
            {
                try
                {
                    var message = Localization.T("解锁后，ArcFlow 会尝试密码库中的记录。取消可跳过密码库。");
                    for (var attempt = 0; attempt < 3 && !Cancelled(); attempt++)
                    {
                        var form = new System.Windows.Forms.Form
                        {
                            Text = Localization.T("ArcFlow - 解锁密码库"), Width = 420, Height = 220,
                            StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen,
                            FormBorderStyle = System.Windows.Forms.FormBorderStyle.FixedDialog,
                            MaximizeBox = false, MinimizeBox = false, TopMost = true
                        };
                        var label = new System.Windows.Forms.Label
                        {
                            Text = message, Left = 16, Top = 16, Width = 372, Height = 44
                        };
                        var input = new System.Windows.Forms.TextBox
                        {
                            Left = 16, Top = 62, Width = 372, UseSystemPasswordChar = true, MaxLength = 256
                        };
                        var ok = new System.Windows.Forms.Button { Text = Localization.T("解锁"), Left = 230, Top = 112, Width = 76, DialogResult = System.Windows.Forms.DialogResult.OK };
                        var cancel = new System.Windows.Forms.Button { Text = Localization.T("取消"), Left = 312, Top = 112, Width = 76, DialogResult = System.Windows.Forms.DialogResult.Cancel };
                        form.Controls.Add(label);
                        form.Controls.Add(input);
                        form.Controls.Add(ok);
                        form.Controls.Add(cancel);
                        form.AcceptButton = ok;
                        form.CancelButton = cancel;
                        form.Shown += (s, e) => { input.Focus(); };
                        var accepted = form.ShowDialog() == System.Windows.Forms.DialogResult.OK && input.Text.Length > 0;
                        var typed = input.Text;
                        form.Dispose();
                        if (!accepted) { result = null; return; }
                        try { result = PasswordVault.Unlock(request.Vault, typed); }
                        catch { result = null; }
                        if (result != null) return;
                        message = Localization.T("解锁密码不正确，请重试。取消可跳过密码库。");
                    }
                }
                catch { result = null; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            thread.Join();
            return result;
        }

        private void AutoExpand(IEnumerable<PreviewItem> items)
        {
            foreach (var node in items)
            {
                if (Cancelled()) throw new OperationCanceledException();
                if (node.Type == "folder") { AutoExpand(node.Children); continue; }
                bool carrier = node.Type == "leaf";
                if (carrier && (!config.GetBool("embeddedAuto", true) ||
                    !PreviewProbePolicy.CarrierExt(Path.GetExtension(node.EntryPath).TrimStart('.')))) continue;
                var reason = "limit";
                if (node.Depth >= 8 || !engine.Budget.TryBeginProbe(carrier, node.Size, out reason))
                {
                    int count;
                    skipped.TryGetValue(reason, out count);
                    skipped[reason] = count + 1;
                    if (examples.Count < 4)
                        examples.Add(new ProbeSkipDetail { Name = node.Header, Kind = reason, Size = node.Size });
                    projector.MarkConditional();
                    continue;
                }
                Emit("progress", Localization.Format("正在检查第 {1} 个候选：{2}", engine.Budget.Attempts, node.Header),
                    "", "", "", "activity");
                if (!Expand(node, carrier, true))
                {
                    // Ordinary carrier files with no embedded archive are not a
                    // projected-structure problem; a failed archive node is.
                    if (!carrier) projector.MarkConditional();
                    continue;
                }
                engine.Budget.MarkExpanded();
                AutoExpand(node.Children);
            }
        }

        private void RememberPendingTarget(PreviewItem node, bool carrier, string scope)
        {
            pendingTargets.RemoveAll(t => t.Node == node);
            pendingTargets.Add(new PendingPasswordTarget { Node = node, Carrier = carrier, Scope = scope ?? "inner" });
            hasPendingTargets = pendingTargets.Count > 0;
        }

        private bool Expand(PreviewItem node, bool carrier, bool automatic, string manualPassword = null)
        {
            string stage = null;
            var probeId = 0;
            var frameStatus = "提前停止";
            var activeStep = carrier ? "embedded-expand" : "direct-expand";
            var otherStep = carrier ? "direct-expand" : "embedded-expand";
            var scope = carrier ? "embedded" : "inner";
            try
            {
                if (flowTrace != null)
                {
                    probeId = flowTrace.BeginProbe(node.EntryPath, node.Depth + 1);
                    flowTrace.ProbeStep(probeId, otherStep, "已跳过");
                }
                if (node.Depth >= 8)
                {
                    if (flowTrace != null) flowTrace.ProbeStep(probeId, "depth-guard", "已停止");
                    return false;
                }
                if (flowTrace != null)
                {
                    flowTrace.ProbeStep(probeId, "depth-guard", "完成");
                    flowTrace.ProbeStep(probeId, activeStep, "执行中");
                }
                stage = engine.Stage(node.ArchivePath, new[] { node.EntryPath }, automatic);
                var path = Path.Combine(stage, node.EntryPath);
                if (carrier)
                {
                    var probe = EmbeddedArchive.Probe(path, Cancelled);
                    if (probe.Cancelled) throw new OperationCanceledException();
                    if (probe.Found && probe.Offset > 0)
                    {
                        if (!probe.EndKnown || probe.End <= probe.Offset)
                        {
                            if (flowTrace != null) flowTrace.ProbeStep(probeId, activeStep, "已停止");
                            return false;
                        }
                        var carved = Path.Combine(stage, Guid.NewGuid().ToString("N") + "." + probe.Ext.TrimStart('.'));
                        if (!EmbeddedArchive.Slice(path, probe.Offset, probe.End, carved, Cancelled))
                        {
                            if (flowTrace != null) flowTrace.ProbeStep(probeId, activeStep, "已停止");
                            return false;
                        }
                        path = carved;
                    }
                    else if (ArchiveDetect.MagicFormat(path) == "")
                    {
                        if (flowTrace != null) flowTrace.ProbeStep(probeId, activeStep, "已停止");
                        return false;
                    }
                }
                var listing = engine.Load(path, true, automatic, scope, manualPassword);
                var verified = listing == null ? "" : engine.VerifiedPassword(path);
                if (listing != null && listing.Encrypted && verified == "")
                {
                    // 内层/内藏只读预览仍要求先解开密码后才展开；内容加密但目录可读的
                    // 内层若队列候选全部未命中，与加密头未命中一样停在待输入状态。
                    var pending = engine.LastPassword ?? new PreviewPasswordReport { Scope = scope, Outcome = "missed" };
                    if (pending.Outcome != "cancelled" && pending.Outcome != "timeout") pending.Outcome = "missed";
                    RememberPendingTarget(node, carrier, scope);
                    lastExpandPasswordNotice = PasswordNotice(pending, false, scope);
                    if (flowTrace != null) flowTrace.ProbeStep(probeId, activeStep, "已停止");
                    return false;
                }
                if (listing == null)
                {
                    var report = engine.LastPassword;
                    if (report != null && IsPasswordFailure(report) && report.Outcome != "cancelled")
                        RememberPendingTarget(node, carrier, scope);
                    lastExpandPasswordNotice = PasswordNotice(report, false, scope);
                    if (flowTrace != null) flowTrace.ProbeStep(probeId, activeStep, "已停止");
                    return false;
                }
                var inner = projector.ProjectInner(listing);
                if (inner == null || inner.Count == 0)
                {
                    if (flowTrace != null) flowTrace.ProbeStep(probeId, activeStep, "已停止");
                    return false;
                }
                if (!tree.AttachProjected(node, inner, listing.Archive, Cancelled))
                {
                    if (flowTrace != null) flowTrace.ProbeStep(probeId, activeStep, "已停止");
                    return false;
                }
                if (!string.IsNullOrEmpty(verified)) node.Password = verified;
                pendingTargets.RemoveAll(t => t.Node == node);
                hasPendingTargets = pendingTargets.Count > 0;
                stage = null; // referenced by children until the selection is retired
                if (flowTrace != null) flowTrace.ProbeStep(probeId, activeStep, "完成");
                frameStatus = "完成";
                return true;
            }
            catch (OperationCanceledException)
            {
                if (flowTrace != null) flowTrace.ProbeStep(probeId, activeStep, "已停止");
                throw;
            }
            catch (Exception)
            {
                if (flowTrace != null) flowTrace.ProbeStep(probeId, activeStep, "已停止");
                return false;
            }
            finally
            {
                engine.Workspace.Release(stage);
                if (flowTrace != null && probeId > 0)
                {
                    flowTrace.ProbeStep(probeId, "probe-cleanup", "回溯完成");
                    flowTrace.EndProbe(probeId, frameStatus);
                }
            }
        }

        private static string[] Fields(PreviewItem node)
        {
            return new[] { node.Id, node.Type, node.Header, node.EntryPath, node.ArchivePath, node.Size.ToString(), node.Time, node.Password ?? "" };
        }

        private void UnlockPendingTarget(string password)
        {
            if (engine == null || tree == null || string.IsNullOrEmpty(password)) return;
            var targets = pendingTargets.ToList();
            pendingTargets.Clear();
            hasPendingTargets = false;
            if (targets.Count == 0)
            {
                Emit("password", "0", "1", "0", Localization.T("已跳过密码，保持只读预览。可点「输入密码」重试。"));
                return;
            }
            engine.AddManualPassword(password);
            var anySuccess = false;
            foreach (var target in targets)
            {
                if (Cancelled()) throw new OperationCanceledException();
                if (engine.Budget.Exhausted)
                {
                    RememberPendingTarget(target.Node, target.Carrier, target.Scope);
                    continue;
                }
                if (Expand(target.Node, target.Carrier, false, password))
                {
                    anySuccess = true;
                    Emit(new[] { "update", target.Node.ParentId, target.Node.Id }.Concat(Fields(target.Node)).ToArray());
                }
            }
            if (pendingTargets.Count > 0)
            {
                hasPendingTargets = true;
                Emit("password", "0", "1", "0", PasswordNotice(engine.LastPassword, true, pendingTargets[0].Scope));
                Emit("status", Localization.T("密码不正确，请重试；取消可继续只读预览。"));
                return;
            }
            if (anySuccess)
            {
                Emit("password", "0", "0", "0", "");
                Emit("status", Localization.T("已展开内层压缩包。"));
                return;
            }
            Emit("password", "0", "1", "0", Localization.T("未能展开内层压缩包，请确认密码正确。"));
            Emit("status", Localization.T("未能展开内层压缩包。"));
        }

        private void Page(string id, bool more)
        {
            string parent;
            var items = tree.Page(id, more, config.GetInt("previewPageSize", 250), out parent);
            if (items == null) return;
            var fields = new List<string> { "items", parent, more ? id : "0" };
            foreach (var item in items) fields.AddRange(Fields(item));
            Emit(fields.ToArray());
        }

        // Old 4.16 ActionDestination / display destination: base target directory for
        // extract-file/extract-many/smart extraction; the projected final target path
        // (including the ArchiveOutputFolderName wrapper) for the tree target field.
        private string Destination(bool folder)
        {
            if (plan == null) return "";
            return folder ? (plan.TargetPath ?? plan.Destination ?? "") : (plan.Destination ?? "");
        }

        private static string SizeText(long bytes, bool unknown)
        {
            string text;
            if (bytes >= 1073741824L)
                text = Math.Round(bytes / 1073741824.0, 1).ToString("0.#", CultureInfo.InvariantCulture) + " GB";
            else if (bytes >= 1048576L)
                text = Math.Round(bytes / 1048576.0, 1).ToString("0.#", CultureInfo.InvariantCulture) + " MB";
            else if (bytes >= 1024L)
                text = Math.Round(bytes / 1024.0, 1).ToString("0.#", CultureInfo.InvariantCulture) + " KB";
            else
                text = bytes + (Localization.IsEnglish ? " B" : " 字节");
            return (unknown ? Localization.T("至少 ") : "") + text;
        }

        private static void LaunchTask(ProcessStartInfo start)
        {
            using (var process = Process.Start(start))
                if (process == null) throw new InvalidOperationException(Localization.T("未能启动任务。"));
        }

        private void StartExtraction()
        {
            engine.CheckSource();
            var directory = AppDomain.CurrentDomain.BaseDirectory;
            var page = engine.ExtractionCodePage;
            var arguments = "x " + (page == 0 ? "" : "--code-page=" + page.ToString(CultureInfo.InvariantCulture) + " ")
                + "-- " + PathUtil.QuoteArg(engine.Archive);
            try
            {
                launch(new ProcessStartInfo(Path.Combine(directory, "ArcFlow.exe"), arguments)
                    { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true });
                Emit("close");
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                Emit("error", Localization.T("无法启动智能解压。") + "\n" + ex.Message);
            }
        }

        private void Dispatch(string[] data)
        {
            switch (data[0])
            {
                case "more": case "expand":
                    Page(data[1], data[0] == "more");
                    break;
                case "expand-node":
                    var node = tree.Find(data[1]);
                    engine.CheckSource();
                    if (node != null && engine.Budget.ExceedsSize(node.Size))
                    {
                        Emit("status", Localization.T("内层压缩包超过预览解出上限，未展开。"));
                        break;
                    }
                    if (flowTrace != null) flowTrace.ResumeForManualProbe();
                    if (node != null)
                    {
                        pendingTargets.RemoveAll(t => t.Node == node);
                        hasPendingTargets = pendingTargets.Count > 0;
                    }
                    lastExpandPasswordNotice = "";
                    var expanded = node != null && node.Type == "archive" && Expand(node, false, false);
                    if (flowTrace != null)
                        flowTrace.EndManualProbe(expanded ? "已展开内层压缩包: " + node.EntryPath : "未能展开内层压缩包。");
                    if (!expanded)
                    {
                        projector.MarkConditional();
                        var report = engine.LastPassword;
                        if (report != null && report.Outcome == "cancelled")
                        {
                            Emit("password", "0", "1", "0", Localization.T("已取消密码库尝试，继续只读预览。"));
                        }
                        else if (node != null && pendingTargets.Any(t => t.Node == node))
                        {
                            Emit("password", "0", "1", "0", lastExpandPasswordNotice);
                            Emit("prompt-password", Localization.T("内层压缩包已加密，需要密码。请输入这个压缩包的密码；取消可继续只读预览。"));
                        }
                        Emit("status", Localization.T("未能展开内层压缩包。"));
                        break;
                    }
                    Emit(new[] { "update", node.ParentId, node.Id }.Concat(Fields(node)).ToArray());
                    Emit("status", Localization.T("已展开内层压缩包。"));
                    break;
                case "open-file":
                    engine.CheckSource();
                    string stage = null;
                    try
                    {
                        stage = engine.Stage(data[3], new[] { data[1] }, false);
                        engine.CheckSource();
                        var path = engine.Workspace.HandOff(Path.Combine(stage, data[1]), file =>
                        {
                            if (Cancelled()) throw new OperationCanceledException();
                            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
                        });
                        Emit("status", Localization.T("已打开：") + path);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        Emit("error", Localization.T("打开文件失败。") + "\n" +
                            (ex is IOException || ex is InvalidOperationException ? ex.Message : ""));
                    }
                    finally { if (stage != null) engine.Workspace.Release(stage); }
                    break;
                case "extract-file": case "extract-many":
                    ExtractSelected(data);
                    break;
                    case "ask-password":
                        Emit("prompt-password", Localization.T(pendingTargets.Count > 0
                            ? "内层压缩包已加密，需要密码。请输入这个压缩包的密码；取消可继续只读预览。"
                            : "请输入压缩包密码以查看目录。"));
                        break;
            }
        }

        private static string Outputs(List<string> paths)
        {
            return paths.Count == 0 ? "" : "\n" + Localization.T("已提交：") + "\n" + String.Join("\n", paths);
        }

        private void ExtractSelected(string[] data)
        {
            bool single = data[0] == "extract-file";
            var displayName = single && data.Length > 2 ? (data[2] ?? "") : "";
            var files = new List<KeyValuePair<string, string>>();
            if (single) files.Add(new KeyValuePair<string, string>(data[3], data[1]));
            else
            {
                int count;
                if (!Int32.TryParse(data[1], out count) || count < 1 || count != (data.Length - 2) / 2)
                    throw new InvalidOperationException("选择无效。");
                for (int i = 2; i < data.Length; i += 2)
                    files.Add(new KeyValuePair<string, string>(data[i + 1], data[i]));
            }
            var paths = new List<string>();
            try
            {
                var destination = Destination(false);
                foreach (var group in files.GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
                {
                    var selected = group.Select(p => p.Value).ToList();
                    var result = engine.Commit(group.Key, selected, destination, single, single ? displayName : null);
                    paths.AddRange(result.Outputs);
                    if (!result.Success)
                        throw new IOException(result.Errors.Count > 0 ? result.Errors[0].Message : "未能提交全部选中项。");
                }
                if (single)
                    Emit("status", Localization.T("已解压此文件：") + (paths.Count > 0 ? paths[0] : ""));
                else
                    Emit("status", Localization.Format("已解压 {1} 个文件到 {2}", files.Count, destination));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Emit("error", Localization.T(single ? "解压此文件失败。" : "批量解压失败。") + "\n" +
                    (ex is IOException || ex is InvalidOperationException ? ex.Message : "") + Outputs(paths));
            }
        }
    }
}
