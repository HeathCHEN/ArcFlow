using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using ArcFlow.Core;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Mojibake;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Pipeline;

namespace ArcFlow.Cli
{
    /// <summary>
    /// WinForms 交互宿主：WinExe 从资源管理器右键启动时没有控制台，
    /// 由本类在 STA 主线程显示进度、密码/解锁输入和结果摘要，解压本身在后台线程执行。
    /// </summary>
    internal sealed class InteractiveExtractionSession : IDisposable
    {
        private readonly Form form;
        private readonly bool showProgress;
        private readonly Label statusLabel;
        private readonly Label detailLabel;
        private readonly ProgressBar bar;
        private readonly Button cancelButton;
        private readonly System.Windows.Forms.Timer timer;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private volatile bool cancelled;
        private bool completed;
        private Exception workerError;
        private string statusText;

        public InteractiveExtractionSession(bool showProgress, string initialStatus, string action = "解压")
        {
            this.showProgress = showProgress;
            statusText = initialStatus ?? "";
            form = new Form
            {
                Text = UiText.T("ArcFlow - 正在" + action),
                StartPosition = showProgress ? FormStartPosition.CenterScreen : FormStartPosition.Manual,
                FormBorderStyle = showProgress ? FormBorderStyle.FixedDialog : FormBorderStyle.None,
                MaximizeBox = false,
                MinimizeBox = false,
                ShowInTaskbar = showProgress,
                ClientSize = new Size(520, 190),
                KeyPreview = true
            };
            if (!showProgress)
            {
                form.Location = new Point(-32000, -32000);
                form.Size = new Size(1, 1);
                form.Opacity = 0;
            }
            var title = new Label
            {
                Left = 16, Top = 14, Width = 488, Height = 40, AutoEllipsis = true, UseMnemonic = false,
                Font = new Font(SystemFonts.MessageBoxFont, FontStyle.Bold), Text = statusText,
                AccessibleRole = AccessibleRole.StaticText
            };
            detailLabel = new Label
            {
                Left = 16, Top = 60, Width = 488, Height = 22, AutoEllipsis = true, UseMnemonic = false,
                Text = UiText.T("正在准备…"), AccessibleRole = AccessibleRole.StaticText
            };
            bar = new ProgressBar
            {
                Left = 16, Top = 90, Width = 488, Height = 18, Style = ProgressBarStyle.Marquee,
                MarqueeAnimationSpeed = 30, AccessibleName = UiText.T(action + "进度"), AccessibleRole = AccessibleRole.ProgressBar
            };
            statusLabel = title;
            cancelButton = new Button
            {
                Text = UiText.T("取消"), Left = 424, Top = 132, Width = 80, Height = 28,
                AccessibleName = UiText.T("取消"), AccessibleRole = AccessibleRole.PushButton
            };
            cancelButton.Click += (sender, args) => Cancel();
            form.Controls.AddRange(new Control[] { title, detailLabel, bar, cancelButton });
            form.KeyDown += (sender, args) =>
            {
                if (args.KeyCode == Keys.Escape)
                {
                    Cancel();
                    args.Handled = true;
                }
            };
            form.FormClosing += (sender, args) =>
            {
                if (!completed && args.CloseReason == CloseReason.UserClosing)
                {
                    args.Cancel = true;
                    Cancel();
                }
            };
            timer = new System.Windows.Forms.Timer { Interval = 1000 };
            timer.Tick += (sender, args) =>
            {
                if (!completed && showProgress)
                    detailLabel.Text = UiText.Format("已用时 {1} 秒（按 Esc 可取消）", (int)clock.Elapsed.TotalSeconds);
            };
        }

        public bool IsCancelled() { return cancelled; }

        public void Cancel()
        {
            if (cancelled) return;
            cancelled = true;
            try
            {
                if (!form.IsDisposed && form.IsHandleCreated)
                    form.BeginInvoke(new Action(() =>
                    {
                        if (form.IsDisposed) return;
                        statusLabel.Text = UiText.T("正在取消…");
                        detailLabel.Text = UiText.T("等待 7-Zip 结束当前步骤");
                        cancelButton.Enabled = false;
                    }));
            }
            catch { }
        }

        public T Run<T>(Func<T> work)
        {
            T result = default(T);
            form.Shown += (sender, args) =>
            {
                if (showProgress) timer.Start();
                var worker = new Thread(() => Work(() => result = work())) { IsBackground = true, Name = "ArcFlow task UI" };
                worker.Start();
            };
            Application.Run(form);
            timer.Stop();
            if (workerError != null)
                throw new InvalidOperationException(workerError.Message, workerError);
            return result;
        }

