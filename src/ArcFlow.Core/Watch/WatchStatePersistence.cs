using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using ArcFlow.Core.Config;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Watch
{
    public sealed class WatchStateItem
    {
        public string Path = "";
        public string Sig = "";
        public string Status = "";
        public string Time = "";
        public string Output = "";
    }

    public sealed class WatchStateOutput
    {
        public string Sig = "";
        public string Path = "";
        public string Time = "";
    }

    public sealed class WatchStateFile
    {
        public Dictionary<string, WatchStateItem> Items = new Dictionary<string, WatchStateItem>(StringComparer.Ordinal);
        public Dictionary<string, WatchStateOutput> Outputs = new Dictionary<string, WatchStateOutput>(StringComparer.Ordinal);
        // 本次扫描主动移除的输出（恢复路径标记等），回写时不得再从磁盘旧快照合并回来。
        public HashSet<string> RemovedOutputs = new HashSet<string>(StringComparer.Ordinal);
    }

    public sealed class WatchProgressInfo
    {
        public bool Active;
        public string Phase = "";
        public string Source = "";
        public string Current = "";
        public int Layer;
        public List<string> Chain = new List<string>();
        public string Updated = "";
    }

    public sealed partial class WatchStateStore
    {
        public const string OutputTreeSig = "tree";
        public const string OutputIndexedSig = "indexed";

        public static string PathStamp(string path)
        {
            var info = new FileInfo(path);
            return info.Length + "|" + info.LastWriteTimeUtc.Ticks + "|" + info.CreationTimeUtc.Ticks;
        }

        public static int ClampWatchSeconds(string value)
        {
            int v;
            if (!int.TryParse((value ?? "").Trim(), out v) || v == 0) v = 15;
            if (v < 3) return 3;
            if (v > 3600) return 3600;
            return v;
        }

        public static List<string> WatchDirsFromConfig(ConfigSnapshot config)
        {
            var dirs = new List<string>();
            if (config == null) return dirs;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries = new SortedDictionary<int, string>();
            var present = false;
            var current = "";
            foreach (var line in SplitLines(config.ToText()))
            {
                var sec = Regex.Match(line, "^\\s*\\[(.*?)\\]\\s*$");
                if (sec.Success)
                {
                    current = sec.Groups[1].Value.Trim().ToLowerInvariant();
                    continue;
                }
                if (current != "watchdirs") continue;
                var m = Regex.Match(line, "(?i)^\\s*(\\d+)\\s*=(.*)$");
                if (m.Success)
                {
                    present = true;
                    int number;
                    int.TryParse(m.Groups[1].Value, out number);
                    entries[number] = m.Groups[2].Value.Trim(' ', '\t');
                }
            }
            if (present)
            {
                foreach (var kv in entries) AddWatchDir(dirs, seen, config, kv.Value);
            }
            else AddWatchDir(dirs, seen, config, config.Get("set", "watchDir"));
            return dirs;
        }

        private static void AddWatchDir(List<string> dirs, HashSet<string> seen, ConfigSnapshot config, string raw)
        {
            if (PathUtil.TrimPathText(raw) == "") return;
            var path = NormalizePath(config.ResolvePathValue(raw));
            if (path == "") return;
            var key = PathKey(path);
            if (!seen.Add(key)) return;
            dirs.Add(path);
        }

        public static string JoinWatchDirs(IEnumerable<string> dirs, string separator = "；")
        {
            var text = "";
            if (dirs == null) return "";
            foreach (var dir in dirs)
                text += (text != "" ? separator : "") + dir;
            return text;
        }

        private static WatchStateFile ParseWatchState(string text)
        {
            var state = new WatchStateFile();
            if (string.IsNullOrEmpty(text)) return state;
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
            foreach (var line in SplitLines(text))
            {
                var fields = line.Split('\t');
                if (fields.Length >= 6 && fields[0] == "item")
                {
                    var itemPath = NormalizePath(CacheCodec.Decode(fields[1]));
                    if (itemPath == "") continue;
                    state.Items[PathKey(itemPath)] = new WatchStateItem
                    {
                        Path = itemPath, Sig = fields[2], Status = fields[3], Time = fields[4],
                        Output = CacheCodec.Decode(fields[5])
                    };
                }
                else if (fields.Length >= 3 && fields[0] == "output")
                {
                    var outputPath = NormalizePath(CacheCodec.Decode(fields[1]));
                    if (outputPath == "") continue;
                    state.Outputs[PathKey(outputPath)] = new WatchStateOutput
                    {
                        Path = outputPath, Time = fields[2], Sig = fields.Length > 3 ? fields[3] : ""
                    };
                }
            }
            return state;
        }

        private static string SerializeWatchState(WatchStateFile state)
        {
            // 历史记录可裁剪，仍有效的去重及产物依据不可截断。
            var text = new StringBuilder("version\t1\n");
            foreach (var item in state.Items.Values)
                text.Append("item\t").Append(CacheCodec.Encode(NormalizePath(item.Path))).Append('\t')
                    .Append(item.Sig).Append('\t').Append(item.Status).Append('\t').Append(item.Time)
                    .Append('\t').Append(CacheCodec.Encode(item.Output ?? "")).Append('\n');
            foreach (var output in state.Outputs.Values)
                text.Append("output\t").Append(CacheCodec.Encode(NormalizePath(output.Path))).Append('\t')
                    .Append(output.Time).Append('\t').Append(output.Sig).Append('\n');
            return text.ToString();
        }

        private static string ReadStateTextUnlocked(string path)
        {
            try { return File.ReadAllText(path, new UTF8Encoding(false)); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private WatchStateFile ReadStateUnlocked()
        {
            var text = ReadStateTextUnlocked(StatePath);
            return text == null ? new WatchStateFile() : ParseWatchState(text);
        }

        public WatchStateFile LoadWatchState()
        {
            var path = StatePath;
            string text;
            try { text = ConfigFileLock.WithLock(path, () => ReadStateTextUnlocked(path)); }
            catch (FileNotFoundException) { return new WatchStateFile(); }
            catch (DirectoryNotFoundException) { return new WatchStateFile(); }
            return text == null ? new WatchStateFile() : ParseWatchState(text);
        }

        public void SaveWatchState(WatchStateFile state)
        {
            if (state == null) return;
            if (EnsureDir() == "") throw new IOException("无法保存监视状态");
            // 状态文件写失败必须报告给扫描器，不能把内存中尚未落盘的签名当作已提交。
            ConfigFileLock.WithLock(StatePath, () =>
            {
                // 保留其它进程（手动/右键/CLI/设置任务解压）在本快照载入后登记的输出台账，
                // 避免监听器回写时把它们覆盖掉。
                var disk = ReadStateUnlocked();
                foreach (var kv in disk.Outputs)
                {
                    if (state.Outputs.ContainsKey(kv.Key) || kv.Value == null
                        || state.RemovedOutputs.Contains(kv.Key)) continue;
                    var path = NormalizePath(kv.Value.Path);
                    if (path == "" || DefinitelyMissing(path)) continue;
                    state.Outputs[kv.Key] = kv.Value;
                }
                FileIo.WriteTextAtomic(StatePath, SerializeWatchState(state));
                state.RemovedOutputs.Clear();
            });
        }

        /// <summary>跨进程合并输出台账（读改写在同一文件锁内完成），返回新增/更新的条目数。</summary>
        public int MergeOutputs(IEnumerable<WatchStateOutput> outputs)
        {
            if (outputs == null) return 0;
            var list = new List<WatchStateOutput>();
            foreach (var output in outputs)
            {
                if (output == null) continue;
                var normalized = NormalizePath(output.Path);
                if (normalized == "" || (!File.Exists(normalized) && !Directory.Exists(normalized))) continue;
                list.Add(new WatchStateOutput
                {
                    Path = normalized,
                    Time = string.IsNullOrEmpty(output.Time) ? DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") : output.Time,
                    Sig = output.Sig ?? ""
                });
            }
            if (list.Count == 0 || EnsureDir() == "") return 0;
            var changed = 0;
            ConfigFileLock.WithLock(StatePath, () =>
            {
                var state = ReadStateUnlocked();
                foreach (var output in list)
                {
                    var key = PathKey(output.Path);
                    WatchStateOutput existing;
                    if (state.Outputs.TryGetValue(key, out existing) && existing != null)
                    {
                        if (existing.Sig == OutputTreeSig) continue;
                        if (existing.Sig == output.Sig && output.Sig != OutputTreeSig) continue;
                    }
                    state.Outputs[key] = output;
                    changed++;
                }
                if (changed > 0) WatchWriteTextAtomic(StatePath, SerializeWatchState(state));
            });
            return changed;
        }

        private static bool DefinitelyMissing(string path)
        {
            try { File.GetAttributes(path); return false; }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            // 无权访问、网络中断及暂时 I/O 错误不能证明文件已删除。
            catch { return false; }
        }

        public bool PathUnavailable(string path, List<KeyValuePair<string, bool>> dirs)
        {
            if (string.IsNullOrEmpty(path)) return false;
            path = NormalizePath(path);
            if (Regex.IsMatch(path, "^[a-zA-Z]:\\\\"))
            {
                if (!Directory.Exists(path.Substring(0, 3))) return true;
            }
            else if (path.StartsWith("\\\\", StringComparison.Ordinal))
            {
                var rest = path.Substring(2);
                var pos = rest.IndexOf('\\');
                if (pos > 0)
                {
                    var server = "\\\\" + rest.Substring(0, pos);
                    if (!Directory.Exists(server)) return true;
                }
            }
            var low = PathKey(path);
            foreach (var dir in dirs)
            {
                if (!dir.Value && PathIsUnder(low, dir.Key)) return true;
            }
            return false;
        }

        public int PruneWatchState(WatchStateFile state)
        {
            if (state == null) return 0;
            var dirs = new List<KeyValuePair<string, bool>>();
            foreach (var dir in WatchDirs)
                dirs.Add(new KeyValuePair<string, bool>(PathKey(dir), Directory.Exists(dir)));
            var removed = 0;
            foreach (var kv in state.Items.ToArray())
            {
                var item = kv.Value;
                if (item.Status == "skipped")
                {
                    state.Items.Remove(kv.Key);
                    removed++;
                    continue;
                }
                var path = item.Path != "" ? NormalizePath(item.Path) : "";
                if (path != "" && (!DefinitelyMissing(path) ||
                    (item.Status == "marked" && !DefinitelyMissing(path + InProgressSuffix())))) continue;
                if (path != "" && PathUnavailable(path, dirs)) continue;
                state.Items.Remove(kv.Key);
                removed++;
            }
            foreach (var kv in state.Outputs.ToArray())
            {
                var output = kv.Value;
                var path = output.Path != "" ? NormalizePath(output.Path) : "";
                if (path != "" && !DefinitelyMissing(path)) continue;
                if (path != "" && PathUnavailable(path, dirs)) continue;
                state.Outputs.Remove(kv.Key);
                state.RemovedOutputs.Add(kv.Key);
                removed++;
            }
            return removed;
        }

        public static string ProgressEncode(string text)
        {
            return CacheCodec.Encode(text ?? "").Replace("|", "%7C");
        }

        public static string ProgressDecode(string text)
        {
            return CacheCodec.Decode((text ?? "").Replace("%7C", "|"));
        }

        public static string ChainArrowText(IEnumerable<string> chain)
        {
            var text = "";
            if (chain == null) return "";
            foreach (var name in chain)
                text += (text != "" ? " → " : "") + name;
            return text;
        }

        /// <summary>监视记录/详情里的完整链路：a.rar → b.rar → 产物（只在 watchShowChain 开启时写入）。</summary>
        public static string ChainRecordText(IEnumerable<string> chainLayers, string outputPath = "")
        {
            var layers = chainLayers != null ? new List<string>(chainLayers) : new List<string>();
            var text = ChainArrowText(layers);
            if (!string.IsNullOrEmpty(outputPath))
            {
                var outName = Path.GetFileName(outputPath);
                if (!string.IsNullOrEmpty(outName))
                {
                    var lastLayer = layers.Count > 0 ? layers[layers.Count - 1] : "";
                    if (string.IsNullOrEmpty(lastLayer)
                        || !string.Equals(lastLayer, outName, StringComparison.OrdinalIgnoreCase))
                        text += (text != "" ? " → " : "") + outName;
                }
            }
            return text;
        }

        public void WriteProgress(bool active, string phase, string sourceName, string currentName, int layer, IEnumerable<string> chain)
        {
            if (EnsureDir() == "") return;
            var chainText = "";
            if (chain != null)
                foreach (var name in chain)
                    chainText += (chainText != "" ? "|" : "") + ProgressEncode(name);
            var text = "version=1\n"
                + "active=" + (active ? "1" : "0") + "\n"
                + "phase=" + (phase ?? "") + "\n"
                + "source=" + ProgressEncode(sourceName) + "\n"
                + "current=" + ProgressEncode(currentName) + "\n"
                + "layer=" + layer + "\n"
                + "chain=" + chainText + "\n"
                + "updated=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\n";
            WatchWriteTextAtomic(ProgressPath, text);
        }

        public void ClearProgress()
        {
            try { if (File.Exists(ProgressPath)) File.Delete(ProgressPath); } catch { }
        }

        public WatchProgressInfo ProgressInfo()
        {
            var info = new WatchProgressInfo();
            var path = ProgressPath;
            if (!File.Exists(path)) return info;
            string text;
            try { text = File.ReadAllText(path, new UTF8Encoding(false)); }
            catch { return info; }
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
            foreach (var line in SplitLines(text))
            {
                var pos = line.IndexOf('=');
                if (pos <= 0) continue;
                var key = line.Substring(0, pos);
                var value = line.Substring(pos + 1);
                if (key == "active") info.Active = value.Trim() != "0" && value.Trim() != "";
                else if (key == "phase") info.Phase = value;
                else if (key == "source") info.Source = ProgressDecode(value);
                else if (key == "current") info.Current = ProgressDecode(value);
                else if (key == "layer") int.TryParse(value, out info.Layer);
                else if (key == "chain")
                {
                    foreach (var part in value.Split('|'))
                        if (part != "") info.Chain.Add(ProgressDecode(part));
                }
                else if (key == "updated") info.Updated = value;
            }
            return info;
        }

        public static string ModeName(bool silent, bool english = false)
        {
            if (english) return silent ? "Silent background" : "Show extraction flow";
            return silent ? "静默后台" : "展示解压流程";
        }

        public static string ModeStatusText(bool silent, bool english = false)
        {
            if (english) return silent ? "Silent background extraction (no progress/result windows)" : "Show extraction flow normally";
            return silent ? "静默解压（不显示进度/结果窗口）" : "按正常流程展示解压流程";
        }

        public static string StatusText(bool english, bool enabled, bool watchAuto, int interval, bool silent, bool running,
            WatchOwnerInfo owner, WatchModeData modeInfo, string currentVersion, int currentBuild,
            IEnumerable<string> watchDirs, WatchProgressInfo progress = null)
        {
            var dirs = watchDirs != null ? new List<string>(watchDirs) : new List<string>();
            if (!enabled)
                return english
                    ? "Disabled. Enable and save to watch in the background on Windows sign-in."
                    : "未启用。开启并保存后，登录 Windows 时会自动在后台监视。";
            if (dirs.Count == 0)
                return english ? "Enabled, but no folders have been added." : "已启用，但还没有添加要监视的文件夹。";
            var valid = new List<string>();
            var missing = new List<string>();
            foreach (var dir in dirs)
            {
                if (Directory.Exists(dir)) valid.Add(dir);
                else missing.Add(dir);
            }
            if (valid.Count == 0)
                return (english ? "Enabled, but watched folders do not exist: " : "已启用，但监视文件夹不存在：")
                    + JoinWatchDirs(missing);
            if (owner != null && WatchOwnership.IsLegacySmartZipOwner(owner))
                return english
                    ? "Running: download watch is provided by legacy SmartZip " + (string.IsNullOrEmpty(owner.Version) ? "unknown version" : owner.Version)
                        + "; saving settings or starting ArcFlow will take over."
                    : "运行中：由旧版 SmartZip " + (string.IsNullOrEmpty(owner.Version) ? "未知版本" : owner.Version)
                        + " 提供下载监视；保存设置或启动 ArcFlow 时将自动接管。";
            if (owner != null && !string.IsNullOrEmpty(owner.Version)
                && WatchOwnership.CompareOwnership(currentVersion, currentBuild, owner) < 0)
            {
                return english
                    ? "Running: download watch is provided by newer ArcFlow " + owner.Version + "; this version does not start a duplicate watcher."
                    : "运行中：由较新的 ArcFlow " + owner.Version + " 提供下载监视；本版本不重复启动。";
            }
            if (!running)
                return english
                    ? "Enabled, but the watcher is not running. It will start after saving settings or signing in again."
                    : "已启用，但监视进程未运行。保存设置或重新登录后会启动。";
            var mode = modeInfo != null ? modeInfo.Mode : "";
            var degraded = modeInfo != null ? modeInfo.Degraded : new List<string>();
            var modeStatus = ModeStatusText(silent, english);
            var autoText = english
                ? (watchAuto ? "Auto-extract: " + modeStatus : "Prompt when found; after confirmation: " + modeStatus)
                : (watchAuto ? "自动解压：" + modeStatus : "发现后提示；确认后：" + modeStatus);
            var detail = english ? "check every " + interval + " s; " + autoText : "每 " + interval + " 秒检查；" + autoText;
            var modeLabel = "";
            if (mode == "realtime")
            {
                if (english)
                {
                    modeLabel = "Real-time watch: ";
                    detail = "directory changes trigger immediately, full fallback scan every " + interval + " s; " + autoText;
                }
                else
                {
                    modeLabel = "实时监视：";
                    detail = "目录变更立即触发，每 " + interval + " 秒兜底扫描；" + autoText;
                }
            }
            else if (mode == "polling")
            {
                modeLabel = english ? "Fallback polling (network path or event notifications unavailable): "
                    : "降级轮询（网络路径或事件通知不可用）：";
            }
            else if (mode == "mixed")
            {
                modeLabel = english ? "Real-time watch + fallback polling" : "实时监视 + 降级轮询";
                if (degraded.Count > 0)
                    modeLabel += english ? " (fallback: " + JoinWatchDirs(degraded) + ")" : "（降级：" + JoinWatchDirs(degraded) + "）";
                modeLabel += english ? ": " : "：";
            }
            var text = english
                ? "Running: " + modeLabel + JoinWatchDirs(valid) + " (" + detail + ")"
                : "运行中：" + modeLabel + JoinWatchDirs(valid) + "（" + detail + "）";
            if (missing.Count > 0)
                text += (english ? "; ignoring missing folders: " : "；忽略不存在的文件夹：") + JoinWatchDirs(missing);
            var progressText = ProgressText(progress, english);
            if (progressText != "") text += (english ? "; " : "；") + progressText;
            return text;
        }

        public static string ProgressText(WatchProgressInfo info, bool english = false)
        {
            if (info == null || !info.Active) return "";
            var chainText = ChainArrowText(info.Chain);
            if (english)
            {
                if (info.Phase == "copying") return "Copying outputs (chain " + chainText + ")";
                if (info.Phase == "finishing") return "Finishing extraction (chain " + chainText + ")";
                if (info.Layer > 1) return "Extracting " + info.Current + " (layer " + info.Layer + ", from " + info.Source + "; chain " + chainText + ")";
                return "Extracting " + info.Current + " (layer 1; chain " + chainText + ")";
            }
            if (info.Phase == "copying") return "正在复制结果（链路 " + chainText + "）";
            if (info.Phase == "finishing") return "正在完成解压（链路 " + chainText + "）";
            if (info.Layer > 1) return "正在解压 " + info.Current + "（第 " + info.Layer + " 层，来自 " + info.Source + "；链路 " + chainText + "）";
            return "正在解压 " + info.Current + "（第 1 层；链路 " + chainText + "）";
        }
    }
}
