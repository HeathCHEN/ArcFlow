using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Flow;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Pipeline;
using ArcFlow.Core.Tasks;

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
        public List<string> Skipped = new List<string>();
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
        public List<string> Items;
        public ExtractionResult Result;
    }

    internal sealed class WatchVolumeContext
    {
        public string First = "";
        public string Sig = "";
        public List<string> Members = new List<string>();
        public SplitInspectResult Report;
        public string Source = "";
    }

    internal sealed class WatchOutcome
    {
        public bool Ok;
        public bool Cancelled;
        public bool Waiting;
        public bool SplitIncomplete;
        public bool DeleteFailed;
        public string Outcome = "failed"; // done | failed | deleteFailed | waitIncomplete | splitIncomplete | cancelled
        public string Label = "失败";
        public string Reason = "";
        public string Status = "failed";
    }

    public sealed partial class WatchServiceCore
    {
        private sealed class SeenInfo
        {
            public string Sig;
            public DateTime Since;
        }

        private sealed class NoteState
        {
            public string Sig = "";
            public bool Started;
            public bool Done;
            public bool Copy;
        }

        private sealed class PromptItem
        {
            public string Path = "";
            public string Sig = "";
            public WatchVolumeContext Volume;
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
        private string watchSignature = "";
        private readonly string initialEngine;
        private readonly Func<ExtractionRequest, ExtractionResult> extract;
        private readonly Dictionary<string, SeenInfo> seen = new Dictionary<string, SeenInfo>(StringComparer.Ordinal);
        private List<string> extensions;
        private PendingVolumesStore pending;
        private bool pendingChanged;
        private bool scanResumeFull;
        // 生产全局监听由 WatchServiceHost 启用共享解压锁检查；测试/隔离实例默认不跨进程互扰。
        internal string SharedExtractionLock = "";
        private WatchStateFile unsaved;
        private readonly Dictionary<string, NoteState> noted = new Dictionary<string, NoteState>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> promptPending = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, PromptItem> promptInfo = new Dictionary<string, PromptItem>(StringComparer.OrdinalIgnoreCase);
        private readonly object promptGate = new object();
        private readonly List<KeyValuePair<string, string>> promptLater = new List<KeyValuePair<string, string>>();
        private readonly List<KeyValuePair<string, string>> promptExtract = new List<KeyValuePair<string, string>>();
        internal Func<bool> StopRequested = () => false;
        internal Func<bool> Paused = () => false;
        internal bool RefreshNeeded { get; private set; }
        internal bool Enabled { get { return Config.GetBool("watchEnabled", false); } }
        private bool Interrupted { get { return StopRequested() || Paused() || RefreshNeeded; } }
        internal Action<string> RecycleAction = path => ExtractionService.Recycle(path);

        // watchSilent=0 展示流程交互钩子（由 watcher UI 宿主装配；静默模式不使用）。
        public Action<PipelineProgress> InteractiveProgress;
        public Func<PasswordPromptRequest, string> PasswordPrompt;
        public Func<VaultUnlockRequest, VaultCredential> VaultUnlock;
        public Func<bool> InteractiveCancelled;
        public Action InteractiveBegin;
        public Action InteractiveEnd;
        public string CurrentSource = "";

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
            Apply(config, true);
        }

        private bool English
        {
            get
            {
                var language = Config == null ? "" : (Config.Get("language") ?? "");
                return language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
            }
        }

        private string ModeNameText { get { return WatchStateStore.ModeName(Config.GetBool("watchSilent", true), English); } }

        private string ComputeWatchSignature(ConfigSnapshot snapshot)
        {
            var dirs = WatchStateStore.WatchDirsFromConfig(snapshot);
            return string.Join("|", new[]
            {
                snapshot.GetBool("watchEnabled", false) ? "1" : "0",
                snapshot.GetBool("watchAuto", false) ? "1" : "0",
                snapshot.GetBool("watchSilent", true) ? "1" : "0",
                snapshot.GetBool("watchRecursive", true) ? "1" : "0",
                WatchStateStore.ClampWatchSeconds(snapshot.Get("watchStable")).ToString(),
                WatchStateStore.ClampWatchSeconds(snapshot.Get("watchInterval")).ToString(),
                snapshot.GetBool("copyTo", false) ? "1" : "0",
                string.Join(";", dirs.Select(WatchStateStore.PathKey).ToArray())
            });
        }

        private void Apply(ConfigSnapshot snapshot, bool initial = false)
        {
            var dirs = WatchStateStore.WatchDirsFromConfig(snapshot);
            var zipDir = snapshot.ResolvePath("zipDir");
            var nextEngine = string.IsNullOrEmpty(zipDir) ? initialEngine : Path.Combine(zipDir, "7z.exe");
            var ext = snapshot.GetList("ext").ToList();
            foreach (var item in snapshot.GetList("extForOpen"))
                if (!string.IsNullOrEmpty(item) && !ext.Contains(item, StringComparer.OrdinalIgnoreCase)) ext.Add(item);
            var extExp = snapshot.GetList("extExp").ToList();
            var signature = ComputeWatchSignature(snapshot);
            var reset = initial || watchSignature != signature;
            SevenZipExe = nextEngine;
            extensions = ext;
            extensionPatterns = extExp;
            WatchDirs.Clear();
            WatchDirs.AddRange(dirs);
            Store.WatchDirs.Clear();
            Store.WatchDirs.AddRange(dirs);
            if (reset)
            {
                due.Clear();
                seen.Clear();
                contentCache.Clear();
                volumeMeta.Clear();
                noted.Clear();
                lock (promptGate)
                {
                    promptPending.Clear();
                    promptInfo.Clear();
                    promptLater.Clear();
                    promptExtract.Clear();
                }
                watchSignature = signature;
                applied = snapshot;
                Config = snapshot;
                Interlocked.Increment(ref version);
            }
            else
            {
                applied = snapshot;
                Config = snapshot;
            }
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

        // ArcFlow 自身的密码运行期维护（lastPass/密码库区）会回写 ArcFlow.ini。
        // 只有密码区/上次密码变化时刷新基线，避免把内部回写误判为外部配置变更而取消当前任务；
        // 其他配置若被同时改动仍按外部变更处理（由 StillCurrent 撤销并等待下次扫描重载）。
        private void RebaselineInternalConfig()
        {
            try
            {
                var current = applied;
                if (current == null || string.IsNullOrEmpty(current.ConfigPath)) return;
                var text = IniDocument.Load(current.ConfigPath).ToText();
                if (string.IsNullOrWhiteSpace(text)) return;
                if (current.ToText() == text)
                {
                    applied = Config ?? current;
                    return;
                }
                var baseline = InternalConfigBaseline(current.ToText());
                var disk = InternalConfigBaseline(text);
                if (!string.Equals(baseline, disk, StringComparison.Ordinal)) return;
                var next = new ConfigSnapshot(current.ConfigPath, current.AppDir, text);
                applied = next;
                Config = next;
            }
            catch (Exception ex)
            {
                try { Store.Log("监视配置基线更新失败：" + ex.Message); } catch { }
            }
        }

        // 去掉密码运行期维护会自行改写的键，其余键必须完全一致才视为内部回写。
        private static string InternalConfigBaseline(string text)
        {
            var doc = IniDocument.FromText("", text);
            var map = doc.AllValues();
            var keys = map.Keys.ToList();
            keys.Sort(StringComparer.OrdinalIgnoreCase);
            var sb = new System.Text.StringBuilder();
            foreach (var key in keys)
            {
                var dot = key.IndexOf('.');
                var section = dot < 0 ? "" : key.Substring(0, dot);
                if (System.Text.RegularExpressions.Regex.IsMatch(section,
                    "(?i)^password(?:Sort|Category|Categories|Vault|Meta)?$")) continue;
                if (string.Equals(key, "temp.lastPass", StringComparison.OrdinalIgnoreCase)) continue;
                sb.Append(key.ToLowerInvariant()).Append('=').Append(map[key] ?? "").Append('\n');
            }
            return sb.ToString();
        }

        private void EnsurePending()
        {
            if (pending == null) pending = WatchVolumes.Load(Store);
        }

        private PendingVolumeEntry FindPending(SplitInspectResult report, string seed)
        {
            EnsurePending();
            foreach (var entry in pending.Entries)
                if (WatchVolumes.PendingEntryAcceptsReport(entry, report, seed)) return entry;
            return null;
        }

        private void RecordPendingReport(SplitInspectResult report, string seedPath, string sourcePath, DateTime now)
        {
            if (report == null || !report.IsVolume || report.Complete) return;
            EnsurePending();
            var seed = WatchVolumes.PendingPath(!string.IsNullOrEmpty(seedPath) ? seedPath
                : (!string.IsNullOrEmpty(report.First) ? report.First : ""));
            var dir = !string.IsNullOrEmpty(report.Dir) ? WatchStateStore.NormalizePath(report.Dir) : "";
            if (dir == "" && seed != "") dir = WatchStateStore.NormalizePath(Path.GetDirectoryName(seed) ?? "");
            var baseName = !string.IsNullOrEmpty(report.BaseName) ? report.BaseName : ArchiveDetect.GroupBaseName(seed);
            var fmt = !string.IsNullOrEmpty(report.Kind) ? report.Kind : "volume";
            var entry = FindPending(report, seed);
            var isNew = entry == null;
            var beforeMembers = isNew ? "" : WatchVolumes.JoinList(entry.Members);
            var beforeSources = isNew ? "" : WatchVolumes.JoinList(entry.Sources);
            var beforeFirst = isNew ? "" : entry.First;
            var beforeReason = isNew ? "" : entry.Reason;
            var timeText = now.ToString("yyyy-MM-dd HH:mm:ss");
            if (entry == null)
            {
                entry = new PendingVolumeEntry
                {
                    Id = fmt + "|" + WatchStateStore.PathKey(dir) + "|" + baseName.ToLowerInvariant(),
                    Dir = dir, BaseName = baseName, Format = fmt, Kind = fmt,
                    First = "", Members = new List<string>(), Sources = new List<string>(),
                    Created = timeText, Updated = timeText, Reason = "", Seed = seed
                };
                pending.Entries.Add(entry);
            }
            WatchVolumes.MergePendingReport(entry, report, seed);
            if (!string.IsNullOrEmpty(sourcePath))
            {
                var src = WatchVolumes.PendingPath(sourcePath);
                var isMember = entry.Members.Any(m => string.Equals(WatchStateStore.PathKey(m), WatchStateStore.PathKey(src), StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrEmpty(entry.First) && string.Equals(WatchStateStore.PathKey(entry.First), WatchStateStore.PathKey(src), StringComparison.OrdinalIgnoreCase));
                if (!isMember && File.Exists(src) &&
                    !entry.Sources.Any(s => string.Equals(WatchStateStore.PathKey(s), WatchStateStore.PathKey(src), StringComparison.OrdinalIgnoreCase)))
                    entry.Sources.Add(src);
            }
            var changed = isNew || beforeMembers != WatchVolumes.JoinList(entry.Members)
                || beforeSources != WatchVolumes.JoinList(entry.Sources)
                || beforeFirst != entry.First || beforeReason != entry.Reason;
            if (changed)
            {
                entry.Updated = timeText;
                pendingChanged = true;
                Store.Log("分卷还没到齐，已暂存等待后续分卷: " + seed + " / " + entry.Reason);
            }
        }

        private void RecordPending(VolumeSet vol, string selected, DateTime now, string reason)
        {
            EnsurePending();
            SplitInspectResult report = null;
            try { report = ArchiveDetect.InspectSplit(vol.First); } catch { }
            if (report != null && report.IsVolume)
            {
                RecordPendingReport(report, vol.First, "", now);
                return;
            }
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
                    BaseName = ArchiveDetect.GroupBaseName(first),
                    Format = vol.Kind ?? "", Kind = vol.Kind ?? "", First = first,
                    Created = timeText, Updated = timeText,
                    Reason = reason
                };
                pending.Entries.Add(entry);
            }
            entry.Updated = timeText;
            entry.Reason = reason;
            entry.Members = new List<string>(vol.Volumes);
            if (!string.IsNullOrEmpty(selected))
            {
                var sources = new List<string>();
                var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                WatchVolumes.PathListAdd(sources, seenPaths, selected);
                entry.Sources = sources;
            }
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

        private static string PendingSeedPath(PendingVolumeEntry entry)
        {
            if (entry == null) return "";
            if (!string.IsNullOrEmpty(entry.Seed) && File.Exists(entry.Seed)) return WatchVolumes.PendingPath(entry.Seed);
            foreach (var path in entry.Members)
                if (!string.IsNullOrEmpty(path) && File.Exists(path)) return WatchVolumes.PendingPath(path);
            if (!string.IsNullOrEmpty(entry.First) && File.Exists(entry.First)) return WatchVolumes.PendingPath(entry.First);
            return "";
        }

        private void RemovePendingEntry(PendingVolumeEntry entry)
        {
            if (entry == null || pending == null) return;
            if (pending.Entries.Remove(entry)) pendingChanged = true;
        }

        private void RecordPendingFromIncompleteItem(WatchStateFile state, string path, DateTime now)
        {
            try
            {
                var report = ArchiveDetect.InspectSplit(path);
                if (report != null && report.IsVolume && !report.Complete)
                    RecordPendingReport(report, path, "", now);
            }
            catch { }
        }

        private void MarkVolumeMembersDone(WatchStateFile state, SplitInspectResult report, string output, string itemPath,
            string itemSig = "")
        {
            if (state == null || report == null) return;
            var members = WatchVolumes.ReportMemberPaths(report);
            var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            foreach (var path in members)
            {
                if (string.IsNullOrEmpty(path)) continue;
                var key = WatchStateStore.PathKey(path);
                string sig;
                if (!string.IsNullOrEmpty(itemPath) && string.Equals(key, WatchStateStore.PathKey(itemPath), StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(itemSig))
                    sig = itemSig;
                else
                {
                    try { sig = ArchiveDetect.Volumes(path).Signature; } catch { sig = ""; }
                }
                var existing = state.Items.ContainsKey(key) ? state.Items[key] : null;
                if (existing != null && existing.Status == "done" && !string.IsNullOrEmpty(existing.Sig) &&
                    string.Equals(key, WatchStateStore.PathKey(itemPath), StringComparison.OrdinalIgnoreCase))
                    sig = existing.Sig;
                state.Items[key] = new WatchStateItem
                {
                    Path = path, Sig = sig, Status = "done", Time = now,
                    Output = !string.IsNullOrEmpty(output) ? output : path
                };
                unsaved = state;
            }
        }

        private void DeleteVolumeFiles(IEnumerable<string> paths, string label, string protect, DateTime now)
        {
            var protectKey = string.IsNullOrEmpty(protect) ? "" : WatchStateStore.PathKey(protect);
            foreach (var path in paths)
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) continue;
                if (protectKey != "" && WatchStateStore.PathKey(path) == protectKey) continue;
                try { RecycleAction(path); }
                catch
                {
                    try { File.Delete(path); }
                    catch { }
                }
                if (File.Exists(path))
                {
                    try { File.Delete(path); } catch { }
                }
                if (File.Exists(path)) Store.Log("删除" + label + "失败: " + path);
                else
                {
                    WatchStateStore.ShellNotifyDeleted(path);
                    Store.Log("已删除" + label + ": " + path);
                }
            }
        }

        private void ResolveCompletedVolumeSet(WatchStateFile state, SplitInspectResult report,
            string itemPath, string output, bool ok, bool nested, DateTime now)
        {
            if (state == null || report == null || !report.IsVolume) return;
            EnsurePending();
            var members = WatchVolumes.ReportMemberPaths(report);
            var first = !string.IsNullOrEmpty(report.First) ? WatchVolumes.PendingPath(report.First) : "";
            var matched = new List<PendingVolumeEntry>();
            foreach (var entry in pending.Entries.ToArray())
                if (WatchVolumes.PendingMatchesCompletedEntry(entry, report, members, first)) matched.Add(entry);
            var sources = new List<string>();
            var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in matched)
            {
                foreach (var src in entry.Sources) WatchVolumes.PathListAdd(sources, seenSources, src);
                RemovePendingEntry(entry);
            }
            if (ok)
            {
                var itemSig = "";
                WatchStateItem item;
                if (!string.IsNullOrEmpty(itemPath) && state.Items.TryGetValue(WatchStateStore.PathKey(itemPath), out item))
                    itemSig = item.Sig;
                MarkVolumeMembersDone(state, report, output, itemPath, itemSig);
                if (!string.IsNullOrEmpty(output) && (File.Exists(output) || Directory.Exists(output)))
                    RememberOutput(state, output, now.ToString("yyyy-MM-dd HH:mm:ss"));
                var fp = WatchVolumes.VolumeGroupFingerprint(first, report.Kind, members);
                if (!string.IsNullOrEmpty(fp))
                {
                    WatchVolumes.MarkDone(pending, fp);
                    pendingChanged = true;
                }
                var delSource = Config.GetBool("delSource", false);
                if (nested || delSource) DeleteVolumeFiles(members, "分卷", output, now);
                var modeName = ModeNameText;
                var timeText = now.ToString("yyyy-MM-dd HH:mm:ss");
                foreach (var src in sources)
                {
                    if (!string.IsNullOrEmpty(first) && string.Equals(WatchStateStore.PathKey(src), WatchStateStore.PathKey(first), StringComparison.OrdinalIgnoreCase)) continue;
                    if (!File.Exists(src)) continue;
                    var sig = "";
                    WatchStateItem existing;
                    if (state.Items.TryGetValue(WatchStateStore.PathKey(src), out existing)) sig = existing.Sig;
                    if (string.IsNullOrEmpty(sig))
                    {
                        try { sig = ArchiveDetect.Volumes(src).Signature; } catch { sig = ""; }
                    }
                    state.Items[WatchStateStore.PathKey(src)] = new WatchStateItem
                    {
                        Path = src, Sig = sig, Status = "done", Time = timeText, Output = output
                    };
                    unsaved = state;
                    Record(state, src, sig, now, "", "已解压", "分卷齐全后自动继续解压", output, "");
                    if (delSource) DeleteVolumeFiles(new[] { src }, "中间压缩包", output, now);
                }
                if (matched.Count > 0 || nested || delSource)
                    Store.Log("分卷已齐全并完成解压清理: " + (!string.IsNullOrEmpty(first) ? first : itemPath));
            }
            else if (matched.Count > 0)
            {
                Store.Log("分卷齐全但继续解压未完成，已移除等待项: " + (!string.IsNullOrEmpty(first) ? first : itemPath));
            }
        }

        private void CheckPendingVolumes(WatchStateFile state, WatchScanResult result, DateTime now, HashSet<string> handled)
        {
            EnsurePending();
            if (pending == null || pending.Entries.Count == 0) return;
            var dirs = new List<KeyValuePair<string, bool>>();
            foreach (var dir in WatchDirs)
                dirs.Add(new KeyValuePair<string, bool>(WatchStateStore.PathKey(dir), Directory.Exists(dir)));
            var snapshot = pending.Entries.ToArray();
            var changed = false;
            foreach (var entry in snapshot)
            {
                if (Interrupted) break;
                if (ExtractionBusy())
                {
                    ResumeAfterBusy();
                    break;
                }
                if (!pending.Entries.Contains(entry)) continue;
                var seed = PendingSeedPath(entry);
                if (seed == "")
                {
                    if (!string.IsNullOrEmpty(entry.Dir) && Store.PathUnavailable(entry.Dir, dirs)) continue;
                    RemovePendingEntry(entry);
                    Store.Log("清理失效的分卷等待项: " + entry.Id);
                    changed = true;
                    continue;
                }
                SplitInspectResult report;
                try { report = ArchiveDetect.InspectSplit(seed); }
                catch { continue; }
                if (report == null || !report.IsVolume) continue;
                var beforeMembers = WatchVolumes.JoinList(entry.Members);
                var beforeReason = entry.Reason ?? "";
                var beforeFirst = entry.First ?? "";
                WatchVolumes.MergePendingReport(entry, report, seed);
                if (beforeMembers != WatchVolumes.JoinList(entry.Members) || beforeReason != (entry.Reason ?? "")
                    || beforeFirst != (entry.First ?? ""))
                {
                    changed = true;
                    pendingChanged = true;
                }
                var sig = WatchVolumes.PendingReportSignature(report);
                if (!report.Complete)
                {
                    if (entry.WasComplete || entry.Sig != sig)
                    {
                        entry.WasComplete = false;
                        entry.Sig = sig;
                        entry.SigTime = now.Ticks;
                        changed = true;
                    }
                    continue;
                }
                if (!entry.WasComplete || entry.Sig != sig)
                {
                    entry.WasComplete = true;
                    entry.Sig = sig;
                    entry.SigTime = now.Ticks;
                    changed = true;
                    pendingChanged = true;
                    continue;
                }
                var stableSeconds = WatchStateStore.ClampWatchSeconds(Config.Get("watchStable"));
                var readyTime = new DateTime(entry.SigTime).AddSeconds(stableSeconds);
                if (now < readyTime)
                {
                    Schedule(seed, readyTime.ToUniversalTime());
                    continue;
                }
                var members = WatchVolumes.ReportMemberPaths(report);
                if (members.Any(FileLocked))
                {
                    entry.SigTime = now.Ticks;
                    changed = true;
                    Schedule(seed, DateTime.UtcNow.AddMilliseconds(500));
                    continue;
                }
                var fp = WatchVolumes.VolumeGroupFingerprint(report.First, report.Kind, members);
                if (!string.IsNullOrEmpty(fp) && WatchVolumes.DoneHas(pending, fp))
                {
                    MarkVolumeMembersDone(state, report, "", report.First, "");
                    RemovePendingEntry(entry);
                    Store.Log("分卷组已处理过，跳过重复解压: " + entry.Id);
                    changed = true;
                    continue;
                }
                var first = !string.IsNullOrEmpty(report.First) ? WatchVolumes.PendingPath(report.First) : "";
                if (first == "" || !File.Exists(first)) continue;
                var firstKey = WatchStateStore.PathKey(first);
                if (IsTreeOutput(state, first))
                {
                    RemovePendingEntry(entry);
                    changed = true;
                    continue;
                }
                if (handled != null && handled.Contains(firstKey)) continue;
                if (result.Processed.Contains(first) || result.Failed.Contains(first) || result.Cancelled.Contains(first)
                    || result.Pending.Contains(first) || result.Prompted.Contains(first) || result.Skipped.Contains(first)) continue;
                Store.Log("分卷已齐全，从第一卷继续自动解压: " + first);
                FlowTrace.SetStep("watch-pending-volumes", "执行中");
                var volume = new WatchVolumeContext
                {
                    First = first,
                    Sig = GroupSignature(members),
                    Members = members,
                    Report = report,
                    Source = entry.Sources.Count > 0 ? entry.Sources[0] : ""
                };
                if (handled != null) handled.Add(firstKey);
                ExtractOne(state, first, volume.Sig, now, result, volume, true);
                changed = true;
            }
            if (changed) pendingChanged = true;
            if (pendingChanged)
            {
                WatchVolumes.Save(Store, pending);
                pendingChanged = false;
            }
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
            if (ExtractionBusy())
            {
                FlowTrace.EnsureStarted(Config);
                FlowTrace.SetStep("watch-stable", "等待");
                FlowTrace.SetMeta("等待其他解压任务完成");
                ResumeAfterBusy();
                return result;
            }
            if (scanResumeFull)
            {
                changed = null;
                scanResumeFull = false;
            }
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
            var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                ProcessPromptReplies(state, result, now);
                Discover(state, result, now, changed);
                if (!Interrupted) CheckPendingVolumes(state, result, now, handled);
            }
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
            Emit("startup", "", NoticeText("下载监视已启动"), true, "");
            FlowTrace.SetMeta("下载监视已启动");
        }

        private void Emit(string kind, string source, string message, bool success, string chain, string outputPath = "",
            ExtractionResult result = null, List<string> items = null)
        {
            var handlers = Notification;
            if (handlers == null) return;
            var option = kind == "startup" ? "watchNotifyStartup"
                : kind == "start" ? "watchNotifyExtractStart" : "watchNotifyExtractDone";
            var notify = Config.GetBool("watchNotifyEnabled", true) && kind != "progress" && kind != "result" &&
                (kind == "prompt" || Config.GetBool(option, true));
            foreach (Action<WatchNotification> handler in handlers.GetInvocationList())
            {
                try
                {
                    handler(new WatchNotification
                    {
                        Kind = kind, Source = source, Message = message, Chain = chain,
                        OutputPath = outputPath ?? "", Success = success,
                        Silent = Config.GetBool("watchSilent", true), Notify = notify,
                        Result = result, Items = items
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
                ModeNameText, chain);
        }

        private bool NotifyOnce(string path, string sig, string phase)
        {
            var key = WatchStateStore.PathKey(path);
            NoteState entry;
            if (!noted.TryGetValue(key, out entry) || entry.Sig != sig)
            {
                entry = new NoteState { Sig = sig ?? "" };
                noted[key] = entry;
            }
            if (phase == "started")
            {
                if (entry.Started) return false;
                entry.Started = true;
            }
            else if (phase == "copy")
            {
                if (entry.Copy) return false;
                entry.Copy = true;
            }
            else
            {
                if (entry.Done) return false;
                entry.Done = true;
            }
            return true;
        }

        private static string Summary(string text, int maxLen = 72)
        {
            text = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            while (text.Contains("  ")) text = text.Replace("  ", " ");
            if (maxLen > 0 && text.Length > maxLen) text = text.Substring(0, maxLen - 1) + "…";
            return text;
        }

        private static bool PasswordFailure(string reason)
        {
            if (string.IsNullOrEmpty(reason)) return false;
            foreach (var text in new[] { "密码库已锁定", "没有可用密码", "密码错误", "压缩包已加密", "需要密码", "加密包无可用密码", "已取消输入密码" })
                if (reason.IndexOf(text, StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        private static bool IncompleteReason(string reason)
        {
            if (string.IsNullOrEmpty(reason)) return false;
            foreach (var text in new[] { "压缩包不完整", "缺少后续分卷", "缺少分卷", "Unexpected end of archive", "还没下载完", "分卷还没到齐" })
                if (reason.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private static bool SplitVolumesIncompleteReason(string reason)
        {
            return !string.IsNullOrEmpty(reason) && reason.IndexOf("分卷不齐全，停止解压", StringComparison.Ordinal) >= 0;
        }

        private static string FirstReason(ExtractionResult result)
        {
            if (result == null) return "";
            foreach (var error in result.Errors)
                if (!string.IsNullOrEmpty(error.Message)) return error.Message;
            foreach (var skip in result.Skips)
                if (!string.IsNullOrEmpty(skip.Message)) return skip.Message;
            return "";
        }

        private WatchOutcome ClassifyOutcome(ExtractionResult extracted, bool resumed, bool encrypted, bool silent, bool preCopy = false)
        {
            var outcome = new WatchOutcome();
            var cancelled = extracted.Cancelled || extracted.Status == "cancelled";
            if (cancelled)
            {
                outcome.Cancelled = true;
                outcome.Outcome = "cancelled";
                outcome.Label = "已取消";
                outcome.Reason = "已取消";
                outcome.Status = extracted.Outputs.Count > 0 || extracted.LocalOutputs.Count > 0 ? "partial" : "";
                return outcome;
            }
            var errors = extracted.Errors.Select(e => e.Message ?? "").ToList();
            var skips = extracted.Skips.Select(s => s.Message ?? "").ToList();
            var deleteFailure = errors.FirstOrDefault(m => m.IndexOf("回收失败", StringComparison.Ordinal) >= 0
                || m.IndexOf("删除源文件失败", StringComparison.Ordinal) >= 0);
            var otherErrors = errors.Where(m => !(m.IndexOf("回收失败", StringComparison.Ordinal) >= 0
                || m.IndexOf("删除源文件失败", StringComparison.Ordinal) >= 0)).ToList();
            var successCount = extracted.Outputs.Count + extracted.LocalOutputs.Count;
            var ok = preCopy
                ? otherErrors.Count == 0 && skips.Count == 0 && (successCount > 0 || extracted.Status == "ok")
                : !cancelled && extracted.Success && extracted.Skips.Count == 0 && extracted.Errors.Count == 0;
            outcome.Ok = ok && deleteFailure == null;
            if (deleteFailure != null)
            {
                outcome.Outcome = "deleteFailed";
                outcome.Label = "失败";
                outcome.Reason = "解压完成但删除源文件失败：" + string.Join("；", errors.Where(m =>
                    m.IndexOf("回收失败", StringComparison.Ordinal) >= 0 || m.IndexOf("删除源文件失败", StringComparison.Ordinal) >= 0).ToArray());
                outcome.Status = "failed";
                return outcome;
            }
            if (ok)
            {
                outcome.Outcome = "done";
                outcome.Label = "已解压";
                outcome.Reason = encrypted ? "加密压缩包已自动匹配密码" : (resumed ? "分卷齐全后自动继续解压" : "");
                outcome.Status = "done";
                return outcome;
            }
            var reason = otherErrors.FirstOrDefault() ?? skips.FirstOrDefault()
                ?? (extracted.Steps.Count > 0 ? extracted.Steps[extracted.Steps.Count - 1] : "") ?? "解压失败";
            if (string.IsNullOrEmpty(reason)) reason = "解压失败";
            if (SplitVolumesIncompleteReason(reason))
            {
                outcome.SplitIncomplete = true;
                outcome.Outcome = "splitIncomplete";
                outcome.Label = "跳过";
                outcome.Reason = reason;
                outcome.Status = "failed";
                return outcome;
            }
            if (IncompleteReason(reason))
            {
                outcome.Waiting = true;
                outcome.Outcome = "waitIncomplete";
                outcome.Label = "等待";
                outcome.Reason = reason;
                outcome.Status = "waiting";
                return outcome;
            }
            outcome.Outcome = "failed";
            outcome.Label = "失败";
            outcome.Reason = reason;
            if (silent && encrypted && PasswordFailure(reason))
                outcome.Reason += "（静默后台模式不弹出手动输入；可补充密码库/密码表，或关闭「静默解压」后重试）";
            outcome.Status = successCount > 0 || extracted.Copies.Count > 0 ? "partial" : "failed";
            return outcome;
        }

        private string NoticeText(string text)
        {
            return English ? UiText.T(text, UiText.English) : text;
        }

        private string NoticeReason(string template, string reason)
        {
            const string hint = "（静默后台模式不弹出手动输入；可补充密码库/密码表，或关闭「静默解压」后重试）";
            var detail = reason.EndsWith(hint, StringComparison.Ordinal)
                ? NoticeText(reason.Substring(0, reason.Length - hint.Length)) + NoticeText(hint)
                : NoticeText(reason);
            return NoticeText(template).Replace("{1}", Summary(detail));
        }

        private string NoticeBody(string title, string name, string result, List<string> frames, bool showChain)
        {
            var body = NoticeText(title) + Summary(name, 96) + "\n" + result;
            if (showChain && frames.Count > 1)
                body += "\n" + NoticeText("链路：") + Summary(WatchStateStore.ChainArrowText(frames), 120);
            return body;
        }

        private string DoneMessage(WatchOutcome outcome, string name, List<string> frames, bool showChain)
        {
            var summary = outcome.Outcome == "done" ? NoticeText("结果：成功")
                : outcome.Outcome == "failed" || outcome.Outcome == "deleteFailed"
                    ? NoticeReason("结果：失败（{1}）", outcome.Reason == "" ? "未知原因" : outcome.Reason)
                    : NoticeReason("结果：未完成（{1}）", outcome.Reason == "" ? "原因未知" : outcome.Reason);
            return NoticeBody("解压完成：", name, summary, frames, showChain);
        }

        private string CopyMessage(string state, string reason, bool partialSkipped, string name, List<string> frames, bool showChain)
        {
            string summary;
            if (state == "cancelled") summary = NoticeText("结果：已取消");
            else if (state == "failed") summary = NoticeReason("结果：失败（{1}）", reason == "" ? "未知原因" : reason);
            else if (state == "skipped") summary = NoticeReason("结果：已跳过（{1}）", reason == "" ? "结果仍是压缩包" : reason);
            else if (reason != "") summary = NoticeReason("结果：失败（{1}）", reason);
            else summary = NoticeText(partialSkipped ? "结果：成功（部分结果仍是压缩包，未复制）" : "结果：成功");
            return NoticeBody("复制完成：", name, summary, frames, showChain);
        }

        private void EmitDoneNotice(string first, string sig, string name, WatchOutcome outcome, List<string> frames,
            bool showChain, string productPath, ExtractionResult result)
        {
            if (!NotifyOnce(first, sig, "done")) return;
            Emit("done", first, DoneMessage(outcome, name, frames, showChain), outcome.Ok, showChain ? WatchStateStore.ChainArrowText(frames) : "",
                outcome.Ok ? productPath : "", result);
        }

        private void ExtractOne(WatchStateFile state, string first, string sig, DateTime now, WatchScanResult result,
            WatchVolumeContext volume = null, bool resumed = false)
        {
            var targetDir = Config.ResolvePath("targetDir");
            if (string.IsNullOrEmpty(targetDir)) targetDir = Path.GetDirectoryName(first) ?? "";
            var name = Path.GetFileName(first);
            var showChain = Config.GetBool("watchShowChain", false);
            var silent = Config.GetBool("watchSilent", true);
            var chain = showChain ? name : "";
            var started = false;
            var copyAttempted = false;
            var doneEmitted = false;
            var copyEmitted = false;
            var phase = "";
            var frames = new List<string> { name };
            var chainLayers = new List<string> { name };
            var layer = 0;
            var taskStages = new List<TaskStage>();
            long taskStageStart = 0;
            var sourceEncrypted = false;
            try
            {
                sourceEncrypted = ZipProbe.ParseZipEncryption(first) != null;
            }
            catch { }
            if (!sourceEncrypted)
            {
                try { sourceEncrypted = EmbeddedArchive.Rar5HeaderEncrypted(first); } catch { }
            }
            Action<string> progress = next =>
            {
                if (phase == next && layer == frames.Count) return;
                phase = next;
                layer = frames.Count;
                var currentChain = showChain ? WatchStateStore.ChainArrowText(chainLayers) : "";
                if (showChain)
                {
                    if (currentChain.Length > chain.Length) chain = currentChain;
                    try { Store.WriteProgress(true, phase, name, frames[Math.Max(0, layer - 1)], layer, chainLayers); }
                    catch (Exception ex) { Store.Log("监视进度异常：" + ex.Message); }
                }
                if (showChain || !silent)
                    Emit("progress", first, phase, true, currentChain);
            };
            Action<PipelineProgress> interactive = p =>
            {
                if (silent || p == null) return;
                var hook = InteractiveProgress;
                if (hook == null) return;
                try { hook(p); } catch (Exception ex) { Store.Log("监视交互进度异常：" + ex.Message); }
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
                WatchMode = true,
                ReportTransfers = !silent && InteractiveProgress != null,
                WatchInProgressMark = Config.GetBool("watchInProgressMark", true),
                Cancel = () => !StillCurrent() || (!silent && InteractiveCancelled != null && InteractiveCancelled()),
                CanRecycle = StillCurrent,
                InternalConfigSaved = RebaselineInternalConfig,
                Progress = p =>
                {
                    interactive(p);
                    if (p.EventName == "run-start" && taskStageStart == 0)
                        taskStageStart = Stopwatch.GetTimestamp();
                    if (taskStageStart != 0 && (p.EventName == "step-down-start" || p.EventName == "step-down-done"))
                    {
                        var stageLabel = WatchStageLabel(p.StepId);
                        if (stageLabel != "")
                        {
                            var ms = (long)((Stopwatch.GetTimestamp() - taskStageStart) * 1000.0 / Stopwatch.Frequency);
                            if (p.EventName == "step-down-start")
                                taskStages.Add(new TaskStage { Id = taskStages.Count + 1, Kind = "step", StartMs = ms, Name = stageLabel });
                            else if (taskStages.Count > 0)
                            {
                                var stage = taskStages[taskStages.Count - 1];
                                stage.DurMs = ms - stage.StartMs;
                                stage.Status = p.Stopped ? "fail" : "ok";
                            }
                        }
                    }
                    if (p.EventName == "extract-start" && !started)
                    {
                        started = true;
                        Store.Log("开始自动解压: " + first);
                        if (NotifyOnce(first, sig, "started"))
                        {
                            var startMessage = NoticeText("开始解压：") + Summary(name, 96);
                            Emit("start", first, startMessage, true, chain);
                        }
                    }
                    if (p.EventName == "run-start") progress(started ? "finishing" : "extracting");
                    if (p.EventName == "step-down-start" && p.StepId == "nested-mark")
                    {
                        var nestedLabel = string.IsNullOrEmpty(p.FrameLabel) ? "第 " + (frames.Count + 1) + " 层" : p.FrameLabel;
                        frames.Add(nestedLabel);
                        if (chainLayers.Count == 0 || chainLayers[chainLayers.Count - 1] != nestedLabel)
                            chainLayers.Add(nestedLabel);
                        progress("extracting");
                    }
                    if (p.EventName == "step-up-done" && p.StepId == "nested-mark" && frames.Count > 1)
                    {
                        frames.RemoveAt(frames.Count - 1);
                        progress("extracting");
                    }
                    if (p.EventName == "step-down-start" && p.StepId == "copy-outputs")
                    {
                        copyAttempted = true;
                        progress("copying");
                    }
                }
            };
            if (volume != null)
            {
                var selected = new List<string>();
                var seenSelected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var m in volume.Members) if (File.Exists(m)) selected.Add(m);
                if (selected.Count == 0) selected.Add(first);
                request.SelectedSources = selected;
            }
            if (!silent)
            {
                request.PasswordPrompt = PasswordPrompt;
                request.VaultUnlock = VaultUnlock;
            }
            request.BeforeCopy = snapshot =>
            {
                copyAttempted = true;
                if (doneEmitted) return;
                var preOutcome = ClassifyOutcome(snapshot, resumed, sourceEncrypted, silent, true);
                var preOutput = PreferExisting(snapshot.LocalOutputs, snapshot.Outputs);
                doneEmitted = true;
                EmitDoneNotice(first, sig, name, preOutcome, chainLayers, showChain, preOutput, snapshot);
            };
            FlowTrace.SetStep("watch-dispatch", "执行中");
            FlowTrace.SetMeta("正在解压: " + name);
            ExtractionResult extracted;
            CurrentSource = first;
            if (!silent && InteractiveBegin != null)
            {
                try { InteractiveBegin(); } catch { }
            }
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
            finally
            {
                Store.ClearProgress();
                if (!silent && InteractiveEnd != null)
                {
                    try { InteractiveEnd(); } catch { }
                }
                CurrentSource = "";
            }

            if (extracted.Busy)
            {
                FlowTrace.SetStep("watch-dispatch", "跳过");
                FlowTrace.SetMeta("跳过自动解压: " + Summary(first, 60));
                var busyReason = NoticeText("已有解压任务正在运行，已取消自动解压并跳过");
                Store.Log("检测到已有解压任务正在运行，跳过自动解压: " + first);
                Record(state, first, sig, now, "failed", "跳过", busyReason, "", "");
                WriteWatchTaskLog(request, extracted, first, taskStages,
                    new WatchOutcome { Ok = false, Outcome = "failed", Label = "跳过", Reason = busyReason, Status = "failed" });
                result.Skipped.Add(first);
                FlowTrace.SetStep("watch-dispatch", "完成");
                FlowTrace.SetMeta("等待下一次扫描");
                return;
            }
            FlowTrace.SetStep("watch-dispatch", extracted.Cancelled ? "已停止" : "完成");
            FlowTrace.SetStep("watch-after", "执行中");
            FlowTrace.SetStep("watch-after", "完成");
            FlowTrace.SetMeta("等待下一次扫描");
            result.Results.Add(extracted);

            var time = now.ToString("yyyy-MM-dd HH:mm:ss");
            RememberOutputs(state, extracted, time);
            unsaved = state;
            if (unsaved != null) Flush();
            // 嵌套解出的缺卷组交给待补分卷状态机；外层任务照常结束。
            if (extracted.PendingVolumes != null)
            {
                foreach (var pendingReport in extracted.PendingVolumes)
                {
                    if (pendingReport == null || !pendingReport.IsVolume || pendingReport.Complete) continue;
                    var memberPaths = WatchVolumes.ReportMemberPaths(pendingReport);
                    var seed = !string.IsNullOrEmpty(pendingReport.First) && File.Exists(pendingReport.First)
                        ? pendingReport.First
                        : (memberPaths.FirstOrDefault(File.Exists) ?? first);
                    RecordPendingReport(pendingReport, seed, first, now);
                    var pendingPath = !string.IsNullOrEmpty(pendingReport.First) ? pendingReport.First : seed;
                    if (!string.IsNullOrEmpty(pendingPath) && !result.Pending.Contains(pendingPath)) result.Pending.Add(pendingPath);
                }
            }
            var outcome = ClassifyOutcome(extracted, resumed, sourceEncrypted, silent);
            var output = extracted.Outputs.Concat(extracted.LocalOutputs).FirstOrDefault() ?? "";
            var chainText = showChain ? WatchStateStore.ChainRecordText(chainLayers, output) : "";
            var productPath = outcome.Ok
                ? PreferExisting(extracted.LocalOutputs, extracted.Copies.Select(c => c.Path), extracted.Outputs)
                : "";
            Record(state, first, sig, now, outcome.Status, outcome.Label, outcome.Reason, output, chainText);
            if (unsaved != null) Flush();
            if (outcome.Ok)
            {
                var doneReason = outcome.Reason;
                if (doneReason != "") { /* reason recorded, log below */ }
            }
            if (!doneEmitted)
            {
                doneEmitted = true;
                var notificationResult = productPath;
                EmitDoneNotice(first, sig, name, outcome, chainLayers, showChain, productPath, extracted);
            }
            if (outcome.Ok) result.Processed.Add(first);
            else if (outcome.Cancelled) result.Cancelled.Add(first);
            else if (outcome.Waiting)
            {
                if (!result.Pending.Contains(first)) result.Pending.Add(first);
            }
            else if (outcome.SplitIncomplete) result.Skipped.Add(first);
            else result.Failed.Add(first);
            if (outcome.Outcome == "done") Store.Log("自动解压完成: " + first);
            else if (outcome.Outcome == "waitIncomplete") Store.Log("解压时发现分卷未到齐，等待后重试: " + first + " / " + outcome.Reason);
            else if (outcome.Outcome == "splitIncomplete") Store.Log("分卷不齐全，停止解压: " + first + " / " + outcome.Reason);
            else if (outcome.Outcome == "deleteFailed") Store.Log("自动解压完成但删除源文件失败: " + first + " / " + outcome.Reason);
            else Store.Log("自动解压" + (outcome.Cancelled ? "取消" : "失败") + ": " + first + (outcome.Reason == "" ? "" : " / " + outcome.Reason));
            if (request.CopyTo && (copyAttempted || extracted.Copies.Count > 0 || extracted.Skips.Count > 0
                || extracted.CopySkipped || extracted.MojibakeSkippedCopy))
            {
                var copied = outcome.Ok && extracted.Copies.Count != 0;
                var copyCancelled = extracted.Cancelled || extracted.Status == "cancelled";
                var copySkipped = extracted.Skips.Count > 0 || extracted.CopySkipped || extracted.MojibakeSkippedCopy;
                var copyState = copyCancelled ? "cancelled" : copySkipped ? "skipped" : copied ? "done" : "failed";
                var skipIssue = extracted.Skips.FirstOrDefault();
                var copyError = extracted.Errors.FirstOrDefault(e => e.Message.IndexOf("回收失败", StringComparison.Ordinal) < 0);
                var copyReason = copyCancelled ? "" : copySkipped
                    ? ((skipIssue != null && skipIssue.Message != null) ? skipIssue.Message
                        : (extracted.MojibakeSkippedCopy ? "检测到乱码，已跳过复制" : "结果仍是压缩包"))
                    : (!copied ? ((copyError != null && copyError.Message != null) ? copyError.Message : outcome.Reason) : "");
                var copyPath = copied ? PreferExisting(extracted.Copies.Select(c => c.Path), new[] { request.CopyToDir }) : "";
                if (!copyEmitted)
                {
                    copyEmitted = true;
                    if (NotifyOnce(first, sig, "copy"))
                    {
                        var partialSkipped = extracted.Skips.Count > 0 && copied;
                        var copyMessage = CopyMessage(copyState, copyReason, partialSkipped, name, chainLayers, showChain);
                        Emit("copy", first, copyMessage, copyState == "done", showChain ? WatchStateStore.ChainArrowText(chainLayers) : "",
                            copyPath, extracted);
                    }
                }
            }
            if (!silent)
                Emit("result", first, "", outcome.Ok, chainText, productPath, extracted);
            // 成功/失败后清理关联的待补分卷记录；成功时标记分卷成员完成、去重指纹并清理分卷。
            if (volume != null && volume.Report != null)
                ResolveCompletedVolumeSet(state, volume.Report, first, output, outcome.Ok, false, now);
            if (outcome.Ok && extracted.CompletedVolumes != null)
                foreach (var note in extracted.CompletedVolumes)
                    if (note != null && note.Report != null)
                        ResolveCompletedVolumeSet(state, note.Report, first, !string.IsNullOrEmpty(note.Output) ? note.Output : output,
                            true, true, now);
            // 自己改名的 .解压中 已恢复，产出文件后通知 Explorer 刷新（与旧版 SHChangeNotify 对齐）。
            if (outcome.Ok) NotifyOutputs(extracted);
            WriteWatchTaskLog(request, extracted, first, taskStages, outcome);
        }

        // Task list stage labels mirror the CLI extraction session so watch tasks show the
        // same pipeline stations in Settings -> Task logs -> Tasks / Pipeline.
        private static string WatchStageLabel(string stepId)
        {
            switch (stepId)
            {
                case "frame-setup": return "准备解压";
                case "archive-scan": return "识别压缩包";
                case "embedded-extract": return "读取压缩包";
                case "output-rules": return "整理输出";
                case "layout-direct":
                case "layout-folder":
                case "layout-smart": return "提交产物";
                case "nested-expand":
                case "nested-mark": return "嵌套解压";
                case "output-final-rename": return "重命名结果";
                case "mojibake-auto": return "修复乱码文件名";
                case "mojibake-tool": return "调用乱码处理软件";
                case "copy-outputs": return "复制结果";
                default: return "";
            }
        }

        private static void AddWatchOption(TaskLogEntry entry, string option)
        {
            if (entry == null || string.IsNullOrEmpty(option)) return;
            if (!entry.Options.Contains(option)) entry.Options.Add(option);
        }

        private void WriteWatchTaskLog(ExtractionRequest request, ExtractionResult extracted, string sourceFirst,
            IList<TaskStage> stages, WatchOutcome outcome)
        {
            try
            {
                if (extracted == null || Config == null || string.IsNullOrEmpty(Config.AppDir)) return;
                var displaySource = !string.IsNullOrEmpty(sourceFirst)
                    ? sourceFirst : (request == null ? "" : request.SourcePath ?? "");
                var entry = TaskLogWriter.BuildExtractionEntry(extracted, displaySource, "x", Config);
                if (!string.IsNullOrEmpty(displaySource)) entry.File = displaySource;
                var sources = new List<string>();
                if (request != null && request.SelectedSources != null)
                {
                    foreach (var selected in request.SelectedSources)
                    {
                        if (string.IsNullOrEmpty(selected)) continue;
                        var clean = WatchStateStore.StripInProgressSuffix(selected);
                        if (clean != "" && !sources.Contains(clean, StringComparer.OrdinalIgnoreCase)) sources.Add(clean);
                    }
                }
                if (sources.Count == 0 && !string.IsNullOrEmpty(displaySource)) sources.Add(displaySource);
                entry.Sources = sources;
                AddWatchOption(entry, "--notify=off");
                AddWatchOption(entry, "--open-folder=off");
                if (outcome != null)
                {
                    if (outcome.Cancelled) entry.Result = TaskLogWriter.ResultText("cancelled");
                    else if (outcome.Ok)
                        entry.Result = extracted.Status == "partial" ? TaskLogWriter.ResultText("partial") : TaskLogWriter.ResultText("ok");
                    else if (outcome.Waiting || outcome.SplitIncomplete || extracted.Busy)
                        entry.Result = TaskLogWriter.ResultText("skipped");
                    if (!string.IsNullOrEmpty(outcome.Label) || !string.IsNullOrEmpty(outcome.Reason))
                        entry.Steps.Add("监视结果: " + (outcome.Label ?? "") +
                            (string.IsNullOrEmpty(outcome.Reason) ? "" : "（" + outcome.Reason + "）"));
                }
                // Task logs must not expose temporary .解压中 names or internal marker steps.
                var suffix = WatchStateStore.InProgressSuffix();
                var marked = string.IsNullOrEmpty(sourceFirst) ? "" : sourceFirst + suffix;
                var cleaned = new List<string>();
                foreach (var raw in entry.Steps)
                {
                    var step = raw ?? "";
                    if (step.IndexOf("解压中", StringComparison.Ordinal) >= 0)
                    {
                        if (step.StartsWith("改名 .解压中:", StringComparison.Ordinal)
                            || step.StartsWith("恢复 .解压中 文件名", StringComparison.Ordinal)
                            || step.StartsWith("跳过 .解压中 改名", StringComparison.Ordinal)
                            || step.StartsWith("源文件改名 .解压中 失败", StringComparison.Ordinal))
                            continue;
                        if (marked.Length > 0) step = step.Replace(marked, sourceFirst);
                        step = step.Replace(suffix, "");
                    }
                    if (step.Length > 0) cleaned.Add(step);
                }
                entry.Steps.Clear();
                entry.Steps.AddRange(cleaned);
                if (stages != null && stages.Count > 0)
                {
                    entry.Stages.Clear();
                    entry.Stages.AddRange(stages);
                }
                var zipDir = Config.ResolvePath("zipDir");
                var engine = !string.IsNullOrEmpty(SevenZipExe)
                    ? SevenZipExe : (string.IsNullOrEmpty(zipDir) ? "" : Path.Combine(zipDir, "7z.exe"));
                var paths = new TaskLogPaths { SevenZipExe = engine };
                TaskLogWriter.AppendEntry(Config.AppDir, Config.GetInt("logMax", 100), paths, entry);
            }
            catch (Exception ex)
            {
                try { Store.Log("写任务日志失败：" + ex.Message); } catch { }
            }
        }

        private static void NotifyOutputs(ExtractionResult result)
        {
            try
            {
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in result.LocalOutputs) paths.Add(p);
                foreach (var p in result.Outputs) paths.Add(p);
                foreach (var copy in result.Copies) { paths.Add(copy.Source); paths.Add(copy.Path); }
                foreach (var path in paths)
                    WatchStateStore.ShellNotifyCreated(path, true);
            }
            catch { }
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

        public void PromptLater(IEnumerable<string> paths)
        {
            if (paths == null) return;
            lock (promptGate)
            {
                foreach (var path in paths)
                {
                    if (string.IsNullOrEmpty(path)) continue;
                    var key = WatchStateStore.PathKey(path);
                    string sig;
                    if (!promptPending.TryGetValue(key, out sig)) sig = "";
                    promptLater.Add(new KeyValuePair<string, string>(path, sig));
                }
            }
        }

        public void QueuePromptExtract(IEnumerable<string> paths)
        {
            if (paths == null) return;
            lock (promptGate)
            {
                foreach (var path in paths)
                {
                    if (string.IsNullOrEmpty(path)) continue;
                    var key = WatchStateStore.PathKey(path);
                    string sig;
                    if (!promptPending.TryGetValue(key, out sig)) sig = "";
                    promptExtract.Add(new KeyValuePair<string, string>(path, sig));
                }
            }
        }

        internal void ProcessPromptReplies(WatchStateFile state, WatchScanResult result, DateTime now)
        {
            List<KeyValuePair<string, string>> later, extracts;
            lock (promptGate)
            {
                later = new List<KeyValuePair<string, string>>(promptLater);
                promptLater.Clear();
                extracts = new List<KeyValuePair<string, string>>(promptExtract);
                promptExtract.Clear();
            }
            var laterCount = 0;
            foreach (var reply in later)
            {
                var key = WatchStateStore.PathKey(reply.Key);
                string pendingSig;
                if (!promptPending.TryGetValue(key, out pendingSig)) continue;
                if (!string.IsNullOrEmpty(reply.Value) && reply.Value != pendingSig) continue;
                promptPending.Remove(key);
                promptInfo.Remove(key);
                Record(state, reply.Key, pendingSig, now, "prompted", "已提示", "已选择稍后", "", "");
                laterCount++;
            }
            if (laterCount > 0) Store.Log("已提示，稍后手动处理: " + laterCount + " 项");
            if (unsaved != null) Flush();
            foreach (var reply in extracts)
            {
                var key = WatchStateStore.PathKey(reply.Key);
                string pendingSig;
                if (!promptPending.TryGetValue(key, out pendingSig)) continue;
                if (!string.IsNullOrEmpty(reply.Value) && reply.Value != pendingSig) continue;
                promptPending.Remove(key);
                PromptItem info;
                promptInfo.TryGetValue(key, out info);
                promptInfo.Remove(key);
                if (!File.Exists(reply.Key)) continue;
                if (ExtractionBusy())
                {
                    ResumeAfterBusy();
                    continue;
                }
                var volume = info != null ? info.Volume : null;
                var currentSig = !string.IsNullOrEmpty(pendingSig) ? pendingSig : (info != null ? info.Sig : "");
                ExtractOne(state, reply.Key, currentSig, now, result, volume, false);
            }
        }

        public WatchStateFile LoadState() { return Store.LoadWatchState(); }
    }
}
