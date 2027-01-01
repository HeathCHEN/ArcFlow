using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using ArcFlow.Core.Config;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Passwords
{
    /// <summary>
    /// 「重启前保持解锁」的本次 Windows 登录凭据缓存：DPAPI 当前用户加密，
    /// 绑定配置文件路径、密码库 ID、会话与登录 LUID；读到无效内容时按未解锁处理。
    /// </summary>
    public static class PasswordVaultRemember
    {
        private const int CryptProtectUiForbidden = 0x1;
        private const uint TokenQuery = 0x0008;
        private const int TokenStatisticsClass = 10;

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int Size;
            public IntPtr Data;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(ref DataBlob dataIn, string description,
            IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description,
            IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int needed);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        public static string DefaultPath()
        {
            // Follow the same per-user data root convention as the other Core caches:
            // honor LOCALAPPDATA first so isolated test runs never touch real user data.
            var root = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrEmpty(root)) root = Environment.GetEnvironmentVariable("APPDATA");
            if (string.IsNullOrEmpty(root)) root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(root)) root = Path.GetTempPath();
            return Path.Combine(root, "ArcFlow", "vault-session.dat");
        }

        public static VaultCredential TryLoad(ConfigSnapshot config)
        {
            string logon;
            try { logon = CurrentLogonKey(); } catch { return null; }
            return TryLoad(config, DefaultPath(), logon);
        }

        public static bool Remember(ConfigSnapshot config, VaultData vault, VaultCredential credential)
        {
            string logon;
            try { logon = CurrentLogonKey(); } catch { return false; }
            return Remember(config, vault, credential, DefaultPath(), logon);
        }

        public static void Clear()
        {
            TryDelete(DefaultPath());
        }

        public static VaultCredential TryLoad(ConfigSnapshot config, string path, string logonKey)
        {
            if (config == null || string.IsNullOrEmpty(path) || string.IsNullOrEmpty(logonKey)) return null;
            try
            {
                if (!File.Exists(path)) return null;
                var vault = PasswordVault.Parse(config.ToText());
                if (vault == null || vault.Mode != "restart") return null;
                var text = Unprotect(File.ReadAllText(path, Encoding.UTF8));
                if (string.IsNullOrEmpty(text)) return null;
                var map = Parse(text);
                string version, configKey, vaultId, saltText, keyText, logon;
                if (!map.TryGetValue("version", out version) || version != "1") return null;
                if (!map.TryGetValue("config", out configKey) || configKey != ConfigKey(config)) return null;
                if (!map.TryGetValue("vault", out vaultId) || vaultId != vault.Id) return null;
                if (!map.TryGetValue("logon", out logon) || logon != logonKey) return null;
                if (!map.TryGetValue("salt", out saltText) || !map.TryGetValue("key", out keyText)) return null;
                var salt = Convert.FromBase64String(saltText);
                var key = Convert.FromBase64String(keyText);
                if (salt.Length != 16 || key.Length != 32) return null;
                var credential = new VaultCredential { Id = PasswordVault.Id(salt), Salt = salt, Key = key };
                if (!PasswordVault.Matches(vault, credential)) return null;
                // Verify before handing the key to a task; tampered cache is ignored.
                PasswordVault.Open(vault, credential);
                return credential;
            }
            catch { return null; }
        }

        public static bool Remember(ConfigSnapshot config, VaultData vault, VaultCredential credential,
            string path, string logonKey)
        {
            if (config == null || vault == null || credential == null || vault.Mode != "restart") return false;
            if (!PasswordVault.Matches(vault, credential) || credential.Salt == null || credential.Salt.Length != 16
                || credential.Key == null || credential.Key.Length != 32 || string.IsNullOrEmpty(path)
                || string.IsNullOrEmpty(logonKey)) return false;
            try
            {
                // Only store a credential that actually opens the vault.
                PasswordVault.Open(vault, credential);
                var payload = new StringBuilder();
                payload.Append("version=1\n");
                payload.Append("config=").Append(ConfigKey(config)).Append('\n');
                payload.Append("vault=").Append(vault.Id).Append('\n');
                payload.Append("salt=").Append(Convert.ToBase64String(credential.Salt)).Append('\n');
                payload.Append("key=").Append(Convert.ToBase64String(credential.Key)).Append('\n');
                payload.Append("logon=").Append(logonKey).Append('\n');
                var protectedText = Protect(payload.ToString());
                var dir = Path.GetDirectoryName(path) ?? "";
                if (dir != "" && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                FileIo.WriteTextAtomic(path, protectedText, new UTF8Encoding(false));
                return true;
            }
            catch { return false; }
        }

        public static void Clear(string path)
        {
            TryDelete(path);
        }

        private static void TryDelete(string path)
        {
            try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); }
            catch { }
        }

        private static string ConfigKey(ConfigSnapshot config)
        {
            var path = string.IsNullOrEmpty(config.ConfigPath) ? config.AppDir : config.ConfigPath;
            try { return Path.GetFullPath(path ?? "").ToLowerInvariant(); }
            catch { return (path ?? "").ToLowerInvariant(); }
        }

        private static System.Collections.Generic.Dictionary<string, string> Parse(string text)
        {
            var map = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                var index = line.IndexOf('=');
                if (index <= 0) continue;
                map[line.Substring(0, index)] = line.Substring(index + 1);
            }
            return map;
        }

        public static string CurrentLogonKey()
        {
            var session = 0;
            try { session = System.Diagnostics.Process.GetCurrentProcess().SessionId; } catch { }
            IntPtr token = IntPtr.Zero;
            IntPtr buffer = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out token)) return "s:" + session;
                var size = 256;
                buffer = Marshal.AllocHGlobal(size);
                int needed;
                if (!GetTokenInformation(token, TokenStatisticsClass, buffer, size, out needed))
                    return "s:" + session;
                var low = (uint)Marshal.ReadInt32(buffer, 8);
                var high = (uint)Marshal.ReadInt32(buffer, 12);
                return "s:" + session + ":l:" + high.ToString("X8") + low.ToString("X8");
            }
            catch { return "s:" + session; }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                if (token != IntPtr.Zero) CloseHandle(token);
            }
        }

        private static string Protect(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var input = new DataBlob();
            var output = new DataBlob();
            var ptr = IntPtr.Zero;
            try
            {
                ptr = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, ptr, bytes.Length);
                input.Size = bytes.Length;
                input.Data = ptr;
                if (!CryptProtectData(ref input, "ArcFlow vault session", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out output)) throw new InvalidOperationException("无法加密解锁凭据。");
                var data = new byte[output.Size];
                Marshal.Copy(output.Data, data, 0, output.Size);
                return Convert.ToBase64String(data);
            }
            finally
            {
                Array.Clear(bytes, 0, bytes.Length);
                if (ptr != IntPtr.Zero) Marshal.FreeHGlobal(ptr);
                if (output.Data != IntPtr.Zero) LocalFree(output.Data);
            }
        }

        private static string Unprotect(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            var data = Convert.FromBase64String(text.Trim());
            var input = new DataBlob();
            var output = new DataBlob();
            var ptr = IntPtr.Zero;
            try
            {
                ptr = Marshal.AllocHGlobal(data.Length);
                Marshal.Copy(data, 0, ptr, data.Length);
                input.Size = data.Length;
                input.Data = ptr;
                if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out output)) return "";
                var bytes = new byte[output.Size];
                Marshal.Copy(output.Data, bytes, 0, output.Size);
                var result = Encoding.UTF8.GetString(bytes);
                Array.Clear(bytes, 0, bytes.Length);
                return result;
            }
            catch { return ""; }
            finally
            {
                if (ptr != IntPtr.Zero) Marshal.FreeHGlobal(ptr);
                if (output.Data != IntPtr.Zero) LocalFree(output.Data);
            }
        }
    }
}
