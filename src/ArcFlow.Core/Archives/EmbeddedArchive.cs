using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ArcFlow.Core.Archives
{
    public sealed class EmbeddedProbeResult
    {
        public bool Found { get; set; }
        public string Format { get; set; }
        public string Ext { get; set; }
        public long Offset { get; set; }
        public long End { get; set; }
        public int Candidates { get; set; }
        public int Damaged { get; set; }
        public string Failure { get; set; }
        public bool Encrypted { get; set; }
        public bool Cancelled { get; set; }
        public bool EndKnown { get; set; }
        public string Error { get; set; }
        public string Reason { get; set; }
        public string SplitPart { get; set; }

        public EmbeddedProbeResult()
        {
            Format = ""; Ext = ""; Failure = "no-candidate"; EndKnown = true; Error = ""; Reason = ""; SplitPart = "";
        }
    }

    public sealed class SplitVolumeInfoResult
    {
        public bool Detected;
        public string Kind = "";
        public string Format = "";
        public long VolumeIndex = -1;
        public long TotalVolumes;
        public bool IsVolume;
        public bool NeedsMoreVolumes;
        public bool HeaderEncrypted;
        public string Error = "";
    }

    public sealed class ZipTailInfoResult
    {
        public long EocdAbs, EocdEnd;
        public int CommentLen;
        public long Disk, CdDisk, EntDisk, EntTotal, CdSize, CdOff, CdAbs;
        public bool Zip64;
        public long Z64Abs = -1, Z64OffRel = -1;
        public long ZipStart, ZipStartLoc = -1;
    }

    public sealed class EmbeddedConfirmInfo
    {
        public string Format { get; set; }
        public string Ext { get; set; }
        public long Offset { get; set; }
        public long End { get; set; }
        public bool Encrypted { get; set; }
        public bool EndKnown { get; set; }

        public EmbeddedConfirmInfo()
        {
            EndKnown = true;
        }
    }

    internal sealed class EmbeddedCandidate
    {
        public long Offset;
        public string Type;
    }

    internal sealed class ZipEocdCache
    {
        public readonly List<long> Positions = new List<long>();
        public readonly HashSet<long> Map = new HashSet<long>();
        public bool TailDone;
        public bool ForwardDone;
    }

    /// <summary>
    /// 内嵌/伪装压缩包探测（SmartZip 4.16 EmbeddedArchive.ahk 核心格式检测迁移）。
    /// 无可变静态状态；扫描状态都在局部变量/调用参数中。
    /// 暂未迁移：分卷结构识别与 &gt;=8MB ZIP 尾部快路径（上层 ArchiveDetect 迁移前补齐）。
    /// </summary>
    public static class EmbeddedArchive
    {
        public const int ChunkSize = 1048576;
        public const int SignatureOverlap = 15;
        public const int MaxCandidates = 20000;
        public const int MaxHeader = 4194304;
        public const int SliceChunk = 1048576;
        public const long FastTailZipMinSize = 8388608;

        private static readonly byte[] Rar4Magic = { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00 };
        private static readonly byte[] Rar5Magic = { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00 };
        private static readonly byte[] SevenZipMagic = { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C };

        public static string Label(string type)
        {
            switch ((type ?? "").ToLowerInvariant())
            {
                case "zip": return "ZIP";
                case "rar4": return "RAR4";
                case "rar5": return "RAR5";
                case "7z": return "7z";
            }
            return "";
        }

        public static EmbeddedProbeResult Probe(string path, Func<bool> cancel = null, Action<long, long> progress = null)
        {
            var result = new EmbeddedProbeResult();
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path))
                return result;
            long size;
            try { size = new FileInfo(path).Length; }
            catch (Exception ex)
            {
                result.Failure = "error"; result.Error = ex.Message; return result;
            }
            if (size < 24) return result;
            FileStream fs = null;
            try
            {
                fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (cancel != null && cancel()) { result.Failure = "cancelled"; result.Cancelled = true; return result; }
                var reject = SplitPartRejectInfo(path, fs, size);
                if (reject != null)
                {
                    result.Failure = "split-part";
                    result.Format = reject.Format;
                    result.Offset = 0;
                    result.SplitPart = reject.Kind;
                    result.Reason = reject.Reason;
                    return result;
                }
                if (size >= FastTailZipMinSize)
                {
                    var fast = FastTailZip(fs, size);
                    if (fast != null) return fast;
                }
                var candidates = new List<EmbeddedCandidate>();
                long basePos = 0;
                while (basePos < size)
                {
                    if (cancel != null && cancel()) { result.Failure = "cancelled"; result.Cancelled = true; return result; }
                    var want = (int)Math.Min(ChunkSize + SignatureOverlap, size - basePos);
                    if (want < 8) break;
                    var chunk = ReadAt(fs, basePos, want);
                    if (chunk.Length < 8) break;
                    CollectCandidates(chunk, basePos, candidates);
                    if (progress != null) progress(Math.Min(basePos + chunk.Length, size), size);
                    if (candidates.Count >= MaxCandidates) break;
                    basePos += ChunkSize;
                }

                if (candidates.Count == 0) return result;
                var sorted = candidates.Select((c, i) => new { c, i }).OrderBy(x => x.c.Offset).ThenBy(x => x.i).Select(x => x.c).ToList();
                EmbeddedConfirmInfo firstValid = null;
                CandidateInfo firstDamaged = null;
                int validCount = 0, damagedCount = 0;
                long lastOffset = -1;
                var zipCache = new ZipEocdCache();
                foreach (var item in sorted)
                {
                    if (cancel != null && cancel()) { result.Failure = "cancelled"; result.Cancelled = true; return result; }
                    if (item.Offset == lastOffset) continue;
                    lastOffset = item.Offset;
                    var info = Confirm(fs, size, item.Offset, item.Type, zipCache);
                    if (info != null)
                    {
                        validCount++;
                        if (firstValid == null) firstValid = info;
                    }
                    else if (QuickCheck(fs, size, item.Offset, item.Type))
                    {
                        damagedCount++;
                        if (item.Type == "rar5" && Rar5HeaderType(fs, size, item.Offset) == 4)
                            result.Encrypted = true;
                        if (firstDamaged == null) firstDamaged = new CandidateInfo { Offset = item.Offset, Type = item.Type };
                    }
                }
                if (firstValid != null)
                {
                    result.Found = true;
                    result.Format = firstValid.Format;
                    result.Ext = firstValid.Ext;
                    result.Offset = firstValid.Offset;
                    result.End = firstValid.End;
                    result.Candidates = validCount;
                    result.Damaged = damagedCount;
                    result.Failure = "none";
                    result.Encrypted = firstValid.Encrypted;
                    result.EndKnown = firstValid.EndKnown;
                    return result;
                }
                result.Damaged = damagedCount;
                if (damagedCount > 0 && firstDamaged != null)
                {
                    result.Failure = "damaged";
                    result.Format = Label(firstDamaged.Type);
                    result.Offset = firstDamaged.Offset;
                }
                return result;
            }
            catch (Exception ex)
            {
                result.Failure = "error"; result.Error = ex.Message; return result;
            }
            finally
            {
                if (fs != null) fs.Dispose();
            }
        }

        private sealed class CandidateInfo { public long Offset; public string Type; }

        private static bool QuickCheck(FileStream f, long size, long offset, string type)
        {
            switch (type)
            {
                case "zip": return ZipHeaderOk(f, size, offset);
                case "rar4": return Rar4HeadOk(f, size, offset);
                case "rar5": return Rar5HeadOk(f, size, offset);
                case "7z": return SevenZipHeadOk(f, size, offset);
            }
            return false;
        }

        public static EmbeddedConfirmInfo NativeAtZero(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) return null;
            long size;
            try { size = new FileInfo(path).Length; } catch { return null; }
            if (size < 24) return null;
            FileStream fs = null;
            try
            {
                fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var head = ReadAt(fs, 0, 8);
                if (head.Length < 8) return null;
                EmbeddedConfirmInfo info = null;
                if (U32(head, 0) == 0x04034B50)
                    info = ConfirmZip(fs, size, 0, new ZipEocdCache());
                else if (Matches(head, 0, Rar4Magic))
                    info = ConfirmRar4(fs, size, 0);
                else if (Matches(head, 0, Rar5Magic))
                    info = ConfirmRar5(fs, size, 0);
                else if (Matches(head, 0, SevenZipMagic))
                    info = Confirm7z(fs, size, 0);
                if (info == null) return null;
                if (info.End != size) return null;
                if (!info.EndKnown)
                {
                    if (!(info.Encrypted && info.Format == "RAR5" && info.End == size))
                        return null;
                }
                return info;
            }
            catch { return null; }
            finally { if (fs != null) fs.Dispose(); }
        }

        public static string NativeMagic(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) return "";
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var head = ReadAt(fs, 0, 8);
                    if (head.Length < 8) return "";
                    if (U32(head, 0) == 0x04034B50) return "ZIP";
                    if (Matches(head, 0, Rar4Magic)) return "RAR4";
                    if (Matches(head, 0, Rar5Magic)) return "RAR5";
                    if (Matches(head, 0, SevenZipMagic)) return "7z";
                    return "";
                }
            }
            catch { return ""; }
        }

        public static bool Slice(string path, long offset, long end, string dest, Func<bool> cancel = null, Action<long, long> progress = null)
        {
            try
            {
                var size = new FileInfo(path).Length;
                if (offset < 0 || end <= offset || end > size) return false;
                using (var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var dst = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    src.Seek(offset, SeekOrigin.Begin);
                    var remaining = end - offset;
                    var buf = new byte[SliceChunk];
                    while (remaining > 0)
                    {
                        if (cancel != null && cancel()) return false;
                        var want = (int)Math.Min(SliceChunk, remaining);
                        var got = src.Read(buf, 0, want);
                        if (got < 1) return false;
                        dst.Write(buf, 0, got);
                        remaining -= got;
                        if (progress != null) progress(end - offset - remaining, end - offset);
                    }
                    return true;
                }
            }
            catch { return false; }
        }

        private static void CollectCandidates(byte[] buf, long basePos, List<EmbeddedCandidate> list)
        {
            for (var p = 0; p < buf.Length && p < ChunkSize; p++)
            {
                if (buf[p] != 0x50) continue;
                if (p + 4 <= buf.Length && U32(buf, p) == 0x04034B50)
                    list.Add(new EmbeddedCandidate { Offset = basePos + p, Type = "zip" });
            }
            for (var p = 0; p < buf.Length && p < ChunkSize; p++)
            {
                if (buf[p] != 0x52) continue;
                if (p + 8 <= buf.Length && buf[p + 1] == 0x61 && buf[p + 2] == 0x72 && buf[p + 3] == 0x21 && buf[p + 4] == 0x1A && buf[p + 5] == 0x07)
                {
                    if (buf[p + 6] == 0x00) list.Add(new EmbeddedCandidate { Offset = basePos + p, Type = "rar4" });
                    else if (buf[p + 6] == 0x01 && buf[p + 7] == 0x00) list.Add(new EmbeddedCandidate { Offset = basePos + p, Type = "rar5" });
                }
            }
            for (var p = 0; p < buf.Length && p < ChunkSize; p++)
            {
                if (buf[p] != 0x37) continue;
                if (p + 6 <= buf.Length && buf[p + 1] == 0x7A && buf[p + 2] == 0xBC && buf[p + 3] == 0xAF && buf[p + 4] == 0x27 && buf[p + 5] == 0x1C)
                    list.Add(new EmbeddedCandidate { Offset = basePos + p, Type = "7z" });
            }
        }

        internal static EmbeddedConfirmInfo Confirm(FileStream f, long size, long offset, string type, ZipEocdCache zipCache = null)
        {
            switch (type)
            {
                case "zip": return ConfirmZip(f, size, offset, zipCache);
                case "rar4": return ConfirmRar4(f, size, offset);
                case "rar5": return ConfirmRar5(f, size, offset);
                case "7z": return Confirm7z(f, size, offset);
            }
            return null;
        }

        private static EmbeddedConfirmInfo ConfirmZip(FileStream f, long size, long offset, ZipEocdCache cache = null)
        {
            if (!ZipHeaderOk(f, size, offset)) return null;
            var eocd = FindZipEocd(f, size, offset, cache ?? new ZipEocdCache());
            if (eocd == null) return null;
            return new EmbeddedConfirmInfo { Format = "ZIP", Ext = "zip", Offset = offset, End = eocd.End };
        }

        private sealed class EndInfo { public long End; }

        private static bool ZipHeaderOk(FileStream f, long size, long offset)
        {
            if (offset + 30 > size) return false;
            var h = ReadAt(f, offset, 30);
            if (h.Length != 30 || U32(h, 0) != 0x04034B50) return false;
            var version = U16(h, 4);
            var flags = U16(h, 6);
            var method = U16(h, 8);
            var nameLen = U16(h, 26);
            var extraLen = U16(h, 28);
            if (version > 63 || (flags & 0xE000) != 0 || method > 99) return false;
            if (nameLen < 1 || nameLen > 4096 || extraLen > 4096) return false;
            if (offset + 30 + nameLen + extraLen > size) return false;
            var name = ReadAt(f, offset + 30, nameLen);
            return name.Length == nameLen && ValidZipName(name);
        }

        private static bool ValidZipName(byte[] buf)
        {
            if (buf.Length == 0) return false;
            foreach (var b in buf)
            {
                if (b == 0) return false;
                if (b < 0x20 && b != 0x09) return false;
            }
            return true;
        }

        private static EndInfo FindZipEocd(FileStream f, long size, long start, ZipEocdCache cache)
        {
            if (!cache.TailDone)
            {
                cache.TailDone = true;
                var tailLen = (int)Math.Min(size, 65557);
                if (tailLen >= 22)
                {
                    var tailBase = size - tailLen;
                    var tail = ReadAt(f, tailBase, tailLen);
                    if (tail.Length == tailLen)
                    {
                        for (var i = tailLen - 22; i >= 0; i--)
                            if (i + 4 <= tail.Length && U32(tail, i) == 0x06054B50)
                                AddZipEocdPosition(cache, tailBase + i);
                    }
                }
            }
            var result = ValidateCachedZipEocds(f, size, start, cache);
            if (result != null) return result;
            if (!cache.ForwardDone)
            {
                cache.ForwardDone = true;
                long pos = 0;
                while (pos < size)
                {
                    var want = (int)Math.Min(ChunkSize + 3, size - pos);
                    if (want < 4) break;
                    var chunk = ReadAt(f, pos, want);
                    if (chunk.Length < 4) break;
                    for (var p = 0; p < chunk.Length; p++)
                    {
                        if (chunk[p] != 0x50) continue;
                        if (p + 4 <= chunk.Length && U32(chunk, p) == 0x06054B50)
                            AddZipEocdPosition(cache, pos + p);
                    }
                    pos += ChunkSize;
                }
                return ValidateCachedZipEocds(f, size, start, cache);
            }
            return null;
        }

        private static void AddZipEocdPosition(ZipEocdCache cache, long pos)
        {
            if (cache.Map.Contains(pos)) return;
            cache.Map.Add(pos);
            if (cache.Positions.Count < 20000) cache.Positions.Add(pos);
        }

        private static EndInfo ValidateCachedZipEocds(FileStream f, long size, long start, ZipEocdCache cache)
        {
            foreach (var eocdAbs in cache.Positions)
            {
                var r = ValidateZipEocd(f, size, start, eocdAbs);
                if (r != null) return r;
            }
            return null;
        }

        private static EndInfo ValidateZipEocd(FileStream f, long size, long start, long eocdAbs)
        {
            if (eocdAbs < start || eocdAbs + 22 > size) return null;
            var e = ReadAt(f, eocdAbs, 22);
            if (e.Length != 22 || U32(e, 0) != 0x06054B50) return null;
            var commentLen = U16(e, 20);
            if (eocdAbs + 22 + commentLen > size) return null;
            var zip64 = ValidateZip64(f, size, start, eocdAbs, commentLen);
            if (zip64 != null) return zip64;
            var total = U16(e, 10);
            var cdSize = U32(e, 12);
            var cdOff = U32(e, 16);
            if (total == 0) return null;
            if (total == 0xFFFF || cdSize == 0xFFFFFFFF || cdOff == 0xFFFFFFFF)
                return ValidateZip64(f, size, start, eocdAbs, commentLen);
            if (cdSize < 46) return null;
            if (eocdAbs - cdSize - cdOff != start) return null;
            var cdAbs = start + cdOff;
            if (cdAbs + 46 > eocdAbs) return null;
            var h = ReadAt(f, cdAbs, 46);
            if (h.Length != 46 || U32(h, 0) != 0x02014B50) return null;
            var nameLen = U16(h, 28);
            var extraLen = U16(h, 30);
            var fieldLen = U16(h, 32);
            var localOff = U32(h, 42);
            if (46 + nameLen + extraLen + fieldLen > cdSize) return null;
            if (localOff >= cdOff) return null;
            var lh = ReadAt(f, start + localOff, 4);
            if (lh.Length != 4 || U32(lh, 0) != 0x04034B50) return null;
            return new EndInfo { End = eocdAbs + 22 + commentLen };
        }

        private static EndInfo ValidateZip64(FileStream f, long size, long start, long eocdAbs, int commentLen)
        {
            var locAbs = eocdAbs - 20;
            if (locAbs < start) return null;
            var loc = ReadAt(f, locAbs, 20);
            if (loc.Length != 20 || U32(loc, 0) != 0x07064B50) return null;
            var z64Off = U64(loc, 8);
            if (z64Off > (ulong)size) return null;
            var z64Abs = start + (long)z64Off;
            if (z64Abs < start || z64Abs + 12 > locAbs || z64Abs + 56 > size) return null;
            var z = ReadAt(f, z64Abs, 56);
            if (z.Length != 56 || U32(z, 0) != 0x06064B50) return null;
            var recSize = U64(z, 4);
            if (recSize < 44 || recSize > (ulong)size || z64Abs + 12 + (long)recSize != locAbs) return null;
            var total = U64(z, 32);
            var cdSize = U64(z, 40);
            var cdOff = U64(z, 48);
            if (total == 0 || cdSize < 46 || cdOff > (ulong)size || cdSize > (ulong)size || cdOff + cdSize != z64Off) return null;
            var cdAbs = start + (long)cdOff;
            if (cdAbs < start || cdAbs + 46 > z64Abs) return null;
            var h = ReadAt(f, cdAbs, 46);
            if (h.Length != 46 || U32(h, 0) != 0x02014B50) return null;
            if (46UL + (ulong)U16(h, 28) + (ulong)U16(h, 30) + (ulong)U16(h, 32) > cdSize) return null;
            return new EndInfo { End = eocdAbs + 22 + commentLen };
        }

        private static EmbeddedConfirmInfo ConfirmRar4(FileStream f, long size, long offset)
        {
            if (offset + 8 > size) return null;
            var marker = ReadAt(f, offset, 8);
            if (marker.Length != 8 || !Matches(marker, 0, Rar4Magic)) return null;
            long pos = offset + 7;
            bool sawMain = false;
            int files = 0;
            while (true)
            {
                if (pos + 7 > size) return null;
                var head = ReadAt(f, pos, 7);
                if (head.Length != 7) return null;
                var crc16 = U16(head, 0);
                var type = head[2];
                var flags = U16(head, 3);
                var headSize = U16(head, 5);
                if (headSize < 7 || headSize > MaxHeader || pos + headSize > size) return null;
                var block = ReadAt(f, pos, headSize);
                if (block.Length != headSize) return null;
                if (crc16 != 0 && (Crc32(block, 2, headSize - 2) & 0xFFFF) != crc16) return null;
                ulong dataSize = 0;
                if (type == 0x73)
                {
                    if (headSize < 13) return null;
                    sawMain = true;
                }
                else if (type == 0x74)
                {
                    if (headSize < 32) return null;
                    var packSize = U32(block, 7);
                    var nameLen = U16(block, 26);
                    if (nameLen < 1 || nameLen > 4096 || 32 + nameLen > headSize || packSize > (ulong)size) return null;
                    files++;
                    dataSize = packSize;
                }
                else if (type == 0x7B)
                {
                    if (!sawMain || files < 1) return null;
                    return new EmbeddedConfirmInfo { Format = "RAR4", Ext = "rar", Offset = offset, End = pos + headSize };
                }
                else if (type == 0x72 || type == 0x75 || type == 0x76 || type == 0x77 || type == 0x78 || type == 0x79 || type == 0x7A)
                {
                    if ((flags & 0x8000) != 0)
                    {
                        if (headSize < 11) return null;
                        dataSize = U32(block, 7);
                    }
                }
                else return null;
                if (dataSize > (ulong)size) return null;
                var nextPos = pos + headSize + (long)dataSize;
                if (nextPos <= pos || nextPos > size) return null;
                pos = nextPos;
            }
        }

        private static bool Rar4HeadOk(FileStream f, long size, long offset)
        {
            var marker = ReadAt(f, offset, 8);
            if (marker.Length != 8 || !Matches(marker, 0, Rar4Magic)) return false;
            var pos = offset + 7;
            if (pos + 13 > size) return false;
            var b = ReadAt(f, pos, 7);
            if (b.Length != 7) return false;
            var crc16 = U16(b, 0);
            var type = b[2];
            var headSize = U16(b, 5);
            if (type != 0x73 || headSize < 13 || headSize > MaxHeader || pos + headSize > size) return false;
            var block = ReadAt(f, pos, headSize);
            if (block.Length != headSize) return false;
            return crc16 == 0 || (Crc32(block, 2, headSize - 2) & 0xFFFF) == crc16;
        }

        private static EmbeddedConfirmInfo ConfirmRar5(FileStream f, long size, long offset)
        {
            if (offset + 8 > size) return null;
            var marker = ReadAt(f, offset, 8);
            if (marker.Length != 8 || !Matches(marker, 0, Rar5Magic)) return null;
            long pos = offset + 8;
            bool sawMain = false;
            int files = 0, steps = 0;
            while (true)
            {
                steps++;
                if (steps > 2000000) return null;
                if (pos + 6 > size) return null;
                var prefix = ReadAt(f, pos, (int)Math.Min(16, size - pos));
                if (prefix.Length < 6) return null;
                var crc = U32(prefix, 0);
                var hs = ReadVint(prefix, 4, prefix.Length);
                if (hs == null) return null;
                var headerStart = pos + 4;
                var headerEnd = headerStart + hs.Length + hs.Value;
                if (hs.Value < 3 || hs.Value > MaxHeader || headerEnd > size) return null;
                var body = ReadAt(f, headerStart, (int)(headerEnd - headerStart));
                if (body.Length != headerEnd - headerStart) return null;
                if (Crc32(body, 0, body.Length) != crc) return null;
                var cur = hs.Length;
                var tv = ReadVint(body, cur, body.Length);
                if (tv == null) return null;
                var type = tv.Value;
                cur += tv.Length;
                var fv = ReadVint(body, cur, body.Length);
                if (fv == null) return null;
                var flags = fv.Value;
                cur += fv.Length;
                ulong dataSize = 0;
                if ((flags & 1) != 0)
                {
                    var ev = ReadVint(body, cur, body.Length);
                    if (ev == null) return null;
                    cur += ev.Length;
                }
                if ((flags & 2) != 0)
                {
                    var dv = ReadVint(body, cur, body.Length);
                    if (dv == null) return null;
                    dataSize = (ulong)dv.Value;
                    cur += dv.Length;
                }
                if (type == 1) sawMain = true;
                else if (type == 2) files++;
                else if (type == 5)
                {
                    if (!sawMain || files < 1) return null;
                    return new EmbeddedConfirmInfo { Format = "RAR5", Ext = "rar", Offset = offset, End = headerEnd };
                }
                else if (type == 4 && !sawMain)
                {
                    return new EmbeddedConfirmInfo { Format = "RAR5", Ext = "rar", Offset = offset, End = size, Encrypted = true, EndKnown = false };
                }
                else if (type != 3 && type != 4) return null;
                if (dataSize > (ulong)size) return null;
                var nextPos = headerEnd + (long)dataSize;
                if (nextPos <= pos || nextPos > size) return null;
                pos = nextPos;
            }
        }

        private static bool Rar5HeadOk(FileStream f, long size, long offset)
        {
            var marker = ReadAt(f, offset, 8);
            if (marker.Length != 8 || !Matches(marker, 0, Rar5Magic)) return false;
            return Rar5HeaderType(f, size, offset) >= 0;
        }

        private static int Rar5HeaderType(FileStream f, long size, long offset)
        {
            long pos = offset + 8;
            if (pos + 6 > size) return -1;
            var prefix = ReadAt(f, pos, (int)Math.Min(16, size - pos));
            if (prefix.Length < 6) return -1;
            var crc = U32(prefix, 0);
            var hs = ReadVint(prefix, 4, prefix.Length);
            if (hs == null) return -1;
            var headerStart = pos + 4;
            var headerEnd = headerStart + hs.Length + hs.Value;
            if (hs.Value < 3 || hs.Value > MaxHeader || headerEnd > size) return -1;
            var body = ReadAt(f, headerStart, (int)(headerEnd - headerStart));
            if (body.Length != headerEnd - headerStart || Crc32(body, 0, body.Length) != crc) return -1;
            var tv = ReadVint(body, hs.Length, body.Length);
            return tv == null ? -1 : (int)tv.Value;
        }

        public static bool Rar5HeaderEncrypted(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) return false;
            try
            {
                var size = new FileInfo(path).Length;
                if (size < 8) return false;
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var marker = ReadAt(f, 0, 8);
                    if (marker.Length != 8 || !Matches(marker, 0, Rar5Magic)) return false;
                    return Rar5HeaderType(f, size, 0) == 4;
                }
            }
            catch { return false; }
        }

        private static EmbeddedConfirmInfo Confirm7z(FileStream f, long size, long offset)
        {
            if (offset + 32 > size) return null;
            var h = ReadAt(f, offset, 32);
            if (h.Length != 32 || !Matches(h, 0, SevenZipMagic)) return null;
            if (h[6] != 0 || h[7] > 4) return null;
            var startCrc = U32(h, 8);
            if (Crc32(h, 12, 20) != startCrc) return null;
            var nextOff = U64(h, 12);
            var nextSize = U64(h, 20);
            var nextCrc = U32(h, 28);
            if (nextSize < 1 || nextSize > 268435456UL) return null;
            var basePos = offset + 32;
            if (nextOff > (ulong)(size - basePos)) return null;
            var nextPos = basePos + (long)nextOff;
            if (nextPos < basePos || nextPos > size) return null;
            if (nextSize > (ulong)(size - nextPos)) return null;
            var endPos = nextPos + (long)nextSize;
            if (endPos <= offset || endPos > size) return null;
            var next = ReadAt(f, nextPos, (int)nextSize);
            if ((ulong)next.Length != nextSize || Crc32(next, 0, next.Length) != nextCrc) return null;
            var id = next[0];
            if (!(id == 0 || id == 1 || id == 0x17)) return null;
            return new EmbeddedConfirmInfo { Format = "7z", Ext = "7z", Offset = offset, End = endPos };
        }

        private static bool SevenZipHeadOk(FileStream f, long size, long offset)
        {
            if (offset + 32 > size) return false;
            var h = ReadAt(f, offset, 32);
            if (h.Length != 32 || !Matches(h, 0, SevenZipMagic)) return false;
            if (h[6] != 0 || h[7] > 4) return false;
            return Crc32(h, 12, 20) == U32(h, 8);
        }

        public static SplitVolumeInfoResult SplitVolumeInfo(string path)
        {
            var result = new SplitVolumeInfoResult();
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) return result;
            long size;
            try { size = new FileInfo(path).Length; } catch { return result; }
            if (size < 8) return result;
            FileStream f = null;
            try
            {
                f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var head = ReadAt(f, 0, 8);
                if (head.Length < 8) return result;
                if (Matches(head, 0, Rar4Magic)) return Rar4VolumeInfo(f, size);
                if (Matches(head, 0, Rar5Magic)) return Rar5VolumeInfo(f, size);
                return ZipSplitInfo(f, size);
            }
            catch (Exception ex) { result.Error = ex.Message; return result; }
            finally { if (f != null) f.Dispose(); }
        }

        public static ZipTailInfoResult ZipTailInfo(FileStream f, long size)
        {
            if (f == null || size < 22) return null;
            var tailLen = (int)Math.Min(size, 65557);
            var tailBase = size - tailLen;
            var tail = ReadAt(f, tailBase, tailLen);
            if (tail.Length != tailLen) return null;
            for (var i = tailLen - 22; i >= 0; i--)
            {
                if (U32(tail, i) != 0x06054B50) continue;
                var commentLen = U16(tail, i + 20);
                if (i + 22 + commentLen <= tailLen)
                {
                    var info = ParseZipTailEocd(f, size, tail, tailBase, i, commentLen);
                    if (info != null) return info;
                }
            }
            return null;
        }

        public static ZipTailInfoResult ZipTailInfoFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) return null;
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    return ZipTailInfo(f, f.Length);
            }
            catch { return null; }
        }

        private static ZipTailInfoResult ParseZipTailEocd(FileStream f, long size, byte[] tail, long tailBase, int i, int commentLen)
        {
            var eocdAbs = tailBase + i;
            var eocdEnd = eocdAbs + 22 + commentLen;
            long disk = U16(tail, i + 4);
            long cdDisk = U16(tail, i + 6);
            long entDisk = U16(tail, i + 8);
            long entTotal = U16(tail, i + 10);
            long cdSize = U32(tail, i + 12);
            long cdOff = U32(tail, i + 16);
            bool zip64 = false;
            long z64Abs = -1;
            long z64OffRel = -1;
            var locAbs = eocdAbs - 20;
            if (locAbs >= 0)
            {
                var loc = ReadAt(f, locAbs, 20);
                if (loc.Length == 20 && U32(loc, 0) == 0x07064B50)
                {
                    z64OffRel = (long)U64(loc, 8);
                    z64Abs = FindZip64Record(f, locAbs, z64OffRel);
                    if (z64Abs >= 0)
                    {
                        var z = ReadAt(f, z64Abs, 56);
                        if (z.Length == 56 && U32(z, 0) == 0x06064B50)
                        {
                            disk = U32(z, 16);
                            cdDisk = U32(z, 20);
                            entDisk = (long)U64(z, 24);
                            entTotal = (long)U64(z, 32);
                            cdSize = (long)U64(z, 40);
                            cdOff = (long)U64(z, 48);
                            zip64 = true;
                        }
                    }
                }
            }
            if (!zip64)
            {
                if (entTotal == 0 || entTotal == 0xFFFF || cdSize == 0xFFFFFFFF || cdOff == 0xFFFFFFFF
                    || disk == 0xFFFF || cdDisk == 0xFFFF || entDisk == 0xFFFF)
                    return null;
            }
            if (entTotal <= 0 || cdSize < 46 || cdSize > size || cdOff < 0) return null;
            long cdAbs;
            if (zip64)
            {
                if (z64Abs < 0 || z64Abs < cdSize) return null;
                cdAbs = z64Abs - cdSize;
            }
            else
            {
                if (eocdAbs < cdSize) return null;
                cdAbs = eocdAbs - cdSize;
            }
            if (cdAbs < 0 || cdAbs + 46 > size) return null;
            var sig = ReadAt(f, cdAbs, 4);
            if (sig.Length != 4 || U32(sig, 0) != 0x02014B50) return null;
            var zipStart = cdAbs - cdOff;
            long zipStartLoc = -1;
            if (zip64 && z64OffRel >= 0)
            {
                var cand = z64Abs - z64OffRel;
                if (cand >= 0) zipStartLoc = cand;
            }
            return new ZipTailInfoResult
            {
                EocdAbs = eocdAbs, EocdEnd = eocdEnd, CommentLen = commentLen,
                Disk = disk, CdDisk = cdDisk, EntDisk = entDisk, EntTotal = entTotal,
                CdSize = cdSize, CdOff = cdOff, CdAbs = cdAbs, Zip64 = zip64,
                Z64Abs = z64Abs, Z64OffRel = z64OffRel, ZipStart = zipStart, ZipStartLoc = zipStartLoc
            };
        }

        public static bool ValidZip64At(FileStream f, long locAbs, long z64Abs)
        {
            if (z64Abs < 0 || z64Abs + 12 > locAbs) return false;
            var h = ReadAt(f, z64Abs, 12);
            if (h.Length != 12 || U32(h, 0) != 0x06064B50) return false;
            var recSize = (long)U64(h, 4);
            return recSize >= 44 && z64Abs + 12 + recSize == locAbs;
        }

        public static long FindZip64Record(FileStream f, long locAbs, long z64OffRel)
        {
            if (locAbs >= 56 && ValidZip64At(f, locAbs, locAbs - 56)) return locAbs - 56;
            var minPos = Math.Max(0, locAbs - 1048576);
            for (var pos = locAbs - 57; pos >= minPos; pos--)
            {
                var h = ReadAt(f, pos, 4);
                if (h.Length == 4 && U32(h, 0) == 0x06064B50 && ValidZip64At(f, locAbs, pos))
                    return pos;
            }
            if (z64OffRel >= 0 && z64OffRel < locAbs && ValidZip64At(f, locAbs, z64OffRel))
                return z64OffRel;
            return -1;
        }

        private static EmbeddedProbeResult FastTailZip(FileStream f, long size)
        {
            var info = ZipTailInfo(f, size);
            if (info == null) return null;
            var starts = new List<long>();
            if (info.ZipStart >= 0) starts.Add(info.ZipStart);
            if (info.ZipStartLoc >= 0 && info.ZipStartLoc != info.ZipStart) starts.Add(info.ZipStartLoc);
            foreach (var start in starts)
            {
                if (start < 0 || start + 30 > size) continue;
                if (!ZipHeaderOk(f, size, start)) continue;
                var zipCache = new ZipEocdCache();
                if (ConfirmZip(f, size, start, zipCache) == null) continue;
                return new EmbeddedProbeResult
                {
                    Found = true, Format = "ZIP", Ext = "zip", Offset = start, End = info.EocdEnd,
                    Candidates = 1, Damaged = 0, Failure = "none", Encrypted = false, EndKnown = true, Cancelled = false
                };
            }
            return null;
        }

        public static string SplitPartNameKind(string name)
        {
            if (Regex.IsMatch(name ?? "", @"\.z[0-9]{2,}$", RegexOptions.IgnoreCase)) return "zip-split";
            if (Regex.IsMatch(name ?? "", "\\.part\\d+\\.rar$", RegexOptions.IgnoreCase)) return "rar-part";
            if (Regex.IsMatch(name ?? "", @"(?:\.0[0-9]{2,}|\.(?:7z|zip|rar)\.[0-9]{3,})$", RegexOptions.IgnoreCase)) return "numeric";
            if (Regex.IsMatch(name ?? "", "\\.[r-z]\\d\\d$", RegexOptions.IgnoreCase)) return "rar-old";
            return "";
        }

        private static bool SplitPartHeadValid(FileStream f, long size)
        {
            if (f == null || size < 4) return false;
            var h = ReadAt(f, 0, (int)Math.Min(size, 8));
            if (h.Length < 4) return false;
            var magic = U32(h, 0);
            if (magic == 0x04034B50 || magic == 0x06054B50 || magic == 0x06064B50 || magic == 0x07064B50)
                return true;
            if (h.Length >= 8 && Matches(h, 0, Rar4Magic)) return true;
            if (h.Length >= 8 && Matches(h, 0, Rar5Magic)) return true;
            if (h.Length >= 6 && Matches(h, 0, SevenZipMagic)) return true;
            return false;
        }

        public sealed class SplitRejectInfo
        {
            public string Kind = "";
            public long Offset;
            public string Format = "";
            public string Reason = "";
        }

        internal static SplitRejectInfo SplitPartRejectInfo(string path, FileStream f, long size)
        {
            var name = Path.GetFileName(path);
            var kind = SplitPartNameKind(name);
            if (kind == "") return null;
            if (SplitPartHeadValid(f, size)) return null;
            if (kind == "zip-split")
            {
                var h = ReadAt(f, 0, 2);
                var isPk = h.Length == 2 && U16(h, 0) == 0x4B50;
                if (!isPk && size < 1048576) return null;
            }
            return new SplitRejectInfo
            {
                Kind = kind, Offset = 0, Format = "",
                Reason = "分卷不齐全，停止解压：缺少主卷或分卷已损坏（" + name + " 头部不是有效的本地文件头/主卷结构，疑似孤儿或损坏分卷；已跳过整文件内嵌扫描）"
            };
        }

        public static bool IsSplitZipPart(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) return false;
            try
            {
                if (new FileInfo(path).Length < 4) return false;
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var head = ReadAt(f, 0, 4);
                    if (head.Length < 4) return false;
                    var magic = U32(head, 0);
                    var isLocal = magic == 0x04034B50;
                    var isDataDescriptor = magic == 0x08074B50;
                    if (!isLocal && !isDataDescriptor) return false;
                    return ZipTailInfo(f, f.Length) == null;
                }
            }
            catch { return false; }
        }

        public static bool ZipEntrySpansVolumes(FileStream f, long size, ZipTailInfoResult info)
        {
            if (info == null || info.CdAbs < 0 || info.CdAbs + 46 > size) return false;
            var hdr = ReadAt(f, info.CdAbs, 46);
            if (hdr.Length != 46 || U32(hdr, 0) != 0x02014B50) return false;
            long compSize = U32(hdr, 20);
            long uncompSize = U32(hdr, 24);
            var nameLen = U16(hdr, 28);
            var extraLen = U16(hdr, 30);
            long diskStart = U16(hdr, 34);
            long localOff = U32(hdr, 42);
            if (diskStart > 0 && diskStart != 0xFFFF) return true;
            if (extraLen > 0 && info.CdAbs + 46 + nameLen + extraLen <= size)
            {
                var extra = ReadAt(f, info.CdAbs + 46 + nameLen, Math.Min(extraLen, 65535));
                var pos = 0;
                while (pos + 4 <= extra.Length)
                {
                    var id = U16(extra, pos);
                    var len = U16(extra, pos + 2);
                    pos += 4;
                    if (pos + len > extra.Length) break;
                    if (id == 0x0001)
                    {
                        var p = pos;
                        if (uncompSize == 0xFFFFFFFF && p + 8 <= pos + len)
                        {
                            uncompSize = (long)U64(extra, p); p += 8;
                        }
                        if (compSize == 0xFFFFFFFF && p + 8 <= pos + len)
                        {
                            compSize = (long)U64(extra, p); p += 8;
                        }
                        if (localOff == 0xFFFFFFFF && p + 8 <= pos + len)
                        {
                            localOff = (long)U64(extra, p); p += 8;
                        }
                        if (diskStart == 0xFFFF && p + 4 <= pos + len)
                            diskStart = U32(extra, p);
                        break;
                    }
                    pos += len;
                }
            }
            if (diskStart > 0 && diskStart != 0xFFFF) return true;
            if (compSize != 0xFFFFFFFF && localOff != 0xFFFFFFFF)
            {
                try
                {
                    if (localOff + 30 + nameLen + compSize > size) return true;
                }
                catch (OverflowException) { return true; }
            }
            return false;
        }

        private static SplitVolumeInfoResult ZipSplitInfo(FileStream f, long size)
        {
            var result = new SplitVolumeInfoResult { Format = "ZIP" };
            var info = ZipTailInfo(f, size);
            if (info == null) return result;
            var disk = info.Disk;
            var cdDisk = info.CdDisk;
            var entDisk = info.EntDisk;
            var entTotal = info.EntTotal;
            var isSplit = disk > 0 || cdDisk > 0 || (entTotal > 0 && entDisk != entTotal);
            var spans = false;
            if (!isSplit)
            {
                spans = ZipEntrySpansVolumes(f, size, info);
                isSplit = spans;
            }
            if (!isSplit) return result;
            result.Detected = true;
            result.Kind = "zip-split";
            result.IsVolume = true;
            var fracIndex = disk > 0 ? disk : (cdDisk > 0 ? cdDisk : 0);
            if (fracIndex < 1 && spans) fracIndex = 1;
            result.VolumeIndex = fracIndex;
            var maxDisk = Math.Max(disk, cdDisk);
            result.TotalVolumes = Math.Max(maxDisk + 1, fracIndex + 1);
            result.NeedsMoreVolumes = result.VolumeIndex > 0;
            return result;
        }

        private static SplitVolumeInfoResult Rar4VolumeInfo(FileStream f, long size)
        {
            var result = new SplitVolumeInfoResult { Kind = "rar4", Format = "RAR4" };
            if (size < 8) return result;
            var marker = ReadAt(f, 0, 8);
            if (marker.Length != 8 || !Matches(marker, 0, Rar4Magic)) return result;
            long pos = 7;
            bool sawMain = false, isVolume = false, more = false, endFound = false;
            while (true)
            {
                if (pos + 7 > size) break;
                var head = ReadAt(f, pos, 7);
                if (head.Length != 7) break;
                var crc16 = U16(head, 0);
                var type = head[2];
                var flags = U16(head, 3);
                var headSize = U16(head, 5);
                if (headSize < 7 || headSize > MaxHeader || pos + headSize > size) break;
                var block = ReadAt(f, pos, headSize);
                if (block.Length != headSize) break;
                if (crc16 != 0 && (Crc32(block, 2, headSize - 2) & 0xFFFF) != crc16) break;
                long dataSize = 0;
                if (type == 0x73)
                {
                    sawMain = true;
                    if (headSize < 13) break;
                    isVolume = (flags & 0x0001) != 0;
                    result.HeaderEncrypted = (flags & 0x0080) != 0;
                    if (!isVolume || result.HeaderEncrypted) break;
                }
                else if (type == 0x74)
                {
                    if (headSize < 32) break;
                    var packSize = U32(block, 7);
                    var nameLen = U16(block, 26);
                    if (nameLen < 1 || nameLen > 4096 || 32 + nameLen > headSize || packSize > (ulong)size) break;
                    if ((flags & 0x0002) != 0) more = true;
                    dataSize = packSize;
                }
                else if (type == 0x7B)
                {
                    endFound = true;
                    if ((flags & 0x0001) != 0) more = true;
                    break;
                }
                else if ((flags & 0x8000) != 0)
                {
                    if (headSize < 11) break;
                    dataSize = U32(block, 7);
                }
                var nextPos = pos + headSize + dataSize;
                if (nextPos <= pos || nextPos > size) break;
                pos = nextPos;
            }
            if (sawMain && isVolume)
            {
                result.Detected = true;
                result.IsVolume = true;
                result.VolumeIndex = 0;
                result.NeedsMoreVolumes = !result.HeaderEncrypted && (more || !endFound);
            }
            return result;
        }

        private static SplitVolumeInfoResult Rar5VolumeInfo(FileStream f, long size)
        {
            var result = new SplitVolumeInfoResult { Kind = "rar5", Format = "RAR5" };
            if (size < 8) return result;
            var marker = ReadAt(f, 0, 8);
            if (marker.Length != 8 || !Matches(marker, 0, Rar5Magic)) return result;
            long pos = 8;
            bool sawMain = false, isVolume = false, more = false, endFound = false;
            var steps = 0;
            while (true)
            {
                steps++;
                if (steps > 2000) break;
                if (pos + 6 > size) break;
                var prefix = ReadAt(f, pos, (int)Math.Min(16, size - pos));
                if (prefix.Length < 6) break;
                var crc = U32(prefix, 0);
                var hs = ReadVint(prefix, 4, prefix.Length);
                if (hs == null) break;
                var headerStart = pos + 4;
                var headerEnd = headerStart + hs.Length + hs.Value;
                if (hs.Value < 3 || hs.Value > MaxHeader || headerEnd > size) break;
                var body = ReadAt(f, headerStart, (int)(headerEnd - headerStart));
                if (body.Length != headerEnd - headerStart || Crc32(body, 0, body.Length) != crc) break;
                var cur = hs.Length;
                var tv = ReadVint(body, cur, body.Length);
                if (tv == null) break;
                var type = tv.Value;
                cur += tv.Length;
                var fv = ReadVint(body, cur, body.Length);
                if (fv == null) break;
                var flags = fv.Value;
                cur += fv.Length;
                long dataSize = 0;
                if ((flags & 0x0001) != 0)
                {
                    var extra = ReadVint(body, cur, body.Length);
                    if (extra == null) break;
                    cur += extra.Length;
                }
                if ((flags & 0x0002) != 0)
                {
                    var data = ReadVint(body, cur, body.Length);
                    if (data == null) break;
                    dataSize = data.Value;
                    cur += data.Length;
                }
                if (type == 4 && !sawMain)
                {
                    result.HeaderEncrypted = true;
                    return result;
                }
                if (type == 1)
                {
                    sawMain = true;
                    var archiveFlags = ReadVint(body, cur, body.Length);
                    if (archiveFlags == null) break;
                    cur += archiveFlags.Length;
                    isVolume = (archiveFlags.Value & 0x0001) != 0;
                    long volumeIndex = 0;
                    if ((archiveFlags.Value & 0x0002) != 0)
                    {
                        var volNum = ReadVint(body, cur, body.Length);
                        if (volNum != null) { volumeIndex = volNum.Value; cur += volNum.Length; }
                        else volumeIndex = -1;
                    }
                    result.IsVolume = isVolume;
                    result.VolumeIndex = volumeIndex;
                    if (!isVolume) return result;
                    result.Detected = true;
                    result.Kind = "rar5";
                    result.Format = "RAR5";
                }
                else if (type == 2)
                {
                    if ((flags & 0x0010) != 0) more = true;
                }
                else if (type == 5)
                {
                    endFound = true;
                    if (sawMain)
                    {
                        var endFlags = ReadVint(body, cur, body.Length);
                        if (endFlags != null && (endFlags.Value & 0x0001) != 0) more = true;
                    }
                    break;
                }
                else if (type != 3 && type != 4) break;
                var nextPos = headerEnd + dataSize;
                if (nextPos <= pos || nextPos > size) break;
                pos = nextPos;
            }
            if (sawMain && isVolume)
            {
                result.Detected = true;
                result.NeedsMoreVolumes = more || !endFound;
            }
            return result;
        }

        public static long SevenZipTotalSize(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) return 0;
            try
            {
                var size = new FileInfo(path).Length;
                if (size < 32) return 0;
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var h = ReadAt(f, 0, 32);
                    if (h.Length != 32 || !Matches(h, 0, SevenZipMagic)) return 0;
                    if (h[6] != 0 || h[7] > 4) return 0;
                    if (Crc32(h, 12, 20) != U32(h, 8)) return 0;
                    var nextOff = (long)U64(h, 12);
                    var nextSize = (long)U64(h, 20);
                    if (nextOff < 0 || nextSize < 1) return 0;
                    long total;
                    try { total = checked(32 + nextOff + nextSize); } catch (OverflowException) { return 0; }
                    if (total < 32) return 0;
                    return total;
                }
            }
            catch { return 0; }
        }

        public static bool IsZipStart(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) return false;
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var h = ReadAt(f, 0, 4);
                    if (h.Length != 4) return false;
                    var magic = U32(h, 0);
                    return magic == 0x04034B50 || magic == 0x06054B50 || magic == 0x06064B50 || magic == 0x07064B50;
                }
            }
            catch { return false; }
        }

        public static bool HasZipEndRecord(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) return false;
            try
            {
                var size = new FileInfo(path).Length;
                if (size < 22) return false;
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var tailLen = (int)Math.Min(size, 65557);
                    var tail = ReadAt(f, size - tailLen, tailLen);
                    if (tail.Length != tailLen) return false;
                    for (var i = tailLen - 22; i >= 0; i--)
                    {
                        if (U32(tail, i) != 0x06054B50) continue;
                        var commentLen = U16(tail, i + 20);
                        if (i + 22 + commentLen <= tailLen) return true;
                    }
                    return false;
                }
            }
            catch { return false; }
        }

        internal static byte[] ReadAt(FileStream f, long pos, int count)
        {
            if (count < 1) return new byte[0];
            var buf = new byte[count];
            f.Seek(pos, SeekOrigin.Begin);
            var total = 0;
            while (total < count)
            {
                var n = f.Read(buf, total, count - total);
                if (n <= 0) break;
                total += n;
            }
            if (total == count) return buf;
            var trimmed = new byte[total];
            Array.Copy(buf, trimmed, total);
            return trimmed;
        }

        internal static bool Matches(byte[] buf, int off, byte[] bytes)
        {
            if (off < 0 || off + bytes.Length > buf.Length) return false;
            for (var i = 0; i < bytes.Length; i++)
                if (buf[off + i] != bytes[i]) return false;
            return true;
        }

        private static int U16(byte[] b, int off) { return b[off] | (b[off + 1] << 8); }
        private static uint U32(byte[] b, int off) { return (uint)(b[off] | (b[off + 1] << 8) | (b[off + 2] << 16) | (b[off + 3] << 24)); }
        private static ulong U64(byte[] b, int off) { return (ulong)U32(b, off) | ((ulong)U32(b, off + 4) << 32); }

        private sealed class Vint { public long Value; public int Length; }

        private static Vint ReadVint(byte[] buf, int start, int len)
        {
            ulong value = 0;
            var shift = 0;
            for (var i = 0; i < 10 && start + i < len; i++)
            {
                var b = buf[start + i];
                if (i == 9 && (b & 0xFE) != 0) return null;
                value |= (ulong)(b & 0x7F) << shift;
                if (i == 9 && value > (ulong)long.MaxValue) return null;
                if ((b & 0x80) == 0) return new Vint { Value = (long)value, Length = i + 1 };
                shift += 7;
            }
            return null;
        }

        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                var c = i;
                for (var k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? (0xEDB88320U ^ (c >> 1)) : (c >> 1);
                table[i] = c;
            }
            return table;
        }

        internal static uint ComputeCrc32(byte[] buf, int start, int len) { return Crc32(buf, start, len); }

        private static uint Crc32(byte[] buf, int start, int len)
        {
            if (len < 1) return 0;
            var crc = 0xFFFFFFFFU;
            for (var i = 0; i < len; i++)
                crc = CrcTable[(crc ^ buf[start + i]) & 0xFF] ^ (crc >> 8);
            return crc ^ 0xFFFFFFFFU;
        }
    }
}


