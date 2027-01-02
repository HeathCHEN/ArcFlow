using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Tasks
{
    // Only the running invocation observes control signals. Never act on a PID from a log.
    public sealed class LiveTask : IDisposable
    {
        private readonly EventWaitHandle pause, cancel, running;
        private readonly FileStream file;
        public readonly string Id = Guid.NewGuid().ToString("D");

        private static string Prefix(string appDir)
        {
            return "ArcFlow.Live." + NativeMutex.PathCrcKey(appDir) + ".";
        }

        public LiveTask(string appDir, string action, IEnumerable<string> sources, long submitted)
        {
            var name = Prefix(appDir) + Id;
            var entry = TaskLogWriter.BuildEntry(action, "ok", sources, new string[0], new string[0],
                DateTime.Now, submitted, submitted, Id);
            entry.Result = "进行中";
            entry.Finished = 0;
            var bytes = Encoding.UTF8.GetBytes(TaskLog.ToText(new TaskLogPaths(), entry));
            pause = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\" + name + ".pause");
            cancel = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\" + name + ".cancel");
            running = new EventWaitHandle(action != "x", EventResetMode.ManualReset, @"Local\" + name + ".running");
            file = new FileStream(Path.Combine(Path.GetTempPath(), name), FileMode.CreateNew, FileAccess.Write,
                FileShare.Read | FileShare.Delete, 4096, FileOptions.DeleteOnClose);
            file.Write(bytes, 0, bytes.Length);
            file.Flush();
        }

        public void Started() { running.Set(); }

        internal bool CancelRequested { get { return cancel.WaitOne(0); } }
        internal bool PauseRequested
        {
            get { return pause.WaitOne(0); }
            set { if (value) pause.Set(); else pause.Reset(); }
        }

        public bool Check(Func<bool> localCancel)
        {
            while (pause.WaitOne(0))
                if (cancel.WaitOne(100) || (localCancel != null && localCancel())) return true;
            return cancel.WaitOne(0) || (localCancel != null && localCancel());
        }

        public static List<TaskLogEntry> Read(string appDir)
        {
            var entries = new List<TaskLogEntry>();
            var prefix = Prefix(appDir);
            foreach (var path in Directory.GetFiles(Path.GetTempPath(), prefix + "*"))
            {
                try
                {
                    var name = Path.GetFileName(path);
                    Guid id;
                    if (!Guid.TryParseExact(name.Substring(prefix.Length), "D", out id)) continue;
                    using (var signal = EventWaitHandle.OpenExisting(@"Local\" + name + ".pause"))
                    using (var active = EventWaitHandle.OpenExisting(@"Local\" + name + ".running"))
                    using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(stream))
                    {
                        if (stream.Length == 0 || stream.Length > 1024 * 1024) continue;
                        var entry = TaskLog.Parse(reader.ReadToEnd());
                        if (entry == null || entry.Id != id.ToString("D")) continue;
                        entry.Controllable = true;
                        entry.Result = signal.WaitOne(0) ? "已暂停" : active.WaitOne(0) ? "进行中" : "排队中";
                        entry.TotalMs = (long)((Stopwatch.GetTimestamp() - entry.Started) * 1000.0 / Stopwatch.Frequency);
                        entries.Add(entry);
                    }
                }
                catch (WaitHandleCannotBeOpenedException) { } // Task exited between enumeration and open.
                catch (FileNotFoundException) { }
            }
            return entries;
        }

        public static void Control(string appDir, TaskLogEntry entry, string operation)
        {
            if (!TaskLog.CanControlTask(entry)) throw new InvalidOperationException("任务已结束。");
            var name = @"Local\" + Prefix(appDir) + entry.Id;
            using (var signal = EventWaitHandle.OpenExisting(name + (operation == "cancel-task" ? ".cancel" : ".pause")))
            {
                if (operation == "resume-task") signal.Reset();
                else if (operation == "pause-task" || operation == "cancel-task") signal.Set();
                else throw new ArgumentException("未知任务操作。");
            }
        }

        public void Dispose()
        {
            file.Dispose();
            pause.Dispose();
            cancel.Dispose();
            running.Dispose();
        }
    }
}
