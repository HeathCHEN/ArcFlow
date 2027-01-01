using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ArcFlow.Core.Cache;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Preview;

namespace ArcFlow.Core.Maintenance
{
    public sealed class MaintenanceResult
    {
        public int StaleTempRemoved;
        public int PreviewTempRemoved;
        public int OldBackupsRemoved;
        public List<string> Errors = new List<string>();
    }

    /// <summary>
    /// 旧版 modules/AppMaintenance.ahk 的启动维护迁移：
    /// 清理旧备份（每类保留最新 3 份）、过期/孤儿临时目录、崩溃遗留的预览缓存临时写入文件。
    /// 只处理本程序命名格式且可证明已退出/超时的目录，不触碰用户数据、watch.log 或无关 Temp 内容。
    /// </summary>
    public static class MaintenanceService
    {
        public const int BackupKeep = 3;
        public const int LegacyNoPidTimeoutMinutes = 60;
        public const int StaleTempTimeoutDays = 7;

        private static readonly Regex BackupUpdatePattern = new Regex(@"^backup_update_\d{8}_\d{6}\z", RegexOptions.IgnoreCase);
        private static readonly Regex BackupBeforePattern = new Regex(@"^backup_before_[0-9A-Za-z._-]+_\d{8}_\d{6}\z", RegexOptions.IgnoreCase);
        private static readonly Regex ArcFlowOrphanPattern = new Regex(@"^ArcFlow-[0-9a-fA-F]{16}\z", RegexOptions.IgnoreCase);
        private static readonly Regex ArcFlowPidPattern = new Regex(@"^ArcFlow-(\d+)-[0-9a-fA-F]+\z", RegexOptions.IgnoreCase);
        private static readonly Regex[] SmartZipPidPatterns =
        {
            new Regex(@"^SmartZip-(\d+)-\d+-\d+\z", RegexOptions.IgnoreCase),
            new Regex(@"^SmartZip-split-(\d+)-\d+-\d+\z", RegexOptions.IgnoreCase),
            new Regex(@"^SmartZip-nested-[A-Za-z0-9_]+-(\d+)-\d+-\d+\z", RegexOptions.IgnoreCase),
            new Regex(@"^SmartZip-(?:archive|extract|open|pass)-(\d+)-\d+\z", RegexOptions.IgnoreCase)
        };
        private static readonly Regex SmartZipNoPidPattern = new Regex(@"^SmartZip-\d+-\d+\z", RegexOptions.IgnoreCase);
        private static readonly Regex SzRootPattern = new Regex(@"^SZ_\d{14}_(\d+)_\d+\z", RegexOptions.IgnoreCase);

        public static MaintenanceResult RunStartup(string appDir)
        {
            var result = new MaintenanceResult();
            try
            {
                result.OldBackupsRemoved = CleanOldBackups(appDir, BackupKeep);
            }
            catch (Exception ex) { result.Errors.Add("清理旧备份失败：" + ex.Message); }
            try
            {
                result.StaleTempRemoved = CleanupStaleTempDirs(Path.GetTempPath(), DefaultProcessExists, DetectOtherArcFlowProcess(),
                    DateTime.UtcNow, Process.GetCurrentProcess().Id);
            }
            catch (Exception ex) { result.Errors.Add("清理临时目录失败：" + ex.Message); }
            try
            {
                result.PreviewTempRemoved = CleanupPreviewCacheTemp();
            }
            catch (Exception ex) { result.Errors.Add("清理预览缓存临时文件失败：" + ex.Message); }
            return result;
        }

        public static int CleanOldBackups(string appDir, int keep = BackupKeep)
        {
            if (string.IsNullOrEmpty(appDir) || !Directory.Exists(appDir)) return 0;
            if (keep < 0) keep = 0;
            var removed = 0;
            foreach (var matcher in new[] { BackupUpdatePattern, BackupBeforePattern })
            {
                var items = new List<KeyValuePair<string, DateTime>>();
                foreach (var dir in SafeDirectories(appDir))
                {
                    var name = Path.GetFileName(dir);
                    if (!matcher.IsMatch(name)) continue;
                    try { items.Add(new KeyValuePair<string, DateTime>(dir, Directory.GetLastWriteTimeUtc(dir))); }
                    catch { }
                }
                items = items.OrderByDescending(p => p.Value).ToList();
                for (var i = keep; i < items.Count; i++)
                {
                    try
                    {
                        if ((File.GetAttributes(items[i].Key) & FileAttributes.ReparsePoint) != 0) continue;
                        Directory.Delete(items[i].Key, true);
                        removed++;
                    }
                    catch { }
                }
            }
            return removed;
        }