        private void Work(Action work)
        {
            try { work(); }
            catch (Exception ex) { workerError = ex; }
            finally
            {
                completed = true;
                try
                {
                    if (!form.IsDisposed && form.IsHandleCreated)
                        form.BeginInvoke(new Action(() =>
                        {
                            if (!form.IsDisposed) form.Close();
                        }));
                }
                catch { }
            }
        }

        public void UpdateProgress(PipelineProgress progress)
        {
            if (!showProgress || completed || progress == null) return;
            Post(() => ApplyProgress(progress));
        }

        private void ApplyProgress(PipelineProgress progress)
        {
            if (form.IsDisposed) return;
            switch (progress.EventName)
            {
                case "run-start":
                    statusLabel.Text = UiText.T("正在准备解压…");
                    break;
                case "step-down-start":
                    var label = UiText.T(StepLabel(progress.StepId));
                    if (label != "")
                        statusLabel.Text = label + (string.IsNullOrEmpty(progress.FrameLabel) ? "" : UiText.T("：") + progress.FrameLabel);
                    break;
                case "extract-start":
                    statusLabel.Text = UiText.T("正在解压：") + (progress.FrameLabel ?? "");
                    bar.Style = ProgressBarStyle.Marquee;
                    break;
                case "password-try":
                    var parts = (progress.StepId ?? "").Split('/');
                    int index, total;
                    if (parts.Length == 2 && Int32.TryParse(parts[0], out index) && Int32.TryParse(parts[1], out total) && total > 0)
                    {
                        statusLabel.Text = UiText.Format("正在尝试密码库（第 {1}/{2} 条）", index, total)
                            + (string.IsNullOrEmpty(progress.FrameLabel) ? "" : UiText.T("：") + progress.FrameLabel);
                        bar.Style = ProgressBarStyle.Continuous;
                        bar.Maximum = total;
                        bar.Value = Math.Min(Math.Max(index - 1, 0), total);
                    }
                    break;
                case "password-prompt":
                    statusLabel.Text = UiText.T("等待输入密码：") + (progress.FrameLabel ?? "");
                    break;
                case "fallback-list":
                case "fallback-list-done":
                    statusLabel.Text = UiText.T("备用引擎检查压缩包：") + (progress.StepId ?? "")
                        + (string.IsNullOrEmpty(progress.FrameLabel) ? "" : UiText.T("：") + progress.FrameLabel);
                    bar.Style = ProgressBarStyle.Marquee;
                    break;
                case "fallback-verify":
                    statusLabel.Text = UiText.T("备用引擎验证密码：") + (progress.StepId ?? "");
                    break;
                case "fallback-extract":
                    statusLabel.Text = UiText.T("正在用备用引擎解压：") + (progress.StepId ?? "")
                        + (string.IsNullOrEmpty(progress.FrameLabel) ? "" : UiText.T("：") + progress.FrameLabel);
                    bar.Style = ProgressBarStyle.Marquee;
                    break;
                case "fallback-extract-done":
                    statusLabel.Text = UiText.T("备用引擎处理完成：") + (progress.StepId ?? "");
                    break;
            }
        }

        internal static string StepLabel(string stepId)
        {
            switch (stepId)
            {
                case "frame-setup": return "准备解压";
                case "archive-scan": return "识别压缩包";
                case "embedded-extract": return "读取压缩包";
                case "output-rules": return "整理输出";
                case "layout-direct":
                case "layout-folder":
                case "layout-smart": return "提交产物";
                case "nested-expand":
                case "nested-mark": return "嵌套解压";
                case "output-final-rename": return "重命名结果";
                case "mojibake-auto": return "修复乱码文件名";
                case "mojibake-tool": return "调用乱码处理软件";
                case "copy-outputs": return "复制结果";
                default: return "";
            }
        }

        // Modal dialogs pump WinForms messages, including Invoke from sibling workers.
        private readonly object promptGate = new object();

        public string PromptPassword(PasswordPromptRequest request)
        {
            if (form.IsDisposed || !form.IsHandleCreated) return null;
            try
            {
                lock (promptGate) return (string)form.Invoke(new Func<string>(() => ShowPasswordDialog(request)));
            }
            catch { return null; }
        }

        private string ShowPasswordDialog(PasswordPromptRequest request)
        {
            var error = request.LastError ?? "";
            var title = request.Attempt == 0 ? "ArcFlow - 输入压缩包密码" : "ArcFlow - 请输入压缩包密码";
            var description = request.VaultLocked
                ? "压缩包已加密，密码库已锁定且没有可用密码。请输入压缩包密码："
                : request.CandidateCount > 0
                    ? "压缩包已加密，密码库中的候选密码都不正确。请输入压缩包密码："
                    : "压缩包已加密，密码库中没有可用密码。请输入压缩包密码：";
            return ShowPasswordBox(title, description, Path.GetFileName(request.Archive ?? ""), error, "输入密码");
        }

