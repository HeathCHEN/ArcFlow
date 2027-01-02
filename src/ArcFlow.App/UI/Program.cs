using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Markup;
using Microsoft.Win32.SafeHandles;

namespace ArcFlow.Settings
{
    internal static partial class Program
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int processId);

        private static void AllowExistingWindow()
        {
            using (var current = System.Diagnostics.Process.GetCurrentProcess())
            foreach (var candidate in System.Diagnostics.Process.GetProcessesByName(current.ProcessName))
            using (candidate)
            {
                if (candidate.Id == current.Id) continue;
                try
                {
                    if (candidate.SessionId == current.SessionId && string.Equals(candidate.MainModule.FileName,
                        typeof(Program).Assembly.Location, StringComparison.OrdinalIgnoreCase))
                        AllowSetForegroundWindow(candidate.Id);
                }
                catch (System.ComponentModel.Win32Exception) { }
                catch (InvalidOperationException) { }
            }
        }

        [STAThread]
        private static void Main(string[] args)
        {
            try
            {
                var appDir = Path.GetDirectoryName(typeof(Program).Assembly.Location) ?? "";
                if (appDir != "") ArcFlow.Core.Maintenance.MaintenanceService.RunStartup(appDir);
            }
            catch { }
            if (args.Length >= 2 && args[0] == "--preview")
            {
                RunStandalonePreview(args.Skip(1).ToArray());
                return;
            }
            if (args.Length == 0 || (args.Length == 1 && (args[0] == "--standalone" || IsTaskListArgument(args[0]) || IsWatchRecordsArgument(args[0]))))
            {
                var page = args.Length != 1 ? ""
                    : IsTaskListArgument(args[0]) ? "tasks"
                    : IsWatchRecordsArgument(args[0]) ? "watch-records" : "";
                var key = @"Local\ArcFlow.Settings." + ArcFlow.Core.Util.NativeMutex.PathCrcKey(typeof(Program).Assembly.Location);
                bool first;
                using (var activate = new EventWaitHandle(false, EventResetMode.AutoReset, key + ".activate", out first))
                using (var navigate = new EventWaitHandle(false, EventResetMode.AutoReset, key + ".tasks"))
                using (var navigateWatch = new EventWaitHandle(false, EventResetMode.AutoReset, key + ".watch-records"))
                {
                    if (!first)
                    {
                        AllowExistingWindow();
                        (page == "tasks" ? navigate : page == "watch-records" ? navigateWatch : activate).Set();
                    }
                    else RunStandalone(page, activate, navigate, navigateWatch);
                }
                return;
            }
            uint hostId;
            Localization.SetCurrent(args.Length > 4 ? args[4] : "");
            if ((args.Length < 2 || args.Length > 6) || !uint.TryParse(args[1], out hostId))
            {
                SettingsMessageDialog.ShowStandalone(Localization.T("ArcFlow"), Localization.T("请运行 ArcFlow.exe 打开设置。"));
                return;
            }

            try
            {
                using (var pipe = new NamedPipeClientStream(".", args[0], PipeDirection.InOut, PipeOptions.Asynchronous))
                {
                    pipe.Connect(5000);
                    uint serverId;
                    if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out serverId) || serverId != hostId)
                        throw new IOException(Localization.T("设置连接的进程不匹配。"));

                    var app = LoadApplication();
                    string mode = args.Length > 2 ? args[2] : "settings";
                    string appearance = args.Length > 3 ? args[3] : "";
                    string initialPage = args.Length > 5 ? args[5] : "";
                    if (mode == "settings")
                        RunWindow(app, pipe, appearance, initialPage);
                    else
                        RunToolWindow(app, pipe, mode, appearance);
                }
            }
            catch (Exception error)
            {
                // 后台进程关闭时管道会中断；此时设置窗口已经随之关闭，不再弹出原生错误框。
                if (error is ObjectDisposedException)
                    return;
                if (error is IOException && (error.Message.IndexOf("pipe", StringComparison.OrdinalIgnoreCase) >= 0
                    || error.Message.Contains("管道")))
                    return;
                SettingsMessageDialog.ShowStandalone(Localization.T("ArcFlow 设置"), error.Message, true,
                    args.Length > 3 ? args[3] : "");
            }
        }

        private static void RunStandalone(string initialPage, WaitHandle activate, WaitHandle navigate, WaitHandle navigateWatch)
        {
            var appDir = Path.GetDirectoryName(typeof(Program).Assembly.Location) ?? "";
            var iniPath = ArcFlow.Core.Util.PathUtil.ConfigPath(appDir);
            string appearance = "";
            string language = "";
            try
            {
                var config = ArcFlow.Core.Config.ConfigService.Open(iniPath,
                    new ArcFlow.Core.Config.ConfigOptions(appDir, true, ArcFlow.Core.ProductInfo.ConfigRevision)).Snapshot();
                appearance = config.Get("appearance");
                language = config.Get("language");
            }
            catch { }
            Localization.SetCurrent(language);
            var app = LoadApplication();
            try
            {
                SettingsTheme.SetMode(SettingsTheme.ParseMode(appearance));
                SettingsTheme.Apply(app, SettingsTheme.EffectiveDark);
            }
            catch { }
            SettingsStandaloneHost host = null;
            var window = new SettingsWindow(values =>
            {
                if (host != null) host.HandleUiMessage(values);
            }, initialPage);
            host = new SettingsStandaloneHost(appDir, values =>
            {
                if (window.Dispatcher.CheckAccess()) window.Receive(values);
                else window.Dispatcher.BeginInvoke(new Action(() => window.Receive(values)));
            });
            host.Start();
            var focus = ThreadPool.RegisterWaitForSingleObject(activate, (state, timeout) =>
                window.Dispatcher.BeginInvoke(new Action(window.BringToFront)), null, Timeout.Infinite, false);
            var tasks = ThreadPool.RegisterWaitForSingleObject(navigate, (state, timeout) =>
                window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    window.NavigateToPage("tasks");
                    window.BringToFront();
                })), null, Timeout.Infinite, false);
            var watchRecords = ThreadPool.RegisterWaitForSingleObject(navigateWatch, (state, timeout) =>
                window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    window.NavigateToPage("watch-records");
                    window.BringToFront();
                })), null, Timeout.Infinite, false);
            try { app.Run(window); }
            finally { focus.Unregister(null); tasks.Unregister(null); watchRecords.Unregister(null); }
        }

        private static bool IsTaskListArgument(string value)
        {
            var text = (value ?? "").Trim().ToLowerInvariant();
            return text == "--task-list" || text == "--tasks" || text == "/task-list" || text == "/tasklist";
        }

        private static bool IsWatchRecordsArgument(string value)
        {
            var text = (value ?? "").Trim().ToLowerInvariant();
            return text == "--watch-records" || text == "--watchrecords" || text == "/watch-records" || text == "/watchrecords";
        }

        private static void RunStandalonePreview(string[] args)
        {
            var appDir = Path.GetDirectoryName(typeof(Program).Assembly.Location) ?? "";
            var iniPath = ArcFlow.Core.Util.PathUtil.ConfigPath(appDir);
            string appearance = "";
            string language = "";
            int codePage = 0;
            var archives = new System.Collections.Generic.List<string>();
            foreach (var arg in args)
            {
                if (arg.StartsWith("--code-page=", StringComparison.Ordinal))
                {
                    int.TryParse(arg.Substring("--code-page=".Length), out codePage);
                    continue;
                }
                if (arg.StartsWith("--", StringComparison.Ordinal)) continue;
                archives.Add(arg);
            }
            ArcFlow.Core.Config.ConfigSnapshot snapshot = null;
            try
            {
                snapshot = ArcFlow.Core.Config.ConfigService.Open(iniPath,
                    new ArcFlow.Core.Config.ConfigOptions(appDir, true, ArcFlow.Core.ProductInfo.ConfigRevision)).Snapshot();
                appearance = snapshot.Get("appearance");
                language = snapshot.Get("language");
            }
            catch { }
            Localization.SetCurrent(language);
            var app = LoadApplication();
            try
            {
                SettingsTheme.SetMode(SettingsTheme.ParseMode(appearance));
                SettingsTheme.Apply(app, SettingsTheme.EffectiveDark);
            }
            catch { }
            PreviewStandaloneHost host = null;
            var preview = new PreviewWindow(archives, values =>
            {
                if (host != null) host.HandleUiMessage(values);
            });
            host = new PreviewStandaloneHost(archives, snapshot, codePage, action =>
            {
                if (!preview.Window.Dispatcher.HasShutdownStarted && !preview.Window.Dispatcher.HasShutdownFinished)
                    preview.Window.Dispatcher.BeginInvoke(action);
            }, values => preview.Receive(values));
            Localization.Attach(preview.Window);
            try
            {
                host.SelectArchive(1);
                app.Run(preview.Window);
            }
            finally { host.Dispose(); }
        }

        internal static Application LoadApplication()
        {
            // 勾选框的键盘焦点圈依赖这个类挂的输入层处理器；先触发静态构造再解析样式。
            SettingsKeyboardFocus.Initialize();
            var app = new Application();
            using (var resources = typeof(Program).Assembly.GetManifestResourceStream("SettingsStyles.xaml"))
                app.Resources = (ResourceDictionary)XamlReader.Load(resources);
            using (var controls = typeof(Program).Assembly.GetManifestResourceStream("SettingsControls.xaml"))
                app.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Load(controls));
            return app;
        }

        private static void RunWindow(Application app, NamedPipeClientStream pipe, string appearance = "", string initialPage = "")
        {
            // 外观在窗口构造前就定好：调色板、DWM 明暗和 Mica 从第一帧起就是目标主题。
            // 不能等 ini 通过管道传过来再切，否则夜间打开浅色主题会先闪一帧深色。
            SettingsTheme.SetMode(SettingsTheme.ParseMode(appearance));
            SettingsTheme.Apply(app, SettingsTheme.EffectiveDark);
            using (var outgoing = new BlockingCollection<string>())
            {
                var window = new SettingsWindow(values => outgoing.Add(Encode(values)), initialPage);
                var encoding = new UnicodeEncoding(false, false);
                var writer = new Thread(() =>
                {
                    try
                    {
                        using (var stream = new StreamWriter(pipe, encoding, 4096, true))
                        {
                            stream.NewLine = "\n";
                            foreach (string line in outgoing.GetConsumingEnumerable())
                            {
                                stream.WriteLine(line);
                                stream.Flush();
                            }
                        }
                    }
                    catch (IOException) { window.Dispatcher.BeginInvoke(new Action(window.Disconnect)); }
                }) { IsBackground = true };
                var reader = new Thread(() =>
                {
                    try
                    {
                        using (var stream = new StreamReader(pipe, encoding, false, 4096, true))
                        {
                            string line;
                            while ((line = stream.ReadLine()) != null)
                            {
                                string[] fields = line.Split('\t').Select(Decode).ToArray();
                                window.Dispatcher.BeginInvoke(new Action(() => window.Receive(fields)));
                            }
                        }
                    }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                    finally { window.Dispatcher.BeginInvoke(new Action(window.Disconnect)); }
                }) { IsBackground = true };

                writer.Start();
                reader.Start();
                outgoing.Add("ready");
                app.Run(window);
                if (window.ExitCommand != null)
                    outgoing.Add(window.ExitCommand);
                outgoing.CompleteAdding();
                writer.Join(1500);
            }
        }

        // One UTF-16 line per message. Escape separators and preserve arbitrary paths and rules.
        private static string Encode(string[] fields)
        {
            return string.Join("\t", fields.Select(value => value.Replace("%", "%25").Replace("\t", "%09")
                .Replace("\r", "%0D").Replace("\n", "%0A")));
        }

        private static string Decode(string value)
        {
            return value.Replace("%0A", "\n").Replace("%0D", "\r").Replace("%09", "\t").Replace("%25", "%");
        }
    }
}
