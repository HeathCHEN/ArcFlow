using System;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ArcFlow.Core.Watch
{
    /// <summary>开机自启 Run 键的最小存储抽象，测试使用内存实现，不触碰真实 HKCU。</summary>
    public interface IRunKeyStore
    {
        string GetValue(string name);
        bool SetValue(string name, string data);
        bool DeleteValue(string name);
    }

    public sealed class RegistryRunKeyStore : IRunKeyStore
    {
        public const string DefaultRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private readonly string runKeyPath;

        public RegistryRunKeyStore() : this(DefaultRunKeyPath) { }
        public RegistryRunKeyStore(string runKeyPath) { this.runKeyPath = runKeyPath; }

        public string GetValue(string name)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(runKeyPath))
                    return key == null ? null : key.GetValue(name) as string;
            }
            catch { return null; }
        }

        public bool SetValue(string name, string data)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(runKeyPath))
                {
                    if (key == null) return false;
                    key.SetValue(name, data ?? "", RegistryValueKind.String);
                    return true;
                }
            }
            catch { return false; }
        }

        public bool DeleteValue(string name)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(runKeyPath, true))
                {
                    if (key == null) return true;
                    key.DeleteValue(name, false);
                    return true;
                }
            }
            catch { return false; }
        }
    }

    public sealed class WatchAutoStartResult
    {
        public bool Ok;
        public bool Changed;
        public bool Written;
        public bool Removed;
        public bool LegacyRemoved;
        public bool LegacyConflict;
        public bool LegacyDeleteFailed;
        public string Command = "";
        public string LegacyCommand = "";
        public string Error = "";
        public string Message = "";
    }

    /// <summary>
    /// 下载监视开机自启：沿用旧版 SmartZipWatch 语义，但使用 ArcFlow 自己的值名 ArcFlowWatch，
    /// 命令为 "&lt;ArcFlow.exe&gt;" watch。只读写这两个值，不触碰其他 Run 项。
    /// </summary>
    public static class WatchAutoStart
    {
        public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public const string ValueName = "ArcFlowWatch";
        public const string LegacyValueName = "SmartZipWatch";
        public const string WatcherArgument = "watch";
        public const string LegacyWatcherArgument = "--watch";

        public static string ResolveWatcherExe(string appDir)
        {
            var dir = string.IsNullOrWhiteSpace(appDir) ? AppDomain.CurrentDomain.BaseDirectory : appDir;
            dir = Path.GetFullPath(dir);
            return Path.Combine(dir, "ArcFlow.exe");
        }

        public static string BuildCommand(string exePath)
        {
            exePath = (exePath ?? "").Trim();
            if (exePath == "") throw new ArgumentException("缺少 ArcFlow.exe 路径。");
            if (exePath.IndexOf('"') >= 0) throw new ArgumentException("ArcFlow.exe 路径包含无效字符。");
            try { exePath = Path.GetFullPath(exePath); } catch { }
            return "\"" + exePath + "\" " + WatcherArgument;
        }

        public static string BuildCommandForAppDir(string appDir)
        {
            return BuildCommand(ResolveWatcherExe(appDir));
        }

        private static bool TryParseCommand(string value, out string exe, out string args)
        {
            exe = "";
            args = "";
            value = (value ?? "").Trim();
            if (value == "") return false;
            if (value[0] == '"')
            {
                var end = value.IndexOf('"', 1);
                if (end <= 1) return false;
                exe = value.Substring(1, end - 1).Trim();
                args = end + 1 < value.Length ? value.Substring(end + 1).Trim() : "";
            }
            else
            {
                var space = value.IndexOfAny(new[] { ' ', '\t' });
                exe = space > 0 ? value.Substring(0, space) : value;
                args = space > 0 ? value.Substring(space + 1).Trim() : "";
            }
            return exe != "";
        }

        private static bool HasArgumentToken(string args, string token)
        {
            foreach (var part in (args ?? "").Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = part.Trim('"');
                if (string.Equals(trimmed, token, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        public static bool IsArcFlowWatchCommand(string value)
        {
            string exe, args;
            if (!TryParseCommand(value, out exe, out args)) return false;
            var name = "";
            try { name = Path.GetFileName(exe); } catch { }
            if (!string.Equals(name, "ArcFlow.exe", StringComparison.OrdinalIgnoreCase)) return false;
            return HasArgumentToken(args, WatcherArgument) || HasArgumentToken(args, LegacyWatcherArgument);
        }

        /// <summary>只把指向旧版 SmartZip.exe/SmartZip.ahk 的 --watch 命令识别为旧版自启项。</summary>
        public static bool IsLegacySmartZipWatchCommand(string value)
        {
            string exe, args;
            if (!TryParseCommand(value, out exe, out args)) return false;
            if (!HasArgumentToken(args, LegacyWatcherArgument)) return false;
            var name = "";
            try { name = Path.GetFileName(exe); } catch { }
            if (string.Equals(name, "SmartZip.exe", StringComparison.OrdinalIgnoreCase)) return true;
            if (Regex.IsMatch(name ?? "", "^AutoHotkey(?:32|64|U64|U32)?\\.exe$", RegexOptions.IgnoreCase))
            {
                foreach (var part in args.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = part.Trim('"');
                    if (string.Equals(Path.GetFileName(trimmed), "SmartZip.ahk", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        public static string ReadCommand(IRunKeyStore store = null)
        {
            store = store ?? new RegistryRunKeyStore();
            try { return store.GetValue(ValueName) ?? ""; }
            catch { return ""; }
        }

        public static string ReadLegacyCommand(IRunKeyStore store = null)
        {
            store = store ?? new RegistryRunKeyStore();
            try { return store.GetValue(LegacyValueName) ?? ""; }
            catch { return ""; }
        }

        public static bool IsCurrentAutostart(string exePath, IRunKeyStore store = null)
        {
            try
            {
                var expected = BuildCommand(exePath);
                return string.Equals((ReadCommand(store) ?? "").Trim(), expected, StringComparison.Ordinal);
            }
            catch { return false; }
        }

        public static WatchAutoStartResult Sync(bool enabled, string exePath, IRunKeyStore store = null)
        {
            var result = new WatchAutoStartResult();
            store = store ?? new RegistryRunKeyStore();
            try
            {
                if (enabled)
                {
                    var command = BuildCommand(exePath);
                    result.Command = command;
                    var current = (store.GetValue(ValueName) ?? "").Trim();
                    if (!string.Equals(current, command, StringComparison.Ordinal))
                    {
                        if (!store.SetValue(ValueName, command))
                        {
                            result.Error = "无法写入开机自启动项（" + ValueName + "）。";
                            return result;
                        }
                        result.Changed = true;
                        result.Written = true;
                    }
                }
                else
                {
                    var current = store.GetValue(ValueName);
                    if (!string.IsNullOrEmpty(current))
                    {
                        result.Command = current;
                        if (!store.DeleteValue(ValueName))
                        {
                            result.Error = "无法移除开机自启动项（" + ValueName + "）。";
                            return result;
                        }
                        result.Changed = true;
                        result.Removed = true;
                    }
                }

                // 旧版 SmartZipWatch 仅在其命令可确认指向旧版 SmartZip 监视器时清理/迁移；
                // 无法确认归属的值保留并明确回报，绝不改写无关 Run 项。
                var legacy = (store.GetValue(LegacyValueName) ?? "").Trim();
                if (legacy != "")
                {
                    result.LegacyCommand = legacy;
                    if (IsLegacySmartZipWatchCommand(legacy))
                    {
                        if (!store.DeleteValue(LegacyValueName))
                        {
                            result.LegacyDeleteFailed = true;
                            result.Error = (enabled ? "已写入 " + ValueName + "，但" : "已关闭监视，但")
                                + "无法移除旧版 SmartZip 开机自启动项（" + LegacyValueName + "）。";
                            return result;
                        }
                        result.Changed = true;
                        result.LegacyRemoved = true;
                        result.Message = enabled
                            ? "已将旧版 SmartZip 开机自启动项迁移为 ArcFlowWatch。"
                            : "已移除旧版 SmartZip 开机自启动项。";
                    }
                    else
                    {
                        result.LegacyConflict = true;
                        result.Message = "旧版启动项 " + LegacyValueName + " 内容无法确认归属，已保留未改写。";
                    }
                }
                result.Ok = true;
                return result;
            }
            catch (Exception ex)
            {
                result.Error = "开机自启动项操作失败：" + ex.Message;
                return result;
            }
        }
    }
}
