using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ArcFlow.Core.Util;
using Microsoft.Win32;

namespace ArcFlow.Core.Watch
{
    public sealed class WatchOwnerInfo
    {
        public int Pid;
        public string Version = "";
        public int Build;
        public string Exe = "";
        public string Started = "";
        public bool Legacy;
    }

    /// <summary>SmartZip 4.16 WatchState.ahk 的监视进程所有权/版本仲裁部分迁移。</summary>
    public static class WatchOwnership
    {
        public const string MutexName = "Local\\ArcFlow.Watch";
        public const string ArbiterMutexName = "Local\\ArcFlow.Watch.Arbiter";
        public const string OwnerRegKey = @"Software\ArcFlowWatchOwner";
        public const string LegacyOwnerRegKey = @"Software\SmartZipWatchOwner";

        public static List<int> VersionParts(string text)
        {
            var parts = new List<int>();
            foreach (var segment in (text ?? "").Trim().Split('.'))
            {
                var m = Regex.Match(segment, "^\\d+");
                int v = 0;
                if (m.Success) int.TryParse(m.Value, out v);
                parts.Add(v);
            }
            while (parts.Count < 4) parts.Add(0);
            return parts;
        }

        public static int CompareVersion(string aVersion, int aBuild, string bVersion, int bBuild)
        {
            var a = VersionParts(aVersion);
            var b = VersionParts(bVersion);
            var count = Math.Max(a.Count, b.Count);
            for (var i = 0; i < count; i++)
            {
                var av = i < a.Count ? a[i] : 0;
                var bv = i < b.Count ? b[i] : 0;
                if (av > bv) return 1;
                if (av < bv) return -1;
            }
            if (aBuild > 0 && bBuild > 0)
            {
                if (aBuild > bBuild) return 1;
                if (aBuild < bBuild) return -1;
            }
            return 0;
        }

        public static string OwnerText(WatchOwnerInfo info)
        {
            if (info == null) return "未知";
            var version = !string.IsNullOrEmpty(info.Version) ? info.Version : "未知版本";
            if (info.Build > 0) version += " (build " + info.Build + ")";
            if (info.Pid != 0) version += " PID " + info.Pid;
            return version;
        }

        public static bool IsWatcherProcess(int pid)
        {
            if (pid <= 0) return false;
            try
            {
                var p = Process.GetProcessById(pid);
                var name = (p.ProcessName ?? "").ToLowerInvariant() + ".exe";
                return name == "smartzip.exe" || name == "autohotkey64.exe" || name == "autohotkey32.exe"
                    || name == "arcflow.exe" || name == "arcflow.settings.exe" || name == "arcflow.tests.exe";
            }
            catch { return false; }
        }

