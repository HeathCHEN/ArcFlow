using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using ArcFlow.Core;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Tasks;
using ArcFlow.Core.Util;
using ArcFlow.Core.Watch;

namespace ArcFlow.Cli
{
    internal static partial class Program
    {
        private static int LaunchSettings(string arguments, bool wait = false)
        {
            var settings = Path.Combine(AppDir, "ArcFlow.Settings.exe");
            if (!File.Exists(settings)) return Invalid("找不到窗口程序：ArcFlow.Settings.exe");
            try
            {
                using (var process = Process.Start(new ProcessStartInfo(settings, arguments)
                    { WorkingDirectory = AppDir, UseShellExecute = false }))
                {
                    if (process == null) return Invalid("启动窗口失败。");
                    if (!wait) return 0;
                    process.WaitForExit();
                    return process.ExitCode;
                }
            }
            catch (Exception ex) { return Invalid("启动窗口失败：" + ex.Message); }
        }

        private static string PreviewArguments(CliArguments cli)
        {
            return "--preview " + (cli.CodePage == 0 ? "" : "--code-page=" + cli.Get("code-page") + " ")
                + string.Join(" ", cli.Sources.Select(PathUtil.QuoteArg));
        }

        private static int RunPreviewWindow(CliArguments cli)
        {
            return LaunchSettings(PreviewArguments(cli), true);
        }

        private static int OpenArchive(CliArguments cli, ConfigSnapshot config)
        {
            if (cli.ResultPath != "" || cli.Get("notify") != "" || cli.Get("open-folder") != "")
                return Invalid("o 打开压缩包时不支持 --result、--notify 或 --open-folder。");
            var fm = Path.Combine(config.ResolvePath("zipDir"), "7zFM.exe");
            if (!File.Exists(fm))
            {
                WriteStderr("ArcFlow: " + UiText.T("找不到 7-Zip 文件管理器：") + fm + "\n");
                return 1;
            }
            using (var process = Process.Start(new ProcessStartInfo(fm, PathUtil.QuoteArg(cli.Sources[0])) { UseShellExecute = false }))
                return process == null ? 1 : 0;
        }

        private static bool ChooseOutput(CliArguments cli)
        {
            using (var dialog = new FolderBrowserDialog())
            {
                dialog.Description = UiText.T("选择解压到的文件夹");
                dialog.ShowNewFolderButton = true;
                dialog.SelectedPath = Path.GetDirectoryName(cli.Sources[0]) ?? "";
                if (dialog.ShowDialog() != DialogResult.OK) return false;
                cli.SetInteractive("output", dialog.SelectedPath);
                return true;
            }
        }

        private static bool ChooseCodePage(CliArguments cli, ConfigService service)
        {
            using (var dialog = new Form { Text = UiText.T("ArcFlow · 文件名编码"), StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
                ClientSize = new System.Drawing.Size(350, 126), AutoScaleMode = AutoScaleMode.Font })
            {
                var label = new Label { Left = 12, Top = 12, AutoSize = true, Text = UiText.T("选择或输入代码页编号（936 简中，932 日文）") };
                var page = new ComboBox { Left = 12, Top = 40, Width = 320, AccessibleName = UiText.T("代码页编号") };
                page.Items.AddRange(new object[] { "936", "950", "932", "949", "65001" });
                var custom = service.Snapshot().GetList("codepage");
                foreach (var value in custom)
                    if (CliArguments.ValidCodePage(value) && !page.Items.Contains(value)) page.Items.Add(value);
                page.SelectedIndex = 0;
                var ok = new Button { Left = 170, Top = 82, Text = UiText.T("解压"), DialogResult = DialogResult.OK };
                var cancel = new Button { Left = 256, Top = 82, Text = UiText.T("取消"), DialogResult = DialogResult.Cancel };
                dialog.Controls.AddRange(new Control[] { label, page, ok, cancel });
                dialog.AcceptButton = ok;
                dialog.CancelButton = cancel;
                while (dialog.ShowDialog() == DialogResult.OK)
                {
                    if (CliArguments.ValidCodePage(page.Text.Trim()))
                    {
                        var value = page.Text.Trim();
                        if (!page.Items.Contains(value))
                        {
                            custom.Add(value);
                            service.Apply(new ConfigChangeSet().ReplaceList("codepage", custom));
                        }
                        cli.SetInteractive("code-page", value);
                        return true;
                    }
                    MessageBox.Show(UiText.T("请输入有效的代码页编号。"), "ArcFlow");
                }
                return false;
            }
        }

