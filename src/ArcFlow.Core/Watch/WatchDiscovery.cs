using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Extraction;

namespace ArcFlow.Core.Watch
{
    public sealed partial class WatchServiceCore
    {
        private sealed class ContentEntry
        {
            public string Sig = "";
            public string State = "pending";
        }

        private sealed class ContentReportEntry
        {
            public string Sig = "";
            public SplitInspectResult Report;
        }

        private readonly Dictionary<string, DateTime> due = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Func<string, string[]> listFiles;
        private readonly Dictionary<string, string> scanErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> scanErrorHits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ContentEntry> contentCache = new Dictionary<string, ContentEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ContentReportEntry> volumeMeta = new Dictionary<string, ContentReportEntry>(StringComparer.OrdinalIgnoreCase);
        private List<string> extensionPatterns = new List<string>();

        internal IEnumerable<string> DueDirectories(DateTime now)
        {
            return due.Where(p => p.Value <= now).Select(p => p.Key).ToArray();
        }

        internal int NextDelay(int maximum)
        {
            if (due.Count == 0) return maximum;
            return (int)Math.Max(0, Math.Min(maximum, Math.Ceiling((due.Values.Min() - DateTime.UtcNow).TotalMilliseconds)));
        }

        private void ScheduleDirectory(string dir, DateTime when)
        {
            if (string.IsNullOrEmpty(dir)) return;
            dir = WatchStateStore.NormalizePath(dir);
            if (dir == "") return;
            DateTime old;
            if (!due.TryGetValue(dir, out old) || when < old) due[dir] = when;
        }

        private void Schedule(string path, DateTime when)
        {
            ScheduleDirectory(Path.GetDirectoryName(path), when);
        }

        private bool ExtractionBusy()
        {
            return ExtractionService.IsExtractionBusy(SharedExtractionLock);
        }

        private void ResumeAfterBusy()
        {
            scanResumeFull = true;
            var retry = DateTime.UtcNow.AddMilliseconds(500);
            foreach (var dir in WatchDirs) ScheduleDirectory(dir, retry);
        }

        private void ScanError(string path, Exception ex)
        {
            if (string.IsNullOrEmpty(path) || WatchStateStore.IsArcFlowStagingPath(path)) return;
            scanErrorHits.Add(path);
            string old;
            if (scanErrors.TryGetValue(path, out old) && old == ex.Message) return;
            scanErrors[path] = ex.Message;
            Store.Log("无法扫描，轮询时重试：" + path + " / " + ex.Message);
        }

        private void PruneScanErrors()
        {
            if (scanErrors.Count == 0) return;
            foreach (var path in scanErrors.Keys.ToArray())
            {
                if (scanErrorHits.Contains(path)) continue;
                try { File.GetAttributes(path); }
                catch (FileNotFoundException) { scanErrors.Remove(path); }
                catch (DirectoryNotFoundException) { scanErrors.Remove(path); }
                catch { }
            }
        }

        private bool InScope(string dir)
        {
            if (string.IsNullOrEmpty(dir) || WatchStateStore.IsArcFlowStagingPath(dir)) return false;
            var key = WatchStateStore.PathKey(dir);
            foreach (var root in WatchDirs)
            {
                var rootKey = WatchStateStore.PathKey(root);
                if (key == rootKey) return true;
                if (!Config.GetBool("watchRecursive", true) || !WatchStateStore.PathIsUnder(key, rootKey)) continue;
                // 实时事件也必须遵守递归扫描的重解析点边界。
                try
                {
                    for (var parent = key; !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                    {
                        if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0) return false;
                        if (parent == rootKey) return true;
                    }
                }
                catch (Exception ex) { ScanError(dir, ex); }
            }
            return false;
        }

