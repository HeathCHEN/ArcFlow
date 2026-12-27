using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Cache
{
    public sealed class ProbeCacheData
    {
        public string Key = "";
        public string Path = "";
        public string Mode = "";
        public long Capacity;
        public long Count;
        public HashSet<string> Hashes = new HashSet<string>(StringComparer.Ordinal);
        public byte[] Bits;
        public long BitCount;
        public bool Dirty;
    }

    /// <summary>
    /// SmartZip 4.16 ProbeCache.ahk 的迁移。
    /// 状态归属：ProbeCacheData（单次压缩包缓存）/ ProbeCacheStore（目录、清理节流）。
    /// </summary>
    public sealed class ProbeCacheStore
    {
        public const int BloomThreshold = 10000;
        public const int BloomBitsPerItem = 24;
        public const int BloomHashes = 4;
        public const int MaxAgeDays = 30;

        private readonly string baseDir;
        private long lastCleanupTick;
        private readonly int cleanupIntervalMs;

        public ProbeCacheStore(string baseDir = null, int cleanupIntervalMs = 3600000)
        {
            this.baseDir = baseDir ?? DefaultDir();
            this.cleanupIntervalMs = cleanupIntervalMs;
        }

        private static string DefaultDir()
        {
            var basePath = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrEmpty(basePath)) basePath = Environment.GetEnvironmentVariable("APPDATA");
            if (string.IsNullOrEmpty(basePath)) basePath = Path.GetTempPath();
            return Path.Combine(PathUtil.DataDir(basePath), "Probe");
        }

        public string Dir() { return baseDir; }

        public static string Hash64(string text)
        {
            text = text ?? "";
            var bytes = Encoding.Unicode.GetBytes(text);
            var h1 = NativeMutexHash(bytes, 0);
            var h2 = NativeMutexHash(bytes, 0xFFFFFFFF);
            return h1.ToString("x8") + h2.ToString("x8");
        }

        private static uint NativeMutexHash(byte[] bytes, uint seed)
        {
            return RtlCrc(seed, bytes, (uint)bytes.Length);
        }

        [System.Runtime.InteropServices.DllImport("ntdll.dll")]
        private static extern uint RtlComputeCrc32(uint initial, byte[] data, uint length);

        private static uint RtlCrc(uint initial, byte[] data, uint length)
        {
            return RtlComputeCrc32(initial, data, length);
        }

        public static string ArchiveKey(string path)
        {
            long size = 0;
            var mtime = "";
            try
            {
                if (File.Exists(path))
                {
                    size = new FileInfo(path).Length;
                    mtime = File.GetLastWriteTime(path).ToString("yyyyMMddHHmmss");
                }
            }
            catch { }
            return Hash64((path ?? "") + "|" + size + "|" + mtime);
        }

        public string FileFor(string key)
        {
            return Path.Combine(baseDir, key + ".txt");
        }

        public ProbeCacheData Open(string key, int candidates)
        {
            var cache = new ProbeCacheData { Key = key, Path = FileFor(key) };
            try
            {
                Cleanup();
                if (File.Exists(cache.Path)) Read(cache);
                if (cache.Mode == "") Reset(cache, candidates);
                else if (cache.Mode == "exact" && candidates > BloomThreshold) ConvertToBloom(cache, candidates);
                else if (cache.Mode == "bloom" && cache.Capacity < candidates) Reset(cache, candidates);
            }
            catch { Reset(cache, candidates); }
            return cache;
        }

        public static void Reset(ProbeCacheData cache, int candidates)
        {
            cache.Count = 0;
            cache.Dirty = true;
            if (candidates > BloomThreshold)
            {
                cache.Mode = "bloom";
                cache.Capacity = Math.Max(1, (long)Math.Ceiling(candidates * 1.5));
                cache.BitCount = Math.Max(1024, (long)Math.Ceiling(cache.Capacity * BloomBitsPerItem / 8.0) * 8);
                cache.Bits = new byte[cache.BitCount / 8];
                cache.Hashes.Clear();
            }
            else
            {
                cache.Mode = "exact";
                cache.Capacity = candidates;
                cache.Hashes = new HashSet<string>(StringComparer.Ordinal);
                cache.Bits = null;
                cache.BitCount = 0;
            }
        }

        public static void ConvertToBloom(ProbeCacheData cache, int candidates)
        {
            var old = cache.Hashes;
            cache.Mode = "bloom";
            cache.Capacity = Math.Max(1, (long)Math.Ceiling(candidates * 1.5));
            cache.BitCount = Math.Max(1024, (long)Math.Ceiling(cache.Capacity * BloomBitsPerItem / 8.0) * 8);
            cache.Bits = new byte[cache.BitCount / 8];
            cache.Count = 0;
            foreach (var hash in old)
            {
                BloomSet(cache, hash);
                cache.Count++;
            }
            cache.Hashes = new HashSet<string>(StringComparer.Ordinal);
            cache.Dirty = true;
        }

        public static void Read(ProbeCacheData cache)
        {
            var lines = SplitLines(File.ReadAllText(cache.Path, new UTF8Encoding(false)));
            var header = new Dictionary<string, string>(StringComparer.Ordinal);
            var dataStart = -1;
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (line == "data") { dataStart = i + 1; break; }
                var m = Regex.Match(line, "^([a-z]+)=(.*)$");
                if (m.Success) header[m.Groups[1].Value] = m.Groups[2].Value;
            }
            string hkey;
            if (dataStart < 0 || !header.TryGetValue("key", out hkey) || hkey != cache.Key)
                throw new InvalidOperationException("probe cache 格式不符");
            string capStr, countStr, mode;
            header.TryGetValue("capacity", out capStr);
            header.TryGetValue("count", out countStr);
            header.TryGetValue("mode", out mode);
            long cap, count;
            long.TryParse(capStr ?? "0", out cap);
            long.TryParse(countStr ?? "0", out count);
            cache.Capacity = cap;
            cache.Count = count;
            cache.Dirty = false;
            if (mode == "exact")
            {
                cache.Mode = "exact";
                cache.Hashes = new HashSet<string>(StringComparer.Ordinal);
                for (var i = dataStart; i < lines.Count; i++)
                    if (Regex.IsMatch(lines[i], "^[0-9a-f]{16}$")) cache.Hashes.Add(lines[i]);
                cache.Count = cache.Hashes.Count;
            }
            else if (mode == "bloom")
            {
                cache.Mode = "bloom";
                string mStr;
                header.TryGetValue("m", out mStr);
                long bitCount;
                long.TryParse(mStr ?? "0", out bitCount);
                cache.BitCount = bitCount;
                if (cache.BitCount < 8 || cache.BitCount % 8 != 0)
                    throw new InvalidOperationException("probe cache 位图损坏");
                var data = "";
                for (var i = dataStart; i < lines.Count; i++) data += lines[i];
                byte[] bits;
                try { bits = Convert.FromBase64String(data); }
                catch { throw new InvalidOperationException("probe cache 位图解码失败"); }
                if (bits.Length != cache.BitCount / 8)
                    throw new InvalidOperationException("probe cache 位图长度不符");
                cache.Bits = bits;
            }
            else throw new InvalidOperationException("probe cache 未知模式");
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

        public static bool Has(ProbeCacheData cache, string hash)
        {
            if (cache.Mode == "exact") return cache.Hashes.Contains(hash);
            return BloomHas(cache, hash);
        }

        public static void Add(ProbeCacheData cache, string hash)
        {
            if (cache.Mode == "exact")
            {
                if (cache.Hashes.Add(hash)) { cache.Count++; cache.Dirty = true; }
                return;
            }
            if (!BloomHas(cache, hash))
            {
                BloomSet(cache, hash);
                cache.Count++;
                cache.Dirty = true;
            }
        }

        public static bool BloomHas(ProbeCacheData cache, string hash)
        {
            ulong h1, h2;
            ulong.TryParse(hash.Substring(0, 8), System.Globalization.NumberStyles.HexNumber, null, out h1);
            ulong.TryParse(hash.Substring(8, 8), System.Globalization.NumberStyles.HexNumber, null, out h2);
            h2 |= 1;
            var m = (ulong)cache.BitCount;
            for (var i = 0; i < BloomHashes; i++)
            {
                var idx = (h1 + (ulong)i * h2) % m;
                if ((cache.Bits[(int)(idx >> 3)] & (1 << ((int)idx & 7))) == 0) return false;
            }
            return true;
        }

        public static void BloomSet(ProbeCacheData cache, string hash)
        {
            ulong h1, h2;
            ulong.TryParse(hash.Substring(0, 8), System.Globalization.NumberStyles.HexNumber, null, out h1);
            ulong.TryParse(hash.Substring(8, 8), System.Globalization.NumberStyles.HexNumber, null, out h2);
            h2 |= 1;
            var m = (ulong)cache.BitCount;
            for (var i = 0; i < BloomHashes; i++)
            {
                var idx = (h1 + (ulong)i * h2) % m;
                var byteIndex = (int)(idx >> 3);
                cache.Bits[byteIndex] = (byte)(cache.Bits[byteIndex] | (1 << ((int)idx & 7)));
            }
        }

        public static bool Flush(ProbeCacheData cache)
        {
            if (!cache.Dirty) return true;
            var text = "v1\nkey=" + cache.Key + "\nmode=" + cache.Mode + "\ncapacity=" + cache.Capacity + "\ncount=" + cache.Count + "\n";
            if (cache.Mode == "bloom")
            {
                text += "m=" + cache.BitCount + "\n";
                string data;
                try { data = Convert.ToBase64String(cache.Bits); }
                catch { return false; }
                text += "data\n" + data + "\n";
            }
            else
            {
                text += "data\n";
                foreach (var hash in cache.Hashes) text += hash + "\n";
            }
            try
            {
                var dir = Path.GetDirectoryName(cache.Path);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var tmp = cache.Path + ".tmp." + System.Diagnostics.Process.GetCurrentProcess().Id;
                try
                {
                    File.WriteAllText(tmp, text, new UTF8Encoding(false));
                    if (File.Exists(cache.Path)) File.Delete(cache.Path);
                    File.Move(tmp, cache.Path);
                }
                catch
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    return false;
                }
                cache.Dirty = false;
                return true;
            }
            catch { return false; }
        }

        public static void Delete(ProbeCacheData cache)
        {
            cache.Dirty = false;
            try { if (File.Exists(cache.Path)) File.Delete(cache.Path); } catch { }
        }

        public void Cleanup()
        {
            var now = Environment.TickCount & 0x7FFFFFFF;
            if (lastCleanupTick != 0 && (now - lastCleanupTick) < cleanupIntervalMs) return;
            lastCleanupTick = now;
            try
            {
                if (!Directory.Exists(baseDir)) return;
                var cutoff = DateTime.Now.AddDays(-MaxAgeDays);
                foreach (var file in Directory.GetFiles(baseDir, "*.txt"))
                {
                    try
                    {
                        if (File.GetLastWriteTime(file) < cutoff) File.Delete(file);
                    }
                    catch { }
                }
            }
            catch { }
        }
    }
}
