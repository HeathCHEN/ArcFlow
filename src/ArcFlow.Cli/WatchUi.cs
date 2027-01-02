using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using ArcFlow.Core.Archives;
using ArcFlow.Core;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Flow;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Pipeline;
using ArcFlow.Core.Tasks;
using ArcFlow.Core.Watch;

namespace ArcFlow.Cli
{
    /// <summary>watchAuto=0 提示窗口：列出候选并返回「立即解压」或「稍后」。</summary>
    internal sealed class WatchPromptForm : Form
    {
        private readonly List<string> paths = new List<string>();
        private readonly TextBox list;
        private readonly Button extractButton;
        private readonly Button laterButton;
        private bool handled;
        public Action<List<string>> OnExtract;
        public Action<List<string>> OnLater;

        public WatchPromptForm()
        {
            Text = UiText.T("ArcFlow - 发现可解压的文件");
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            TopMost = true;
            Font = new Font("Microsoft YaHei UI", 9.5f);
            BackColor = Color.FromArgb(255, 255, 255);
            ClientSize = new Size(580, 272);
            var label = new Label
            {
                Left = 20, Top = 16, Width = 540, Height = 24, UseMnemonic = false,
                Text = UiText.T("监视文件夹里有下载完成、可以解压的内容：")
            };
            list = new TextBox
            {
                Left = 20, Top = 46, Width = 540, Height = 154, Multiline = true, ReadOnly = true,
                ScrollBars = ScrollBars.Vertical, BackColor = SystemColors.Window, AccessibleName = UiText.T("候选文件")
            };
            var footerDivider = new Panel
            {
                Left = 0, Top = 216, Width = 580, Height = 1, BackColor = Color.FromArgb(222, 222, 222)
            };
            var footerPanel = new Panel
            {
                Left = 0, Top = 217, Width = 580, Height = 55, BackColor = Color.FromArgb(234, 234, 234)
            };
            extractButton = new Button
            {
                Text = UiText.T("立即解压"),
                Left = 360, Top = 12, Width = 96, Height = 32, AccessibleName = UiText.T("立即解压")
            };
            laterButton = new Button
            {
                Text = UiText.T("稍后"),
                Left = 464, Top = 12, Width = 96, Height = 32, AccessibleName = UiText.T("稍后")
            };
            footerPanel.Controls.AddRange(new Control[] { extractButton, laterButton });
            extractButton.Click += (sender, args) => Decide(true);
            laterButton.Click += (sender, args) => Decide(false);
            FormClosing += (sender, args) =>
            {
                if (!handled)
                {
                    handled = true;
                    var later = OnLater;
                    if (later != null) later(new List<string>(paths));
                }
            };
            AcceptButton = extractButton;
            CancelButton = laterButton;
            Controls.AddRange(new Control[] { label, list, footerDivider, footerPanel });
        }