        private IEnumerable<string[]> WalkDirectories(IEnumerable<string> roots, bool recursive, bool outputs,
            WatchStateFile state = null)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dirs = new Stack<string>(roots.Reverse());
            while (dirs.Count != 0)
            {
                if (!outputs && Interrupted) yield break;
                var dir = dirs.Pop();
                if (!visited.Add(dir)) continue;
                if (WatchStateStore.IsArcFlowStagingPath(dir)) continue;
                if (!outputs && IsTreeOutput(state, dir)) continue;
                string[] files;
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                    files = listFiles(dir);
                    scanErrors.Remove(dir);
                    scanErrorHits.Remove(dir);
                }
                catch (Exception ex) { ScanError(dir, ex); continue; }
                if (recursive)
                {
                    try
                    {
                        foreach (var sub in Directory.GetDirectories(dir))
                            if (!WatchStateStore.IsArcFlowStagingName(Path.GetFileName(sub))
                                && (outputs || !IsTreeOutput(state, sub))) dirs.Push(sub);
                    }
                    catch (Exception ex) { ScanError(dir, ex); }
                }
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                var regular = new List<string>(files.Length);
                foreach (var file in files)
                {
                    if (!outputs && Interrupted) yield break;
                    try
                    {
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                        scanErrors.Remove(file);
                        scanErrorHits.Remove(file);
                    }
                    catch (Exception ex) { ScanError(file, ex); continue; }
                    regular.Add(file);
                }
                if (regular.Count != 0) yield return regular.ToArray();
            }
        }

        private static string Stamp(string path)
        {
            return WatchStateStore.PathStamp(path);
        }

        private static string GroupSignature(IEnumerable<string> members)
        {
            var text = new StringBuilder("g2");
            foreach (var member in members.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                text.Append('|').Append(Path.GetFileName(member).ToLowerInvariant()).Append('|').Append(Stamp(member));
            return text.ToString();
        }

        private bool Completed(WatchStateFile state, WatchStateItem item, string signature)
        {
            var watchAuto = Config.GetBool("watchAuto", false);
            if (item.Status == "prompted" && watchAuto)
            {
                // 用户从「只提示」改为「自动解压」后，之前点过「稍后」的项应继续处理。
                state.Items.Remove(WatchStateStore.PathKey(item.Path));
                unsaved = state;
                return false;
            }
            if (item.Status != "done" && item.Status != "failed" && item.Status != "prompted"
                && item.Status != "partial" && item.Status != "waiting")
                return false;
            if (item.Sig == signature) return true;
            // v1 只记录首卷，升级时保守承接，避免批量重跑。之后按完整组判断。
            if (item.Sig.StartsWith("g2|", StringComparison.Ordinal)) return false;
            var f = new FileInfo(item.Path);
            if (item.Sig != f.Length + "|" + f.LastWriteTime.ToString("yyyyMMddHHmmss")) return false;
            unsaved = state;
            item.Sig = signature;
            return true;
        }

        // ---- 候选识别（对齐旧版 WatchService.Candidate/TempFile/ContentState/ProbeContentArchive）----

        private static bool TempFile(string name, string ext)
        {
            var lowered = (ext ?? "").ToLowerInvariant();
            switch (lowered)
            {
                case "crdownload": case "part": case "partial": case "download": case "downloading":
                case "tmp": case "temp": case "!qb": case "aria2": case "bc!": case "td": case "xltd":
                case "opdownload": case "filepart": case "sav":
                    return true;
            }
            var n = name ?? "";
            return Regex.IsMatch(n, @"(?i)\.(?:crdownload|partial|download|opdownload)$");
        }

        private bool ContentRecognitionEnabled()
        {
            return Config.Get("embeddedAuto") != "0";
        }

        private static bool ContentExcludedExt(string ext)
        {
            switch ((ext ?? "").ToLowerInvariant())
            {
                case "docx": case "docm": case "dotx": case "dotm":
                case "xlsx": case "xlsm": case "xltx": case "xltm":
                case "pptx": case "pptm": case "potx": case "potm": case "ppsx": case "ppsm":
                case "odt": case "ods": case "odp": case "ott": case "ots": case "otp":
                case "epub": case "xps": case "oxps":
                case "dat": case "bin": case "msi": case "msp": case "mst": case "msu":
                case "exe": case "com": case "scr": case "dll": case "sys": case "drv":
                case "ocx": case "cpl": case "mui": case "img": case "iso":
                case "vhd": case "vhdx": case "vmdk": case "vdi": case "esd": case "swm":
                case "db": case "sqlite": case "sqlite3": case "db3": case "mdb": case "accdb":
                case "resource": case "resources": case "assets": case "cache": case "pdb":
                // 游戏资源包（如 VaM 的 .var 实际是 ZIP 容器，但属于游戏内容而非下载压缩包）；
                // 监听自动解压不会把它们逐个当新下载解开，仍可由用户右键/CLI 手动解压。
                case "var":
                    return true;
            }
            return false;
        }

        private bool WatchContentExcludedExt(string ext)
        {
            if (ContentExcludedExt(ext)) return true;
            var extra = Config == null ? "" : (Config.Get("set", "watchContentExcludeExt", "") ?? "");
            if (extra == "") return false;
            foreach (var token in extra.Split(new[] { ',', ';', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                if (string.Equals(token.Trim().TrimStart('.'), ext ?? "", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool SfxWatchExt(string ext)
        {
            var e = (ext ?? "").ToLowerInvariant();
            return e == "exe" || e == "com" || e == "scr";
        }

        private bool ArchiveName(string name, string ext)
        {
            if (ArchiveExtensions.IsArchiveExt(ext, extensions)) return true;
            foreach (var pattern in extensionPatterns)
            {
                if (string.IsNullOrEmpty(pattern)) continue;
                try { if (Regex.IsMatch(ext ?? "", "^(?:" + pattern + ")$", RegexOptions.IgnoreCase)) return true; }
                catch { }
            }
            return Regex.IsMatch(name ?? "", @"(?i)\.(?:part\d+\.rar|[r-z]\d\d|0\d{2,})$");
        }

        private string ContentState(string path, string sig)
        {
            var key = WatchStateStore.PathKey(path);
            ContentEntry entry;
            if (contentCache.TryGetValue(key, out entry) && entry.Sig == sig) return entry.State;
            var state = "pending";
            try
            {
                if (EmbeddedArchive.NativeAtZero(path) != null) state = "yes";
                else if (EmbeddedArchive.NativeMagic(path) != "") state = "pending";
                else if (ArchiveDetect.SfxCandidate(path) != null) state = "pending";
                else if (ArchiveDetect.IsArchiveFile(path)) state = "yes";
            }
            catch { state = "no"; }
            contentCache[key] = new ContentEntry { Sig = sig, State = state };
            return state;
        }

        private bool ProbeContentArchive(string path, string sig)
        {
            var key = WatchStateStore.PathKey(path);
            var archive = false;
            try
            {
                if (ArchiveDetect.IsPeFile(path))
                {
                    // PE 可执行文件只按自解压归档识别，避免普通程序/安装器里夹带的数据被误触发。
                    archive = ArchiveDetect.SfxInfo(path) != null;
                }
                else
                {
                    var probe = EmbeddedArchive.Probe(path);
                    archive = probe != null && probe.Found;
                }
            }
            catch { archive = false; }
            contentCache[key] = new ContentEntry { Sig = sig, State = archive ? "yes" : "no" };
            return archive;
        }

        internal static bool FileLocked(string path)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    return false;
            }
            catch { return true; }
        }

        private SplitInspectResult ContentVolumeReport(string path, string sig)
        {
            var key = WatchStateStore.PathKey(path);
            ContentReportEntry entry;
            if (volumeMeta.TryGetValue(key, out entry) && entry.Sig == sig) return entry.Report;
            SplitInspectResult report = null;
            try { report = ArchiveDetect.InspectSplit(path); } catch { }
            volumeMeta[key] = new ContentReportEntry { Sig = sig, Report = report };
            return report;
        }

        private bool Candidate(string path)
        {
            if (WatchStateStore.IsInProgressPath(path)) return false;
            var name = Path.GetFileName(path);
            var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            if (TempFile(name, ext)) return false;
            var knownName = ArchiveName(name, ext);
            if (!knownName)
            {
                if (!ContentRecognitionEnabled()) return false;
                if (WatchContentExcludedExt(ext))
                {
                    // 普通 .exe 仍排除；只有 PE + 尾部归档的自解压可执行文件走内容识别。
                    if (!SfxWatchExt(ext) || ArchiveDetect.SfxCandidate(path) == null) return false;
                }
                string sig;
                try { sig = Stamp(path); } catch { return false; }
                if (ContentState(path, sig) == "no") return false;
            }
            return true;
        }

        private void RememberOutput(WatchStateFile state, string path, string time, bool tree = false)
        {
            if (string.IsNullOrEmpty(path)) return;
            if (!File.Exists(path) && !Directory.Exists(path)) return;
            var normalized = WatchStateStore.NormalizePath(path);
            if (normalized == "") return;
            var key = WatchStateStore.PathKey(normalized);
            // Never remember a watched folder root or one of its ancestors as an output:
            // that would hide every later download in the folder.
            foreach (var dir in WatchDirs)
            {
                var root = WatchStateStore.PathKey(dir);
                if (root != "" && WatchStateStore.PathIsUnder(root, key)) return;
            }
            var output = new WatchStateOutput { Path = normalized, Time = time };
            unsaved = state;
            state.Outputs[key] = output;
            try
            {
                if (Directory.Exists(path))
                {
                    if (tree)
                    {
                        output.Sig = WatchStateStore.OutputTreeSig;
                        return;
                    }
                    // Descendants get individual identities. Files added later are new downloads.
                    output.Sig = WatchStateStore.OutputIndexedSig;
                    foreach (var file in WalkDirectories(new[] { path }, true, true).SelectMany(files => files))
                        if (Candidate(file)) RememberOutput(state, file, time);
                }
                else if (File.Exists(path)) output.Sig = Stamp(path);
            }
            catch (Exception ex) { ScanError(path, ex); }
        }

        private void RememberOutputs(WatchStateFile state, ExtractionResult result, string time)
        {
            if (result == null) return;
            var paths = new HashSet<string>(result.LocalOutputs, StringComparer.OrdinalIgnoreCase);
            paths.UnionWith(result.Outputs);
            paths.UnionWith(result.WatchOwnedPaths);
            foreach (var copy in result.Copies) { paths.Add(copy.Source); paths.Add(copy.Path); }
            foreach (var path in paths) RememberOutput(state, path, time);
        }

        private bool IsOutput(WatchStateFile state, string path)
        {
            var key = WatchStateStore.PathKey(path);
            WatchStateOutput output;
            if (state.Outputs.TryGetValue(key, out output))
            {
                if (output.Sig == WatchStateStore.OutputTreeSig) return true;
                if (output.Sig == WatchStateStore.OutputIndexedSig) return true;
                var current = Stamp(path);
                if (output.Sig == "") { output.Sig = current; unsaved = state; }
                if (output.Sig == current) return true;
                // 保存旧签名，避免父目录在下一轮把用户替换的文件再次认作自身产物。
                return false;
            }
            // 旧记录只有根目录。首次发现其下成员时补齐签名。
            for (var parent = Path.GetDirectoryName(key); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
            {
                if (!state.Outputs.TryGetValue(parent, out output) || output == null) continue;
                if (output.Sig == WatchStateStore.OutputTreeSig) return true;
                if (output.Sig != "") continue;
                RememberOutput(state, path, output.Time);
                return true;
            }
            return false;
        }

        // tree 输出根目录（手动/右键/CLI 解压产物）整棵跳过，连后代新出现的文件也不再当下载。
        private static bool IsTreeOutput(WatchStateFile state, string path)
        {
            if (state == null) return false;
            var key = WatchStateStore.PathKey(path);
            WatchStateOutput output;
            if (state.Outputs.TryGetValue(key, out output) && output != null)
                return output.Sig == WatchStateStore.OutputTreeSig;
            for (var parent = Path.GetDirectoryName(key); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                if (state.Outputs.TryGetValue(parent, out output) && output != null
                    && output.Sig == WatchStateStore.OutputTreeSig) return true;
            return false;
        }

        private bool ForgetPathState(WatchStateFile state, string key)
        {
            var changed = false;
            if (state != null)
            {
                if (state.Items.Remove(key)) changed = true;
                if (state.Outputs.Remove(key))
                {
                    state.RemovedOutputs.Add(key);
                    changed = true;
                }
            }
            seen.Remove(key);
            contentCache.Remove(key);
            volumeMeta.Remove(key);
            noted.Remove(key);
            promptPending.Remove(key);
            promptInfo.Remove(key);
            return changed;
        }

        // 启动/扫描发现上次异常中断遗留的 .解压中 文件：不当作新包，恢复原名；
        // 原名已被新文件占用时安全另存为保留扩展名的唯一名称，并清理旧标记/缓存。
        private bool RecoverInProgressFile(WatchStateFile state, string file, WatchScanResult result)
        {
            var marked = WatchStateStore.NormalizePath(file);
            if (!File.Exists(marked) || Directory.Exists(marked)) return false;
            var original = WatchStateStore.StripInProgressSuffix(marked);
            if (string.IsNullOrEmpty(original) || original == marked) return false;
            var target = original;
            if (File.Exists(target) || Directory.Exists(target))
            {
                target = WatchStateStore.UniqueRecoverPath(original);
                Store.Log("发现遗留 .解压中 文件且原名已存在，已另存为: " + marked + " -> " + target);
            }
            try { File.Move(marked, target); }
            catch (Exception ex)
            {
                Store.Log("恢复遗留 .解压中 文件失败: " + marked + " / " + ex.Message);
                return false;
            }
            if (!File.Exists(target))
            {
                Store.Log("恢复遗留 .解压中 文件未生效: " + marked);
                return false;
            }
            Store.Log("恢复遗留 .解压中 文件: " + marked + " -> " + target);
            WatchStateStore.ShellNotifyRenamed(marked, target);
            ForgetPathState(state, WatchStateStore.PathKey(marked));
            ForgetPathState(state, WatchStateStore.PathKey(target));
            unsaved = state;
            result.Recovered.Add(target);
            return true;
        }

        private void Discover(WatchStateFile state, WatchScanResult result, DateTime now, IEnumerable<string> changed)
        {
            var full = changed == null;
            var roots = full ? WatchDirs : changed.Where(InScope).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (full) due.Clear();
            else foreach (var dir in changed) if (dir != null) due.Remove(dir);
            var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var scannedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ready = new List<PromptItem>();
            foreach (var files in WalkDirectories(roots, full && Config.GetBool("watchRecursive", true), false, state))
            {
                if (Interrupted) break;
                if (ExtractionBusy())
                {
                    ResumeAfterBusy();
                    break;
                }
                var candidates = new List<string>();
                foreach (var file in files)
                {
                    if (Interrupted) return;
                    try
                    {
                        if (WatchStateStore.IsInProgressPath(file)) RecoverInProgressFile(state, file, result);
                        else
                        {
                            scannedFiles.Add(WatchStateStore.PathKey(file));
                            if (!IsOutput(state, file) && Candidate(file)) candidates.Add(file);
                        }
                    }
                    catch (Exception ex) { ScanError(file, ex); }
                }
                if (candidates.Count == 0) continue;
                List<ArchiveDetect.VolumeGroup> groups;
                try
                {
                    groups = ArchiveDetect.BuildVolumeGroups(candidates, files);
                }
                catch (Exception ex) { ScanError(Path.GetDirectoryName(files[0]), ex); continue; }
                foreach (var group in groups)
                {
                    if (Interrupted) return;
                    if (ExtractionBusy())
                    {
                        ResumeAfterBusy();
                        break;
                    }
                    try
                    {
                        if (!active.Add(WatchStateStore.PathKey(group.First))) continue;
                        Inspect(state, result, now, group.ToVolumeSet(), group.First, group.Selected[0], ready);
                    }
                    catch (Exception ex) { ScanError(group.First, ex); }
                }
            }
            if (full && !Interrupted)
            {
                foreach (var key in seen.Keys.Where(k => !scannedFiles.Contains(k)).ToArray()) seen.Remove(key);
                foreach (var key in noted.Keys.Where(k => !File.Exists(k)).ToArray()) noted.Remove(key);
                foreach (var key in promptPending.Keys.Where(k => !File.Exists(k)).ToArray())
                {
                    promptPending.Remove(key);
                    promptInfo.Remove(key);
                }
            }
            if (!Interrupted && !Config.GetBool("watchAuto", false) && ready.Count > 0)
                ShowPrompt(state, result, ready, now);
        }

        private WatchVolumeContext BuildVolumeContext(VolumeSet group, string first, string signature)
        {
            var members = new List<string>();
            if (group != null && group.Volumes != null)
                foreach (var path in group.Volumes)
                    if (!string.IsNullOrEmpty(path) && File.Exists(path)
                        && !members.Contains(path, StringComparer.OrdinalIgnoreCase)) members.Add(path);
            if (File.Exists(first) && !members.Contains(first, StringComparer.OrdinalIgnoreCase)) members.Insert(0, first);
            if (members.Count == 0) members.Add(first);
            SplitInspectResult report = null;
            try { report = ArchiveDetect.InspectSplit(first); } catch { }
            return new WatchVolumeContext
            {
                First = first, Sig = signature, Members = members, Report = report
            };
        }

        private void ShowPrompt(WatchStateFile state, WatchScanResult result, List<PromptItem> ready, DateTime now)
        {
            var items = new List<PromptItem>();
            foreach (var item in ready)
            {
                var key = WatchStateStore.PathKey(item.Path);
                string pendingSig;
                if (promptPending.TryGetValue(key, out pendingSig) && pendingSig == item.Sig) continue;
                if (!File.Exists(item.Path)) continue;
                if (!items.Any(i => string.Equals(i.Path, item.Path, StringComparison.OrdinalIgnoreCase))) items.Add(item);
            }
            if (items.Count == 0) return;
            foreach (var item in items)
            {
                var key = WatchStateStore.PathKey(item.Path);
                promptPending[key] = item.Sig;
                promptInfo[key] = item;
            }
            FlowTrace.SetStep("watch-prompt", "执行中");
            FlowTrace.SetMeta("发现 " + items.Count + " 个可处理的压缩包");
            foreach (var item in items)
                if (!result.Prompted.Contains(item.Path)) result.Prompted.Add(item.Path);
            var paths = items.Select(i => i.Path).ToList();
            var english = English;
            var trayMessage = english ? (paths.Count + " archives ready to extract") : ("发现 " + paths.Count + " 个可解压的压缩包");
            Emit("prompt", paths[0], trayMessage, true, "", "", null, paths);
            FlowTrace.SetStep("watch-prompt", "完成");
            FlowTrace.SetMeta("等待确认解压");
        }

        private void Inspect(WatchStateFile state, WatchScanResult result, DateTime now, VolumeSet group, string first, string selected,
            List<PromptItem> ready)
        {
            if (ExtractionBusy())
            {
                ResumeAfterBusy();
                return;
            }
            var key = WatchStateStore.PathKey(first);
            var members = new HashSet<string>(group.Volumes, StringComparer.OrdinalIgnoreCase);
            if (group.FirstExists) members.Add(first);
            foreach (var member in members)
            {
                if (!File.Exists(member)) continue;
                if ((File.GetAttributes(member) & FileAttributes.ReparsePoint) != 0 || IsOutput(state, member)) return;
            }
            if (!group.Complete)
            {
                foreach (var member in members)
                {
                    if (File.Exists(member) && FileLocked(member))
                    {
                        FlowTrace.SetStep("watch-stable", "等待");
                        FlowTrace.SetMeta("等待文件占用释放: " + Path.GetFileName(first));
                        Schedule(first, DateTime.UtcNow.AddMilliseconds(500));
                        return;
                    }
                }
                seen.Remove(key);
                var reason = group.Reason;
                if (string.IsNullOrEmpty(reason))
                    reason = "分卷还没到齐：" + ArchiveDetect.JoinNames(group.Missing.Concat(group.Zero).ToList());
                FlowTrace.SetStep("watch-pending-volumes", "执行中");
                RecordPending(group, selected, now, reason);
                FlowTrace.SetStep("watch-pending-volumes", "完成");
                FlowTrace.SetMeta("分卷暂存: " + Path.GetFileName(first));
                result.Pending.Add(first);
                return;
            }
            var ext = Path.GetExtension(first).TrimStart('.').ToLowerInvariant();
            var name = Path.GetFileName(first);
            var knownName = ArchiveName(name, ext);
            if (knownName && group.Kind != "zip-split" && !ArchiveDetect.IsArchiveFile(first)) return;
            var signature = GroupSignature(members);
            WatchStateItem previous;
            if (state.Items.TryGetValue(key, out previous) && Completed(state, previous, signature))
            {
                seen.Remove(key);
                return;
            }
            SeenInfo info;
            if (!seen.TryGetValue(key, out info) || info.Sig != signature)
                seen[key] = info = new SeenInfo { Sig = signature, Since = now };
            var readyTime = info.Since.AddSeconds(WatchStateStore.ClampWatchSeconds(Config.Get("watchStable")));
            FlowTrace.SetStep("watch-stable", "执行中");
            if (now < readyTime)
            {
                FlowTrace.SetStep("watch-stable", "等待");
                FlowTrace.SetMeta("等待稳定: " + Path.GetFileName(first));
                Schedule(first, readyTime.ToUniversalTime());
                return;
            }
            FlowTrace.SetStep("watch-stable", "完成");
            if (Interrupted || !StillCurrent() || signature != GroupSignature(members)) return;
            if (FileLocked(first))
            {
                FlowTrace.SetStep("watch-stable", "等待");
                FlowTrace.SetMeta("等待文件占用释放: " + Path.GetFileName(first));
                Schedule(first, DateTime.UtcNow.AddMilliseconds(500));
                return;
            }
            if (!knownName)
            {
                var contentState = ContentState(first, signature);
                if (contentState == "no") { seen.Remove(key); return; }
                if (contentState == "pending" && !ProbeContentArchive(first, signature))
                {
                    seen.Remove(key);
                    return;
                }
                try
                {
                    var locked = FileLocked(first);
                    if (locked) return;
                }
                catch { }
            }
            else if (group.Kind == "single")
            {
                // 文件名看起来是单卷时，再按内容判断是否其实是分卷成员。
                var report = ContentVolumeReport(first, signature);
                if (report != null && report.IsVolume)
                {
                    if (!report.Complete)
                    {
                        RecordPendingReport(report, first, "", now);
                        result.Pending.Add(first);
                        seen.Remove(key);
                        return;
                    }
                    if (!string.IsNullOrEmpty(report.First) && File.Exists(report.First)
                        && !string.Equals(WatchStateStore.PathKey(report.First), key, StringComparison.OrdinalIgnoreCase))
                        return;
                }
            }
            if (!Config.GetBool("watchAuto", false))
            {
                FlowTrace.SetStep("watch-prompt", "执行中");
                FlowTrace.SetMeta("发现可处理项: " + name);
                string pendingSig;
                if (promptPending.TryGetValue(key, out pendingSig) && pendingSig == signature)
                {
                    return;
                }
                if (promptPending.ContainsKey(key)) promptPending.Remove(key);
                ready.Add(new PromptItem { Path = first, Sig = signature, Volume = BuildVolumeContext(group, first, signature) });
            }
            else
            {
                ExtractOne(state, first, signature, now, result, BuildVolumeContext(group, first, signature), false);
            }
        }
    }
}
