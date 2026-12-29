using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Flow;
using ArcFlow.Core.Preview;

namespace ArcFlow.Settings
{
    // One serial consumer owns all I/O, the tree and the password session.
    // Switching archives retires the queue AND any replies already on Dispatcher.
    internal sealed class PreviewStandaloneHost : IDisposable
    {
        private readonly List<string> archives;
        private readonly ConfigSnapshot config;
        private readonly int codePage;
        private readonly Action<string[]> receive;
        private readonly Action<Action> post;
        private readonly object gate = new object();
        private readonly Queue<string[]> requests = new Queue<string[]>();
        private volatile int generation;
        private volatile bool closed;
        private int currentIndex, active;
        private PreviewEngine engine;
        private PreviewTree tree;
        private PreviewFlowTrace flowTrace;

        internal PreviewStandaloneHost(IEnumerable<string> archives, ConfigSnapshot config, int codePage,
            Action<Action> post, Action<string[]> receive)
        {
            this.archives = archives.ToList();
            this.config = config;
            this.codePage = codePage;
            this.post = post;
            this.receive = receive;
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
                if (data[0] == "select" || data[0] == "unlock" || data[0] == "cancel-password")
                {
                    int index = currentIndex;
                    if (data[0] == "select" && (data.Length < 2 || !Int32.TryParse(data[1], out index))) return;
                    if (index < 1 || index > archives.Count) return;
                    currentIndex = index;
                    generation++;
                    requests.Clear();
                    data = new[] { data[0] == "cancel-password" ? "cancel" : "load", archives[index - 1],
                        data[0] == "unlock" && data.Length > 1 ? data[1] : "" };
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
            tree = null;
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
                            if (data[0] == "cancel") Locked("已取消密码尝试。");
                            else Load(data[1], data[2]);
                            data[2] = "";
                        }
                        else if (tree != null) Dispatch(data);
                    }
                    catch (OperationCanceledException)
                    {
                        if (flowTrace != null) flowTrace.Fail("已取消");
                        if (!Cancelled()) Emit("status", "已取消。");
                    }
                    catch (Exception ex)
                    {
                        var message = ex is IOException || ex is InvalidOperationException ? ex.Message : "预览操作失败，请检查压缩包、引擎和目标目录。";
                        if (data[0] == "load")
                        {
                            if (flowTrace != null) flowTrace.Fail(message);
                            Retire();
                            Emit("state", "无法读取压缩包目录", message, "", "0", "0", "0");
                            Emit("tree", "", message);
                            Emit("password", "0", "0", "0", "");
                        }
                        else
                        {
                            if (flowTrace != null) flowTrace.Fail(message);
                            Emit("error", message);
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

        private void Locked(string hint)
        {
            Emit("state", "压缩包已加密", "需要密码才能查看目录", "", "0", "1", "0");
            Emit("tree", "", "压缩包已加密，需要密码");
            Emit("embedded", "0", "");
            Emit("password", "0", "0", "0", hint);
        }

        private void Load(string path, string password)
        {
            if (config == null) throw new InvalidOperationException("无法读取预览配置。");
            flowTrace = new PreviewFlowTrace(config, path);
            engine = new PreviewEngine(config, password, codePage, Cancelled, Path.GetTempPath());
            engine.Workspace.Reap(DateTime.UtcNow);
            Emit("password", "1", "0", "0", "正在读取目录，可取消自动尝试。");
            var listing = engine.Load(path, false, false);
            if (listing == null)
            {
                flowTrace.Fail(password == "" ? "此压缩包已加密，需要密码" : "密码不正确，或压缩包已损坏");
                Retire();
                Locked(password == "" ? "此压缩包已加密，请点击「输入密码预览」。" : "密码不正确，或压缩包已损坏。");
                return;
            }
            tree = new PreviewTree(listing, Cancelled);
            flowTrace.Loaded(listing.Encrypted);
            Emit("password", "0", "0", "0", "");
            if (config.GetBool("previewAutoProbe", true))
            {
                flowTrace.ProbeStarted();
                Emit("embedded", "1", "正在检查内层压缩包…");
                AutoExpand(tree.Root.Children);
                var budget = engine.Budget;
                flowTrace.ProbesCompleted(budget.Attempts == 0 ? "" :
                    "已检查 " + budget.Attempts + " 个候选，展开 " + budget.Expanded + " 个压缩包");
            }
            else
            {
                flowTrace.ProbeDisabled("自动探测已关闭");
            }
            var destination = Destination(true);
            Emit("state", "共 " + listing.Files + " 个文件 / " + listing.Folders + " 个文件夹（" + FormatSize(listing.Bytes) + "）",
                destination, listing.Incomplete ? "压缩包不完整，目录可能缺项。" : "", "1", listing.Encrypted ? "1" : "0", "1");
            Emit("tree", destination, "");
            var embeddedBudget = engine.Budget;
            Emit("embedded", "0", embeddedBudget.Attempts == 0 ? "" :
                "已检查 " + embeddedBudget.Attempts + " 个候选，展开 " + embeddedBudget.Expanded + " 个压缩包。");
            Page("0", false);
        }

        private void AutoExpand(IEnumerable<PreviewItem> items)
        {
            foreach (var node in items)
            {
                if (Cancelled()) throw new OperationCanceledException();
                if (engine.Budget.Exhausted) return;
                if (node.Type == "folder") { AutoExpand(node.Children); continue; }
                if (node.Depth >= 8) continue;
                bool carrier = node.Type == "leaf";
                if (carrier && (!config.GetBool("embeddedAuto", true) ||
                    !PreviewProbePolicy.CarrierExt(Path.GetExtension(node.EntryPath).TrimStart('.')))) continue;
                if (!engine.Budget.TryBeginProbe(carrier, node.Size)) continue;
                if (!Expand(node, carrier, true)) continue;
                engine.Budget.MarkExpanded();
                AutoExpand(node.Children);
            }
        }

        private bool Expand(PreviewItem node, bool carrier, bool automatic)
        {
            string stage = null;
            var probeId = 0;
            var frameStatus = "提前停止";
            var activeStep = carrier ? "embedded-expand" : "direct-expand";
            var otherStep = carrier ? "direct-expand" : "embedded-expand";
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
                var listing = engine.Load(path, true, automatic);
                if (listing == null)
                {
                    if (flowTrace != null) flowTrace.ProbeStep(probeId, activeStep, "已停止");
                    return false;
                }
                tree.Attach(node, listing, Cancelled);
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
            return new[] { node.Id, node.Type, node.Header, node.EntryPath, node.ArchivePath, node.Size.ToString(), node.Time, "" };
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

        private string Destination(bool folder)
        {
            var target = config.ResolvePath("targetDir");
            if (String.IsNullOrEmpty(target) || !Directory.Exists(target)) target = Path.GetDirectoryName(engine.Archive);
            return folder && config.GetBool("extractToSameNameFolder", false)
                ? Path.Combine(target, Path.GetFileNameWithoutExtension(engine.Archive)) : target;
        }

        private static string FormatSize(long bytes)
        {
            double value = bytes;
            foreach (var unit in new[] { "字节", "KB", "MB", "GB", "TB" })
            {
                if (value < 1024 || unit == "TB") return value.ToString("0.##") + " " + unit;
                value /= 1024;
            }
            return bytes.ToString();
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
                    if (flowTrace != null) flowTrace.ResumeForManualProbe();
                    var expanded = node != null && node.Type == "archive" && Expand(node, false, false);
                    if (flowTrace != null)
                        flowTrace.EndManualProbe(expanded ? "已展开内层压缩包: " + node.EntryPath : "未能展开内层压缩包。");
                    if (!expanded)
                    {
                        Emit("status", "未能展开内层压缩包。");
                        break;
                    }
                    Emit(new[] { "update", node.ParentId, node.Id }.Concat(Fields(node)).ToArray());
                    Emit("status", "已展开内层压缩包。");
                    break;
                case "extract":
                    var result = engine.Smart(Destination(false));
                    if (result.Success) Emit("close");
                    else Emit("error", "智能解压未完成，请检查密码、分卷和目标目录。" + Outputs(result.Outputs));
                    break;
                case "open-file":
                    engine.CheckSource();
                    var stage = engine.Stage(data[3], new[] { data[1] }, false);
                    try
                    {
                        engine.CheckSource();
                        var path = engine.Workspace.HandOff(Path.Combine(stage, data[1]), file =>
                        {
                            if (Cancelled()) throw new OperationCanceledException();
                            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
                        });
                        Emit("status", "已打开：" + path);
                    }
                    finally { engine.Workspace.Release(stage); }
                    break;
                case "extract-file": case "extract-many":
                    ExtractSelected(data);
                    break;
                case "ask-password":
                    Emit("status", "请点击「输入密码预览」输入密码。");
                    break;
            }
        }

        private static string Outputs(List<string> paths)
        {
            return paths.Count == 0 ? "" : "\n已提交：\n" + String.Join("\n", paths);
        }

        private void ExtractSelected(string[] data)
        {
            bool single = data[0] == "extract-file";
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
                var destination = Destination(true);
                foreach (var group in files.GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
                {
                    var selected = group.Select(p => p.Value).ToList();
                    var result = engine.Commit(group.Key, selected, destination, single);
                    paths.AddRange(result.Outputs);
                    if (!result.Success) throw new IOException("未能提交全部选中项。");
                }
                Emit("status", "已解压 " + files.Count + " 个文件：" + String.Join("；", paths));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Emit("error", "解压未完成。" + (ex is IOException || ex is InvalidOperationException ? ex.Message : "") + Outputs(paths));
            }
        }
    }
}
