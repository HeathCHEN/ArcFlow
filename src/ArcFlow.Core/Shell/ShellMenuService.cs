using System;
using System.Collections.Generic;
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
            new ShellMenuItem("unZipName", "UnZip", "x", "智能解压", "x --notify=off --open-folder=off"),
            new ShellMenuItem("addZipName", "AddZip", "a", "创建压缩包", "a --format=zip", true),
            new ShellMenuItem("unZipCPName", "UnZipCP", "xc", "手动指定代码页解压", "xc --notify=off --open-folder=off"),
            new ShellMenuItem("panelName", "Panel", "", "打开ArcFlow控制面板", "--standalone", true, true),
            new ShellMenuItem("previewName", "Preview", "preview", "解压前预览", "--preview", false, true),
            new ShellMenuItem("checkZipName", "CheckZip", "t", "检查压缩包", "t --notify=off"),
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
            return PathUtil.QuoteArg(item.Executable(appDir)) + " " + item.Arguments
                + (item.Command == "" ? "" : " \"%1\"");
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

        private static void CleanLegacySmartZipMenus(string classesRoot)
        {
            var roots = new List<string> {
                classesRoot + "\\*\\shell\\" + LegacyRootName,
                classesRoot + "\\Directory\\shell\\" + LegacyRootName
            };
            foreach (var path in LegacySmartZipFlatPaths) roots.Add(classesRoot + "\\" + path);
            foreach (var path in roots)
            {
                try
                {
                    if (IsOwnedLegacySmartZipKey(path)) Registry.CurrentUser.DeleteSubKeyTree(path, false);
                }
                catch { }
            }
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
                if (!string.IsNullOrEmpty(icon)) SetValue(item, "Icon", icon);
                using (var command = item.CreateSubKey("command"))
                    SetValue(command, "", CommandFor(index, appDir));
            }
        }

        /// <summary>写入 ArcFlow 文件/目录右键子菜单；返回摘要信息。</summary>
        public static string RegisterContext(string appDir, string[] labels, bool[] selected, string classesRoot = "Software\\Classes")
        {
            var fileRootPath = classesRoot + "\\*\\shell\\" + RootName;
            var folderRootPath = classesRoot + "\\Directory\\shell\\" + RootName;
            var any = false;
            for (var i = 0; i < selected.Length && i < Keys.Length; i++) any |= selected[i];
            Registry.CurrentUser.DeleteSubKeyTree(fileRootPath, false);
            Registry.CurrentUser.DeleteSubKeyTree(folderRootPath, false);
            if (!any) return "已删除 ArcFlow 静态右键子菜单。";
            var icon = "";
            try
            {
                // 图标：优先使用配置中的图标路径（由调用方忽略；这里使用程序图标）。
                var candidate = Path.Combine(appDir ?? "", "ArcFlow.Settings.exe");
                if (File.Exists(candidate)) icon = candidate;
            }
            catch { }
            using (var fileRoot = Registry.CurrentUser.CreateSubKey(fileRootPath))
            {
                WriteMenuRoot(fileRoot, icon);
                for (var i = 0; i < selected.Length && i < Keys.Length; i++)
                    if (selected[i]) WriteMenuItem(fileRoot, i, labels != null && i < labels.Length ? labels[i] : DefaultLabels[i], icon, appDir);
            }
            using (var folderRoot = Registry.CurrentUser.CreateSubKey(folderRootPath))
            {
                WriteMenuRoot(folderRoot, icon);
                for (var i = 0; i < Items.Count && i < selected.Length; i++)
                    if (Items[i].ForFolders && selected[i]) WriteMenuItem(folderRoot, i, labels != null && i < labels.Length ? labels[i] : DefaultLabels[i], icon, appDir);
            }
            CleanLegacySmartZipMenus(classesRoot);
            return "已更新 ArcFlow 右键子菜单。";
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
                if (!enabled)
                {
                    if (File.Exists(link)) File.Delete(link);
                    continue;
                }
                var exe = Items[i].Executable(appDir);
                var args = Items[i].Arguments;
                var shell = Activator.CreateInstance(shellType);
                var shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { link });
                var scType = shortcut.GetType();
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
                var path = "Software\\Classes\\CLSID\\" + ClassicMenuClsid;
                if (enable)
                {
                    using (var key = Registry.CurrentUser.CreateSubKey(path + "\\InprocServer32"))
                    {
                        if (key == null) return false;
                        key.SetValue("", "", RegistryValueKind.String);
                    }
                }
                else
                {
                    Registry.CurrentUser.DeleteSubKeyTree(path, false);
                }
                return true;
            }
            catch { return false; }
        }
    }
}