        public VaultCredential UnlockVault(VaultUnlockRequest request)
        {
            if (form.IsDisposed || !form.IsHandleCreated) return null;
            try
            {
                lock (promptGate) return (VaultCredential)form.Invoke(new Func<VaultCredential>(() => ShowVaultUnlock(request)));
            }
            catch { return null; }
        }

        public bool ConfirmMojibake(MojibakeConfirmRequest request)
        {
            // 无窗口/已关闭时按旧版静默模式语义直接自动重命名。
            if (form.IsDisposed || !form.IsHandleCreated) return true;
            try
            {
                lock (promptGate) return (bool)form.Invoke(new Func<bool>(() => ShowMojibakeConfirm(request)));
            }
            catch { return true; }
        }

        public bool ConfirmArchiveCopy(string destination)
        {
            lock (promptGate)
                return (bool)form.Invoke(new Func<bool>(() =>
                    MessageBox.Show(form, UiText.T("解压结果仍为压缩包。是否继续复制到以下位置？") + "\n" + destination,
                        UiText.T("ArcFlow - 确认复制"), MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                        MessageBoxDefaultButton.Button2) == DialogResult.Yes));
        }

        private bool ShowMojibakeConfirm(MojibakeConfirmRequest request)
        {
            var message = request == null ? "" : (request.Message ?? "");
            if (message == "" && request != null) message = MojibakeService.BuildConfirmMessage(request.Plan);
            return MessageBox.Show(form, UiText.TranslateDetail(message), UiText.T("ArcFlow - 乱码文件名"),
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
        }

        private VaultCredential ShowVaultUnlock(VaultUnlockRequest request)
        {
            var error = "";
            while (true)
            {
                var password = ShowPasswordBox("ArcFlow - 解锁密码库",
                    "密码库已受保护，请输入解锁密码以使用已保存的密码：",
                    Path.GetFileName(request.Archive ?? ""), error, "解锁密码");
                if (password == null) return null;
                try { return PasswordVault.Unlock(request.Vault, password); }
                catch (Exception ex) { error = ex.Message; }
            }
        }

        private string ShowPasswordBox(string title, string description, string subject, string error, string confirmText)
        {
            using (var dialog = new Form
            {
                Text = UiText.T(title),
                StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                ShowInTaskbar = false,
                ClientSize = new Size(460, 208),
                TopMost = true
            })
            {
                var head = new Label
                {
                    Left = 16, Top = 14, Width = 428, Height = 38, UseMnemonic = false,
                    Text = UiText.T(description), AccessibleRole = AccessibleRole.StaticText
                };
                var file = new Label
                {
                    Left = 16, Top = 54, Width = 428, Height = 20, AutoEllipsis = true, UseMnemonic = false,
                    Text = subject ?? "", AccessibleRole = AccessibleRole.StaticText
                };
                var errorLabel = new Label
                {
                    Left = 16, Top = 78, Width = 428, Height = 20, UseMnemonic = false,
                    ForeColor = Color.Firebrick, Text = UiText.T(error ?? ""),
                    AccessibleRole = AccessibleRole.StaticText
                };
                var input = new TextBox
                {
                    Left = 16, Top = 104, Width = 428, MaxLength = 256,
                    UseSystemPasswordChar = true, AccessibleName = UiText.T("密码"), AccessibleRole = AccessibleRole.Text
                };
                var ok = new Button
                {
                    Text = UiText.T("确定"), Left = 268, Top = 154, Width = 80, Height = 28,
                    DialogResult = DialogResult.OK, AccessibleName = UiText.T("确定"),
                    AccessibleRole = AccessibleRole.PushButton, Enabled = false
                };
                var cancel = new Button
                {
                    Text = UiText.T("取消"), Left = 364, Top = 154, Width = 80, Height = 28,
                    DialogResult = DialogResult.Cancel, AccessibleName = UiText.T("取消"),
                    AccessibleRole = AccessibleRole.PushButton
                };
                input.TextChanged += (sender, args) => ok.Enabled = input.Text.Length > 0;
                if (error != "")
                {
                    ok.Enabled = false;
                }
                dialog.Controls.AddRange(new Control[] { head, file, errorLabel, input, ok, cancel });
                dialog.AcceptButton = ok;
                dialog.CancelButton = cancel;
                dialog.Shown += (sender, args) => { dialog.Activate(); input.Focus(); };
                var result = showProgress ? dialog.ShowDialog(form) : dialog.ShowDialog();
                return result == DialogResult.OK ? input.Text : null;
            }
        }

        private void Post(Action action)
        {
            try
            {
                if (!form.IsDisposed && form.IsHandleCreated)
                    form.BeginInvoke(action);
            }
            catch { }
        }

        public void Dispose()
        {
            timer.Dispose();
            if (!form.IsDisposed) form.Dispose();
        }
    }
}
