using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using ArcFlow.Core;
using ArcFlow.Core.Cache;
using ArcFlow.Core.Config;
using ArcFlow.Core.Flow;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Shell;
using ArcFlow.Core.Tasks;
using ArcFlow.Core.Util;
using ArcFlow.Core.Watch;

namespace ArcFlow.Settings
{
    /// <summary>
    /// ArcFlow 独立设置窗口的本地宿主：把原 AHK SettingsPanel 的基础字段读写/状态消息迁到 C#，
    /// 直接连接 ArcFlow.Core；状态归本实例，不依赖全局 this。
    /// </summary>
    internal sealed class SettingsStandaloneHost
    {
        private readonly string appDir;
        private readonly string iniPath;
        private readonly Action<string[]> send;
        private readonly IRunKeyStore watchRunStore;
        private readonly Func<WatchOwnerInfo> watchOwnerReader;
        private readonly Func<WatchOwnerInfo, bool, int, bool> watchOwnerStopper;
        private readonly Func<WatchOwnerInfo, bool> watchRefresher;
        private readonly Action watchStarter;
        private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        private Task watchWork = Task.FromResult(0);
        private int watchGeneration;
        private bool started;
        private int taskGeneration;
        private readonly Dictionary<string, TaskLogEntry> taskRows = new Dictionary<string, TaskLogEntry>(StringComparer.Ordinal);
        private VaultCredential passwordGrant;
        private string pendingImportPath = "";
        private string[] pendingImportRows = new string[0];
        private bool pendingImportSkipHeader;
        private DispatcherTimer flowTimer;
        private readonly Dictionary<string, string> flowStateCache = new Dictionary<string, string>(StringComparer.Ordinal);

        public SettingsStandaloneHost(string appDir, Action<string[]> send)
            : this(appDir, send, null, null, null, null, null) { }

        public SettingsStandaloneHost(string appDir, Action<string[]> send, IRunKeyStore watchRunStore,
            Func<WatchOwnerInfo> watchOwnerReader = null,
            Func<WatchOwnerInfo, bool, int, bool> watchOwnerStopper = null,
            Action watchStarter = null,
            Func<WatchOwnerInfo, bool> watchRefresher = null)
        {
            this.appDir = appDir;
            this.iniPath = PathUtil.ConfigPath(appDir);
            this.send = send;
            this.watchRunStore = watchRunStore ?? new RegistryRunKeyStore();
            this.watchOwnerReader = watchOwnerReader ?? (() => WatchOwnership.CurrentOwner());
            this.watchOwnerStopper = watchOwnerStopper ?? StopWatchOwner;
            this.watchStarter = watchStarter ?? StartWatcherProcess;
            this.watchRefresher = watchRefresher ?? (owner => WatchOwnership.RequestRefresh(owner, appDir));
        }

        private ConfigSnapshot LoadSnapshot()
        {
            return OpenConfig().Snapshot();
        }

        private ConfigSnapshot LoadSnapshotReadOnly()
        {
            return File.Exists(iniPath)
                ? new ConfigSnapshot(iniPath, appDir, IniDocument.Load(iniPath).ToText())
                : new ConfigSnapshot(iniPath, appDir, "");
        }

        private ConfigService OpenConfig()
        {
            return ConfigService.Open(iniPath, new ConfigOptions(appDir, true, ProductInfo.ConfigRevision));
        }

        private void Emit(params string[] values)
        {
            send(values);
        }

        public void Start()
        {
            if (started) return;
            started = true;
            EnsureFlowTimer();
            Emit("settings-protocol", "2");
            var snapshot = LoadSnapshot();
            var repair = PasswordLibraryStore.RepairPasswordDatabase(iniPath, appDir);
            if (repair.Repaired) snapshot = LoadSnapshot();
            PublishSettings(snapshot, false);
            if (repair.Repaired)
                Emit("status", "已自动修复密码库，原文件已备份为 " + Path.GetFileName(repair.BackupPath) + "。");
        }

        private void EnsureFlowTimer()
        {
            if (flowTimer == null)
            {
                flowTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
                flowTimer.Tick += (sender, args) =>
                {
                    RenderTasks(true);
                    try { RefreshFlowState(false); }
                    catch { }
                };
            }
            if (!flowTimer.IsEnabled) flowTimer.Start();
        }

        /// <summary>向窗口推送三类配置链与最近运行状态；内容未变化时不重复发送。</summary>
        internal void RefreshFlowState(bool force)
        {
            ConfigSnapshot snapshot;
            try
            {
                // 只读当前配置文本，避免每秒触发配置迁移/写回或与保存操作争用配置锁。
                snapshot = File.Exists(iniPath)
                    ? new ConfigSnapshot(iniPath, appDir, IniDocument.Load(iniPath).ToText())
                    : new ConfigSnapshot(iniPath, appDir, "");
            }
            catch { snapshot = new ConfigSnapshot(iniPath, appDir, ""); }
            foreach (var kind in FlowTraceStore.KindList())
            {
                string configText;
                string liveText;
                try { configText = FlowTrace.Format(FlowConfigBuilder.Build(kind, snapshot)); }
                catch { configText = ""; }
                try { liveText = FlowTraceStore.Read(kind); }
                catch { liveText = ""; }
                var key = configText + "\n---LIVE---\n" + liveText;
                string previous;
                if (!force && flowStateCache.TryGetValue(kind, out previous) && previous == key) continue;
                flowStateCache[kind] = key;
                Emit("flow-state", kind, configText, liveText);
            }
        }

        private void PublishSettings(ConfigSnapshot snapshot, bool reload)
        {
            if (reload) Emit("reload-settings");
            foreach (var entry in ConfigSchema.Entries)
            {
                if (entry.Key == "lastPass" || entry.Key == "version") continue;
                Emit("setting", entry.Key, snapshot.Get(entry.Key));
            }
            foreach (var section in SettingsSaveRequest.RuleSections.Concat(new[] { "watchDirs", "passFiles" }))
                EmitRules(section, snapshot.GetList(section));
            var exe = Path.Combine(appDir, "ArcFlow.exe");
            Emit("meta", ProductInfo.Release, File.Exists(exe) ? File.GetLastWriteTime(exe).ToString("yyyy-MM-dd HH:mm") : "未知", appDir,
                File.Exists(Path.Combine(appDir, "log.txt")) ? "1" : "0",
                File.Exists(Path.Combine(appDir, "cmdLog.txt")) ? "1" : "0",
                exe, "");
            var menuLabels = GetMenuLabels(snapshot);
            EmitMenuLabels(snapshot);
            Emit("classic-menu-status", ShellMenuService.ClassicMenuActive() ? "1" : "0");
            EmitMenuState(menuLabels);
            Emit("update-status", "unavailable", "", "当前版本不提供自动更新或回滚，请到发布页手动下载。");
            RenderTasks();
            RefreshFlowState(true);
            QueueWatch(reload ? "apply" : "startup");
            Emit("ready");
        }

        private string[] GetMenuLabels(ConfigSnapshot snapshot)
        {
            var menuLabels = new string[ShellMenuService.Items.Count];
            for (var i = 0; i < ShellMenuService.Items.Count; i++)
            {
                menuLabels[i] = ShellMenuService.NormalizeLabel(snapshot.Get(ShellMenuService.Items[i].Key), i);
                if (Localization.Normalize(snapshot.Get("language")) == Localization.English)
                    menuLabels[i] = Localization.TranslateMenuName(menuLabels[i], i);
            }
            return menuLabels;
        }

