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
        public string Brand = "ArcFlow";
        public bool IsLegacySmartZip { get { return string.Equals(Brand, "SmartZip", StringComparison.OrdinalIgnoreCase); } }
    }

    /// <summary>SmartZip 4.16 WatchState.ahk 的监视进程所有权/版本仲裁部分迁移。</summary>
    public static class WatchOwnership
    {
        public const string MutexName = "Local\\ArcFlow.Watch";
        public const string ArbiterMutexName = "Local\\ArcFlow.Watch.Arbiter";
        public const string LegacySmartZipMutexName = "Local\\SmartZip.Watch";
        public const string LegacySmartZipArbiterMutexName = "Local\\SmartZip.Watch.Arbiter";
        public const string OwnerRegKey = @"Software\ArcFlowWatchOwner";
        public const string LegacyOwnerRegKey = @"Software\SmartZipWatchOwner";
        public const string BrandArcFlow = "ArcFlow";
        public const string BrandSmartZip = "SmartZip";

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

        public static bool IsLegacySmartZipOwner(WatchOwnerInfo owner)
        {
            return owner != null && owner.IsLegacySmartZip;
        }

        /// <summary>
        /// 跨品牌所有权比较：ArcFlow 是 SmartZip 的后续品牌，因此 ArcFlow 总是可以接管旧 SmartZip 监视器
        /// （旧版 4.16 版本号大于 1.0.0，不能只按数字版本比较）。同品牌仍按版本号/build 比较。
        /// 返回值 &gt; 0 表示当前进程可以接管；&lt;= 0 表示已有相同或更新版本在运行。
        /// </summary>
        public static int CompareOwnership(string currentVersion, int currentBuild, WatchOwnerInfo owner)
        {
            if (owner == null) return 1;
            if (IsLegacySmartZipOwner(owner)) return 1;
            return CompareVersion(currentVersion, currentBuild, owner.Version ?? "", owner.Build);
        }

        public static bool ShouldTakeOver(string currentVersion, int currentBuild, WatchOwnerInfo owner)
        {
            return owner != null && CompareOwnership(currentVersion, currentBuild, owner) > 0;
        }

        public static string OwnerText(WatchOwnerInfo info)
        {
            if (info == null) return "未知";
            var version = !string.IsNullOrEmpty(info.Version) ? info.Version : "未知版本";
            if (info.Build > 0) version += " (build " + info.Build + ")";
            if (IsLegacySmartZipOwner(info)) version = "SmartZip " + version;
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

        private static bool SameExecutablePath(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            try { a = Path.GetFullPath(a); } catch { }
            try { b = Path.GetFullPath(b); } catch { }
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsLegacyWatcherProcessName(string processName, string exePath)
        {
            var name = (processName ?? "").Trim().ToLowerInvariant();
            if (name == "")
            {
                try { name = Path.GetFileNameWithoutExtension(exePath ?? "").ToLowerInvariant(); }
                catch { name = ""; }
            }
            if (name.EndsWith(".exe", StringComparison.Ordinal)) name = name.Substring(0, name.Length - 4);
            return name == "smartzip" || name == "autohotkey" || name == "autohotkey32" || name == "autohotkey64"
                || name == "autohotkeyu32" || name == "autohotkeyu64";
        }

        private static bool ContainsSmartZipSegment(string path)
        {
            try
            {
                var dir = Path.GetDirectoryName(path) ?? "";
                foreach (var segment in dir.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (string.Equals(segment, "SmartZip", StringComparison.OrdinalIgnoreCase)
                        || segment.StartsWith("SmartZip_", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(segment, "LegacySmartZip", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static bool LooksLikeSmartZipExecutable(WatchProcessInfo proc)
        {
            if (proc == null || string.IsNullOrEmpty(proc.ExePath)) return false;
            var name = "";
            try { name = Path.GetFileName(proc.ExePath); } catch { }
            // 仅接受编译后的旧版 SmartZip.exe；未编译的 AutoHotkey 脚本仅在有可信归属记录（owner.Exe）时才处理。
            if (!string.Equals(name, "SmartZip.exe", StringComparison.OrdinalIgnoreCase)) return false;
            if (ContainsSmartZipSegment(proc.ExePath)) return true;
            try
            {
                var vi = FileVersionInfo.GetVersionInfo(proc.ExePath);
                var text = (vi.ProductName ?? "") + "|" + (vi.FileDescription ?? "") + "|"
                    + (vi.OriginalFilename ?? "") + "|" + (vi.InternalName ?? "") + "|" + (vi.CompanyName ?? "");
                return text.IndexOf("SmartZip", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        private static bool MatchesLegacyOwnerIdentity(WatchOwnerInfo owner, WatchProcessInfo proc)
        {
            if (owner == null || proc == null) return false;
            if (!IsLegacyWatcherProcessName(proc.ProcessName, proc.ExePath)) return false;
            if (!string.IsNullOrEmpty(owner.Exe))
            {
                if (string.IsNullOrEmpty(proc.ExePath)) return false;
                if (!SameExecutablePath(owner.Exe, proc.ExePath)) return false;
            }
            else if (!LooksLikeSmartZipExecutable(proc))
            {
                return false;
            }
            return true;
        }

        public static WatchOwnerInfo ReadOwner()
        {
            try
            {
                var text = ReadRecord(OwnerRegKey);
                var brand = BrandArcFlow;
                var legacy = string.IsNullOrEmpty(text);
                if (legacy)
                {
                    text = ReadRecord(LegacyOwnerRegKey);
                    brand = BrandSmartZip;
                }
                var parts = (text ?? "").Split('|');
                if (parts.Length < 5) return null;
                var info = new WatchOwnerInfo
                {
                    Version = parts[0], Exe = parts[3], Started = parts[4], Legacy = true, Brand = brand
                };
                int.TryParse(parts[1], out info.Build);
                if (!int.TryParse(parts[2], out info.Pid) || info.Pid <= 0 || info.Exe == "") return null;
                using (var process = Process.GetProcessById(info.Pid))
                {
                    if (process.HasExited) return null;
                    var actualExe = process.MainModule == null ? "" : process.MainModule.FileName;
                    if (!SameExecutablePath(actualExe, info.Exe)) return null;
                    var processName = process.ProcessName ?? "";
                    if (info.IsLegacySmartZip)
                    {
                        if (!IsLegacyWatcherProcessName(processName, actualExe)) return null;
                        return info;
                    }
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

        private static string RealLocalAppData()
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
            return dir.TrimEnd('\\', '/');
        }

        public static string GlobalDataDir()
        {
            return PathUtil.DataDir(RealLocalAppData());
        }

        public static string LegacySmartZipDataDir()
        {
            var baseDir = RealLocalAppData();
            return Path.Combine(baseDir, "SmartZip");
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
            var processName = "";
            try
            {
                using (var process = Process.GetProcessById(pid))
                {
                    exe = process.MainModule == null ? "" : process.MainModule.FileName;
                    processName = process.ProcessName ?? "";
                }
            }
            catch { }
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
            var smartZip = IsLegacyWatcherProcessName(processName, exe);
            return new WatchOwnerInfo
            {
                Pid = pid, Version = version, Build = 0, Exe = exe, Started = "", Legacy = true,
                Brand = smartZip ? BrandSmartZip : BrandArcFlow
            };
        }

        private static bool IsNamedMutexPresent(string name)
        {
            try
            {
                using (Mutex.OpenExisting(name)) return true;
            }
            catch (WaitHandleCannotBeOpenedException) { return false; }
            catch (UnauthorizedAccessException) { return true; }
            catch { return false; }
        }

        public static WatchOwnerInfo LegacySmartZipOwner(string smartZipDataDir = null, ILegacyWatcherControl control = null,
            bool checkMutex = true)
        {
            try
            {
                if (string.IsNullOrEmpty(smartZipDataDir)) smartZipDataDir = LegacySmartZipDataDir();
                var path = Path.Combine(smartZipDataDir, "watch.pid");
                if (!File.Exists(path)) return null;
                int pid = 0;
                try { int.TryParse(File.ReadAllText(path).Trim(), out pid); } catch { }
                if (pid <= 0) return null;
                if (checkMutex && !IsNamedMutexPresent(LegacySmartZipMutexName)) return null;
                control = control ?? WindowsLegacyWatcherControl.Default;
                WatchProcessInfo info;
                if (!control.TryGetProcess(pid, out info) || info == null) return null;
                if (!IsLegacyWatcherProcessName(info.ProcessName, info.ExePath)) return null;
                if (!LooksLikeSmartZipExecutable(info)) return null;
                var owner = new WatchOwnerInfo
                {
                    Pid = pid, Exe = info.ExePath, Version = "", Build = 0, Started = "", Legacy = true, Brand = BrandSmartZip
                };
                try
                {
                    var vi = FileVersionInfo.GetVersionInfo(info.ExePath);
                    owner.Version = vi.ProductVersion ?? vi.FileVersion ?? "";
                }
                catch { }
                if (!control.HasLegacyWindow(pid)) return null;
                return owner;
            }
            catch { return null; }
        }

        public static WatchOwnerInfo CurrentOwner(string globalDataDir = null)
        {
            var info = ReadOwner();
            if (info != null) return info;
            info = LegacyOwner(globalDataDir);
            if (info != null) return info;
            if (string.IsNullOrEmpty(globalDataDir)) return LegacySmartZipOwner();
            return null;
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
            if (owner == null || owner.Legacy || owner.IsLegacySmartZip || owner.Pid <= 0 || owner.StartTicks <= 0 ||
                !Guid.TryParseExact(owner.Instance, "N", out instance) || string.IsNullOrWhiteSpace(appDir)) return false;
            var expected = Path.GetFullPath(Path.Combine(appDir, "ArcFlow.exe"));
            if (!SameExecutablePath(expected, owner.Exe)) return false;
            var current = ReadOwner();
            return current != null && !current.Legacy && !current.IsLegacySmartZip && current.Pid == owner.Pid &&
                current.Instance == owner.Instance && current.StartTicks == owner.StartTicks &&
                SameExecutablePath(expected, current.Exe);
        }

        private static bool MatchesRegistryOwner(WatchOwnerInfo owner)
        {
            Guid instance;
            if (owner == null || owner.Legacy || owner.IsLegacySmartZip || owner.Pid <= 0 || owner.StartTicks <= 0 ||
                !Guid.TryParseExact(owner.Instance, "N", out instance)) return false;
            var current = ReadOwner();
            return current != null && !current.Legacy && !current.IsLegacySmartZip && current.Pid == owner.Pid &&
                current.Instance == owner.Instance && current.StartTicks == owner.StartTicks &&
                SameExecutablePath(current.Exe, owner.Exe);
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

        /// <summary>
        /// 跨安装目录停止已确认归属的当前格式 ArcFlow 监视器（用于新版本/新目录接管）。
        /// 仅通过其登记的 Stop/Stopped 事件通道，并要求注册表记录、PID、可执行路径、实例和启动时间完全一致。
        /// </summary>
        public static bool RequestTakeoverStop(WatchOwnerInfo owner, int timeoutMilliseconds = 3000)
        {
            try
            {
                if (timeoutMilliseconds < 0 || !MatchesRegistryOwner(owner)) return false;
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

        /// <summary>
        /// 安全停止旧版 SmartZip 监视器：仅处理归属已确认的旧品牌进程，优先向其旧版隐藏窗口发送 WM_CLOSE；
        /// 没有可确认的旧版窗口或进程身份不符时直接失败，不按进程名误杀。
        /// </summary>
        public static bool StopLegacySmartZip(WatchOwnerInfo owner, ILegacyWatcherControl control = null,
            int timeoutMilliseconds = 3000)
        {
            try
            {
                if (owner == null || owner.Pid <= 0 || !IsLegacySmartZipOwner(owner)) return false;
                if (timeoutMilliseconds < 0) timeoutMilliseconds = 0;
                control = control ?? WindowsLegacyWatcherControl.Default;
                WatchProcessInfo info;
                if (!control.TryGetProcess(owner.Pid, out info) || info == null) return true;
                if (!MatchesLegacyOwnerIdentity(owner, info)) return false;
                if (!control.HasLegacyWindow(owner.Pid)) return false;
                if (!control.CloseLegacyWindow(owner.Pid)) return false;
                if (control.WaitForExit(owner.Pid, timeoutMilliseconds)) return true;
                WatchProcessInfo current;
                if (!control.TryGetProcess(owner.Pid, out current) || current == null) return true;
                // 终止前再次核对仍是同一个已确认的旧版监视进程，避免 PID 复用后误杀。
                if (!MatchesLegacyOwnerIdentity(owner, current)) return false;
                if (!SameExecutablePath(info.ExePath, current.ExePath)) return false;
                if (!control.Terminate(owner.Pid)) return false;
                return control.WaitForExit(owner.Pid, timeoutMilliseconds);
            }
            catch { return false; }
        }

        /// <summary>按品牌/版本策略停止旧所有者：旧 SmartZip 走旧窗口协议，当前格式 ArcFlow 走控制通道。</summary>
        public static bool StopForTakeOver(WatchOwnerInfo owner, ILegacyWatcherControl legacyControl = null,
            int timeoutMilliseconds = 3000)
        {
            if (owner == null) return true;
            if (IsLegacySmartZipOwner(owner)) return StopLegacySmartZip(owner, legacyControl, timeoutMilliseconds);
            if (!owner.Legacy) return RequestTakeoverStop(owner, timeoutMilliseconds);
            // 只有过期 PID 文件、没有控制通道和可信可执行路径的旧 ArcFlow 记录无法安全停止。
            return false;
        }

        public static bool StopOwnerProcess(WatchOwnerInfo owner)
        {
            if (owner == null) return true;
            if (IsLegacySmartZipOwner(owner)) return StopLegacySmartZip(owner);
            return RequestStop(owner, AppDomain.CurrentDomain.BaseDirectory);
        }

        /// <summary>发现并安全停止旧版 SmartZip 监视器（无旧实例时返回 true）。</summary>
        public static bool StopLegacyWatcher(ILegacyWatcherControl legacyControl = null)
        {
            var owner = LegacySmartZipOwner(null, legacyControl, true);
            return owner == null || StopLegacySmartZip(owner, legacyControl, 3000);
        }
    }
}
