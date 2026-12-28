using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using ArcFlow.Core.Cache;
using ArcFlow.Core.Config;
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
        private readonly string[] ruleSections = { "compressExclude", "ext", "extExp", "extForOpen", "excludeExt", "excludeName", "deleteExp", "renameExt", "renameName", "renameExp" };
        private readonly string[] menuFieldKeys = { "openZipName", "unZipName", "addZipName", "unZipCPName", "panelName", "previewName", "checkZipName", "unZipToName", "unZipHereName" };
        private bool started;
        private int taskGeneration;
        private readonly Dictionary<string, TaskLogEntry> taskRows = new Dictionary<string, TaskLogEntry>(StringComparer.Ordinal);
        private VaultCredential passwordGrant;
        private string pendingImportPath = "";
        private string[] pendingImportRows = new string[0];
        private bool pendingImportSkipHeader;

        public SettingsStandaloneHost(string appDir, Action<string[]> send)
        {
            this.appDir = appDir;
            this.iniPath = PathUtil.ConfigPath(appDir);
            this.send = send;
        }

        private ConfigSnapshot LoadSnapshot()
        {
            var service = ConfigService.Open(iniPath, new ConfigOptions(appDir, true, 174));
            return service.Snapshot();
        }

        private void Emit(params string[] values)
        {
            try { send(values); } catch { }
        }

        public void Start()
        {
            if (started) return;
            started = true;
            var snapshot = LoadSnapshot();
            foreach (var entry in ConfigSchema.Entries)
            {
                if (entry.Key == "lastPass" || entry.Key == "version") continue;
                var value = snapshot.Get(entry.Key);
                value = value.Replace("%SmartZipDir%", "%ArcFlowDir%")
                    .Replace("SmartZip.ini", "ArcFlow.ini").Replace("SmartZip.log", "ArcFlow.log")
                    .Replace("SmartZip.exe", "ArcFlow.exe").Replace("SmartZip-Agent.md", "ArcFlow-Agent.md");
                if (entry.Key == "panelName" && value == "打开SmartZip控制面板") value = "打开ArcFlow控制面板";
                if (entry.Key == "icon" && string.Equals(value, "%ArcFlowDir%\\SmartZip.exe", StringComparison.OrdinalIgnoreCase))
                    value = "%ArcFlowDir%\\ArcFlow.exe";
                Emit("setting", entry.Key, value);
            }
            var text = snapshot.ToText();
            foreach (var section in ruleSections)
                EmitRules(section, section, text);
            EmitRules("watchDirs", "watchDirs", text);
            EmitRules("passFiles", "passFiles", text);
            var exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            Emit("meta", "1.0.0", "", appDir,
                File.Exists(Path.Combine(appDir, "log.txt")) ? "1" : "0",
                File.Exists(Path.Combine(appDir, "cmdLog.txt")) ? "1" : "0",
                exe, "");
            var menuLabels = GetMenuLabels(snapshot);
            var menuLabelMessage = new List<string> { "menu-labels" };
            menuLabelMessage.AddRange(menuLabels);
            Emit(menuLabelMessage.ToArray());
            Emit("classic-menu-status", ShellMenuService.ClassicMenuActive() ? "1" : "0");
            EmitMenuState(menuLabels);
            EnsureWatcherOnStartup(snapshot);
            Emit("watch-status", BuildWatchStatus(LoadSnapshot()));
            Emit("update-status", "unavailable", "", "ArcFlow 独立设置模式。");
            RenderTasks();
            Emit("ready");
        }

        private string[] GetMenuLabels(ConfigSnapshot snapshot)
        {
            var menuLabels = new string[menuFieldKeys.Length];
            for (var i = 0; i < menuFieldKeys.Length; i++)
                menuLabels[i] = ShellMenuService.NormalizeLabel(snapshot.Get(menuFieldKeys[i]), i);
            return menuLabels;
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
            var selected = new bool[ShellMenuService.Keys.Length];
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
                Emit("notice", ShellMenuService.RegisterContext(appDir, menuLabels, selected));
            }
            EmitMenuState(menuLabels);
        }

        private static void RestartExplorer()
        {
            try
            {
                foreach (var process in Process.GetProcessesByName("explorer"))
                {
                    try { process.Kill(); } catch { }
                }
                System.Threading.Thread.Sleep(600);
                Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
            }
            catch { }
        }

        private void RenderTasks()
        {
            taskRows.Clear();
            var msg = new List<string> { "tasks", (++taskGeneration).ToString() };
            var logPath = PathUtil.LogPath(appDir);
            var entries = new List<TaskLogEntry>();
            try
            {
                if (File.Exists(logPath))
                {
                    var text = File.ReadAllText(logPath, System.Text.Encoding.UTF8);
                    foreach (var block in TaskLogWriter.SplitBlocks(text))
                    {
                        var entry = TaskLog.Parse(block);
                        if (entry != null) entries.Add(entry);
                    }
                }
            }
            catch { }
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
                msg.Add(string.IsNullOrEmpty(entry.Result) ? "成功" : entry.Result);
                msg.Add(entry.Sources != null ? entry.Sources.Count.ToString() : "0");
                msg.Add("0");
                msg.Add("0");
                msg.Add("0");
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
            if (!int.TryParse(indexText, out index) || index < 0 || index >= entry.Outputs.Count) return;
            var path = entry.Outputs[index];
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                Emit("status", "产物已移动或删除：" + path);
                return;
            }
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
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
            catch { }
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
            if (entry.Sources.Count == 0 || !File.Exists(entry.Sources[0]) && !Directory.Exists(entry.Sources[0]))
            {
                Emit("status", "源文件或文件夹已不存在：" + (entry.Sources.Count > 0 ? entry.Sources[0] : ""));
                return;
            }
            try
            {
                var exe = Path.Combine(appDir, "ArcFlow.exe");
                if (!File.Exists(exe)) throw new InvalidOperationException("找不到 ArcFlow.exe");
                var args = (entry.Action == "a" ? "a " : entry.Action == "copy" ? "copy " : "x ");
                if (entry.Action != "copy") args += "--notify=off --open-folder=off ";
                foreach (var option in entry.Options)
                    if (!string.IsNullOrEmpty(option) && !option.StartsWith("--output=", StringComparison.OrdinalIgnoreCase)) args += option + " ";
                args += PathUtil.QuoteArg(entry.Sources[0]);
                System.Diagnostics.Process.Start(new ProcessStartInfo(exe, args)
                {
                    WorkingDirectory = appDir, UseShellExecute = false, CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                Emit("status", "已重新启动任务");
            }
            catch (Exception ex)
            {
                Emit("status", "无法重新启动任务：" + ex.Message);
            }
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
            try { detail = TaskLog.ToText(new TaskLogPaths(), entry); }
            catch { detail = entry.File ?? ""; }
            var message = new List<string> { "detail", taskGeneration.ToString(), key, detail, "0" };
            if (entry.Outputs != null)
                foreach (var output in entry.Outputs) message.Add(output ?? "");
            Emit(message.ToArray());
            var timing = entry.Timing ? "1" : "0";
            var total = entry.TotalMs;
            var timeline = new List<string>
            {
                "timeline", taskGeneration.ToString(), key, total.ToString(),
                (entry.Timing && total > 0) ? "1" : "0", timing, "1",
                entry.PauseNote ? "1" : "0", entry.EndUnknown ? "1" : "0"
            };
            if (entry.Stages != null)
            {
                foreach (var stage in entry.Stages)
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

        private void EmitRules(string messageKey, string section, string text)
        {
            var values = ReadSectionValues(text, section);
            var msg = new List<string> { "rules", messageKey };
            foreach (var value in values)
            {
                msg.Add(value);
                msg.Add("0");
            }
            Emit(msg.ToArray());
        }

        private static List<string> ReadSectionValues(string text, string section)
        {
            var values = new List<string>();
            var current = "";
            foreach (var raw in (text ?? "").Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                var trimmed = line.Trim();
                if (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
                {
                    current = trimmed.Substring(1, trimmed.Length - 2).Trim().ToLowerInvariant();
                    continue;
                }
                if (current != section.ToLowerInvariant()) continue;
                var pos = line.IndexOf('=');
                if (pos < 0) continue;
                var value = line.Substring(pos + 1).Trim();
                if (value != "") values.Add(value);
            }
            return values;
        }

        private string BuildWatchStatus(ConfigSnapshot snapshot)
        {
            try
            {
                var enabled = snapshot.GetBool("watchEnabled", false);
                var auto = snapshot.GetBool("watchAuto", false);
                int interval;
                int.TryParse(snapshot.Get("watchInterval"), out interval);
                if (interval == 0) interval = 15;
                var silent = snapshot.GetBool("watchSilent", true);
                var dirs = WatchStateStore.WatchDirsFromConfig(snapshot);
                WatchOwnerInfo owner = null;
                try { owner = WatchOwnership.ReadOwner(); } catch { }
                WatchModeData mode = null;
                var running = false;
                if (owner != null)
                {
                    running = true;
                    try
                    {
                        var store = CreateWatchStore(snapshot);
                        mode = store.ModeInfo();
                    }
                    catch { }
                }
                return WatchStateStore.StatusText(false, enabled, auto, interval, silent, running, owner, mode, "1.0.0", 174, dirs);
            }
            catch { return "已启用，但监视进程未运行。保存设置或重新登录后会启动。"; }
        }

        private void StopWatcherProcess()
        {
            try { WatchOwnership.StopLegacyWatcher(); } catch { }
            try
            {
                var owner = WatchOwnership.ReadOwner();
                if (owner != null && !string.IsNullOrEmpty(owner.Exe))
                {
                    // 只停止同一程序目录下的 ArcFlow 监视进程，避免测试副本/其它版本互相误杀。
                    try
                    {
                        var ownerDir = Path.GetDirectoryName(Path.GetFullPath(owner.Exe));
                        var myDir = Path.GetFullPath(appDir);
                        if (!string.Equals((ownerDir ?? "").TrimEnd('\\'), myDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                            owner = null;
                    }
                    catch { }
                }
                if (owner != null)
                {
                    WatchOwnership.StopOwnerProcess(owner);
                    WatchOwnership.ClearOwner(owner.Pid);
                    System.Threading.Thread.Sleep(150);
                }
            }
            catch { }
        }

        private void EnsureWatcherOnStartup(ConfigSnapshot snapshot)
        {
            try
            {
                if (!snapshot.GetBool("watchEnabled", false)) { StopWatcherProcess(); return; }
                var dirs = WatchStateStore.WatchDirsFromConfig(snapshot);
                if (!dirs.Any(d => Directory.Exists(d))) return;
                if (WatchOwnership.ReadOwner() != null) return;
                WatchOwnership.StopLegacyWatcher();
                StartWatcherProcess();
            }
            catch { }
        }

        private void StartWatcherProcess()
        {
            var exe = Path.Combine(appDir, "ArcFlow.exe");
            if (!File.Exists(exe))
                throw new InvalidOperationException("找不到 ArcFlow.exe，无法启动后台监视。");
            var psi = new ProcessStartInfo(exe, "watch")
            {
                WorkingDirectory = appDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Process.Start(psi);
            for (var i = 0; i < 20; i++)
            {
                System.Threading.Thread.Sleep(100);
                try { if (WatchOwnership.ReadOwner() != null) break; } catch { }
            }
        }

        private void ApplyWatchSettings()
        {
            try
            {
                var snapshot = LoadSnapshot();
                var enabled = snapshot.GetBool("watchEnabled", false);
                var dirs = WatchStateStore.WatchDirsFromConfig(snapshot);
                var existing = dirs.Any(d => Directory.Exists(d));
                if (enabled && existing)
                {
                    StopWatcherProcess();
                    StartWatcherProcess();
                }
                else
                {
                    StopWatcherProcess();
                    if (enabled)
                    {
                        var missing = dirs.Where(d => !Directory.Exists(d)).ToList();
                        Emit("status", dirs.Count > 0
                            ? "监视文件夹不存在：" + WatchStateStore.JoinWatchDirs(missing)
                            : "请先选择要监视的文件夹。");
                    }
                }
            }
            catch (Exception ex)
            {
                Emit("status", "监视设置已保存，但后台进程操作失败：" + ex.Message);
            }
            Emit("watch-status", BuildWatchStatus(LoadSnapshot()));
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
                        var watchChanged = ApplySave(data);
                        Emit("saved");
                        if (watchChanged) ApplyWatchSettings();
                        else Emit("watch-status", BuildWatchStatus(LoadSnapshot()));
                        break;
                    case "restart-settings":
                        Emit("restart-close");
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
                        try { File.Delete(PathUtil.LogPath(appDir)); } catch { }
                        RenderTasks();
                        Emit("status", "已清空任务日志。");
                        break;
                    case "detail":
                        HandleDetail(data.Length > 2 ? data[2] : "");
                        break;
                    case "open-output":
                        HandleOpenTaskOutput(data.Length > 1 ? data[1] : "", data.Length > 2 ? data[2] : "");
                        break;
                    case "copy-task-path":
                        HandleCopyTaskPath(data.Length > 1 ? data[1] : "");
                        break;
                    case "retry-task":
                        HandleRetryTask(data.Length > 1 ? data[1] : "");
                        break;
                    case "pause-task":
                    case "resume-task":
                    case "cancel-task":
                        Emit("status", "这条任务记录已移出列表");
                        break;
                    case "open":
                        HandleOpen(data.Length > 1 ? data[1] : "");
                        break;
                    case "check-update":
                        Emit("update-status", "unavailable", "", "ArcFlow 独立设置模式。");
                        break;
                    case "watch-restart":
                        ApplyWatchSettings();
                        break;
                    case "watch-clear":
                        ClearWatchState();
                        break;
                    case "watch-prune":
                        PruneWatchState();
                        break;
                    case "classic-menu":
                        {
                            var enable = data.Length > 1 && data[1] == "1";
                            var ok = ShellMenuService.SetClassicMenu(enable);
                            Emit("classic-menu-status", enable ? "1" : "0");
                            if (ok) RestartExplorer();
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
                        passwordGrant = null;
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
                        break;
                }
            }
            catch (Exception ex)
            {
                var command = data.Length > 0 ? data[0] : "";
                if (command.StartsWith("password-", StringComparison.Ordinal) || command == "export-passwords" || command == "import" || command == "confirm-import")
                    Emit("password-error", ex.Message);
                else if (command == "import-config") Emit("config-import-error", ex.Message);
                else if (command == "save") Emit("save-error", ex.Message);
                else Emit("error", ex.Message);
            }
        }

        private string ReadIniText()
        {
            return PasswordLibraryStore.ReadIniText(iniPath);
        }

        private void SendPasswordList(bool changed)
        {
            var text = ReadIniText();
            var vault = PasswordVault.Parse(text);
            if (vault != null && !PasswordVault.Matches(vault, passwordGrant))
                passwordGrant = null;
            if (vault != null && passwordGrant == null)
            {
                Emit("password-protection-state", vault.Mode, "0");
                if (changed) Emit("password-operation-complete");
                return;
            }
            PasswordLibraryData info;
            try { info = PasswordLibrary.ParsePasswordLibrary(text, passwordGrant); }
            catch
            {
                if (vault != null)
                {
                    passwordGrant = null;
                    Emit("password-protection-state", vault.Mode, "0");
                }
                throw;
            }
            Emit("password-protection-state", vault != null ? vault.Mode : "", "1");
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
            var text = ReadIniText();
            var vault = PasswordVault.Parse(text);
            if (vault == null)
            {
                passwordGrant = null;
                SendPasswordList(true);
                return;
            }
            passwordGrant = PasswordVault.Unlock(vault, password ?? "");
            SendPasswordList(true);
        }

        private void ChangePasswordProtection(string mode, string password)
        {
            if (mode != "" && mode != "ask" && mode != "restart")
                throw new InvalidOperationException("请选择有效的解锁方式。");
            var service = ConfigService.Open(iniPath, new ConfigOptions(appDir, true, 174));
            var original = ReadIniText();
            var current = PasswordVault.Parse(original);
            VaultCredential credential = null;
            PasswordLibraryData info;
            if (current != null)
            {
                if (mode == "") credential = PasswordVault.Unlock(current, password ?? "");
                else credential = passwordGrant;
                if (!PasswordVault.Matches(current, credential))
                    throw new InvalidOperationException("请先解锁密码库。");
                info = PasswordLibrary.ParsePasswordLibrary(original, credential);
            }
            else
            {
                if (mode == "") return;
                if (string.IsNullOrEmpty(password) || password.Trim() == "" || password.Length < 8)
                    throw new InvalidOperationException("请设置至少 8 个字符的解锁密码。");
                credential = PasswordVault.Derive(password);
                info = PasswordLibrary.ParsePasswordLibrary(original, null);
            }
            PasswordLibraryStore.WriteToIni(iniPath, info, credential, mode, true);
            passwordGrant = mode != "" ? credential : null;
            SendPasswordList(true);
        }

        private void ChangePasswordLibrary(string[] data)
        {
            var command = data.Length > 0 ? data[0] : "";
            var operation = data.Length > 1 ? data[1] : "";
            var text = ReadIniText();
            var vault = PasswordVault.Parse(text);
            if (vault != null && !PasswordVault.Matches(vault, passwordGrant))
                throw new InvalidOperationException("请先解锁密码库。");
            var info = PasswordLibrary.ParsePasswordLibrary(text, passwordGrant);
            if (command == "password-category-change")
                ChangePasswordCategory(info, data);
            else
                ChangePassword(info, data);
            PasswordLibraryStore.WriteToIni(iniPath, info, passwordGrant);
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
            var text = ReadIniText();
            var vault = PasswordVault.Parse(text);
            if (vault != null && !PasswordVault.Matches(vault, passwordGrant))
                throw new InvalidOperationException("请先解锁密码库。");
            var info = PasswordLibrary.ParsePasswordLibrary(text, passwordGrant);
            if (info.Values.Count == 0)
            {
                Emit("status", "密码库为空，没有可导出的密码。");
                Emit("password-operation-complete");
                return;
            }
            var lines = new System.Text.StringBuilder();
            foreach (var value in info.Values) lines.Append(value).Append("\r\n");
            File.WriteAllText(path, lines.ToString(), new System.Text.UTF8Encoding(false));
            Emit("status", "已按字典格式导出 " + info.Values.Count + " 条密码");
            Emit("password-operation-complete");
        }

        private void StartPasswordImport(string path)
        {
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
            var text = ReadIniText();
            var vault = PasswordVault.Parse(text);
            if (vault != null && !PasswordVault.Matches(vault, passwordGrant))
                throw new InvalidOperationException("请先解锁密码库。");
            var info = PasswordLibrary.ParsePasswordLibrary(text, passwordGrant);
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
                PasswordLibraryStore.WriteToIni(iniPath, info, passwordGrant);
            SendPasswordList(true);
            Emit("status", "已导入 " + added + " 条密码");
        }

        private WatchStateStore CreateWatchStore(ConfigSnapshot snapshot)
        {
            var dirs = WatchStateStore.WatchDirsFromConfig(snapshot);
            return new WatchStateStore(null, dirs);
        }

        private void ClearWatchState()
        {
            StopWatcherProcess();
            try
            {
                var snapshot = LoadSnapshot();
                var store = CreateWatchStore(snapshot);
                var state = store.LoadWatchState();
                var changed = false;
                foreach (var kv in state.Items.ToArray())
                    if (kv.Value.Status != "done") { state.Items.Remove(kv.Key); changed = true; }
                if (store.PruneWatchState(state) > 0) changed = true;
                if (changed) store.SaveWatchState(state);
                Emit("status", "已重置未完成记录，下次扫描会重新检查失败、跳过或提示过的文件。");
            }
            catch (Exception ex)
            {
                Emit("status", "重置监视记录失败：" + ex.Message);
            }
            ApplyWatchSettings();
        }

        private void PruneWatchState()
        {
            StopWatcherProcess();
            try
            {
                var snapshot = LoadSnapshot();
                var store = CreateWatchStore(snapshot);
                var state = store.LoadWatchState();
                var removed = store.PruneWatchState(state);
                if (removed > 0) store.SaveWatchState(state);
                if (removed > 0) Emit("status", "已清理 " + removed + " 条失效处理标记，仍存在的产物标记已保留。");
                else Emit("status", "没有需要清理的失效处理标记。");
            }
            catch (Exception ex)
            {
                Emit("status", "清理失效处理标记失败：" + ex.Message);
            }
            Emit("watch-status", BuildWatchStatus(LoadSnapshot()));
            ApplyWatchSettings();
        }

        private void TransferConfiguration(bool importing, string path)
        {
            if (string.IsNullOrEmpty(path)) throw new InvalidOperationException("请选择 .ini 配置文件。");
            var ext = (Path.GetExtension(path) ?? "").TrimStart('.').ToLowerInvariant();
            if (ext != "ini") throw new InvalidOperationException("请选择 .ini 配置文件。");
            if (importing && string.Equals(Path.GetFullPath(path), Path.GetFullPath(iniPath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("请选择程序当前使用的 ArcFlow.ini 以外的文件。");
            if (importing)
            {
                if (!File.Exists(path)) throw new InvalidOperationException("找不到要导入的配置文件。");
                var importedText = File.ReadAllText(path, System.Text.Encoding.UTF8);
                var doc = IniDocument.FromText(path, importedText);
                if (!doc.Has("set", "zipDir"))
                    throw new InvalidOperationException("这个文件缺少 ArcFlow 的配置项。请选择 ArcFlow.ini 或导出的配置备份。");
                PasswordVault.Parse(importedText);
                var backupName = "ArcFlow-导入前-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-"
                    + Process.GetCurrentProcess().Id + ".ini";
                try { File.Copy(iniPath, Path.Combine(appDir, backupName), true); } catch { }
                File.Copy(path, iniPath, true);
                passwordGrant = null;
                started = false;
                Emit("config-imported", backupName);
            }
            else
            {
                File.Copy(iniPath, path, true);
                Emit("status", "配置已导出");
            }
        }

        private void ResetAllSettings()
        {
            var backupName = "ArcFlow-重置前-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-"
                + Process.GetCurrentProcess().Id + ".ini";
            try { File.Copy(iniPath, Path.Combine(appDir, backupName), true); }
            catch { throw new InvalidOperationException("无法备份当前配置，未执行重置。"); }
            var oldText = ReadIniText();
            var oldDoc = IniDocument.FromText(iniPath, oldText);
            var keepKeys = new[] { "vaultPath", "passDictFile", "passProbeEnabled", "passProbe",
                "passProbeThreads", "dynamicPassSort", "autoAddPass", "autoRemovePass", "addDir2Pass" };
            var keepSections = new[] { "password", "passwordSort", "passwordCategories", "passwordCategory",
                "passwordMeta", "passwordVault", "passFiles" };
            var tempPath = Path.Combine(Path.GetTempPath(), "ArcFlow-reset-" + Guid.NewGuid().ToString("N") + ".ini");
            try
            {
                var service = ConfigService.Open(tempPath, new ConfigOptions(appDir, true, 174));
                var freshText = service.Snapshot().ToText();
                var freshDoc = IniDocument.FromText(tempPath, freshText);
                foreach (var key in keepKeys)
                    if (oldDoc.Has("set", key)) freshDoc.Set("set", key, oldDoc.Get("set", key));
                if (oldDoc.Has("temp", "lastPass"))
                    freshDoc.Set("temp", "lastPass", oldDoc.Get("temp", "lastPass"));
                freshText = freshDoc.ToText();
                foreach (var section in keepSections)
                {
                    var block = ExtractSectionBlock(oldText, section);
                    if (block == "") continue;
                    freshText = RemoveSection(freshText, section);
                    freshText = freshText.TrimEnd('\r', '\n') + "\r\n\r\n" + block.TrimEnd('\r', '\n') + "\r\n";
                }
                ConfigFileLock.WithLock(iniPath, () => FileIoWrite(iniPath, freshText));
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
            passwordGrant = null;
            started = false;
            ApplyWatchSettings();
            Emit("settings-reset", backupName);
        }

        private static void FileIoWrite(string path, string text)
        {
            var tmp = path + ".tmp." + Process.GetCurrentProcess().Id;
            File.WriteAllText(tmp, text, new System.Text.UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        private static string ExtractSectionBlock(string text, string section)
        {
            var lines = (text ?? "").Split('\n');
            var keep = new List<string>();
            var active = false;
            foreach (var raw in lines)
            {
                var line = raw.TrimEnd('\r');
                var trimmed = line.Trim();
                if (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
                {
                    var name = trimmed.Substring(1, trimmed.Length - 2).Trim();
                    if (active) break;
                    if (string.Equals(name, section, StringComparison.OrdinalIgnoreCase)) active = true;
                    continue;
                }
                if (active) keep.Add(line);
            }
            if (!active) return "";
            return "[" + section + "]\r\n" + string.Join("\r\n", keep.ToArray());
        }

        private static string RemoveSection(string text, string section)
        {
            var lines = (text ?? "").Split('\n');
            var sb = new System.Text.StringBuilder();
            var skip = false;
            foreach (var raw in lines)
            {
                var line = raw.TrimEnd('\r');
                var trimmed = line.Trim();
                if (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
                {
                    var name = trimmed.Substring(1, trimmed.Length - 2).Trim();
                    skip = string.Equals(name, section, StringComparison.OrdinalIgnoreCase);
                }
                if (!skip) sb.Append(line).Append("\r\n");
            }
            return sb.ToString();
        }

        private bool ApplySave(string[] data)
        {
            var index = 3;
            var watchChanged = false;
            var cacheChanged = false;
            var watchKeys = new[] { "watchEnabled", "watchAuto", "watchSilent", "watchRecursive", "watchInterval", "watchStable" };
            var cacheKeys = new[] { "previewCacheMaxMB", "previewCacheMaxDays", "previewCacheMaxFiles" };
            if (data.Length < 3) return false;
            int fieldCount;
            int.TryParse(data[2], out fieldCount);
            var service = ConfigService.Open(iniPath, new ConfigOptions(appDir, true, 174));
            service.Mutate(doc =>
            {
                for (var i = 0; i < fieldCount && index + 1 < data.Length; i++)
                {
                    var key = data[index++];
                    var value = data[index++];
                    if (Array.IndexOf(watchKeys, key) >= 0) watchChanged = true;
                    if (Array.IndexOf(cacheKeys, key) >= 0) cacheChanged = true;
                    var entry = ConfigSchema.Find(key);
                    if (entry == null) continue;
                    doc.Set(entry.Section, entry.Key, value ?? "");
                }
                while (index < data.Length)
                {
                    var section = data[index++];
                    if (index >= data.Length) break;
                    int count;
                    int.TryParse(data[index++], out count);
                    var values = new List<string>();
                    for (var i = 0; i < count && index < data.Length; i++)
                        values.Add(data[index++]);
                    if (section == "watchDirs" || section == "passFiles" || Array.IndexOf(ruleSections, section) >= 0)
                    {
                        if (section == "watchDirs") watchChanged = true;
                        ClearSection(doc, section);
                        for (var i = 0; i < values.Count; i++)
                            if (values[i] != "") doc.Set(section, (i + 1).ToString(), values[i]);
                        if (section == "watchDirs" && doc.Has("set", "watchDir")) doc.Delete("set", "watchDir");
                    }
                }
            });
            if (cacheChanged)
            {
                try
                {
                    var snap = LoadSnapshot();
                    var cache = new PreviewCacheService();
                    cache.Trim(snap.GetInt("previewCacheMaxMB"), snap.GetInt("previewCacheMaxDays"), snap.GetInt("previewCacheMaxFiles"));
                }
                catch { }
            }
            return watchChanged;
        }

        private static void ClearSection(IniDocument doc, string section)
        {
            // 移除该节所有编号键（含尾部空行由 Set/Save 重新生成）。
            for (var i = 1; i <= 100000; i++)
            {
                if (!doc.Has(section, i.ToString())) break;
                doc.Delete(section, i.ToString());
            }
            // 删除可能存在的中间空洞/旧编号。
            for (var i = 1; i <= 1000; i++)
            {
                if (doc.Has(section, i.ToString())) doc.Delete(section, i.ToString());
            }
        }

        private void HandleOpen(string key)
        {
            if (key == "log") OpenFile(PathUtil.LogPath(appDir));
            else if (key == "ini") OpenFile(iniPath);
            else if (key == "debug") OpenFile(Path.Combine(appDir, "log.txt"));
            else if (key == "command") OpenFile(Path.Combine(appDir, "cmdLog.txt"));
            else if (key == "github") OpenUrl("https://github.com/HeathCHEN/SmartZip");
            else if (key == "feedback") OpenUrl("https://github.com/HeathCHEN/SmartZip/issues/new/choose");
            else OpenDirectory(appDir);
        }

        private void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        private void HandleDrop(string[] data)
        {
            try
            {
                var paths = new List<string>();
                for (var i = 1; i < data.Length; i++)
                    if (!string.IsNullOrEmpty(data[i])) paths.Add(data[i]);
                if (paths.Count == 0)
                {
                    Emit("status", "缺少输入路径。");
                    return;
                }
                var exe = Path.Combine(appDir, "ArcFlow.exe");
                if (!File.Exists(exe))
                {
                    Emit("status", "找不到 ArcFlow.exe，无法处理拖入文件。");
                    return;
                }
                var args = "x --notify=off --open-folder=off " + string.Join(" ", paths.Select(p => PathUtil.QuoteArg(p)).ToArray());
                var process = Process.Start(new ProcessStartInfo(exe, args)
                {
                    WorkingDirectory = appDir, UseShellExecute = false, CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                Emit("status", "处理中…");
                if (process != null)
                {
                    process.EnableRaisingEvents = true;
                    process.Exited += (sender, e) =>
                    {
                        var code = 0;
                        try { code = process.ExitCode; } catch { }
                        Emit("status", code == 0 ? "处理完成" : "处理失败");
                    };
                }
            }
            catch (Exception ex)
            {
                Emit("status", "处理失败");
                Emit("error", ex.Message);
            }
        }

        private void OpenDirectory(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true });
            }
            catch { }
        }

        private void OpenFile(string path)
        {
            try
            {
                if (File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch { }
        }
    }
}
