using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using Microsoft.Win32;

namespace ArcFlow.Core.Shell
{
    /// <summary>Windows 资源管理器右键子菜单注册（ArcFlow 子菜单，兼容旧版 SmartZip 路径不覆盖）。</summary>
    public static class ShellMenuService
    {
        public static readonly string[] Keys =
        {
            "openZipName", "unZipName", "addZipName", "unZipCPName", "panelName",
            "previewName", "checkZipName", "unZipToName", "unZipHereName"
        };
        public static readonly string[] Verbs =
        {
            "OpenZip", "UnZip", "AddZip", "UnZipCP", "Panel", "Preview", "CheckZip", "UnZipTo", "UnZipHere"
        };
        public static readonly string[] Commands = { "o", "x", "a", "xc", "", "preview", "t", "xto", "xhere" };
        public static readonly string[] DefaultLabels =
        {
            "用 7-Zip 打开", "智能解压", "创建压缩包", "手动指定代码页解压", "打开ArcFlow控制面板",
            "解压前预览", "检查压缩包", "解压到…", "解压到当前位置"
        };
        public const string RootName = "ArcFlow";
        public const string ClassicMenuClsid = "{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}";

        public static string NormalizeLabel(string value, int index)
        {
            value = value ?? "";
            value = value.Replace("SmartZip", "ArcFlow");
            return value.Trim() == "" ? DefaultLabels[index] : value;
        }

        private static string CommandFor(int index, string appDir)
        {
            var exe = Path.Combine(appDir ?? "", "ArcFlow.exe");
            var settings = Path.Combine(appDir ?? "", "ArcFlow.Settings.exe");
            switch (index)
            {
                case 0: return "\\\"" + exe + "\\\" o \\\"%1\\\"";
                case 1: return "\\\"" + exe + "\\\" x --notify=off --open-folder=off \\\"%1\\\"";
                case 2: return "powershell.exe -NoProfile -WindowStyle Hidden -Command \\\"& '" + exe.Replace("'", "''")
                    + "' a --format=zip --output=(Split-Path -Parent '%1') '%1'\\\"";
                case 3: return "\\\"" + exe + "\\\" xc --notify=off --open-folder=off \\\"%1\\\"";
                case 4: return "\\\"" + settings + "\\\" --standalone";
                case 5: return "\\\"" + settings + "\\\" --preview \\\"%1\\\"";
                case 6: return "\\\"" + exe + "\\\" t --notify=off \\\"%1\\\"";
                case 7: return "\\\"" + exe + "\\\" xto \\\"%1\\\"";
                case 8: return "\\\"" + exe + "\\\" xhere \\\"%1\\\"";
            }
            return "";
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
            try { Registry.CurrentUser.DeleteSubKeyTree(fileRootPath, false); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(folderRootPath, false); } catch { }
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
                foreach (var i in new[] { 0, 2, 4 })
                    if (i < selected.Length && selected[i]) WriteMenuItem(folderRoot, i, labels != null && i < labels.Length ? labels[i] : DefaultLabels[i], icon, appDir);
            }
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
                if (!name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) name += ".lnk";
                var link = Path.Combine(folder, name);
                var enabled = i < selected.Length && selected[i];
                if (!enabled)
                {
                    try { if (File.Exists(link)) File.Delete(link); } catch { }
                    continue;
                }
                var exe = Path.Combine(appDir ?? "", i == 4 || i == 5 ? "ArcFlow.Settings.exe" : "ArcFlow.exe");
                var args = i == 4 ? "--standalone" : i == 5 ? "--preview" : Commands[i];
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