        private void EmitMenuLabels(ConfigSnapshot snapshot)
        {
            var labels = GetMenuLabels(snapshot);
            var message = new List<string> { "menu-labels" };
            message.AddRange(labels);
            Emit(message.ToArray());
        }

        private void EmitMenuState(string[] menuLabels)
        {
            var context = ShellMenuService.ReadContextState();
            var contextMsg = new List<string> { "menu", "context" };
            foreach (var value in context) contextMsg.Add(value ? "1" : "0");
            Emit(contextMsg.ToArray());
            var sendto = ShellMenuService.ReadSendToState(menuLabels);
            var sendtoMsg = new List<string> { "menu", "sendto" };
            foreach (var value in sendto) sendtoMsg.Add(value ? "1" : "0");
            Emit(sendtoMsg.ToArray());
        }

        private void RegisterMenu(string[] data)
        {
            var kind = data.Length > 1 ? data[1] : "context";
            var selected = new bool[ShellMenuService.Items.Count];
            for (var i = 0; i < selected.Length && i + 2 < data.Length; i++)
                selected[i] = data[i + 2] == "1";
            var menuLabels = GetMenuLabels(LoadSnapshot());
            if (kind == "sendto")
            {
                ShellMenuService.RegisterSendTo(appDir, menuLabels, selected);
                var any = selected.Any(v => v);
                Emit("notice", (any ? "已注册" : "已删除") + "发送到菜单");
            }
            else
            {
                Emit("notice", ShellMenuService.RegisterContext(appDir, menuLabels, selected,
                    configuredIcon: LoadSnapshotReadOnly().ResolvePath("icon")));
            }
            EmitMenuState(menuLabels);
        }

        private DateTime lastLogWrite;
        private bool hadLiveTasks;

        private void RenderTasks(bool changedOnly = false)
        {
            var logPath = PathUtil.LogPath(appDir);
            var entries = new List<TaskLogEntry>();
            try
            {
                var live = LiveTask.Read(appDir);
                var modified = File.GetLastWriteTimeUtc(logPath);
                if (changedOnly && modified == lastLogWrite && !hadLiveTasks && live.Count == 0) return;
                if (File.Exists(logPath))
                {
                    var text = File.ReadAllText(logPath, System.Text.Encoding.UTF8);
                    foreach (var block in TaskLogWriter.SplitBlocks(text))
                    {
                        var entry = TaskLog.Parse(block);
                        if (entry == null) continue;
                        entry.Controllable = false;
                        entries.Add(entry);
                    }
                }
                var limit = Math.Max(1, LoadSnapshotReadOnly().GetInt("logMax", 100));
                if (entries.Count > limit) entries.RemoveRange(0, entries.Count - limit);
                entries.AddRange(live);
                hadLiveTasks = live.Count != 0;
                lastLogWrite = modified;
            }
            catch (Exception ex)
            {
                Emit("status", "读取任务日志失败，请重试。 " + ex.Message);
                return;
            }
            taskRows.Clear();
            var msg = new List<string> { "tasks", (++taskGeneration).ToString() };
            var index = 0;
            for (var i = entries.Count - 1; i >= 0; i--)
            {
                var entry = entries[i];
                var key = !string.IsNullOrEmpty(entry.Id) ? entry.Id : ("row-" + index);
                if (taskRows.ContainsKey(key)) key = key + "-" + index;
                taskRows[key] = entry;
                msg.Add(key);
                msg.Add(entry.Time ?? "");
                msg.Add(entry.File ?? "");
                msg.Add(TaskLog.ActionName(entry));
                msg.Add(entry.Controllable ? entry.Result + " " + TaskLog.FormatDuration(entry.TotalMs)
                    : string.IsNullOrEmpty(entry.Result) ? "成功" : entry.Result);
                msg.Add(entry.Sources != null ? entry.Sources.Count.ToString() : "0");
                msg.Add(ShellTaskRetry.Arguments(entry) != null ? "1" : "0");
                msg.Add(TaskLog.CanControlTask(entry) ? "1" : "0");
                msg.Add(entry.Result == "已暂停" ? "1" : "0");
                index++;
            }
            Emit(msg.ToArray());
        }

        private void HandleOpenTaskOutput(string key, string indexText)
        {
            TaskLogEntry entry;
            if (string.IsNullOrEmpty(key) || !taskRows.TryGetValue(key, out entry))
            {
                Emit("status", "这条任务记录已移出列表");
                return;
            }
            int index;
            if (!int.TryParse(indexText, out index) || index < 1 || index > entry.Outputs.Count)
                throw new InvalidOperationException("找不到该产物，请刷新任务列表。");
            var path = entry.Outputs[index - 1];
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                Emit("status", "产物已移动或删除：" + path);
                return;
            }
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }

        private void HandleCopyTaskPath(string key)
        {
            TaskLogEntry entry;
            if (string.IsNullOrEmpty(key) || !taskRows.TryGetValue(key, out entry))
            {
                Emit("status", "这条任务记录已移出列表");
                return;
            }
            var paths = entry.Outputs.Count > 0 ? entry.Outputs : entry.Sources;
            if (paths.Count == 0) return;
            var text = string.Join("\r\n", paths.ToArray());
            try { System.Windows.Clipboard.SetText(text); }
            catch (Exception ex)
            {
                Emit("status", "复制任务路径失败，请检查剪贴板后重试。 " + ex.Message);
                return;
            }
            Emit("status", entry.Outputs.Count > 0 ? "已复制产物路径" : "已复制源路径");
        }

        private void HandleRetryTask(string key)
        {
            TaskLogEntry entry;
            if (string.IsNullOrEmpty(key) || !taskRows.TryGetValue(key, out entry))
            {
                Emit("status", "这条任务记录已移出列表");
                return;
            }
            var arguments = ShellTaskRetry.Arguments(entry);
            if (arguments == null)
                throw new InvalidOperationException("这条任务缺少可安全重试的参数，请重新选择输入。");
            foreach (var path in entry.Sources)
                if (!File.Exists(path) && !Directory.Exists(path))
                    throw new InvalidOperationException("源文件或文件夹已不存在：" + path);
            RunTask(arguments, "已重新启动任务");
        }

        private void RunTask(string arguments, string status)
        {
            var exe = Path.Combine(appDir, "ArcFlow.exe");
            if (!File.Exists(exe)) throw new InvalidOperationException("找不到 ArcFlow.exe");
            var process = new Process {
                StartInfo = new ProcessStartInfo(exe, arguments) {
                    WorkingDirectory = appDir, UseShellExecute = false, CreateNoWindow = true
                }
            };
            process.Exited += (sender, e) =>
            {
                dispatcher.BeginInvoke(new Action(() =>
                {
                    using (process)
                    {
                        Emit("status", process.ExitCode == 0 ? "处理完成" : "处理未成功，退出码 " + process.ExitCode);
                        RenderTasks();
                    }
                }));
            };
            try
            {
                process.EnableRaisingEvents = true;
                if (!process.Start()) throw new InvalidOperationException("未能启动任务。");
            }
            catch { process.Dispose(); throw; }
            Emit("status", status);
        }