        public static int CleanupStaleTempDirs(string tempBase, Func<int, bool> processExists,
            bool otherArcFlowRunning, DateTime utcNow, int currentPid = 0)
        {
            if (string.IsNullOrEmpty(tempBase) || !Directory.Exists(tempBase)) return 0;
            processExists = processExists ?? DefaultProcessExists;
            var removed = 0;
            var legacyCutoff = utcNow.AddMinutes(-LegacyNoPidTimeoutMinutes);
            var staleCutoff = utcNow.AddDays(-StaleTempTimeoutDays);
            foreach (var dir in SafeDirectories(tempBase))
            {
                var name = Path.GetFileName(dir);
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                    var modified = Directory.GetLastWriteTimeUtc(dir);
                    if (ArcFlowOrphanPattern.IsMatch(name))
                    {
                        // ArcFlow-<16hex> 不再带 PID：只有确认没有其他 ArcFlow 进程在跑，
                        // 或目录已超过最长保留期时，才视为崩溃/异常退出遗留。
                        if (otherArcFlowRunning && modified >= staleCutoff) continue;
                        if (modified > utcNow.AddMinutes(1) && !otherArcFlowRunning) continue;
                        if (TryDeleteDirectory(dir)) removed++;
                        continue;
                    }
                    int pid;
                    var pidMatch = ArcFlowPidPattern.Match(name);
                    if (pidMatch.Success && int.TryParse(pidMatch.Groups[1].Value, out pid))
                    {
                        if (pid <= 0 || pid == currentPid || processExists(pid)) continue;
                        if (TryDeleteDirectory(dir)) removed++;
                        continue;
                    }
                    var smartZipPid = false;
                    foreach (var pattern in SmartZipPidPatterns)
                    {
                        pidMatch = pattern.Match(name);
                        if (!pidMatch.Success) continue;
                        smartZipPid = true;
                        if (int.TryParse(pidMatch.Groups[1].Value, out pid)
                            && pid > 0 && pid != currentPid && !processExists(pid)
                            && TryDeleteDirectory(dir)) removed++;
                        break;
                    }
                    if (smartZipPid) continue;
                    if (SmartZipNoPidPattern.IsMatch(name))
                    {
                        if (modified < legacyCutoff && TryDeleteDirectory(dir)) removed++;
                        continue;
                    }
                    pidMatch = SzRootPattern.Match(name);
                    if (pidMatch.Success && int.TryParse(pidMatch.Groups[1].Value, out pid))
                    {
                        if (pid > 0 && processExists(pid)) continue;
                        if (modified < staleCutoff && TryDeleteDirectory(dir)) removed++;
                    }
                }
                catch { }
            }
            try
            {
                using (var workspace = new PreviewWorkspace(tempBase))
                    workspace.Reap(utcNow);
            }
            catch { }
            return removed;
        }

        public static int CleanupPreviewCacheTemp()
        {
            try { return new PreviewCacheService().CleanupTemp(true); }
            catch { return 0; }
        }

        private static IEnumerable<string> SafeDirectories(string root)
        {
            try { return Directory.GetDirectories(root); }
            catch { return new string[0]; }
        }

        private static bool TryDeleteDirectory(string path)
        {
            try
            {
                OutputCommit.Clean(path);
                return !Directory.Exists(path);
            }
            catch { return false; }
        }

        public static bool DefaultProcessExists(int pid)
        {
            if (pid <= 0) return false;
            try
            {
                var process = Process.GetProcessById(pid);
                return !process.HasExited;
            }
            catch (ArgumentException) { return false; }
            catch { return true; }
        }

        public static bool DetectOtherArcFlowProcess()
        {
            try
            {
                var current = Process.GetCurrentProcess().Id;
                foreach (var name in new[] { "ArcFlow", "ArcFlow.Settings" })
                {
                    foreach (var process in Process.GetProcessesByName(name))
                    {
                        try
                        {
                            if (process.Id != current) return true;
                        }
                        catch { }
                        finally { try { process.Dispose(); } catch { } }
                    }
                }
            }
            catch { }
            return false;
        }
    }
}
