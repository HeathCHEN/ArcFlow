using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using ArcFlow.Core.Util;
using System.IO;
using System.Reflection;
using Microsoft.Win32;

namespace ArcFlow.Core.Shell
{
    public sealed class ShellMenuItem
    {
        public readonly string Key, Verb, Command, Label, Arguments;
        public readonly bool ForFolders, Settings;

        internal ShellMenuItem(string key, string verb, string command, string label, string arguments,
            bool forFolders = false, bool settings = false)
        {
            Key = key;
            Verb = verb;
            Command = command;
            Label = label;
            Arguments = arguments;
            ForFolders = forFolders;
            Settings = settings;
        }

        public string Executable(string appDir)
        {
            return Path.Combine(appDir ?? "", Settings ? "ArcFlow.Settings.exe" : "ArcFlow.exe");
        }
    }

    public static class ShellMenuService
    {
        // Key is the stable configuration ID. Keep legacy wire and registration order.
        public static readonly IList<ShellMenuItem> Items = Array.AsReadOnly(new[] {
            new ShellMenuItem("openZipName", "OpenZip", "o", "用 7-Zip 打开", "o", true),
            new ShellMenuItem("unZipName", "UnZip", "x", "智能解压", "x"),
            new ShellMenuItem("addZipName", "AddZip", "a", "创建压缩包", "a", true),
            new ShellMenuItem("unZipCPName", "UnZipCP", "xc", "手动指定代码页解压", "xc"),
            new ShellMenuItem("panelName", "Panel", "", "打开ArcFlow控制面板", "--standalone", true, true),
            new ShellMenuItem("previewName", "Preview", "preview", "解压前预览", "--preview", false, true),
            new ShellMenuItem("checkZipName", "CheckZip", "t", "检查压缩包", "t"),
            new ShellMenuItem("unZipToName", "UnZipTo", "xto", "解压到…", "xto"),
            new ShellMenuItem("unZipHereName", "UnZipHere", "xhere", "解压到当前位置", "xhere")
        });
        public static readonly string[] Keys = Items.Select(i => i.Key).ToArray();
        public static readonly string[] Verbs = Items.Select(i => i.Verb).ToArray();
        public static readonly string[] Commands = Items.Select(i => i.Command).ToArray();
        public static readonly string[] DefaultLabels = Items.Select(i => i.Label).ToArray();
        public const string RootName = "ArcFlow";
        public const string LegacyRootName = "SmartZip";
        public const string ClassicMenuClsid = "{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}";

        // 旧版 SmartZip 的静态菜单（级联根与历史平铺项）。仅删除能确认属于 SmartZip 的键。
        private static readonly string[] LegacySmartZipFlatPaths = {
            "AllFilesystemObjects\\shell\\OpenZip",
            "*\\shell\\UnZip",
            "AllFilesystemObjects\\shell\\AddZip",
            "*\\shell\\unZipCP",
            "AllFilesystemObjects\\shell\\SmartZipPanel",
            "*\\shell\\SmartZipPreview",
            "*\\shell\\CheckZip",
            "*\\shell\\SmartZipUnZipTo",
            "*\\shell\\SmartZipUnZipHere",
            "AllFilesystemObjects\\shell\\SmartZip",
            "SystemFileAssociations\\.zip\\shell\\SmartZip"
        };
        private static readonly string[] LegacySmartZipExecutables = {
            "SmartZip.exe", "Contextmenu.exe", "SmartZip.Settings.exe"
        };

        public static string NormalizeLabel(string value, int index)
        {
            value = (value ?? "").Replace("SmartZip", "ArcFlow");
            return value.Trim() == "" ? DefaultLabels[index] : value;
        }

        public static string CommandFor(int index, string appDir)
        {
            var item = Items[index];
            return item.Command == "" ? PathUtil.QuoteArg(item.Executable(appDir)) + " " + item.Arguments
                : PathUtil.QuoteArg(Path.Combine(appDir, "ArcFlow.exe")) + " --shell " + item.Command + " \"%1\"";
        }

