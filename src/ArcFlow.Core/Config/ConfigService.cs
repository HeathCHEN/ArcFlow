using System;
using System.Collections.Generic;
using System.Globalization;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Config
{
    /// <summary>单次任务只读配置快照；状态自包含，不受后续 ConfigService 写回影响。</summary>
    public sealed class ConfigSnapshot
    {
        private readonly IniDocument doc;
        public string ConfigPath { get; private set; }
        public string AppDir { get; private set; }

        public ConfigSnapshot(string configPath, string appDir, string text)
        {
            ConfigPath = configPath ?? "";
            AppDir = appDir ?? "";
            doc = IniDocument.FromText(ConfigPath, text);
        }

        public string Get(string key)
        {
            var def = ConfigSchema.Find(key);
            if (def == null) return "";
            return doc.Get(def.Section, key, def.DefaultValue);
        }

        public string Get(string section, string key, string defaultValue = "")
        {
            return doc.Get(section, key, defaultValue);
        }

        public bool Has(string section, string key)
        {
            return doc.Has(section, key);
        }

        public int GetInt(string key, int defaultValue = 0)
        {
            var value = Get(key);
            int parsed;
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ? parsed : defaultValue;
        }

        public long GetLong(string key, long defaultValue = 0)
        {
            var value = Get(key);
            long parsed;
            return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ? parsed : defaultValue;
        }

        public bool GetBool(string key, bool defaultValue = false)
        {
            var value = Get(key);
            if (value == "") return defaultValue;
            int parsed;
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)) return parsed != 0;
            var low = value.ToLowerInvariant();
            if (low == "true" || low == "on") return true;
            if (low == "false" || low == "off") return false;
            return defaultValue;
        }

        public List<string> GetList(string section)
        {
            var list = new List<string>();
            for (var i = 1; ; i++)
            {
                var value = doc.Get(section, i.ToString(), "");
                if (value == "") break;
                list.Add(value);
            }
            return list;
        }

        public string ResolvePath(string key)
        {
            return PathUtil.RelativePath(Get(key), AppDir);
        }

        public string ResolvePathValue(string value)
        {
            return PathUtil.RelativePath(value, AppDir);
        }

        public bool IsVaultProtected()
        {
            return PasswordLibrary.HasVaultSection(doc.ToText());
        }

        public string ToText()
        {
            return doc.ToText();
        }
    }

    /// <summary>只发布提交成功的快照。每次修改都从锁内的最新文件开始。</summary>
    public sealed partial class ConfigService
    {
        private volatile ConfigSnapshot current;
        public string ConfigPath { get; private set; }
        public ConfigOptions Options { get; private set; }

        private ConfigService(IniDocument doc, ConfigOptions options)
        {
            ConfigPath = doc.Path;
            Options = options;
            current = new ConfigSnapshot(ConfigPath, options.AppDir, doc.ToText());
        }

        public static ConfigService Open(string path, ConfigOptions options)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("path");
            if (options == null) throw new ArgumentNullException("options");
            return new ConfigService(ConfigBootstrapper.LoadOrCreate(path, options), options);
        }

        public string Get(string section, string key, string defaultValue = "")
        {
            return current.Get(section, key, defaultValue);
        }

        public void Set(string key, string value)
        {
            Apply(new ConfigChangeSet().Set(key, value));
        }

        public void Set(string section, string key, string value)
        {
            Apply(new ConfigChangeSet().Set(section, key, value));
        }

        public void Delete(string section, string key)
        {
            Apply(new ConfigChangeSet().Delete(section, key));
        }

        public void Apply(ConfigChangeSet changes)
        {
            if (changes == null) throw new ArgumentNullException("changes");
            Mutate(changes.ApplyTo);
        }

        public void Mutate(Action<IniDocument> action)
        {
            if (action == null) throw new ArgumentNullException("action");
            ConfigFileLock.WithLock(ConfigPath, () =>
            {
                var original = IniDocument.ReadTextLocked(ConfigPath);
                // Compatibility callback receives a detached copy with no writable path.
                var work = IniDocument.FromText("", original);
                var before = work.ToText();
                action(work);
                var text = work.ToText();
                // A compatibility callback can re-enter this thread's named mutex.
                if (IniDocument.ReadTextLocked(ConfigPath) != original)
                    throw new InvalidOperationException("配置已被其他操作修改，请刷新后重试。");
                if (text == before)
                    current = new ConfigSnapshot(ConfigPath, Options.AppDir, before);
                else
                    Commit(text);
            });
        }

        private void Commit(string text)
        {
            var snapshot = new ConfigSnapshot(ConfigPath, Options.AppDir, text);
            FileIo.WriteTextAtomic(ConfigPath, text);
            current = snapshot;
        }

        public ConfigSnapshot Snapshot()
        {
            return current;
        }
    }
}
