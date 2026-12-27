using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Tasks
{
    /// <summary>任务日志落盘（ArcFlow.log，兼容旧版 SmartZip.log）；状态归本次调用的 entry/history。</summary>
    public static class TaskLogWriter
    {
        public const string Divider = "\n===== ArcFlow log =====\n";
        public const string LegacyDivider = "\n===== SmartZip log =====\n";

        public static string[] SplitBlocks(string text)
        {
            text = text ?? "";
            text = text.Replace(LegacyDivider, Divider);
            return text.Split(new[] { Divider }, StringSplitOptions.RemoveEmptyEntries);
        }

        public static TaskLogEntry BuildExtractionEntry(ExtractionResult result, string displaySource, string action = "x")
        {
            var entry = new TaskLogEntry
            {
                Time = result.StartTime.ToString("yyyy-MM-dd HH:mm:ss"),
                File = !string.IsNullOrEmpty(displaySource) ? displaySource : (result.Sources.Count > 0 ? result.Sources[0] : ""),
                Result = result.Success ? "成功" : "失败",
                Action = action ?? "x",
                Id = result.TaskId,
                Key = result.TaskId,
                Timing = true,
                Submitted = result.StartQpc,
                Started = result.StartQpc,
                Finished = result.EndQpc,
                TotalMs = result.DurationMs,
                PauseNote = false,
                EndUnknown = false
            };
            foreach (var s in result.Sources) entry.Sources.Add(s);
            foreach (var o in result.Outputs) entry.Outputs.Add(o);
            foreach (var opt in result.LogOptions)
                if (!Regex.IsMatch(opt ?? "", "(?i)^--password="))
                    entry.Options.Add(opt);
            foreach (var step in result.Steps) entry.Steps.Add(step);
            if (!string.IsNullOrEmpty(result.ExtractedPassword)) entry.PasswordUsed = true;
            return entry;
        }

        public static void AppendEntry(string appDir, int logMax, TaskLogPaths paths, TaskLogEntry entry)
        {
            if (string.IsNullOrEmpty(appDir)) return;
            if (logMax < 1) logMax = 1;
            var logPath = PathUtil.LogPath(appDir);
            var block = TaskLog.ToText(paths, entry);
            var mutex = "Local\\ArcFlow.Tasks." + NativeMutex.PathCrcKey(appDir);
            NativeMutex.WithNamedMutex(mutex, 3000, "任务记录暂时无法访问，请稍后重试。", () =>
            {
                var history = new List<string>();
                try
                {
                    if (File.Exists(logPath))
                    {
                        var text = File.ReadAllText(logPath, new UTF8Encoding(false));
                        var parts = SplitBlocks(text);
                        foreach (var part in parts)
                        {
                            var trimmed = part.Trim('\r', '\n', ' ', '\t');
                            if (trimmed != "") history.Add(trimmed);
                        }
                    }
                }
                catch { }
                history.Add(block);
                if (history.Count > logMax)
                    history.RemoveRange(0, history.Count - logMax);
                var sb = new StringBuilder();
                foreach (var h in history) sb.Append(h).Append(Divider);
                FileIo.WriteTextAtomic(logPath, sb.ToString(), new UTF8Encoding(false));
            });
        }
    }
}