        private static void ShowOutcome(CliArguments cli, ConfigSnapshot config, string status, IList<TaskLogEntry> logs)
        {
            if (!Environment.UserInteractive || !string.IsNullOrEmpty(cli.ResultPath)) return;
            var extract = logs.Count > 0 && logs[0].Action == "x";
            if (extract)
            {
                ShowExtractionOutcome(cli, config, status, logs);
                return;
            }
            if (status == "ok" && cli.Command == "o"
                && cli.Flag("open-folder", config.GetBool("openFolderAfter")))
            {
                var directories = logs.SelectMany(log => log.Outputs)
                    .Select(path => Directory.Exists(path) ? path : Path.GetDirectoryName(path))
                    .Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
                foreach (var dir in directories)
                    using (Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true })) { }
            }
            var defaultNotify = DesktopInteractive(cli) && (cli.Command == "t" || status != "ok" || config.GetBool("resultNotify", true));
            if (!cli.Flag("notify", defaultNotify)) return;
            if (cli.Command == "t")
            {
                ShowResultSummaryDialog(UiText.T("ArcFlow - 检查结果：") + UiText.T(TaskLogWriter.ResultText(status)),
                    string.Join(Environment.NewLine, logs.SelectMany(log => log.Steps).Select(UiText.T)));
                return;
            }
            var lines = new List<string> { UiText.Format("产物：{1} 项", logs.Sum(log => log.Outputs.Count)) };
            foreach (var log in logs.Take(10))
            {
                lines.Add(UiText.T(log.Result) + "  " + log.File);
                if (log.PasswordUsed) lines.Add(UiText.T("密码：") + "***");
                if (log.Files > 0) lines.Add(UiText.Format("文件大小：{1} 字节", log.Size));
                lines.AddRange(log.Outputs);
                if (log.Result != "成功") lines.AddRange(log.Steps.Where(s => s.StartsWith("失败:") || s.StartsWith("跳过:")).Select(UiText.T));
            }
            if (logs.Count > 10) lines.Add(UiText.T("其余任务请查看任务列表。"));
            ShowResultSummaryDialog("ArcFlow · " + UiText.T(TaskLogWriter.ResultText(status)), string.Join(Environment.NewLine, lines));
        }

        private static void ShowExtractionOutcome(CliArguments cli, ConfigSnapshot config, string status, IList<TaskLogEntry> logs)
        {
            var anySuccess = logs.Any(log => log.Result == "成功");
            var openFolder = cli.Flag("open-folder", config.GetBool("openFolderAfter"));
            if (ExtractionInteraction.ShouldOpenFolder(openFolder, status, anySuccess))
                OpenExtractionFolders(config, logs);
            var resultNotify = cli.Flag("notify", config.GetBool("resultNotify", true));
            if (!ExtractionInteraction.ShouldShowResultSummary(resultNotify, status)) return;
            var text = BuildSummaryText(status, logs);
            ShowResultSummaryDialog(UiText.T("ArcFlow - 解压结果通知"), text);
        }

        private static string BuildSummaryText(string status, IList<TaskLogEntry> logs)
        {
            var sb = new StringBuilder();
            sb.AppendLine(UiText.T("最终结果：") + UiText.T(TaskLogWriter.ResultText(status)));
            sb.AppendLine(UiText.Format("共 {1} 项，成功 {2} 项", logs.Count, logs.Count(log => log.Result == "成功")));
            foreach (var log in logs.Take(10))
            {
                sb.AppendLine();
                sb.AppendLine(UiText.T("原始文件：") + log.File);
                sb.AppendLine(UiText.T("耗时：") + UiText.Measure(TaskLog.FormatDuration(log.TotalMs)));
                if (log.PasswordUsed) sb.AppendLine(UiText.T("密码：") + "***");
                foreach (var step in log.Steps.Where(s => s.StartsWith("复制到: "))) sb.AppendLine(UiText.T(step));
                if (log.Size > 0) sb.AppendLine(UiText.T("文件大小：") + UiText.Measure(TaskLog.FormatSize(log.Size)));
                if (log.Steps.Count > 0) sb.AppendLine(UiText.T("最后阶段：") + UiText.TranslateDetail(log.Steps.Last()));
                var empty = log.Steps.Any(s => s.Contains("压缩包为空或只包含空文件夹"));
                var mojibakeSkippedCopy = log.Steps.Any(s => s.Contains("检测到乱码，已跳过自动复制"));
                if (empty)
                    sb.AppendLine(UiText.T("处理结果：处理成功（压缩包为空或只包含空文件夹）"));
                else if (mojibakeSkippedCopy)
                    sb.AppendLine(UiText.T("处理结果：处理成功，但复制未执行（检测到乱码，已调用日文乱码处理软件）"));
                else
                    sb.AppendLine(UiText.T("处理结果：") + UiText.T(log.Result));
                var outputs = log.Outputs.Where(p => !string.IsNullOrEmpty(p)).Take(10).ToList();
                if (outputs.Count > 0)
                {
                    sb.AppendLine(UiText.T("最终产物："));
                    foreach (var path in outputs)
                        sb.AppendLine("  " + path + (Directory.Exists(path) ? UiText.T("（文件夹）") : ""));
                }
                else if (empty)
                    sb.AppendLine(UiText.T("最终产物：无（压缩包为空或只包含空文件夹）"));
                else
                    sb.AppendLine(UiText.T("最终产物：无"));
                if (log.Result != "成功")
                {
                    var reasons = log.Steps.Where(s => s.StartsWith("失败:", StringComparison.Ordinal)
                        || s.StartsWith("跳过:", StringComparison.Ordinal)).ToList();
                    if (reasons.Count == 0)
                        reasons = log.Steps.Skip(Math.Max(0, log.Steps.Count - 3)).ToList();
                    if (reasons.Count > 0)
                    {
                        sb.AppendLine(UiText.T(log.Result == "部分成功" ? "原因 / 跳过：" : "失败原因："));
                        foreach (var reason in reasons.Take(8)) sb.AppendLine("  " + UiText.TranslateDetail(reason));
                    }
                }
            }
            if (logs.Count > 10) sb.AppendLine(UiText.T("其余任务请查看任务列表。"));
            return sb.ToString().TrimEnd();
        }

        private static void OpenExtractionFolders(ConfigSnapshot config, IList<TaskLogEntry> logs)
        {
            var directories = new List<string>();
            foreach (var log in logs.Where(l => l.Result == "成功" || l.Result == "部分成功"))
            {
                foreach (var path in log.Outputs)
                {
                    if (string.IsNullOrEmpty(path)) continue;
                    AddDirectory(directories, Directory.Exists(path) ? path : Path.GetDirectoryName(path));
                }
            }
            if (directories.Count == 0)
            {
                var target = config.ResolvePath("targetDir");
                if (!string.IsNullOrEmpty(target) && Directory.Exists(target)) AddDirectory(directories, target);
                else foreach (var log in logs.Where(l => l.Result == "成功" || l.Result == "部分成功"))
                {
                    var source = log.Sources.Count > 0 ? log.Sources[0] : log.File;
                    AddDirectory(directories, Path.GetDirectoryName(source ?? ""));
                }
            }
            foreach (var dir in directories.Take(5))
            {
                try
                {
                    using (Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true })) { }
                }
                catch { }
            }
        }

        private static void AddDirectory(List<string> directories, string path)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return;
            if (directories.Any(d => string.Equals(d, path, StringComparison.OrdinalIgnoreCase))) return;
            directories.Add(path);
        }

        private static void ShowResultSummaryDialog(string title, string text)
        {
            using (var dialog = new Form
            {
                Text = title,
                StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                ShowInTaskbar = true,
                ClientSize = new System.Drawing.Size(640, 440)
            })
            {
                var box = new TextBox
                {
                    Multiline = true,
                    ReadOnly = true,
                    ScrollBars = ScrollBars.Vertical,
                    Left = 16,
                    Top = 16,
                    Width = 608,
                    Height = 360,
                    Text = text ?? "",
                    BackColor = System.Drawing.SystemColors.Window,
                    AccessibleName = UiText.T("结果摘要"), AccessibleRole = AccessibleRole.Text
                };
                var ok = new Button
                {
                    Text = UiText.T("确定"), Left = 544, Top = 392, Width = 80, Height = 28,
                    DialogResult = DialogResult.OK, AccessibleName = UiText.T("确定"),
                    AccessibleRole = AccessibleRole.PushButton
                };
                dialog.Controls.AddRange(new Control[] { box, ok });
                dialog.AcceptButton = ok;
                dialog.CancelButton = ok;
                dialog.Shown += (sender, args) => { dialog.Activate(); ok.Focus(); };
                dialog.ShowDialog();
            }
        }

        private static int RunWatch()
        {
            var iniPath = PathUtil.ConfigPath(AppDir);
            var options = new ConfigOptions(AppDir, true, ProductInfo.ConfigRevision);
            var service = ConfigService.Open(iniPath, options);
            var repair = PasswordLibraryStore.RepairPasswordDatabase(service.ConfigPath, AppDir);
            if (repair.Repaired)
            {
                service = ConfigService.Open(service.ConfigPath, options);
                WriteStderr("ArcFlow: 已自动修复密码库，原文件已备份为 " + Path.GetFileName(repair.BackupPath) + "。\n");
            }
            var config = service.Snapshot();
            UiText.SetCurrent(config.Get("language"));
            var exe = WatchAutoStart.ResolveWatcherExe(AppDir);
            if (!config.GetBool("watchEnabled"))
            {
                RemoveOwnStaleAutostart(exe);
                WriteStderr("ArcFlow: 下载监视未启用。\n");
                return 1;
            }
            if (!WatchStateStore.WatchDirsFromConfig(config).Any(Directory.Exists))
            {
                RemoveOwnStaleAutostart(exe);
                WriteStderr("ArcFlow: 没有可用的监视文件夹。\n");
                return 1;
            }
            var engine = Path.Combine(config.ResolvePath("zipDir"), "7z.exe");
            using (var host = new WatchServiceHost(config, null, engine))
                return RunWatchTray(host, AppDir, iniPath, config);
        }

        private static void RemoveOwnStaleAutostart(string exe)
        {
            try
            {
                // 仅当自启项确实指向本副本时可安全移除，避免旧副本启动时删掉新版本的自启项。
                if (!WatchAutoStart.IsCurrentAutostart(exe)) return;
                var result = WatchAutoStart.Sync(false, exe);
                if (!result.Ok) WriteStderr("ArcFlow: " + result.Error + "\n");
            }
            catch (Exception ex) { WriteStderr("ArcFlow: 处理开机自启动项失败：" + ex.Message + "\n"); }
        }

        private static string WatchText(WatchNotification notice)
        {
            return notice == null ? "" : (notice.Message ?? "");
        }

        private static Icon LoadWatchTrayIcon(ConfigSnapshot config, string appDir, string exePath)
        {
            try
            {
                var configured = config.ResolvePath("icon");
                if (!string.IsNullOrEmpty(configured) && File.Exists(configured))
                    return new Icon(configured);
            }
            catch { }
            try
            {
                var bundled = Path.Combine(appDir, "ico.ico");
                if (File.Exists(bundled)) return new Icon(bundled);
            }
            catch { }
            try { return Icon.ExtractAssociatedIcon(exePath); }
            catch { return null; }
        }

        private static string WatchTraySummary(string text, int maxLen)
        {
            text = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            while (text.Contains("  ")) text = text.Replace("  ", " ");
            if (maxLen > 0 && text.Length > maxLen) text = text.Substring(0, maxLen - 1) + "…";
            return text;
        }

        private static int RunWatchTray(WatchServiceHost host, string appDir, string iniPath, ConfigSnapshot config)
        {
            var balloonState = new WatchBalloonClickState();
            var exePath = System.Reflection.Assembly.GetExecutingAssembly().Location;
            var notifyQueueDir = WatchNotifyQueue.QueueDirectory(host.Store.DataDir, exePath);
            var menu = new System.Windows.Forms.ContextMenuStrip();
            var icon = new System.Windows.Forms.NotifyIcon();
            var poll = new Timer { Interval = 350 };
            var ui = new Control();
            ui.CreateControl();
            var watchUi = new WatchUi(ui, config, () => host.CurrentSource);
            host.InteractiveProgress = watchUi.Progress;
            host.PasswordPrompt = watchUi.PromptPassword;
            host.VaultUnlock = watchUi.UnlockVault;
            host.InteractiveCancelled = watchUi.IsCancelled;
            host.InteractiveBegin = watchUi.Begin;
            host.InteractiveEnd = watchUi.End;
            WatchPromptForm promptForm = null;
            var shuttingDown = false;
            var notifyTitle = UiText.T("ArcFlow 下载监视");
            Action<string, bool> trayTip = (text, success) =>
            {
                var notice = new WatchNotification { Kind = "tray", Message = text, Success = success };
                try
                {
                    if (WatchNotifyQueue.EnsureHost(exePath, notifyQueueDir)
                        && WatchNotifyQueue.Publish(notifyQueueDir, notifyTitle, notice))
                        return;
                }
                catch { }
                try
                {
                    icon.ShowBalloonTip(2500, notifyTitle, text, success ? ToolTipIcon.Info : ToolTipIcon.Warning);
                    balloonState.OnShown(null);
                }
                catch { }
            };
            Action<WatchNotification> show = notice =>
            {
                try
                {
                    if (notice == null) return;
                    if (notice.Kind == "prompt")
                    {
                        var items = notice.Items != null && notice.Items.Count > 0
                            ? notice.Items : (string.IsNullOrEmpty(notice.Source) ? new List<string>() : new List<string> { notice.Source });
                        if (promptForm == null || promptForm.IsDisposed)
                        {
                            var form = new WatchPromptForm();
                            form.OnExtract = paths =>
                            {
                                if (shuttingDown) return;
                                try { host.QueuePromptExtract(paths); } catch { }
                            };
                            form.OnLater = paths =>
                            {
                                if (shuttingDown) return;
                                try { host.PromptLater(paths); } catch { }
                            };
                            promptForm = form;
                            form.AddPaths(items);
                            form.Show();
                        }
                        else promptForm.AddPaths(items);
                    }
                    if (notice.Notify)
                    {
                        var message = WatchText(notice);
                        var published = false;
                        try
                        {
                            if (WatchNotifyQueue.EnsureHost(exePath, notifyQueueDir))
                                published = WatchNotifyQueue.Publish(notifyQueueDir, notifyTitle, notice);
                        }
                        catch { published = false; }
                        if (!published)
                        {
                            icon.ShowBalloonTip(4000, notifyTitle, message,
                                notice.Success ? ToolTipIcon.Info : ToolTipIcon.Warning);
                            balloonState.OnShown(notice);
                        }
                    }
                    if (notice.Kind == "result")
                    {
                        watchUi.ShowResult(notice.Result);
                        return;
                    }
                }
                catch (Exception ex) { WriteStderr("ArcFlow: 无法显示监视通知：" + ex.Message + "\n"); }
            };
            Action<WatchNotification> dispatch = notice =>
            {
                // Never synchronously wait for the UI from Start or Stop.
                try { ui.BeginInvoke(show, notice); }
                catch (InvalidOperationException) { }
            };
            try
            {
                var openItem = new ToolStripMenuItem(UiText.T("打开 ArcFlow 设置"));
                openItem.Font = new System.Drawing.Font(openItem.Font, System.Drawing.FontStyle.Bold);
                openItem.Click += (sender, args) => LaunchSettings("--standalone");
                var pauseItem = new ToolStripMenuItem(UiText.T("暂停监视"));
                Action updateTooltip = () =>
                {
                    try
                    {
                        var baseText = host.Paused
                            ? UiText.T("ArcFlow 下载监视（已暂停）")
                            : UiText.T("ArcFlow 下载监视");
                        var showChain = host.Store == null ? false : LoadWatchShowChain(iniPath);
                        if (showChain)
                        {
                            var progress = host.Store.ProgressInfo();
                            var progressText = WatchStateStore.ProgressText(progress, UiText.IsEnglish);
                            if (progressText != "") baseText = WatchTraySummary(progressText, 120);
                        }
                        icon.Text = baseText.Length > 63 ? baseText.Substring(0, 62) + "…" : baseText;
                    }
                    catch { }
                };
                pauseItem.Click += (sender, args) =>
                {
                    host.SetPaused(!host.Paused);
                    pauseItem.Checked = host.Paused;
                    updateTooltip();
                    trayTip(host.Paused ? UiText.T("已暂停扫描") : UiText.T("已继续扫描"), true);
                };
                var scanItem = new ToolStripMenuItem(UiText.T("立即扫描"));
                scanItem.Click += (sender, args) =>
                {
                    if (host.Paused)
                    {
                        host.SetPaused(false);
                        pauseItem.Checked = false;
                    }
                    updateTooltip();
                    trayTip(UiText.T("正在扫描监视文件夹…"), true);
                    host.RequestScan();
                };
                var copyItem = new ToolStripMenuItem(UiText.T("自动复制解压结果"));
                copyItem.Checked = host.AutoCopyEnabled;
                copyItem.Click += (sender, args) =>
                {
                    var target = !copyItem.Checked;
                    try
                    {
                        host.SetAutoCopy(iniPath, appDir, target);
                        copyItem.Checked = target;
                        trayTip(target ? UiText.T("已开启自动复制解压结果")
                            : UiText.T("已关闭自动复制解压结果"), true);
                    }
                    catch (Exception ex)
                    {
                        trayTip(UiText.T("切换自动复制失败：") + ex.Message, false);
                    }
                };
                menu.Opening += (sender, args) =>
                {
                    pauseItem.Checked = host.Paused;
                    copyItem.Checked = host.AutoCopyEnabled;
                };
                var exitItem = new ToolStripMenuItem(UiText.T("退出下载监视"));
                exitItem.Click += (sender, args) =>
                {
                    try { icon.Visible = false; } catch { }
                    Application.Exit();
                };
                menu.Items.Add(openItem);
                menu.Items.Add(pauseItem);
                menu.Items.Add(scanItem);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(copyItem);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(exitItem);
                var trayIcon = LoadWatchTrayIcon(config, appDir, exePath);
                if (trayIcon != null) icon.Icon = trayIcon;
                icon.ContextMenuStrip = menu;
                icon.DoubleClick += (sender, args) => LaunchSettings("--standalone");
                updateTooltip();
                icon.Visible = true;
                icon.BalloonTipClicked += (sender, args) =>
                {
                    if (!OpenWatchLocation(balloonState.ResolveClick())) LaunchSettings("--task-list");
                };
                host.Notification += dispatch;
                if (!host.Start())
                {
                    WriteStderr("ArcFlow: 未能启动下载监视（已有监视实例在运行或互斥量不可用）。\n");
                    return 1;
                }
                try
                {
                    var auto = WatchAutoStart.Sync(true, WatchAutoStart.ResolveWatcherExe(appDir));
                    if (!auto.Ok) WriteStderr("ArcFlow: " + auto.Error + "\n");
                }
                catch (Exception ex) { WriteStderr("ArcFlow: 写入开机自启动项失败：" + ex.Message + "\n"); }
                poll.Tick += (sender, args) =>
                {
                    if (host.State == WatchHostState.Stopped) { Application.ExitThread(); return; }
                    updateTooltip();
                };
                poll.Start();
                Application.Run();
                return 0;
            }
            finally
            {
                shuttingDown = true;
                host.Notification -= dispatch;
                poll.Dispose();
                if (promptForm != null && !promptForm.IsDisposed)
                {
                    try { promptForm.Close(); } catch { }
                    try { promptForm.Dispose(); } catch { }
                }
                watchUi.Dispose();
                ui.Dispose();
                icon.Visible = false;
                icon.Dispose();
                menu.Dispose();
            }
        }

        private static bool LoadWatchShowChain(string iniPath)
        {
            try
            {
                if (!File.Exists(iniPath)) return false;
                var snap = new ConfigSnapshot(iniPath, Path.GetDirectoryName(iniPath) ?? "", IniDocument.Load(iniPath).ToText());
                return snap.GetBool("watchShowChain", false);
            }
            catch { return false; }
        }

        private static bool OpenWatchLocation(WatchClickPlan plan)
        {
            if (plan == null || plan.Action != "location" || string.IsNullOrEmpty(plan.Folder)) return false;
            try
            {
                var args = !string.IsNullOrEmpty(plan.SelectFile)
                    ? "/select,\"" + plan.SelectFile + "\""
                    : "\"" + plan.Folder + "\"";
                using (Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true })) { }
                return true;
            }
            catch (Exception ex)
            {
                WriteStderr("ArcFlow: 无法打开产物位置：" + ex.Message + "\n");
                return false;
            }
        }
    }
}
