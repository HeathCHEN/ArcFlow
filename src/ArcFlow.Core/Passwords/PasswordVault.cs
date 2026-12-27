using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace ArcFlow.Core.Passwords
{
    public sealed class VaultData
    {
        public string Mode = "";
        public byte[] Data;
        public byte[] Salt;
        public string Id = "";
    }

    public sealed class VaultCredential
    {
        public string Id = "";
        public byte[] Salt;
        public byte[] Key;
    }

    /// <summary>
    /// SmartZip 4.16 PasswordVault.ahk 的加密/解析/解锁核心迁移。
    /// 使用 bcrypt AES-256-GCM + PBKDF2-HMAC-SHA256(600000)；状态在 VaultData/VaultCredential 对象中。
    /// 暂未迁移：注册表缓存（Remembered/Cache）、外部密码库探测、跨进程会话互斥。
    /// </summary>
    public static class PasswordVault
    {
        public const int MaxEncodedLength = 4000000;

        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int BCryptOpenAlgorithmProvider(out IntPtr phAlgorithm, string pszAlgId, string pszImplementation, uint dwFlags);

        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int BCryptSetProperty(IntPtr hObject, string pszProperty, string pbInput, uint cbInput, uint dwFlags);

        [DllImport("bcrypt.dll", SetLastError = true)]
        private static extern int BCryptGenerateSymmetricKey(IntPtr hAlgorithm, out IntPtr phKey, IntPtr pbKeyObject, uint cbKeyObject, byte[] pbSecret, uint cbSecret, uint dwFlags);

        [DllImport("bcrypt.dll", SetLastError = true)]
        private static extern int BCryptDestroyKey(IntPtr hKey);

        [DllImport("bcrypt.dll", SetLastError = true)]
        private static extern int BCryptCloseAlgorithmProvider(IntPtr hAlgorithm, uint dwFlags);

        [DllImport("bcrypt.dll", SetLastError = true)]
        private static extern int BCryptEncrypt(IntPtr hKey, IntPtr pbInput, uint cbInput, ref AuthInfo pPaddingInfo, IntPtr pbIV, uint cbIV, IntPtr pbOutput, uint cbOutput, out uint pcbResult, uint dwFlags);

        [DllImport("bcrypt.dll", SetLastError = true)]
        private static extern int BCryptDecrypt(IntPtr hKey, IntPtr pbInput, uint cbInput, ref AuthInfo pPaddingInfo, IntPtr pbIV, uint cbIV, IntPtr pbOutput, uint cbOutput, out uint pcbResult, uint dwFlags);

        [DllImport("bcrypt.dll", SetLastError = true)]
        private static extern int BCryptDeriveKeyPBKDF2(IntPtr hPrf, byte[] pbPassword, uint cbPassword, byte[] pbSalt, uint cbSalt, ulong cIterations, byte[] pbDerivedKey, uint cbDerivedKey, uint dwFlags);

        [DllImport("bcrypt.dll", SetLastError = true)]
        private static extern int BCryptGenRandom(IntPtr hAlgorithm, byte[] pbBuffer, uint cbBuffer, uint dwFlags);

        [StructLayout(LayoutKind.Explicit, Size = 88)]
        private struct AuthInfo
        {
            [FieldOffset(0)] public uint cbSize;
            [FieldOffset(4)] public uint dwInfoVersion;
            [FieldOffset(8)] public IntPtr pbNonce;
            [FieldOffset(16)] public uint cbNonce;
            [FieldOffset(24)] public IntPtr pbAuthData;
            [FieldOffset(32)] public uint cbAuthData;
            [FieldOffset(40)] public IntPtr pbTag;
            [FieldOffset(48)] public uint cbTag;
            [FieldOffset(52)] public uint cbMacContextPad;
            [FieldOffset(56)] public IntPtr pbMacContext;
            [FieldOffset(64)] public uint cbMacContext;
            [FieldOffset(68)] public uint cbAAD;
            [FieldOffset(72)] public ulong cbData;
            [FieldOffset(80)] public uint dwFlags;
            [FieldOffset(84)] public uint pad;
        }

        private static void Check(int status)
        {
            if (status != 0) throw new InvalidOperationException("Windows 无法完成密码库的加密操作。");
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

        public static VaultData Parse(string text)
        {
            var inSection = false;
            var versionOk = false;
            var vmode = "";
            var parts = new List<string>();
            long encodedLen = 0;
            foreach (var line in SplitLines(text))
            {
                if (!inSection)
                {
                    if (line.Trim(' ', '\t') == "[passwordVault]") inSection = true;
                    continue;
                }
                if (Regex.IsMatch(line, "^[ \\t]*\\[")) break;
                if (Regex.IsMatch(line, "^version=1\\s*$")) versionOk = true;
                else
                {
                    var mm = Regex.Match(line, "^mode=(ask|restart)\\s*$");
                    if (mm.Success) vmode = mm.Groups[1].Value;
                    else
                    {
                        var dm = Regex.Match(line, "^data\\d+=([A-Za-z0-9+/=]+)\\s*$");
                        if (dm.Success)
                        {
                            parts.Add(dm.Groups[1].Value);
                            encodedLen += dm.Groups[1].Value.Length;
                        }
                    }
                }
            }
            if (!inSection) return null;
            if (!versionOk || vmode == "") throw new InvalidOperationException("密码库加密格式无法读取。");
            if (parts.Count == 0 || encodedLen > MaxEncodedLength) throw new InvalidOperationException("加密的密码库数据不完整。");
            var encoded = string.Concat(parts.ToArray());
            byte[] data;
            try { data = Convert.FromBase64String(encoded); }
            catch { throw new InvalidOperationException("加密的密码库数据不完整。"); }
            if (data.Length <= 44) throw new InvalidOperationException("加密的密码库数据不完整。");
            var salt = new byte[16];
            Array.Copy(data, 0, salt, 0, 16);
            return new VaultData { Mode = vmode, Data = data, Salt = salt, Id = Id(salt) };
        }

        public static string Id(byte[] salt)
        {
            var sb = new StringBuilder();
            foreach (var b in salt) sb.Append(b.ToString("X2"));
            return sb.ToString();
        }

        public static VaultCredential Derive(string password, byte[] salt = null)
        {
            if (string.IsNullOrEmpty(password) || password.Length > 256)
                throw new InvalidOperationException("请输入 1 到 256 个字符的解锁密码。");
            if (salt == null || salt.Length == 0)
            {
                salt = new byte[16];
                RandomBytes(salt, 16);
            }
            var pass = Encoding.UTF8.GetBytes(password);
            var key = new byte[32];
            IntPtr provider = IntPtr.Zero;
            try
            {
                Check(BCryptOpenAlgorithmProvider(out provider, "SHA256", null, 8));
                Check(BCryptDeriveKeyPBKDF2(provider, pass, (uint)pass.Length, salt, (uint)salt.Length, 600000, key, 32, 0));
            }
            catch
            {
                Array.Clear(key, 0, key.Length);
                throw;
            }
            finally
            {
                Array.Clear(pass, 0, pass.Length);
                if (provider != IntPtr.Zero) BCryptCloseAlgorithmProvider(provider, 0);
            }
            return new VaultCredential { Id = Id(salt), Salt = salt, Key = key };
        }

        public static void RandomBytes(byte[] target, int size)
        {
            Check(BCryptGenRandom(IntPtr.Zero, target, (uint)size, 2));
        }

        public static bool Matches(VaultData vault, VaultCredential credential)
        {
            return vault != null && credential != null && credential.Id == vault.Id;
        }

        public static VaultCredential Unlock(VaultData vault, string password)
        {
            var credential = Derive(password, vault.Salt);
            Open(vault, credential);
            return credential;
        }

        public static string Open(VaultData vault, VaultCredential credential)
        {
            if (!Matches(vault, credential)) throw new InvalidOperationException("请先解锁密码库。");
            var size = vault.Data.Length - 44;
            var cipher = new byte[size];
            Array.Copy(vault.Data, 44, cipher, 0, size);
            var nonce = new byte[12];
            Array.Copy(vault.Data, 16, nonce, 0, 12);
            var tag = new byte[16];
            Array.Copy(vault.Data, 28, tag, 0, 16);
            var output = Crypt(false, credential.Key, cipher, nonce, tag, vault.Mode);
            try { return Encoding.UTF8.GetString(output); }
            finally
            {
                Array.Clear(output, 0, output.Length);
                Array.Clear(cipher, 0, cipher.Length);
                Array.Clear(tag, 0, tag.Length);
            }
        }

        public static string Seal(string text, VaultCredential credential, string mode)
        {
            var plain = Encoding.UTF8.GetBytes(text ?? "");
            if ((long)Math.Ceiling((44 + plain.Length) / 3.0) * 4 > MaxEncodedLength)
                throw new InvalidOperationException("加密数据超出上限，无法安全保存。");
            var data = new byte[44 + plain.Length];
            Array.Copy(credential.Salt, 0, data, 0, 16);
            var nonce = new byte[12];
            RandomBytes(nonce, 12);
            Array.Copy(nonce, 0, data, 16, 12);
            var tag = new byte[16];
            var encrypted = Crypt(true, credential.Key, plain, nonce, tag, mode);
            Array.Copy(tag, 0, data, 28, 16);
            Array.Copy(encrypted, 0, data, 44, plain.Length);
            Array.Clear(plain, 0, plain.Length);
            Array.Clear(encrypted, 0, encrypted.Length);
            var base64 = Convert.ToBase64String(data);
            var block = "[passwordVault]\r\nversion=1\r\nmode=" + mode + "\r\n";
            for (var i = 0; i < base64.Length; i += 1000)
                block += "data" + (i / 1000 + 1) + "=" + base64.Substring(i, Math.Min(1000, base64.Length - i)) + "\r\n";
            return block;
        }

        private static byte[] Crypt(bool encrypt, byte[] secret, byte[] source, byte[] nonce, byte[] tag, string mode)
        {
            IntPtr provider = IntPtr.Zero, key = IntPtr.Zero;
            IntPtr noncePtr = IntPtr.Zero, aadPtr = IntPtr.Zero, tagPtr = IntPtr.Zero, inPtr = IntPtr.Zero, outPtr = IntPtr.Zero;
            try
            {
                Check(BCryptOpenAlgorithmProvider(out provider, "AES", null, 0));
                Check(BCryptSetProperty(provider, "ChainingMode", "ChainingModeGCM", 32, 0));
                Check(BCryptGenerateSymmetricKey(provider, out key, IntPtr.Zero, 0, secret, (uint)secret.Length, 0));

                var aad = Encoding.UTF8.GetBytes(mode ?? "");

                noncePtr = Marshal.AllocHGlobal(12);
                Marshal.Copy(nonce, 0, noncePtr, 12);
                aadPtr = Marshal.AllocHGlobal(Math.Max(1, aad.Length));
                if (aad.Length > 0) Marshal.Copy(aad, 0, aadPtr, aad.Length);
                tagPtr = Marshal.AllocHGlobal(16);
                if (!encrypt) Marshal.Copy(tag, 0, tagPtr, 16);

                var size = source.Length;
                inPtr = Marshal.AllocHGlobal(Math.Max(1, size));
                outPtr = Marshal.AllocHGlobal(Math.Max(1, size));
                if (size > 0) Marshal.Copy(source, 0, inPtr, size);
                var info = new AuthInfo
                {
                    cbSize = 88, dwInfoVersion = 1,
                    pbNonce = noncePtr, cbNonce = 12,
                    pbAuthData = aadPtr, cbAuthData = (uint)aad.Length,
                    pbTag = tagPtr, cbTag = 16,
                    pbMacContext = IntPtr.Zero, cbMacContext = 0, cbAAD = 0, cbData = 0, dwFlags = 0
                };
                uint written;
                var status = encrypt
                    ? BCryptEncrypt(key, inPtr, (uint)size, ref info, IntPtr.Zero, 0, outPtr, (uint)size, out written, 0)
                    : BCryptDecrypt(key, inPtr, (uint)size, ref info, IntPtr.Zero, 0, outPtr, (uint)size, out written, 0);
                if (!encrypt && status == unchecked((int)0xC000A002))
                    throw new InvalidOperationException("解锁密码不正确，或加密文件已损坏。");
                Check(status);
                if (written != size) throw new InvalidOperationException("密码库加密数据不完整。");
                if (encrypt) Marshal.Copy(tagPtr, tag, 0, 16);
                var result = new byte[size];
                if (size > 0) Marshal.Copy(outPtr, result, 0, size);
                return result;
            }
            finally
            {
                if (inPtr != IntPtr.Zero) Marshal.FreeHGlobal(inPtr);
                if (outPtr != IntPtr.Zero) Marshal.FreeHGlobal(outPtr);
                if (noncePtr != IntPtr.Zero) Marshal.FreeHGlobal(noncePtr);
                if (aadPtr != IntPtr.Zero) Marshal.FreeHGlobal(aadPtr);
                if (tagPtr != IntPtr.Zero) Marshal.FreeHGlobal(tagPtr);
                if (key != IntPtr.Zero) BCryptDestroyKey(key);
                if (provider != IntPtr.Zero) BCryptCloseAlgorithmProvider(provider, 0);
            }
        }
    }
}
