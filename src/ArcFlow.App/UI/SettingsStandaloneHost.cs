using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using ArcFlow.Core.Cache;
using ArcFlow.Core.Config;
using ArcFlow.Core.Tasks;
using ArcFlow.Core.Watch;

namespace SmartZip.Settings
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

        public SettingsStandaloneHost(string appDir, Action<string[]> send)
        {
            this.appDir = appDir;
            this.iniPath = Path.Combine(appDir, "SmartZip.ini");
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
                Emit("setting", entry.Key, snapshot.Get(entry.Key));
            }
            var text = snapshot.ToText();
            foreach (var section in ruleSections)
                EmitRules(section, section, text);
            EmitRules("watchDirs", "watchDirs", text);
            EmitRules("passFiles", "passFiles", text);
            var exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            Emit("meta", "4.16.0", "", appDir,
                File.Exists(Path.Combine(appDir, "log.txt")) ? "1" : "0",
                File.Exists(Path.Combine(appDir, "cmdLog.txt")) ? "1" : "0",
                exe, "");
            var labels = new List<string> { "menu-labels" };
            foreach (var key in menuFieldKeys) labels.Add(snapshot.Get(key));
            Emit(labels.ToArray());
            Emit("classic-menu-status", "0");
            Emit("watch-status", BuildWatchStatus(snapshot));
            Emit("update-status", "unavailable", "", "ArcFlow 独立设置模式。");
            RenderTasks();
            Emit("ready");
        }

        private void RenderTasks()
        {
            taskRows.Clear();
            var msg = new List<string> { "tasks", (++taskGeneration).ToString() };
            var logPath = Path.Combine(appDir, "SmartZip.log");
            var entries = new List<TaskLogEntry>();
            try
            {
                if (File.Exists(logPath))
                {
                    var text = File.ReadAllText(logPath, System.Text.Encoding.UTF8);
                    foreach (var block in text.Split(new[] { TaskLogWriter.Divider }, StringSplitOptions.RemoveEmptyEntries))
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
                return WatchStateStore.StatusText(false, enabled, auto, interval, silent, false, null, null, "4.16.0", 174, dirs);
            }
            catch { return "已启用，但监视进程未运行。保存设置或重新登录后会启动。"; }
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
                        ApplySave(data);
                        Emit("saved");
                        break;
                    case "restart-settings":
                        Emit("restart-close");
                        break;
                    case "open-cache":
                        OpenDirectory(new PreviewCacheService().CacheDir);
                        break;
                    case "clear-cache":
                        Emit("status", "已清理 " + new PreviewCacheService().Clear() + " 个预览缓存文件。");
                        break;
                    case "clear-log":
                        try { File.Delete(Path.Combine(appDir, "SmartZip.log")); } catch { }
                        RenderTasks();
                        Emit("status", "已清空任务日志。");
                        break;
                    case "detail":
                        HandleDetail(data.Length > 2 ? data[2] : "");
                        break;
                    case "open-output":
                        if (data.Length > 2)
                        {
                            int idx;
                            if (int.TryParse(data[2], out idx)) { /* 产物打开需要任务索引；当前仅保留状态提示 */ }
                        }
                        Emit("status", "任务窗口尚未迁移完整产物打开。");
                        break;
                    case "copy-task-path":
                        Emit("status", "任务窗口尚未迁移路径复制。");
                        break;
                    case "retry-task":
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
                    case "watch-clear":
                    case "watch-prune":
                        Emit("watch-status", BuildWatchStatus(LoadSnapshot()));
                        break;
                    case "classic-menu":
                    case "register":
                        Emit("notice", "右键菜单注册尚未迁移到 ArcFlow 设置宿主。");
                        break;
                    case "drop":
                        Emit("status", "拖入文件处理尚未迁移到 ArcFlow 设置宿主。");
                        break;
                    case "password-list":
                        Emit("passwords");
                        break;
                    case "password-leave":
                    case "close":
                        break;
                    default:
                        break;
                }
            }
            catch (Exception ex)
            {
                Emit(data.Length > 0 && data[0] == "save" ? "save-error" : "error", ex.Message);
            }
        }

        private void ApplySave(string[] data)
        {
            var index = 3;
            if (data.Length < 3) return;
            int fieldCount;
            int.TryParse(data[2], out fieldCount);
            var service = ConfigService.Open(iniPath, new ConfigOptions(appDir, true, 174));
            service.Mutate(doc =>
            {
                for (var i = 0; i < fieldCount && index + 1 < data.Length; i++)
                {
                    var key = data[index++];
                    var value = data[index++];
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
                        ClearSection(doc, section);
                        for (var i = 0; i < values.Count; i++)
                            if (values[i] != "") doc.Set(section, (i + 1).ToString(), values[i]);
                    }
                }
            });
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
            if (key == "log") OpenFile(Path.Combine(appDir, "SmartZip.log"));
            else if (key == "feedback") OpenDirectory(appDir);
            else OpenDirectory(appDir);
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
