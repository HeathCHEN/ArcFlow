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

        internal static bool IsExtractionCommand(string command)
        {
            return command == "x" || command == "xc" || command == "xhere" || command == "xto";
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
                    try { handle = process.MainWindowHandle; }
                    catch (InvalidOperationException) { continue; }
                    if (handle == IntPtr.Zero) continue;
                    return () =>
                    {
                        if (IsIconic(handle)) ShowWindowAsync(handle, 9);
                        SetForegroundWindow(GetLastActivePopup(handle));
                    };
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
            var foreground = GetForegroundWindow();
            var shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true));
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
            }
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
