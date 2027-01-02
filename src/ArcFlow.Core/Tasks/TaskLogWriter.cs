using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Tasks
{
    /// <summary>任务日志落盘（ArcFlow.log，兼容旧版 SmartZip.log）；状态归本次调用的 entry/history。</summary>
    public static class TaskLogWriter
    {
        public static void RecordPassword(TaskLogEntry entry, string password, VaultData vault, VaultCredential credential)
        {
            RecordPassword(entry, password, vault != null, vault, credential);
        }

        public static void RecordPassword(TaskLogEntry entry, string password, bool vaultProtected,
            VaultData vault, VaultCredential credential)
        {
            if (string.IsNullOrEmpty(password)) return;
            entry.PasswordUsed = true;
            entry.PasswordMode = "";
            entry.Passwords.Clear();
            if (!vaultProtected)
            {
                // 旧版 4.16 未开启密码库保护时任务记录保存明文，任务详情/结果通知直接显示；
                // 含换行的密码无法单行保存，退回脱敏，避免破坏日志格式或注入字段。
                entry.Password = password.IndexOf('\r') >= 0 || password.IndexOf('\n') >= 0 ? "***" : password;
                return;
            }
            entry.Password = "***";
            if (vault == null || credential == null || !PasswordVault.Matches(vault, credential)) return;
            entry.PasswordMode = vault.Mode;
            entry.Passwords.Add(new TaskPasswordRecord
            {
                Mode = vault.Mode,
                Password = PasswordVault.Seal("ArcFlow.Task:" + entry.Id + "\n" + password, credential, vault.Mode)
            });
        }

        public static string RevealPassword(TaskLogEntry entry, string unlock)
        {
            return RevealPassword(entry, unlock, null);
        }

        public static string RevealPassword(TaskLogEntry entry, string unlock, VaultData currentVault)
        {
            if (entry == null) throw new InvalidOperationException("没有可解锁的任务密码。");
            if (entry.Passwords.Count > 0)
            {
                var vault = PasswordVault.Parse(entry.Passwords[0].Password);
                if (vault == null) throw new InvalidOperationException("无法读取任务密码。");
                var value = PasswordVault.Open(vault, PasswordVault.Derive(unlock, vault.Salt));
                var prefix = "ArcFlow.Task:" + entry.Id + "\n";
                if (!value.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidOperationException("任务密码记录不匹配。");
                return value.Substring(prefix.Length);
            }
            if (!string.IsNullOrEmpty(entry.PasswordMode))
            {
                if (string.IsNullOrEmpty(entry.Password) || entry.Password == "***")
                    throw new InvalidOperationException("此任务没有记录可显示的解压密码。");
                // 旧版受保护记录把密封数据直接存在「密码」字段，密码模式为 ask/restart。
                var block = "[passwordVault]\r\nversion=1\r\nmode=" + entry.PasswordMode + "\r\ndata1=" + entry.Password + "\r\n";
                var vault = PasswordVault.Parse(block);
                if (vault == null) throw new InvalidOperationException("无法读取任务密码。");
                return PasswordVault.Open(vault, PasswordVault.Derive(unlock, vault.Salt));
            }
            if (!string.IsNullOrEmpty(entry.Password) && entry.Password != "***")
            {
                // 未开保护时保存的明文记录，之后开启保护：仍需验证当前密码库解锁密码后才可显示。
                if (currentVault == null) throw new InvalidOperationException("请先解锁密码库。");
                PasswordVault.Unlock(currentVault, unlock);
                return entry.Password;
            }
            throw new InvalidOperationException("没有可解锁的任务密码。");
        }

        public const string Divider = "\n===== ArcFlow log =====\n";
        public const string LegacyDivider = "\n===== SmartZip log =====\n";

        public static string[] SplitBlocks(string text)
        {
            text = text ?? "";
            text = text.Replace(LegacyDivider, Divider);
            return text.Split(new[] { Divider }, StringSplitOptions.RemoveEmptyEntries);
        }

        public static string ResultText(string status)
        {
            switch (status)
            {
                case "ok": return "成功";
                case "partial": return "部分成功";
                case "cancelled": return "已取消";
                case "skipped": return "跳过";
                default: return "失败";
            }
        }

        public static TaskLogEntry BuildEntry(string action, string status, IEnumerable<string> sources,
            IEnumerable<string> options, IEnumerable<string> steps, DateTime time, long start, long end, string id = null)
        {
            if (String.IsNullOrEmpty(id)) id = Guid.NewGuid().ToString().ToUpperInvariant();
            var entry = new TaskLogEntry
            {
                Time = time.ToString("yyyy-MM-dd HH:mm:ss"),
                Result = ResultText(status),
                Action = action ?? "x",
                Id = id,
                Key = id,
                Timing = true,
                Submitted = start, Started = start, Finished = end,
                TotalMs = (long)((end - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency)
            };
            entry.Sources.AddRange(sources);
            entry.File = entry.Sources.Count > 0 ? entry.Sources[0] : "";
            foreach (var opt in options)
            {
                if (String.IsNullOrEmpty(opt) || Regex.IsMatch(opt, @"(?i)^--(password|result)=|[\r\n]")) continue;
                if (opt.StartsWith("--code-page=", StringComparison.Ordinal)) entry.CodePage = opt.Substring(12);
                entry.Options.Add(opt);
            }
            entry.Steps.AddRange(steps);
            return entry;
        }

        public static TaskLogEntry BuildExtractionEntry(ExtractionResult result, string displaySource, string action = "x",
            ArcFlow.Core.Config.ConfigSnapshot config = null)
        {
            var entry = BuildEntry(action, result.Status, result.Sources, result.LogOptions, result.Steps,
                result.StartTime, result.StartQpc, result.EndQpc, result.TaskId);
            if (!String.IsNullOrEmpty(displaySource)) entry.File = displaySource;
            entry.TotalMs = result.DurationMs;
            entry.Outputs.AddRange(result.Outputs);
            foreach (var copy in result.Copies) entry.Steps.Add("复制到: " + copy.Path);
            foreach (var output in result.Outputs)
            {
                try { if (File.Exists(output)) { entry.Size += new FileInfo(output).Length; entry.Files++; } }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            foreach (var issue in result.Errors) entry.Steps.Add("失败: " + issue.Path + " " + issue.Message);
            foreach (var issue in result.Skips) entry.Steps.Add("跳过: " + issue.Path + " " + issue.Message);
            if (!string.IsNullOrEmpty(result.ExtractedPassword))
            {
                var vaultProtected = config != null && config.IsVaultProtected();
                VaultData vault = null;
                VaultCredential credential = result.TaskCredential;
                if (vaultProtected)
                {
                    try { vault = PasswordVault.Parse(config.ToText()); }
                    catch { vault = null; }
                    if (credential == null)
                    {
                        try { credential = PasswordVaultAccess.Resolve(config); }
                        catch { credential = null; }
                    }
                }
                RecordPassword(entry, result.ExtractedPassword, vaultProtected, vault, credential);
            }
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
                if (File.Exists(logPath))
                {
                    var text = File.ReadAllText(logPath, new UTF8Encoding(false, true));
                    var parts = SplitBlocks(text);
                    foreach (var part in parts)
                    {
                        var trimmed = part.Trim('\r', '\n', ' ', '\t');
                        if (trimmed != "") history.Add(trimmed);
                    }
                }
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