        public void AddPaths(IEnumerable<string> values)
        {
            if (values == null) return;
            foreach (var path in values)
            {
                if (string.IsNullOrEmpty(path)) continue;
                if (paths.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase))) continue;
                paths.Add(path);
            }
            var lines = new List<string>();
            for (var i = 0; i < paths.Count && i < 12; i++)
                lines.Add((i + 1) + ". " + Path.GetFileName(paths[i]));
            if (paths.Count > 12)
                lines.Add(UiText.Format("……另有 {1} 项", paths.Count - 12));
            list.Text = string.Join(Environment.NewLine, lines.ToArray());
            if (IsHandleCreated && !Visible) Show();
        }

        private void Decide(bool extract)
        {
            if (handled) return;
            handled = true;
            var copy = new List<string>(paths);
            var callback = extract ? OnExtract : OnLater;
            Close();
            if (callback != null) callback(copy);
        }
    }

    /// <summary>在监视线程的 WinForms 消息循环中复用解压交互窗口。</summary>
    internal sealed class WatchUi : IDisposable
    {
        private readonly Control ui;
        private readonly Func<ConfigSnapshot> configSource;
        private readonly ConfigSnapshot initialConfig;
        private readonly Func<string> currentSource;
        private ProgressWindow progressForm;
        private volatile bool cancelled;
        private TaskPause pause;
        private IDisposable pauseScope;
        private readonly Func<bool> stopping;
        private bool active;

        public WatchUi(Control ui, Func<ConfigSnapshot> configSource, Func<string> currentSource, Func<bool> stopping)
        {
            this.stopping = stopping;
            this.ui = ui;
            this.configSource = configSource;
            try { initialConfig = configSource == null ? null : configSource(); } catch { initialConfig = null; }
            this.currentSource = currentSource;
        }

        private ConfigSnapshot Config
        {
            get
            {
                try
                {
                    var current = configSource == null ? null : configSource();
                    if (current != null) return current;
                }
                catch { }
                return initialConfig;
            }
        }

        public bool IsCancelled() { return pause == null ? cancelled : pause.Check(() => cancelled || stopping()); }

        private bool OnUi(Action action)
        {
            try
            {
                if (ui == null || ui.IsDisposed || !ui.IsHandleCreated) return false;
                if (ui.InvokeRequired) { ui.Invoke(action); return true; }
                action();
                return true;
            }
            catch { return false; }
        }

        private T OnUi<T>(Func<T> func, T fallback)
        {
            try
            {
                if (ui == null || ui.IsDisposed || !ui.IsHandleCreated) return fallback;
                if (ui.InvokeRequired) return (T)ui.Invoke(func);
                return func();
            }
            catch { return fallback; }
        }

        public void Begin()
        {
            cancelled = false;
            pause = new TaskPause();
            pauseScope = pause.Bind();
            OnUi(() => { active = true; });
        }

        public void End()
        {
            if (pauseScope != null) pauseScope.Dispose();
            pauseScope = null;
            OnUi(() =>
            {
                active = false;
                if (progressForm != null) progressForm.Dismiss();
                progressForm = null;
            });
        }

        private void ApplyProgress(PipelineProgress progress)
        {
            if (!active) return;
            if (progressForm == null && progress.EventName == "run-start" && ShouldShowProgress())
            {
                var config = Config;
                var spec = FlowConfigBuilder.Build(FlowTraceStore.ExtractKind, config);
                progressForm = new ProgressWindow("解压", UiText.T("正在准备解压…"), () =>
                {
                    cancelled = true;
                    progressForm.Cancelling();
                }, pause, spec);
                System.Windows.Forms.Integration.ElementHost.EnableModelessKeyboardInterop(progressForm);
                progressForm.Show();
            }
            if (progressForm != null) progressForm.Apply(0, progress);
        }

        public string PromptPassword(PasswordPromptRequest request)
        {
            return OnUi(() => cancelled || request == null ? null : InteractionWindow.Password(progressForm, request), (string)null);
        }

        public VaultCredential UnlockVault(VaultUnlockRequest request)
        {
            return OnUi(() => cancelled || request == null || request.Vault == null
                ? null : InteractionWindow.Unlock(progressForm, request, "解锁密码"), (VaultCredential)null);
        }

        private bool ShouldShowProgress()
        {
            try
            {
                var source = currentSource != null ? currentSource() : "";
                long bytes = 0;
                if (!string.IsNullOrEmpty(source) && File.Exists(source))
                {
                    try { bytes = new FileInfo(source).Length; } catch { }
                    try
                    {
                        var group = ArchiveDetect.BuildVolumeGroups(new[] { source }).FirstOrDefault();
                        if (group != null && group.SetBytes > bytes) bytes = group.SetBytes;
                    }
                    catch { }
                }
                var config = Config;
                var hideRunSize = config == null ? 10 : config.GetInt("hideRunSize", 10);
                return ExtractionInteraction.ShouldShowProgress(hideRunSize, bytes);
            }
            catch { return true; }
        }

        public void Progress(PipelineProgress progress)
        {
            if (progress == null) return;
            try
            {
                if (ui == null || ui.IsDisposed || !ui.IsHandleCreated) return;
                ui.BeginInvoke(new Action(() => ApplyProgress(progress)));
            }
            catch { }
        }

        public void ShowResult(ExtractionResult result)
        {
            if (result == null) return;
            OnUi(() =>
            {
                var status = result.Status ?? "failed";
                var config = Config;
                var resultNotify = config == null || config.GetBool("resultNotify", true);
                if (!ExtractionInteraction.ShouldShowResultSummary(resultNotify, status)) return;
                var anySuccess = status == "ok" || status == "partial";
                if (ExtractionInteraction.ShouldOpenFolder(config != null && config.GetBool("openFolderAfter", false), status, anySuccess))
                    OpenFolders(result);
                var text = BuildSummaryText(result);
                InteractionWindow.Message(UiText.T("ArcFlow - 解压结果通知"), text);
            });
        }

        private void OpenFolders(ExtractionResult result)
        {
            var dirs = new List<string>();
            var paths = new List<string>();
            if (result.Outputs != null) paths.AddRange(result.Outputs);
            if (result.LocalOutputs != null) paths.AddRange(result.LocalOutputs);
            if (result.Copies != null)
                foreach (var copy in result.Copies)
                {
                    if (!string.IsNullOrEmpty(copy.Path))
                        AddDir(dirs, Directory.Exists(copy.Path) ? copy.Path : Path.GetDirectoryName(copy.Path));
                    if (!string.IsNullOrEmpty(copy.Source))
                        AddDir(dirs, Directory.Exists(copy.Source) ? copy.Source : Path.GetDirectoryName(copy.Source));
                }
            foreach (var path in paths)
                if (!string.IsNullOrEmpty(path))
                    AddDir(dirs, Directory.Exists(path) ? path : Path.GetDirectoryName(path));
            foreach (var dir in dirs.Take(5))
            {
                try { using (Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true })) { } }
                catch { }
            }
        }

        private static void AddDir(List<string> dirs, string path)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return;
            if (dirs.Any(d => string.Equals(d, path, StringComparison.OrdinalIgnoreCase))) return;
            dirs.Add(path);
        }

        private static string BuildSummaryText(ExtractionResult result)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine(UiText.T("最终结果：") + UiText.T(TaskLogWriter.ResultText(result.Status ?? "failed")));
            if (result.Sources != null && result.Sources.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine(UiText.T("原始文件：") + result.Sources[0]);
            }
            var outputs = new List<string>();
            if (result.LocalOutputs != null) outputs.AddRange(result.LocalOutputs);
            if (result.Outputs != null) outputs.AddRange(result.Outputs);
            outputs = outputs.Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToList();
            if (outputs.Count > 0)
            {
                sb.AppendLine(UiText.T("最终产物："));
                foreach (var path in outputs)
                    sb.AppendLine("  " + path + (Directory.Exists(path) ? UiText.T("（文件夹）") : ""));
            }
            if (result.Copies != null && result.Copies.Count > 0)
            {
                sb.AppendLine(UiText.T("复制位置："));
                foreach (var copy in result.Copies.Take(10))
                    if (copy != null && !string.IsNullOrEmpty(copy.Path)) sb.AppendLine("  " + copy.Path);
            }
            if (result.Errors != null && result.Errors.Count > 0)
            {
                sb.AppendLine(UiText.T("失败原因："));
                foreach (var issue in result.Errors.Take(8))
                    if (issue != null) sb.AppendLine("  " + UiText.T(issue.Message));
            }
            if (result.Skips != null && result.Skips.Count > 0)
            {
                sb.AppendLine(UiText.T("跳过原因："));
                foreach (var issue in result.Skips.Take(8))
                    if (issue != null) sb.AppendLine("  " + UiText.T(issue.Message));
            }
            return sb.ToString().TrimEnd();
        }

        public void Dispose() { End(); }
    }
}
