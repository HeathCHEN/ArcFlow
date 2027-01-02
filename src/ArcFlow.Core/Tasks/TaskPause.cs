using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace ArcFlow.Core.Tasks
{
    // One gate per interactive invocation. A request is acknowledged only when
    // every active producer has parked (including concurrent password tests).
    public sealed class TaskPause
    {
        private static readonly AsyncLocal<TaskPause> current = new AsyncLocal<TaskPause>();
        private readonly LiveTask live;
        private volatile bool requested;
        private int workers = 1, waiting;
        public TaskPause(LiveTask live = null) { this.live = live; }
        public bool Requested
        {
            get { return live == null ? requested : live.PauseRequested; }
            set { if (live == null) requested = value; else live.PauseRequested = value; }
        }
        public bool Paused { get { return Requested && Volatile.Read(ref waiting) >= Math.Max(1, Volatile.Read(ref workers)); } }

        private sealed class Scope : IDisposable
        {
            internal Action Release;
            public void Dispose() { Release(); }
        }

        public IDisposable Bind()
        {
            var previous = current.Value;
            current.Value = this;
            return new Scope { Release = () => current.Value = previous };
        }

        // Parallel.ForEach may use its caller to run one of the iterations.
        // Discount the joining thread and count each actual worker instead.
        internal static IDisposable Participants(int delta)
        {
            var gate = current.Value;
            if (gate == null) return null;
            Interlocked.Add(ref gate.workers, delta);
            return new Scope { Release = () => Interlocked.Add(ref gate.workers, -delta) };
        }

        [DllImport("ntdll.dll")]
        private static extern int NtSuspendProcess(IntPtr process);
        [DllImport("ntdll.dll")]
        private static extern int NtResumeProcess(IntPtr process);

        // Limit the handle to the synchronous cancellation poll on the launch
        // thread. Never look up a process by name/PID or block a pipe reader.
        [ThreadStatic] private static Process polling;
        internal static bool Poll(Process child, Func<bool> cancel)
        {
            var previous = polling;
            polling = child;
            try { return cancel(); }
            finally { polling = previous; }
        }

        public bool Check(Func<bool> cancel, Stopwatch budget = null, Action<bool> changed = null)
        {
            if (Cancelled(cancel)) return true;
            if (!Requested) return false;
            var child = polling;
            if (child != null)
            {
                // A non-suspendable engine must reach its next safe boundary
                // before reporting Paused. Keep polling for cancel meanwhile.
                try { if (child.HasExited || NtSuspendProcess(child.Handle) != 0) return false; }
                catch (EntryPointNotFoundException) { return false; }
            }
            try
            {
                if (budget != null) budget.Stop();
                Interlocked.Increment(ref waiting);
                if (changed != null) changed(true);
                while (Requested)
                {
                    if (Cancelled(cancel)) return true;
                    Thread.Sleep(40);
                }
                return Cancelled(cancel);
            }
            finally
            {
                Interlocked.Decrement(ref waiting);
                if (child != null && !child.HasExited && NtResumeProcess(child.Handle) != 0 && !child.HasExited)
                    throw new InvalidOperationException("Unable to resume the archive engine.");
                if (budget != null) budget.Start();
                if (changed != null) changed(false);
            }
        }

        private bool Cancelled(Func<bool> cancel)
        {
            return (live != null && live.CancelRequested) || (cancel != null && cancel());
        }
    }
}
