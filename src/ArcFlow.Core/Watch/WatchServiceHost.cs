using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Flow;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Pipeline;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Watch
{
    public enum WatchHostState { Stopped, Starting, Running, Paused, Stopping, Disposed }

    // 同一线程持有和释放互斥量，独占监听器、配置版本及扫描。调用线程只投递请求。
    public sealed class WatchServiceHost : IDisposable
    {
        private readonly WatchServiceCore core;
        private readonly WatchStateStore store;
        private readonly string mutexName;
        private readonly bool registerOwner;
        private readonly bool claimGlobalOwnership;
        private readonly ILegacyWatcherControl legacyControl;
        private readonly object gate = new object();
        private readonly AutoResetEvent wake = new AutoResetEvent(false);
        private readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        private readonly HashSet<string> dirty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private Thread thread;
        private volatile WatchHostState state;
        private bool disposed, fullScan, rebuild, degradedMode, refreshRequested;
        private EventWaitHandle remoteStop, remoteRefresh, live, stopped;

        private const int FailureBackoffFirstMs = 3000;
        private const int FailureBackoffSecondMs = 6000;
        private const int FailureBackoffThirdMs = 12000;
        private const int FailureBackoffMaxMs = 15000;

        public WatchHostState State { get { return state; } }
        public bool Paused { get { return state == WatchHostState.Paused; } }
        public bool IsRunning { get { return state == WatchHostState.Running || Paused; } }
        public bool AutoCopyEnabled { get { return core.Config.GetBool("copyTo", false); } }
        public long AppliedVersion { get { return core.AppliedVersion; } }
        public WatchStateStore Store { get { return store; } }
        public string CurrentSource { get { return core.CurrentSource; } }
        public ConfigSnapshot CurrentConfig { get { return core.Config; } }
        public Action<PipelineProgress> InteractiveProgress
        {
            get { return core.InteractiveProgress; }
            set { core.InteractiveProgress = value; }
        }
        public Func<PasswordPromptRequest, string> PasswordPrompt
        {
            get { return core.PasswordPrompt; }
            set { core.PasswordPrompt = value; }
        }
        public Func<VaultUnlockRequest, VaultCredential> VaultUnlock
        {
            get { return core.VaultUnlock; }
            set { core.VaultUnlock = value; }
        }
        public Func<bool> InteractiveCancelled
        {
            get { return core.InteractiveCancelled; }
            set { core.InteractiveCancelled = value; }
        }
        public Action InteractiveBegin
        {
            get { return core.InteractiveBegin; }
            set { core.InteractiveBegin = value; }
        }
        public Action InteractiveEnd
        {
            get { return core.InteractiveEnd; }
            set { core.InteractiveEnd = value; }
        }
        public void PromptLater(IEnumerable<string> paths)
        {
            core.PromptLater(paths);
            RequestScan();
        }
        public void QueuePromptExtract(IEnumerable<string> paths)
        {
            core.QueuePromptExtract(paths);
            RequestScan();
        }
        public event Action<WatchNotification> Notification
        {
            add { core.Notification += value; }
            remove { core.Notification -= value; }
        }

        public WatchServiceHost(ConfigSnapshot config, string dataDir, string sevenZipExe, string mutexName = null, bool registerOwner = true)
            : this(config, dataDir, sevenZipExe, mutexName, registerOwner, ExtractionService.Extract, null) { }

        public WatchServiceHost(ConfigSnapshot config, string dataDir, string sevenZipExe, string mutexName,
            bool registerOwner, Func<ExtractionRequest, ExtractionResult> extract, ILegacyWatcherControl legacyControl = null)
        {
            this.mutexName = string.IsNullOrEmpty(mutexName) ? WatchOwnership.MutexName : mutexName;
            this.registerOwner = registerOwner;
            this.claimGlobalOwnership = registerOwner && string.Equals(this.mutexName, WatchOwnership.MutexName,
                StringComparison.OrdinalIgnoreCase);
            this.legacyControl = legacyControl;
            core = new WatchServiceCore(config, dataDir, sevenZipExe, extract);
            if (this.claimGlobalOwnership) core.SharedExtractionLock = ExtractionService.LockName;
            core.StopRequested = IsStopping;
            core.Paused = () => Paused;
            store = core.Store;
        }

        public void SetAutoCopy(string iniPath, string appDir, bool enabled)
        {
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException("WatchServiceHost");
                if (!IsRunning) throw new InvalidOperationException("监视未运行");
            }
            var service = ConfigService.Open(iniPath, new ConfigOptions(appDir, true, ProductInfo.ConfigRevision));
            service.Set("copyTo", enabled ? "1" : "0");
            RequestRefresh();
        }

        public void SetPaused(bool value)
        {
            lock (gate)
            {
                if (!IsRunning || disposed) return;
                state = value ? WatchHostState.Paused : WatchHostState.Running;
                fullScan = true;
                wake.Set();
            }
        }

        public bool Start()
        {
            lock (gate)
            {
                if (disposed) return false;
                if (state == WatchHostState.Stopped)
                {
                    fullScan = true;
                    dirty.Clear();
                    state = WatchHostState.Starting;
                    thread = new Thread(Run) { IsBackground = true, Name = "ArcFlow.Watch" };
                    try { thread.Start(); }
                    catch { state = WatchHostState.Stopped; thread = null; throw; }
                }
                while (state == WatchHostState.Starting) Monitor.Wait(gate);
                return IsRunning;
            }
        }

        public void RequestRefresh() { RequestScan(); }
        public void ScanOnceNow() { RequestScan(); }

        public void RequestScan()
        {
            lock (gate)
            {
                if (!IsRunning || disposed) return;
                fullScan = true;
                refreshRequested = true;
                wake.Set();
            }
        }

        private void Changed(string path, bool mayBeDirectory = false)
        {
            var isDirectory = mayBeDirectory && Directory.Exists(path);
            lock (gate)
            {
                if (state != WatchHostState.Running || fullScan) return;
                // ArcFlow 自己的输出暂存目录不是下载内容，忽略其事件以免扫描自身产物。
                if (WatchStateStore.IsArcFlowStagingPath(path)) return;
                try
                {
                    if (dirty.Count >= 1024) fullScan = true;
                    else
                    {
                        dirty.Add(Path.GetDirectoryName(path));
                        if (isDirectory) dirty.Add(path);
                    }
                }
                catch (ArgumentException) { fullScan = true; }
                catch (PathTooLongException) { fullScan = true; }
                wake.Set();
            }
        }

        private void WatcherError(object sender, ErrorEventArgs args)
        {
            lock (gate)
            {
                if (!IsRunning) return;
                rebuild = fullScan = true;
                wake.Set();
            }
        }

        private bool IsStopping()
        {
            if (state == WatchHostState.Stopping || state == WatchHostState.Disposed) return true;
            if (remoteStop == null || !remoteStop.WaitOne(0)) return false;
            RequestStop();
            return true;
        }

        private static EventWaitHandle OpenChannel(WatchOwnerInfo owner, string action, EventResetMode mode)
        {
            bool created;
            var handle = new EventWaitHandle(false, mode, WatchOwnership.Channel(owner, action), out created);
            if (created) return handle;
            handle.Dispose();
            throw new IOException("监视控制通道已存在");
        }

        private void Register(WatchOwnerInfo owner)
        {
            remoteStop = OpenChannel(owner, "Stop", EventResetMode.ManualReset);
            remoteRefresh = OpenChannel(owner, "Refresh", EventResetMode.AutoReset);
            stopped = OpenChannel(owner, "Stopped", EventResetMode.ManualReset);
            live = OpenChannel(owner, "Live", EventResetMode.ManualReset);
            live.Set();
            if (!WatchOwnership.Publish(owner, ProductInfo.Release, ProductInfo.ConfigRevision))
                throw new IOException("无法登记监视实例");
        }

        private void Run()
        {
            var acquired = false;
            var legacyAcquired = false;
            var published = false;
            Mutex mutex = null;
            Mutex legacyMutex = null;
            var traceReason = "监听已停止";
            try
            {
                mutex = new Mutex(false, mutexName);
                if (claimGlobalOwnership)
                {
                    string claimFailure;
                    string claimNote;
                    if (!ClaimGlobalOwnership(mutex, out legacyMutex, out legacyAcquired, out claimFailure, out claimNote))
                    {
                        if (!string.IsNullOrEmpty(claimFailure))
                        {
                            try { store.Log(claimFailure); } catch { }
                        }
                        return;
                    }
                    acquired = true;
                    if (!string.IsNullOrEmpty(claimNote)) store.Log(claimNote);
                }
                else
                {
                    try { acquired = mutex.WaitOne(0); }
                    catch (AbandonedMutexException) { acquired = true; }
                }
                if (!acquired || IsStopping()) return;
                core.RefreshConfig();
                if (!core.Enabled || store.EnsureDir() == "") return;
                core.FlowTrace.Begin(core.Config);
                core.FlowTrace.SetStep("watch-startup", "执行中");
                store.EnsureRecordsMigrated();
                store.ClearProgress();
                SetupWatchers();
                store.WritePid();
                if (registerOwner)
                {
                    Register(WatchOwnership.NewOwner());
                    published = true;
                }
                store.Log("目录监视已启动");
                core.FlowTrace.SetStep("watch-startup", "完成");
                core.FlowTrace.SetStep("watch-settings", "执行中");
                core.FlowTrace.SetStep("watch-settings", "完成");
                core.FlowTrace.SetStep("watch-loop", "执行中");
                lock (gate)
                {
                    if (state != WatchHostState.Starting) return;
                    state = WatchHostState.Running;
                    Monitor.PulseAll(gate);
                }
                core.NotifyStartup();
                Loop();
                core.FlowTrace.SetStep("watch-loop", "完成");
                core.FlowTrace.SetStep("watch-cleanup", "回溯中");
                core.FlowTrace.SetStep("watch-cleanup", "回溯完成");
            }
            catch (Exception ex)
            {
                traceReason = "监听异常：" + ex.Message;
                if (acquired) store.Log("监视异常：" + ex.Message);
            }
            finally
            {
                if (core.FlowTrace.StatusOf("watch-loop") != "")
                {
                    core.FlowTrace.SetStep("watch-loop", "完成");
                    core.FlowTrace.SetStep("watch-cleanup", "回溯中");
                    core.FlowTrace.SetStep("watch-cleanup", "回溯完成");
                }
                core.FlowTrace.Stop(traceReason);
                lock (gate) state = WatchHostState.Stopping;
                if (acquired)
                {
                    CloseWatchers();
                    store.ClearProgress();
                    try { if (File.Exists(store.ModePath)) File.Delete(store.ModePath); } catch { }
                    using (var process = Process.GetCurrentProcess())
                    {
                        if (store.ReadPid() == process.Id) WatchOwnership.ClearGlobalPid(store.DataDir, process.Id);
                        if (published) WatchOwnership.ClearOwner(process.Id);
                    }
                    if (live != null) live.Reset();
                    store.Log("目录监视已停止");
                    if (legacyAcquired && legacyMutex != null)
                    {
                        try { legacyMutex.ReleaseMutex(); } catch { }
                        legacyAcquired = false;
                    }
                    mutex.ReleaseMutex();
                }
                if (mutex != null) mutex.Dispose();
                if (legacyMutex != null)
                {
                    if (legacyAcquired)
                        try { legacyMutex.ReleaseMutex(); } catch { }
                    legacyMutex.Dispose();
                }
                if (stopped != null) stopped.Set();
                foreach (var signal in new[] { remoteStop, remoteRefresh, live, stopped })
                    if (signal != null) signal.Dispose();
                remoteStop = remoteRefresh = live = stopped = null;
                lock (gate)
                {
                    state = disposed ? WatchHostState.Disposed : WatchHostState.Stopped;
                    thread = null;
                    if (disposed) wake.Dispose();
                    Monitor.PulseAll(gate);
                }
            }
        }

        private static bool TryAcquireMutex(Mutex mutex, int timeoutMilliseconds, out bool acquired)
        {
            acquired = false;
            try { acquired = mutex.WaitOne(timeoutMilliseconds); }
            catch (AbandonedMutexException) { acquired = true; }
            return acquired;
        }

        private static void ReleaseMutexQuietly(Mutex mutex, bool acquired)
        {
            if (mutex == null) return;
            if (acquired)
                try { mutex.ReleaseMutex(); } catch { }
            try { mutex.Dispose(); } catch { }
        }

        /// <summary>
        /// 在仲裁互斥量内取得全局监视所有权：较新 ArcFlow 或 ArcFlow 品牌可停止旧版/旧品牌 watcher 并接管；
        /// 同版本或更新版本正在运行时直接退出，不产生双 watcher。全程不按进程名批量杀进程。
        /// </summary>
        private bool ClaimGlobalOwnership(Mutex mainMutex, out Mutex legacyMutex, out bool legacyAcquired,
            out string failure, out string note)
        {
            legacyMutex = null;
            legacyAcquired = false;
            failure = "";
            note = "";
            Mutex arbiter = null;
            var arbiterAcquired = false;
            Mutex legacyArbiter = null;
            var legacyArbiterAcquired = false;
            try
            {
                arbiter = new Mutex(false, WatchOwnership.ArbiterMutexName);
                if (!TryAcquireMutex(arbiter, 15000, out arbiterAcquired) || !arbiterAcquired)
                {
                    failure = "无法取得下载监视仲裁锁（busy），本实例不重复启动";
                    return false;
                }
                legacyArbiter = new Mutex(false, WatchOwnership.LegacySmartZipArbiterMutexName);
                // 旧版 SmartZip 只在启动瞬间持有其仲裁锁；等待它完成启动判定，避免同时接管/被接管。
                TryAcquireMutex(legacyArbiter, 15000, out legacyArbiterAcquired);

                var currentPid = Process.GetCurrentProcess().Id;
                var owner = WatchOwnership.CurrentOwner();
                if (owner != null && owner.Pid == currentPid) owner = null;
                if (owner != null)
                {
                    var comparison = WatchOwnership.CompareOwnership(ProductInfo.Release, ProductInfo.ConfigRevision, owner);
                    if (comparison <= 0)
                    {
                        failure = "已有相同或更新版本的下载监视在运行（" + WatchOwnership.OwnerText(owner) + "），本实例不重复启动";
                        return false;
                    }
                    if (!WatchOwnership.StopForTakeOver(owner, legacyControl, 3000))
                    {
                        failure = "无法停止旧版/其他安装的下载监视（" + WatchOwnership.OwnerText(owner) + "），本实例不重复启动";
                        return false;
                    }
                    var deadline = DateTime.UtcNow.AddMilliseconds(3000);
                    while (DateTime.UtcNow < deadline)
                    {
                        var remaining = WatchOwnership.CurrentOwner();
                        if (remaining == null || remaining.Pid != owner.Pid) break;
                        Thread.Sleep(50);
                    }
                    note = "已停止旧监视实例（" + WatchOwnership.OwnerText(owner) + "）并接管";
                }

                // 同时持有旧版互斥量，防止旧 SmartZip 在本进程运行期间再次启动形成双 watcher。
                legacyMutex = new Mutex(false, WatchOwnership.LegacySmartZipMutexName);
                var legacyDeadline = DateTime.UtcNow.AddMilliseconds(3000);
                while (true)
                {
                    TryAcquireMutex(legacyMutex, 0, out legacyAcquired);
                    if (legacyAcquired) break;
                    if (DateTime.UtcNow >= legacyDeadline)
                    {
                        failure = "旧版或相同监视实例仍持有监视互斥量，本实例不重复启动";
                        return false;
                    }
                    Thread.Sleep(50);
                }
                bool mainAcquired;
                TryAcquireMutex(mainMutex, 0, out mainAcquired);
                if (!mainAcquired)
                {
                    failure = "监视互斥量已被相同或更新版本持有，本实例不重复启动";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                failure = "取得下载监视所有权失败：" + ex.Message;
                return false;
            }
            finally
            {
                if (legacyArbiterAcquired) ReleaseMutexQuietly(legacyArbiter, true);
                else ReleaseMutexQuietly(legacyArbiter, false);
                ReleaseMutexQuietly(arbiter, arbiterAcquired);
            }
        }

        private void Loop()
        {
            var wait = registerOwner ? new WaitHandle[] { wake, remoteStop, remoteRefresh } : new WaitHandle[] { wake };
            var poll = DateTime.MinValue;
            var version = AppliedVersion;
            var failures = 0;
            while (!IsStopping())
            {
                try
                {
                    core.RefreshConfig();
                    if (!core.Enabled) return;
                    var now = DateTime.UtcNow;
                    bool full, reset;
                    List<string> changed;
                    lock (gate)
                    {
                        reset = rebuild || version != AppliedVersion || (degradedMode && now >= poll);
                        full = fullScan || reset || now >= poll;
                        fullScan = rebuild = false;
                        changed = new List<string>(dirty);
                        dirty.Clear();
                    }
                    if (reset) SetupWatchers();
                    version = AppliedVersion;
                    if (full) poll = now.AddSeconds(WatchStateStore.ClampWatchSeconds(core.Config.Get("watchInterval")));
                    if (state == WatchHostState.Running)
                    {
                        if (!full) changed.AddRange(core.DueDirectories(now));
                        if (full || changed.Count != 0) core.Scan(DateTime.Now, full ? null : changed);
                        if (core.RefreshNeeded) { RequestRefresh(); continue; }
                    }
                    failures = 0;
                }
                catch (Exception ex)
                {
                    store.Log("监视异常：" + ex.Message);
                    failures++;
                    var backoff = FailureBackoffMs(failures);
                    var deadline = DateTime.UtcNow.AddMilliseconds(backoff);
                    lock (gate)
                    {
                        fullScan = true;
                        refreshRequested = false;
                    }
                    // 配置或状态暂时不可读时按退避周期重试，不自行 Set wake，
                    // 否则失败的 catch 会立即再次唤醒自己形成忙循环与日志刷屏。
                    while (!IsStopping())
                    {
                        var remaining = (int)Math.Max(0, (deadline - DateTime.UtcNow).TotalMilliseconds);
                        if (remaining <= 0) break;
                        var caught = WaitHandle.WaitAny(wait, remaining);
                        if (caught == 1) break;
                        if (caught == 2) break;
                        if (caught == 0)
                        {
                            bool retryNow;
                            lock (gate)
                            {
                                retryNow = refreshRequested;
                                refreshRequested = false;
                            }
                            // 等待期间的手动刷新/扫描可立即重试；普通文件事件不打断退避。
                            if (retryNow) break;
                        }
                    }
                    continue;
                }
                if (IsStopping()) break;
                var delay = Math.Max(0, (int)(poll - DateTime.UtcNow).TotalMilliseconds);
                if (!Paused) delay = core.NextDelay(delay);
                core.FlowTrace.SetStep("watch-wait", "执行中");
                var signal = WaitHandle.WaitAny(wait, delay);
                core.FlowTrace.SetStep("watch-wait", "完成");
                if (signal == 2) RequestRefresh();
                // 合并突发写入；兜底轮询的截止时间与增量事件独立。
                if (signal == 0 && !IsStopping()) Thread.Sleep(80);
            }
        }

        private static int FailureBackoffMs(int failures)
        {
            if (failures <= 1) return FailureBackoffFirstMs;
            if (failures == 2) return FailureBackoffSecondMs;
            if (failures == 3) return FailureBackoffThirdMs;
            return FailureBackoffMaxMs;
        }

        private void CloseWatchers()
        {
            foreach (var watcher in watchers)
                try { watcher.Dispose(); } catch { }
            watchers.Clear();
        }

        private void SetupWatchers()
        {
            core.FlowTrace.SetStep("watch-notify-sync", "执行中");
            CloseWatchers();
            var dirs = core.WatchDirs;
            var recursive = core.Config.GetBool("watchRecursive", true);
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
                FileSystemWatcher watcher = null;
                try
                {
                    watcher = new FileSystemWatcher(dir)
                    {
                        IncludeSubdirectories = recursive,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                        EnableRaisingEvents = false
                    };
                    watcher.Created += (s, e) => Changed(e.FullPath, true);
                    watcher.Changed += (s, e) => Changed(e.FullPath);
                    watcher.Renamed += (s, e) => { Changed(e.OldFullPath); Changed(e.FullPath, true); };
                    watcher.Deleted += (s, e) => Changed(e.FullPath);
                    watcher.Error += WatcherError;
                    watcher.EnableRaisingEvents = true;
                    watchers.Add(watcher);
                    realtime++;
                }
                catch
                {
                    if (watcher != null) watcher.Dispose();
                    polling++;
                    degraded.Add(dir);
                }
            }
            degradedMode = polling != 0;
            string mode;
            if (realtime > 0 && polling > 0) mode = "mixed";
            else if (realtime > 0) mode = "realtime";
            else mode = "polling";
            var sb = new StringBuilder();
            sb.Append("mode=").Append(mode).Append('\n');
            sb.Append("realtime=").Append(realtime).Append('\n');
            sb.Append("polling=").Append(polling).Append('\n');
            sb.Append("version=").Append(AppliedVersion).Append('\n');
            var encoded = new List<string>();
            foreach (var dir in degraded) encoded.Add(CacheCodec.Encode(dir));
            sb.Append("degraded=").Append(string.Join("|", encoded.ToArray())).Append('\n');
            try { WatchStateStore.WatchWriteTextAtomic(store.ModePath, sb.ToString()); } catch { }
            core.FlowTrace.SetStep("watch-notify-sync", "完成");
        }

        public void RequestStop()
        {
            lock (gate)
            {
                if (state == WatchHostState.Stopped || state == WatchHostState.Disposed) return;
                state = WatchHostState.Stopping;
                wake.Set();
                Monitor.PulseAll(gate);
            }
        }

        public bool TryStop(int milliseconds)
        {
            Thread worker;
            lock (gate) { RequestStop(); worker = thread; }
            return worker == null || (worker != Thread.CurrentThread && worker.Join(milliseconds));
        }

        public void Stop() { TryStop(Timeout.Infinite); }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                if (thread == null)
                {
                    state = WatchHostState.Disposed;
                    wake.Dispose();
                    return;
                }
            }
            Stop();
        }
    }
}
