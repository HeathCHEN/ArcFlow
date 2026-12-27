using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Cache
{
    /// <summary>SmartZip 4.16 modules/PreviewCache.ahk 的迁移；缓存目录由实例持有，无全局状态。</summary>
    public sealed class PreviewCacheService
    {
        public readonly string CacheDir;

        public PreviewCacheService(string cacheDir = null)
        {
            CacheDir = !string.IsNullOrEmpty(cacheDir) ? cacheDir : DefaultDir();
        }

        private static string DefaultDir()
        {
            var baseDir = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrEmpty(baseDir)) baseDir = Environment.GetEnvironmentVariable("APPDATA");
            if (string.IsNullOrEmpty(baseDir)) baseDir = Path.GetTempPath();
            return Path.Combine(PathUtil.DataDir(baseDir), "PreviewCache");
        }

        public static string Sha256Hex(params byte[][] buffers)
        {
            try
            {
                using (var sha = SHA256.Create())
                {
                    foreach (var buf in buffers)
                    {
                        if (buf == null || buf.Length == 0) continue;
                        sha.TransformBlock(buf, 0, buf.Length, null, 0);
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    var hash = sha.Hash ?? new byte[0];
                    var sb = new StringBuilder();
                    foreach (var b in hash) sb.Append(b.ToString("X2"));
                    return sb.ToString();
                }
            }
            catch { return ""; }
        }

        public static string Utf8Buffer(string text)
        {
            return text ?? "";
        }

        public static string TextSha256(string text)
        {
            return Sha256Hex(Encoding.UTF8.GetBytes(text ?? ""));
        }

        private static long MtimeNumber(string path)
        {
            var text = File.GetLastWriteTime(path).ToString("yyyyMMddHHmmss");
            long value;
            long.TryParse(text, out value);
            return value;
        }

        private static byte[] Stamp(long size, long mtime)
        {
            var b = new byte[16];
            Array.Copy(BitConverter.GetBytes(size), 0, b, 0, 8);
            Array.Copy(BitConverter.GetBytes(mtime), 0, b, 8, 8);
            return b;
        }

        private static byte[] ReadRange(string path, long offset, int count)
        {
            var buf = new byte[count];
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                f.Seek(offset, SeekOrigin.Begin);
                var total = 0;
                while (total < count)
                {
                    var n = f.Read(buf, total, count - total);
                    if (n <= 0) break;
                    total += n;
                }
                if (total < count) return null;
            }
            return buf;
        }

        public static string FileSampleHash(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) return "";
            try
            {
                var size = new FileInfo(path).Length;
                if (size <= 0) return "";
                var mtime = MtimeNumber(path);
                var chunk = (int)Math.Min(1048576L, size);
                var head = ReadRange(path, 0, chunk);
                if (head == null) return "";
                var mid = new byte[chunk];
                var midOffset = size > chunk * 2L ? Math.Max(0L, size / 2 - chunk / 2) : 0L;
                if (midOffset > 0)
                {
                    var m = ReadRange(path, midOffset, chunk);
                    if (m == null) return "";
                    mid = m;
                }
                var tail = ReadRange(path, size - chunk, chunk);
                if (tail == null) return "";
                return Sha256Hex(Stamp(size, mtime), head, mid, tail);
            }
            catch { return ""; }
        }

        public static string VolumeSideHash(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) return "";
            try
            {
                var size = new FileInfo(path).Length;
                if (size <= 0) return "";
                var mtime = MtimeNumber(path);
                var chunk = (int)Math.Min(65536L, size);
                var head = ReadRange(path, 0, chunk);
                if (head == null) return "";
                var tail = ReadRange(path, size - chunk, chunk);
                if (tail == null) return "";
                return Sha256Hex(Stamp(size, mtime), head, tail);
            }
            catch { return ""; }
        }

        public static string FileHash(string path)
        {
            var baseHash = FileSampleHash(path);
            if (baseHash == "") return "";
            try
            {
                var vol = ArchiveDetect.Volumes(path);
                if (vol == null || vol.Volumes == null) return baseHash;
                if (vol.Volumes.Count <= 1 && vol.Missing.Count == 0 && (vol.Zero == null || vol.Zero.Count == 0))
                    return baseHash;
                var parts = new List<string> { "primary|" + baseHash };
                foreach (var vp in vol.Volumes)
                {
                    if (string.Equals(vp, path, StringComparison.OrdinalIgnoreCase)) continue;
                    long size = 0;
                    try { size = new FileInfo(vp).Length; } catch { }
                    var mtime = "";
                    try { mtime = File.GetLastWriteTime(vp).ToString("yyyyMMddHHmmss"); } catch { }
                    parts.Add("vol|" + vp.ToLowerInvariant() + "|" + size + "|" + mtime + "|" + VolumeSideHash(vp));
                }
                foreach (var name in vol.Missing) parts.Add("missing|" + name.ToLowerInvariant());
                if (vol.Zero != null)
                    foreach (var zp in vol.Zero) parts.Add("zero|" + zp.ToLowerInvariant());
                var combined = string.Join("\n", parts.ToArray());
                var result = TextSha256(combined);
                return result != "" ? result : baseHash;
            }
            catch { return baseHash; }
        }

        public string CacheFile(string path, string keyExtra = "", string hash = "")
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "";
            if (hash == "") hash = FileHash(path);
            if (hash == "") return "";
            var key = path.ToLowerInvariant() + "|" + hash + "|" + (keyExtra ?? "");
            var crc = NativeMutex.PathCrcKey(key);
            return Path.Combine(CacheDir, "preview_" + crc.ToString("X8") + ".cache");
        }

        public static bool TempResidual(string path)
        {
            var name = Path.GetFileName(path ?? "");
            var m = Regex.Match(name, "(?i)\\.tmp\\.(\\d+)$");
            if (!m.Success) return false;
            int pid;
            if (!int.TryParse(m.Groups[1].Value, out pid)) return false;
            return pid != Process.GetCurrentProcess().Id;
        }

        public int CleanupTemp(bool includeCurrent = false)
        {
            if (!Directory.Exists(CacheDir)) return 0;
            var cur = Process.GetCurrentProcess().Id;
            var removed = 0;
            foreach (var file in Directory.GetFiles(CacheDir, "preview_*.cache.tmp.*"))
            {
                var name = Path.GetFileName(file);
                var m = Regex.Match(name, "(?i)\\.tmp\\.(\\d+)$");
                if (!m.Success) continue;
                int pid;
                if (!int.TryParse(m.Groups[1].Value, out pid)) continue;
                if (pid == cur)
                {
                    if (!includeCurrent) continue;
                }
                else if (pid > 0)
                {
                    try { Process.GetProcessById(pid); continue; }
                    catch (ArgumentException) { }
                    catch { continue; }
                }
                try { File.Delete(file); removed++; } catch { }
            }
            return removed;
        }

        public void Trim(int maxMB, int maxDays, int maxFiles)
        {
            if (!Directory.Exists(CacheDir)) return;
            if (maxMB < 0) maxMB = 0;
            if (maxDays < 0) maxDays = 0;
            if (maxFiles < 0) maxFiles = 0;
            CleanupTemp(false);
            var arr = new List<FileInfo>();
            foreach (var file in Directory.GetFiles(CacheDir, "preview_*.cache"))
            {
                try { arr.Add(new FileInfo(file)); } catch { }
            }
            arr = arr.OrderByDescending(f => f.LastWriteTime).ToList();
            long total = 0;
            var kept = 0;
            foreach (var item in arr)
            {
                var expired = maxDays > 0 && (DateTime.Now - item.LastWriteTime).TotalDays > maxDays;
                var tooMany = maxFiles > 0 && kept >= maxFiles;
                var tooLarge = maxMB > 0 && total + item.Length > (long)maxMB * 1024 * 1024;
                if (expired || tooMany || tooLarge)
                {
                    try { item.Delete(); } catch { }
                }
                else
                {
                    total += item.Length;
                    kept++;
                }
            }
        }

        public int Clear()
        {
            if (!Directory.Exists(CacheDir)) return 0;
            var count = 0;
            foreach (var file in Directory.GetFiles(CacheDir, "preview_*.cache"))
            {
                try { File.Delete(file); count++; } catch { }
            }
            count += CleanupTemp(false);
            return count;
        }
    }
}
