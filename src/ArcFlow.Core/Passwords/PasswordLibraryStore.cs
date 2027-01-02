using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using ArcFlow.Core.Config;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Passwords
{
    /// <summary>SmartZip.ini 密码库节的读取/回写（保留其它节、支持密码库保护）。</summary>
    public static class PasswordLibraryStore
    {
        public const int MaxEntries = 2000;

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

        /// <summary>按当前密码库来源写回：保护库/内置库写配置文件，外部库写主文件并回写 [passwordMeta]。</summary>
        public static void WriteConfigured(ConfigSnapshot config, PasswordLibraryData info, VaultCredential credential)
        {
            if (config == null) throw new ArgumentNullException("config");
            if (info == null) throw new ArgumentNullException("info");
            if (string.IsNullOrEmpty(config.ConfigPath))
                throw new InvalidOperationException("当前配置没有可写入的配置文件。");
            if (config.IsVaultProtected())
            {
                WriteToIni(config.ConfigPath, info, credential);
                return;
            }
            var ini = IniDocument.FromText(config.ConfigPath, config.ToText());
            if (PasswordLibrary.ExternalVaultPath(ini, config.AppDir) == "")
            {
                WriteToIni(config.ConfigPath, info, credential);
                return;
            }
            PasswordLibrary.WriteExternalPasswordLibrary(config.ConfigPath, ini, config.AppDir, info);
        }

        /// <summary>
        /// 把额外密码/字典文件中的密码合并进当前列表（旧版 MergeExtraPasswordFiles 行为）：
        /// 去重、最多 2000 条、保留文件内使用次数。返回是否有新增。
        /// </summary>
        public static bool MergeExtraPasswordFiles(PasswordLibraryData info, IEnumerable<string> extraFiles,
            VaultCredential credential = null)
        {
            if (info == null || extraFiles == null) return false;
            var seen = new HashSet<string>(info.Values, StringComparer.Ordinal);
            var merged = false;
            foreach (var raw in extraFiles)
            {
                var path = PathUtil.TrimPathText(raw ?? "");
                if (path == "" || !File.Exists(path)) continue;
                PasswordLibraryData fileInfo;
                try { fileInfo = PasswordLibrary.ReadPasswordFile(path, credential); }
                catch { continue; }
                for (var i = 0; i < fileInfo.Values.Count; i++)
                {
                    if (info.Values.Count >= PasswordLibraryStore.MaxEntries) break;
                    var value = fileInfo.Values[i];
                    if (!PasswordLibrary.PasswordIsSane(value) || !seen.Add(value)) continue;
                    info.Values.Add(value);
                    info.Counts.Add(i < fileInfo.Counts.Count ? fileInfo.Counts[i] : 0);
                    merged = true;
                }
            }
            return merged;
        }

        internal static void WriteLocked(string iniPath, string original, PasswordLibraryData info,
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
            var text = Serialize(original, info, credential, mode);
            var updated = PasswordLibrary.LibraryRevision(text);
            FileIo.WriteTextAtomic(iniPath, text);
            info.SourceRevision = updated;
        }

        public static string ExportConfiguration(ConfigSnapshot config, string destination)
        {
            var original = config.ToText();
            var doc = IniDocument.FromText("", original);
            var sources = PasswordLibrary.GetPasswordSources(doc, config.AppDir);
            if (sources.Files.Any(source => string.Equals(Path.GetFullPath(destination), Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("不能覆盖外部密码库。");
            if (config.IsVaultProtected() || sources.Primary == "") return original;
            var info = ReadConfiguredLibrary(config);
            if (info.Status != "ok" && info.Status != "empty")
                throw new InvalidOperationException("无法读取外部密码库，未导出：" + info.Status);
            var seen = new HashSet<string>(info.Values, StringComparer.Ordinal);
            foreach (var extra in sources.Extras)
            {
                var more = PasswordLibrary.ReadPasswordFile(extra);
                for (var i = 0; i < more.Values.Count; i++)
                {
                    if (!seen.Add(more.Values[i])) continue;
                    info.Values.Add(more.Values[i]);
                    info.Counts.Add(i < more.Counts.Count ? more.Counts[i] : 0);
                }
            }
            if (info.Values.Count > MaxEntries) throw new InvalidOperationException("密码库条目超过上限，未导出。");
            doc.Set("set", "vaultPath", "");
            doc.Set("set", "passDictFile", "");
            doc.ClearNumberedKeys("passFiles");
            doc.Set("passFiles", "1", "");
            return Serialize(doc.ToText(), info, null, "");
        }

        private static string Serialize(string original, PasswordLibraryData info, VaultCredential credential, string mode)
        {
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
            return text;
        }

        /// <summary>
        /// 旧版 SetVaultLocation 的迁移：在内部 INI 与外部明文主文件之间切换，
        /// 合并目标已有密码，先写目标文件再改配置，失败时保留原配置与原库。
        /// </summary>
        public static bool SetVaultLocation(string iniPath, string appDir, string newPathValue, VaultCredential credential)
        {
            var raw = PathUtil.TrimPathText((newPathValue ?? "").Trim('"'));
            var newPath = "";
            if (raw != "")
            {
                newPath = PathUtil.RelativePath(raw, appDir);
                if (Directory.Exists(newPath))
                    throw new InvalidOperationException("密码库位置必须是文件路径，不能是文件夹。");
                var dir = Path.GetDirectoryName(newPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    throw new InvalidOperationException("密码库所在文件夹不存在：" + dir);
                if (string.Equals(Path.GetFullPath(newPath), Path.GetFullPath(iniPath), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("密码库文件不能是 ArcFlow.ini 本身。");
            }
            var changed = false;
            ConfigFileLock.WithLock(iniPath, () =>
            {
                var original = IniDocument.ReadTextLocked(iniPath, true);
                var doc = IniDocument.FromText(iniPath, original);
                var oldPath = PasswordLibrary.ExternalVaultPath(doc, appDir);
                if (string.Equals(newPath, oldPath, StringComparison.OrdinalIgnoreCase)) return;
                if (newPath != "" && oldPath == "" && PasswordLibrary.HasVaultSection(original) && credential == null)
                    throw new InvalidOperationException("请先解锁密码库，再更改密码库文件位置。");
                if (oldPath != "" && !File.Exists(oldPath))
                    throw new InvalidOperationException("当前密码库文件不存在：" + oldPath);
                PasswordLibraryData info;
                if (oldPath != "")
                {
                    var oldIni = IniDocument.FromText(iniPath, original);
                    info = PasswordLibrary.ReadExternalPasswordLibrary(oldIni, appDir, credential);
                    if (info.Status != "ok" && info.Status != "empty")
                        throw new InvalidOperationException("当前密码库文件无法读取：" + oldPath);
                }
                else info = PasswordLibrary.ParsePasswordLibrary(original, credential);
                if (newPath != "")
                {
                    if (File.Exists(newPath))
                    {
                        var targetText = TextFile.ReadAuto(newPath);
                        if (Regex.IsMatch(targetText ?? "", "(?im)^[ \\t]*\\[set\\][ \\t]*\\r?$"))
                            throw new InvalidOperationException("这个文件是 ArcFlow 配置文件，请换一个文件作为密码库。");
                        if (!string.IsNullOrEmpty(targetText))
                        {
                            var target = PasswordLibrary.PasswordLibraryLooksLikeIni(targetText)
                                ? PasswordLibrary.ParsePasswordLibrary(targetText, credential)
                                : PasswordLibrary.ParsePasswordLines(targetText);
                            var seen = new HashSet<string>(info.Values, StringComparer.Ordinal);
                            for (var i = 0; i < target.Values.Count; i++)
                            {
                                if (info.Values.Count >= 2000) break;
                                var value = target.Values[i];
                                if (!PasswordLibrary.PasswordIsSane(value) || !seen.Add(value)) continue;
                                info.Values.Add(value);
                                info.Counts.Add(i < target.Counts.Count ? target.Counts[i] : 0);
                            }
                        }
                    }
                    PasswordLibrary.WriteExternalPasswordFile(newPath, info);
                    doc.Set("set", "vaultPath", newPath);
                    FileIo.WriteTextAtomic(iniPath, doc.ToText());
                    PasswordLibrary.WriteExternalPasswordMetadata(iniPath, info);
                    PasswordExternalProbe.ClearCache();
                }
                else
                {
                    doc.Set("set", "vaultPath", "");
                    if (doc.Has("passFiles", "1"))
                    {
                        doc.ClearNumberedKeys("passFiles");
                        doc.Set("passFiles", "1", "");
                    }
                    WriteLocked(iniPath, doc.ToText(), info, credential, "", true);
                    PasswordExternalProbe.ClearCache();
                }
                changed = true;
            });
            return changed;
        }

        public sealed class RepairResult
        {
            public string BackupPath = "";
            public bool Repaired;
        }

        /// <summary>
        /// 启动时修复明文内置密码库：先备份为 ArcFlow.ini.passwordbak_yyyyMMdd_HHmmss，
        /// 再重写 [password]/[passwordSort]；外部库、受保护库和无变化文件不改写。
        /// </summary>
        public static RepairResult RepairPasswordDatabase(string iniPath, string appDir)
        {
            var result = new RepairResult();
            if (string.IsNullOrEmpty(iniPath) || !File.Exists(iniPath)) return result;
            ConfigFileLock.WithLock(iniPath, () =>
            {
                var original = IniDocument.ReadTextLocked(iniPath, true);
                var doc = IniDocument.FromText(iniPath, original);
                if (PasswordLibrary.HasVaultSection(original)) return;
                if (PasswordLibrary.ExternalVaultPath(doc, appDir) != "") return;
                PasswordLibraryData info;
                try { info = PasswordLibrary.ParsePasswordLibrary(original); }
                catch { return; }
                if (!info.Changed) return;
                var backup = iniPath + ".passwordbak_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                try
                {
                    if (File.Exists(backup)) File.Delete(backup);
                    File.Copy(iniPath, backup, false);
                }
                catch { return; }
                try
                {
                    WriteLocked(iniPath, original, info, null, "", false);
                    result.BackupPath = backup;
                    result.Repaired = true;
                }
                catch
                {
                    try { if (File.Exists(backup)) File.Delete(backup); } catch { }
                }
            });
            return result;
        }
    }
}
