using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Flow;

namespace ArcFlow.Core.Watch
{
    public sealed class WatchScanResult
    {
        public List<string> Prompted = new List<string>();
        public List<string> Cancelled = new List<string>();
        public List<string> Processed = new List<string>();
        public List<string> Failed = new List<string>();
        public List<string> Pending = new List<string>();
        public List<string> Recovered = new List<string>();
        public List<ExtractionResult> Results = new List<ExtractionResult>();
    }

    public sealed class WatchNotification
    {
        public string Kind = "";
        public string Source = "";
        public string Message = "";
        public string Chain = "";
        public string OutputPath = "";
        public bool Success;
        public bool Silent;
        public bool Notify;
    }

    public sealed partial class WatchServiceCore
    {
        private sealed class SeenInfo
        {
            public string Sig;
            public DateTime Since;
        }

        public volatile ConfigSnapshot Config;
        public readonly WatchStateStore Store;
        public readonly WatchFlowTrace FlowTrace;
        public readonly List<string> WatchDirs;
        public string SevenZipExe;
        public long AppliedVersion { get { return Interlocked.Read(ref version); } }
        public event Action<WatchNotification> Notification;
        private long version;
        private ConfigSnapshot applied;
        private readonly string initialEngine;
        private readonly Func<ExtractionRequest, ExtractionResult> extract;
        private readonly Dictionary<string, SeenInfo> seen = new Dictionary<string, SeenInfo>(StringComparer.Ordinal);
        private List<string> extensions;
        private PendingVolumesStore pending;
        private bool pendingChanged;
        private WatchStateFile unsaved;
        internal Func<bool> StopRequested = () => false;
        internal Func<bool> Paused = () => false;
        internal bool RefreshNeeded { get; private set; }
        internal bool Enabled { get { return Config.GetBool("watchEnabled", false); } }
        private bool Interrupted { get { return StopRequested() || Paused() || RefreshNeeded; } }

        public WatchServiceCore(ConfigSnapshot config, string dataDir, string sevenZipExe)
            : this(config, dataDir, sevenZipExe, ExtractionService.Extract) { }

        public WatchServiceCore(ConfigSnapshot config, string dataDir, string sevenZipExe,
            Func<ExtractionRequest, ExtractionResult> extract, Func<string, string[]> listFiles = null)
        {
            if (config == null) throw new ArgumentNullException("config");
            if (extract == null) throw new ArgumentNullException("extract");
            this.extract = extract;
            this.listFiles = listFiles ?? new Func<string, string[]>(Directory.GetFiles);
            initialEngine = sevenZipExe;
            WatchDirs = new List<string>();
            Store = new WatchStateStore(dataDir, WatchDirs);
            FlowTrace = new WatchFlowTrace(Store.DataDir);
            Apply(config);
        }

        private void Apply(ConfigSnapshot snapshot)
        {
            var dirs = WatchStateStore.WatchDirsFromConfig(snapshot);
            var zipDir = snapshot.ResolvePath("zipDir");
            SevenZipExe = string.IsNullOrEmpty(zipDir) ? initialEngine : Path.Combine(zipDir, "7z.exe");
            extensions = snapshot.GetList("ext");
            WatchDirs.Clear();
            WatchDirs.AddRange(dirs);
            Store.WatchDirs.Clear();
            Store.WatchDirs.AddRange(dirs);
            due.Clear();
            seen.Clear();
            applied = snapshot;
            Config = snapshot;
            Interlocked.Increment(ref version);
        }

        private ConfigSnapshot ReadConfig()
        {
            var current = Config;
            if (string.IsNullOrEmpty(current.ConfigPath)) return current;
            var text = IniDocument.Load(current.ConfigPath).ToText();
            if (string.IsNullOrWhiteSpace(text)) throw new IOException("监视配置不可用，拒绝按旧策略继续");
            if (current.ToText() == text) return current;
            return new ConfigSnapshot(current.ConfigPath, current.AppDir, text);
        }

        internal void RefreshConfig()
        {
            var next = ReadConfig();
            if (next != applied) Apply(next);
            RefreshNeeded = false;
        }

        // 取消与回收授权均复查磁盘快照。读取失败也必须撤销旧授权。
        private bool StillCurrent()
        {
            if (StopRequested() || RefreshNeeded) return false;
            try { if (ReadConfig() == applied) return !StopRequested(); }
            catch (Exception ex) { Store.Log(ex.Message); }
            RefreshNeeded = true;
            return false;
        }

        private void EnsurePending()
        {
            if (pending == null) pending = WatchVolumes.Load(Store);
        }

