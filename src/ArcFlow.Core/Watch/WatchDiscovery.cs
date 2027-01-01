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
        private readonly Dictionary<string, DateTime> due = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Func<string, string[]> listFiles;
        private readonly Dictionary<string, string> scanErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> scanErrorHits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal IEnumerable<string> DueDirectories(DateTime now)
        {
            return due.Where(p => p.Value <= now).Select(p => p.Key).ToArray();
        }

        internal int NextDelay(int maximum)
        {
            if (due.Count == 0) return maximum;
            return (int)Math.Max(0, Math.Min(maximum, Math.Ceiling((due.Values.Min() - DateTime.UtcNow).TotalMilliseconds)));
        }

        private void Schedule(string path, DateTime when)
        {
            var dir = Path.GetDirectoryName(path);
            DateTime old;
            if (!due.TryGetValue(dir, out old) || when < old) due[dir] = when;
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

        private IEnumerable<string[]> WalkDirectories(IEnumerable<string> roots, bool recursive, bool outputs)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dirs = new Stack<string>(roots.Reverse());
            while (dirs.Count != 0)
            {
                if (!outputs && Interrupted) yield break;
                var dir = dirs.Pop();
                if (!visited.Add(dir)) continue;
                if (WatchStateStore.IsArcFlowStagingPath(dir)) continue;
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
                            if (!WatchStateStore.IsArcFlowStagingName(Path.GetFileName(sub))) dirs.Push(sub);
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
            var f = new FileInfo(path);
            return f.Length + "|" + f.LastWriteTimeUtc.Ticks + "|" + f.CreationTimeUtc.Ticks;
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
            if (item.Status != "done" && item.Status != "failed" && item.Status != "prompted" && item.Status != "partial")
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

        private bool Candidate(string path)
        {
            var ext = Path.GetExtension(path).TrimStart('.');
            return ArchiveExtensions.IsArchiveExt(ext, extensions) ||
                Regex.IsMatch(ext, @"^(?:[rz]\d{2,4}|\d{3,6})$", RegexOptions.IgnoreCase);
        }

        private void RememberOutput(WatchStateFile state, string path, string time)
        {
            if (string.IsNullOrEmpty(path)) return;
            var key = WatchStateStore.PathKey(path);
            var output = new WatchStateOutput { Path = path, Time = time };
            unsaved = state;
            state.Outputs[key] = output;
            try
            {
                if (Directory.Exists(path))
                {
                    // Descendants get individual identities. Files added later are new downloads.
                    output.Sig = "indexed";
                    foreach (var file in WalkDirectories(new[] { path }, true, true).SelectMany(files => files))
                        if (Candidate(file)) RememberOutput(state, file, time);
                }
                else if (File.Exists(path)) output.Sig = Stamp(path);
            }
            catch (Exception ex) { ScanError(path, ex); }
        }

        private void RememberOutputs(WatchStateFile state, ExtractionResult result, string time)
        {
            var paths = new HashSet<string>(result.LocalOutputs, StringComparer.OrdinalIgnoreCase);
            paths.UnionWith(result.Outputs);
            foreach (var copy in result.Copies) { paths.Add(copy.Source); paths.Add(copy.Path); }
            foreach (var path in paths) RememberOutput(state, path, time);
        }

        private bool IsOutput(WatchStateFile state, string path)
        {
            var key = WatchStateStore.PathKey(path);
            WatchStateOutput output;
            if (state.Outputs.TryGetValue(key, out output))
            {
                var current = Stamp(path);
                if (output.Sig == "") { output.Sig = current; unsaved = state; }
                if (output.Sig == current) return true;
                // 保存旧签名，避免父目录在下一轮把用户替换的文件再次认作自身产物。
                return false;
            }
            // 旧记录只有根目录。首次发现其下成员时补齐签名。
            for (var parent = Path.GetDirectoryName(key); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
            {
                if (!state.Outputs.TryGetValue(parent, out output) || (output.Sig != "" && output.Sig != "tree")) continue;
                RememberOutput(state, path, output.Time);
                return true;
            }
            return false;
        }

        private void RecoverMarked(WatchStateFile state, string file, WatchScanResult result)
        {
            var target = WatchStateStore.StripInProgressSuffix(file);
            var key = WatchStateStore.PathKey(target);
            WatchStateItem item;
            if (!state.Items.TryGetValue(key, out item) || item.Status != "marked" || item.Sig != Stamp(file)) return;
            if (File.Exists(target) || Directory.Exists(target)) return;
            File.Move(file, target);
            state.Items.Remove(key);
            unsaved = state;
            result.Recovered.Add(target);
            Store.Log("恢复已登记的解压中文件：" + target);
        }

        private void Discover(WatchStateFile state, WatchScanResult result, DateTime now, IEnumerable<string> changed)
        {
            var full = changed == null;
            var roots = full ? WatchDirs : changed.Where(InScope).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (full) due.Clear();
            else foreach (var dir in changed) if (dir != null) due.Remove(dir);
            var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var files in WalkDirectories(roots, full && Config.GetBool("watchRecursive", true), false))
            {
                if (Interrupted) break;
                var candidates = new List<string>();
                foreach (var file in files)
                {
                    if (Interrupted) return;
                    try
                    {
                        if (WatchStateStore.IsInProgressPath(file)) RecoverMarked(state, file, result);
                        else if (Candidate(file) && !IsOutput(state, file)) candidates.Add(file);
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
                    try
                    {
                        if (!active.Add(WatchStateStore.PathKey(group.First))) continue;
                        Inspect(state, result, now, group.ToVolumeSet(), group.First, group.Selected[0]);
                    }
                    catch (Exception ex) { ScanError(group.First, ex); }
                }
            }
            if (full && !Interrupted)
                foreach (var key in seen.Keys.Where(k => !active.Contains(k)).ToArray()) seen.Remove(key);
        }

        private void Inspect(WatchStateFile state, WatchScanResult result, DateTime now, VolumeSet group, string first, string selected)
        {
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
            if (group.Kind != "zip-split" && !ArchiveDetect.IsArchiveFile(first)) return;
            CompletePending(first);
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
            var ready = info.Since.AddSeconds(WatchStateStore.ClampWatchSeconds(Config.Get("watchStable")));
            FlowTrace.SetStep("watch-stable", "执行中");
            if (now < ready)
            {
                FlowTrace.SetStep("watch-stable", "等待");
                FlowTrace.SetMeta("等待稳定: " + Path.GetFileName(first));
                Schedule(first, ready.ToUniversalTime());
                return;
            }
            FlowTrace.SetStep("watch-stable", "完成");
            if (Interrupted || !StillCurrent() || signature != GroupSignature(members)) return;
            if (!Config.GetBool("watchAuto", false))
            {
                FlowTrace.SetStep("watch-prompt", "执行中");
                FlowTrace.SetMeta("可以解压: " + Path.GetFileName(first));
                var message = "可以解压：" + Path.GetFileName(first);
                Record(state, first, signature, now, "prompted", "可以解压", "", "", "");
                result.Prompted.Add(first);
                Emit("prompt", first, message, true, "");
                FlowTrace.SetStep("watch-prompt", "完成");
                FlowTrace.SetMeta("等待下一次扫描");
            }
            else ExtractOne(state, first, signature, now, result);
        }
    }
}
