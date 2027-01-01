using System;
using System.Collections.Generic;

namespace ArcFlow.Core.Config
{
    /// <summary>一次保存中明确修改的字段和有序列表。未提交的键以磁盘为准。</summary>
    public sealed class ConfigChangeSet
    {
        private readonly List<Action<IniDocument>> edits = new List<Action<IniDocument>>();

        public ConfigChangeSet Set(string key, string value)
        {
            var entry = ConfigSchema.Find(key);
            if (entry == null) throw new ArgumentException("Unknown config key: " + key);
            return Set(entry.Section, entry.Key, value);
        }

        public ConfigChangeSet Set(string section, string key, string value)
        {
            Validate(section, key, value);
            edits.Add(doc => doc.Set(section, key, value));
            return this;
        }

        public ConfigChangeSet Delete(string section, string key)
        {
            Validate(section, key, "");
            edits.Add(doc => doc.Delete(section, key));
            return this;
        }

        public ConfigChangeSet ReplaceList(string section, IEnumerable<string> values)
        {
            if (values == null) throw new ArgumentNullException("values");
            Validate(section, "1", "");
            var items = new List<string>();
            foreach (var item in values)
            {
                if (string.IsNullOrEmpty(item)) continue;
                Validate(section, "1", item);
                items.Add(item);
            }
            edits.Add(doc =>
            {
                doc.ClearNumberedKeys(section);
                for (var i = 0; i < items.Count; i++)
                    doc.Set(section, (i + 1).ToString(), items[i]);
                if (items.Count == 0) doc.Set(section, "1", "");
                if (section.Equals("watchDirs", StringComparison.OrdinalIgnoreCase))
                    doc.Delete("set", "watchDir");
                // passFiles 的迁移/清理由保存流程调用 SetVaultLocation 与显式清空 passDictFile 完成，
                // 这里不删除 vaultPath，保留 vaultPath 与 [passFiles] 独立配置（item 524）。
            });
            return this;
        }

        private static void Validate(string section, string key, string value)
        {
            if (string.IsNullOrWhiteSpace(section) || string.IsNullOrWhiteSpace(key)
                || section.IndexOfAny(new[] { '[', ']', '\r', '\n', '\0' }) >= 0
                || key.IndexOfAny(new[] { '=', '\r', '\n', '\0' }) >= 0
                || (value ?? "").IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
                throw new ArgumentException("配置节、键或值无效。");
        }

        internal void ApplyTo(IniDocument doc)
        {
            foreach (var edit in edits) edit(doc);
        }
    }
}