        private void RecordPending(VolumeSet vol, string selected, DateTime now, string reason)
        {
            EnsurePending();
            var first = vol.First;
            var entry = pending.Entries.FirstOrDefault(e => string.Equals(WatchStateStore.PathKey(e.First), WatchStateStore.PathKey(first), StringComparison.OrdinalIgnoreCase));
            var timeText = now.ToString("yyyy-MM-dd HH:mm:ss");
            if (entry != null && entry.Reason == reason && entry.Members.SequenceEqual(vol.Volumes, StringComparer.OrdinalIgnoreCase)) return;
            if (entry == null)
            {
                entry = new PendingVolumeEntry
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Dir = Path.GetDirectoryName(first) ?? "",
                    BaseName = Path.GetFileNameWithoutExtension(first),
                    Format = "", Kind = vol.Kind, First = first,
                    Created = timeText, Updated = timeText,
                    Reason = reason
                };
                pending.Entries.Add(entry);
            }
            entry.Updated = timeText;
            entry.Reason = reason;
            entry.Members = new List<string>(vol.Volumes);
            var sources = new List<string>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            WatchVolumes.PathListAdd(sources, seenPaths, selected);
            entry.Sources = sources;
            entry.Seed = entry.Members.Count > 0 ? entry.Members[0] : entry.First;
            pendingChanged = true;
        }

        private void CompletePending(string first)
        {
            EnsurePending();
            var changed = false;
            for (var i = pending.Entries.Count - 1; i >= 0; i--)
            {
                var entry = pending.Entries[i];
                if (string.Equals(WatchStateStore.PathKey(entry.First), WatchStateStore.PathKey(first), StringComparison.OrdinalIgnoreCase))
                {
                    pending.Entries.RemoveAt(i);
                    changed = true;
                }
            }
            if (changed) pendingChanged = true;
        }

        public WatchScanResult ScanOnce(DateTime now)
        {
            RefreshConfig();
            return Scan(now, null);
        }

        internal WatchScanResult Scan(DateTime now, IEnumerable<string> changed)
        {
            var result = new WatchScanResult();
            if (!Enabled || Interrupted) return result;
            scanErrorHits.Clear();
            FlowTrace.EnsureStarted(Config);
            FlowTrace.SetStep("watch-notify-flush", "执行中");
            FlowTrace.SetStep("watch-prune", "执行中");
            FlowTrace.SetStep("watch-scan", "执行中");
            FlowTrace.SetMeta("扫描监视目录");
            FlowTrace.SetStep("watch-pending-volumes", "已跳过");
            FlowTrace.SetStep("watch-stable", "已跳过");
            FlowTrace.SetStep("watch-prompt", "已跳过");
            FlowTrace.SetStep("watch-dispatch", "已跳过");
            FlowTrace.SetStep("watch-after", "已跳过");
            if (Store.EnsureDir() == "")
            {
                FlowTrace.SetStep("watch-scan", "已停止");
                throw new IOException("监视数据目录不可用");
            }
            if (unsaved != null) Flush();
            var state = Store.LoadWatchState();
            EnsurePending();
            if (changed == null && Store.PruneWatchState(state) != 0) unsaved = state;
            FlowTrace.SetStep("watch-prune", "完成");
            FlowTrace.SetStep("watch-recover", "执行中");
            try { Discover(state, result, now, changed); }
            finally
            {
                try
                {
                    FlowTrace.SetStep("watch-notify-flush", "完成");
                    FlowTrace.SetStep("watch-scan", "完成");
                    FlowTrace.SetStep("watch-recover", result.Recovered.Count > 0 ? "完成" : "已跳过");
                    FlowTrace.SetStep("watch-cycle-cleanup", "回溯中");
                    if (pendingChanged)
                    {
                        WatchVolumes.Save(Store, pending);
                        pendingChanged = false;
                    }
                    if (unsaved != null) Flush();
                    PruneScanErrors();
                    FlowTrace.SetStep("watch-cycle-cleanup", "回溯完成");
                    if (FlowTrace.StatusOf("watch-stable") != "等待")
                        FlowTrace.SetMeta("等待下一次扫描");
                }
                catch { throw; }
            }
            return result;
        }

        private void Flush()
        {
            Store.SaveWatchState(unsaved);
            unsaved = null;
        }

        internal void NotifyStartup()
        {
            Emit("startup", "", "下载监视已启动", true, "");
            FlowTrace.SetMeta("下载监视已启动");
        }

