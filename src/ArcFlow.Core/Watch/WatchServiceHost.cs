using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using ArcFlow.Core.Config;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Watch
{
    /// <summary>
    /// 下载监视常驻循环：持有单实例互斥量、监视模式文件、实时文件事件与轮询扫描。
    /// 所有运行状态归本实例；停止时清理 PID/模式/进度并释放互斥量。
    /// </summary>
    public sealed class WatchServiceHost : IDisposable
    {
        private readonly WatchServiceCore core;
        private readonly WatchStateStore store;
        private readonly ConfigSnapshot config;
        private readonly string mutexName;
        private readonly bool registerOwner;
        private readonly ManualResetEventSlim wake = new ManualResetEventSlim(false);
        private readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        private Thread thread;
        private Mutex mutex;
        private volatile bool stopping;
        private volatile bool paused;
        private bool started;
        private bool ownsOwner;

        public bool Paused { get { return paused; } }

        public bool AutoCopyEnabled { get { return core.Config.GetBool("copyTo", false); } }

        public void SetAutoCopy(string iniPath, string appDir, bool enabled)
        {
            var service = ConfigService.Open(iniPath, new ConfigOptions(appDir, true, 174));
            service.Set("copyTo", enabled ? "1" : "0");
            core.Config = service.Snapshot();
        }

        public void SetPaused(bool value)
        {
            paused = value;
            if (!value) wake.Set();
        }

        public WatchServiceHost(ConfigSnapshot config, string dataDir, string sevenZipExe, string mutexName = null, bool registerOwner = true)
        {
            this.config = config;
            this.mutexName = string.IsNullOrEmpty(mutexName) ? WatchOwnership.MutexName : mutexName;
            this.registerOwner = registerOwner;
            core = new WatchServiceCore(config, dataDir, sevenZipExe);
            store = core.Store;
        }

        public WatchStateStore Store { get { return store; } }
        public bool IsRunning { get { return started && !stopping; } }

        public bool Start()
        {
            if (started) return true;
            try
            {
                bool created;
                mutex = new Mutex(true, mutexName, out created);
                if (!created)
                {
                    try { mutex.Dispose(); } catch { }
                    mutex = null;
                    store.Log("已有其他监视实例在运行，本实例不重复启动");
                    return false;
                }
            }
            catch
            {
                return false;
            }
            store.EnsureDir();
            store.EnsureRecordsMigrated();
            try { if (File.Exists(store.LogPath)) File.Delete(store.LogPath); } catch { }
            try { WatchOwnership.StopLegacyWatcher(); } catch { }
            store.WritePid();
            WriteModeFile();
            if (registerOwner)
            {
                try { WatchOwnership.WriteOwner("1.0.0", 174); ownsOwner = true; } catch { ownsOwner = false; }
            }
            store.Log("目录监视已启动");
            stopping = false;
            started = true;
            thread = new Thread(Loop) { IsBackground = true, Name = "ArcFlow.Watch" };
            thread.Start();
            return true;
        }

        public void RequestScan()
        {
            wake.Set();
        }

        public void ScanOnceNow()
        {
            try { core.ScanOnce(DateTime.Now); }
            catch (Exception ex) { store.Log("监视异常：" + ex.Message); }
        }

        private void Loop()
        {
            while (!stopping)
            {
                try
                {
                    if (!paused) core.ScanOnce(DateTime.Now);
                }
                catch (Exception ex)
                {
                    store.Log("监视异常：" + ex.Message);
                }
                int interval;
                int.TryParse(config.Get("watchInterval"), out interval);
                if (interval <= 0) interval = 15;
                if (interval < 3) interval = 3;
                if (interval > 3600) interval = 3600;
                var deadline = Environment.TickCount + interval * 1000;
                while (!stopping)
                {
                    var remaining = deadline - Environment.TickCount;
                    if (remaining <= 0) break;
                    var wait = Math.Min(remaining, 200);
                    if (wake.Wait(wait))
                    {
                        wake.Reset();
                        Thread.Sleep(150);
                        break;
                    }
                }
            }
        }

        private void SetupWatchers()
        {
            var dirs = WatchStateStore.WatchDirsFromConfig(config);
            var recursive = config.GetBool("watchRecursive", true);
            var realtime = 0;
            var polling = 0;
            var degraded = new List<string>();
            foreach (var dir in dirs)
            {
                if (!Directory.Exists(dir))
                {
                    polling++;
                    degraded.Add(dir);
                    continue;
                }
                if (WatchStateStore.IsNetworkPath(dir))
                {
                    polling++;
                    degraded.Add(dir);
                    continue;
                }
                try
                {
                    var watcher = new FileSystemWatcher(dir)
                    {
                        IncludeSubdirectories = recursive,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                        EnableRaisingEvents = true
                    };
                    watcher.Created += (s, e) => RequestScan();
                    watcher.Changed += (s, e) => RequestScan();
                    watcher.Renamed += (s, e) => RequestScan();
                    watcher.Deleted += (s, e) => RequestScan();
                    watcher.Error += (s, e) => RequestScan();
                    watchers.Add(watcher);
                    realtime++;
                }
                catch
                {
                    polling++;
                    degraded.Add(dir);
                }
            }
            string mode;
            if (realtime > 0 && polling > 0) mode = "mixed";
            else if (realtime > 0) mode = "realtime";
            else mode = "polling";
            var sb = new StringBuilder();
            sb.Append("mode=").Append(mode).Append('\n');
            sb.Append("realtime=").Append(realtime).Append('\n');
            sb.Append("polling=").Append(polling).Append('\n');
            var encoded = new List<string>();
            foreach (var dir in degraded) encoded.Add(CacheCodec.Encode(dir));
            sb.Append("degraded=").Append(string.Join("|", encoded.ToArray())).Append('\n');
            try { WatchStateStore.WatchWriteTextAtomic(store.ModePath, sb.ToString()); } catch { }
        }

        private void WriteModeFile()
        {
            SetupWatchers();
        }

        public void Stop()
        {
            if (!started) return;
            stopping = true;
            wake.Set();
            try { if (thread != null && thread.IsAlive) thread.Join(3000); } catch { }
            foreach (var watcher in watchers)
            {
                try { watcher.EnableRaisingEvents = false; watcher.Dispose(); } catch { }
            }
            watchers.Clear();
            store.ClearProgress();
            try { if (File.Exists(store.PidPath)) File.Delete(store.PidPath); } catch { }
            if (ownsOwner)
            {
                WatchOwnership.ClearOwner(System.Diagnostics.Process.GetCurrentProcess().Id);
                ownsOwner = false;
            }
            try
            {
                if (mutex != null)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                    mutex.Dispose();
                }
            }
            catch { }
            mutex = null;
            started = false;
            store.Log("目录监视已停止");
        }

        public void Dispose()
        {
            Stop();
            wake.Dispose();
        }
    }
}