        /// <summary>判断注册表值中的可执行程序是否来自旧版 SmartZip 产品目录。</summary>
        public static bool IsLegacySmartZipMenuValue(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            var text = value.Trim();
            string exe;
            if (text.StartsWith("\"", StringComparison.Ordinal))
            {
                var end = text.IndexOf('"', 1);
                if (end <= 1) return false;
                exe = text.Substring(1, end - 1);
            }
            else
            {
                var space = text.IndexOf(' ');
                exe = space > 0 ? text.Substring(0, space) : text;
            }
            var comma = exe.LastIndexOf(',');
            if (comma > 0) exe = exe.Substring(0, comma);
            string name, dir;
            try
            {
                name = Path.GetFileName(exe);
                dir = Path.GetDirectoryName(exe);
            }
            catch { return false; }
            if (!LegacySmartZipExecutables.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase))) return false;
            if (string.IsNullOrEmpty(dir)) return false;
            var segments = dir.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            return segments.Any(s => string.Equals(s, "SmartZip", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("SmartZip_", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s, "LegacySmartZip", StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsOwnedLegacySmartZipKey(string keyPath)
        {
            try
            {
                using (var root = Registry.CurrentUser.OpenSubKey(keyPath))
                {
                    if (root == null) return false;
                    if (IsLegacySmartZipMenuValue(root.GetValue("") as string)) return true;
                    if (IsLegacySmartZipMenuValue(root.GetValue("Icon") as string)) return true;
                    using (var command = root.OpenSubKey("command"))
                        if (command != null && IsLegacySmartZipMenuValue(command.GetValue("") as string)) return true;
                    using (var shell = root.OpenSubKey("shell"))
                    {
                        if (shell == null) return false;
                        foreach (var verb in shell.GetSubKeyNames())
                        {
                            using (var verbKey = shell.OpenSubKey(verb))
                            {
                                if (verbKey == null) continue;
                                if (IsLegacySmartZipMenuValue(verbKey.GetValue("") as string)) return true;
                                if (IsLegacySmartZipMenuValue(verbKey.GetValue("Icon") as string)) return true;
                                using (var command = verbKey.OpenSubKey("command"))
                                    if (command != null && IsLegacySmartZipMenuValue(command.GetValue("") as string)) return true;
                            }
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static IEnumerable<string> LegacyMenus(string classesRoot)
        {
            var roots = new List<string> {
                classesRoot + "\\*\\shell\\" + LegacyRootName,
                classesRoot + "\\Directory\\shell\\" + LegacyRootName
            };
            foreach (var path in LegacySmartZipFlatPaths) roots.Add(classesRoot + "\\" + path);
            return roots.Distinct(StringComparer.OrdinalIgnoreCase).Where(IsOwnedLegacySmartZipKey);
        }

        private static bool HasShellPackage()
        {
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            using (var key = hive.OpenSubKey(@"Software\Classes\PackagedCom\Package"))
                if (key != null && key.GetSubKeyNames().Any(name => name.StartsWith("ArcFlow.Shell_", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("SmartZip.Shell_", StringComparison.OrdinalIgnoreCase))) return true;
            return false;
        }

        private static bool OwnedMenu(RegistryKey root, string appDir)
        {
            if ((root.GetValue("MUIVerb") as string) != RootName) return false;
            using (var children = root.OpenSubKey("shell"))
            {
                if (children == null || root.SubKeyCount != 1) return false;
                foreach (var verb in children.GetSubKeyNames())
                {
                    var index = Array.IndexOf(Verbs, verb);
                    if (index < 0) return false;
                    using (var key = children.OpenSubKey(verb + "\\command"))
                    {
                        var command = key == null ? "" : key.GetValue("") as string;
                        if (string.IsNullOrEmpty(command) || !command.StartsWith(
                            PathUtil.QuoteArg(Items[index].Executable(appDir)) + " ", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(command, CommandFor(index, appDir), StringComparison.OrdinalIgnoreCase)) return false;
                    }
                }
                return children.SubKeyCount > 0 || (root.GetValue("ArcFlowOwner") as string) == appDir;
            }
        }

        private static string BackupMenus(string appDir, IEnumerable<string> keys)
        {
            var dir = Path.Combine(appDir, "backup", "menu-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
            var count = 0;
            foreach (var key in keys)
            {
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, (++count) + ".reg");
                var args = "export " + PathUtil.QuoteArg("HKCU\\" + key) + " " + PathUtil.QuoteArg(file);
                using (var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "reg.exe"), args)
                    { UseShellExecute = false, CreateNoWindow = true }))
                {
                    process.WaitForExit();
                    if (process.ExitCode != 0 || !File.Exists(file)) throw new IOException("右键菜单备份失败，未改写：" + key);
                }
            }
            return count == 0 ? "" : " 备份：" + dir;
        }

        private static void SetValue(RegistryKey key, string name, string value)
        {
            if (value == null) key.DeleteValue(name, false);
            else key.SetValue(name, value, RegistryValueKind.String);
        }

        private static void WriteMenuRoot(RegistryKey root, string icon)
        {
            SetValue(root, "MUIVerb", RootName);
            SetValue(root, "SubCommands", "");
            if (!string.IsNullOrEmpty(icon)) SetValue(root, "Icon", icon);
            else SetValue(root, "Icon", null);
        }

        private static void WriteMenuItem(RegistryKey root, int index, string label, string icon, string appDir)
        {
            using (var item = root.CreateSubKey("shell\\" + Verbs[index]))
            {
                SetValue(item, "MUIVerb", label);
                SetValue(item, "", label);
                SetValue(item, "MultiSelectModel", "Player");
                if (!string.IsNullOrEmpty(icon)) SetValue(item, "Icon", icon);
                using (var command = item.CreateSubKey("command"))
                    SetValue(command, "", CommandFor(index, appDir));
            }
        }

        /// <summary>写入 ArcFlow 文件/目录右键子菜单；返回摘要信息。</summary>
        public static string RegisterContext(string appDir, string[] labels, bool[] selected, string classesRoot = "Software\\Classes",
            string configuredIcon = "")
        {
            var fileRootPath = classesRoot + "\\*\\shell\\" + RootName;
            var folderRootPath = classesRoot + "\\Directory\\shell\\" + RootName;
            var any = false;
            for (var i = 0; i < selected.Length && i < Keys.Length; i++) any |= selected[i];
            var replace = new List<string>();
            foreach (var path in new[] { fileRootPath, folderRootPath })
            using (var root = Registry.CurrentUser.OpenSubKey(path))
            {
                if (root == null) continue;
                if (!OwnedMenu(root, appDir)) throw new InvalidOperationException("右键菜单归属不明或属于其他安装，已保留：" + path);
                replace.Add(path);
            }
            var legacy = any ? LegacyMenus(classesRoot).ToList() : new List<string>();
            var backup = BackupMenus(appDir, replace.Concat(legacy));
            foreach (var path in replace) Registry.CurrentUser.DeleteSubKeyTree(path, false);
            if (!any) return "已删除 ArcFlow 静态右键子菜单。" + backup;
            var icon = File.Exists(configuredIcon) ? configuredIcon : Path.Combine(appDir, "ArcFlow.Settings.exe");
            if (!File.Exists(icon)) icon = "";
            using (var fileRoot = Registry.CurrentUser.CreateSubKey(fileRootPath))
            {
                WriteMenuRoot(fileRoot, icon);
                SetValue(fileRoot, "ArcFlowOwner", appDir);
                if (HasShellPackage()) SetValue(fileRoot, "LegacyDisable", "");
                for (var i = 0; i < selected.Length && i < Keys.Length; i++)
                    if (selected[i]) WriteMenuItem(fileRoot, i, labels != null && i < labels.Length ? labels[i] : DefaultLabels[i], icon, appDir);
            }
            if (Items.Where((item, i) => i < selected.Length && selected[i]).Any(item => item.ForFolders))
            using (var folderRoot = Registry.CurrentUser.CreateSubKey(folderRootPath))
            {
                WriteMenuRoot(folderRoot, icon);
                SetValue(folderRoot, "ArcFlowOwner", appDir);
                for (var i = 0; i < Items.Count && i < selected.Length; i++)
                    if (Items[i].ForFolders && selected[i]) WriteMenuItem(folderRoot, i, labels != null && i < labels.Length ? labels[i] : DefaultLabels[i], icon, appDir);
            }
            foreach (var path in legacy) Registry.CurrentUser.DeleteSubKeyTree(path, false);
            return "已更新 ArcFlow 右键子菜单。" + backup;
        }

        public static bool[] ReadContextState(string classesRoot = "Software\\Classes")
        {
            var result = new bool[Keys.Length];
            var fileRoot = classesRoot + "\\*\\shell\\" + RootName + "\\shell\\";
            for (var i = 0; i < Verbs.Length; i++)
            {
                try
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(fileRoot + Verbs[i] + "\\command"))
                    {
                        var value = key != null ? key.GetValue("") as string : null;
                        result[i] = !string.IsNullOrEmpty(value);
                    }
                }
                catch { result[i] = false; }
            }
            return result;
        }

        public static string SendToFolder()
        {
            var path = Environment.GetFolderPath(Environment.SpecialFolder.SendTo);
            if (!string.IsNullOrEmpty(path)) return path;
            return "";
        }

        public static bool[] ReadSendToState(string[] labels)
        {
            var result = new bool[Keys.Length];
            var folder = SendToFolder();
            if (string.IsNullOrEmpty(folder)) return result;
            for (var i = 0; i < Keys.Length; i++)
            {
                var label = labels != null && i < labels.Length ? labels[i] : DefaultLabels[i];
                var name = (label ?? "").Trim();
                if (name == "") name = DefaultLabels[i];
                if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name == "." || name == "..") continue;
                if (!name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) name += ".lnk";
                result[i] = File.Exists(Path.Combine(folder, name));
            }
            return result;
        }

        public static void RegisterSendTo(string appDir, string[] labels, bool[] selected)
        {
            var folder = SendToFolder();
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                throw new InvalidOperationException("找不到发送到文件夹。");
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) throw new InvalidOperationException("无法创建快捷方式。");
            for (var i = 0; i < Keys.Length; i++)
            {
                var label = labels != null && i < labels.Length ? labels[i] : DefaultLabels[i];
                var name = (label ?? "").Trim();
                if (name == "") name = DefaultLabels[i];
                if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name == "." || name == "..")
                    throw new ArgumentException("发送到菜单名称不能包含路径或无效字符。");
                if (!name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) name += ".lnk";
                var link = Path.Combine(folder, name);
                var enabled = i < selected.Length && selected[i];
                if (!enabled && !File.Exists(link)) continue;
                var exe = Items[i].Executable(appDir);
                var args = Items[i].Arguments;
                var shell = Activator.CreateInstance(shellType);
                var shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { link });
                var scType = shortcut.GetType();
                if (File.Exists(link))
                {
                    var target = scType.InvokeMember("TargetPath", BindingFlags.GetProperty, null, shortcut, null) as string;
                    var ours = string.Equals(target, exe, StringComparison.OrdinalIgnoreCase);
                    // 旧版 SmartZip 的发送到快捷方式可在重新应用时迁移/清理；其他程序同名项一律保留。
                    var legacySmartZip = !ours && IsLegacySmartZipMenuValue(target);
                    if (!ours && !legacySmartZip)
                    {
                        if (!enabled) continue;
                        throw new IOException("发送到快捷方式属于其他程序，已保留：" + link);
                    }
                    if (!enabled) { File.Delete(link); continue; }
                }
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { exe });
                scType.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { args ?? "" });
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
            }
        }

        public static bool ClassicMenuActive()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey("Software\\Classes\\CLSID\\" + ClassicMenuClsid + "\\InprocServer32"))
                    return key != null;
            }
            catch { return false; }
        }

        public static bool SetClassicMenu(bool enable)
        {
            try
            {
                var ids = new[] { ClassicMenuClsid, "{51668040-5e31-4023-bbe3-149163bd80f1}" };
                // 先完整核对归属再写入，避免只改了第一个 CLSID 后因第二个被第三方占用而留下半套状态。
                foreach (var clsid in ids)
                {
                    var path = "Software\\Classes\\CLSID\\" + clsid + "\\InprocServer32";
                    using (var existing = Registry.CurrentUser.OpenSubKey(path))
                    {
                        if (existing != null && ((existing.GetValue("") as string) != ""
                            || existing.SubKeyCount != 0 || existing.ValueCount != 1)) return false;
                        if (existing == null && !enable) continue;
                    }
                }
                foreach (var clsid in ids)
                {
                    var path = "Software\\Classes\\CLSID\\" + clsid + "\\InprocServer32";
                    if (enable)
                    {
                        using (var key = Registry.CurrentUser.CreateSubKey(path))
                            key.SetValue("", "", RegistryValueKind.String);
                    }
                    else
                    {
                        Registry.CurrentUser.DeleteSubKey(path, false);
                        // 仅清理本次移除后完全变空的 CLSID 父键；第三方留在父键下的值/子键一律保留。
                        var parentPath = "Software\\Classes\\CLSID\\" + clsid;
                        using (var parent = Registry.CurrentUser.OpenSubKey(parentPath))
                            if (parent != null && parent.SubKeyCount == 0 && parent.ValueCount == 0)
                                Registry.CurrentUser.DeleteSubKey(parentPath, false);
                    }
                }
                return true;
            }
            catch { return false; }
        }
    }
}
