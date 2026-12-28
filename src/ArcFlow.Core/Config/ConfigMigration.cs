using System;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ArcFlow.Core.Config
{
    /// <summary>
    /// 旧 SmartZip 配置兼容迁移：
    /// - 程序目录下只有 SmartZip.ini 时继续直接读取旧路径（由 PathUtil.ConfigPath 回退）；
    /// - ArcFlow.ini 仍是打包默认模板/首次运行生成的默认配置时，自动用 SmartZip.ini 迁移覆盖；
    /// - 没有本地 SmartZip.ini 时，尝试从旧 SmartZip 右键菜单注册表条目找到原安装目录的 SmartZip.ini。
    /// 旧 SmartZip.ini 本身不被修改。
    /// </summary>
    public static class ConfigMigration
    {
        private static readonly string[] SmartZipMenuRoots =
        {
            @"Software\Classes\*\shell\SmartZip",
            @"Software\Classes\Directory\shell\SmartZip"
        };

        public static void EnsureMigrated(string appDir)
        {
            try
            {
                if (string.IsNullOrEmpty(appDir)) return;
                var dir = Path.GetFullPath(appDir);
                var primary = Path.Combine(dir, "ArcFlow.ini");
                var localLegacy = Path.Combine(dir, "SmartZip.ini");
                if (File.Exists(primary))
                {
                    if (!IsPristineDefault(primary, dir)) return;
                    var legacy = File.Exists(localLegacy) ? localLegacy : DiscoverRegistryLegacy();
                    if (string.IsNullOrEmpty(legacy) || !File.Exists(legacy)) return;
                    if (SamePath(legacy, primary)) return;
                    ConfigFileLock.WithLock(primary, () =>
                    {
                        if (IsPristineDefault(primary, dir))
                            ImportLegacy(legacy, primary);
                    });
                }
                else
                {
                    // 同目录存在 SmartZip.ini 时保持 PathUtil.ConfigPath 的旧路径回退行为，不另建副本。
                    if (File.Exists(localLegacy)) return;
                    var legacy = DiscoverRegistryLegacy();
                    if (string.IsNullOrEmpty(legacy) || !File.Exists(legacy)) return;
                    ConfigFileLock.WithLock(primary, () =>
                    {
                        if (!File.Exists(primary) && !File.Exists(localLegacy))
                            ImportLegacy(legacy, primary);
                    });
                }
            }
            catch
            {
            }
        }

        public static bool IsPristineDefault(string primaryPath, string appDir)
        {
            try
            {
                var current = IniDocument.Load(primaryPath);
                var currentValues = current.AllValues();
                if (currentValues.Count == 0) return true;
                var fresh = ConfigBootstrapper.CreateDefaultDocument(primaryPath, new ConfigOptions(appDir, true, 174));
                var freshValues = fresh.AllValues();
                foreach (var pair in currentValues)
                {
                    if (pair.Key.Equals("temp.version", StringComparison.OrdinalIgnoreCase)) continue;
                    // 打包模板里的 icon= 空值等同于默认；首次运行后仅改过外观/语言/简洁模式也仍视为未配置，可迁移旧配置。
                    if (pair.Key.Equals("set.icon", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(pair.Value)) continue;
                    if (pair.Key.Equals("set.appearance", StringComparison.OrdinalIgnoreCase)
                        || pair.Key.Equals("set.language", StringComparison.OrdinalIgnoreCase)
                        || pair.Key.Equals("set.compactSettings", StringComparison.OrdinalIgnoreCase)) continue;
                    string expected;
                    if (!freshValues.TryGetValue(pair.Key, out expected)) return false;
                    if (!string.Equals(pair.Value ?? "", expected ?? "", StringComparison.OrdinalIgnoreCase)) return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void ImportLegacy(string legacyPath, string primaryPath)
        {
            var legacy = IniDocument.Load(legacyPath);
            if (!legacy.Has("set", "zipDir") && !legacy.Has("set", "nesting")) return;
            var text = legacy.ToText();
            text = Regex.Replace(text, "%SmartZipDir%", "%ArcFlowDir%", RegexOptions.IgnoreCase);
            text = text.Replace("SmartZip.log", "ArcFlow.log")
                .Replace("SmartZip.ini", "ArcFlow.ini")
                .Replace("SmartZip.exe", "ArcFlow.exe")
                .Replace("SmartZip-Agent.md", "ArcFlow-Agent.md");
            IniDocument.FromText(primaryPath, text).Save();
        }

        private static bool SamePath(string left, string right)
        {
            try
            {
                return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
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
