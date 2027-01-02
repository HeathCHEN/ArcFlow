using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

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

    internal static class SevenZipProgress
    {
        private static readonly Regex Row = new Regex(@"^\s*([0-9]{1,3})\s*[%％](?:\s+([0-9]+))?(?:\s+[-+T]\s+(.+))?\s*$", RegexOptions.CultureInvariant);
        private static readonly Regex Scan = new Regex(@"^\s*\d+[KMG] Scans? ", RegexOptions.CultureInvariant);

        // Complete each row only on a CR/LF/BS terminator: pipe reads can split a row
        // at any character boundary, and a prematurely parsed "44%" would lose its filename
        // while treating the remainder as an engine diagnostic.
        internal static async Task<string> Read(TextReader reader, Action<int, string> report)
        {
            var diagnostics = new StringBuilder();
            var row = new StringBuilder();
            var buffer = new char[4096];
            var last = -1;
            var lastName = "";
            int count;
            while ((count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) != 0)
            {
                for (var i = 0; i < count; i++)
                {
                    var c = buffer[i];
                    if (c != '\r' && c != '\n' && c != '\b') { row.Append(c); continue; }
                    Handle(row.ToString(), true, report, diagnostics, ref last, ref lastName);
                    row.Clear();
                }
            }
            if (row.Length != 0) Handle(row.ToString(), false, report, diagnostics, ref last, ref lastName);
            return diagnostics.ToString();
        }

        private static void Handle(string text, bool terminated, Action<int, string> report, StringBuilder diagnostics,
            ref int last, ref string lastName)
        {
            var match = Row.Match(text);
            int percent;
            if (match.Success && int.TryParse(match.Groups[1].Value, out percent) && percent <= 100)
            {
                var name = match.Groups[3].Value;
                if (name == "" && match.Groups[2].Success) name = "#" + match.Groups[2].Value;
                if (percent > last || (percent == last && name != "" && name != lastName))
                {
                    last = percent;
                    lastName = name;
                    report(percent, name);
                }
                return;
            }
            if (String.IsNullOrWhiteSpace(text) || Scan.IsMatch(text)) return;
            if (terminated) diagnostics.AppendLine(text);
            else diagnostics.Append(text);
        }
    }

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

        internal static SevenZipRunResult Extract(string exe, string args, Func<bool> cancel, Action<int, string> progress)
        {
            var last = -1;
            Action<int, string> report = null;
            if (progress != null) report = (percent, file) =>
            {
                if (percent > last) last = percent;
                progress(percent, file);
            };
            var result = Execute(exe, args + " -bsp2 -sccUTF-8", true, null, cancel, true, report);
            // 7-Zip's console engine can stop reporting after its last intermediate row
            // even when the final archive byte was written cleanly.
            if (result.Started && !result.Cancelled && result.ExitCode == 0 && last >= 0 && last < 100)
            {
                try { progress(100, ""); }
                catch { /* Completion reporting must not change the extraction result. */ }
            }
            return result;
        }

        private static SevenZipRunResult Execute(string exe, string args, bool hidden, JobObject job, Func<bool> cancel, bool capture,
            Action<int, string> progress = null)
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
                    StandardOutputEncoding = progress == null ? Encoding.Default : Encoding.UTF8,
                    StandardErrorEncoding = progress == null ? Encoding.Default : Encoding.UTF8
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
                        var errors = progress != null ? SevenZipProgress.Read(p.StandardError, progress)
                            : capture ? p.StandardError.ReadToEndAsync() : null;
                        var drainOut = capture ? null : p.StandardOutput.BaseStream.CopyToAsync(System.IO.Stream.Null);
                        var drainErr = capture ? null : p.StandardError.BaseStream.CopyToAsync(System.IO.Stream.Null);
                        while (!p.WaitForExit(100))
                        {
                            if (cancel == null || !Tasks.TaskPause.Poll(p, cancel)) continue;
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
