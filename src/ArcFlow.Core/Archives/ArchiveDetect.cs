using System;
using System.IO;
using System.Text;

namespace ArcFlow.Core.Archives
{
    public sealed class PeLayoutInfo
    {
        public long Size;
        public long Overlay;
        public long EndLimit;
    }

    public sealed class SfxInfoResult
    {
        public bool Found;
        public string Format = "";
        public string Ext = "";
        public long Offset;
        public long End;
        public bool EndKnown = true;
        public bool Encrypted;
        public int Candidates;
        public int Damaged;
        public string Failure = "";
        public bool Cancelled;
        public string Error = "";
        public bool Sfx = true;
        public string SfxStub = "";
        public PeLayoutInfo Layout;
    }

    public sealed class EmbeddedInfo
    {
        public bool Found;
        public string Format = "";
        public long Offset;
        public long End;
        public bool EndKnown = true;
        public bool Encrypted;
        public int Candidates;
        public int Damaged;
        public string Failure = "no-candidate";
        public string Reason = "未发现内嵌压缩包";
        public bool Native;
        public string Error = "";
    }

    /// <summary>
    /// SmartZip 4.16 ArchiveDetect.ahk 的非分卷/格式识别核心迁移。
    /// 本阶段包含：MagicFormat、PE/SFX 识别、扩展名期望格式、ProbeEmbeddedInfo。
    /// 分卷组检测（Volumes/InspectSplit）与完整 Detect 在下一阶段迁移。
    /// 无可变静态状态。
    /// </summary>
    public static partial class ArchiveDetect
    {
        private static readonly byte[] Rar4Magic = { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00 };
        private static readonly byte[] Rar5Magic = { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00 };
        private static readonly byte[] SevenZipMagic = { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C };

        private static ushort U16(byte[] b, int off) { return (ushort)(b[off] | (b[off + 1] << 8)); }
        private static uint U32(byte[] b, int off) { return (uint)(b[off] | (b[off + 1] << 8) | (b[off + 2] << 16) | (b[off + 3] << 24)); }

