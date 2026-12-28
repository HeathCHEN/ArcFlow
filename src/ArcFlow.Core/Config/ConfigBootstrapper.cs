using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Config
{
    public sealed class ConfigOptions
    {
        public string AppDir { get; set; }
        public bool IsCompiled { get; set; }
        public int BuildVersion { get; set; }

        public ConfigOptions(string appDir, bool isCompiled, int buildVersion)
        {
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
            public string Key, Section, DefaultValue;
            public Entry(string key, string defaultValue, string section = "set")
            {
                Key = key; DefaultValue = defaultValue; Section = section;
            }
        }

        public static readonly Entry[] Entries = new[]
        {
            new Entry("zipDir", ""), new Entry("icon", ""), new Entry("targetDir", ""),
            new Entry("extractToSameNameFolder", "0"), new Entry("delSource", "0"), new Entry("delWhenHasPass", "0"),
            new Entry("delIntermediate", "1"), new Entry("successPercent", "90"), new Entry("extractPrecheck", "1"),
            new Entry("embeddedAuto", "1"), new Entry("logLevel", "0"), new Entry("nesting", "0"),
            new Entry("nestingMuilt", "0"), new Entry("hideRunSize", "10"), new Entry("cmdLog", "0"),
            new Entry("dynamicPassSort", "1"), new Entry("passProbeEnabled", "1"), new Entry("passProbe", "1"),
            new Entry("passProbeThreads", "0"), new Entry("passDictFile", ""), new Entry("vaultPath", ""),
            new Entry("test", "0"), new Entry("partSkip", "0"), new Entry("autoRemovePass", "0"),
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
            new Entry("openZipName", "", "menu"), new Entry("unZipName", "", "menu"),
            new Entry("unZipToName", "解压到…", "menu"), new Entry("unZipHereName", "解压到当前位置", "menu"),
            new Entry("checkZipName", "检查压缩包", "menu"), new Entry("previewName", "解压前预览", "menu"),
            new Entry("unZipCPName", "", "menu"), new Entry("panelName", "打开ArcFlow控制面板", "menu"),
            new Entry("addZipName", "", "menu"), new Entry("add", "", "7z"), new Entry("openAdd", "", "7z"),
            new Entry("lastPass", "", "temp"), new Entry("version", "0", "temp")
        };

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
            var existed = File.Exists(path);
            var doc = existed ? IniDocument.Load(path) : IniDocument.Empty(path);
            if (!existed)
                WriteNew(doc, options);
            else
                MigrateExisting(doc, options);
            EnsureCoreDefaults(doc);
            var versionRaw = doc.Get("temp", "version", "");
            if (!existed || versionRaw != options.BuildVersion.ToString())
                Set(doc, "version", options.BuildVersion.ToString());
            doc.Save();
            return doc;
        }

        public static IniDocument CreateDefaultDocument(string path, ConfigOptions options)
        {
            var doc = IniDocument.Empty(path);
            WriteNew(doc, options);
            EnsureCoreDefaults(doc);
            Set(doc, "version", options.BuildVersion.ToString());
            return doc;
        }

        private static void WriteNew(IniDocument doc, ConfigOptions options)
        {
            doc.Set("set", "zipDir", "%ArcFlowDir%\\7-zip");
            doc.Set("set", "icon", options.IsCompiled ? "%ArcFlowDir%\\ArcFlow.exe" : "%ArcFlowDir%\\ico.ico");
            Set(doc, "nesting", "1");
            Set(doc, "nestingMuilt", "0");
            Set(doc, "partSkip", "1");
            Set(doc, "delSource", "0");
            Set(doc, "delWhenHasPass", "0");
            Set(doc, "delIntermediate", "1");
            Set(doc, "autoAddPass", "0");
            Set(doc, "resultNotify", "1");
            Set(doc, "openFolderAfter", "0");
            Set(doc, "autoUpdate", "1");
            Set(doc, "dynamicPassSort", "1");
            Set(doc, "passProbeEnabled", "1");
            Set(doc, "passProbe", "1");
            Set(doc, "passProbeThreads", "0");
            Set(doc, "passDictFile", "");
            Set(doc, "vaultPath", "");
            Set(doc, "autoRemovePass", "0");
            Set(doc, "targetDir", "");
            Set(doc, "test", "0");
            Set(doc, "successPercent", "90");
            Set(doc, "extractPrecheck", "1");
            Set(doc, "embeddedAuto", "1");
            Set(doc, "appearance", "auto");
            Set(doc, "language", "zh-CN");
            Set(doc, "logLevel", "0");
            Set(doc, "cmdLog", "0");
            Set(doc, "hideRunSize", "10");
            Set(doc, "parallel", "0");
            Set(doc, "copyTo", "0");
            Set(doc, "copyToDir", "");
            Set(doc, "delAfterCopy", "0");
            Set(doc, "copyCancelCleanup", "1");
            Set(doc, "winrarFallback", "1");
            Set(doc, "winrarDir", "");
            Set(doc, "bsdtarFallback", "1");
            Set(doc, "bsdtarExe", "%ArcFlowDir%\\tar.exe");
            Set(doc, "logMax", "100");
            Set(doc, "previewCache", "1");
            Set(doc, "previewCacheMaxMB", "200");
            Set(doc, "previewCacheMaxDays", "30");
            Set(doc, "previewCacheMaxFiles", "200");
            Set(doc, "previewAutoProbe", "1");
            Set(doc, "previewMaxNested", "30");
            Set(doc, "previewMaxProbeCandidates", "60");
            Set(doc, "previewMaxEmbeddedProbes", "12");
            Set(doc, "previewMaxProbeMB", "10240");
            Set(doc, "previewPasswordBudgetSec", "15");
            Set(doc, "previewPageSize", "250");
            Set(doc, "previewMaxTreeCacheNodes", "4000");
            Set(doc, "mojibakeFix", "1");
            Set(doc, "watchEnabled", "0");
            doc.Set("set", "watchDir", "");
            doc.Set("watchDirs", "1", "");
            Set(doc, "watchAuto", "0");
            Set(doc, "watchNotifyEnabled", "1");
            Set(doc, "watchNotifyStartup", "1");
            Set(doc, "watchNotifyExtractStart", "1");
            Set(doc, "watchNotifyExtractDone", "1");
            Set(doc, "watchShowChain", "0");
            Set(doc, "watchInProgressMark", "1");
            Set(doc, "watchSilent", "1");
            Set(doc, "watchRecursive", "1");
            Set(doc, "watchInterval", "15");
            Set(doc, "watchStable", "15");
            Set(doc, "compressFormat", "zip");
            Set(doc, "compressLevel", "5");
            Set(doc, "compressMethod", "lzma2");
            Set(doc, "compressPassword", "");
            Set(doc, "compressHeader", "1");
            Set(doc, "compressVolume", "");
            Set(doc, "compressSolid", "0");
            Set(doc, "compressThreads", "0");
            Set(doc, "compressDeleteSource", "0");
            doc.Set("set", "addDir2Pass", "0");
            doc.Set("menu", "openZipName", "用7-Zip打开");
            doc.Set("menu", "unZipName", "智能解压");
            doc.Set("menu", "unZipToName", "解压到…");
            doc.Set("menu", "unZipHereName", "解压到当前位置");
            doc.Set("menu", "checkZipName", "检查压缩包");
            doc.Set("menu", "unZipCPName", "手动指定代码页解压");
            doc.Set("menu", "panelName", "打开ArcFlow控制面板");
            doc.Set("menu", "addZipName", "压缩");
            WriteList(doc, "ext", new[] { "zip", "rar", "7z", "001", "cab", "bz2", "gz", "gzip", "tar" });
            WriteList(doc, "extExp", new[] { "^\\d+$", "zi", "7", "z" });
            WriteList(doc, "extForOpen", new[] { "iso", "apk", "wim", "exe" });
            doc.Set("renameExt", "1", "");
            doc.Set("renameName", "1", "");
            doc.Set("renameExp", "1", "");
            doc.Set("excludeExt", "1", "");
            doc.Set("deleteExp", "1", "");
            doc.Set("7z", "openAdd", ".zip\" -tzip -mx=0 -aou -ad");
            doc.Set("7z", "add", ".zip\"");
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

