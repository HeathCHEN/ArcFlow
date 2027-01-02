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
            ClientSize = new Size(580, 260);
            var label = new Label
            {
                Left = 16, Top = 14, Width = 548, Height = 24, UseMnemonic = false,
                Text = UiText.T("监视文件夹里有下载完成、可以解压的内容：")
            };
            list = new TextBox
            {
                Left = 16, Top = 44, Width = 548, Height = 148, Multiline = true, ReadOnly = true,
                ScrollBars = ScrollBars.Vertical, BackColor = SystemColors.Window, AccessibleName = "候选文件"
            };
            extractButton = new Button
            {
                Text = UiText.T("立即解压"),
                Left = 300, Top = 210, Width = 120, Height = 30, AccessibleName = "立即解压"
            };
            laterButton = new Button
            {
                Text = UiText.T("稍后"),
                Left = 432, Top = 210, Width = 120, Height = 30, AccessibleName = "稍后"
            };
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
            Controls.AddRange(new Control[] { label, list, extractButton, laterButton });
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

    /// <summary>watchSilent=0 展示流程的 WinForms 交互宿主（进度/密码/解锁/结果摘要）。</summary>
    internal sealed class WatchUi : IDisposable
    {
        private readonly Control ui;
        private readonly ConfigSnapshot config;
        private readonly Func<string> currentSource;
        private Form progressForm;
        private Label titleLabel;
        private Label detailLabel;
        private ProgressBar bar;
        private Button cancelButton;
        private System.Windows.Forms.Timer clockTimer;
        private Stopwatch clock;
        private volatile bool cancelled;
        private bool active;
        private bool progressShown;

        public WatchUi(Control ui, ConfigSnapshot config, Func<string> currentSource)
        {
            this.ui = ui;
            this.config = config;
            this.currentSource = currentSource;
        }

        public bool IsCancelled() { return cancelled; }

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
            OnUi(() =>
            {
                active = true;
                progressShown = false;
                if (progressForm == null || progressForm.IsDisposed) BuildProgressForm();
                if (clockTimer != null) clockTimer.Stop();
                if (clock != null) clock.Reset();
            });
        }

        public void End()
        {
            OnUi(() =>
            {
                active = false;
                if (clockTimer != null) clockTimer.Stop();
                if (progressForm != null && !progressForm.IsDisposed && progressForm.Visible)
                    progressForm.Hide();
                progressShown = false;
            });
        }

        private void EnsureProgressForm()
        {
            if (progressForm != null && !progressForm.IsDisposed) return;
            progressForm = new Form
            {
                Text = UiText.T("ArcFlow - 正在解压"),
                StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = true,
                ClientSize = new Size(520, 190), KeyPreview = true
            };
            titleLabel = new Label
            {
                Left = 16, Top = 14, Width = 488, Height = 40, AutoEllipsis = true, UseMnemonic = false,
                Font = new Font(SystemFonts.MessageBoxFont, FontStyle.Bold),
                Text = UiText.T("正在准备解压…")
            };
            detailLabel = new Label
            {
                Left = 16, Top = 60, Width = 488, Height = 22, AutoEllipsis = true, UseMnemonic = false,
                Text = UiText.T("正在准备…")
            };
            bar = new ProgressBar
            {
                Left = 16, Top = 90, Width = 488, Height = 18, Style = ProgressBarStyle.Marquee,
                MarqueeAnimationSpeed = 30, AccessibleName = UiText.T("解压进度")
            };
            cancelButton = new Button
            {
                Text = UiText.T("取消"),
                Left = 424, Top = 132, Width = 80, Height = 28, AccessibleName = UiText.T("取消")
            };
            cancelButton.Click += (sender, args) => Cancel();
            progressForm.Controls.AddRange(new Control[] { titleLabel, detailLabel, bar, cancelButton });
            progressForm.KeyDown += (sender, args) =>
            {
                if (args.KeyCode == Keys.Escape) { Cancel(); args.Handled = true; }
            };
            progressForm.FormClosing += (sender, args) =>
            {
                if (active && args.CloseReason == CloseReason.UserClosing)
                {
                    args.Cancel = true;
                    Cancel();
                }
            };
            clock = new Stopwatch();
            clockTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            clockTimer.Tick += (sender, args) =>
            {
                if (!active || detailLabel == null) return;
                detailLabel.Text = UiText.Format("已用时 {1} 秒（按 Esc 可取消）", (int)clock.Elapsed.TotalSeconds);
            };
        }

        private void BuildProgressForm()
        {
            EnsureProgressForm();
        }

        private void Cancel()
        {
            if (cancelled) return;
            cancelled = true;
            try
            {
                if (titleLabel != null && !titleLabel.IsDisposed) titleLabel.Text = UiText.T("正在取消…");
                if (detailLabel != null && !detailLabel.IsDisposed) detailLabel.Text = UiText.T("等待 7-Zip 结束当前步骤");
                if (cancelButton != null && !cancelButton.IsDisposed) cancelButton.Enabled = false;
            }
            catch { }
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
                return ExtractionInteraction.ShouldShowProgress(config.GetInt("hideRunSize", 10), bytes);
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

        private void ApplyProgress(PipelineProgress progress)
        {
            if (!active) return;
            if (progress.EventName == "run-start" && !progressShown)
            {
                if (!ShouldShowProgress()) return;
                EnsureProgressForm();
                progressShown = true;
                clock.Reset();
                clock.Start();
                clockTimer.Start();
                titleLabel.Text = UiText.T("正在解压…");
                detailLabel.Text = UiText.T("正在准备…");
                if (!progressForm.Visible) progressForm.Show();
            }
            if (!progressShown || progressForm == null || progressForm.IsDisposed) return;
            if (progress.EventName == "run-start") titleLabel.Text = UiText.T("正在准备解压…");
            else if (progress.EventName == "extract-start")
            {
                titleLabel.Text = (UiText.T("正在解压：")) + (progress.FrameLabel ?? "");
                bar.Style = ProgressBarStyle.Marquee;
            }
            else if (progress.EventName == "step-down-start")
            {
                var label = UiText.T(InteractiveExtractionSession.StepLabel(progress.StepId));
                if (label != "")
                    titleLabel.Text = label + (string.IsNullOrEmpty(progress.FrameLabel) ? "" : (UiText.T("：")) + progress.FrameLabel);
            }
            else if (progress.EventName == "password-try")
            {
                var parts = (progress.StepId ?? "").Split('/');
                int index, total;
                if (parts.Length == 2 && Int32.TryParse(parts[0], out index) && Int32.TryParse(parts[1], out total) && total > 0)
                {
                    titleLabel.Text = UiText.Format("正在尝试密码库（第 {1}/{2} 条）", index, total)
                        + (string.IsNullOrEmpty(progress.FrameLabel) ? "" : (UiText.T("：")) + progress.FrameLabel);
                    bar.Style = ProgressBarStyle.Continuous;
                    bar.Maximum = total;
                    bar.Value = Math.Min(Math.Max(index - 1, 0), total);
                }
            }
            else if (progress.EventName == "password-prompt")
                titleLabel.Text = (UiText.T("等待输入密码：")) + (progress.FrameLabel ?? "");
            else if (progress.EventName == "fallback-list" || progress.EventName == "fallback-list-done"
                || progress.EventName == "fallback-verify" || progress.EventName == "fallback-extract"
                || progress.EventName == "fallback-extract-done")
            {
                titleLabel.Text = (UiText.T("备用引擎处理：")) + (progress.StepId ?? "")
                    + (string.IsNullOrEmpty(progress.FrameLabel) ? "" : (UiText.T("：")) + progress.FrameLabel);
                bar.Style = ProgressBarStyle.Marquee;
            }
        }

        public string PromptPassword(PasswordPromptRequest request)
        {
            if (request == null) return null;
            return OnUi(() =>
            {
                var title = request.Attempt == 0
                    ? (UiText.T("ArcFlow - 输入压缩包密码"))
                    : (UiText.T("ArcFlow - 请输入压缩包密码"));
                var description = request.VaultLocked
                    ? (UiText.T("压缩包已加密，密码库已锁定且没有可用密码。请输入压缩包密码："))
                    : request.CandidateCount > 0
                        ? (UiText.T("压缩包已加密，密码库中的候选密码都不正确。请输入压缩包密码："))
                        : (UiText.T("压缩包已加密，密码库中没有可用密码。请输入压缩包密码："));
                return ShowPasswordBox(title, description, Path.GetFileName(request.Archive ?? ""),
                    request.LastError ?? "", UiText.T("确定"), UiText.T("取消"));
            }, (string)null);
        }

        public VaultCredential UnlockVault(VaultUnlockRequest request)
        {
            if (request == null || request.Vault == null) return null;
            return OnUi(() =>
            {
                var error = "";
                while (true)
                {
                    var password = ShowPasswordBox(
                        UiText.T("ArcFlow - 解锁密码库"),
                        UiText.T("密码库已受保护，请输入解锁密码以使用已保存的密码："),
                        Path.GetFileName(request.Archive ?? ""), error,
                        UiText.T("解锁密码"), UiText.T("取消"));
                    if (password == null) return (VaultCredential)null;
                    try { return PasswordVault.Unlock(request.Vault, password); }
                    catch (Exception ex) { error = ex.Message; }
                }
            }, (VaultCredential)null);
        }

        private string ShowPasswordBox(string title, string description, string subject, string error, string confirmText, string cancelText)
        {
            using (var dialog = new Form
            {
                Text = title,
                StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false,
                ClientSize = new Size(460, 208), TopMost = true
            })
            {
                var head = new Label { Left = 16, Top = 14, Width = 428, Height = 38, UseMnemonic = false, Text = description };
                var file = new Label { Left = 16, Top = 54, Width = 428, Height = 20, AutoEllipsis = true, UseMnemonic = false, Text = subject ?? "" };
                var errorLabel = new Label { Left = 16, Top = 78, Width = 428, Height = 20, UseMnemonic = false, ForeColor = Color.Firebrick, Text = UiText.T(error ?? "") };
                var input = new TextBox { Left = 16, Top = 104, Width = 428, MaxLength = 256, UseSystemPasswordChar = true, AccessibleName = "密码" };
                var ok = new Button { Text = confirmText, Left = 268, Top = 154, Width = 80, Height = 28, DialogResult = DialogResult.OK, Enabled = false };
                var cancel = new Button { Text = cancelText, Left = 364, Top = 154, Width = 80, Height = 28, DialogResult = DialogResult.Cancel };
                input.TextChanged += (sender, args) => ok.Enabled = input.Text.Length > 0;
                if (error != "") ok.Enabled = false;
                dialog.Controls.AddRange(new Control[] { head, file, errorLabel, input, ok, cancel });
                dialog.AcceptButton = ok;
                dialog.CancelButton = cancel;
                dialog.Shown += (sender, args) => { dialog.Activate(); input.Focus(); };
                var owner = progressShown && progressForm != null && !progressForm.IsDisposed && progressForm.Visible ? progressForm : null;
                var result = owner != null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
                return result == DialogResult.OK ? input.Text : null;
            }
        }

        public void ShowResult(ExtractionResult result)
        {
            if (result == null) return;
            OnUi(() =>
            {
                var status = result.Status ?? "failed";
                if (!ExtractionInteraction.ShouldShowResultSummary(config.GetBool("resultNotify", true), status)) return;
                var anySuccess = status == "ok" || status == "partial";
                if (ExtractionInteraction.ShouldOpenFolder(config.GetBool("openFolderAfter", false), status, anySuccess))
                    OpenFolders(result);
                var text = BuildSummaryText(result);
                using (var dialog = new Form
                {
                    Text = UiText.T("ArcFlow - 解压结果通知"),
                    StartPosition = FormStartPosition.CenterScreen,
                    FormBorderStyle = FormBorderStyle.FixedDialog,
                    MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = true,
                    ClientSize = new Size(640, 440)
                })
                {
                    var box = new TextBox
                    {
                        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                        Left = 16, Top = 16, Width = 608, Height = 360, Text = text,
                        BackColor = SystemColors.Window, AccessibleName = "结果摘要"
                    };
                    var ok = new Button
                    {
                        Text = UiText.T("确定"), Left = 544, Top = 392, Width = 80, Height = 28,
                        DialogResult = DialogResult.OK
                    };
                    dialog.Controls.AddRange(new Control[] { box, ok });
                    dialog.AcceptButton = ok;
                    dialog.CancelButton = ok;
                    dialog.Shown += (sender, args) => { dialog.Activate(); ok.Focus(); };
                    dialog.ShowDialog();
                }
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

        public void Dispose()
        {
            try { if (progressForm != null && !progressForm.IsDisposed) progressForm.Dispose(); } catch { }
            try { if (clockTimer != null) clockTimer.Dispose(); } catch { }
        }
    }
}
