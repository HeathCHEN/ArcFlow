using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Config
{
    public sealed class ConfigOptions
    {
        public string AppDir { get; private set; }
        public bool IsCompiled { get; private set; }
        public int BuildVersion { get; private set; }

        public bool DiscoverLegacy { get; private set; }

        public ConfigOptions(string appDir, bool isCompiled, int buildVersion)
            : this(appDir, isCompiled, buildVersion, true) { }

        public ConfigOptions(string appDir, bool isCompiled, int buildVersion, bool discoverLegacy)
        {
            DiscoverLegacy = discoverLegacy;
            AppDir = appDir ?? "";
            IsCompiled = isCompiled;
            BuildVersion = buildVersion;
        }
    }

    /// <summary>配置键的节与默认值；只保存不可变 schema 数据，不保存任务状态。</summary>
    public static class ConfigSchema
    {
        public sealed class Entry
        {
            public readonly string Key, Section, DefaultValue, InitialValue;
            public Entry(string key, string defaultValue, string section = "set", string initialValue = null)
            {
                Key = key;
                Section = section;
                DefaultValue = defaultValue;
                InitialValue = initialValue ?? defaultValue;
            }
        }

        public static readonly ReadOnlyCollection<Entry> Entries = Array.AsReadOnly(new[]
        {
            new Entry("zipDir", "", initialValue: "%ArcFlowDir%\\7-zip"), new Entry("icon", ""), new Entry("targetDir", ""),
            new Entry("extractToSameNameFolder", "0"), new Entry("delSource", "0"), new Entry("delWhenHasPass", "0"),
            new Entry("delIntermediate", "1"), new Entry("successPercent", "90"), new Entry("extractPrecheck", "1"),
            new Entry("embeddedAuto", "1"), new Entry("logLevel", "0"), new Entry("nesting", "0", initialValue: "1"),
            new Entry("nestingMuilt", "0"), new Entry("hideRunSize", "10"), new Entry("cmdLog", "0"),
            new Entry("dynamicPassSort", "1"), new Entry("passProbeEnabled", "1"), new Entry("passProbe", "1"),
            new Entry("passProbeThreads", "0"), new Entry("passDictFile", ""), new Entry("vaultPath", ""),
            new Entry("test", "0"), new Entry("partSkip", "0", initialValue: "1"), new Entry("autoRemovePass", "0"),
            new Entry("autoAddPass", "0"), new Entry("resultNotify", "1"), new Entry("compactSettings", "0"),
            new Entry("appearance", "auto"), new Entry("language", "zh-CN"), new Entry("openFolderAfter", "0"),
            new Entry("autoUpdate", "1"), new Entry("parallel", "0"), new Entry("copyTo", "0"),
            new Entry("copyToDir", ""), new Entry("delAfterCopy", "0"), new Entry("copyCancelCleanup", "1"),
            new Entry("winrarFallback", "1"), new Entry("winrarDir", ""), new Entry("bsdtarFallback", "1"),
            new Entry("bsdtarExe", "%ArcFlowDir%\\tar.exe"), new Entry("logMax", "100"),
            new Entry("previewCache", "1"), new Entry("previewCacheMaxMB", "200"), new Entry("previewCacheMaxDays", "30"),
            new Entry("previewCacheMaxFiles", "200"), new Entry("previewAutoProbe", "1"), new Entry("previewMaxNested", "30"),
            new Entry("previewMaxProbeCandidates", "60"), new Entry("previewMaxEmbeddedProbes", "12"),
            new Entry("previewMaxProbeMB", "10240"), new Entry("previewPasswordBudgetSec", "15"),
            new Entry("previewPageSize", "250"), new Entry("previewMaxTreeCacheNodes", "4000"),
            new Entry("mojibakeFix", "1"), new Entry("mojibakeExe", "%ArcFlowDir%\\日文乱码处理软件.exe"),
            new Entry("watchEnabled", "0"), new Entry("watchAuto", "0"), new Entry("watchNotifyEnabled", "1"),
            new Entry("watchNotifyStartup", "1"), new Entry("watchNotifyExtractStart", "1"), new Entry("watchNotifyExtractDone", "1"),
            new Entry("watchShowChain", "0"), new Entry("watchInProgressMark", "1"), new Entry("watchSilent", "1"),
            new Entry("watchRecursive", "1"), new Entry("watchInterval", "15"), new Entry("watchStable", "15"),
            new Entry("compressFormat", "zip"), new Entry("compressLevel", "5"), new Entry("compressMethod", "lzma2"),
            new Entry("compressPassword", ""), new Entry("compressHeader", "1"), new Entry("compressVolume", ""),
            new Entry("compressSolid", "0"), new Entry("compressThreads", "0"), new Entry("compressDeleteSource", "0"),
            new Entry("openZipName", "", "menu", initialValue: "用7-Zip打开"), new Entry("unZipName", "", "menu", initialValue: "智能解压"),
            new Entry("unZipToName", "解压到…", "menu"), new Entry("unZipHereName", "解压到当前位置", "menu"),
            new Entry("checkZipName", "检查压缩包", "menu"), new Entry("previewName", "解压前预览", "menu"),
            new Entry("unZipCPName", "", "menu", initialValue: "手动指定代码页解压"), new Entry("panelName", "打开ArcFlow控制面板", "menu"),
            new Entry("addZipName", "", "menu", initialValue: "压缩"), new Entry("add", "", "7z", initialValue: ".zip\""), new Entry("openAdd", "", "7z", initialValue: ".zip\" -tzip -mx=0 -aou -ad"),
            new Entry("lastPass", "", "temp"), new Entry("version", "0", "temp")
        });

        private static readonly Dictionary<string, Entry> ByKey = BuildMap();

        private static Dictionary<string, Entry> BuildMap()
        {
            var map = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in Entries) map[e.Key] = e;
            return map;
        }

        public static Entry Find(string key)
        {
            Entry e;
            return ByKey.TryGetValue(key ?? "", out e) ? e : null;
        }
    }

    /// <summary>SmartZip 4.16 IniStore.IniCreate / IniCreate 迁移逻辑的 C# 迁移。</summary>
    public static class ConfigBootstrapper
    {
        private static readonly string[] OldDefaultRenameExt = {
            "mp+3<--->mp3", "MOV.bz2<--->zip", "MOV<--->zip", "pdf<--->rar", "7zz<--->7z",
            "jpg<--->rar", "png<--->rar", "r32<--->rar", "txt<--->rar", "gif<--->rar", "mp4<--->zip"
        };

        private static string Read(IniDocument doc, string section, string key, string defaultValue = "")
        {
            var value = doc.Get(section, key, defaultValue);
            if (!string.IsNullOrEmpty(value) && (value.IndexOf('\uFFFD') >= 0 || value.Contains("锟斤拷")))
                return defaultValue;
            return value;
        }

        private static void Set(IniDocument doc, string key, string value)
        {
            var def = ConfigSchema.Find(key);
            if (def == null) throw new ArgumentException("Unknown config key: " + key);
            doc.Set(def.Section, key, value);
        }

        public static IniDocument LoadOrCreate(string path, ConfigOptions options)
        {
            if (options == null) throw new ArgumentNullException("options");
            path = ConfigMigration.WritablePath(path);
            return ConfigFileLock.WithLock(path, () =>
            {
                var current = IniDocument.Load(path);
                var original = current.ToText();
                var primary = ConfigMigration.IsPrimary(path);
                var imported = primary ? ConfigMigration.ReadLegacy(path, current, options.DiscoverLegacy) : null;
                var doc = imported ?? current;
                if (imported == null && !File.Exists(path))
                    doc = CreateDefaultDocument(path, options);
                else
                    Upgrade(doc, options);
                if (primary) ConfigMigration.MarkComplete(doc);
                if (doc.ToText() != original) doc.Save();
                return doc;
            });
        }

        internal static void Upgrade(IniDocument doc, ConfigOptions options)
        {
            MigrateExisting(doc, options);
            EnsureCoreDefaults(doc);
            if (doc.Get("temp", "version") != options.BuildVersion.ToString())
                Set(doc, "version", options.BuildVersion.ToString());
        }

        public static IniDocument CreateDefaultDocument(string path, ConfigOptions options)
        {
            var doc = IniDocument.Empty(path);
            WriteNew(doc, options);
            EnsureCoreDefaults(doc);
            Set(doc, "version", options.BuildVersion.ToString());
            return doc;
        }

        // Keep the historical INI order independent of the schema's UI order.
        private static void SetInitial(IniDocument doc, params string[] keys)
        {
            foreach (var key in keys)
            {
                var entry = ConfigSchema.Find(key);
                doc.Set(entry.Section, entry.Key, entry.InitialValue);
            }
        }

        private static void WriteNew(IniDocument doc, ConfigOptions options)
        {
            SetInitial(doc, "zipDir");
            doc.Set("set", "icon", options.IsCompiled ? "%ArcFlowDir%\\ArcFlow.exe" : "%ArcFlowDir%\\ico.ico");
            SetInitial(doc, "nesting", "nestingMuilt", "partSkip", "delSource", "delWhenHasPass",
                "delIntermediate", "autoAddPass", "resultNotify", "openFolderAfter", "autoUpdate",
                "dynamicPassSort", "passProbeEnabled", "passProbe", "passProbeThreads", "passDictFile",
                "vaultPath", "autoRemovePass", "targetDir", "test", "successPercent", "extractPrecheck",
                "embeddedAuto", "appearance", "language", "logLevel", "cmdLog", "hideRunSize", "parallel",
                "copyTo", "copyToDir", "delAfterCopy", "copyCancelCleanup", "winrarFallback", "winrarDir",
                "bsdtarFallback", "bsdtarExe", "logMax", "previewCache", "previewCacheMaxMB",
                "previewCacheMaxDays", "previewCacheMaxFiles", "previewAutoProbe", "previewMaxNested",
                "previewMaxProbeCandidates", "previewMaxEmbeddedProbes", "previewMaxProbeMB",
                "previewPasswordBudgetSec", "previewPageSize", "previewMaxTreeCacheNodes", "mojibakeFix",
                "watchEnabled");
            doc.Set("set", "watchDir", "");
            doc.Set("watchDirs", "1", "");
            SetInitial(doc, "watchAuto", "watchNotifyEnabled", "watchNotifyStartup", "watchNotifyExtractStart",
                "watchNotifyExtractDone", "watchShowChain", "watchInProgressMark", "watchSilent",
                "watchRecursive", "watchInterval", "watchStable", "compressFormat", "compressLevel",
                "compressMethod", "compressPassword", "compressHeader", "compressVolume", "compressSolid",
                "compressThreads", "compressDeleteSource");
            doc.Set("set", "addDir2Pass", "0");
            SetInitial(doc, "openZipName", "unZipName", "unZipToName", "unZipHereName", "checkZipName",
                "unZipCPName", "panelName", "addZipName");
            WriteList(doc, "ext", new[] { "zip", "rar", "7z", "001", "cab", "bz2", "gz", "gzip", "tar" });
            WriteList(doc, "extExp", new[] { "^\\d+$", "zi", "7", "z" });
            WriteList(doc, "extForOpen", new[] { "iso", "apk", "wim", "exe" });
            doc.Set("renameExt", "1", "");
            doc.Set("renameName", "1", "");
            doc.Set("renameExp", "1", "");
            doc.Set("excludeExt", "1", "");
            doc.Set("deleteExp", "1", "");
            SetInitial(doc, "openAdd", "add");
            WriteList(doc, "unZipCheckError", new[] { "Wrong password<--->1", "Cannot open encrypted archive<--->1", "No files to process<--->1", "ERROR:<--->10" });
            doc.Set("unZipCheckErrorExp", "1", "");
            doc.Set("unZipCheckSuccess", "1", "Everything is Ok<--->1");
            doc.Set("unZipCheckSuccessExp", "1", "");
            doc.Set("openZipCheckError", "1", "Errors: 1<--->1");
            doc.Set("openZipCheckError", "2", "ERROR:<--->1");
            doc.Set("openZipCheckErrorExp", "1", "");
            doc.Set("openZipCheckSuccess", "1", "Enter password (will not be echoed):<--->1");
            doc.Set("openZipCheckSuccessExp", "1", "\\d*-\\d*-\\d* *\\d*:\\d*:\\d* *\\d* *\\d* *(\\d*) files(, (\\d*) folders)?<--->1");
        }

        private static void WriteList(IniDocument doc, string section, string[] values)
        {
            for (var i = 0; i < values.Length; i++) doc.Set(section, (i + 1).ToString(), values[i]);
        }

        private static void MigrateExisting(IniDocument doc, ConfigOptions options)
        {
            foreach (var key in new[] { "resultNotify", "embeddedAuto", "appearance" })
                if (Read(doc, "set", key) == "")
                    Set(doc, key, ConfigSchema.Find(key).DefaultValue);
            var language = Read(doc, "set", "language");
            if (language == "" || !Regex.IsMatch(language.ToLowerInvariant(), "^(zh-cn|zh|en|en-us|en-gb|english)$"))
                Set(doc, "language", "zh-CN");
            foreach (var key in new[]
            {
                "passProbeEnabled", "successPercent", "openFolderAfter", "autoUpdate", "parallel", "copyTo", "copyToDir",
                "delAfterCopy", "copyCancelCleanup", "winrarFallback", "winrarDir", "bsdtarFallback", "bsdtarExe",
                "logMax", "previewCache", "previewCacheMaxMB", "previewCacheMaxDays", "previewCacheMaxFiles",
                "previewAutoProbe", "previewMaxNested", "previewMaxProbeCandidates", "previewMaxEmbeddedProbes",
                "previewMaxProbeMB", "previewPasswordBudgetSec", "previewPageSize", "previewMaxTreeCacheNodes",
                "mojibakeFix", "watchEnabled", "delIntermediate"
            })
                if (Read(doc, "set", key) == "")
                    Set(doc, key, ConfigSchema.Find(key).DefaultValue);
            if (Read(doc, "set", "watchDir") == "")
                doc.Set("set", "watchDir", "");
            foreach (var key in new[]
            {
                "watchAuto", "watchNotifyEnabled", "watchNotifyStartup", "watchNotifyExtractStart", "watchNotifyExtractDone",
                "watchShowChain", "watchInProgressMark", "watchSilent", "watchRecursive", "watchInterval", "watchStable"
            })
                if (Read(doc, "set", key) == "")
                    Set(doc, key, ConfigSchema.Find(key).DefaultValue);
            if (!doc.Has("passFiles", "1"))
            {
                var seeds = new List<string>();
                foreach (var key in new[] { "vaultPath", "passDictFile" })
                {
                    var raw = PathUtil.TrimPathText(Read(doc, "set", key));
                    if (raw != "") seeds.Add(raw);
                }
                for (var i = 0; i < seeds.Count; i++) doc.Set("passFiles", (i + 1).ToString(), seeds[i]);
            }
            if (!doc.Has("watchDirs", "1"))
            {
                var legacy = PathUtil.TrimPathText(Read(doc, "set", "watchDir"));
                if (legacy != "")
                {
                    doc.Set("watchDirs", "1", legacy);
                    doc.Set("set", "watchDir", "");
                }
            }
            foreach (var pair in new[]
            {
                new[] { "openZipName", "用7-Zip打开" }, new[] { "unZipName", "智能解压" },
                new[] { "checkZipName", "检查压缩包" }, new[] { "unZipCPName", "手动指定代码页解压" },
                new[] { "addZipName", "压缩" }, new[] { "panelName", "打开ArcFlow控制面板" }
            })
                if (Read(doc, "menu", pair[0]) == "")
                    Set(doc, pair[0], pair[1]);
            var mi = Read(doc, "set", "mojibakeExe");
            var mi2 = PathUtil.ToAppPath(mi, options.AppDir);
            var m = Regex.Match(mi2, "^%ArcFlowDir%\\\\([^\\\\]+)\\.exe$", RegexOptions.IgnoreCase);
            if (m.Success && (m.Groups[1].Value.Contains("?") || (m.Groups[1].Value.Contains("��") && !File.Exists(PathUtil.RelativePath(mi2, options.AppDir)))))
                Set(doc, "mojibakeExe", "");
            else if (mi2 != mi)
                Set(doc, "mojibakeExe", mi2);

            var versionRaw = doc.Get("temp", "version", "");
            int oldVersion;
            if (versionRaw != "" && int.TryParse(versionRaw, out oldVersion) && oldVersion < 157)
            {
                if (IsOldDefaultSection(doc, "renameExt", OldDefaultRenameExt))
                    ClearRenameSection(doc, "renameExt");
                if (IsOldDefaultSection(doc, "renameName", new[] { "666666<--->" }))
                    ClearRenameSection(doc, "renameName");
                if (IsOldDefaultSection(doc, "renameExp", new[] { "^[ \t]+<--->", "[ \t]+$<--->" }))
                    ClearRenameSection(doc, "renameExp");
            }
        }

        private static bool IsOldDefaultSection(IniDocument doc, string section, string[] expected)
        {
            var actual = new List<string>();
            for (var i = 1; i <= 64; i++)
            {
                if (!doc.Has(section, i.ToString())) break;
                actual.Add(doc.Get(section, i.ToString(), "").Trim().ToLowerInvariant());
            }
            if (actual.Count != expected.Length) return false;
            var set = new HashSet<string>(expected.Select(x => x.ToLowerInvariant()));
            foreach (var v in actual)
                if (!set.Remove(v)) return false;
            return set.Count == 0;
        }

        private static void ClearRenameSection(IniDocument doc, string section)
        {
            var keys = new List<int>();
            for (var i = 1; i <= 64; i++)
                if (doc.Has(section, i.ToString())) keys.Add(i);
            foreach (var key in keys) doc.Delete(section, key.ToString());
            doc.Set(section, "1", "");
        }

        public static void EnsureCoreDefaults(IniDocument doc)
        {
            // 与 SmartZip 4.16/AHK Map 实际迭代顺序一致：excludeName 在前。
            var arrays = new List<KeyValuePair<string, string[]>>
            {
                new KeyValuePair<string, string[]>("excludeName", new[] { ".DS_Store", "__MACOSX", "Thumbs.db" }),
                new KeyValuePair<string, string[]>("ext", new[] { "zip", "rar", "7z", "001", "cab", "bz2", "gz", "gzip", "tar" }),
                new KeyValuePair<string, string[]>("extExp", new[] { "^\\d+$", "zi", "7", "z" }),
                new KeyValuePair<string, string[]>("extForOpen", new[] { "iso", "apk", "wim", "exe" })
            };
            foreach (var kv in arrays)
                if (!doc.Has(kv.Key, "1")) WriteList(doc, kv.Key, kv.Value);
            foreach (var section in new[] { "renameExt", "renameName", "renameExp" })
                if (!doc.Has(section, "1")) doc.Set(section, "1", "");
            if (Read(doc, "unZipCheckError", "1") == "")
                WriteList(doc, "unZipCheckError", new[] { "Wrong password<--->1", "Cannot open encrypted archive<--->1", "No files to process<--->1", "ERROR:<--->10" });
            if (Read(doc, "unZipCheckSuccess", "1") == "")
                doc.Set("unZipCheckSuccess", "1", "Everything is Ok<--->1");
            if (Read(doc, "openZipCheckError", "1") == "")
            {
                doc.Set("openZipCheckError", "1", "Errors: 1<--->1");
                doc.Set("openZipCheckError", "2", "ERROR:<--->1");
            }
            if (Read(doc, "7z", "add") == "")
                doc.Set("7z", "add", ".zip\"");
            if (Read(doc, "7z", "openAdd") == "")
                doc.Set("7z", "openAdd", ".zip\" -tzip -mx=0 -aou -ad");
            if (Read(doc, "openZipCheckSuccess", "1") == "")
            {
                doc.Set("openZipCheckSuccess", "1", "Enter password (will not be echoed):<--->1");
                doc.Set("openZipCheckSuccess", "2", "\\d*-\\d*-\\d* *\\d*:\\d*:\\d* *\\d* *\\d* *(\\d*) files(, (\\d*) folders)?<--->1");
            }
        }
    }
}

