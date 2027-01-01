using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Watch
{
    public sealed class PendingVolumeEntry
    {
        public string Id = "";
        public string Dir = "";
        public string BaseName = "";
        public string Format = "";
        public string Kind = "";
        public string First = "";
        public List<string> Members = new List<string>();
        public List<string> Sources = new List<string>();
        public string Created = "";
        public string Updated = "";
        public string Reason = "";
        public string Seed = "";
        public string Sig = "";
        public long SigTime;
        public bool WasComplete;
    }

    public sealed class PendingVolumesStore
    {
        public List<PendingVolumeEntry> Entries = new List<PendingVolumeEntry>();
        public Dictionary<string, string> Done = new Dictionary<string, string>(StringComparer.Ordinal);
    }

    /// <summary>SmartZip 4.16 modules/WatchVolumes.ahk 的迁移；状态在 store/entry 对象中。</summary>
    public static class WatchVolumes
    {
        public static string PendingVolumesPath(WatchStateStore state)
        {
            return Path.Combine(state.DataDir, "watch-pending-volumes.txt");
        }

        public static string PendingPath(string path)
        {
            var p = WatchStateStore.NormalizePath(path);
            if (p != "" && WatchStateStore.IsInProgressPath(p))
                p = WatchStateStore.NormalizePath(WatchStateStore.StripInProgressSuffix(p));
            return p;
        }

        private static string EncodePath(string path)
        {
            return CacheCodec.Encode(PendingPath(path));
        }

        public static string JoinList(IEnumerable<string> list)
        {
            var text = "";
            if (list == null) return "";
            foreach (var path in list)
            {
                if (string.IsNullOrEmpty(path)) continue;
                text += (text != "" ? "|" : "") + EncodePath(path);
            }
            return text;
        }

        public static List<string> SplitList(string text)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(text)) return list;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in text.Split('|'))
            {
                if (item == "") continue;
                var path = PendingPath(CacheCodec.Decode(item));
                if (path == "") continue;
                var key = WatchStateStore.PathKey(path);
                if (!seen.Add(key)) continue;
                list.Add(path);
            }
            return list;
        }

        public static PendingVolumesStore Load(WatchStateStore state)
        {
            var store = new PendingVolumesStore();
            var path = PendingVolumesPath(state);
            if (!File.Exists(path)) return store;
            string text;
            try { text = ConfigFileLock.WithLock(path, () => File.ReadAllText(path, new UTF8Encoding(false))); }
            catch { return store; }
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
            foreach (var line in SplitLines(text))
            {
                if (line == "") continue;
                var fields = line.Split('\t');
                if (fields.Length >= 12 && fields[0] == "pending")
                {
                    var entry = new PendingVolumeEntry
                    {
                        Id = CacheCodec.Decode(fields[1]),
                        Dir = WatchStateStore.NormalizePath(CacheCodec.Decode(fields[2])),
                        BaseName = CacheCodec.Decode(fields[3]),
                        Format = CacheCodec.Decode(fields[4]),
                        Kind = CacheCodec.Decode(fields[5]),
                        First = WatchStateStore.NormalizePath(CacheCodec.Decode(fields[6])),
                        Members = SplitList(fields[7]),
                        Sources = SplitList(fields[8]),
                        Created = fields[9],
                        Updated = fields[10],
                        Reason = CacheCodec.Decode(fields[11])
                    };
                    entry.Seed = entry.Members.Count > 0 ? entry.Members[0] : entry.First;
                    if (entry.Dir != "" || entry.First != "" || entry.Members.Count > 0)
                        store.Entries.Add(entry);
                }
                else if (fields.Length >= 3 && fields[0] == "done")
                {
                    store.Done[CacheCodec.Decode(fields[1])] = fields[2];
                }
            }
            return store;
        }

        public static void Save(WatchStateStore state, PendingVolumesStore store)
        {
            if (store == null || state.EnsureDir() == "") return;
            var text = "version\t1\n";
            foreach (var entry in store.Entries)
            {
                text += "pending\t" + CacheCodec.Encode(entry.Id)
                    + "\t" + CacheCodec.Encode(entry.Dir)
                    + "\t" + CacheCodec.Encode(entry.BaseName)
                    + "\t" + CacheCodec.Encode(entry.Format)
                    + "\t" + CacheCodec.Encode(entry.Kind)
                    + "\t" + CacheCodec.Encode(entry.First)
                    + "\t" + JoinList(entry.Members)
                    + "\t" + JoinList(entry.Sources)
                    + "\t" + entry.Created
                    + "\t" + entry.Updated
                    + "\t" + CacheCodec.Encode(entry.Reason ?? "") + "\n";
            }
            foreach (var kv in store.Done)
                text += "done\t" + CacheCodec.Encode(kv.Key) + "\t" + kv.Value + "\n";
            try
            {
                var path = PendingVolumesPath(state);
                ConfigFileLock.WithLock(path, () => WatchStateStore.WatchWriteTextAtomic(path, text));
            }
            catch { }
        }

        public static bool DoneHas(PendingVolumesStore store, string fp)
        {
            return !string.IsNullOrEmpty(fp) && store != null && store.Done.ContainsKey(fp);
        }

        public static void MarkDone(PendingVolumesStore store, string fp)
        {
            if (string.IsNullOrEmpty(fp) || store == null) return;
            store.Done[fp] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            if (store.Done.Count > 500)
            {
                var oldestKey = "";
                var oldestTime = "";
                foreach (var kv in store.Done)
                {
                    if (oldestTime == "" || string.Compare(kv.Value, oldestTime, StringComparison.Ordinal) < 0)
                    {
                        oldestKey = kv.Key;
                        oldestTime = kv.Value;
                    }
                }
                if (oldestKey != "") store.Done.Remove(oldestKey);
            }
        }

        public static void PathListAdd(List<string> paths, HashSet<string> seen, string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            var p = PendingPath(path);
            if (p == "") return;
            var key = WatchStateStore.PathKey(p);
            if (!seen.Add(key)) return;
            paths.Add(p);
        }

        /// <summary>与旧 WatchReportMemberPaths 一致：优先报告成员/卷列表，再补存在的第一卷。</summary>
        public static List<string> ReportMemberPaths(SplitInspectResult report)
        {
            var paths = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (report == null) return paths;
            if (report.Members != null)
                foreach (var member in report.Members)
                    if (member != null && !string.IsNullOrEmpty(member.Path)) PathListAdd(paths, seen, member.Path);
            if (report.Vol != null && report.Vol.Volumes != null)
                foreach (var path in report.Vol.Volumes) PathListAdd(paths, seen, path);
            if (!string.IsNullOrEmpty(report.First) && File.Exists(report.First))
                PathListAdd(paths, seen, report.First);
            return paths;
        }

        public static string PendingReportSignature(SplitInspectResult report)
        {
            if (report == null) return "";
            var members = ReportMemberPaths(report);
            var text = new StringBuilder();
            text.Append(report.Kind ?? "").Append('|').Append(report.Complete ? '1' : '0');
            foreach (var path in members)
            {
                long size = 0;
                var stamp = "";
                try
                {
                    var info = new FileInfo(path);
                    size = info.Length;
                    stamp = info.LastWriteTimeUtc.Ticks.ToString();
                }
                catch { }
                text.Append('|').Append(WatchStateStore.PathKey(path)).Append('|').Append(size).Append('|').Append(stamp);
            }
            if (report.Missing != null)
                foreach (var name in report.Missing.OrderBy(n => n ?? "", StringComparer.OrdinalIgnoreCase))
                    text.Append("|m:").Append((name ?? "").ToLowerInvariant());
            if (report.Reason != null) text.Append("|r:").Append(report.Reason);
            var bytes = Encoding.Unicode.GetBytes(text.ToString());
            return EmbeddedArchive.ComputeCrc32(bytes, 0, bytes.Length).ToString("X8");
        }

        public static bool PendingEntryAcceptsReport(PendingVolumeEntry entry, SplitInspectResult report, string seed)
        {
            if (entry == null || report == null) return false;
            if (!string.IsNullOrEmpty(seed))
            {
                var seedKey = WatchStateStore.PathKey(seed);
                foreach (var member in entry.Members)
                    if (WatchStateStore.PathKey(member) == seedKey) return true;
                if (!string.IsNullOrEmpty(entry.First) && WatchStateStore.PathKey(entry.First) == seedKey) return true;
            }
            if (string.IsNullOrEmpty(report.Dir) || string.IsNullOrEmpty(entry.Dir)) return false;
            if (!string.Equals(WatchStateStore.PathKey(report.Dir), WatchStateStore.PathKey(entry.Dir), StringComparison.OrdinalIgnoreCase)) return false;
            var format = report.Kind ?? "";
            var sameBase = !string.IsNullOrEmpty(report.BaseName) && !string.IsNullOrEmpty(entry.BaseName)
                && string.Equals(report.BaseName, entry.BaseName, StringComparison.OrdinalIgnoreCase);
            if (string.Equals(entry.Format ?? "", format, StringComparison.OrdinalIgnoreCase))
                return sameBase || format == "rar5" || format == "rar4";
            return sameBase;
        }

        public static bool PendingMatchesCompletedEntry(PendingVolumeEntry entry, SplitInspectResult report,
            IEnumerable<string> members, string first)
        {
            if (entry == null || report == null) return false;
            if (!string.IsNullOrEmpty(entry.First) && !string.IsNullOrEmpty(first)
                && string.Equals(WatchStateStore.PathKey(entry.First), WatchStateStore.PathKey(first), StringComparison.OrdinalIgnoreCase))
                return true;
            var memberKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (members != null) foreach (var m in members) if (!string.IsNullOrEmpty(m)) memberKeys.Add(WatchStateStore.PathKey(m));
            foreach (var em in entry.Members)
                if (memberKeys.Contains(WatchStateStore.PathKey(em))) return true;
            if (!string.IsNullOrEmpty(entry.Dir) && !string.IsNullOrEmpty(report.Dir)
                && string.Equals(WatchStateStore.PathKey(entry.Dir), WatchStateStore.PathKey(report.Dir), StringComparison.OrdinalIgnoreCase))
            {
                var format = report.Kind ?? "";
                if (string.Equals(entry.Format ?? "", format, StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrEmpty(entry.BaseName) && !string.IsNullOrEmpty(report.BaseName)
                        && string.Equals(entry.BaseName, report.BaseName, StringComparison.OrdinalIgnoreCase)) return true;
                    if (format == "rar5" || format == "rar4") return true;
                }
            }
            return false;
        }

        public static void MergePendingReport(PendingVolumeEntry entry, SplitInspectResult report, string seed)
        {
            if (entry == null || report == null) return;
            if (!string.IsNullOrEmpty(report.Dir)) entry.Dir = WatchStateStore.NormalizePath(report.Dir);
            if (!string.IsNullOrEmpty(report.BaseName)) entry.BaseName = report.BaseName;
            if (!string.IsNullOrEmpty(report.Kind)) { entry.Kind = report.Kind; entry.Format = report.Kind; }
            if (!string.IsNullOrEmpty(report.First)) entry.First = PendingPath(report.First);
            if (!string.IsNullOrEmpty(seed) && string.IsNullOrEmpty(entry.Seed)) entry.Seed = PendingPath(seed);
            if (!string.IsNullOrEmpty(seed) && File.Exists(seed)) entry.Seed = PendingPath(seed);
            var newMembers = ReportMemberPaths(report);
            if (newMembers.Count == 0 && !string.IsNullOrEmpty(seed)) newMembers.Add(PendingPath(seed));
            var kept = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in entry.Members)
                if (!string.IsNullOrEmpty(path) && File.Exists(path)) PathListAdd(kept, seen, path);
            foreach (var path in newMembers)
                if (!string.IsNullOrEmpty(path) && (File.Exists(path) || (!string.IsNullOrEmpty(entry.First)
                    && string.Equals(WatchStateStore.PathKey(path), WatchStateStore.PathKey(entry.First), StringComparison.OrdinalIgnoreCase))))
                    PathListAdd(kept, seen, path);
            if (!string.IsNullOrEmpty(entry.First)) PathListAdd(kept, seen, entry.First);
            entry.Members = kept;
            if (!string.IsNullOrEmpty(report.Reason)) entry.Reason = report.Reason;
        }

        public static string VolumeFileCrc(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return "";
                if (fi.Length <= 0) return "0";
                var len = (int)Math.Min(fi.Length, 65536L);
                var buf = new byte[len];
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var read = f.Read(buf, 0, len);
                    if (read <= 0) return "00000000";
                    if (read < len)
                    {
                        var trimmed = new byte[read];
                        Array.Copy(buf, trimmed, read);
                        buf = trimmed;
                    }
                }
                var crc = EmbeddedArchive.ComputeCrc32(buf, 0, buf.Length);
                return crc.ToString("X8");
            }
            catch { return ""; }
        }

        public static string VolumeGroupFingerprint(string first, string kind, IEnumerable<string> memberPaths = null)
        {
            var p = PendingPath(first ?? "");
            if (p == "" || !File.Exists(p))
            {
                if (memberPaths != null)
                {
                    var members = new List<string>();
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var m in memberPaths) PathListAdd(members, seen, m);
                    if (members.Count > 0) p = members[0];
                }
            }
            if (p == "" || !File.Exists(p)) return "";
            long size = 0;
            try { size = new FileInfo(p).Length; } catch { }
            return (kind ?? "").ToLowerInvariant() + "|" + size + "|" + VolumeFileCrc(p);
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
