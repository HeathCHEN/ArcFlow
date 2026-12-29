using System;
using System.Linq;
using System.Text;
using ArcFlow.Core.Config;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Passwords
{
    /// <summary>SmartZip.ini 密码库节的读取/回写（保留其它节、支持密码库保护）。</summary>
    public static class PasswordLibraryStore
    {
        public static string ReadIniText(string iniPath)
        {
            return ConfigFileLock.WithLock(iniPath, () => IniDocument.ReadTextLocked(iniPath, true));
        }

        public static PasswordLibraryData ReadFromIni(string iniPath, VaultCredential credential)
        {
            return ConfigFileLock.WithLock(iniPath, () =>
            {
                var info = PasswordLibrary.ParsePasswordLibrary(IniDocument.ReadTextLocked(iniPath, true), credential);
                if (!System.IO.File.Exists(iniPath)) info.SourceRevision = null;
                return info;
            });
        }

        /// <summary>设置页按授权读取当前主库，不合并附加文件，不隐式回写。</summary>
        public static PasswordLibraryData ReadConfiguredLibrary(ConfigSnapshot config, VaultCredential credential = null)
        {
            if (config == null) throw new ArgumentNullException("config");
            var text = config.ToText();
            var ini = IniDocument.FromText(config.ConfigPath, text);
            if (config.IsVaultProtected() || PasswordLibrary.ExternalVaultPath(ini, config.AppDir) == "")
                return PasswordLibrary.ParsePasswordLibrary(text, credential);
            return PasswordLibrary.ReadExternalPasswordLibrary(ini, config.AppDir, credential);
        }

        public static void WriteToIni(string iniPath, PasswordLibraryData info, VaultCredential credential,
            string protectionMode = null, bool protectionSpecified = false)
        {
            if (info == null) throw new ArgumentNullException("info");
            if (info.ExternalPath != null || info.Status != "ok")
                throw new InvalidOperationException("外部密码库或读取失败的内容不能直接写入配置文件。");
            ConfigFileLock.WithLock(iniPath, () =>
            {
                var original = IniDocument.ReadTextLocked(iniPath, info.SourceRevision == null);
                WriteLocked(iniPath, original, info, credential, protectionMode, protectionSpecified);
            });
        }

        private static void WriteLocked(string iniPath, string original, PasswordLibraryData info,
            VaultCredential credential, string protectionMode, bool protectionSpecified)
        {
            var vault = PasswordVault.Parse(original);
            if ((vault == null && PasswordLibrary.HasVaultSection(original))
                || (vault != null && !PasswordVault.Matches(vault, credential)))
                throw new InvalidOperationException("密码库保护已更改，请重新解锁。");
            if (info.SourceRevision != null && info.SourceRevision != PasswordLibrary.LibraryRevision(original))
                throw new InvalidOperationException("密码库已被其他窗口修改，请刷新后重试。");
            if (info.Values.Count > 2000)
                throw new InvalidOperationException("密码库条目超过上限，未保存。");
            var mode = protectionSpecified ? (protectionMode ?? "") : (vault != null ? vault.Mode : "");
            var text = PasswordLibrary.StripPasswordSections(original, info.LastPass ?? "", mode == "");
            var passwords = new StringBuilder("[password]\r\n");
            var counts = new StringBuilder("[passwordSort]\r\n");
            var categories = new StringBuilder("[passwordCategories]\r\nlastId=" + info.LastCategoryId + "\r\n");
            var memberships = new StringBuilder("[passwordCategory]\r\n");
            foreach (var kv in info.Categories.OrderBy(k => k.Key))
                categories.Append(kv.Key).Append('=').Append(kv.Value).Append("\r\n");
            for (var i = 0; i < info.Values.Count && i < 2000; i++)
            {
                var value = info.Values[i];
                var number = i + 1;
                passwords.Append(number).Append('=').Append(value).Append("\r\n");
                var count = i < info.Counts.Count ? info.Counts[i] : 0;
                counts.Append(number).Append('=').Append(count).Append("\r\n");
                int category;
                if (info.Memberships.TryGetValue(value, out category))
                    memberships.Append(number).Append('=').Append(category).Append("\r\n");
            }
            var library = passwords.ToString() + "\r\n" + counts.ToString() + "\r\n"
                + categories.ToString() + "\r\n" + memberships.ToString();
            if (mode != "")
            {
                library = PasswordVault.Seal(library + "\r\n[temp]\r\nlastPass=" + (info.LastPass ?? "") + "\r\n", credential, mode);
            }
            text = text.TrimEnd('\r', '\n') + "\r\n\r\n" + library;
            var updated = PasswordLibrary.LibraryRevision(text);
            FileIo.WriteTextAtomic(iniPath, text);
            info.SourceRevision = updated;
        }
    }
}
