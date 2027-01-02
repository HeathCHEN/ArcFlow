using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Tasks
{
    public sealed class TaskStage
    {
        public long Id;
        public long Parent;
        public long StartMs;
        public long DurMs;
        public string Status = "unknown";
        public string Kind = "";
        public string Name = "";
    }

    public sealed class TaskPasswordRecord
    {
        public string Archive = "";
        public string Name = "";
        public int Depth;
        public bool Nested;
        public string Password = "";
        public string Mode = "";
    }

    public sealed class TaskLogEntry
    {
        public string Time = "-";
        public string File = "（无法解析的记录）";
        public string Result = "";
        public string Action = "";
        public string Id = "";
        public string Key = "";
        public string CodePage = "";
        public long Owner;
        public long Token;
        public long Order;
        public long Files;
        public long Size;
        public List<string> Options = new List<string>();
        public List<string> Sources = new List<string>();
        public List<string> Outputs = new List<string>();
        public List<string> Steps = new List<string>();
        public bool Controllable;
        public long Start;
        public long TotalMs;
        public List<TaskStage> Stages = new List<TaskStage>();
        public long Submitted;
        public long Started;
        public long Finished;
        public string Batch = "";
        public bool Timing;
        public bool PauseNote;
        public bool EndUnknown;
        public bool PasswordUsed;
        public string Password = "";
        public string PasswordMode = "";
        public List<TaskPasswordRecord> Passwords = new List<TaskPasswordRecord>();
    }

    public sealed class TaskLogPaths
    {
        public string SevenZipExe = "";
        public string WinrarExe = "";
        public string BsdtarExe = "";
    }

    /// <summary>SmartZip 4.16 modules/TaskLog.ahk 的迁移（解析/格式化/步骤整理）。</summary>
    public static class TaskLog
    {
        public static string ActionName(TaskLogEntry entry)
        {
            switch (entry.Action)
            {
                case "x": return "解压";
                case "a": return "压缩";
                case "o": return "用 7-Zip 打开";
                case "copy": return "复制";
                case "t": return "检查压缩包";
                default: return "日志";
            }
        }

        public static string EntryTimingStatus(TaskLogEntry entry)
        {
            switch (entry.Result)
            {
                case "成功": return "ok";
                case "部分成功": case "跳过": case "失败": return "fail";
                case "已取消": case "已中断": return "cancel";
                default: return "run";
            }
        }

        public static bool EntryHasTiming(TaskLogEntry entry)
        {
            return entry.Timing;
        }

        public static bool HasPassword(TaskLogEntry entry)
        {
            return entry != null && (entry.PasswordUsed || !string.IsNullOrEmpty(entry.Password)
                || entry.Passwords.Count > 0);
        }

        // 未受保护时，密码库自动匹配的任务记录按旧版直接显示明文；ask/restart 模式
        // 或带密封条目的记录保持脱敏，受保护时一律脱敏。
        public static string PasswordDisplay(TaskLogEntry entry, bool vaultProtected)
        {
            if (!HasPassword(entry)) return "";
            if (vaultProtected) return "***";
            if (entry.PasswordMode != "" || entry.Passwords.Count > 0) return "***";
            if (string.IsNullOrEmpty(entry.Password) || entry.Password == "***") return "***";
            return entry.Password;
        }

        public static bool CanRevealPassword(TaskLogEntry entry)
        {
            if (entry == null) return false;
            if (entry.Passwords.Count > 0) return true;
            if (entry.PasswordMode != "" && !string.IsNullOrEmpty(entry.Password)) return true;
            return !string.IsNullOrEmpty(entry.Password) && entry.Password != "***";
        }

        public static string FormatSize(long n)
        {
            if (n < 1024) return n + " 字节";
            double value = n;
            foreach (var unit in new[] { "KB", "MB", "GB", "TB" })
            {
                value /= 1024.0;
                if (value < 1024) return value.ToString("F2", CultureInfo.InvariantCulture) + " " + unit;
            }
            return value.ToString("F2", CultureInfo.InvariantCulture) + " TB";
        }

        public static string FormatDuration(long ms)
        {
            if (ms < 0) ms = 0;
            if (ms < 1000) return ms + " 毫秒";
            var seconds = ms / 1000.0;
            if (seconds < 60) return seconds.ToString("F2", CultureInfo.InvariantCulture) + " 秒";
            var minutes = (long)Math.Floor(seconds / 60);
            return minutes + " 分 " + (seconds - minutes * 60).ToString("F1", CultureInfo.InvariantCulture) + " 秒";
        }

        public static string StageStatusText(TaskStage stage)
        {
            if (stage.Kind == "queue") return stage.Status == "run" ? "排队中" : "排队等待";
            switch (stage.Status)
            {
                case "ok": return "成功";
                case "fail": return "失败";
                case "cancel": return "已取消";
                case "skip": case "skipped": return "跳过";
                case "run": return stage.Kind == "wait" ? "等待输入" : "进行中";
                default: return "未测量";
            }
        }

        public static bool IsShortenedPath(string value)
        {
            return Regex.IsMatch(value ?? "", "(?i)^(?:<tmp>|…\\\\|[a-z]:\\\\|\\\\\\\\)[^\\r\\n]*$");
        }

        public static bool IsTaskPath(string path)
        {
            return Regex.IsMatch(path ?? "", "(?i)^(?:[a-z]:\\\\|\\\\\\\\)[^\"\\r\\n]*$");
        }

        public static bool CanRetryTask(TaskLogEntry entry)
        {
            return entry.Sources.Count > 0 && (entry.Result == "失败" || entry.Result == "部分成功"
                || entry.Result == "已取消" || entry.Result == "已中断");
        }

        public static bool CanControlTask(TaskLogEntry entry)
        {
            return entry != null && entry.Controllable && (entry.Result == "进行中" || entry.Result == "已暂停" || entry.Result == "排队中");
        }

        private static List<string> SplitLines(string text)
        {
            var result = new List<string>();
            text = text ?? "";
            var start = 0;
            for (var i = 0; i <= text.Length; i++)
            {
                if (i == text.Length || text[i] == '\n')
                {
                    var len = i - start;
                    if (len > 0 && text[start + len - 1] == '\r') len--;
                    result.Add(text.Substring(start, len));
                    start = i + 1;
                }
            }
            return result;
        }

        public static TaskLogEntry Parse(string block)
        {
            block = (block ?? "").Trim('\r', '\n', ' ', '\t');
            if (block == "") return null;
            var lines = SplitLines(block);
            var entry = new TaskLogEntry();
            var m = Regex.Match(lines[0], "^\\[(\\d{4}-\\d{2}-\\d{2} \\d{2}:\\d{2}:\\d{2})\\]\\s*(.*)$");
            if (m.Success)
            {
                entry.Time = m.Groups[1].Value;
                entry.File = m.Groups[2].Value;
                for (var ii = 1; ii < lines.Count; ii++)
                {
                    var line = lines[ii];
                    Match fm;
                    if (entry.Steps.Count > 0 && (fm = Regex.Match(line, "^    (.*)$")).Success)
                    {
                        entry.Steps[entry.Steps.Count - 1] += "\n" + fm.Groups[1].Value;
                    }
                    else if ((fm = Regex.Match(line, "^  - ?(.*)$")).Success)
                        entry.Steps.Add(fm.Groups[1].Value);
                    else if ((fm = Regex.Match(line, "^\\s*结果[:：]\\s*(.*)$")).Success)
                        entry.Result = fm.Groups[1].Value;
                    else if ((fm = Regex.Match(line, "^\\s*输出[:：]\\s*(\\d+)\\s*个文件\\s*/\\s*(\\d+)\\s*字节")).Success)
                    {
                        entry.Files = ParseLong(fm.Groups[1].Value);
                        entry.Size = ParseLong(fm.Groups[2].Value);
                    }
                    else if ((fm = Regex.Match(line, "^  任务: ([0-9A-Fa-f-]{36}) ([xaot]|copy)$")).Success)
                    {
                        entry.Key = entry.Id = fm.Groups[1].Value;
                        entry.Action = fm.Groups[2].Value;
                    }
                    else if (entry.Id != "" && (fm = Regex.Match(line, "^  进程: (\\d+) (\\d+)$")).Success)
                    {
                        entry.Owner = ParseLong(fm.Groups[1].Value);
                        entry.Token = ParseLong(fm.Groups[2].Value);
                    }
                    else if (entry.Id != "" && (fm = Regex.Match(line, "^  顺序: (\\d+)$")).Success)
                        entry.Order = ParseLong(fm.Groups[1].Value);
                    else if (entry.Id != "" && Regex.IsMatch(line, "^  可控: 1$"))
                        entry.Controllable = true;
                    else if (entry.Id != "" && (fm = Regex.Match(line, "^  代码页: (\\d+)$")).Success)
                        entry.CodePage = fm.Groups[1].Value;
                    else if (entry.Id != "" && Regex.IsMatch(line, "^  计时: 1$"))
                        entry.Timing = true;
                    else if (entry.Id != "" && (fm = Regex.Match(line, "^  批次: ([0-9A-Fa-f-]{36})$")).Success)
                        entry.Batch = fm.Groups[1].Value;
                    else if (entry.Id != "" && (fm = Regex.Match(line, "^  提交: (\\d+)$")).Success)
                        entry.Submitted = ParseLong(fm.Groups[1].Value);
                    else if (entry.Id != "" && (fm = Regex.Match(line, "^  开始: (\\d+)$")).Success)
                        entry.Started = ParseLong(fm.Groups[1].Value);
                    else if (entry.Id != "" && (fm = Regex.Match(line, "^  结束: (\\d+)$")).Success)
                        entry.Finished = ParseLong(fm.Groups[1].Value);
                    else if (entry.Id != "" && Regex.IsMatch(line, "^  暂停未剔除: 1$"))
                        entry.PauseNote = true;
                    else if (entry.Id != "" && Regex.IsMatch(line, "^  终止未知: 1$"))
                        entry.EndUnknown = true;
                    else if (entry.Id != "" && (fm = Regex.Match(line, "^  总耗时: (\\d+)$")).Success)
                        entry.TotalMs = ParseLong(fm.Groups[1].Value);
                    else if (entry.Id != "" && (fm = Regex.Match(line, "^  阶段: (\\d+) (\\d+) (\\d+) (\\d+) (ok|fail|cancel|skip|skipped|run|unknown) ([a-z]+) (.+)$")).Success)
                    {
                        entry.Stages.Add(new TaskStage
                        {
                            Id = ParseLong(fm.Groups[1].Value), Parent = ParseLong(fm.Groups[2].Value),
                            StartMs = ParseLong(fm.Groups[3].Value), DurMs = ParseLong(fm.Groups[4].Value),
                            Status = fm.Groups[5].Value, Kind = fm.Groups[6].Value, Name = fm.Groups[7].Value
                        });
                    }
                    else if (entry.Id != "" && (fm = Regex.Match(line, "^  参数: (--[a-z-]+=[^\"\\x00-\\x1F]+)$")).Success)
                    {
                        if (!Regex.IsMatch(fm.Groups[1].Value, "(?i)^--password="))
                            entry.Options.Add(fm.Groups[1].Value);
                    }
                    else if (entry.Id != "" && (fm = Regex.Match(line, "^  (输入|产物): (.*)$")).Success && IsTaskPath(fm.Groups[2].Value))
                    {
                        if (fm.Groups[1].Value == "输入") entry.Sources.Add(fm.Groups[2].Value);
                        else entry.Outputs.Add(fm.Groups[2].Value);
                    }
                    else if (entry.Id != "" && Regex.IsMatch(line, "^  密码使用: 1$"))
                        entry.PasswordUsed = true;
                    else if (entry.Id != "" && (fm = Regex.Match(line, "^  密码: (.*)$")).Success)
                        entry.Password = fm.Groups[1].Value;
                    else if (entry.Id != "" && (fm = Regex.Match(line, "^  密码模式: (ask|restart)$")).Success)
                        entry.PasswordMode = fm.Groups[1].Value;
                    else if (entry.Id != "" && (fm = Regex.Match(line, "^  密码条目: (.*)$")).Success)
                    {
                        var parts = fm.Groups[1].Value.Split('\t');
                        if (parts.Length >= 5)
                        {
                            var mode = parts.Length >= 6 ? parts[5] : "";
                            if (mode == "-") mode = "";
                            entry.Passwords.Add(new TaskPasswordRecord
                            {
                                Archive = "", Name = CacheCodec.Decode(parts[1]),
                                Depth = (int)ParseLong(parts[2]), Nested = parts[3] == "1",
                                Password = CacheCodec.Decode(parts[4]), Mode = mode
                            });
                        }
                    }
                    else if (line.Trim(' ', '\t').Length > 0)
                        entry.Steps.Add(line.Trim(' ', '\t'));
                }
                entry.Start = entry.Submitted != 0 ? entry.Submitted : entry.Started;
                if (entry.Id == "" && IsTaskPath(entry.File))
                    ReadLegacy(entry);
            }
            else
            {
                entry.Steps.Add(block);
            }
            return entry;
        }

        private static long ParseLong(string value)
        {
            long v;
            long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
            return v;
        }

        public static void ReadLegacy(TaskLogEntry entry)
        {
            entry.Action = "x";
            entry.Sources.Add(entry.File);
            var dir = Path.GetDirectoryName(entry.File) ?? "";
            var moved = new List<string>();
            var copied = new List<string>();
            var copyCancelled = false;
            foreach (var step in entry.Steps)
            {
                if (step.StartsWith("复制已取消:", StringComparison.Ordinal)) copyCancelled = true;
                var m = Regex.Match(step, "^(移动|复制): ([^\\r\\n]+)$");
                if (!m.Success) continue;
                var path = m.Groups[2].Value.StartsWith("…\\", StringComparison.Ordinal)
                    ? dir + m.Groups[2].Value.Substring(1)
                    : m.Groups[2].Value;
                if (!IsTaskPath(path)) continue;
                if (m.Groups[1].Value == "复制") copied.Add(path); else moved.Add(path);
            }
            entry.Outputs = (!copyCancelled && copied.Count > 0) ? copied : moved;
        }

        public static string ShortenStep(TaskLogPaths paths, string text, string baseDir)
        {
            if (!string.IsNullOrEmpty(baseDir))
                text = text.Replace(baseDir + "\\", "…\\");
            text = Regex.Replace(text, "[A-Za-z]:.SZ_\\d+_\\d+_\\d+", "<tmp>");
            if (paths != null)
            {
                if (!string.IsNullOrEmpty(paths.SevenZipExe)) text = text.Replace(paths.SevenZipExe, "7z.exe");
                if (!string.IsNullOrEmpty(paths.WinrarExe)) text = text.Replace(paths.WinrarExe, "WinRAR.exe");
                if (!string.IsNullOrEmpty(paths.BsdtarExe)) text = text.Replace(paths.BsdtarExe, "tar.exe");
            }
            return text;
        }

        public static string FormatTaskStep(TaskLogPaths paths, TaskLogEntry entry, string step)
        {
            var baseDir = Path.GetDirectoryName(entry.File) ?? "";
            step = Regex.Replace(step ?? "", "^\\d\\d:\\d\\d(?::\\d\\d)? ", "");
            step = step.Replace("\r\n", "\n");
            return "  - " + ShortenStep(paths, step, baseDir).Replace("\n", "\n    ");
        }

        public static List<string> FormatTaskSteps(TaskLogPaths paths, TaskLogEntry entry, string baseDir)
        {
            var steps = new List<string>();
            var prevMove = "";
            var prevDeleted = "";
            var prevRename = "";
            foreach (var raw in entry.Steps)
            {
                var value = ShortenStep(paths, (raw ?? "").Replace("\r\n", "\n"), baseDir);
                value = Regex.Replace(value, "^\\d\\d:\\d\\d(?::\\d\\d)? ", "");
                var moveTarget = prevMove;
                var deletedCopy = prevDeleted;
                var renameTarget = prevRename;
                prevMove = ""; prevDeleted = ""; prevRename = "";
                Match m;
                if ((m = Regex.Match(value, "^\\[(-?\\d+)\\] (解压|压缩) <--> (.+)$")).Success)
                    steps.Add(m.Groups[1].Value == "0" ? (m.Groups[2].Value + "完成: " + m.Groups[3].Value) : (m.Groups[2].Value + "未成功（返回值 " + m.Groups[1].Value + "）: " + m.Groups[3].Value));
                else if ((m = Regex.Match(value, "^7-Zip 探测: (.+)$")).Success)
                    steps.Add("检查压缩包: " + m.Groups[1].Value);
                else if ((m = Regex.Match(value, "^输出: (\\d+) 个文件 / (\\d+) 字节$")).Success)
                    steps.Add("解压出 " + m.Groups[1].Value + " 个文件（" + FormatSize(ParseLong(m.Groups[2].Value)) + "）");
                else if ((m = Regex.Match(value, "^嵌套: (.+)$")).Success)
                    steps.Add("开始解压里面的压缩包: " + m.Groups[1].Value);
                else if ((m = Regex.Match(value, "^解压嵌套 <--> (.+)$")).Success)
                    steps.Add("里面的压缩包解压完成: " + m.Groups[1].Value);
                else if ((m = Regex.Match(value, "^可能是分卷包\\s*<--> (.+)$")).Success)
                    steps.Add("可能是分卷包: " + m.Groups[1].Value);
                else if ((m = Regex.Match(value, "^打开 <--> (.+)$")).Success)
                    steps.Add("打开: " + m.Groups[1].Value);
                else if ((m = Regex.Match(value, "^(.+) <--> (.+)$")).Success)
                {
                    if (renameTarget != "" && m.Groups[2].Value == renameTarget) continue;
                    prevMove = m.Groups[2].Value;
                    steps.Add("移动: " + m.Groups[1].Value + " → " + m.Groups[2].Value);
                }
                else if ((m = Regex.Match(value, "^移动: (.+)$")).Success)
                {
                    if (moveTarget != "" && m.Groups[1].Value == moveTarget) continue;
                    steps.Add(value);
                }
                else if ((m = Regex.Match(value, "^复制后删除: (.+)$")).Success)
                {
                    prevDeleted = m.Groups[1].Value;
                    steps.Add("删除本地副本: " + m.Groups[1].Value);
                }
                else if ((m = Regex.Match(value, "^(?:renameExt|按规则改名): (.+?) -> (.+)$")).Success)
                {
                    prevRename = m.Groups[2].Value;
                    steps.Add("按规则改名: " + m.Groups[1].Value + " → " + m.Groups[2].Value);
                }
                else if ((m = Regex.Match(value, "^删除: (.+)（匹配 deleteExp）$")).Success)
                    steps.Add("删除: " + m.Groups[1].Value + "（命中排除规则）");
                else if (IsShortenedPath(value))
                {
                    if (deletedCopy != "" && value == deletedCopy) continue;
                    if (value == "<tmp>") steps.Add("清理临时目录");
                    else if (value.StartsWith("<tmp>\\", StringComparison.Ordinal)) steps.Add("清理: " + value);
                    else steps.Add("删除: " + value);
                }
                else steps.Add(value);
            }
            for (var i = 0; i < steps.Count; i++)
                steps[i] = steps[i].Replace("<tmp>", "临时目录").Replace("…\\", "压缩包所在目录\\");
            return steps;
        }

        public static string ToText(TaskLogPaths paths, TaskLogEntry entry, Func<TaskLogEntry, long> elapsed = null,
            bool redact = false, bool vaultProtected = true)
        {
            var text = "[" + entry.Time + "] " + entry.File + "\n";
            text += "  结果: " + (entry.Result != "" ? entry.Result : "成功") + "\n";
            if (entry.Id != "")
            {
                text += "  任务: " + entry.Id + " " + entry.Action + "\n";
                if (entry.Timing) text += "  计时: 1\n";
                if (entry.Batch != "") text += "  批次: " + entry.Batch + "\n";
                if (entry.Submitted != 0) text += "  提交: " + entry.Submitted + "\n";
                if (entry.Started != 0) text += "  开始: " + entry.Started + "\n";
                if (entry.Finished != 0) text += "  结束: " + entry.Finished + "\n";
                var totalMs = entry.TotalMs;
                if (totalMs == 0 && (entry.Result == "进行中" || entry.Result == "排队中") && elapsed != null)
                    totalMs = elapsed(entry);
                if (totalMs != 0) text += "  总耗时: " + totalMs + "\n";
                if (entry.PauseNote) text += "  暂停未剔除: 1\n";
                if (entry.EndUnknown) text += "  终止未知: 1\n";
                foreach (var stage in entry.Stages)
                {
                    text += "  阶段: " + stage.Id + " " + stage.Parent + " " + stage.StartMs + " " + stage.DurMs + " "
                        + stage.Status + " " + stage.Kind + " " + (stage.Name ?? "").Replace("\r", " ").Replace("\n", " ") + "\n";
                }
                if (entry.Result == "进行中" || entry.Result == "排队中")
                    text += "  进程: " + entry.Owner + " " + entry.Token + "\n  顺序: " + entry.Order + "\n";
                if (entry.Controllable) text += "  可控: 1\n";
                if (entry.CodePage != "") text += "  代码页: " + entry.CodePage + "\n";
                if (entry.PasswordUsed) text += "  密码使用: 1\n";
                if (redact)
                {
                    if (HasPassword(entry))
                        text += "  密码: " + PasswordDisplay(entry, vaultProtected) + "\n";
                    if (entry.PasswordMode != "") text += "  密码模式: " + entry.PasswordMode + "\n";
                }
                else
                {
                    if (entry.Password != "") text += "  密码: " + entry.Password + "\n";
                    if (entry.PasswordMode != "") text += "  密码模式: " + entry.PasswordMode + "\n";
                    for (var i = 0; i < entry.Passwords.Count; i++)
                    {
                        var rec = entry.Passwords[i];
                        text += "  密码条目: " + (i + 1) + "\t" + CacheCodec.Encode(rec.Name) + "\t" + rec.Depth + "\t"
                            + (rec.Nested ? "1" : "0") + "\t" + CacheCodec.Encode(rec.Password) + "\t"
                            + (rec.Mode != "" ? rec.Mode : "-") + "\n";
                    }
                }
                foreach (var option in entry.Options)
                    if (!Regex.IsMatch(option, "(?i)^--password="))
                        text += "  参数: " + option + "\n";
                foreach (var path in entry.Sources) text += "  输入: " + path + "\n";
                foreach (var path in entry.Outputs) text += "  产物: " + path + "\n";
            }
            if (entry.Files != 0)
                text += "  输出: " + entry.Files + " 个文件 / " + entry.Size + " 字节\n";
            foreach (var step in entry.Steps)
            {
                // Legacy logs can carry password fields as unstructured steps.
                var value = Regex.Replace(step ?? "", "(?i)--password=(?:\"[^\"\\r\\n]*\"|[^\\s\"]*)", "--password=***");
                if (redact && vaultProtected)
                    value = Regex.Replace(value, @"(?im)(密码(?:条目)?\s*[:：])[^\r\n]*", "$1 ***");
                text += FormatTaskStep(paths, entry, value) + "\n";
            }
            return text.TrimEnd('\r', '\n');
        }

        public static List<TaskStage> Timeline(TaskLogPaths paths, TaskLogEntry entry)
        {
            return new List<TaskStage>(entry.Stages);
        }

        public static long Total(TaskLogPaths paths, TaskLogEntry entry, Func<TaskLogEntry, long> elapsed = null)
        {
            var total = entry.TotalMs;
            if (entry.EndUnknown)
            {
                long last = 0;
                foreach (var stage in entry.Stages)
                    last = Math.Max(last, stage.StartMs + stage.DurMs);
                return Math.Max(total, last);
            }
            if (total != 0) return total;
            return (entry.Result == "进行中" || entry.Result == "排队中") && elapsed != null ? elapsed(entry) : 0;
        }
    }
}
