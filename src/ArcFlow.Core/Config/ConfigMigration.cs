using System;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ArcFlow.Core.Config
{
    /// <summary>只从旧文件读取，迁移结果和完成标记在新路径一次提交。</summary>
    public static class ConfigMigration
    {
        private static readonly string[] SmartZipMenuRoots =
        {
            @"Software\Classes\*\shell\SmartZip",
            @"Software\Classes\Directory\shell\SmartZip"
        };

        private const string Marker = "arcFlowLegacyMigration";

        internal static bool IsPrimary(string path)
        {
            return string.Equals(Path.GetFileName(path), "ArcFlow.ini", StringComparison.OrdinalIgnoreCase);
        }

        internal static string WritablePath(string path)
        {
            var full = Path.GetFullPath(path);
            if (string.Equals(Path.GetFileName(full), "SmartZip.ini", StringComparison.OrdinalIgnoreCase))
            {
                // The destination must be identical on the first and every subsequent open.
                return Path.Combine(Path.GetDirectoryName(full), "ArcFlow.ini");
            }
            return full;
        }

        public static void EnsureMigrated(string appDir)
        {
            EnsureMigrated(appDir, true);
        }

        public static void EnsureMigrated(string appDir, bool discoverLegacy)
        {
            if (string.IsNullOrEmpty(appDir)) return;
            var primary = Path.Combine(Path.GetFullPath(appDir), "ArcFlow.ini");
            ConfigFileLock.WithLock(primary, () =>
            {
                var imported = ReadLegacy(primary, IniDocument.Load(primary), discoverLegacy);
                if (imported == null) return;
                MarkComplete(imported);
                imported.Save();
            });
        }

        internal static void MarkComplete(IniDocument doc)
        {
            if (doc.Get("temp", Marker) != "1") doc.Set("temp", Marker, "1");
        }

        internal static IniDocument ReadLegacy(string primary, IniDocument current, bool discoverLegacy)
        {
            var dir = Path.GetDirectoryName(primary);
            if (current.Get("temp", Marker) == "1" || !IsPristine(current, dir)) return null;
            var source = Path.Combine(dir, "SmartZip.ini");
            if (!File.Exists(source))
            {
                if (!discoverLegacy) return null;
                source = DiscoverRegistryLegacy();
                if (string.IsNullOrEmpty(source)) return null;
            }
            var imported = IniDocument.FromText(primary, IniDocument.Load(source).ToText());
            if (imported.AllValues().Count == 0)
                throw new InvalidDataException("旧配置中没有可迁移的配置项。");
            NormalizePaths(imported);
            return imported;
        }

        public static bool IsPristineDefault(string primaryPath, string appDir)
        {
            return IsPristine(IniDocument.Load(primaryPath), appDir);
        }

        private static bool IsPristine(IniDocument current, string appDir)
        {
            var values = current.AllValues();
            if (values.Count == 0) return string.IsNullOrWhiteSpace(current.ToText());
            var fresh = ConfigBootstrapper.CreateDefaultDocument("", new ConfigOptions(appDir, true, ProductInfo.ConfigRevision));
            var defaults = fresh.AllValues();
            foreach (var pair in values)
            {
                if (pair.Key.Equals("temp.version", StringComparison.OrdinalIgnoreCase)) continue;
                if (pair.Key.Equals("set.icon", StringComparison.OrdinalIgnoreCase) && pair.Value == "") continue;
                string expected;
                if (!defaults.TryGetValue(pair.Key, out expected)
                    || !string.Equals(pair.Value, expected, StringComparison.Ordinal)) return false;
            }
            return true;
        }

        internal static void NormalizePaths(IniDocument doc)
        {
            foreach (var key in new[] { "zipDir", "icon", "targetDir", "copyToDir", "winrarDir",
                "bsdtarExe", "mojibakeExe", "vaultPath", "passDictFile", "watchDir" })
                NormalizePath(doc, "set", key);
            foreach (var section in new[] { "watchDirs", "passFiles" })
                for (var i = 1; doc.Has(section, i.ToString()); i++)
                    NormalizePath(doc, section, i.ToString());
        }

        private static void NormalizePath(IniDocument doc, string section, string key)
        {
            var value = doc.Get(section, key);
            if (value == "") return;
            var normalized = Regex.Replace(value, "%SmartZipDir%", "%ArcFlowDir%", RegexOptions.IgnoreCase);
            if (section == "set" && key == "icon")
                normalized = Regex.Replace(normalized, @"(?<![^\\/])SmartZip\.exe(?=""?(?:,\s*-?\d+)?$)",
                    "ArcFlow.exe", RegexOptions.IgnoreCase);
            if (normalized != value) doc.Set(section, key, normalized);
        }

        private static string DiscoverRegistryLegacy()
        {
            var testFlag = Environment.GetEnvironmentVariable("ARCFLOW_DISABLE_LEGACY_DISCOVERY");
            if (testFlag == "1" || string.Equals(testFlag, "true", StringComparison.OrdinalIgnoreCase)) return "";
            foreach (var root in SmartZipMenuRoots)
            {
                try
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(root))
                    {
                        if (key == null) continue;
                        var path = ConfigFromExecutable(key.GetValue("Icon") as string);
                        if (path != "") return path;
                        using (var shell = key.OpenSubKey("shell"))
                        {
                            if (shell == null) continue;
                            foreach (var name in shell.GetSubKeyNames())
                            {
                                using (var command = shell.OpenSubKey(name + "\\command"))
                                {
                                    var line = command != null ? command.GetValue("") as string : null;
                                    path = ConfigFromExecutable(line);
                                    if (path != "") return path;
                                }
                                using (var sub = shell.OpenSubKey(name))
                                {
                                    var icon = sub != null ? sub.GetValue("Icon") as string : null;
                                    path = ConfigFromExecutable(icon);
                                    if (path != "") return path;
                                }
                            }
                        }
                    }
                }
                catch
                {
                }
            }
            return "";
        }

        private static string ConfigFromExecutable(string command)
        {
            if (string.IsNullOrEmpty(command)) return "";
            var text = command.Trim();
            string exe;
            if (text.StartsWith("\"", StringComparison.Ordinal))
            {
                var end = text.IndexOf('"', 1);
                if (end <= 1) return "";
                exe = text.Substring(1, end - 1);
            }
            else
            {
                var space = text.IndexOf(' ');
                exe = space > 0 ? text.Substring(0, space) : text;
            }
            try
            {
                var dir = Path.GetDirectoryName(exe.Trim());
                if (string.IsNullOrEmpty(dir)) return "";
                var ini = Path.Combine(dir, "SmartZip.ini");
                return File.Exists(ini) ? ini : "";
            }
            catch
            {
                return "";
            }
        }
    }
}
