using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Passwords;

namespace ArcFlow.Core.Watch
{
    public sealed class WatchScanResult
    {
        public List<string> Processed = new List<string>();
        public List<string> Failed = new List<string>();
        public List<string> Pending = new List<string>();
        public List<string> Recovered = new List<string>();
        public List<ExtractionResult> Results = new List<ExtractionResult>();
    }

    /// <summary>
    /// SmartZip 4.16 下载监视扫描/调度核心的基础迁移。
    /// 运行状态（seen/state/pending）归实例持有，不依赖全局 this。
    /// </summary>
    public sealed class WatchServiceCore
    {
        private sealed class SeenInfo
        {
            public string Sig = "";
            public DateTime Since;
        }

        public readonly ConfigSnapshot Config;
        public readonly WatchStateStore Store;
        public readonly List<string> WatchDirs;
        public readonly string SevenZipExe;
        private readonly Dictionary<string, SeenInfo> seen = new Dictionary<string, SeenInfo>(StringComparer.Ordinal);
        private PendingVolumesStore pending;

        public WatchServiceCore(ConfigSnapshot config, string dataDir, string sevenZipExe)
        {
            Config = config;
            SevenZipExe = sevenZipExe;
            WatchDirs = WatchStateStore.WatchDirsFromConfig(config);
            Store = new WatchStateStore(dataDir, WatchDirs);
        }

        private string WatchAuto { get { return Config.GetBool("watchAuto", false) ? "1" : "0"; } }

