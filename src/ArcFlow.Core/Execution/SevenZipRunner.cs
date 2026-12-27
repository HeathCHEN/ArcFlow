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
    }

    public sealed class SevenZipRunner
    {
        public SevenZipRunResult Run(string exePath, string args, bool hidden, JobObject job = null, Func<bool> cancel = null)
        {
            var result = new SevenZipRunResult();
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = args ?? "",
                    UseShellExecute = false,
                    CreateNoWindow = hidden,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                if (hidden)
                {
                    psi.WindowStyle = ProcessWindowStyle.Hidden;
                }
                using (var p = new Process { StartInfo = psi })
                {
                    if (!p.Start())
                    {
                        result.Error = "无法启动 7-Zip";
                        return result;
                    }
                    try { p.StandardInput.Close(); } catch { }
                    result.Started = true;
                    if (job != null) job.Assign(p);
                    var outTask = p.StandardOutput.ReadToEndAsync();
                    var errTask = p.StandardError.ReadToEndAsync();
                    while (!p.WaitForExit(150))
                    {
                        if (cancel != null && cancel())
                        {
                            result.Cancelled = true;
                            try { if (!p.HasExited) p.Kill(); } catch { }
                            try { p.WaitForExit(2000); } catch { }
                            result.ExitCode = -1;
                            return result;
                        }
                    }
                    result.ExitCode = p.ExitCode;
                    try { var ignored = outTask.Result; } catch { }
                    try { var ignored = errTask.Result; } catch { }
                }
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                result.ExitCode = -1;
            }
            return result;
        }

        public SevenZipRunResult RunCapture(string exePath, string args, bool hidden, out string stdout, out string stderr, JobObject job = null, Func<bool> cancel = null)
        {
            stdout = "";
            stderr = "";
            var result = new SevenZipRunResult();
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = args ?? "",
                    UseShellExecute = false,
                    CreateNoWindow = hidden,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = System.Text.Encoding.Default,
                    StandardErrorEncoding = System.Text.Encoding.Default
                };
                if (hidden) psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (var p = new Process { StartInfo = psi })
                {
                    if (!p.Start())
                    {
                        result.Error = "无法启动 7-Zip";
                        return result;
                    }
                    try { p.StandardInput.Close(); } catch { }
                    result.Started = true;
                    if (job != null) job.Assign(p);
                    var outTask = p.StandardOutput.ReadToEndAsync();
                    var errTask = p.StandardError.ReadToEndAsync();
                    while (!p.WaitForExit(150))
                    {
                        if (cancel != null && cancel())
                        {
                            result.Cancelled = true;
                            try { if (!p.HasExited) p.Kill(); } catch { }
                            try { p.WaitForExit(2000); } catch { }
                            result.ExitCode = -1;
                            break;
                        }
                    }
                    if (!result.Cancelled) result.ExitCode = p.ExitCode;
                    try { stdout = outTask.Result ?? ""; } catch { }
                    try { stderr = errTask.Result ?? ""; } catch { }
                }
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                result.ExitCode = -1;
            }
            return result;
        }
    }
}
