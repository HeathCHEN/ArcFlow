using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ArcFlow.Core.Watch
{
    public sealed class WatchProcessInfo
    {
        public int Pid;
        public string ExePath = "";
        public string ProcessName = "";
        public DateTime? StartTimeUtc;
    }

    /// <summary>旧版 SmartZip 监视器进程/隐藏窗口控制抽象，便于在隔离测试中验证安全边界。</summary>
    public interface ILegacyWatcherControl
    {
        bool TryGetProcess(int pid, out WatchProcessInfo info);
        bool HasLegacyWindow(int pid);
        bool CloseLegacyWindow(int pid);
        bool WaitForExit(int pid, int timeoutMilliseconds);
        bool Terminate(int pid);
    }

    /// <summary>
    /// 生产实现：只通过 PID/可执行文件路径/旧版隐藏窗口（标题包含 SmartZip 目录监视）确认旧版监视器，
    /// 不按进程名批量结束无关进程。测试使用假实现，不接触真实进程。
    /// </summary>
    public sealed class WindowsLegacyWatcherControl : ILegacyWatcherControl
    {
        public static readonly WindowsLegacyWatcherControl Default = new WindowsLegacyWatcherControl();

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private const uint WmClose = 0x0010;

        public bool TryGetProcess(int pid, out WatchProcessInfo info)
        {
            info = null;
            if (pid <= 0) return false;
            Process process;
            try { process = Process.GetProcessById(pid); }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch
            {
                info = new WatchProcessInfo { Pid = pid };
                return true;
            }
            try
            {
                using (process)
                {
                    if (process.HasExited) return false;
                    var exe = "";
                    try { exe = process.MainModule == null ? "" : process.MainModule.FileName ?? ""; }
                    catch { }
                    var name = "";
                    try { name = process.ProcessName ?? ""; }
                    catch { }
                    DateTime? started = null;
                    try { started = process.StartTime.ToUniversalTime(); }
                    catch { }
                    info = new WatchProcessInfo { Pid = pid, ExePath = exe, ProcessName = name, StartTimeUtc = started };
                    return true;
                }
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch
            {
                info = new WatchProcessInfo { Pid = pid };
                return true;
            }
        }

        private static List<IntPtr> FindLegacyWindows(int pid)
        {
            var found = new List<IntPtr>();
            if (pid <= 0) return found;
            try
            {
                EnumWindows((hWnd, lParam) =>
                {
                    uint owner;
                    GetWindowThreadProcessId(hWnd, out owner);
                    if (owner != (uint)pid) return true;
                    var length = GetWindowTextLength(hWnd);
                    if (length <= 0) return true;
                    var buffer = new StringBuilder(length + 1);
                    GetWindowText(hWnd, buffer, buffer.Capacity);
                    var title = buffer.ToString();
                    if (title.IndexOf("SmartZip", StringComparison.OrdinalIgnoreCase) >= 0
                        && title.IndexOf("目录监视", StringComparison.Ordinal) >= 0)
                        found.Add(hWnd);
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
            return found;
        }

        public bool HasLegacyWindow(int pid)
        {
            return FindLegacyWindows(pid).Count > 0;
        }

        public bool CloseLegacyWindow(int pid)
        {
            var windows = FindLegacyWindows(pid);
            if (windows.Count == 0) return false;
            var posted = false;
            foreach (var window in windows)
            {
                try { if (PostMessage(window, WmClose, IntPtr.Zero, IntPtr.Zero)) posted = true; }
                catch { }
            }
            return posted;
        }

        public bool WaitForExit(int pid, int timeoutMilliseconds)
        {
            if (pid <= 0) return true;
            if (timeoutMilliseconds < 0) timeoutMilliseconds = 0;
            Process process;
            try { process = Process.GetProcessById(pid); }
            catch (ArgumentException) { return true; }
            catch (InvalidOperationException) { return true; }
            catch { return false; }
            try
            {
                using (process)
                {
                    if (process.HasExited) return true;
                    try { return process.WaitForExit(timeoutMilliseconds); }
                    catch { return process.HasExited; }
                }
            }
            catch (ArgumentException) { return true; }
            catch (InvalidOperationException) { return true; }
            catch { return false; }
        }

        public bool Terminate(int pid)
        {
            if (pid <= 0) return false;
            try
            {
                using (var process = Process.GetProcessById(pid))
                {
                    if (process.HasExited) return true;
                    process.Kill();
                    return true;
                }
            }
            catch (ArgumentException) { return true; }
            catch (InvalidOperationException) { return true; }
            catch { return false; }
        }
    }
}