        private void HandleDetail(string key)
        {
            TaskLogEntry entry;
            if (!taskRows.TryGetValue(key ?? "", out entry))
            {
                Emit("status", "这条任务记录已移出列表");
                return;
            }
            var detail = "";
            var vaultProtected = false;
            try { vaultProtected = LoadSnapshotReadOnly().IsVaultProtected(); }
            catch { vaultProtected = false; }
            try { detail = TaskLog.ToText(new TaskLogPaths(), entry, null, true, vaultProtected); }
            catch { detail = entry.File ?? ""; }
            var message = new List<string> { "detail", taskGeneration.ToString(), key, detail,
                vaultProtected && TaskLog.CanRevealPassword(entry) ? "1" : "0" };
            if (entry.Outputs != null)
                foreach (var output in entry.Outputs) message.Add(output ?? "");
            Emit(message.ToArray());
            var siblings = string.IsNullOrEmpty(entry.Batch) ? new[] { entry } :
                taskRows.Values.Where(e => e.Batch == entry.Batch).OrderBy(e => e.Started).ToArray();
            var timing = entry.Timing ? "1" : "0";
            var total = entry.TotalMs;
            var stages = entry.Stages;
            if (siblings.Length > 1 || stages.Count == 0)
            {
                var start = siblings.Min(e => e.Submitted > 0 ? e.Submitted : e.Started);
                stages = new List<ArcFlow.Core.Tasks.TaskStage>();
                foreach (var sibling in siblings)
                {
                    var offset = Math.Max(0, (long)((sibling.Started - start) * 1000.0 / Stopwatch.Frequency));
                    var parent = stages.Count + 1;
                    stages.Add(new ArcFlow.Core.Tasks.TaskStage { Id = parent, Name = Path.GetFileName(sibling.File),
                        Kind = "task", StartMs = offset, DurMs = sibling.TotalMs,
                        Status = sibling.Controllable ? "run" : TaskLog.EntryTimingStatus(sibling) });
                    foreach (var step in sibling.Stages)
                        stages.Add(new ArcFlow.Core.Tasks.TaskStage { Id = stages.Count + 1, Parent = parent,
                            Name = step.Name, Kind = step.Kind, StartMs = offset + step.StartMs,
                            DurMs = step.DurMs, Status = step.Status });
                    total = Math.Max(total, offset + sibling.TotalMs);
                }
            }
            var timeline = new List<string>
            {
                "timeline", taskGeneration.ToString(), key, total.ToString(),
                (entry.Timing && total > 0) ? "1" : "0", timing, siblings.Length.ToString(),
                entry.PauseNote ? "1" : "0", entry.EndUnknown ? "1" : "0"
            };
            if (stages != null)
            {
                foreach (var stage in stages)
                {
                    timeline.Add(stage.Id.ToString());
                    timeline.Add(stage.Parent.ToString());
                    timeline.Add(stage.Name ?? "");
                    timeline.Add(stage.StartMs.ToString());
                    timeline.Add(stage.DurMs.ToString());
                    timeline.Add(stage.Status ?? "");
                    timeline.Add(stage.Kind ?? "");
                }
            }
            Emit(timeline.ToArray());
        }

        private void EmitRules(string messageKey, IEnumerable<string> values)
        {
            var msg = new List<string> { "rules", messageKey };
            foreach (var value in values)
            {
                msg.Add(value);
                msg.Add("0");
            }
            Emit(msg.ToArray());
        }

        // Serialize stop, maintenance and start without blocking the dispatcher.
        private void QueueWatch(string operation)
        {
            int generation = ++watchGeneration;
            Emit("watch-busy", operation == "startup" ? "正在读取监视状态…" : "正在核对监视配置…");
            watchWork = watchWork.ContinueWith(previous =>
            {
                string status;
                try { status = ApplyWatchSettings(LoadSnapshot(), operation); }
                catch (Exception ex) { status = "监视操作失败，请重试。 " + ex.Message; }
                dispatcher.BeginInvoke(new Action(() =>
                {
                    if (generation != watchGeneration) return;
                    Emit("watch-status", status);
                    Emit("watch-idle");
                }));
            }, TaskScheduler.Default);
        }

        // 定时状态刷新：只读快照并排在当前生命周期操作之后，不打断保存/重启/接管的回执。
        private void QueueWatchStatusPoll()
        {
            if (!watchWork.IsCompleted) return;
            var generation = watchGeneration;
            watchWork = watchWork.ContinueWith(previous =>
            {
                string status;
                try { status = ApplyWatchSettings(LoadSnapshotReadOnly(), "watch-status"); }
                catch { return; }
                dispatcher.BeginInvoke(new Action(() =>
                {
                    if (generation != watchGeneration) return;
                    Emit("watch-status", status);
                }));
            }, TaskScheduler.Default);
        }

        internal static bool OwnsWatcher(WatchOwnerInfo owner, string directory)
        {
            return owner != null && !owner.Legacy && string.Equals(owner.Exe,
                Path.Combine(Path.GetFullPath(directory), "ArcFlow.exe"), StringComparison.OrdinalIgnoreCase);
        }

