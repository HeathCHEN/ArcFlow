using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Watch
{
    public sealed class WatchRecord
    {
        public string Time = "";
        public string Path = "";
        public string Name = "";
        public string SourceDir = "";
        public string Result = "";
        public string Reason = "";
        public string Output = "";
        public string Mode = "";
        public string Chain = "";
    }

    public sealed class WatchModeData
    {
        public string Mode = "";
        public long AppliedVersion;
        public long Realtime;
        public long Polling;
        public List<string> Degraded = new List<string>();
    }

    /// <summary>
    /// SmartZip 4.16 modules/WatchState.ahk 的路径/记录/日志/模式部分迁移。
    /// 数据目录与监视目录由实例持有；不引入全局静态可变状态。
    /// </summary>
    public sealed partial class WatchStateStore
    {
        public const long DefaultLogMaxBytes = 2 * 1024 * 1024;
        public const int DefaultLogArchiveKeep = 3;
        public const double DefaultLogThrottleSeconds = 60;
        public const long DefaultLegacyLogTailBytes = 16 * 1024 * 1024;
        private const int LogThrottleMapLimit = 256;

        public readonly string DataDir;
        public readonly List<string> WatchDirs;
        public long LogMaxBytes = DefaultLogMaxBytes;
        public int LogArchiveKeep = DefaultLogArchiveKeep;
        public double LogThrottleSeconds = DefaultLogThrottleSeconds;
        public long LegacyLogTailBytes = DefaultLegacyLogTailBytes;
        private readonly object logGate = new object();
        private readonly Dictionary<string, LogRepeatInfo> logRepeats = new Dictionary<string, LogRepeatInfo>(StringComparer.Ordinal);

        private sealed class LogRepeatInfo
        {
            public DateTime LastWriteUtc;
            public long Suppressed;
        }

        public WatchStateStore(string dataDir = null, IEnumerable<string> watchDirs = null)
        {
            if (string.IsNullOrEmpty(dataDir))
            {
                var baseDir = Environment.GetEnvironmentVariable("LOCALAPPDATA");
                if (string.IsNullOrEmpty(baseDir)) baseDir = Environment.GetEnvironmentVariable("APPDATA");
                if (string.IsNullOrEmpty(baseDir)) baseDir = Path.GetTempPath();
                dataDir = PathUtil.DataDir(baseDir);
            }
            DataDir = dataDir;
            WatchDirs = watchDirs != null ? new List<string>(watchDirs) : new List<string>();
        }

        public string PidPath { get { return Path.Combine(DataDir, "watch.pid"); } }
        public string LogPath { get { return Path.Combine(DataDir, "watch.log"); } }
        public string StatePath { get { return Path.Combine(DataDir, "watch-state.txt"); } }
        public string ModePath { get { return Path.Combine(DataDir, "watch-mode.txt"); } }
        public string RecordsPath { get { return Path.Combine(DataDir, "watch-records.txt"); } }
        public string ProgressPath { get { return Path.Combine(DataDir, "watch-progress.txt"); } }

        public static string NormalizePath(string path)
        {
            path = PathUtil.TrimPathText(path);
            if (path == "") return "";
            path = path.Replace('/', '\\');
            if (Regex.IsMatch(path, "^[a-zA-Z]:\\\\"))
                path = PathUtil.GetFullPathText(path).Replace('/', '\\');
            if (path.StartsWith("\\\\", StringComparison.Ordinal))
                path = "\\\\" + Regex.Replace(path.Substring(2), "\\\\+", "\\");
            else
                path = Regex.Replace(path, "\\\\+", "\\");
            if (Regex.IsMatch(path, "^[a-zA-Z]:\\\\$") || path == "\\") return path;
            if (Regex.IsMatch(path, "^[a-zA-Z]:$")) return path + "\\";
            return path.TrimEnd('\\');
        }

        public static string PathKey(string path)
        {
            return NormalizePath(path).ToLowerInvariant();
        }

        public static bool PathIsUnder(string pathKey, string rootKey)
        {
            if (string.IsNullOrEmpty(pathKey) || string.IsNullOrEmpty(rootKey)) return false;
            if (pathKey == rootKey) return true;
            if (rootKey.EndsWith("\\", StringComparison.Ordinal))
                return pathKey.StartsWith(rootKey, StringComparison.Ordinal);
            return pathKey.StartsWith(rootKey + "\\", StringComparison.Ordinal);
        }

        public static string InProgressSuffix() { return ".解压中"; }

        public static bool IsInProgressPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            var suffix = InProgressSuffix();
            return path.Length > suffix.Length && path.EndsWith(suffix, StringComparison.Ordinal);
        }

        public static bool IsArcFlowStagingName(string name)
        {
            return OutputCommit.IsTemporaryName(name);
        }

        public static bool IsArcFlowStagingPath(string path)
        {
            return OutputCommit.IsTemporaryPath(path);
        }

        public static string StripInProgressSuffix(string path)
        {
            if (IsInProgressPath(path))
                return path.Substring(0, path.Length - InProgressSuffix().Length);
            return path;
        }

        public static string UniqueRecoverPath(string path)
        {
            var dir = Path.GetDirectoryName(path) ?? "";
            var ext = Path.GetExtension(path);
            var nameNoExt = Path.GetFileNameWithoutExtension(path);
            for (var i = 1; ; i++)
            {
                var candidate = Path.Combine(dir, nameNoExt + "_" + i + (ext != "" ? ext : ""));
                if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
            }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern void SHChangeNotify(int eventId, uint flags, string item1, string item2);

        public static void ShellNotifyChange(int eventId, string item1, string item2 = null)
        {
            if (string.IsNullOrEmpty(item1)) return;
            try { SHChangeNotify(eventId, 0x1005, item1, item2); }
            catch { }
        }

        public static void ShellNotifyParentDir(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                ShellNotifyChange(0x00001000, dir);
        }

        public static void ShellNotifyRenamed(string oldPath, string newPath)
        {
            if (string.IsNullOrEmpty(oldPath) || string.IsNullOrEmpty(newPath)
                || string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase)) return;
            if (Directory.Exists(oldPath) || Directory.Exists(newPath))
                ShellNotifyChange(0x00010000, oldPath, newPath);
            else ShellNotifyChange(0x00000001, oldPath, newPath);
            ShellNotifyParentDir(newPath);
        }

        public static void ShellNotifyCreated(string path, bool updateParent = true)
        {
            if (string.IsNullOrEmpty(path)) return;
            if (Directory.Exists(path)) ShellNotifyChange(0x00000008, path);
            else if (File.Exists(path)) ShellNotifyChange(0x00000002, path);
            if (updateParent) ShellNotifyParentDir(path);
        }

        public static void ShellNotifyDeleted(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            ShellNotifyChange(0x00000004, path);
            ShellNotifyParentDir(path);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetDriveTypeW(string rootPathName);

        public static bool IsNetworkPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (path.StartsWith("\\\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
                return true;
            if (Regex.IsMatch(path, "^[a-zA-Z]:"))
            {
                var root = path.Substring(0, Math.Min(3, path.Length));
                if (root.Length < 3 || (root[2] != '\\' && root[2] != '/'))
                    root = path.Substring(0, 2) + "\\";
                try { return GetDriveTypeW(root) == 4; }
                catch { }
            }
            return false;
        }

        public string SourceDir(string path)
        {
            var low = PathKey(path);
            var best = "";
            var bestLen = 0;
            foreach (var dir in WatchDirs)
            {
                var root = PathKey(dir);
                if (root == "") continue;
                if (!PathIsUnder(low, root)) continue;
                if (root.Length > bestLen) { best = dir; bestLen = root.Length; }
            }
            if (best != "") return best;
            return Path.GetDirectoryName(NormalizePath(path)) ?? "";
        }

        public static string RecordLine(string time, string path, string name, string sourceDir, string result,
            string reason = "", string output = "", string mode = "", string chain = "")
        {
            var line = "record\t" + CacheCodec.Encode(time ?? "") + "\t" + CacheCodec.Encode(path ?? "") + "\t"
                + CacheCodec.Encode(name ?? "") + "\t" + CacheCodec.Encode(sourceDir ?? "") + "\t"
                + CacheCodec.Encode(result ?? "") + "\t" + CacheCodec.Encode(reason ?? "") + "\t"
                + CacheCodec.Encode(output ?? "");
            if (!string.IsNullOrEmpty(mode)) line += "\t" + CacheCodec.Encode(mode);
            if (!string.IsNullOrEmpty(chain))
            {
                if (string.IsNullOrEmpty(mode)) line += "\t";
                line += "\t" + CacheCodec.Encode(chain);
            }
            return line;
        }

        public static WatchRecord ParseRecordLine(string line)
        {
            if (line == null || !line.StartsWith("record\t", StringComparison.Ordinal)) return null;
            var parts = line.Split('\t');
            if (parts.Length < 8) return null;
            var rec = new WatchRecord
            {
                Time = CacheCodec.Decode(parts[1]), Path = CacheCodec.Decode(parts[2]),
                Name = CacheCodec.Decode(parts[3]), SourceDir = CacheCodec.Decode(parts[4]),
                Result = CacheCodec.Decode(parts[5]), Reason = CacheCodec.Decode(parts[6]),
                Output = CacheCodec.Decode(parts[7])
            };
            if (parts.Length >= 9) rec.Mode = CacheCodec.Decode(parts[8]);
            if (parts.Length >= 10) rec.Chain = CacheCodec.Decode(parts[9]);
            return rec;
        }

        public static void WatchWriteTextAtomic(string path, string text)
        {
            FileIo.WriteTextAtomic(path, text, new UTF8Encoding(false));
        }

        public string EnsureDir()
        {
            try
            {
                if (!Directory.Exists(DataDir)) Directory.CreateDirectory(DataDir);
                return Directory.Exists(DataDir) ? DataDir : "";
            }
            catch { return ""; }
        }

        public List<WatchRecord> ParseLegacyLog()
        {
            var records = new List<WatchRecord>();
            if (!File.Exists(LogPath)) return records;
            string text;
            try { text = ReadLegacyLogText(); }
            catch { return records; }
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
            var started = new Dictionary<string, string>(StringComparer.Ordinal);
            var startedOrder = new List<string>();
            foreach (var line in SplitLines(text))
            {
                var m = Regex.Match(line, "^\\[(\\d{4}-\\d{2}-\\d{2} \\d{2}:\\d{2}:\\d{2})\\]\\s*(.*)$");
                if (!m.Success) continue;
                var time = m.Groups[1].Value;
                var msg = m.Groups[2].Value;
                var path = "";
                var result = "";
                var reason = "";
                Match x;
                if ((x = Regex.Match(msg, "^自动解压完成:\\s*(.+)$")).Success)
                {
                    path = x.Groups[1].Value; result = "已解压";
                }
                else if ((x = Regex.Match(msg, "^跳过加密压缩包(?:（自动尝试密码失败）)?:\\s*(.+)$")).Success)
                {
                    var rest = x.Groups[1].Value;
                    reason = "加密压缩包";
                    var y = Regex.Match(rest, "^(.+?)\\s+/\\s+(.+)$");
                    if (y.Success) { path = y.Groups[1].Value; reason = y.Groups[2].Value; }
                    else path = rest;
                    result = "跳过";
                }
                else if ((x = Regex.Match(msg, "^自动解压失败:\\s*(.+?)\\s+/\\s*(.+)$")).Success)
                {
                    path = x.Groups[1].Value; reason = x.Groups[2].Value; result = "失败";
                }
                else if ((x = Regex.Match(msg, "^无法读取压缩包:\\s*(.+)$")).Success)
                {
                    path = x.Groups[1].Value; reason = "无法读取压缩包"; result = "失败";
                }
                else if ((x = Regex.Match(msg, "^分卷还没到齐:\\s*(.+)$")).Success)
                {
                    path = x.Groups[1].Value; reason = "分卷还没到齐"; result = "等待";
                }
                else if ((x = Regex.Match(msg, "^解压时发现分卷未到齐，等待后重试:\\s*(.+?)\\s+/\\s*(.+)$")).Success)
                {
                    path = x.Groups[1].Value; reason = x.Groups[2].Value; result = "等待";
                }
                else if ((x = Regex.Match(msg, "^开始自动解压:\\s*(.+)$")).Success)
                {
                    var key = NormalizePath(x.Groups[1].Value);
                    if (!started.ContainsKey(key)) startedOrder.Add(key);
                    started[key] = time;
                }
                if (result != "")
                {
                    path = NormalizePath(path);
                    started.Remove(path);
                    startedOrder.Remove(path);
                    records.Add(new WatchRecord
                    {
                        Time = time, Path = path, Name = Path.GetFileName(path), SourceDir = SourceDir(path),
                        Result = result, Reason = reason, Output = "", Mode = ""
                    });
                }
            }
            foreach (var key in startedOrder)
            {
                if (!started.ContainsKey(key)) continue;
                var time = started[key];
                var path = NormalizePath(key);
                records.Add(new WatchRecord
                {
                    Time = time, Path = path, Name = Path.GetFileName(path), SourceDir = SourceDir(path),
                    Result = "处理中", Reason = "", Output = "", Mode = ""
                });
            }
            return records;
        }

        private string ReadLegacyLogText()
        {
            var encoding = new UTF8Encoding(false);
            using (var stream = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var limit = LegacyLogTailBytes;
                if (limit > 0 && stream.Length > limit)
                {
                    var tail = (int)Math.Min(limit, int.MaxValue);
                    stream.Seek(stream.Length - tail, SeekOrigin.Begin);
                    var buffer = new byte[tail];
                    var total = 0;
                    while (total < buffer.Length)
                    {
                        var read = stream.Read(buffer, total, buffer.Length - total);
                        if (read <= 0) break;
                        total += read;
                    }
                    // 超大历史日志只读取尾部并丢弃起始残行，避免迁移时整文件载入内存。
                    var start = 0;
                    while (start < total && buffer[start] != (byte)'\n') start++;
                    if (start < total) start++;
                    return encoding.GetString(buffer, start, total - start);
                }
                var length = (int)Math.Min(stream.Length, int.MaxValue);
                var all = new byte[length];
                var count = 0;
                while (count < all.Length)
                {
                    var read = stream.Read(all, count, all.Length - count);
                    if (read <= 0) break;
                    count += read;
                }
                return encoding.GetString(all, 0, count);
            }
        }

        public void EnsureRecordsMigrated()
        {
            var path = RecordsPath;
            if (File.Exists(path)) return;
            if (EnsureDir() == "") return;
            var records = ParseLegacyLog();
            var sb = new StringBuilder();
            sb.Append("version\t1\n");
            foreach (var rec in records)
                sb.Append(RecordLine(rec.Time, rec.Path, rec.Name, rec.SourceDir, rec.Result, rec.Reason, rec.Output, rec.Mode)).Append("\n");
            try
            {
                ConfigFileLock.WithLock(path, () =>
                {
                    if (!File.Exists(path)) WatchWriteTextAtomic(path, sb.ToString());
                });
            }
            catch { }
        }

        public void AppendRecord(string time, string path, string name, string sourceDir, string result,
            string reason = "", string output = "", string mode = "", string chain = "")
        {
            var recPath = RecordsPath;
            if (EnsureDir() == "") return;
            var line = RecordLine(time, path, name, sourceDir, result, reason, output, mode, chain) + "\n";
            try
            {
                ConfigFileLock.WithLock(recPath, () =>
                {
                    if (!File.Exists(recPath))
                        File.AppendAllText(recPath, "version\t1\n", new UTF8Encoding(false));
                    File.AppendAllText(recPath, line, new UTF8Encoding(false));
                });
            }
            catch { return; }
            try
            {
                if (File.Exists(recPath) && new FileInfo(recPath).Length > 1048576)
                    ConfigFileLock.WithLock(recPath, () => TrimRecordsLocked(recPath));
            }
            catch { }
        }

        public static void TrimRecordsLocked(string recPath)
        {
            var text = File.ReadAllText(recPath, new UTF8Encoding(false));
            var header = "";
            var records = new List<string>();
            foreach (var item in SplitLines(text))
            {
                if (item.StartsWith("record\t", StringComparison.Ordinal)) records.Add(item);
                else if (header == "" && item != "") header = item;
            }
            const int keep = 1000;
            if (records.Count > keep)
            {
                var sb = new StringBuilder();
                sb.Append((header != "" ? header : "version\t1")).Append("\n");
                for (var i = records.Count - keep; i < records.Count; i++)
                    sb.Append(records[i]).Append("\n");
                WatchWriteTextAtomic(recPath, sb.ToString());
            }
        }

        public void TrimRecords()
        {
            if (!File.Exists(RecordsPath)) return;
            ConfigFileLock.WithLock(RecordsPath, () => TrimRecordsLocked(RecordsPath));
        }

        public WatchModeData ModeInfo()
        {
            var info = new WatchModeData();
            if (!File.Exists(ModePath)) return info;
            string text;
            try { text = File.ReadAllText(ModePath, new UTF8Encoding(false)); }
            catch { return info; }
            foreach (var line in SplitLines(text))
            {
                if (line.StartsWith("mode=", StringComparison.Ordinal)) info.Mode = line.Substring(5);
                else if (line.StartsWith("version=", StringComparison.Ordinal))
                    long.TryParse(line.Substring(8), out info.AppliedVersion);
                else if (line.StartsWith("realtime=", StringComparison.Ordinal))
                {
                    long v; long.TryParse(line.Substring(9), out v); info.Realtime = v;
                }
                else if (line.StartsWith("polling=", StringComparison.Ordinal))
                {
                    long v; long.TryParse(line.Substring(8), out v); info.Polling = v;
                }
                else if (line.StartsWith("degraded=", StringComparison.Ordinal))
                {
                    foreach (var item in line.Substring(9).Split('|'))
                        if (item != "") info.Degraded.Add(CacheCodec.Decode(item));
                }
            }
            return info;
        }

        public void Log(string text)
        {
            text = text ?? "";
            lock (logGate)
            {
                var message = text;
                if (LogThrottleSeconds > 0 && !IsRecordLogMessage(text))
                {
                    LogRepeatInfo repeat;
                    if (logRepeats.TryGetValue(text, out repeat))
                    {
                        if ((DateTime.UtcNow - repeat.LastWriteUtc).TotalSeconds < LogThrottleSeconds)
                        {
                            repeat.Suppressed++;
                            return;
                        }
                        if (repeat.Suppressed > 0)
                            message = text + "（已抑制 " + repeat.Suppressed + " 次重复）";
                        repeat.LastWriteUtc = DateTime.UtcNow;
                        repeat.Suppressed = 0;
                    }
                    else
                    {
                        if (logRepeats.Count >= LogThrottleMapLimit) logRepeats.Clear();
                        logRepeats[text] = new LogRepeatInfo { LastWriteUtc = DateTime.UtcNow };
                    }
                }
                WriteLogLineLocked(message);
            }
        }

        private static bool IsRecordLogMessage(string text)
        {
            return text.StartsWith("开始自动解压", StringComparison.Ordinal)
                || text.StartsWith("自动解压", StringComparison.Ordinal)
                || text.StartsWith("跳过加密压缩包", StringComparison.Ordinal)
                || text.StartsWith("无法读取压缩包", StringComparison.Ordinal)
                || text.StartsWith("分卷还没到齐", StringComparison.Ordinal)
                || text.StartsWith("解压时发现分卷未到齐", StringComparison.Ordinal)
                || text.StartsWith("恢复已登记", StringComparison.Ordinal);
        }

        private void WriteLogLineLocked(string text)
        {
            var dir = EnsureDir();
            if (dir == "") return;
            var line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + text + "\n";
            var encoding = new UTF8Encoding(false);
            if (!EnsureLogCapacityLocked(encoding.GetByteCount(line))) return;
            for (var attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    File.AppendAllText(LogPath, line, encoding);
                    return;
                }
                catch
                {
                    if (attempt < 19) System.Threading.Thread.Sleep(25);
                }
            }
        }

        private bool EnsureLogCapacityLocked(int incomingBytes)
        {
            if (LogMaxBytes <= 0) return true;
            try
            {
                var info = new FileInfo(LogPath);
                if (!info.Exists || info.Length <= 0) return true;
                if (info.Length + incomingBytes <= LogMaxBytes) return true;
                RotateLogLocked();
                var current = new FileInfo(LogPath);
                return !current.Exists || current.Length + incomingBytes <= LogMaxBytes;
            }
            catch { return false; }
        }

        private void RotateLogLocked()
        {
            if (!File.Exists(LogPath)) return;
            var dir = Path.GetDirectoryName(LogPath) ?? DataDir;
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var archive = Path.Combine(dir, "watch.log." + stamp);
            for (var i = 1; File.Exists(archive); i++)
                archive = Path.Combine(dir, "watch.log." + stamp + "-" + i);
            File.Move(LogPath, archive);
            PruneLogArchivesLocked();
        }

        private IEnumerable<string> LogArchives(bool oversized)
        {
            var threshold = LogMaxBytes > 0 ? LogMaxBytes * 2 : DefaultLogMaxBytes * 2;
            if (!Directory.Exists(DataDir)) yield break;
            foreach (var file in Directory.EnumerateFiles(DataDir, "watch.log.*"))
            {
                if (!Regex.IsMatch(Path.GetFileName(file), "^watch\\.log\\.\\d{8}-\\d{6}(?:-\\d+)?$")) continue;
                long length;
                try { length = new FileInfo(file).Length; }
                catch (FileNotFoundException) { continue; }
                if ((length > threshold) == oversized) yield return file;
            }
        }

        public bool HasOversizedLogArchive()
        {
            using (var files = LogArchives(true).GetEnumerator()) return files.MoveNext();
        }

        private void PruneLogArchivesLocked()
        {
            try
            {
                var keep = LogArchiveKeep < 0 ? 0 : LogArchiveKeep;
                var archives = new List<string>(LogArchives(false));
                if (archives.Count <= keep) return;
                archives.Sort((a, b) => string.CompareOrdinal(b, a));
                for (var i = keep; i < archives.Count; i++)
                {
                    try { File.Delete(archives[i]); } catch { }
                }
            }
            catch { }
        }

        public void WritePid()
        {
            if (EnsureDir() == "") return;
            try { if (File.Exists(PidPath)) File.Delete(PidPath); } catch { }
            try { File.WriteAllText(PidPath, System.Diagnostics.Process.GetCurrentProcess().Id.ToString(), new UTF8Encoding(false)); } catch { }
        }

        public int ReadPid()
        {
            try
            {
                if (!File.Exists(PidPath)) return 0;
                int pid;
                return int.TryParse(File.ReadAllText(PidPath, new UTF8Encoding(false)).Trim(), out pid) ? pid : 0;
            }
            catch { return 0; }
        }

        private static List<string> SplitLines(string text)
        {
            var result = new List<string>();
            text = text ?? "";
            var start = 0;
            for (var i = 0; i <= text.Length; i++)
            {
                if (i == text.Length || text[i] == '\n')
                {
                    var len = i - start;
                    if (len > 0 && text[start + len - 1] == '\r') len--;
                    result.Add(text.Substring(start, len));
                    start = i + 1;
                }
            }
            return result;
        }
    }
}
