using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using ArcFlow.Core.Config;

namespace ArcFlow.Core.Util
{
    /// <summary>
    /// 旧版 Tasks.ahk Loging / EntryAndCli ExitLog 的迁移。
    /// logLevel 控制 log.txt（1..5 级过滤），cmdLog 控制 cmdLog.txt（原始引擎命令与输出）。
    /// 密码库受保护时禁用 cmdLog.txt；两个日志都始终脱敏密码参数，并限制单文件大小。
    /// 默认 logLevel=0、cmdLog=0，不创建任何日志文件。
    /// </summary>
    public sealed class DebugLog
    {
        public const long DefaultMaxBytes = 2 * 1024 * 1024;
        public const int CommandOutputLimit = 65536;

        public readonly string AppDir;
        public readonly string LogPath;
        public readonly string CmdLogPath;
        public readonly int LogLevel;
        public readonly bool CmdEnabled;
        public readonly bool VaultProtected;
        public long MaxBytes;

        public bool Enabled { get { return LogLevel > 0 || CmdEnabled; } }

        public DebugLog(ConfigSnapshot config)
            : this(config == null ? "" : config.AppDir,
                   config == null ? 0 : config.GetInt("logLevel", 0),
                   config != null && config.GetBool("cmdLog", false),
                   config != null && config.IsVaultProtected(),
                   DefaultMaxBytes)
        {
        }

        public DebugLog(string appDir, int logLevel, bool cmdLog, bool vaultProtected, long maxBytes = DefaultMaxBytes)
        {
            AppDir = appDir ?? "";
            LogPath = AppDir == "" ? "" : Path.Combine(AppDir, "log.txt");
            CmdLogPath = AppDir == "" ? "" : Path.Combine(AppDir, "cmdLog.txt");
            LogLevel = logLevel < 0 ? 0 : logLevel > 5 ? 5 : logLevel;
            VaultProtected = vaultProtected;
            CmdEnabled = cmdLog && !vaultProtected;
            MaxBytes = maxBytes < 128 ? 128 : maxBytes;
        }

        public static string RedactSecrets(string text)
        {
            text = text ?? "";
            // PathUtil.QuoteArg 会把整个 -p<密码> 参数包在引号里（"‑p密码"），
            // 两种形态都必须脱敏，避免真实密码落进 log.txt / cmdLog.txt。
            text = Regex.Replace(text, "(?i)\"-p(?:\"[^\"\\r\\n]*\"|[^\"\\r\\n]*)\"", "\"-p***\"");
            text = Regex.Replace(text, "(?i)(?:^|\\s)-p(?:\"[^\"\\r\\n]*\"|[^\\s\"]*)", " -p***");
            text = Regex.Replace(text, "(?i)\"--password=(?:\"[^\"\\r\\n]*\"|[^\"\\r\\n]*)\"", "\"--password=***\"");
            text = Regex.Replace(text, "(?i)--password=(?:\"[^\"\\r\\n]*\"|[^\\s\"]*)", "--password=***");
            text = Regex.Replace(text, @"(?im)^(\s*匹配:\s*).*$", "$1***");
            return text;
        }

        public static string LevelName(int level)
        {
            switch (level)
            {
                case 1: return "删除";
                case 2: return "重命名";
                case 3: return "命令行错误";
                case 4: return "命令行正确";
                case 5: return "其他";
                default: return "其他";
            }
        }

        /// <summary>写入 log.txt；level 与旧版 Loging 相同（0/1/2/3/4/5），只有 logLevel 达到该级别才记录。</summary>
        public bool Log(string text, int level = 5, int lineNum = 0, long elapsedMs = 0)
        {
            if (string.IsNullOrEmpty(text) || LogLevel <= 0 || level < 1 || level > 5 || level > LogLevel) return false;
            if (LogPath == "") return false;
            var body = RedactSecrets(text);
            var entry = "[" + LevelName(level) + "] [" + lineNum + "] [" + elapsedMs + "ms] ["
                + DateTime.Now.ToString("yyyy/M/d H:m:s") + "]\n" + body + "\n\n";
            return AppendBounded(LogPath, entry);
        }

        /// <summary>写入 cmdLog.txt；密码库受保护时整个 cmdLog 禁用（与旧版一致）。</summary>
        public bool LogCommand(string args, string output, int exitCode)
        {
            if (CmdLogPath == "" || !CmdEnabled) return false;
            var sb = new StringBuilder();
            sb.Append("#####\n");
            sb.Append(RedactSecrets(args ?? "")).Append('\n');
            sb.Append("[").Append(exitCode).Append("] ")
                .Append(RedactSecrets(output ?? "")).Append('\n');
            return AppendBounded(CmdLogPath, sb.ToString());
        }

        /// <summary>一次引擎调用的日志：cmdLog.txt 记录命令/输出，log.txt 按错误/成功级别记录脱敏命令。</summary>
        public void LogEngine(string args, string output, int exitCode)
        {
            if (!Enabled) return;
            var safeArgs = RedactSecrets(args ?? "");
            LogCommand(args, output, exitCode);
            var failed = exitCode != 0 && exitCode != 1;
            Log(safeArgs, failed ? 3 : 4);
        }

        private bool AppendBounded(string path, string entry)
        {
            if (entry.Length > 262144) entry = entry.Substring(0, 262144);
            try
            {
                var mutex = "Local\\ArcFlow.DebugLog." + NativeMutex.PathCrcKey(path);
                NativeMutex.WithNamedMutex(mutex, 1000, "调试日志暂时无法访问。", () =>
                {
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    var bytes = new UTF8Encoding(false).GetBytes(entry);
                    if (bytes.Length > MaxBytes) bytes = TrimBytes(bytes, (int)MaxBytes);
                    if (File.Exists(path))
                    {
                        var length = new FileInfo(path).Length;
                        if (length + bytes.Length > MaxBytes)
                        {
                            var archive = path + ".1";
                            try { if (File.Exists(archive)) File.Delete(archive); } catch { }
                            try { File.Move(path, archive); } catch { }
                        }
                    }
                    using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                        stream.Write(bytes, 0, bytes.Length);
                    RotateIfOversized(path);
                });
                return true;
            }
            catch
            {
                // 调试日志失败绝不能影响真实解压/复制结果。
                return false;
            }
        }

        private void RotateIfOversized(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Length <= MaxBytes) return;
                var archive = path + ".1";
                if (File.Exists(archive)) File.Delete(archive);
                var bytes = File.ReadAllBytes(path);
                var keep = (int)Math.Min(bytes.Length, MaxBytes);
                File.Delete(path);
                using (var stream = new FileStream(archive, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                    stream.Write(bytes, bytes.Length - keep, keep);
            }
            catch { }
        }

        private static byte[] TrimBytes(byte[] bytes, int max)
        {
            if (bytes.Length <= max) return bytes;
            var result = new byte[max];
            Buffer.BlockCopy(bytes, bytes.Length - max, result, 0, max);
            return result;
        }
    }
}
