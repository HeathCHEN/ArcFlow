using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace ArcFlow.Core.Archives
{
    public sealed class ZipEncryptionInfo
    {
        public string Kind = "";
        public int KeyLen;
        public int SaltLen;
        public byte[] Salt;
        public byte Pv0;
        public byte Pv1;
        public byte[] Header;
        public byte Check;
    }

    public sealed class ZipTailEntry
    {
        public string Path = "";
        public bool Folder;
        public long Size;
        public bool Encrypted;
        public bool Anti;
        public int Method;
        public long Compressed;
        public uint Crc;
        public long LocalOffset;
        public long ZipStart;
    }

    public sealed class ZipTailListing
    {
        public List<ZipTailEntry> Entries = new List<ZipTailEntry>();
        public bool Encrypted;
    }

    /// <summary>SmartZip 4.16 modules/ZipProbe.ahk 的迁移；纯函数，无可变静态状态。</summary>
    public static class ZipProbe
    {
        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int BCryptOpenAlgorithmProvider(out IntPtr phAlgorithm, string pszAlgId, string pszImplementation, uint dwFlags);

        [DllImport("bcrypt.dll", SetLastError = true)]
        private static extern int BCryptDeriveKeyPBKDF2(IntPtr hPrf, byte[] pbPassword, uint cbPassword, byte[] pbSalt, uint cbSalt, ulong cIterations, byte[] pbDerivedKey, uint cbDerivedKey, uint dwFlags);

        [DllImport("bcrypt.dll", SetLastError = true)]
        private static extern int BCryptCloseAlgorithmProvider(IntPtr hAlgorithm, uint dwFlags);

        private static ushort U16(byte[] b, int off) { return (ushort)(b[off] | (b[off + 1] << 8)); }
        private static uint U32(byte[] b, int off) { return (uint)(b[off] | (b[off + 1] << 8) | (b[off + 2] << 16) | (b[off + 3] << 24)); }
        private static ulong U64(byte[] b, int off) { return (ulong)U32(b, off) | ((ulong)U32(b, off + 4) << 32); }

        private static byte[] ReadAt(FileStream f, long pos, int count)
        {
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

        public static ZipEncryptionInfo ParseZipEncryption(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) return null;
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var size = f.Length;
                    if (size < 22) return null;
                    var tailLen = (int)Math.Min(size, 65557);
                    var tailBase = size - tailLen;
                    var tail = ReadAt(f, tailBase, tailLen);
                    if (tail.Length != tailLen) return null;
                    var eocd = -1;
                    for (var i = tailLen - 22; i >= 0; i--)
                    {
                        if (U32(tail, i) == 0x06054B50)
                        {
                            var commentLen = U16(tail, i + 20);
                            if (i + 22 + commentLen <= tailLen) { eocd = i; break; }
                        }
                    }
                    if (eocd < 0) return null;
                    var eocdAbs = tailBase + eocd;
                    long cdSize = U32(tail, eocd + 12);
                    long cdOff = U32(tail, eocd + 16);
                    long cdAbs = 0;
                    if (eocdAbs >= 76)
                    {
                        var locator = ReadAt(f, eocdAbs - 20, 20);
                        if (locator.Length == 20 && U32(locator, 0) == 0x07064B50)
                        {
                            var z64 = eocdAbs - 76;
                            var record = ReadAt(f, z64, 56);
                            if (record.Length == 56 && U32(record, 0) == 0x06064B50)
                            {
                                cdSize = (long)U64(record, 40);
                                cdOff = (long)U64(record, 48);
                                cdAbs = z64 - cdSize;
                            }
                        }
                    }
                    if (cdAbs == 0) cdAbs = eocdAbs - cdSize;
                    var zipStart = cdAbs - cdOff;
                    if (zipStart < 0) return null;
                    var cdEnd = cdAbs + cdSize;
                    var pos = cdAbs;
                    while (pos + 46 <= cdEnd)
                    {
                        var h = ReadAt(f, pos, 46);
                        if (h.Length != 46) return null;
                        if (U32(h, 0) != 0x02014B50) return null;
                        var flags = U16(h, 8);
                        var method = U16(h, 10);
                        var usize = U32(h, 20);
                        var csize = U32(h, 24);
                        var nameLen = U16(h, 28);
                        var extraLen = U16(h, 30);
                        var commentLen = U16(h, 32);
                        var localOff = U32(h, 42);
                        if ((flags & 1) != 0)
                        {
                            var strength = 0;
                            if (extraLen > 0)
                            {
                                var extra = ReadAt(f, pos + 46 + nameLen, extraLen);
                                if (extra.Length != extraLen) return null;
                                var j = 0;
                                while (j + 4 <= extraLen)
                                {
                                    var id = U16(extra, j);
                                    var sz = U16(extra, j + 2);
                                    if (id == 0x9901 && sz >= 7)
                                        strength = extra[j + 8];
                                    else if (id == 1 && localOff == 0xFFFFFFFF && sz >= 8)
                                    {
                                        var off = j + 4;
                                        if (usize == 0xFFFFFFFF) off += 8;
                                        if (csize == 0xFFFFFFFF) off += 8;
                                        if (off + 8 <= j + 4 + sz)
                                            localOff = (uint)U64(extra, off);
                                    }
                                    j += 4 + sz;
                                }
                            }
                            if (method != 99 || strength < 1 || strength > 3)
                            {
                                if (method == 99) return new ZipEncryptionInfo { Kind = "other" };
                                var lh = ReadAt(f, zipStart + localOff, 30);
                                if (lh.Length != 30 || U32(lh, 0) != 0x04034B50) return null;
                                var dataOff = zipStart + localOff + 30 + U16(lh, 26) + U16(lh, 28);
                                var header = ReadAt(f, dataOff, 12);
                                if (header.Length != 12) return null;
                                var check = (flags & 8) != 0 ? (byte)((U16(h, 12) >> 8) & 0xFF) : (byte)((U32(h, 16) >> 24) & 0xFF);
                                return new ZipEncryptionInfo { Kind = "zipcrypto", Header = header, Check = check };
                            }
                            int keyLen = 32, saltLen = 16;
                            if (strength == 1) { keyLen = 16; saltLen = 8; }
                            else if (strength == 2) { keyLen = 24; saltLen = 12; }
                            var lh2 = ReadAt(f, zipStart + localOff, 30);
                            if (lh2.Length != 30 || U32(lh2, 0) != 0x04034B50) return null;
                            var dataOff2 = zipStart + localOff + 30 + U16(lh2, 26) + U16(lh2, 28);
                            var sp = ReadAt(f, dataOff2, saltLen + 2);
                            if (sp.Length != saltLen + 2) return null;
                            var salt = new byte[saltLen];
                            Array.Copy(sp, salt, saltLen);
                            return new ZipEncryptionInfo
                            {
                                Kind = "aes", KeyLen = keyLen, SaltLen = saltLen, Salt = salt,
                                Pv0 = sp[saltLen], Pv1 = sp[saltLen + 1]
                            };
                        }
                        pos += 46 + nameLen + extraLen + commentLen;
                    }
                    return null;
                }
            }
            catch { return null; }
        }

        public static bool CheckZipAesPassword(ZipEncryptionInfo info, string password)
        {
            if (info == null || info.Kind != "aes" || string.IsNullOrEmpty(password)) return false;
            var pass = Encoding.UTF8.GetBytes(password);
            if (pass.Length == 0) return false;
            var total = info.KeyLen * 2 + 2;
            var derived = new byte[total];
            IntPtr provider = IntPtr.Zero;
            try
            {
                if (BCryptOpenAlgorithmProvider(out provider, "SHA1", null, 8) != 0) return false;
                if (BCryptDeriveKeyPBKDF2(provider, pass, (uint)pass.Length, info.Salt, (uint)info.SaltLen, 1000, derived, (uint)total, 0) != 0)
                    return false;
                return derived[info.KeyLen * 2] == info.Pv0 && derived[info.KeyLen * 2 + 1] == info.Pv1;
            }
            finally
            {
                Array.Clear(pass, 0, pass.Length);
                if (provider != IntPtr.Zero) BCryptCloseAlgorithmProvider(provider, 0);
            }
        }

        public static bool CheckZipCryptoPassword(ZipEncryptionInfo info, string password)
        {
            if (info == null || info.Kind != "zipcrypto" || string.IsNullOrEmpty(password)) return false;
            var pass = Encoding.UTF8.GetBytes(password);
            if (pass.Length == 0) return false;
            uint key0 = 0x12345678, key1 = 0x23456789, key2 = 0x34567890;
            try
            {
                foreach (var b in pass)
                {
                    key0 = ZipCryptoCrc(key0, b);
                    key1 = unchecked((key1 + (key0 & 0xFF)) * 134775813 + 1);
                    key2 = ZipCryptoCrc(key2, (byte)((key1 >> 24) & 0xFF));
                }
                var header = info.Header ?? new byte[0];
                for (var i = 0; i < 12; i++)
                {
                    var temp = (key2 | 2) & 0xFFFF;
                    var plain = (byte)(header[i] ^ (((uint)(temp * (temp ^ 1)) >> 8) & 0xFF));
                    if (i == 11) return plain == info.Check;
                    key0 = ZipCryptoCrc(key0, plain);
                    key1 = unchecked((key1 + (key0 & 0xFF)) * 134775813 + 1);
                    key2 = ZipCryptoCrc(key2, (byte)((key1 >> 24) & 0xFF));
                }
                return false;
            }
            finally { Array.Clear(pass, 0, pass.Length); }
        }

        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            var t = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                var c = i;
                for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? (0xEDB88320U ^ (c >> 1)) : (c >> 1);
                t[i] = c;
            }
            return t;
        }

        private static uint ZipCryptoCrc(uint crc, byte b)
        {
            return (crc >> 8) ^ CrcTable[(crc ^ b) & 0xFF];
        }

        public static ZipTailListing ParseZipTail(string path)
        {
            return ParseZipTail(path, 0, null);
        }

        internal static ZipTailListing ParseZipTail(string path, int codePage, Func<bool> cancel)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) return null;
            var info = EmbeddedArchive.ZipTailInfoFile(path);
            if (info == null || info.ZipStart < 0) return null;
            var total = info.EntTotal;
            if (total < 1 || total > 10000000) return null;
            var cdAbs = info.CdAbs;
            var zipStart = info.ZipStart;
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var listing = new ZipTailListing();
                    for (long idx = 0; idx < total; idx++)
                    {
                        if (cancel != null && cancel()) throw new OperationCanceledException();
                        var header = ReadAt(f, cdAbs, 46);
                        if (header.Length != 46) return null;
                        if (U32(header, 0) != 0x02014B50) return null;
                        var flags = U16(header, 8);
                        var method = U16(header, 10);
                        var crc = U32(header, 16);
                        long compressed = U32(header, 20);
                        long uncompressed = U32(header, 24);
                        var nameLen = U16(header, 28);
                        var extraLen = U16(header, 30);
                        var commentLen = U16(header, 32);
                        var attributes = U32(header, 38);
                        long localOffset = U32(header, 42);
                        var nameBuf = ReadAt(f, cdAbs + 46, nameLen);
                        if (nameBuf.Length != nameLen) return null;
                        long afterName = cdAbs + 46 + nameLen;
                        if (extraLen > 0)
                        {
                            var extra = ReadAt(f, afterName, extraLen);
                            if (extra.Length != extraLen) return null;
                            if (compressed == 0xFFFFFFFF || uncompressed == 0xFFFFFFFF || localOffset == 0xFFFFFFFF)
                            {
                                var pos = 0;
                                while (pos + 4 <= extraLen)
                                {
                                    var id = U16(extra, pos);
                                    var len = U16(extra, pos + 2);
                                    pos += 4;
                                    if (pos + len > extraLen) break;
                                    if (id == 0x0001)
                                    {
                                        var cursor = pos;
                                        if (uncompressed == 0xFFFFFFFF && cursor + 8 <= pos + len)
                                        {
                                            uncompressed = (long)U64(extra, cursor); cursor += 8;
                                        }
                                        if (compressed == 0xFFFFFFFF && cursor + 8 <= pos + len)
                                        {
                                            compressed = (long)U64(extra, cursor); cursor += 8;
                                        }
                                        if (localOffset == 0xFFFFFFFF && cursor + 8 <= pos + len)
                                        {
                                            localOffset = (long)U64(extra, cursor); cursor += 8;
                                        }
                                        break;
                                    }
                                    pos += len;
                                }
                            }
                        }
                        if (commentLen > 0)
                        {
                            var comment = ReadAt(f, afterName + extraLen, commentLen);
                            if (comment.Length != commentLen) return null;
                        }
                        var name = codePage > 0 && (flags & 0x800) == 0
                            ? Encoding.GetEncoding(codePage).GetString(nameBuf) : DecodeZipEntryName(nameBuf, flags);
                        var folder = name.EndsWith("/", StringComparison.Ordinal) || (attributes & 0x10) != 0;
                        name = name.Replace('\\', '/').TrimEnd('/');
                        var entryEnd = afterName + extraLen + commentLen;
                        if (name != "" && name != ".")
                        {
                            listing.Entries.Add(new ZipTailEntry
                            {
                                Path = name, Folder = folder, Size = Math.Max(0, uncompressed), Encrypted = (flags & 1) != 0,
                                Anti = false, Method = method, Compressed = compressed, Crc = crc,
                                LocalOffset = localOffset, ZipStart = zipStart
                            });
                            if ((flags & 1) != 0) listing.Encrypted = true;
                        }
                        cdAbs = entryEnd;
                    }
                    return listing.Entries.Count > 0 ? listing : null;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { return null; }
        }

        public static string DecodeZipEntryName(byte[] buf, int flags)
        {
            var name = "";
            if ((flags & 0x800) != 0)
            {
                try { name = Encoding.UTF8.GetString(buf); } catch { name = ""; }
                if (name != "" && name.IndexOf('\uFFFD') < 0) return name;
            }
            try { name = Encoding.GetEncoding(936).GetString(buf); } catch { name = ""; }
            if (name == "" || name.IndexOf('\uFFFD') >= 0)
            {
                try { name = Encoding.GetEncoding(437).GetString(buf); } catch { name = ""; }
            }
            return name;
        }

        public static bool WildcardMatch(string name, string pattern)
        {
            var rx = "^";
            foreach (var ch in pattern)
            {
                if (ch == '*') rx += ".*";
                else if (ch == '?') rx += ".";
                else if ("\\.^$|()[]{}+".IndexOf(ch) >= 0) rx += "\\" + ch;
                else rx += ch;
            }
            try { return Regex.IsMatch(name, rx + "$", RegexOptions.IgnoreCase); }
            catch { return false; }
        }

        public static bool HasArchiveHead(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) return false;
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var head = ReadAt(f, 0, 4);
                    if (head.Length < 4) return false;
                    var magic = U32(head, 0);
                    if (magic == 0x04034B50 || magic == 0x06054B50 || magic == 0x06064B50 || magic == 0x07064B50) return true;
                    if (magic == 0x21726152 || magic == 0xAFBC7A37 || magic == 0x4643534D || magic == 0x587A37FD) return true;
                    if ((magic & 0xFFFF) == 0x8B1F || (magic & 0xFFFFFF) == 0x685A42) return true;
                    try
                    {
                        f.Seek(257, SeekOrigin.Begin);
                        var tar = ReadAt(f, 257, 5);
                        if (tar.Length == 5 && Encoding.ASCII.GetString(tar) == "ustar") return true;
                        f.Seek(32769, SeekOrigin.Begin);
                        var iso = ReadAt(f, 32769, 5);
                        if (iso.Length == 5 && Encoding.ASCII.GetString(iso) == "CD001") return true;
                    }
                    catch { }
                    return false;
                }
            }
            catch { return false; }
        }
    }
}
