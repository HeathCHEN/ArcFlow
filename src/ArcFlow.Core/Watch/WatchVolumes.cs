using System;
using System.Collections.Generic;
using System.IO;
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
