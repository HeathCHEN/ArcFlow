using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using ArcFlow.Core.Shell;
using ArcFlow.Core.Util;

namespace ArcFlow.Cli
{
    internal static partial class Program
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool ShowWindowAsync(IntPtr window, int command);

        [DllImport("user32.dll")]
        private static extern IntPtr GetLastActivePopup(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr window, uint command);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint attach, uint attachTo, bool value);

        private delegate bool EnumWindowProc(IntPtr window, IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowProc callback, IntPtr parameter);

        internal static bool IsExtractionCommand(string command)
        {
            return command == "x" || command == "xc" || command == "xhere" || command == "xto";
        }

        private static IntPtr FindTopWindow(int pid)
        {
            var found = IntPtr.Zero;
            EnumWindows((window, parameter) =>
            {
                uint owner;
                GetWindowThreadProcessId(window, out owner);
                if (owner != (uint)pid || !IsWindowVisible(window) || GetWindow(window, 4) != IntPtr.Zero) return true;
                found = window;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        private static void ActivateWindow(IntPtr handle)
        {
            if (handle == IntPtr.Zero) return;
            var target = GetLastActivePopup(handle);
            if (target == IntPtr.Zero) target = handle;
            if (IsIconic(target)) ShowWindowAsync(target, 9);
            var foreground = GetForegroundWindow();
            uint ignored;
            var foregroundThread = foreground == IntPtr.Zero ? 0 : GetWindowThreadProcessId(foreground, out ignored);
            var currentThread = GetCurrentThreadId();
            var attached = false;
            try
            {
                if (foregroundThread != 0 && foregroundThread != currentThread)
                    attached = AttachThreadInput(currentThread, foregroundThread, true);
                ShowWindowAsync(target, 5);
                BringWindowToTop(target);
                SetForegroundWindow(target);
            }
            finally
            {
                if (attached) AttachThreadInput(currentThread, foregroundThread, false);
            }
        }

        private static Action FindOwner(string key, int pid)
        {
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Executable)))
            using (process)
            {
                Mutex marker;
                if (process.Id == pid || !Mutex.TryOpenExisting(key + "." + process.Id, out marker)) continue;
                using (marker)
                {
                    IntPtr handle;
                    try
                    {
                        handle = FindTopWindow(process.Id);
                        if (handle == IntPtr.Zero) handle = process.MainWindowHandle;
                    }
                    catch (InvalidOperationException) { continue; }
                    if (handle == IntPtr.Zero) continue;
                    return () => ActivateWindow(handle);
                }
            }
            return null;
        }

        private static object ShellMember(object instance, string name, params object[] arguments)
        {
            return instance.GetType().InvokeMember(name, BindingFlags.GetProperty | BindingFlags.InvokeMethod,
                null, instance, arguments);
        }

        private static string[] ExplorerSelection(string clicked)
        {
            // Explorer 也可能在焦点漂移、非前台调用或 Shell 自动化不可用时启动菜单命令；
            // 无法可靠取得多选时退回资源管理器传入的单项路径，不阻断本次右键操作。
            try
            {
                var foreground = GetForegroundWindow();
                if (foreground != IntPtr.Zero)
                {
                    var shellType = Type.GetTypeFromProgID("Shell.Application", true);
                    if (shellType != null)
                    {
                        var shell = Activator.CreateInstance(shellType);
                        var windows = ShellMember(shell, "Windows");
                        for (var i = 0; i < (int)ShellMember(windows, "Count"); i++)
                        {
                            var window = ShellMember(windows, "Item", i);
                            if (window == null || Convert.ToInt64(ShellMember(window, "HWND")) != foreground.ToInt64()) continue;
                            var items = ShellMember(ShellMember(window, "Document"), "SelectedItems");
                            var paths = new List<string>();
                            for (var j = 0; j < (int)ShellMember(items, "Count"); j++)
                                paths.Add((string)ShellMember(ShellMember(items, "Item", j), "Path"));
                            if (paths.Contains(clicked, StringComparer.OrdinalIgnoreCase)) return paths.ToArray();
                            break;
                        }
                    }
                }
            }
            catch { }
            return new[] { clicked };
        }

        internal static int WithExtractionClaims(CliArguments cli, Func<int> run, Func<string, Action, bool> confirm)
        {
            var prefix = @"Local\ArcFlow.Selection." + NativeMutex.PathCrcKey(AppDir) + ".x.";
            var claims = new List<Mutex>();
            try
            {
                string busy = null;
                int pid;
                using (var process = Process.GetCurrentProcess()) pid = process.Id;
                NativeMutex.WithNamedMutex(prefix + "gate", 5000, "读取选中项超时。", () =>
                {
                    foreach (var path in cli.Sources.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        bool first;
                        var key = prefix + NativeMutex.PathCrcKey(path);
                        claims.Add(new Mutex(false, key, out first));
                        if (!first && busy == null) busy = path;
                        claims.Add(new Mutex(false, key + "." + pid));
                    }
                });
                if (busy != null && !cli.Silent && !confirm(busy, FindOwner(prefix + NativeMutex.PathCrcKey(busy), pid)))
                    return 1;
                // The batch ExtractionLock serializes writes, but is released before the result dialog.
                return run();
            }
            finally { foreach (var claim in claims) claim.Dispose(); }
        }

        private static int RunShell(string command, string clicked, long submitted)
        {
            if (command == "" || !ShellMenuService.Commands.Contains(command) || !Path.IsPathRooted(clicked))
                return Invalid("无效的右键命令。");
            var claims = new List<Mutex>();
            try
            {
                if (IsExtractionCommand(command))
                    return Dispatch(new[] { command, "--" }.Concat(ExplorerSelection(clicked)).ToArray(), submitted);
                var prefix = @"Local\ArcFlow.Selection." + NativeMutex.PathCrcKey(AppDir) + "." + command + ".";
                // Explorer can also launch one invocation per selected file. Claim all siblings before displaying UI.
                var paths = NativeMutex.WithNamedMutex(prefix + "gate", 5000, "读取选中项超时。", () =>
                {
                    bool first;
                    claims.Add(new Mutex(false, prefix + NativeMutex.PathCrcKey(clicked), out first));
                    if (!first) return null;
                    var selected = ExplorerSelection(clicked);
                    foreach (var path in selected)
                    {
                        if (string.Equals(path, clicked, StringComparison.OrdinalIgnoreCase)) continue;
                        claims.Add(new Mutex(false, prefix + NativeMutex.PathCrcKey(path), out first));
                        if (!first) throw new InvalidOperationException("所选文件已有任务正在处理。");
                    }
                    return selected;
                });
                return paths == null ? 0 : Dispatch(new[] { command, "--" }.Concat(paths).ToArray(), submitted);
            }
            catch (Exception ex)
            {
                InteractionWindow.Message("ArcFlow", ex.Message);
                return 1;
            }
            finally { foreach (var claim in claims) claim.Dispose(); }
        }
    }
}
