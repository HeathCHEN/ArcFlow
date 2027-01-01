using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Watch
{
    public sealed class WatchNotifyMessage
    {
        public string Title = "";
        public string Body = "";
        public string Kind = "";
        public bool Success;
        public string OutputPath = "";
        public string Chain = "";
        public string Source = "";
        public string FilePath = "";
    }

    /// <summary>
    /// 下载监视系统通知队列（旧版 WatchNotifyHost.ahk 的迁移）：
    /// watcher 把通知原子写入队列，独立隐藏进程 --watch-notify 显示并处理点击。
    /// watcher 退出后宿主仍在，点击旧通知仍可打开产物位置或任务列表。
    /// </summary>
    public static class WatchNotifyQueue
    {
        public const string HostArgument = "--watch-notify";

        private static string PathCrc(string text)
        {
            var bytes = Encoding.UTF8.GetBytes((text ?? "").ToLowerInvariant());
            return EmbeddedArchive.ComputeCrc32(bytes, 0, bytes.Length).ToString("X8");
        }

        public static string QueueRoot(string dataDir)
        {
            return Path.Combine(dataDir ?? "", "watch-notify");
        }

        public static string QueueDirectory(string dataDir, string exePath)
        {
            return Path.Combine(QueueRoot(dataDir), PathCrc(exePath ?? ""));
        }

        public static string MutexName(string queueDir)
        {
            return "Local\\ArcFlow.WatchNotify." + PathCrc(queueDir ?? "");
        }

        public static bool IsHostRunning(string queueDir)
        {
            try
            {
                using (Mutex.OpenExisting(MutexName(queueDir))) return true;
            }
            catch (WaitHandleCannotBeOpenedException) { return false; }
            catch (UnauthorizedAccessException) { return true; }
            catch { return false; }
        }

        public static bool EnsureHost(string exePath, string queueDir)
        {
            if (IsHostRunning(queueDir)) return true;
            try
            {
                if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return false;
                if (Directory.Exists(queueDir) == false) Directory.CreateDirectory(queueDir);
                var dir = Path.GetDirectoryName(exePath) ?? "";
                var info = new ProcessStartInfo(exePath, HostArgument + " " + PathUtil.QuoteArg(queueDir))
                {
                    WorkingDirectory = dir, UseShellExecute = false,
                    CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
                };
                using (var process = Process.Start(info)) { return process != null; }
            }
            catch { return false; }
        }

        private static long notifySequence;

        public static bool Publish(string queueDir, string title, WatchNotification notice)
        {
            if (string.IsNullOrEmpty(queueDir) || notice == null) return false;
            try
            {
                if (!Directory.Exists(queueDir)) Directory.CreateDirectory(queueDir);
                string file = "";
                string tmp = "";
                var tick = DateTime.UtcNow.Ticks;
                for (var i = 0; i < 50; i++)
                {
                    var seq = Interlocked.Increment(ref notifySequence);
                    var baseName = tick.ToString("D19") + "-" + seq.ToString("D6");
                    file = Path.Combine(queueDir, baseName + ".txt");
                    tmp = Path.Combine(queueDir, baseName + ".tmp");
                    if (!File.Exists(file) && !File.Exists(tmp)) break;
                    file = "";
                }
                if (file == "") return false;
                var text = CacheCodec.Encode(title ?? "") + "\n"
                    + CacheCodec.Encode(notice.Message ?? "") + "\n"
                    + CacheCodec.Encode(notice.Kind ?? "") + "\n"
                    + (notice.Success ? "1" : "0") + "\n"
                    + CacheCodec.Encode(notice.OutputPath ?? "") + "\n"
                    + CacheCodec.Encode(notice.Chain ?? "") + "\n"
                    + CacheCodec.Encode(notice.Source ?? "");
                var encoding = new UTF8Encoding(false);
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                File.WriteAllText(tmp, text, encoding);
                File.Move(tmp, file);
                return true;
            }
            catch { return false; }
        }

        public static List<WatchNotifyMessage> Drain(string queueDir)
        {
            var list = new List<WatchNotifyMessage>();
            if (string.IsNullOrEmpty(queueDir) || !Directory.Exists(queueDir)) return list;
            string[] names;
            try { names = Directory.GetFiles(queueDir, "*.txt"); }
            catch { return list; }
            Array.Sort(names, StringComparer.OrdinalIgnoreCase);
            foreach (var path in names)
            {
                string text;
                try { text = File.ReadAllText(path, new UTF8Encoding(false)); }
                catch { continue; }
                try { File.Delete(path); }
                catch { continue; }
                if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
                var lines = text.Split('\n');
                for (var i = 0; i < lines.Length; i++)
                    if (lines[i].EndsWith("\r", StringComparison.Ordinal)) lines[i] = lines[i].Substring(0, lines[i].Length - 1);
                var message = new WatchNotifyMessage
                {
                    FilePath = path,
                    Title = lines.Length > 0 ? CacheCodec.Decode(lines[0]) : "",
                    Body = lines.Length > 1 ? CacheCodec.Decode(lines[1]) : "",
                    Kind = lines.Length > 2 ? CacheCodec.Decode(lines[2]) : "",
                    Success = lines.Length > 3 && lines[3].Trim() == "1",
                    OutputPath = lines.Length > 4 ? CacheCodec.Decode(lines[4]) : "",
                    Chain = lines.Length > 5 ? CacheCodec.Decode(lines[5]) : "",
                    Source = lines.Length > 6 ? CacheCodec.Decode(lines[6]) : ""
                };
                list.Add(message);
            }
            return list;
        }

        public static WatchClickPlan ResolveClick(WatchNotifyMessage message)
        {
            if (message == null) return new WatchClickPlan();
            return WatchNotificationClick.Resolve(message.Kind, message.Success, message.OutputPath);
        }
    }
}