        private void Emit(string kind, string source, string message, bool success, string chain, string outputPath = "")
        {
            var handlers = Notification;
            if (handlers == null) return;
            var option = kind == "startup" ? "watchNotifyStartup" : kind == "start" ? "watchNotifyExtractStart" : "watchNotifyExtractDone";
            var notify = Config.GetBool("watchNotifyEnabled", true) && kind != "progress" &&
                (kind == "prompt" || Config.GetBool(option, true));
            foreach (Action<WatchNotification> handler in handlers.GetInvocationList())
            {
                try
                {
                    handler(new WatchNotification
                    {
                        Kind = kind, Source = source, Message = message, Chain = chain, OutputPath = outputPath ?? "",
                        Success = success, Silent = Config.GetBool("watchSilent", true), Notify = notify
                    });
                }
                catch (Exception ex) { Store.Log("监视通知异常：" + ex.Message); }
            }
        }

        private void Record(WatchStateFile state, string first, string sig, DateTime now,
            string status, string label, string reason, string output, string chain)
        {
            var time = now.ToString("yyyy-MM-dd HH:mm:ss");
            if (status != "")
            {
                state.Items[WatchStateStore.PathKey(first)] = new WatchStateItem
                {
                    Path = first, Sig = sig, Status = status, Time = time, Output = output
                };
                unsaved = state;
            }
            Store.AppendRecord(time, first, Path.GetFileName(first), Store.SourceDir(first), label, reason, output,
                WatchStateStore.ModeName(Config.GetBool("watchSilent", true), false), chain);
        }

