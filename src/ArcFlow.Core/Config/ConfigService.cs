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

    /// <summary>配置文件所有者：持有可变 IniDocument，写回经配置文件互斥锁；任务用 Snapshot。</summary>
    public sealed class ConfigService
    {
        private readonly IniDocument doc;
        private readonly ConfigOptions options;

        public string ConfigPath { get; private set; }
        public ConfigOptions Options { get { return options; } }

        private ConfigService(string path, ConfigOptions options, IniDocument doc)
        {
            ConfigPath = path;
            this.options = options;
            this.doc = doc;
        }

        public static ConfigService Open(string path, ConfigOptions options)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("path");
            if (options == null) throw new ArgumentNullException("options");
            var loaded = ConfigFileLock.WithLock(path, () => ConfigBootstrapper.LoadOrCreate(path, options));
            return new ConfigService(path, options, loaded);
        }

        public string Get(string section, string key, string defaultValue = "")
        {
            return doc.Get(section, key, defaultValue);
        }

        public void Set(string key, string value)
        {
            var def = ConfigSchema.Find(key);
            if (def == null) throw new ArgumentException("Unknown config key: " + key);
            Set(def.Section, key, value);
        }

        public void Set(string section, string key, string value)
        {
            ConfigFileLock.WithLock(ConfigPath, () =>
            {
                doc.Set(section, key, value ?? "");
                doc.Save();
                return 0;
            });
        }

        public void Delete(string section, string key)
        {
            ConfigFileLock.WithLock(ConfigPath, () =>
            {
                doc.Delete(section, key);
                doc.Save();
                return 0;
            });
        }

        public void Mutate(Action<IniDocument> action)
        {
            ConfigFileLock.WithLock(ConfigPath, () =>
            {
                action(doc);
                doc.Save();
                return 0;
            });
        }

        public ConfigSnapshot Snapshot()
        {
            return ConfigFileLock.WithLock(ConfigPath, () => new ConfigSnapshot(ConfigPath, options.AppDir, doc.ToText()));
        }
    }
}
