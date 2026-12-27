using System;
using System.Collections.Generic;
using System.IO;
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
            if (!File.Exists(iniPath)) return "";
            return TextFile.ReadAuto(iniPath);
        }

        public static PasswordLibraryData ReadFromIni(string iniPath, VaultCredential credential)
        {
            return PasswordLibrary.ParsePasswordLibrary(ReadIniText(iniPath), credential);
        }

        public static void WriteToIni(string iniPath, PasswordLibraryData info, VaultCredential credential,
            string protectionMode = null, bool protectionSpecified = false)
        {
            if (info == null) throw new ArgumentNullException("info");
            var original = ReadIniText(iniPath);
            if (original == "" && File.Exists(iniPath) && new FileInfo(iniPath).Length > 3)
                throw new InvalidOperationException("无法读取配置文件，请稍后重试。");
            var vault = PasswordVault.Parse(original);
            if (vault != null && !PasswordVault.Matches(vault, credential))
                throw new InvalidOperationException("密码库保护已更改，请重新解锁。");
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
            FileIo.WriteTextAtomic(iniPath, text, new UTF8Encoding(false));
        }
    }
}
