using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Pipeline;
using ArcFlow.Core.Watch;

namespace ArcFlow.Cli
{
    /// <summary>watchAuto=0 提示窗口：列出候选并返回「立即解压」或「稍后」。</summary>
    internal sealed class WatchPromptForm : Form
    {
        private readonly bool english;
        private readonly List<string> paths = new List<string>();
        private readonly TextBox list;
        private readonly Button extractButton;
        private readonly Button laterButton;
        private bool handled;
        public Action<List<string>> OnExtract;
        public Action<List<string>> OnLater;

        public WatchPromptForm(bool english)
        {
            this.english = english;
            Text = english ? "ArcFlow - Ready to extract" : "ArcFlow - 发现可解压的文件";
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            TopMost = true;
            ClientSize = new Size(580, 260);
            var label = new Label
            {
                Left = 16, Top = 14, Width = 548, Height = 24, UseMnemonic = false,
                Text = english ? "New archives are ready to extract in watched folders:"
                    : "监视文件夹里有下载完成、可以解压的内容："
            };
            list = new TextBox
            {
                Left = 16, Top = 44, Width = 548, Height = 148, Multiline = true, ReadOnly = true,
                ScrollBars = ScrollBars.Vertical, BackColor = SystemColors.Window, AccessibleName = "候选文件"
            };
            extractButton = new Button
            {
                Text = english ? "Extract now" : "立即解压",
                Left = 300, Top = 210, Width = 120, Height = 30, AccessibleName = "立即解压"
            };
            laterButton = new Button
            {
                Text = english ? "Later" : "稍后",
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
                lines.Add(english ? ("... and " + (paths.Count - 12) + " more") : ("……另有 " + (paths.Count - 12) + " 项"));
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
        private readonly bool english;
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

        public WatchUi(Control ui, ConfigSnapshot config, bool english, Func<string> currentSource)
        {
            this.ui = ui;
            this.config = config;
            this.english = english;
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
                Text = english ? "ArcFlow - Extracting" : "ArcFlow - 正在解压",
                StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = true,
                ClientSize = new Size(520, 190), KeyPreview = true
            };
            titleLabel = new Label
            {
                Left = 16, Top = 14, Width = 488, Height = 40, AutoEllipsis = true, UseMnemonic = false,
                Font = new Font(SystemFonts.MessageBoxFont, FontStyle.Bold),
                Text = english ? "Preparing extraction..." : "正在准备解压…"
            };
            detailLabel = new Label
            {
                Left = 16, Top = 60, Width = 488, Height = 22, AutoEllipsis = true, UseMnemonic = false,
                Text = english ? "Preparing..." : "正在准备…"
            };
            bar = new ProgressBar
            {
                Left = 16, Top = 90, Width = 488, Height = 18, Style = ProgressBarStyle.Marquee,
                MarqueeAnimationSpeed = 30, AccessibleName = english ? "Extraction progress" : "解压进度"
            };
            cancelButton = new Button
            {
                Text = english ? "Cancel" : "取消",
                Left = 424, Top = 132, Width = 80, Height = 28, AccessibleName = english ? "Cancel" : "取消"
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
                var prefix = english ? ("Elapsed " + (int)clock.Elapsed.TotalSeconds + " s (Esc to cancel)")
                    : ("已用时 " + (int)clock.Elapsed.TotalSeconds + " 秒（按 Esc 可取消）");
                detailLabel.Text = prefix;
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
                if (titleLabel != null && !titleLabel.IsDisposed) titleLabel.Text = english ? "Cancelling..." : "正在取消…";
                if (detailLabel != null && !detailLabel.IsDisposed) detailLabel.Text = english ? "Waiting for 7-Zip to stop" : "等待 7-Zip 结束当前步骤";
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
                titleLabel.Text = english ? "Extracting..." : "正在解压…";
                detailLabel.Text = english ? "Preparing..." : "正在准备…";
                if (!progressForm.Visible) progressForm.Show();
            }
            if (!progressShown || progressForm == null || progressForm.IsDisposed) return;
            if (progress.EventName == "run-start") titleLabel.Text = english ? "Preparing extraction..." : "正在准备解压…";
            else if (progress.EventName == "extract-start")
            {
                titleLabel.Text = (english ? "Extracting: " : "正在解压：") + (progress.FrameLabel ?? "");
                bar.Style = ProgressBarStyle.Marquee;
            }
            else if (progress.EventName == "step-down-start")
            {
                var label = StepLabel(progress.StepId);
                if (label != "")
                    titleLabel.Text = label + (string.IsNullOrEmpty(progress.FrameLabel) ? "" : (english ? ": " : "：") + progress.FrameLabel);
            }
            else if (progress.EventName == "password-try")
            {
                var parts = (progress.StepId ?? "").Split('/');
                int index, total;
                if (parts.Length == 2 && Int32.TryParse(parts[0], out index) && Int32.TryParse(parts[1], out total) && total > 0)
                {
                    titleLabel.Text = (english ? "Trying passwords from the library (" : "正在尝试密码库（第 ")
                        + index + "/" + total + (english ? ")" : " 条）")
                        + (string.IsNullOrEmpty(progress.FrameLabel) ? "" : (english ? ": " : "：") + progress.FrameLabel);
                    bar.Style = ProgressBarStyle.Continuous;
                    bar.Maximum = total;
                    bar.Value = Math.Min(Math.Max(index - 1, 0), total);
                }
            }
            else if (progress.EventName == "password-prompt")
                titleLabel.Text = (english ? "Waiting for password: " : "等待输入密码：") + (progress.FrameLabel ?? "");
            else if (progress.EventName == "fallback-list" || progress.EventName == "fallback-list-done"
                || progress.EventName == "fallback-verify" || progress.EventName == "fallback-extract"
                || progress.EventName == "fallback-extract-done")
            {
                titleLabel.Text = (english ? "Fallback engine: " : "备用引擎处理：") + (progress.StepId ?? "")
                    + (string.IsNullOrEmpty(progress.FrameLabel) ? "" : (english ? ": " : "：") + progress.FrameLabel);
                bar.Style = ProgressBarStyle.Marquee;
            }
        }

        private string StepLabel(string stepId)
        {
            if (english)
            {
                switch (stepId)
                {
                    case "frame-setup": return "Preparing extraction";
                    case "archive-scan": return "Inspecting archive";
                    case "embedded-extract": return "Reading archive";
                    case "output-rules": return "Organizing output";
                    case "nested-expand":
                    case "nested-mark": return "Nested extraction";
                    case "output-final-rename": return "Renaming results";
                    case "mojibake-auto": return "Fixing garbled names";
                    case "copy-outputs": return "Copying results";
                    default: return "";
                }
            }
            switch (stepId)
            {
                case "frame-setup": return "准备解压";
                case "archive-scan": return "识别压缩包";
                case "embedded-extract": return "读取压缩包";
                case "output-rules": return "整理输出";
                case "nested-expand":
                case "nested-mark": return "嵌套解压";
                case "output-final-rename": return "重命名结果";
                case "mojibake-auto": return "修复乱码文件名";
                case "copy-outputs": return "复制结果";
                default: return "";
            }
        }

        public string PromptPassword(PasswordPromptRequest request)
        {
            if (request == null) return null;
            return OnUi(() =>
            {
                var title = request.Attempt == 0
                    ? (english ? "ArcFlow - Enter archive password" : "ArcFlow - 输入压缩包密码")
                    : (english ? "ArcFlow - Enter archive password again" : "ArcFlow - 请输入压缩包密码");
                var description = request.VaultLocked
                    ? (english ? "The archive is encrypted and the password vault is locked with no usable password. Enter the archive password:"
                        : "压缩包已加密，密码库已锁定且没有可用密码。请输入压缩包密码：")
                    : request.CandidateCount > 0
                        ? (english ? "The archive is encrypted and none of the saved passwords worked. Enter the archive password:"
                            : "压缩包已加密，密码库中的候选密码都不正确。请输入压缩包密码：")
                        : (english ? "The archive is encrypted and no saved password is available. Enter the archive password:"
                            : "压缩包已加密，密码库中没有可用密码。请输入压缩包密码：");
                return ShowPasswordBox(title, description, Path.GetFileName(request.Archive ?? ""),
                    request.LastError ?? "", english ? "OK" : "确定", english ? "Cancel" : "取消");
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
                        english ? "ArcFlow - Unlock password vault" : "ArcFlow - 解锁密码库",
                        english ? "The password vault is protected. Enter the vault password to use saved passwords:"
                            : "密码库已受保护，请输入解锁密码以使用已保存的密码：",
                        Path.GetFileName(request.Archive ?? ""), error,
                        english ? "Unlock" : "解锁密码", english ? "Cancel" : "取消");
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
                var errorLabel = new Label { Left = 16, Top = 78, Width = 428, Height = 20, UseMnemonic = false, ForeColor = Color.Firebrick, Text = error ?? "" };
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
                var text = BuildSummaryText(result, english);
                using (var dialog = new Form
                {
                    Text = english ? "ArcFlow - Extraction result" : "ArcFlow - 解压结果通知",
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
                        Text = english ? "OK" : "确定", Left = 544, Top = 392, Width = 80, Height = 28,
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

        private static string ResultText(string status, bool english)
        {
            if (english)
            {
                switch (status)
                {
                    case "ok": return "Success";
                    case "partial": return "Partial";
                    case "cancelled": return "Cancelled";
                    case "skipped": return "Skipped";
                    default: return "Failed";
                }
            }
            switch (status)
            {
                case "ok": return "成功";
                case "partial": return "部分成功";
                case "cancelled": return "已取消";
                case "skipped": return "已跳过";
                default: return "失败";
            }
        }

        private static string BuildSummaryText(ExtractionResult result, bool english)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine((english ? "Final result: " : "最终结果：") + ResultText(result.Status ?? "failed", english));
            if (result.Sources != null && result.Sources.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine((english ? "Source: " : "原始文件：") + result.Sources[0]);
            }
            var outputs = new List<string>();
            if (result.LocalOutputs != null) outputs.AddRange(result.LocalOutputs);
            if (result.Outputs != null) outputs.AddRange(result.Outputs);
            outputs = outputs.Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToList();
            if (outputs.Count > 0)
            {
                sb.AppendLine(english ? "Outputs:" : "最终产物：");
                foreach (var path in outputs)
                    sb.AppendLine("  " + path + (Directory.Exists(path) ? (english ? " (folder)" : "（文件夹）") : ""));
            }
            if (result.Copies != null && result.Copies.Count > 0)
            {
                sb.AppendLine(english ? "Copied to:" : "复制位置：");
                foreach (var copy in result.Copies.Take(10))
                    if (copy != null && !string.IsNullOrEmpty(copy.Path)) sb.AppendLine("  " + copy.Path);
            }
            if (result.Errors != null && result.Errors.Count > 0)
            {
                sb.AppendLine(english ? "Failure reasons:" : "失败原因：");
                foreach (var issue in result.Errors.Take(8))
                    if (issue != null) sb.AppendLine("  " + issue.Message);
            }
            if (result.Skips != null && result.Skips.Count > 0)
            {
                sb.AppendLine(english ? "Skipped:" : "跳过原因：");
                foreach (var issue in result.Skips.Take(8))
                    if (issue != null) sb.AppendLine("  " + issue.Message);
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