        private string GroupSig(VolumeSet vol)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var vp in vol.Volumes)
            {
                try
                {
                    var fi = new FileInfo(vp);
                    sb.Append(vp.ToLowerInvariant()).Append('|').Append(fi.Length).Append('|')
                      .Append(fi.LastWriteTime.ToString("yyyyMMddHHmmss")).Append('\n');
                }
                catch { }
            }
            foreach (var name in vol.Missing) sb.Append("missing|").Append(name.ToLowerInvariant()).Append('\n');
            return sb.ToString();
        }

        private static string ItemSig(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                return fi.Length + "|" + fi.LastWriteTime.ToString("yyyyMMddHHmmss");
            }
            catch { return ""; }
        }

        private void EnsurePending()
        {
            if (pending == null) pending = WatchVolumes.Load(Store);
        }

        private void RecordPending(VolumeSet vol, string selected, DateTime now)
        {
            EnsurePending();
            var first = vol.First;
            var entry = pending.Entries.FirstOrDefault(e => string.Equals(WatchStateStore.PathKey(e.First), WatchStateStore.PathKey(first), StringComparison.OrdinalIgnoreCase));
            var timeText = now.ToString("yyyy-MM-dd HH:mm:ss");
            if (entry == null)
            {
                entry = new PendingVolumeEntry
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Dir = Path.GetDirectoryName(first) ?? "",
                    BaseName = Path.GetFileNameWithoutExtension(first),
                    Format = "", Kind = vol.Kind, First = first,
                    Created = timeText, Updated = timeText,
                    Reason = "分卷还没到齐：" + ArchiveDetect.JoinNames(vol.Missing)
                };
                pending.Entries.Add(entry);
            }
            entry.Updated = timeText;
            entry.Reason = "分卷还没到齐：" + ArchiveDetect.JoinNames(vol.Missing);
            entry.Members = new List<string>(vol.Volumes);
            var sources = new List<string>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            WatchVolumes.PathListAdd(sources, seenPaths, selected);
            entry.Sources = sources;
            entry.Seed = entry.Members.Count > 0 ? entry.Members[0] : entry.First;
            WatchVolumes.Save(Store, pending);
        }

        private void CompletePending(string first, DateTime now)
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
            if (changed) WatchVolumes.Save(Store, pending);
        }

        public WatchScanResult ScanOnce(DateTime now)
        {
            var result = new WatchScanResult();
            Store.EnsureDir();
            var state = Store.LoadWatchState();
            if (Store.PruneWatchState(state) > 0) Store.SaveWatchState(state);
            var groups = new Dictionary<string, KeyValuePair<VolumeSet, string>>(StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();
            foreach (var dir in WatchDirs)
            {
                if (!Directory.Exists(dir)) continue;
                IEnumerable<string> files;
                try
                {
                    files = Directory.GetFiles(dir, "*", Config.GetBool("watchRecursive", true) ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly);
                }
                catch { continue; }
                foreach (var file in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    var name = Path.GetFileName(file);
                    if (WatchStateStore.IsInProgressPath(name))
                    {
                        var stripped = WatchStateStore.StripInProgressSuffix(file);
                        var target = (!File.Exists(stripped) && !Directory.Exists(stripped))
                            ? stripped : WatchStateStore.UniqueRecoverPath(stripped);
                        if (File.Exists(target) || Directory.Exists(target))
                            target = WatchStateStore.UniqueRecoverPath(stripped);
                        try
                        {
                            File.Move(file, target);
                            Store.Log("恢复遗留的解压中文件: " + file + " -> " + target);
                            result.Recovered.Add(target);
                        }
                        catch { }
                        continue;
                    }
                    var ext = Path.GetExtension(file).TrimStart('.').ToLowerInvariant();
                    if (!ArchiveExtensions.IsArchiveExt(ext)) continue;
                    var vol = ArchiveDetect.GroupInfo(file);
                    var first = !string.IsNullOrEmpty(vol.First) ? vol.First : file;
                    var key = WatchStateStore.PathKey(first);
                    if (!groups.ContainsKey(key))
                    {
                        groups[key] = new KeyValuePair<VolumeSet, string>(vol, file);
                        order.Add(key);
                    }
                    else if (vol.Missing.Count > 0)
                    {
                        // 后续卷可能补全信息；保留合并后的信息。
                        var old = groups[key];
                        if (old.Key.Missing.Count > vol.Missing.Count)
                            groups[key] = new KeyValuePair<VolumeSet, string>(vol, old.Value);
                    }
                }
            }

            EnsurePending();
            foreach (var key in order)
            {
                var item = groups[key];
                var vol = item.Key;
                var selected = item.Value;
                var first = !string.IsNullOrEmpty(vol.First) ? vol.First : selected;
                if (!vol.FirstExists || vol.Missing.Count > 0)
                {
                    if (!string.IsNullOrEmpty(vol.First))
                    {
                        RecordPending(vol, selected, now);
                        result.Pending.Add(first);
                    }
                    continue;
                }
                if (vol.Zero.Count > 0)
                {
                    var names = vol.Zero.Select(Path.GetFileName).ToList();
                    var reason = "分卷为空（可能还没下载完整）：" + ArchiveDetect.JoinNames(names);
                    ProcessFailure(state, first, first, ItemSig(first), reason, now, result, false);
                    continue;
                }
                if (!ArchiveDetect.IsArchiveFile(vol.First))
                {
                    // 非压缩包内容：静默跳过，和监视候选识别一致。
                    continue;
                }
                var sig = GroupSig(vol);
                SeenInfo info;
                if (!seen.TryGetValue(key, out info) || info.Sig != sig)
                {
                    seen[key] = new SeenInfo { Sig = sig, Since = now };
                    continue;
                }
                var stableSeconds = WatchStateStore.ClampWatchSeconds(Config.Get("watchStable"));
                if ((now - info.Since).TotalSeconds < stableSeconds) continue;

                WatchStateItem existing;
                if (state.Items.TryGetValue(WatchStateStore.PathKey(first), out existing)
                    && existing.Sig == ItemSig(first)
                    && (existing.Status == "done" || existing.Status == "failed" || existing.Status == "prompted"))
                    continue;
                if (WatchAuto != "1") continue;

                ExtractOne(state, vol, first, now, result);
            }
            Store.SaveWatchState(state);
            if (pending != null) WatchVolumes.Save(Store, pending);
            return result;
        }

        private void ProcessFailure(WatchStateFile state, string source, string path, string sig, string reason, DateTime now, WatchScanResult result, bool appendRecord)
        {
            var timeText = now.ToString("yyyy-MM-dd HH:mm:ss");
            state.Items[WatchStateStore.PathKey(path)] = new WatchStateItem
            {
                Path = path, Sig = sig, Status = "failed", Time = timeText, Output = ""
            };
            Store.Log("自动解压失败: " + path + " / " + reason);
            if (appendRecord)
                Store.AppendRecord(timeText, path, Path.GetFileName(path), Store.SourceDir(path), "失败", reason, "", SilentMode(), "");
            result.Failed.Add(path);
        }

        private void ExtractOne(WatchStateFile state, VolumeSet vol, string first, DateTime now, WatchScanResult result)
        {
            var timeText = now.ToString("yyyy-MM-dd HH:mm:ss");
            Store.Log("开始自动解压: " + first);
            var targetDir = Config.ResolvePath("targetDir");
            if (string.IsNullOrEmpty(targetDir)) targetDir = Path.GetDirectoryName(first) ?? "";
            try { if (targetDir != "" && !Directory.Exists(targetDir)) Directory.CreateDirectory(targetDir); } catch { }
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
                RulesOn = true
            };
            var extracted = ExtractionService.Extract(request);
            result.Results.Add(extracted);
            var sig = ItemSig(first);
            var outPath = extracted.Outputs.Count > 0 ? extracted.Outputs[0] : "";
            if (extracted.Success)
            {
                state.Items[WatchStateStore.PathKey(first)] = new WatchStateItem
                {
                    Path = first, Sig = sig, Status = "done", Time = timeText, Output = outPath
                };
                foreach (var output in extracted.Outputs)
                    state.Outputs[WatchStateStore.PathKey(output)] = new WatchStateOutput { Path = output, Time = timeText };
                Store.Log("自动解压完成: " + first);
                Store.AppendRecord(timeText, first, Path.GetFileName(first), Store.SourceDir(first), "已解压", "", outPath, SilentMode(), "");
                CompletePending(first, now);
                result.Processed.Add(first);
            }
            else
            {
                var reason = extracted.Errors.Count > 0 ? extracted.Errors[0].Message : "解压失败";
                state.Items[WatchStateStore.PathKey(first)] = new WatchStateItem
                {
                    Path = first, Sig = sig, Status = "failed", Time = timeText, Output = ""
                };
                Store.Log("自动解压失败: " + first + " / " + reason);
                Store.AppendRecord(timeText, first, Path.GetFileName(first), Store.SourceDir(first), "失败", reason, "", SilentMode(), "");
                result.Failed.Add(first);
            }
        }

        private string SilentMode()
        {
            var value = Config.Get("watchSilent");
            if (string.IsNullOrEmpty(value)) return "静默后台";
            var silent = Config.GetBool("watchSilent", true);
            return silent ? "静默后台" : "展示解压流程";
        }

        public WatchStateFile LoadState()
        {
            return Store.LoadWatchState();
        }
    }
}
