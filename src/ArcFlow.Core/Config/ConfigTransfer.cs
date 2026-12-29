using System;
using System.IO;
using System.Linq;
using ArcFlow.Core.Passwords;

namespace ArcFlow.Core.Config
{
    public sealed partial class ConfigService
    {
        /// <summary>从一次读取的副本校验并导入。成功返回已校验备份的绝对路径。</summary>
        public string ImportWithBackup(string sourcePath, string backupPath = null)
        {
            if (string.IsNullOrWhiteSpace(sourcePath) ||
                !string.Equals(Path.GetExtension(sourcePath), ".ini", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请选择 .ini 配置文件。");
            var source = Path.GetFullPath(sourcePath);
            if (source.Equals(ConfigPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("不能导入当前正在使用的配置文件。");

            // Do not nest source and destination locks in arbitrary path order.
            var text = ConfigFileLock.WithLock(source, () => IniDocument.ReadTextLocked(source));
            var imported = IniDocument.FromText("", text);
            if (text.IndexOf('\0') >= 0 || text.IndexOf('\uFFFD') >= 0 || !imported.Has("set", "zipDir"))
                throw new InvalidDataException("文件缺少有效的 ArcFlow 配置项。");
            ValidateVault(text);
            ConfigMigration.NormalizePaths(imported);
            ConfigBootstrapper.Upgrade(imported, Options);
            return ReplaceWithBackup("导入", backupPath, original => imported);
        }

        /// <summary>保留密码库、保护方式和来源设置，重置其他配置。</summary>
        public string ResetWithBackup(string backupPath = null)
        {
            return ReplaceWithBackup("重置", backupPath, original =>
            {
                var fresh = ConfigBootstrapper.CreateDefaultDocument("", Options);
                foreach (var key in new[] { "vaultPath", "passDictFile", "passProbeEnabled", "passProbe",
                    "passProbeThreads", "dynamicPassSort", "autoAddPass", "autoRemovePass", "addDir2Pass" })
                    if (original.Has("set", key)) fresh.Set("set", key, original.Get("set", key));
                if (original.Has("temp", "lastPass"))
                    fresh.Set("temp", "lastPass", original.Get("temp", "lastPass"));
                fresh.CopySectionsFrom(original, "password", "passwordSort", "passwordCategories",
                    "passwordCategory", "passwordMeta", "passwordVault", "passFiles");
                return fresh;
            });
        }

        private static void ValidateVault(string text)
        {
            if (PasswordLibrary.HasVaultSection(text) && PasswordVault.Parse(text) == null)
                throw new InvalidDataException("密码库保护格式无法读取。");
        }

        private string ReplaceWithBackup(string operation, string backupPath, Func<IniDocument, IniDocument> prepare)
        {
            return ConfigFileLock.WithLock(ConfigPath, () =>
            {
                var bytes = File.ReadAllBytes(ConfigPath);
                var doc = prepare(IniDocument.FromText("", IniDocument.Decode(bytes)));
                if (ConfigMigration.IsPrimary(ConfigPath)) ConfigMigration.MarkComplete(doc);
                var replacement = doc.ToText();
                ValidateVault(replacement);

                var backup = backupPath == null
                    ? Path.Combine(Path.GetDirectoryName(ConfigPath), "ArcFlow-" + operation + "前-"
                        + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N") + ".ini")
                    : Path.GetFullPath(backupPath);
                // Never overwrite another backup or the source, including aliases.
                using (var stream = new FileStream(backup, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                    stream.Position = 0;
                    using (var reader = new BinaryReader(stream))
                        if (!bytes.SequenceEqual(reader.ReadBytes(bytes.Length)) || stream.Length != bytes.Length)
                            throw new IOException("配置备份校验失败，未执行" + operation + "。");
                }
                Commit(replacement);
                return backup;
            });
        }
    }
}