        public static string MagicFormat(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var head = new byte[8];
                    var readBytes = 0;
                    while (readBytes < 8)
                    {
                        var n = f.Read(head, readBytes, 8 - readBytes);
                        if (n <= 0) break;
                        readBytes += n;
                    }
                    var magic = U32(head, 0);
                    if ((magic >= 0xFD2FB522 && magic <= 0xFD2FB528) || (magic >= 0x184D2A50 && magic <= 0x184D2A5F))
                        return "zstd";
                    if (magic == 0x184D2204 || magic == 0x184D2205) return "lz4";
                    if (magic == 0x184D2206) return "lz5";
                    if (magic == 0x04034B50 || magic == 0x06054B50 || magic == 0x06064B50 || magic == 0x07064B50)
                        return "ZIP";
                    if (magic == 0x21726152)
                    {
                        if (readBytes >= 7 && head[4] == 0x1A && head[5] == 0x07)
                        {
                            var ver = head[6];
                            return ver == 0 ? "RAR4" : "RAR5";
                        }
                        return "RAR";
                    }
                    if (magic == 0xAFBC7A37)
                    {
                        if (readBytes >= 6 && U16(head, 4) == 0x1C27) return "7z";
                    }
                    if (magic == 0x4643534D) return "CAB";
                    if (magic == 0x587A37FD) return "xz";
                    if ((magic & 0xFFFF) == 0x8B1F) return "gzip";
                    if ((magic & 0xFFFFFF) == 0x685A42) return "bzip2";

                    try
                    {
                        f.Seek(257, SeekOrigin.Begin);
                        var tar = ReadExact(f, 5);
                        if (tar.Length == 5 && Encoding.ASCII.GetString(tar) == "ustar") return "tar";
                        f.Seek(32769, SeekOrigin.Begin);
                        var iso = ReadExact(f, 5);
                        if (iso.Length == 5 && Encoding.ASCII.GetString(iso) == "CD001") return "ISO";
                    }
                    catch { }

                    var size = f.Length;
                    if (EmbeddedArchive.ZipTailInfo(f, size) != null) return "ZIP";
                    var tailLen = (int)Math.Min(size, 65557);
                    if (tailLen >= 22)
                    {
                        f.Seek(size - tailLen, SeekOrigin.Begin);
                        var buf = ReadExact(f, tailLen);
                        if (buf.Length == tailLen)
                        {
                            for (var o = 0; o <= tailLen - 4; o++)
                            {
                                if (buf[o] == 0x50 && buf[o + 1] == 0x4B && buf[o + 2] == 0x05 && buf[o + 3] == 0x06)
                                {
                                    var nTotal = U16(buf, o + 10);
                                    var cdSize = U32(buf, o + 12);
                                    var cdOff = U32(buf, o + 16);
                                    if (nTotal > 0 && cdSize > 0 && (ulong)cdOff + cdSize <= (ulong)size)
                                        return "ZIP";
                                }
                            }
                        }
                    }
                    if (ext == "br" || ext == "brotli") return "brotli";
                    return "";
                }
            }
            catch { return ""; }
        }

        private static byte[] ReadExact(FileStream f, int count)
        {
            var buf = new byte[count];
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

        public static SfxInfoResult SfxInfo(string path)
        {
            var layout = PeLayout(path);
            if (layout == null) return null;
            if (layout.Overlay >= layout.EndLimit - 23) return null;
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var type = ArchiveTypeAt(f, layout.Overlay);
                    if (type == "") return null;
                    var zipCache = new ZipEocdCache();
                    var info = EmbeddedArchive.Confirm(f, layout.Size, layout.Overlay, type, zipCache);
                    if (info == null) return null;
                    var end = info.End;
                    var endKnown = info.EndKnown;
                    var encrypted = info.Encrypted;
                    if (endKnown)
                    {
                        if (end != layout.EndLimit) return null;
                    }
                    else if (!encrypted) return null;
                    return new SfxInfoResult
                    {
                        Found = true, Format = info.Format, Ext = info.Ext, Offset = layout.Overlay,
                        End = end, EndKnown = endKnown, Encrypted = encrypted, Candidates = 1, Damaged = 0,
                        Failure = "none", Cancelled = false, Error = "",
                        Sfx = true, SfxStub = SfxStubLabel(path, layout), Layout = layout
                    };
                }
            }
            catch { return null; }
        }

        public static SfxInfoResult SfxCandidate(string path)
        {
            var layout = PeLayout(path);
            if (layout == null) return null;
            if (layout.Overlay >= layout.EndLimit - 23) return null;
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (ArchiveTypeAt(f, layout.Overlay) == "") return null;
                    return new SfxInfoResult { Found = true, Layout = layout };
                }
            }
            catch { return null; }
        }

        public static bool IsArchiveFile(string path)
        {
            if (MagicFormat(path) != "") return true;
            return SfxInfo(path) != null;
        }

        public static bool IsPeFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) return false;
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var head = EmbeddedArchive.ReadAt(f, 0, 2);
                    return head.Length == 2 && U16(head, 0) == 0x5A4D;
                }
            }
            catch { return false; }
        }

        public static PeLayoutInfo PeLayout(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) return null;
            long size;
            try { size = new FileInfo(path).Length; } catch { return null; }
            if (size < 64) return null;
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var dos = EmbeddedArchive.ReadAt(f, 0, 64);
                    if (dos.Length < 64 || U16(dos, 0) != 0x5A4D) return null;
                    var peOff = U32(dos, 0x3C);
                    if (peOff < 64 || peOff > (ulong)(size - 24)) return null;
                    var pe = EmbeddedArchive.ReadAt(f, peOff, 24);
                    if (pe.Length < 24 || U32(pe, 0) != 0x00004550) return null;
                    var nsec = U16(pe, 6);
                    var optSize = U16(pe, 20);
                    if (nsec < 1 || nsec > 96 || optSize < 2) return null;
                    var opt = EmbeddedArchive.ReadAt(f, peOff + 24, optSize);
                    if (opt.Length < optSize) return null;
                    var magic = U16(opt, 0);
                    if (magic != 0x10B && magic != 0x20B) return null;
                    long secOff = peOff + 24 + optSize;
                    long secBytes = (long)nsec * 40;
                    if (secOff + secBytes > size) return null;
                    var secs = EmbeddedArchive.ReadAt(f, secOff, (int)secBytes);
                    if (secs.Length < secBytes) return null;
                    long overlay = 0;
                    for (var i = 0; i < nsec; i++)
                    {
                        var rawSize = U32(secs, i * 40 + 16);
                        var rawPtr = U32(secs, i * 40 + 20);
                        if (rawSize != 0 && (ulong)(rawPtr + rawSize) > (ulong)overlay)
                            overlay = (long)(rawPtr + rawSize);
                    }
                    if (overlay < 64 || overlay > size) return null;
                    long endLimit = size;
                    var dataDirOff = magic == 0x20B ? 112 : 96;
                    if (optSize >= dataDirOff + 40)
                    {
                        var certOff = U32(opt, dataDirOff + 32);
                        var certSize = U32(opt, dataDirOff + 36);
                        if (certOff > (ulong)overlay && certOff < (ulong)size && certSize > 0 && (ulong)certOff + certSize <= (ulong)size)
                            endLimit = certOff;
                    }
                    return new PeLayoutInfo { Size = size, Overlay = overlay, EndLimit = endLimit };
                }
            }
            catch { return null; }
        }

        public static string ArchiveTypeAt(FileStream f, long offset)
        {
            var h = EmbeddedArchive.ReadAt(f, offset, 16);
            if (h.Length < 8) return "";
            if (U32(h, 0) == 0x04034B50) return "zip";
            if (EmbeddedArchive.Matches(h, 0, Rar4Magic)) return "rar4";
            if (EmbeddedArchive.Matches(h, 0, Rar5Magic)) return "rar5";
            if (EmbeddedArchive.Matches(h, 0, SevenZipMagic)) return "7z";
            return "";
        }

        public static string SfxStubLabel(string path, PeLayoutInfo layout)
        {
            var len = (int)Math.Min(layout.Overlay, 2 * 1024 * 1024);
            if (len < 16) return "PE 自解压";
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var b = EmbeddedArchive.ReadAt(f, 0, len);
                    if (b.Length < 16) return "PE 自解压";
                    if (BufferContains(b, "WinRAR") || BufferContainsWide(b, "WinRAR SFX")) return "WinRAR SFX";
                    if (BufferContains(b, "7-Zip") || BufferContains(b, "7zS.sfx") || BufferContains(b, "7zCon.sfx"))
                        return "7-Zip SFX";
                    if (BufferContains(b, "Bandizip")) return "Bandizip SFX";
                    return "PE 自解压";
                }
            }
            catch { return "PE 自解压"; }
        }

        private static bool BufferContains(byte[] buf, string text)
        {
            return BufferFind(buf, Encoding.ASCII.GetBytes(text));
        }

        private static bool BufferContainsWide(byte[] buf, string text)
        {
            var bytes = new byte[text.Length * 2];
            for (var i = 0; i < text.Length; i++)
            {
                bytes[i * 2] = (byte)(text[i] & 0xFF);
                bytes[i * 2 + 1] = (byte)((text[i] >> 8) & 0xFF);
            }
            return BufferFind(buf, bytes);
        }

        private static bool BufferFind(byte[] buf, byte[] bytes)
        {
            if (bytes.Length < 1 || buf.Length < bytes.Length) return false;
            for (var p = 0; p <= buf.Length - bytes.Length; p++)
            {
                if (buf[p] != bytes[0]) continue;
                var ok = true;
                for (var i = 1; i < bytes.Length; i++)
                    if (buf[p + i] != bytes[i]) { ok = false; break; }
                if (ok) return true;
            }
            return false;
        }

        public static string ExpectedFormatForExt(string ext)
        {
            ext = (ext ?? "").ToLowerInvariant();
            switch (ext)
            {
                case "zip": case "apk": case "jar": case "ear": case "war": return "ZIP";
                case "rar": return "RAR";
                case "7z": return "7z";
                case "tar": return "tar";
                case "gz": case "gzip": case "tgz": return "gzip";
                case "bz2": case "bzip2": case "tb2": case "tbz": case "tbz2": return "bzip2";
                case "xz": case "txz": return "xz";
                case "cab": return "CAB";
                case "iso": return "ISO";
                case "zst": case "zstd": case "tzst": case "tzstd": return "zstd";
                case "br": case "brotli": return "brotli";
                case "lz4": case "tlz4": return "lz4";
                case "lz5": case "tlz5": return "lz5";
                case "liz": case "tliz": return "lizard";
            }
            return "";
        }

        public static bool FormatMatches(string expected, string format)
        {
            if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(format)) return true;
            if (expected == "RAR") return format.StartsWith("RAR", StringComparison.Ordinal);
            return string.Equals(expected, format, StringComparison.OrdinalIgnoreCase);
        }

        public static EmbeddedInfo ProbeEmbeddedInfo(string path)
        {
            var result = new EmbeddedInfo();
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path))
                return result;
            var native = EmbeddedArchive.NativeAtZero(path);
            if (native != null)
            {
                result.Native = true;
                result.Format = native.Format;
                result.Offset = 0;
                result.End = native.End;
                result.EndKnown = true;
                result.Failure = "none";
                result.Reason = "文件本身是完整压缩包（偏移 0），未单独扫描内嵌包";
                return result;
            }
            var probe = EmbeddedArchive.Probe(path);
            result.Candidates = probe.Candidates;
            result.Damaged = probe.Damaged;
            result.Failure = probe.Failure;
            result.Encrypted = probe.Encrypted;
            result.EndKnown = probe.EndKnown;
            if (probe.Found)
            {
                result.Found = true;
                result.Format = probe.Format;
                result.Offset = probe.Offset;
                result.End = probe.End;
                result.EndKnown = probe.EndKnown;
                result.Encrypted = probe.Encrypted;
                if (result.EndKnown)
                    result.Reason = "发现内嵌/隐藏压缩包 " + probe.Format + "（偏移 " + probe.Offset + "，结束 " + probe.End + "）";
                else
                    result.Reason = "发现内嵌/隐藏压缩包 " + probe.Format + "（偏移 " + probe.Offset + "，结束位置未确认）";
                return result;
            }
            if (probe.Failure == "damaged")
            {
                result.Format = probe.Format;
                result.Offset = probe.Offset;
                result.Reason = "发现疑似内嵌压缩包头但结构损坏或截断（" + probe.Format + " 偏移 " + probe.Offset + "）";
            }
            else if (probe.Failure == "split-part")
            {
                result.Failure = "split-part";
                result.Reason = !string.IsNullOrEmpty(probe.Reason)
                    ? probe.Reason
                    : "分卷不齐全，停止解压：缺少主卷或分卷已损坏（已跳过整文件内嵌扫描）";
                result.Damaged = 1;
            }
            else if (probe.Failure == "error")
            {
                result.Reason = "内嵌扫描失败：" + (!string.IsNullOrEmpty(probe.Error) ? probe.Error : "读取文件失败");
                result.Error = probe.Error;
            }
            else if (result.Encrypted)
            {
                result.Reason = "发现加密的内嵌 RAR5 头（无法确认结束位置）";
            }
            return result;
        }
    }
}
