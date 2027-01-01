using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ArcFlow.Core.Execution
{
    /// <summary>进程级 Job Object：关闭句柄/进程退出时终止 7z 子进程树。</summary>
    public sealed class JobObject : IDisposable
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private IntPtr handle;

        public JobObject()
        {
            handle = CreateJobObjectW(IntPtr.Zero, null);
            if (handle == IntPtr.Zero) return;
            var size = IntPtr.Size == 8 ? 144 : 112;
            var info = Marshal.AllocHGlobal(size);
            try
            {
                for (var i = 0; i < size; i++) Marshal.WriteByte(info, i, 0);
                Marshal.WriteInt32(info, 16, 0x2000); // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                if (!SetInformationJobObject(handle, 9, info, (uint)size))
                {
                    CloseHandle(handle);
                    handle = IntPtr.Zero;
                }
            }
            finally { Marshal.FreeHGlobal(info); }
        }

        public bool Assign(Process process)
        {
            if (handle == IntPtr.Zero || process == null) return false;
            try { return AssignProcessToJobObject(handle, process.Handle); }
            catch { return false; }
        }

        public void Dispose()
        {
            if (handle != IntPtr.Zero)
            {
                CloseHandle(handle);
                handle = IntPtr.Zero;
            }
        }
    }

    public sealed class SevenZipRunResult
    {
        public int ExitCode = -1;
        public bool Started;
        public bool Cancelled;
        public string Error = "";
        internal string Output = "";
        internal string Diagnostics = "";
    }

    internal delegate SevenZipRunResult EngineRun(string exe, string args, Func<bool> cancel);

    internal enum AttemptKind { Succeeded, Cancelled, Unsupported, RetryableFailure, Failed }

    public sealed class SevenZipRunner
    {
        public SevenZipRunResult Run(string exePath, string args, bool hidden, JobObject job = null, Func<bool> cancel = null)
        {
            return Execute(exePath, args, hidden, job, cancel, false);
        }

        public SevenZipRunResult RunCapture(string exePath, string args, bool hidden, out string stdout, out string stderr, JobObject job = null, Func<bool> cancel = null)
        {
            var run = Execute(exePath, args, hidden, job, cancel, true);
            stdout = run.Output;
            stderr = run.Diagnostics;
            return run;
        }

        internal static SevenZipRunResult RunEngine(string exe, string args, Func<bool> cancel)
        {
            var capture = args.StartsWith("l ", StringComparison.Ordinal)
                || args.StartsWith("t ", StringComparison.Ordinal)
                || args.StartsWith("x ", StringComparison.Ordinal)
                || args.StartsWith("lb ", StringComparison.Ordinal)
                || args.StartsWith("lt ", StringComparison.Ordinal)
                || args.StartsWith("-tvf ", StringComparison.Ordinal);
            return Execute(exe, args, true, null, cancel, capture);
        }

        internal static AttemptKind Classify(SevenZipRunResult run)
        {
            if (run.Cancelled || run.ExitCode == 255) return AttemptKind.Cancelled;
            if (!run.Started || run.Error != "" || run.ExitCode < 0) return AttemptKind.Failed;
            if (run.ExitCode == 0) return AttemptKind.Succeeded;
            // Only 7-Zip's fatal archive error warrants another engine. A warning,
            // resource failure or invalid invocation must not silently change policy.
            return run.ExitCode == 2 ? AttemptKind.RetryableFailure : AttemptKind.Failed;
        }

        private static SevenZipRunResult Execute(string exe, string args, bool hidden, JobObject job, Func<bool> cancel, bool capture)
        {
            var result = new SevenZipRunResult();
            try
            {
                if (cancel != null && cancel()) { result.Cancelled = true; return result; }
                var psi = new ProcessStartInfo
                {
                    FileName = exe, Arguments = args ?? "", UseShellExecute = false,
                    CreateNoWindow = hidden, RedirectStandardInput = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = System.Text.Encoding.Default,
                    StandardErrorEncoding = System.Text.Encoding.Default
                };
                if (hidden) psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (var owned = job == null ? new JobObject() : null)
                using (var p = new Process { StartInfo = psi })
                {
                    if (!p.Start()) { result.Error = "无法启动引擎"; return result; }
                    result.Started = true;
                    try
                    {
                        (job ?? owned).Assign(p);
                        p.StandardInput.Close();
                        var output = capture ? p.StandardOutput.ReadToEndAsync() : null;
                        var errors = capture ? p.StandardError.ReadToEndAsync() : null;
                        var drainOut = capture ? null : p.StandardOutput.BaseStream.CopyToAsync(System.IO.Stream.Null);
                        var drainErr = capture ? null : p.StandardError.BaseStream.CopyToAsync(System.IO.Stream.Null);
                        while (!p.WaitForExit(100))
                        {
                            if (cancel == null || !cancel()) continue;
                            result.Cancelled = true;
                            break;
                        }
                        if (owned != null) owned.Dispose();
                        if (result.Cancelled && !p.HasExited) p.Kill();
                        p.WaitForExit();
                        if (capture)
                        {
                            result.Output = output.Result;
                            result.Diagnostics = errors.Result;
                        }
                        else System.Threading.Tasks.Task.WaitAll(drainOut, drainErr);
                        if (cancel != null && cancel()) result.Cancelled = true;
                        if (!result.Cancelled) result.ExitCode = p.ExitCode;
                    }
                    finally
                    {
                        if (owned != null) owned.Dispose();
                        if (!p.HasExited)
                        {
                            try { p.Kill(); }
                            finally { p.WaitForExit(); }
                        }
                    }
                }
            }
            catch (Exception ex) { result.Error = ex.Message; result.ExitCode = -1; }
            return result;
        }
    }
}