        private string ApplyWatchSettings(ConfigSnapshot snapshot, string operation)
        {
            var enabled = snapshot.GetBool("watchEnabled", false);
            var dirs = WatchStateStore.WatchDirsFromConfig(snapshot);
            var run = enabled && dirs.Any(Directory.Exists);
            var maintenance = operation == "watch-clear" || operation == "watch-prune";
            var statusOnly = operation == "watch-status";
            var startup = operation == "startup";
            var store = CreateWatchStore(snapshot);
            var notes = new List<string>();
            var owner = watchOwnerReader();
            var sameInstallation = owner != null && OwnsWatcher(owner, appDir);
            var legacyBrand = owner != null && WatchOwnership.IsLegacySmartZipOwner(owner);
            var comparison = owner == null ? 1 : WatchOwnership.CompareOwnership(ProductInfo.Release, ProductInfo.ConfigRevision, owner);
            var ownerNewer = owner != null && !legacyBrand && comparison < 0;
            var canTakeOver = owner != null && (legacyBrand || comparison > 0);
            var canStop = owner != null && !ownerNewer;

            if (statusOnly)
                return BuildWatchStatus(snapshot, store, dirs, owner, notes);
            // 打开设置时只读检查：配置未启用/没有可用目录时不停止现有监视、不改写自启项。
            if (startup && !run)
                return BuildWatchStatus(snapshot, store, dirs, owner, notes);

            // startup 仅做只读检查；只有配置开启且当前没有监视实例时才按既有行为启动监视。
            // 禁用/未配置时不因打开设置而改写开机自启项。
            // 较新版本或另一安装的同版本监视已在运行时，保留其登录自启项，不由本版本覆盖。
            var ownerBlocksAutostart = owner != null && !sameInstallation && !canTakeOver;
            var skipAutostart = (startup && !run) || ownerBlocksAutostart;
            if (!skipAutostart)
            {
                try
                {
                    var exe = WatchAutoStart.ResolveWatcherExe(appDir);
                    var auto = WatchAutoStart.Sync(run, exe, watchRunStore);
                    if (!auto.Ok)
                        notes.Add(string.IsNullOrEmpty(auto.Error) ? "开机自启设置失败。" : auto.Error);
                    else if (auto.LegacyRemoved && !string.IsNullOrEmpty(auto.Message)) notes.Add(auto.Message);
                    else if (auto.LegacyConflict && !string.IsNullOrEmpty(auto.Message)) notes.Add(auto.Message);
                }
                catch (Exception ex)
                {
                    notes.Add("开机自启设置失败：" + ex.Message);
                }
            }

            if (startup && run && owner != null)
            {
                if (legacyBrand) notes.Add("检测到旧版 SmartZip 监视正在运行，保存设置或重新登录时将自动接管。");
                else if (ownerNewer) notes.Add("检测到较新的 ArcFlow 监视正在运行，本版本不重复启动。");
                return BuildWatchStatus(snapshot, store, dirs, owner, notes);
            }

            if (maintenance)
            {
                if (owner != null && !canStop)
                    return "较新的 ArcFlow 监视正在运行，本版本不停止该实例，也未清理监视记录。";
                if (owner != null)
                {
                    if (!watchOwnerStopper(owner, sameInstallation, 3000))
                        return NoteText(notes) + "尚未确认监视已停止，可能仍在处理任务。未清理记录或重启，请稍后重试。";
                    owner = null;
                }
                try { notes.Add(MaintainWatchState(store, operation == "watch-clear")); }
                catch (Exception ex) { notes.Add("清理监视记录失败，请重试。 " + ex.Message); }
            }

            if (!run)
            {
                if (owner != null)
                {
                    if (!canStop)
                    {
                        notes.Add("检测到较新的 ArcFlow 监视仍在运行，本版本不停止该实例。");
                        return BuildWatchStatus(snapshot, store, dirs, owner, notes);
                    }
                    if (!watchOwnerStopper(owner, sameInstallation, 3000))
                        return NoteText(notes) + "尚未确认监视已停止，可能仍在处理任务。请稍后重试。";
                    owner = null;
                    if (!startup) notes.Add("已停止下载监视。");
                }
                return BuildWatchStatus(snapshot, store, dirs, owner, notes);
            }

            var previousPid = 0;
            if (owner != null)
            {
                if (ownerNewer)
                {
                    notes.Add("检测到较新的 ArcFlow 监视正在运行，本版本不重复启动。");
                    return BuildWatchStatus(snapshot, store, dirs, owner, notes);
                }
                if (sameInstallation)
                {
                    if (operation != "watch-restart")
                    {
                        if (operation == "apply")
                        {
                            if (!watchRefresher(owner))
                                return NoteText(notes) + "刷新请求未送达，无法确认后台使用了新配置。请重试或重启监视。";
                            notes.Add("刷新请求已送达，生效情况请以后台代次为准。");
                        }
                        return BuildWatchStatus(snapshot, store, dirs, owner, notes);
                    }
                    previousPid = owner.Pid;
                    if (!watchOwnerStopper(owner, true, 3000))
                        return NoteText(notes) + "尚未确认监视已停止，可能仍在处理任务。未重启，请稍后重试。";
                    notes.Add("已停止原监视实例。");
                    owner = null;
                }
                else if (canTakeOver)
                {
                    previousPid = owner.Pid;
                    if (!watchOwnerStopper(owner, false, 3000))
                        return NoteText(notes) + "无法停止旧版或其他安装的监视实例（" + WatchOwnership.OwnerText(owner)
                            + "），未启动重复监视，请稍后重试。";
                    notes.Add(legacyBrand ? "已停止旧版 SmartZip 监视并准备接管。" : "已停止旧版/其他安装的 ArcFlow 监视并准备接管。");
                    owner = null;
                }
                else
                {
                    notes.Add("检测到其他安装的同版本 ArcFlow 监视正在运行，未重复启动。");
                    return BuildWatchStatus(snapshot, store, dirs, owner, notes);
                }
            }

            if (owner == null)
            {
                try { watchStarter(); }
                catch (Exception ex)
                {
                    return NoteText(notes) + "无法启动后台监视：" + ex.Message;
                }
                var started = WaitForStartedOwner(previousPid, 5000);
                if (started != null)
                {
                    notes.Add("已启动下载监视。");
                    return BuildWatchStatus(snapshot, store, dirs, started, notes);
                }
                var current = watchOwnerReader();
                if (current != null) return BuildWatchStatus(snapshot, store, dirs, current, notes);
                notes.Add("已请求启动监视，尚未确认后台实例运行，请稍后刷新状态。");
                return BuildWatchStatus(snapshot, store, dirs, null, notes);
            }
            return BuildWatchStatus(snapshot, store, dirs, owner, notes);
        }

        private static string NoteText(List<string> notes)
        {
            if (notes == null || notes.Count == 0) return "";
            var text = string.Join(" ", notes.Select(n => (n ?? "").Trim()).Where(n => n != ""));
            return text == "" ? "" : text + " ";
        }

        private string BuildWatchStatus(ConfigSnapshot snapshot, WatchStateStore store, List<string> dirs,
            WatchOwnerInfo owner, List<string> notes)
        {
            var running = owner != null;
            var english = (snapshot.Get("language") ?? "").StartsWith("en", StringComparison.OrdinalIgnoreCase);
            var status = WatchStateStore.StatusText(english, snapshot.GetBool("watchEnabled"),
                snapshot.GetBool("watchAuto"), snapshot.GetInt("watchInterval", 15),
                snapshot.GetBool("watchSilent", true), running, owner,
                running ? store.ModeInfo() : null, ProductInfo.Release, ProductInfo.ConfigRevision, dirs,
                running ? store.ProgressInfo() : null);
            var note = NoteText(notes);
            return note == "" ? status : status + " " + note;
        }

        private bool StopWatchOwner(WatchOwnerInfo owner, bool sameInstallation, int timeoutMilliseconds)
        {
            if (owner == null) return true;
            if (sameInstallation && !owner.Legacy && !owner.IsLegacySmartZip)
                return WatchOwnership.RequestStop(owner, appDir, timeoutMilliseconds);
            return WatchOwnership.StopForTakeOver(owner, null, timeoutMilliseconds);
        }

