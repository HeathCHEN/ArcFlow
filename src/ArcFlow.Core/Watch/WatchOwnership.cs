using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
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
        public string Instance = "";
        public long StartTicks;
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
                using (var p = Process.GetProcessById(pid))
                {
                    // 旧 PID 文件仅用于展示，不能授予任何控制权限。
                    var name = (p.ProcessName ?? "").ToLowerInvariant();
                    return !p.HasExited && (name == "arcflow" || name == "arcflow.tests" || name == "arcflow.settings" ||
                        name == "smartzip" || name == "autohotkey64" || name == "autohotkey32");
                }
            }
            catch { return false; }
        }

        private static string ReadRecord(string path)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(path))
                return key == null ? null : key.GetValue("Owner") as string;
        }

        public static WatchOwnerInfo ReadOwner()
        {
            try
            {
                var text = ReadRecord(OwnerRegKey);
                var legacy = string.IsNullOrEmpty(text);
                if (legacy) text = ReadRecord(LegacyOwnerRegKey);
                var parts = (text ?? "").Split('|');
                if (parts.Length < 5) return null;
                var info = new WatchOwnerInfo { Version = parts[0], Exe = parts[3], Started = parts[4], Legacy = true };
                int.TryParse(parts[1], out info.Build);
                if (!int.TryParse(parts[2], out info.Pid) || info.Pid <= 0 || info.Exe == "") return null;
                using (var process = Process.GetProcessById(info.Pid))
                {
                    if (!string.Equals(process.MainModule.FileName, info.Exe, StringComparison.OrdinalIgnoreCase))
                        return null;
                    if (!legacy && parts.Length == 7)
                    {
                        Guid id;
                        if (!Guid.TryParseExact(parts[5], "N", out id) ||
                            !long.TryParse(parts[6], out info.StartTicks) ||
                            process.StartTime.ToUniversalTime().Ticks != info.StartTicks) return null;
                        info.Instance = id.ToString("N");
                        using (var live = EventWaitHandle.OpenExisting(Channel(info, "Live")))
                            if (!live.WaitOne(0)) return null;
                        info.Legacy = false;
                    }
                }
                return info;
            }
            catch { return null; }
        }

        internal static string Channel(WatchOwnerInfo info, string action)
        {
            return MutexName + "." + info.Pid + "." + info.StartTicks + "." + info.Instance + "." + action;
        }

        internal static WatchOwnerInfo NewOwner()
        {
            using (var process = Process.GetCurrentProcess())
            {
                return new WatchOwnerInfo
                {
                    Pid = process.Id, Exe = process.MainModule.FileName,
                    Started = process.StartTime.ToString("yyyy-MM-dd HH:mm:ss"),
                    StartTicks = process.StartTime.ToUniversalTime().Ticks, Instance = Guid.NewGuid().ToString("N")
                };
            }
        }

        // 仅发布元数据的旧 API 不建立远程控制通道。
        public static bool WriteOwner(string version, int build)
        {
            try
            {
                var owner = NewOwner();
                owner.Instance = "";
                return Publish(owner, version, build);
            }
            catch { return false; }
        }

        private static string published;

        internal static bool Publish(WatchOwnerInfo info, string version, int build)
        {
            try
            {
                var text = version + "|" + build + "|" + info.Pid + "|" + info.Exe + "|" + info.Started;
                if (info.Instance != "") text += "|" + info.Instance + "|" + info.StartTicks;
                using (var key = Registry.CurrentUser.CreateSubKey(OwnerRegKey))
                {
                    if (key == null) return false;
                    key.SetValue("Owner", text, RegistryValueKind.String);
                    published = text;
                }
                return true;
            }
            catch { return false; }
        }

        public static void ClearOwner(int expectedPid = 0)
        {
            try
            {
                using (var process = Process.GetCurrentProcess())
                    if (published == null || (expectedPid != 0 && expectedPid != process.Id)) return;
                using (var key = Registry.CurrentUser.OpenSubKey(OwnerRegKey, true))
                    if (key != null && published == key.GetValue("Owner") as string) key.DeleteValue("Owner", false);
                published = null;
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
            try { using (var process = Process.GetProcessById(pid)) exe = process.MainModule.FileName; } catch { }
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

        private static bool MatchesCurrent(WatchOwnerInfo owner, string appDir)
        {
            Guid instance;
            if (owner == null || owner.Legacy || owner.Pid <= 0 || owner.StartTicks <= 0 ||
                !Guid.TryParseExact(owner.Instance, "N", out instance) || string.IsNullOrWhiteSpace(appDir)) return false;
            var expected = Path.Combine(Path.GetFullPath(appDir), "ArcFlow.exe");
            if (!string.Equals(expected, owner.Exe, StringComparison.OrdinalIgnoreCase)) return false;
            var current = ReadOwner();
            return current != null && !current.Legacy && current.Pid == owner.Pid &&
                current.Instance == owner.Instance && current.StartTicks == owner.StartTicks &&
                string.Equals(expected, current.Exe, StringComparison.OrdinalIgnoreCase);
        }

        // true 表示该代宿主已释放互斥量。超时不清理 PID、注册表或其他进程。
        public static bool RequestStop(WatchOwnerInfo owner, string appDir, int timeoutMilliseconds = 3000)
        {
            try
            {
                if (timeoutMilliseconds < 0 || !MatchesCurrent(owner, appDir)) return false;
                using (var stopped = EventWaitHandle.OpenExisting(Channel(owner, "Stopped")))
                using (var stop = EventWaitHandle.OpenExisting(Channel(owner, "Stop")))
                    return stop.Set() && stopped.WaitOne(timeoutMilliseconds);
            }
            catch { return false; }
        }

        // 送达不等于生效。宿主在下一任务边界切换完整快照。
        public static bool RequestRefresh(WatchOwnerInfo owner, string appDir)
        {
            try
            {
                if (!MatchesCurrent(owner, appDir)) return false;
                using (var refresh = EventWaitHandle.OpenExisting(Channel(owner, "Refresh")))
                    return refresh.Set();
            }
            catch { return false; }
        }

        public static bool StopOwnerProcess(WatchOwnerInfo owner)
        {
            return owner == null || RequestStop(owner, AppDomain.CurrentDomain.BaseDirectory);
        }

        // 保留旧入口，绝不根据进程名、窗口标题或遗留 PID 猜测任务归属。
        public static void StopLegacyWatcher() { }
    }
}