        private void ExtractOne(WatchStateFile state, string first, string sig, DateTime now, WatchScanResult result)
        {
            var targetDir = Config.ResolvePath("targetDir");
            if (string.IsNullOrEmpty(targetDir)) targetDir = Path.GetDirectoryName(first) ?? "";
            var name = Path.GetFileName(first);
            var showChain = Config.GetBool("watchShowChain", false);
            var chain = showChain ? name : "";
            var started = false;
            var copying = false;
            var phase = "";
            var frames = new List<string> { name };
            var layer = 0;
            Action<string> progress = next =>
            {
                if (phase == next && layer == frames.Count) return;
                phase = next;
                layer = frames.Count;
                var currentChain = showChain ? WatchStateStore.ChainArrowText(frames) : "";
                if (showChain)
                {
                    if (currentChain.Length > chain.Length) chain = currentChain;
                    try { Store.WriteProgress(true, phase, name, frames[layer - 1], layer, frames); }
                    catch (Exception ex) { Store.Log("监视进度异常：" + ex.Message); }
                }
                if (showChain || !Config.GetBool("watchSilent", true))
                    Emit("progress", first, phase, true, currentChain);
            };
            var request = new ExtractionRequest
            {
                Config = Config,
                SourcePath = first,
                OutputDir = targetDir,
                Layout = Config.GetBool("extractToSameNameFolder", false) ? "archive-name" : "smart",
                SevenZipExe = SevenZipExe,
                Nesting = Config.GetBool("nesting", false),
                NestingMuilt = Config.GetBool("nestingMuilt", false),
                DeleteIntermediate = Config.GetBool("delIntermediate", true),
                CopyTo = Config.GetBool("copyTo", false),
                CopyToDir = Config.ResolvePath("copyToDir"),
                DelAfterCopy = Config.GetBool("delAfterCopy", false),
                DelSource = Config.GetBool("delSource", false),
                DelWhenHasPass = Config.GetBool("delWhenHasPass", false),
                MojibakeFix = Config.GetBool("mojibakeFix", true),
                SuccessPercent = Config.GetInt("successPercent", 90),
                ResultNotify = Config.GetBool("resultNotify", true),
                OpenFolderAfter = Config.GetBool("openFolderAfter", false),
                CopyCancelCleanup = Config.GetBool("copyCancelCleanup", true),
                RulesOn = true,
                NonBlocking = true,
                Cancel = () => !StillCurrent(),
                CanRecycle = StillCurrent,
                Progress = p =>
                {
                    if (p.EventName == "extract-start" && !started)
                    {
                        started = true;
                        Store.Log("开始自动解压: " + first);
                        Emit("start", first, "开始解压：" + name, true, chain);
                    }
                    if (p.EventName == "run-start") progress(started ? "finishing" : "extracting");
                    if (p.EventName == "step-down-start" && p.StepId == "nested-mark")
                    {
                        frames.Add(string.IsNullOrEmpty(p.FrameLabel) ? "第 " + (frames.Count + 1) + " 层" : p.FrameLabel);
                        progress("extracting");
                    }
                    if (p.EventName == "step-up-done" && p.StepId == "nested-mark" && frames.Count > 1)
                    {
                        frames.RemoveAt(frames.Count - 1);
                        progress("extracting");
                    }
                    if (p.EventName == "step-down-start" && p.StepId == "copy-outputs")
                    {
                        copying = true;
                        progress("copying");
                    }
                }
            };
            FlowTrace.SetStep("watch-dispatch", "执行中");
            FlowTrace.SetMeta("正在解压: " + name);
            ExtractionResult extracted;
            try
            {
                if (Interrupted || !StillCurrent()) return;
                Directory.CreateDirectory(targetDir);
                extracted = extract(request);
            }
            catch (Exception ex)
            {
                extracted = new ExtractionResult { Cancelled = ex is OperationCanceledException };
                extracted.Errors.Add(new ExtractionIssue { Path = first, Message = ex.Message });
                FlowTrace.SetStep("watch-dispatch", "已停止");
            }
            finally { Store.ClearProgress(); }
            if (extracted.Busy)
            {
                FlowTrace.SetStep("watch-dispatch", "已跳过");
                FlowTrace.SetMeta("其他解压任务正在运行，稍后重试: " + name);
                Schedule(first, DateTime.UtcNow.AddSeconds(3));
                result.Pending.Add(first);
                return;
            }
            FlowTrace.SetStep("watch-dispatch", extracted.Cancelled ? "已停止" : "完成");
            FlowTrace.SetStep("watch-after", "执行中");
            FlowTrace.SetStep("watch-after", "完成");
            FlowTrace.SetMeta("等待下一次扫描");
            result.Results.Add(extracted);
            var cancelled = extracted.Cancelled || extracted.Status == "cancelled";
            var time = now.ToString("yyyy-MM-dd HH:mm:ss");
            RememberOutputs(state, extracted, time);
            unsaved = state;
            var output = extracted.Outputs.Concat(extracted.LocalOutputs).FirstOrDefault() ?? "";
            var partial = output != "" || extracted.Copies.Count > 0;
            var ok = !cancelled && extracted.Success && extracted.Skips.Count == 0 && extracted.Errors.Count == 0;
            var copied = ok && extracted.Copies.Count != 0;
            var productPath = ok ? PreferExisting(extracted.LocalOutputs, extracted.Copies.Select(c => c.Path), extracted.Outputs) : "";
            var copyPath = copied ? PreferExisting(extracted.Copies.Select(c => c.Path), new[] { request.CopyToDir }) : "";
            var reason = ok ? "" : cancelled ? "已取消" :
                extracted.Errors.Concat(extracted.Skips).Select(e => e.Message).FirstOrDefault() ?? "解压失败";
            var label = ok ? "已解压" : cancelled ? "已取消" : extracted.Status == "skipped" ? "跳过" : "失败";
            // 没有落盘的取消允许重试；存在部分产物时等待手动重置，防止重复提交。
            var status = ok ? "done" : partial ? "partial" : cancelled ? "" : "failed";
            Record(state, first, sig, now, status, label, reason, output, chain);
            if (ok) result.Processed.Add(first);
            else if (cancelled) result.Cancelled.Add(first);
            else result.Failed.Add(first);
            Store.Log((ok ? "自动解压完成: " : "自动解压" + label + ": ") + first + (reason == "" ? "" : " / " + reason));
            Emit("done", first, (ok ? "解压完成：" : label + "：") + name + (reason == "" ? "" : " / " + reason), ok, chain, productPath);
            if (request.CopyTo && (copying || extracted.Copies.Count > 0 || extracted.Skips.Count > 0
                || extracted.CopySkipped || extracted.MojibakeSkippedCopy))
            {
                var copyStatus = cancelled ? "复制取消"
                    : (extracted.Skips.Count > 0 || extracted.CopySkipped || extracted.MojibakeSkippedCopy) ? "复制跳过"
                    : copied ? "复制完成" : "复制未完成";
                Emit("copy", first, copyStatus + "：" + name, copied, chain, copyPath);
            }
        }

        private static string PreferExisting(params IEnumerable<string>[] groups)
        {
            if (groups != null)
                foreach (var group in groups)
                    if (group != null)
                        foreach (var path in group)
                            if (!string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path))) return path;
            if (groups != null)
                foreach (var group in groups)
                    if (group != null)
                        foreach (var path in group)
                            if (!string.IsNullOrWhiteSpace(path)) return path;
            return "";
        }

        public WatchStateFile LoadState() { return Store.LoadWatchState(); }
    }
}