        private WatchOwnerInfo WaitForStartedOwner(int previousPid, int timeoutMilliseconds)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(0, timeoutMilliseconds));
            while (true)
            {
                var current = watchOwnerReader();
                if (current != null && !current.IsLegacySmartZip && current.Pid > 0 && current.Pid != previousPid)
                    return current;
                if (DateTime.UtcNow >= deadline) return null;
                Thread.Sleep(100);
            }
        }

        private void StartWatcherProcess()
        {
            var exe = Path.Combine(appDir, "ArcFlow.exe");
            if (!File.Exists(exe))
                throw new InvalidOperationException("找不到 ArcFlow.exe，无法启动后台监视。");
            using (var process = Process.Start(new ProcessStartInfo(exe, "watch")
            {
                WorkingDirectory = appDir, UseShellExecute = false,
                CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
            }))
                if (process == null) throw new InvalidOperationException("监视进程未启动。");
        }

        public void HandleUiMessage(string[] data)
        {
            if (data == null || data.Length == 0) return;
            try
            {
                switch (data[0])
                {
                    case "ready":
                        Start();
                        break;
                    case "save":
                        Save(SettingsSaveRequest.Decode(data));
                        break;
                    case "restart-settings":
                        PublishSettings(LoadSnapshot(), true);
                        break;
                    case "import-config":
                        TransferConfiguration(true, data.Length > 1 ? data[1] : "");
                        break;
                    case "export-config":
                        TransferConfiguration(false, data.Length > 1 ? data[1] : "");
                        break;
                    case "reset-settings":
                        ResetAllSettings();
                        break;
                    case "open-cache":
                        OpenDirectory(new PreviewCacheService().CacheDir);
                        break;
                    case "clear-cache":
                        Emit("notice", "已清理 " + new PreviewCacheService().Clear() + " 个预览缓存文件。");
                        break;
                    case "clear-log":
                        try
                        {
                            NativeMutex.WithNamedMutex("Local\\ArcFlow.Tasks." + NativeMutex.PathCrcKey(appDir), 3000,
                                "任务记录暂时无法访问。", () => File.Delete(PathUtil.LogPath(appDir)));
                        }
                        catch (Exception ex)
                        {
                            Emit("status", "清空任务日志失败，请重试。 " + ex.Message);
                            break;
                        }
                        RenderTasks();
                        Emit("status", "已清空任务日志。");
                        break;
                    case "refresh-tasks":
                        RenderTasks();
                        break;
                    case "refresh-flow":
                        RefreshFlowState(true);
                        break;
                    case "detail":
                        HandleDetail(data.Length > 2 ? data[2] : "");
                        break;
                    case "show-task-password":
                        TaskLogEntry protectedTask;
                        if (data.Length < 3 || !taskRows.TryGetValue(data[1], out protectedTask))
                            throw new InvalidOperationException("这条任务记录已移出列表");
                        VaultData currentVault = null;
                        try
                        {
                            var taskSnapshot = LoadSnapshotReadOnly();
                            if (taskSnapshot.IsVaultProtected()) currentVault = PasswordVault.Parse(taskSnapshot.ToText());
                        }
                        catch { currentVault = null; }
                        Emit("notice", "密码：" + TaskLogWriter.RevealPassword(protectedTask, data[2], currentVault));
                        break;
                    case "open-output":
                        HandleOpenTaskOutput(data.Length > 1 ? data[1] : "", data.Length > 2 ? data[2] : "");
                        break;
                    case "copy-task-path":
                        HandleCopyTaskPath(data.Length > 1 ? data[1] : "");
                        break;
                    case "retry-task":
                        if (data.Length > 2 && data[2] != taskGeneration.ToString())
                            Emit("status", "任务列表已刷新，请重新选择任务。");
                        else HandleRetryTask(data.Length > 1 ? data[1] : "");
                        break;
                    case "pause-task":
                    case "resume-task":
                    case "cancel-task":
                        TaskLogEntry row;
                        if (data.Length < 2 || !taskRows.TryGetValue(data[1], out row) || !TaskLog.CanControlTask(row))
                            Emit("status", "历史记录不支持控制运行中的任务。");
                        else
                        {
                            LiveTask.Control(appDir, row, data[0]);
                            RenderTasks();
                        }
                        break;
                    case "open":
                        HandleOpen(data.Length > 1 ? data[1] : "");
                        break;
                    case "check-update":
                    case "install-update":
                    case "rollback-update":
                        Emit("notice", "当前版本不提供自动更新或回滚，请到发布页手动下载。");
                        break;
                    case "watch-status":
                    case "watch-restart":
                    case "watch-clear":
                    case "watch-prune":
                        QueueWatch(data[0]);
                        break;
                    case "watch-poll":
                        QueueWatchStatusPoll();
                        break;
                    case "classic-menu":
                        {
                            var enable = data.Length > 1 && data[1] == "1";
                            var ok = ShellMenuService.SetClassicMenu(enable);
                            var active = ShellMenuService.ClassicMenuActive();
                            Emit("classic-menu-status", active ? "1" : "0");
                            Emit("notice", ok && active == enable ? "菜单设置已保存，请注销并重新登录。" : "未能应用菜单设置，请检查权限后重试。");
                            break;
                        }
                    case "register":
                        RegisterMenu(data);
                        break;
                    case "drop":
                        HandleDrop(data);
                        break;
                    case "password-list":
                        SendPasswordList(false);
                        break;
                    case "password-leave":
                        ForgetLibrary();
                        break;
                    case "password-unlock":
                        UnlockPasswordLibrary(data.Length > 1 ? data[1] : "");
                        break;
                    case "password-protection":
                        ChangePasswordProtection(data.Length > 1 ? data[1] : "", data.Length > 2 ? data[2] : "");
                        break;
                    case "password-change":
                    case "password-category-change":
                        ChangePasswordLibrary(data);
                        break;
                    case "export-passwords":
                        ExportPasswords(data.Length > 1 ? data[1] : "");
                        break;
                    case "import":
                        StartPasswordImport(data.Length > 1 ? data[1] : "");
                        break;
                    case "confirm-import":
                        FinishPasswordImport(data.Length > 1 ? data[1] : "skip");
                        break;
                    case "close":
                        break;
                    default:
                        Emit("status", "独立设置窗口暂不支持此操作。");
                        break;
                }
            }
            catch (Exception ex)
            {
                var command = data.Length > 0 ? data[0] : "";
                if (command.StartsWith("password-", StringComparison.Ordinal) || command == "export-passwords" || command == "import" || command == "confirm-import")
                    Emit("password-error", ex.Message);
                else if (command == "import-config") Emit("config-import-error", ex.Message);
                else if (command == "reset-settings") Emit("settings-reset-error", ex.Message);
                else if (command == "save") Emit("save-error", ex.Message, data.Length > 1 ? data[1] : "");
                else Emit("error", ex.Message);
            }
        }

        private string displayedSource;

        private void ForgetLibrary()
        {
            passwordGrant = null;
            displayedSource = null;
            pendingImportPath = "";
            pendingImportRows = new string[0];
            pendingImportSkipHeader = false;
        }

        internal static string ExternalSource(ConfigSnapshot snapshot)
        {
            return snapshot.IsVaultProtected() ? "" : PasswordLibrary.ExternalVaultPath(
                IniDocument.FromText(snapshot.ConfigPath, snapshot.ToText()), snapshot.AppDir);
        }

        private ConfigSnapshot CheckSource(bool writing)
        {
            var snapshot = LoadSnapshot();
            var source = ExternalSource(snapshot);
            if (!string.Equals(displayedSource, source, StringComparison.OrdinalIgnoreCase))
            {
                ForgetLibrary();
                throw new InvalidOperationException("密码库来源已更改，请刷新后重试。");
            }
            return snapshot;
        }

        private PasswordLibraryData ReadLibrary(bool writing)
        {
            var snapshot = CheckSource(writing);
            return ReadConfiguredLibrary(snapshot);
        }

        private PasswordLibraryData ReadConfiguredLibrary(ConfigSnapshot snapshot)
        {
            var source = ExternalSource(snapshot);
            var info = PasswordLibraryStore.ReadConfiguredLibrary(snapshot, passwordGrant);
            if (info.Status != "ok" && info.Status != "empty")
                throw new InvalidOperationException(PasswordReadStatusText(info.Status, source));
            return info;
        }

        private static string PasswordReadStatusText(string status, string path)
        {
            if (status == "missing") return "密码库文件不存在：" + path;
            if (status == "timeout") return "密码库读取超时（网络共享无响应）：" + path;
            return "密码库读取失败：" + path;
        }

        private void SendPasswordList(bool changed)
        {
            var snapshot = LoadSnapshot();
            var source = ExternalSource(snapshot);
            if (!string.Equals(source, displayedSource, StringComparison.OrdinalIgnoreCase)) ForgetLibrary();
            displayedSource = source;
            var vault = PasswordVault.Parse(snapshot.ToText());
            if (vault == null || !PasswordVault.Matches(vault, passwordGrant)) passwordGrant = null;
            if (vault != null && passwordGrant == null)
            {
                try { passwordGrant = PasswordVaultRemember.TryLoad(snapshot); }
                catch { passwordGrant = null; }
            }
            if (vault != null && passwordGrant == null)
            {
                Emit("password-protection-state", vault.Mode, "0");
                if (changed) Emit("password-operation-complete");
                return;
            }
            PasswordLibraryData info;
            try
            {
                info = PasswordLibraryStore.ReadConfiguredLibrary(snapshot, passwordGrant);
                if (source != "" && info.Status != "ok" && info.Status != "empty")
                    Emit("status", PasswordReadStatusText(info.Status, source));
                else
                    Emit("clear-password-read-status");
            }
            catch
            {
                if (vault != null)
                {
                    passwordGrant = null;
                    Emit("password-protection-state", vault.Mode, "0");
                }
                throw;
            }
            if (!snapshot.IsVaultProtected() && source != "")
            {
                try
                {
                    var ini = IniDocument.FromText(snapshot.ConfigPath, snapshot.ToText());
                    var extras = PasswordLibrary.PassExtraFiles(ini, snapshot.AppDir);
                    if (info.Status == "ok" || info.Status == "empty")
                    {
                        if (PasswordLibraryStore.MergeExtraPasswordFiles(info, extras, passwordGrant))
                        {
                            try { PasswordLibraryStore.WriteConfigured(snapshot, info, passwordGrant); }
                            catch { }
                            PasswordExternalProbe.ClearCache();
                        }
                    }
                }
                catch { PasswordExternalProbe.ClearCache(); }
            }
            Emit("password-protection-state", vault != null ? vault.Mode : "", "1", source.Length == 0 ? "internal" : "external");
            var message = new List<string> { changed ? "passwords-changed" : "passwords", info.Categories.Count.ToString() };
            foreach (var kv in info.Categories.OrderBy(k => k.Key))
            {
                message.Add(kv.Key.ToString());
                message.Add(kv.Value);
            }
            for (var i = 0; i < info.Values.Count; i++)
            {
                message.Add(info.Values[i]);
                message.Add(i < info.Counts.Count ? info.Counts[i].ToString() : "0");
                int category;
                message.Add(info.Memberships.TryGetValue(info.Values[i], out category) ? category.ToString() : "");
            }
            Emit(message.ToArray());
        }

        private void UnlockPasswordLibrary(string password)
        {
            var snapshot = CheckSource(false);
            var text = snapshot.ToText();
            var vault = PasswordVault.Parse(text);
            if (vault == null)
            {
                passwordGrant = null;
                PasswordVaultRemember.Clear();
                SendPasswordList(true);
                return;
            }
            passwordGrant = PasswordVault.Unlock(vault, password ?? "");
            if (vault.Mode == "restart")
            {
                try { PasswordVaultRemember.Remember(snapshot, vault, passwordGrant); }
                catch { }
            }
            else PasswordVaultRemember.Clear();
            SendPasswordList(true);
        }

        private void ChangePasswordProtection(string mode, string password)
        {
            if (mode != "" && mode != "ask" && mode != "restart")
                throw new InvalidOperationException("请选择有效的解锁方式。");
            var snapshot = CheckSource(true);
            var source = ExternalSource(snapshot);
            if (source != "" && mode != "")
                throw new InvalidOperationException("使用指定位置时，密码库以明文保存，不能开启密码库保护。");
            if (source != "" && mode == "")
            {
                PasswordVaultRemember.Clear();
                return;
            }
            var current = PasswordVault.Parse(snapshot.ToText());
            VaultCredential credential = null;
            PasswordLibraryData info;
            if (current != null)
            {
                if (mode == "") credential = PasswordVault.Unlock(current, password ?? "");
                else credential = passwordGrant;
                if (!PasswordVault.Matches(current, credential))
                    throw new InvalidOperationException("请先解锁密码库。");
                info = PasswordLibraryStore.ReadConfiguredLibrary(snapshot, credential);
            }
            else
            {
                if (mode == "")
                {
                    PasswordVaultRemember.Clear();
                    return;
                }
                if (string.IsNullOrEmpty(password) || password.Trim() == "" || password.Length < 8)
                    throw new InvalidOperationException("请设置至少 8 个字符的解锁密码。");
                credential = PasswordVault.Derive(password);
                info = PasswordLibraryStore.ReadConfiguredLibrary(snapshot);
            }
            PasswordLibraryStore.WriteToIni(iniPath, info, credential, mode, true);
            passwordGrant = mode != "" ? credential : null;
            if (mode == "restart" && passwordGrant != null)
            {
                try
                {
                    var written = PasswordVault.Parse(PasswordLibraryStore.ReadIniText(iniPath));
                    if (written != null) PasswordVaultRemember.Remember(snapshot, written, passwordGrant);
                }
                catch { }
            }
            else PasswordVaultRemember.Clear();
            SendPasswordList(true);
        }

        private void ChangePasswordLibrary(string[] data)
        {
            var command = data.Length > 0 ? data[0] : "";
            var snapshot = CheckSource(true);
            var info = ReadConfiguredLibrary(snapshot);
            if (command == "password-category-change")
                ChangePasswordCategory(info, data);
            else
                ChangePassword(info, data);
            PasswordLibraryStore.WriteConfigured(snapshot, info, passwordGrant);
            PasswordExternalProbe.ClearCache();
            SendPasswordList(true);
        }

        private void ChangePassword(PasswordLibraryData info, string[] args)
        {
            var operation = args.Length > 1 ? args[1] : "";
            int position;
            string replacement;
            string category;
            if (operation == "add")
            {
                if (info.Values.Count >= 2000)
                    throw new InvalidOperationException("密码库已达到 2000 条。请先删除一条再新增。");
                position = info.Values.Count;
                replacement = args.Length > 2 ? args[2] : "";
                category = args.Length > 3 ? args[3] : "";
            }
            else
            {
                var oldValue = args.Length > 2 ? args[2] : "";
                position = info.Values.IndexOf(oldValue);
                if (position < 0)
                    throw new InvalidOperationException("这条密码已从密码库移除，列表已刷新。");
                if (operation == "delete")
                {
                    info.Values.RemoveAt(position);
                    if (position < info.Counts.Count) info.Counts.RemoveAt(position);
                    info.Memberships.Remove(oldValue);
                    return;
                }
                if (operation != "replace")
                    throw new InvalidOperationException("未知密码操作。");
                replacement = args.Length > 3 ? args[3] : "";
                category = args.Length > 4 ? args[4] : "";
            }
            if (!PasswordLibrary.PasswordIsSane(replacement))
                throw new InvalidOperationException("请输入 1 到 256 个有效字符的密码。");
            for (var i = 0; i < info.Values.Count; i++)
                if (i != position && info.Values[i] == replacement)
                    throw new InvalidOperationException("密码库里已经有这条密码。");
            if (!string.IsNullOrEmpty(category))
            {
                int id;
                if (!int.TryParse(category, out id) || !info.Categories.ContainsKey(id))
                    throw new InvalidOperationException("这个分类已被移除，请重新选择。");
            }
            if (operation == "add")
            {
                info.Values.Add(replacement);
                info.Counts.Add(0);
            }
            else
            {
                var oldValue = info.Values[position];
                info.Values[position] = replacement;
                if (info.Memberships.ContainsKey(oldValue)) info.Memberships.Remove(oldValue);
            }
            if (!string.IsNullOrEmpty(category))
                info.Memberships[replacement] = int.Parse(category);
            else if (info.Memberships.ContainsKey(replacement))
                info.Memberships.Remove(replacement);
        }

        private void ChangePasswordCategory(PasswordLibraryData info, string[] args)
        {
            var operation = args.Length > 1 ? args[1] : "";
            int id = 0;
            string name;
            if (operation == "add")
            {
                id = checked((int)(++info.LastCategoryId));
                name = (args.Length > 2 ? args[2] : "").Trim();
            }
            else
            {
                int.TryParse(args.Length > 2 ? args[2] : "", out id);
                if (!info.Categories.ContainsKey(id))
                    throw new InvalidOperationException("这个分类已被移除，列表已刷新。");
                if (operation == "delete")
                {
                    foreach (var kv in info.Memberships)
                        if (kv.Value == id)
                            throw new InvalidOperationException("这个分类还有密码。请先移走或删除其中的密码。");
                    info.Categories.Remove(id);
                    return;
                }
                if (operation != "rename")
                    throw new InvalidOperationException("未知分类操作。");
                name = (args.Length > 3 ? args[3] : "").Trim();
            }
            if (name == "" || name.Length > 40 || System.Text.RegularExpressions.Regex.IsMatch(name, "[\\x00-\\x1F\\x7F-\\x9F]"))
                throw new InvalidOperationException("请输入 1 到 40 个字符的分类名称。");
            if (name == "全部" || name == "未分类")
                throw new InvalidOperationException("这个分类名称已被使用。");
            foreach (var kv in info.Categories)
                if (kv.Key != id && kv.Value == name)
                    throw new InvalidOperationException("这个分类名称已被使用。");
            info.Categories[id] = name;
        }

        private void ExportPasswords(string path)
        {
            var ext = (Path.GetExtension(path ?? "") ?? "").TrimStart('.').ToLowerInvariant();
            if (ext != "txt" && ext != "dic" && ext != "lst")
                throw new InvalidOperationException("请选择 .txt、.dic 或 .lst 字典文件保存密码。");
            var info = ReadLibrary(false);
            if (info.Values.Count == 0)
            {
                Emit("status", "密码库为空，没有可导出的密码。");
                Emit("password-operation-complete");
                return;
            }
            var lines = new System.Text.StringBuilder();
            foreach (var value in info.Values) lines.Append(value).Append("\r\n");
            if (!string.IsNullOrEmpty(displayedSource) && string.Equals(Path.GetFullPath(path),
                Path.GetFullPath(displayedSource), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("导出不能覆盖外部主文件。");
            FileIo.WriteTextAtomic(path, lines.ToString(), new System.Text.UTF8Encoding(false));
            Emit("status", "已按字典格式导出 " + info.Values.Count + " 条密码");
            Emit("password-operation-complete");
        }

        private void StartPasswordImport(string path)
        {
            CheckSource(true);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                throw new InvalidOperationException("找不到要导入的密码文件。");
            var ext = (Path.GetExtension(path) ?? "").TrimStart('.').ToLowerInvariant();
            if (ext == "ini")
            {
                var text = TextFile.ReadAuto(path);
                if (PasswordLibrary.HasVaultSection(text))
                    throw new InvalidOperationException("请通过主页的「导入配置」恢复加密的密码库。");
                pendingImportPath = "";
                pendingImportRows = PasswordLibrary.ParseIniPasswordValues(text).ToArray();
                FinishPasswordImport("skip");
                return;
            }
            var fileText = TextFile.ReadAuto(path);
            var firstNonEmpty = "";
            string[] lines = fileText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            foreach (var raw in lines)
            {
                var line = raw;
                if (line.Length > 0 && line[0] == '\uFEFF') line = line.Substring(1);
                if (line.Trim('\r', '\n') == "") continue;
                firstNonEmpty = line.Length > 200 ? line.Substring(0, 200) : line;
                break;
            }
            if (firstNonEmpty == "")
                throw new InvalidOperationException("文件里没有可导入的密码。");
            pendingImportPath = path;
            pendingImportRows = null;
            pendingImportSkipHeader = firstNonEmpty == "SmartZip 密码列表" || firstNonEmpty == "ArcFlow 密码列表";
            Emit("import-preview", firstNonEmpty, pendingImportSkipHeader ? "1" : "0");
        }

        private void FinishPasswordImport(string choice)
        {
            if (choice != "skip" && choice != "keep")
            {
                pendingImportPath = "";
                pendingImportRows = new string[0];
                Emit("password-operation-complete");
                return;
            }
            var snapshot = CheckSource(true);
            var info = ReadConfiguredLibrary(snapshot);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var value in info.Values) seen.Add(value);
            var added = 0;
            if (!string.IsNullOrEmpty(pendingImportPath) && File.Exists(pendingImportPath))
            {
                var fileText = TextFile.ReadAuto(pendingImportPath);
                var lines = fileText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                var headerSeen = !string.Equals(choice, "skip", StringComparison.OrdinalIgnoreCase);
                foreach (var raw in lines)
                {
                    if (info.Values.Count >= 2000) break;
                    var line = raw;
                    if (line.Length > 0 && line[0] == '\uFEFF') line = line.Substring(1);
                    if (!headerSeen)
                    {
                        if (line.Trim('\r', '\n') == "") continue;
                        headerSeen = true;
                        continue;
                    }
                    var password = PasswordLibrary.RepairMojibakeText(line);
                    if (PasswordLibrary.PasswordIsSane(password) && !seen.Contains(password))
                    {
                        info.Values.Add(password);
                        info.Counts.Add(0);
                        seen.Add(password);
                        added++;
                    }
                }
            }
            else if (pendingImportRows != null && !string.Equals(choice, "cancel", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var raw in pendingImportRows)
                {
                    if (info.Values.Count >= 2000) break;
                    var password = PasswordLibrary.RepairMojibakeText((raw ?? "").Trim('\r', '\n'));
                    if (PasswordLibrary.PasswordIsSane(password) && !seen.Contains(password))
                    {
                        info.Values.Add(password);
                        info.Counts.Add(0);
                        seen.Add(password);
                        added++;
                    }
                }
            }
            pendingImportPath = "";
            pendingImportRows = new string[0];
            pendingImportSkipHeader = false;
            if (added > 0)
            {
                PasswordLibraryStore.WriteConfigured(snapshot, info, passwordGrant);
                PasswordExternalProbe.ClearCache();
            }
            SendPasswordList(true);
            Emit("status", "已导入 " + added + " 条密码");
        }

        private WatchStateStore CreateWatchStore(ConfigSnapshot snapshot)
        {
            var dirs = WatchStateStore.WatchDirsFromConfig(snapshot);
            return new WatchStateStore(null, dirs);
        }

        private static string MaintainWatchState(WatchStateStore store, bool clear)
        {
            var state = store.LoadWatchState();
            var removed = 0;
            if (clear)
                foreach (var kv in state.Items.ToArray())
                    if (kv.Value.Status != "done" && state.Items.Remove(kv.Key)) removed++;
            removed += store.PruneWatchState(state);
            if (removed > 0) store.SaveWatchState(state);
            return (clear ? "清理非完成记录并裁剪失效项" : "裁剪失效项") + "：已清理 " + removed
                + " 条监视记录，保留 " + state.Items.Count + " 条。未删除源文件或解压产物。";
        }

        private void TransferConfiguration(bool importing, string path)
        {
            if (importing)
            {
                EnsureIdle();
                var service = OpenConfig();
                var backup = service.ImportWithBackup(path);
                AfterReplacement(service.Snapshot(), "config-imported", backup);
                return;
            }
            if (!string.Equals(Path.GetExtension(path), ".ini", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("请选择 .ini 配置文件。");
            if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(iniPath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("请选择其他文件，不能覆盖当前配置。");
            FileIo.WriteTextAtomic(path, PasswordLibraryStore.ExportConfiguration(LoadSnapshotReadOnly(), path));
            Emit("status", "配置已导出");
        }

        private void ResetAllSettings()
        {
            EnsureIdle();
            var service = OpenConfig();
            var backup = service.ResetWithBackup();
            AfterReplacement(service.Snapshot(), "settings-reset", backup);
        }

        private void AfterReplacement(ConfigSnapshot snapshot, string message, string backup)
        {
            ForgetLibrary();
            try { PublishSettings(snapshot, true); }
            catch (Exception ex)
            {
                Emit("error", "配置已写入并备份到 " + backup + "，但重新加载失败，请重新打开设置。 " + ex.Message);
                return;
            }
            Emit(message, Path.GetFileName(backup));
        }

        private void Save(SettingsSaveRequest request)
        {
            var service = OpenConfig();
            var snapshot = service.Snapshot();
            var changes = request.Changes();
            System.Collections.ObjectModel.ReadOnlyCollection<string> passFiles;
            if (request.Rules.TryGetValue("passFiles", out passFiles))
            {
                var cleaned = new List<string>();
                var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (passFiles != null)
                foreach (var raw in passFiles)
                {
                    var value = PathUtil.TrimPathText(raw ?? "");
                    if (value == "" || !seenFiles.Add(value)) continue;
                    cleaned.Add(value);
                }
                var oldIni = IniDocument.FromText(snapshot.ConfigPath, snapshot.ToText());
                var oldPrimary = PasswordLibrary.ExternalVaultPath(oldIni, snapshot.AppDir);
                var newPrimaryRaw = cleaned.Count > 0 ? cleaned[0] : "";
                var newPrimary = newPrimaryRaw == "" ? "" : PathUtil.RelativePath(PathUtil.TrimPathText(newPrimaryRaw), snapshot.AppDir);
                var locationChanged = false;
                if (!string.Equals(newPrimary, oldPrimary, StringComparison.OrdinalIgnoreCase))
                {
                    PasswordLibraryStore.SetVaultLocation(snapshot.ConfigPath, snapshot.AppDir, newPrimary, passwordGrant);
                    locationChanged = true;
                    passwordGrant = null;
                    service = OpenConfig();
                    snapshot = service.Snapshot();
                }
                var oldKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in PasswordLibrary.PassFileList(oldIni))
                    oldKeys.Add(PathUtil.TrimPathText(file).ToLowerInvariant());
                var newExtras = new List<string>();
                if (cleaned.Count > 1)
                {
                    for (var i = 1; i < cleaned.Count; i++)
                    {
                        var path = PathUtil.RelativePath(PathUtil.TrimPathText(cleaned[i]), snapshot.AppDir);
                        if (path == "" || !File.Exists(path)) continue;
                        if (string.Equals(path, newPrimary, StringComparison.OrdinalIgnoreCase)) continue;
                        if (oldKeys.Contains(PathUtil.TrimPathText(cleaned[i]).ToLowerInvariant())) continue;
                        newExtras.Add(path);
                    }
                }
                if (newExtras.Count > 0)
                {
                    try
                    {
                        var info = PasswordLibraryStore.ReadConfiguredLibrary(snapshot, passwordGrant);
                        if (info.Status == "ok" || info.Status == "empty")
                        {
                            if (PasswordLibraryStore.MergeExtraPasswordFiles(info, newExtras, passwordGrant))
                                PasswordLibraryStore.WriteConfigured(snapshot, info, passwordGrant);
                        }
                    }
                    catch { }
                }
                // 旧版保存：passFiles 的首个非空项同步写入 vaultPath，并清空旧 passDictFile。
                var rebuilt = new ConfigChangeSet();
                foreach (var field in request.Fields) rebuilt.Set(field.Key, field.Value);
                foreach (var rule in request.Rules)
                {
                    if (rule.Key == "passFiles") rebuilt.ReplaceList("passFiles", cleaned);
                    else rebuilt.ReplaceList(rule.Key, rule.Value);
                }
                rebuilt.Set("set", "passDictFile", "");
                service.Apply(rebuilt);
                if (locationChanged) PasswordExternalProbe.ClearCache();
                ForgetLibrary();
                try { displayedSource = ExternalSource(service.Snapshot()); }
                catch { displayedSource = null; }
            }
            else
            {
                service.Apply(changes);
            }
            var updated = service.Snapshot();
            var watchChanged = !snapshot.GetList("watchDirs").SequenceEqual(updated.GetList("watchDirs"))
                || request.Fields.Keys.Any(key => key.StartsWith("watch", StringComparison.OrdinalIgnoreCase)
                    && snapshot.Get(key) != updated.Get(key));
            var languageChanged = snapshot.Get("language") != updated.Get("language");
            if (snapshot.Get("logMax") != updated.Get("logMax")) RenderTasks();
            var menuChanged = request.Fields.Keys.Any(key => ShellMenuService.Keys.Contains(key));
            // 只在与下载监视相关的键变化时通知后台；无关配置变化不重置稳定计时/已见状态。
            if (languageChanged) QueueWatch("watch-restart");
            else if (watchChanged) QueueWatch("apply");
            Emit("saved", request.Id);
            if (languageChanged || menuChanged)
            {
                try { EmitMenuLabels(service.Snapshot()); }
                catch { }
            }
            RefreshFlowState(false);
            if (!request.Fields.Keys.Any(key => key.StartsWith("previewCacheMax", StringComparison.Ordinal))) return;
            try
            {
                var snap = service.Snapshot();
                new PreviewCacheService().Trim(snap.GetInt("previewCacheMaxMB"), snap.GetInt("previewCacheMaxDays"),
                    snap.GetInt("previewCacheMaxFiles"));
            }
            catch (Exception ex) { Emit("status", "设置已保存，但清理预览缓存失败。 " + ex.Message); }
        }

        private void HandleOpen(string key)
        {
            if (key == "log") OpenFile(PathUtil.LogPath(appDir));
            else if (key == "ini") OpenFile(iniPath);
            else if (key == "debug") OpenFile(Path.Combine(appDir, "log.txt"));
            else if (key == "command") OpenFile(Path.Combine(appDir, "cmdLog.txt"));
            else if (key == "releases") OpenUrl("https://github.com/HeathCHEN/ArcFlow/releases");
            else if (key == "github") OpenUrl("https://github.com/HeathCHEN/ArcFlow");
            else if (key == "feedback") OpenUrl("https://github.com/HeathCHEN/ArcFlow/issues/new/choose");
            else OpenDirectory(appDir);
        }

        private void OpenUrl(string url)
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }

        private void EnsureIdle()
        {
            if (LiveTask.Read(appDir).Count != 0) throw new InvalidOperationException("请等待运行中的任务结束后再导入或重置配置。");
        }

        private void HandleDrop(string[] data)
        {
            var paths = data.Skip(1).Where(path => !string.IsNullOrEmpty(path)).ToArray();
            if (paths.Length == 0) throw new InvalidOperationException("缺少输入路径。");
            RunTask("x -- " + string.Join(" ", paths.Select(PathUtil.QuoteArg)), "处理中…");
        }

        private void OpenDirectory(string dir)
        {
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", PathUtil.QuoteArg(dir)) { UseShellExecute = true });
        }

        private void OpenFile(string path)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("找不到文件：" + path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
    }
}
