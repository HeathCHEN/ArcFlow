using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using ArcFlow.Core;
using ArcFlow.Core.Config;
using ArcFlow.Core.Util;
using ArcFlow.Core.Watch;
using ArcFlow.Settings;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        private sealed class MemoryRunKeyStore : IRunKeyStore
        {
            internal readonly Dictionary<string, string> Values = new Dictionary<string, string>(StringComparer.Ordinal);
            internal bool FailSet;
            internal bool FailDelete;
            internal int SetCalls;
            internal int DeleteCalls;

            public string GetValue(string name)
            {
                string value;
                return Values.TryGetValue(name, out value) ? value : null;
            }

            public bool SetValue(string name, string data)
            {
                SetCalls++;
                if (FailSet) return false;
                Values[name] = data;
                return true;
            }

            public bool DeleteValue(string name)
            {
                DeleteCalls++;
                if (FailDelete) return false;
                Values.Remove(name);
                return true;
            }
        }

        private sealed class FakeLegacyWatcherControl : ILegacyWatcherControl
        {
            internal WatchProcessInfo Process;
            internal WatchProcessInfo SecondProcess;
            internal bool Window = true;
            internal bool CloseResult = true;
            internal bool ExitOnClose = true;
            internal bool ExitOnTerminate = true;
            internal int TryCount;
            internal int CloseCalls;
            internal int TerminateCalls;
            internal int WaitCalls;

            public bool TryGetProcess(int pid, out WatchProcessInfo info)
            {
                TryCount++;
                info = SecondProcess != null && TryCount > 1 ? SecondProcess : Process;
                return info != null;
            }

            public bool HasLegacyWindow(int pid) { return Window; }
            public bool CloseLegacyWindow(int pid) { CloseCalls++; return CloseResult; }

            public bool WaitForExit(int pid, int timeoutMilliseconds)
            {
                WaitCalls++;
                if (TerminateCalls > 0) return ExitOnTerminate;
                return ExitOnClose;
            }

            public bool Terminate(int pid) { TerminateCalls++; return true; }
        }

        private static void TestWatchAutoStartAndOwnership(string root)
        {
            var command = WatchAutoStart.BuildCommand(@"C:\Program Files\Arrow 测试\ArcFlow.exe");
            Eq("autostart command quotes exe path", "\"C:\\Program Files\\Arrow 测试\\ArcFlow.exe\" watch", command);
            var badPath = false;
            try { WatchAutoStart.BuildCommand("C:\\bad\"path\\ArcFlow.exe"); }
            catch (ArgumentException) { badPath = true; }
            Check("autostart rejects quote in exe path", badPath);
            Check("autostart detects arcflow watch command",
                WatchAutoStart.IsArcFlowWatchCommand(command)
                && WatchAutoStart.IsArcFlowWatchCommand("\"D:\\ArcFlow\\ArcFlow.exe\" --watch")
                && !WatchAutoStart.IsArcFlowWatchCommand("\"D:\\ArcFlow\\ArcFlow.exe\"")
                && !WatchAutoStart.IsArcFlowWatchCommand("\"D:\\ArcFlow\\SmartZip.exe\" watch"));
            Check("autostart detects legacy smartzip watch command",
                WatchAutoStart.IsLegacySmartZipWatchCommand("\"F:\\系统软件\\SmartZip\\SmartZip.exe\" --watch")
                && WatchAutoStart.IsLegacySmartZipWatchCommand("\"C:\\Tools\\AutoHotkey64.exe\" \"C:\\Tools\\SmartZip\\SmartZip.ahk\" --watch")
                && !WatchAutoStart.IsLegacySmartZipWatchCommand("\"F:\\系统软件\\SmartZip\\SmartZip.exe\"")
                && !WatchAutoStart.IsLegacySmartZipWatchCommand("\"C:\\Tools\\unrelated.exe\" --watch")
                && !WatchAutoStart.IsLegacySmartZipWatchCommand(""));

            var store = new MemoryRunKeyStore();
            store.Values["UnrelatedRunValue"] = "\"C:\\Tools\\other.exe\"";
            store.Values["SmartZipWatch"] = "\"F:\\系统软件\\SmartZip\\SmartZip.exe\" --watch";
            var exe = @"C:\Program Files\ArcFlow 测试\ArcFlow.exe";
            var on = WatchAutoStart.Sync(true, exe, store);
            Check("autostart enables and migrates legacy value",
                on.Ok && on.Written && on.Changed && on.LegacyRemoved && !on.LegacyConflict
                && store.Values["ArcFlowWatch"] == "\"C:\\Program Files\\ArcFlow 测试\\ArcFlow.exe\" watch"
                && !store.Values.ContainsKey("SmartZipWatch")
                && store.Values["UnrelatedRunValue"] == "\"C:\\Tools\\other.exe\"",
                on.Error + "|" + on.Message);
            Check("autostart reports current installation",
                WatchAutoStart.IsCurrentAutostart(exe, store) && !WatchAutoStart.IsCurrentAutostart(@"C:\Other\ArcFlow.exe", store));
            var again = WatchAutoStart.Sync(true, exe, store);
            Check("autostart enable is idempotent", again.Ok && !again.Written && !again.Changed && store.SetCalls == 1);

            store.Values["SmartZipWatch"] = "\"C:\\Tools\\AutoHotkey64.exe\" \"C:\\Tools\\SmartZip\\SmartZip.ahk\" --watch";
            var off = WatchAutoStart.Sync(false, exe, store);
            Check("autostart disables and removes legacy value",
                off.Ok && off.Removed && off.LegacyRemoved && !store.Values.ContainsKey("ArcFlowWatch")
                && !store.Values.ContainsKey("SmartZipWatch") && store.Values["UnrelatedRunValue"] == "\"C:\\Tools\\other.exe\"",
                off.Error + "|" + off.Message);

            store.Values["SmartZipWatch"] = "\"C:\\Tools\\unrelated.exe\" --watch";
            var conflict = WatchAutoStart.Sync(true, exe, store);
            Check("autostart preserves unrecognized legacy-named value",
                conflict.Ok && conflict.Written && conflict.LegacyConflict && !conflict.LegacyRemoved
                && store.Values["SmartZipWatch"] == "\"C:\\Tools\\unrelated.exe\" --watch"
                && store.Values["ArcFlowWatch"] == "\"C:\\Program Files\\ArcFlow 测试\\ArcFlow.exe\" watch");
            var offConflict = WatchAutoStart.Sync(false, exe, store);
            Check("autostart disable preserves unrecognized legacy-named value",
                offConflict.Ok && offConflict.Removed && offConflict.LegacyConflict
                && store.Values.ContainsKey("SmartZipWatch") && !store.Values.ContainsKey("ArcFlowWatch"));

            store.FailSet = true;
            var failSet = WatchAutoStart.Sync(true, exe, store);
            Check("autostart write failure is reported",
                !failSet.Ok && !failSet.Written && failSet.Error.Contains("无法写入开机自启动项")
                && !store.Values.ContainsKey("ArcFlowWatch"));
            store.FailSet = false;
            store.Values["ArcFlowWatch"] = "\"C:\\Program Files\\ArcFlow 测试\\ArcFlow.exe\" watch";
            store.FailDelete = true;
            var failDelete = WatchAutoStart.Sync(false, exe, store);
            Check("autostart delete failure is reported",
                !failDelete.Ok && failDelete.Error.Contains("无法移除开机自启动项") && store.Values.ContainsKey("ArcFlowWatch"));

            var smartZipProcess = new WatchProcessInfo
            {
                Pid = 100, ProcessName = "SmartZip", ExePath = @"C:\Tools\SmartZip\SmartZip.exe"
            };
            var legacyOwner = new WatchOwnerInfo
            {
                Pid = 100, Exe = smartZipProcess.ExePath, Version = "4.16.0", Build = 174,
                Legacy = true, Brand = WatchOwnership.BrandSmartZip
            };
            Check("ownership recognizes legacy brand owner",
                WatchOwnership.IsLegacySmartZipOwner(legacyOwner) && !WatchOwnership.IsLegacySmartZipOwner(new WatchOwnerInfo()));
            Eq("ownership legacy owner text includes brand", "SmartZip 4.16.0 (build 174) PID 100", WatchOwnership.OwnerText(legacyOwner));
            Check("ownership arcflow supersedes legacy smartzip version",
                WatchOwnership.CompareOwnership("1.0.0", 174, legacyOwner) > 0
                && WatchOwnership.ShouldTakeOver("1.0.0", 174, legacyOwner));
            var sameOwner = new WatchOwnerInfo { Version = "1.0.0", Build = 174, Brand = WatchOwnership.BrandArcFlow };
            var newerOwner = new WatchOwnerInfo { Version = "1.0.1", Build = 174, Brand = WatchOwnership.BrandArcFlow };
            var olderOwner = new WatchOwnerInfo { Version = "0.9.0", Build = 1, Brand = WatchOwnership.BrandArcFlow };
            Check("ownership same or newer versions do not takeover",
                WatchOwnership.CompareOwnership("1.0.0", 174, sameOwner) == 0
                && !WatchOwnership.ShouldTakeOver("1.0.0", 174, sameOwner)
                && WatchOwnership.CompareOwnership("1.0.0", 174, newerOwner) < 0
                && !WatchOwnership.ShouldTakeOver("1.0.0", 174, newerOwner)
                && WatchOwnership.ShouldTakeOver("1.0.0", 174, olderOwner));

            var verified = new FakeLegacyWatcherControl { Process = smartZipProcess, Window = true, ExitOnClose = true };
            Check("legacy stop closes verified hidden window",
                WatchOwnership.StopLegacySmartZip(legacyOwner, verified, 100)
                && verified.CloseCalls == 1 && verified.TerminateCalls == 0);

            var wrongProcess = new FakeLegacyWatcherControl
            {
                Process = new WatchProcessInfo { Pid = 100, ProcessName = "notepad", ExePath = @"C:\Tools\notepad.exe" }
            };
            Check("legacy stop refuses mismatched process identity",
                !WatchOwnership.StopLegacySmartZip(legacyOwner, wrongProcess, 0)
                && wrongProcess.CloseCalls == 0 && wrongProcess.TerminateCalls == 0);

            var noWindow = new FakeLegacyWatcherControl { Process = smartZipProcess, Window = false };
            Check("legacy stop refuses when hidden watcher window missing",
                !WatchOwnership.StopLegacySmartZip(legacyOwner, noWindow, 0)
                && noWindow.CloseCalls == 0 && noWindow.TerminateCalls == 0);

            var closeFails = new FakeLegacyWatcherControl { Process = smartZipProcess, Window = true, CloseResult = false };
            Check("legacy stop refuses when window close not posted",
                !WatchOwnership.StopLegacySmartZip(legacyOwner, closeFails, 0)
                && closeFails.CloseCalls == 1 && closeFails.TerminateCalls == 0);

            var stubborn = new FakeLegacyWatcherControl
            {
                Process = smartZipProcess, Window = true, CloseResult = true, ExitOnClose = false, ExitOnTerminate = true
            };
            Check("legacy stop terminates only reverified stubborn process",
                WatchOwnership.StopLegacySmartZip(legacyOwner, stubborn, 50)
                && stubborn.CloseCalls == 1 && stubborn.TerminateCalls == 1);

            var reusedPid = new FakeLegacyWatcherControl
            {
                Process = smartZipProcess, Window = true, CloseResult = true, ExitOnClose = false,
                SecondProcess = new WatchProcessInfo { Pid = 100, ProcessName = "notepad", ExePath = @"C:\Tools\notepad.exe" }
            };
            Check("legacy stop never terminates reused PID",
                !WatchOwnership.StopLegacySmartZip(legacyOwner, reusedPid, 0)
                && reusedPid.CloseCalls == 1 && reusedPid.TerminateCalls == 0);

            var pidOnlyOwner = new WatchOwnerInfo
            {
                Pid = 100, Exe = "", Version = "4.16.0", Legacy = true, Brand = WatchOwnership.BrandSmartZip
            };
            var viewerProcess = new FakeLegacyWatcherControl
            {
                Process = new WatchProcessInfo { Pid = 100, ProcessName = "SmartZip", ExePath = @"C:\Tools\SmartZipViewer\SmartZip.exe" }
            };
            Check("legacy stop refuses unverified SmartZip-named viewer",
                !WatchOwnership.StopLegacySmartZip(pidOnlyOwner, viewerProcess, 0)
                && viewerProcess.CloseCalls == 0 && viewerProcess.TerminateCalls == 0);
            var verifiedPath = new FakeLegacyWatcherControl { Process = smartZipProcess, Window = true };
            Check("legacy stop allows verified pid-only owner with SmartZip path",
                WatchOwnership.StopLegacySmartZip(pidOnlyOwner, verifiedPath, 0) && verifiedPath.CloseCalls == 1);

            var legacyDir = WatchFolder(root, "legacy-smartzip");
            File.WriteAllText(Path.Combine(legacyDir, "watch.pid"), "100", new UTF8Encoding(false));
            var discovery = new FakeLegacyWatcherControl { Process = smartZipProcess, Window = true };
            var discovered = WatchOwnership.LegacySmartZipOwner(legacyDir, discovery, false);
            Check("legacy smartzip owner discovered from watch.pid",
                discovered != null && discovered.Pid == 100 && discovered.IsLegacySmartZip
                && discovered.Exe == smartZipProcess.ExePath && discovered.Legacy,
                discovered == null ? "null" : discovered.Exe);
            var badDiscovery = new FakeLegacyWatcherControl
            {
                Process = new WatchProcessInfo { Pid = 100, ProcessName = "notepad", ExePath = @"C:\Tools\SmartZip\notepad.exe" },
                Window = true
            };
            Check("legacy smartzip owner rejects unrelated process",
                WatchOwnership.LegacySmartZipOwner(legacyDir, badDiscovery, false) == null);
            var windowless = new FakeLegacyWatcherControl { Process = smartZipProcess, Window = false };
            Check("legacy smartzip owner requires registered watcher window",
                WatchOwnership.LegacySmartZipOwner(legacyDir, windowless, false) == null);
            File.Delete(Path.Combine(legacyDir, "watch.pid"));
            Check("legacy smartzip owner null without pid",
                WatchOwnership.LegacySmartZipOwner(legacyDir, discovery, false) == null);

            Check("takeover safe refuses channel-less legacy arcflow record",
                !WatchOwnership.StopForTakeOver(new WatchOwnerInfo
                {
                    Pid = 100, Exe = smartZipProcess.ExePath, Legacy = true, Brand = WatchOwnership.BrandArcFlow
                }, verified, 0));
            Check("takeover routes legacy smartzip to verified stop",
                WatchOwnership.StopForTakeOver(legacyOwner, new FakeLegacyWatcherControl
                {
                    Process = smartZipProcess, Window = true, ExitOnClose = true
                }, 0));

            var statusDir = WatchFolder(root, "legacy-status");
            Eq("watch status legacy smartzip owner",
                "运行中：由旧版 SmartZip 4.16.0 提供下载监视；保存设置或启动 ArcFlow 时将自动接管。",
                WatchStateStore.StatusText(false, true, true, 15, true, false, legacyOwner, null, "1.0.0", 174, new[] { statusDir }));
            Eq("watch status legacy smartzip owner en",
                "Running: download watch is provided by legacy SmartZip 4.16.0; saving settings or starting ArcFlow will take over.",
                WatchStateStore.StatusText(true, true, true, 15, true, false, legacyOwner, null, "1.0.0", 174, new[] { statusDir }));
        }

        private static string WatchSettingsApply(SettingsStandaloneHost host, string appDir, string operation)
        {
            var ini = Path.Combine(appDir, "ArcFlow.ini");
            var snapshot = ConfigService.Open(ini, new ConfigOptions(appDir, true, 174, false)).Snapshot();
            var method = typeof(SettingsStandaloneHost).GetMethod("ApplyWatchSettings",
                BindingFlags.NonPublic | BindingFlags.Instance);
            if (method == null) throw new MissingMethodException("SettingsStandaloneHost.ApplyWatchSettings");
            return (string)method.Invoke(host, new object[] { snapshot, operation });
        }

        private static string WatchSettingsIni(string appDir, string watchDir, bool enabled)
        {
            var ini = Path.Combine(appDir, "ArcFlow.ini");
            File.WriteAllText(ini,
                "[set]\r\nwatchEnabled=" + (enabled ? "1" : "0") + "\r\nwatchAuto=1\r\nwatchSilent=1\r\n"
                + "watchInterval=15\r\nwatchStable=3\r\nwatchRecursive=1\r\n[watchDirs]\r\n1=" + watchDir + "\r\n",
                new UTF8Encoding(false));
            return ini;
        }

        private static WatchOwnerInfo WatchFakeArcFlowOwner(string appDir, int pid)
        {
            return new WatchOwnerInfo
            {
                Pid = pid, Version = ProductInfo.Release, Build = ProductInfo.ConfigRevision,
                Exe = Path.Combine(Path.GetFullPath(appDir), "ArcFlow.exe"),
                Legacy = false, Brand = WatchOwnership.BrandArcFlow,
                Instance = Guid.NewGuid().ToString("N"), StartTicks = 123456
            };
        }

        private static void WatchSettingsHostTests(string root)
        {
            var dataDir = PathUtil.DataDir(Environment.GetEnvironmentVariable("LOCALAPPDATA"));
            Directory.CreateDirectory(dataDir);
            var modePath = Path.Combine(dataDir, "watch-mode.txt");
            var progressPath = Path.Combine(dataDir, "watch-progress.txt");
            try
            {
                // 1. Disabled apply removes autostart and recognized legacy key; startup is read-only.
                var app1 = WatchFolder(root, "watch-host-disabled");
                File.WriteAllText(Path.Combine(app1, "ArcFlow.exe"), "stub");
                var dir1 = WatchFolder(root, "watch-host-disabled-dir");
                WatchSettingsIni(app1, dir1, false);
                var store1 = new MemoryRunKeyStore();
                var exe1 = Path.Combine(Path.GetFullPath(app1), "ArcFlow.exe");
                store1.Values["ArcFlowWatch"] = "\"" + exe1 + "\" watch";
                store1.Values["SmartZipWatch"] = "\"F:\\系统软件\\SmartZip\\SmartZip.exe\" --watch";
                store1.Values["UnrelatedRunValue"] = "\"C:\\Tools\\other.exe\"";
                var stopped1 = 0;
                var started1 = 0;
                var host1 = new SettingsStandaloneHost(app1, v => { }, store1, () => null,
                    (owner, same, timeout) => { stopped1++; return true; },
                    () => { started1++; });
                var startup1 = WatchSettingsApply(host1, app1, "startup");
                Check("watch host startup disabled is read-only",
                    startup1.StartsWith("未启用", StringComparison.Ordinal)
                    && store1.Values.ContainsKey("ArcFlowWatch") && store1.Values.ContainsKey("SmartZipWatch")
                    && stopped1 == 0 && started1 == 0, startup1);
                var disabled1 = WatchSettingsApply(host1, app1, "apply");
                Check("watch host disable removes own and legacy autostart",
                    disabled1.StartsWith("未启用", StringComparison.Ordinal)
                    && !store1.Values.ContainsKey("ArcFlowWatch") && !store1.Values.ContainsKey("SmartZipWatch")
                    && store1.Values["UnrelatedRunValue"] == "\"C:\\Tools\\other.exe\""
                    && stopped1 == 0 && started1 == 0, disabled1);
                store1.Values["SmartZipWatch"] = "\"C:\\Tools\\unrelated.exe\" --watch";
                var conflict1 = WatchSettingsApply(host1, app1, "apply");
                Check("watch host reports preserved unrecognized legacy run value",
                    store1.Values["SmartZipWatch"] == "\"C:\\Tools\\unrelated.exe\" --watch"
                    && conflict1.Contains("已保留未改写"), conflict1);

                // 2. Legacy SmartZip owner takeover, real status (mode/progress), refresh, restart, disable.
                var app2 = WatchFolder(root, "watch host 测试");
                File.WriteAllText(Path.Combine(app2, "ArcFlow.exe"), "stub");
                var dir2 = WatchFolder(root, "watch-host-takeover-dir");
                WatchSettingsIni(app2, dir2, true);
                File.WriteAllText(modePath, "mode=realtime\nrealtime=1\npolling=0\nversion=2\ndegraded=\n",
                    new UTF8Encoding(false));
                new WatchStateStore(dataDir, new[] { dir2 }).WriteProgress(true, "", "源.zip", "嵌套.zip", 2,
                    new[] { "a", "b" });
                var store2 = new MemoryRunKeyStore();
                store2.Values["SmartZipWatch"] = "\"F:\\系统软件\\SmartZip\\SmartZip.exe\" --watch";
                store2.Values["UnrelatedRunValue"] = "\"C:\\Tools\\other.exe\"";
                WatchOwnerInfo owner2 = new WatchOwnerInfo
                {
                    Pid = 777, Exe = @"C:\Old\SmartZip\SmartZip.exe", Version = "4.16.0", Build = 174,
                    Legacy = true, Brand = WatchOwnership.BrandSmartZip
                };
                var stopped2 = 0;
                var started2 = 0;
                var refreshed2 = 0;
                var lastSame2 = false;
                var host2 = new SettingsStandaloneHost(app2, v => { }, store2,
                    () => owner2,
                    (owner, same, timeout) => { stopped2++; lastSame2 = same; owner2 = null; return true; },
                    () => { started2++; owner2 = WatchFakeArcFlowOwner(app2, 9000 + started2); },
                    owner => { refreshed2++; return true; });
                var takeover = WatchSettingsApply(host2, app2, "apply");
                Check("watch host takes over legacy smartzip and reports real status",
                    takeover.StartsWith("运行中", StringComparison.Ordinal)
                    && takeover.Contains("实时监视：") && takeover.Contains(dir2)
                    && takeover.Contains("正在解压 嵌套.zip")
                    && takeover.Contains("已停止旧版 SmartZip")
                    && takeover.Contains("迁移为 ArcFlowWatch")
                    && stopped2 == 1 && !lastSame2 && started2 == 1 && owner2 != null && owner2.Pid == 9001
                    && store2.Values["ArcFlowWatch"] == "\"" + Path.Combine(Path.GetFullPath(app2), "ArcFlow.exe") + "\" watch"
                    && !store2.Values.ContainsKey("SmartZipWatch")
                    && store2.Values["UnrelatedRunValue"] == "\"C:\\Tools\\other.exe\"",
                    takeover);

                var refresh = WatchSettingsApply(host2, app2, "apply");
                Check("watch host refreshes same installation and reports real owner/mode/progress",
                    refresh.StartsWith("运行中", StringComparison.Ordinal)
                    && refresh.Contains("刷新请求已送达") && refresh.Contains("实时监视：")
                    && refresh.Contains("正在解压 嵌套.zip")
                    && refreshed2 == 1 && stopped2 == 1 && started2 == 1, refresh);

                var statusOnly = WatchSettingsApply(host2, app2, "watch-status");
                Check("watch host status-only reports mode/progress without lifecycle changes",
                    statusOnly.StartsWith("运行中", StringComparison.Ordinal)
                    && statusOnly.Contains("实时监视：") && statusOnly.Contains("正在解压 嵌套.zip")
                    && refreshed2 == 1 && stopped2 == 1 && started2 == 1, statusOnly);

                var restart = WatchSettingsApply(host2, app2, "watch-restart");
                Check("watch host restart stops and starts same installation",
                    restart.StartsWith("运行中", StringComparison.Ordinal)
                    && restart.Contains("已启动下载监视") && stopped2 == 2 && lastSame2 && started2 == 2
                    && owner2 != null && owner2.Pid == 9002, restart);

                WatchSettingsIni(app2, dir2, false);
                var stop = WatchSettingsApply(host2, app2, "apply");
                Check("watch host disable stops owned watcher and removes autostart",
                    stop.StartsWith("未启用", StringComparison.Ordinal)
                    && stop.Contains("已停止下载监视") && stopped2 == 3 && owner2 == null
                    && !store2.Values.ContainsKey("ArcFlowWatch"), stop);
                // Recreate an owner with config disabled.
                owner2 = WatchFakeArcFlowOwner(app2, 9003);
                var disabled2 = WatchSettingsApply(host2, app2, "apply");
                Check("watch host stops owned watcher when config disabled",
                    disabled2.StartsWith("未启用", StringComparison.Ordinal)
                    && stopped2 == 4 && owner2 == null, disabled2);

                // 3. Newer ArcFlow owner is never stopped or overwritten.
                var app3 = WatchFolder(root, "watch-host-newer");
                File.WriteAllText(Path.Combine(app3, "ArcFlow.exe"), "stub");
                var dir3 = WatchFolder(root, "watch-host-newer-dir");
                WatchSettingsIni(app3, dir3, true);
                var store3 = new MemoryRunKeyStore();
                store3.Values["ArcFlowWatch"] = "\"C:\\NewerArcFlow\\ArcFlow.exe\" watch";
                var newerOwner = new WatchOwnerInfo
                {
                    Pid = 8888, Version = "9.0.0", Build = 1, Exe = @"C:\NewerArcFlow\ArcFlow.exe",
                    Legacy = false, Brand = WatchOwnership.BrandArcFlow
                };
                var stopped3 = 0;
                var started3 = 0;
                var host3 = new SettingsStandaloneHost(app3, v => { }, store3, () => newerOwner,
                    (owner, same, timeout) => { stopped3++; return true; },
                    () => { started3++; });
                var newerStatus = WatchSettingsApply(host3, app3, "apply");
                Check("watch host reports newer owner and preserves its autostart",
                    newerStatus.Contains("较新的 ArcFlow 9.0.0")
                    && stopped3 == 0 && started3 == 0
                    && store3.Values["ArcFlowWatch"] == "\"C:\\NewerArcFlow\\ArcFlow.exe\" watch", newerStatus);
                WatchSettingsIni(app3, dir3, false);
                var newerDisabled = WatchSettingsApply(host3, app3, "apply");
                Check("watch host newer owner also preserved when disabling",
                    newerDisabled.StartsWith("未启用", StringComparison.Ordinal)
                    && newerDisabled.Contains("较新的 ArcFlow 监视仍在运行")
                    && stopped3 == 0 && store3.Values["ArcFlowWatch"] == "\"C:\\NewerArcFlow\\ArcFlow.exe\" watch",
                    newerDisabled);

                // 4. Same-version other installation does not duplicate and keeps its login entry.
                var app4 = WatchFolder(root, "watch-host-other-same");
                File.WriteAllText(Path.Combine(app4, "ArcFlow.exe"), "stub");
                var dir4 = WatchFolder(root, "watch-host-other-same-dir");
                WatchSettingsIni(app4, dir4, true);
                var store4 = new MemoryRunKeyStore();
                store4.Values["ArcFlowWatch"] = "\"C:\\OtherArcFlow\\ArcFlow.exe\" watch";
                var otherSame = new WatchOwnerInfo
                {
                    Pid = 9999, Version = ProductInfo.Release, Build = ProductInfo.ConfigRevision,
                    Exe = @"C:\OtherArcFlow\ArcFlow.exe", Legacy = false, Brand = WatchOwnership.BrandArcFlow
                };
                var stopped4 = 0;
                var started4 = 0;
                var host4 = new SettingsStandaloneHost(app4, v => { }, store4, () => otherSame,
                    (owner, same, timeout) => { stopped4++; return true; },
                    () => { started4++; });
                var otherSameStatus = WatchSettingsApply(host4, app4, "apply");
                Check("watch host same-version other install not duplicated",
                    otherSameStatus.Contains("其他安装的同版本 ArcFlow")
                    && stopped4 == 0 && started4 == 0
                    && store4.Values["ArcFlowWatch"] == "\"C:\\OtherArcFlow\\ArcFlow.exe\" watch", otherSameStatus);

                // 5. Failed takeover does not start a second watcher and reports safe failure.
                var app5 = WatchFolder(root, "watch-host-stop-fail");
                File.WriteAllText(Path.Combine(app5, "ArcFlow.exe"), "stub");
                var dir5 = WatchFolder(root, "watch-host-stop-fail-dir");
                WatchSettingsIni(app5, dir5, true);
                var store5 = new MemoryRunKeyStore();
                var owner5 = new WatchOwnerInfo
                {
                    Pid = 766, Version = "4.16.0", Build = 174, Exe = @"C:\Old\SmartZip\SmartZip.exe",
                    Legacy = true, Brand = WatchOwnership.BrandSmartZip
                };
                var stopped5 = 0;
                var started5 = 0;
                var host5 = new SettingsStandaloneHost(app5, v => { }, store5, () => owner5,
                    (owner, same, timeout) => { stopped5++; return false; },
                    () => { started5++; });
                var stopFail = WatchSettingsApply(host5, app5, "apply");
                Check("watch host failed takeover reports and starts nothing",
                    stopFail.Contains("无法停止旧版或其他安装的监视实例")
                    && stopFail.Contains("SmartZip 4.16.0")
                    && stopped5 == 1 && started5 == 0 && owner5.Pid == 766, stopFail);

                // 6. Autostart write failure is reported while watcher startup still works.
                var app6 = WatchFolder(root, "watch-host-autostart-fail");
                File.WriteAllText(Path.Combine(app6, "ArcFlow.exe"), "stub");
                var dir6 = WatchFolder(root, "watch-host-autostart-fail-dir");
                WatchSettingsIni(app6, dir6, true);
                var store6 = new MemoryRunKeyStore { FailSet = true };
                WatchOwnerInfo owner6 = null;
                var started6 = 0;
                var host6 = new SettingsStandaloneHost(app6, v => { }, store6, () => owner6,
                    (owner, same, timeout) => true,
                    () => { started6++; owner6 = WatchFakeArcFlowOwner(app6, 9101); });
                var autoFail = WatchSettingsApply(host6, app6, "apply");
                Check("watch host reports autostart write failure",
                    autoFail.StartsWith("运行中", StringComparison.Ordinal)
                    && autoFail.Contains("无法写入开机自启动项")
                    && started6 == 1 && !store6.Values.ContainsKey("ArcFlowWatch"), autoFail);
            }
            finally
            {
                try { if (File.Exists(modePath)) File.Delete(modePath); } catch { }
                try { if (File.Exists(progressPath)) File.Delete(progressPath); } catch { }
            }
        }
    }
}