        public static WatchOwnerInfo ReadOwner()
        {
            try
            {
                string text = null;
                foreach (var regKey in new[] { OwnerRegKey, LegacyOwnerRegKey })
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(regKey))
                    {
                        if (key != null) text = key.GetValue("Owner") as string;
                    }
                    if (!string.IsNullOrEmpty(text)) break;
                }
                {
                    if (string.IsNullOrEmpty(text)) return null;
                    var fields = text.Split('|');
                    if (fields.Length < 5) return null;
                    var info = new WatchOwnerInfo
                    {
                        Version = fields[0], Exe = fields[3], Started = fields[4], Legacy = false
                    };
                    int.TryParse(fields[1], out info.Build);
                    int.TryParse(fields[2], out info.Pid);
                    if (info.Pid <= 0 || !IsWatcherProcess(info.Pid)) return null;
                    if (!string.IsNullOrEmpty(info.Exe) && Regex.IsMatch(info.Exe.ToLowerInvariant(), "\\.exe$"))
                    {
                        string actual = "";
                        try { actual = Process.GetProcessById(info.Pid).MainModule.FileName; } catch { }
                        if (actual != "" && !string.Equals(actual, info.Exe, StringComparison.OrdinalIgnoreCase))
                            return null;
                    }
                    return info;
                }
            }
            catch { return null; }
        }

        public static bool WriteOwner(string version, int build)
        {
            try
            {
                var pid = Process.GetCurrentProcess().Id;
                var exe = "";
                try { exe = Process.GetCurrentProcess().MainModule.FileName; } catch { }
                if (string.IsNullOrEmpty(exe)) exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                var text = (version ?? "") + "|" + build + "|" + pid + "|" + exe + "|" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                using (var key = Registry.CurrentUser.CreateSubKey(OwnerRegKey))
                {
                    if (key == null) return false;
                    key.SetValue("Owner", text, RegistryValueKind.String);
                }
                return true;
            }
            catch { return false; }
        }

        public static void ClearOwner(int expectedPid = 0)
        {
            try
            {
                if (expectedPid != 0)
                {
                    var info = ReadOwner();
                    if (info != null && info.Pid != expectedPid) return;
                }
                foreach (var regKey in new[] { OwnerRegKey, LegacyOwnerRegKey })
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(regKey, true))
                    {
                        if (key != null) key.DeleteValue("Owner", false);
                    }
                }
            }
            catch { }
        }

        public static string GlobalDataDir()
        {
            var dir = "";
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders"))
                {
                    if (key != null) dir = key.GetValue("Local AppData") as string ?? "";
                }
            }
            catch { }
            if (string.IsNullOrEmpty(dir))
                dir = Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE") ?? "", "AppData", "Local");
            return PathUtil.DataDir(dir.TrimEnd('\\', '/'));
        }

        public static WatchOwnerInfo LegacyOwner(string globalDataDir = null)
        {
            if (string.IsNullOrEmpty(globalDataDir)) globalDataDir = GlobalDataDir();
            var path = Path.Combine(globalDataDir, "watch.pid");
            if (!File.Exists(path)) return null;
            int pid = 0;
            try { int.TryParse(File.ReadAllText(path).Trim(), out pid); } catch { }
            if (pid <= 0 || !IsWatcherProcess(pid)) return null;
            var exe = "";
            try { exe = Process.GetProcessById(pid).MainModule.FileName; } catch { }
            var version = "";
            if (!string.IsNullOrEmpty(exe))
            {
                try
                {
                    var vi = FileVersionInfo.GetVersionInfo(exe);
                    version = vi.ProductVersion ?? vi.FileVersion ?? "";
                }
                catch { }
            }
            return new WatchOwnerInfo { Pid = pid, Version = version, Build = 0, Exe = exe, Started = "", Legacy = true };
        }

        public static WatchOwnerInfo CurrentOwner(string globalDataDir = null)
        {
            var info = ReadOwner();
            if (info != null) return info;
            if (!string.IsNullOrEmpty(globalDataDir) && File.Exists(Path.Combine(globalDataDir, "watch.pid")))
                return LegacyOwner(globalDataDir);
            return LegacyOwner(globalDataDir);
        }

        public static void ClearGlobalPid(string globalDataDir, int expectedPid = 0)
        {
            if (string.IsNullOrEmpty(globalDataDir)) return;
            var path = Path.Combine(globalDataDir, "watch.pid");
            if (!File.Exists(path)) return;
            try
            {
                int pid = 0;
                int.TryParse(File.ReadAllText(path).Trim(), out pid);
                if (expectedPid == 0 || pid == expectedPid) File.Delete(path);
            }
            catch { }
        }

        public static bool StopOwnerProcess(WatchOwnerInfo owner)
        {
            if (owner == null || owner.Pid <= 0) return true;
            if (!IsWatcherProcess(owner.Pid)) return true;
            try
            {
                var p = Process.GetProcessById(owner.Pid);
                try { if (p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow(); } catch { }
                if (p.WaitForExit(3000)) return true;
                if (owner.Legacy) return false;
                try { p.Kill(); } catch { }
                return p.WaitForExit(3000);
            }
            catch { return true; }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowW(string lpClassName, string lpWindowName);

        [DllImport("user32.dll")]
        private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        /// <summary>停止仍在运行的旧 SmartZip 下载监视进程（先 WM_CLOSE 隐藏窗口，再兜底结束其 pid 和通知宿主）。</summary>
        public static void StopLegacyWatcher()
        {
            var dataDir = "";
            WatchOwnerInfo legacy = null;
            try
            {
                dataDir = GlobalDataDir();
                legacy = LegacyOwner(dataDir);
                if (legacy != null && !string.IsNullOrEmpty(legacy.Exe)
                    && string.Equals(Path.GetFileName(legacy.Exe), "ArcFlow.exe", StringComparison.OrdinalIgnoreCase))
                    legacy = null;
            }
            catch { legacy = null; }
            try
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var hwnd = FindWindowW(null, "SmartZip 目录监视");
                    if (hwnd == IntPtr.Zero) break;
                    PostMessageW(hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero);
                    System.Threading.Thread.Sleep(400);
                }
            }
            catch { }
            try
            {
                if (legacy != null && legacy.Pid > 0)
                {
                    try
                    {
                        var p = Process.GetProcessById(legacy.Pid);
                        if (!p.HasExited)
                        {
                            if (!p.WaitForExit(1500))
                            {
                                try { p.Kill(); p.WaitForExit(1500); } catch { }
                            }
                        }
                    }
                    catch { }
                    if (!string.IsNullOrEmpty(dataDir)) ClearGlobalPid(dataDir, legacy.Pid);
                }
            }
            catch { }
            try
            {
                // 旧 SmartZip 的 --watch-notify 隐藏通知宿主是独立进程，旧 watcher 退出时不会带走它；
                // 它注册的托盘图标没有右键菜单，长期残留会让人误以为新监视器没响应。只清理没有可见窗口的旧 SmartZip.exe。
                foreach (var p in Process.GetProcessesByName("SmartZip"))
                {
                    try
                    {
                        if (p.MainWindowHandle != IntPtr.Zero) continue;
                        var exe = "";
                        try { exe = p.MainModule.FileName; } catch { }
                        if (!string.IsNullOrEmpty(exe) && string.Equals(Path.GetFileName(exe), "SmartZip.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            try { p.Kill(); p.WaitForExit(1500); } catch { }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }
    }
}
