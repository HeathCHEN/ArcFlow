using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows.Threading;
using ArcFlow.Core;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Flow;
using ArcFlow.Core.Mojibake;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Pipeline;
using ArcFlow.Core.Tasks;

namespace ArcFlow.Cli
{
    internal sealed class InteractiveExtractionSession : IDisposable
    {
        private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        private readonly ProgressWindow window;
        private readonly object promptGate = new object();
        private volatile bool cancelled;
        private readonly TaskPause pause;
        private bool completed;

        public InteractiveExtractionSession(bool visible, string initial, string action = "解压", IList<ExtractionRequest> requests = null, LiveTask live = null)
        {
            pause = new TaskPause(live);
            if (!visible) return;
            var specs = requests == null ? new FlowTraceDocument[0] : requests.Select(FlowConfigBuilder.BuildExtraction).ToArray();
            window = new ProgressWindow(action, initial, Cancel, pause, specs);
            if (requests == null) return;
            for (int i = 0; i < requests.Count; i++)
            {
                var index = i;
                requests[i].ReportTransfers = true;
                requests[i].Progress += progress => dispatcher.BeginInvoke(DispatcherPriority.Background,
                    new Action(() => window.Apply(index, progress)));
            }
        }

        public bool IsCancelled() { return pause.Check(() => cancelled); }

        public void ReportCopy(PipelineProgress progress)
        {
            dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => window.ApplyCopy(progress)));
        }

        private void Cancel()
        {
            if (completed || cancelled) return;
            cancelled = true;
            window.Cancelling();
        }

        public T Run<T>(Func<T> work)
        {
            T result = default(T);
            Exception error = null;
            var frame = new DispatcherFrame();
            var worker = new Thread(() =>
            {
                try { using (pause.Bind()) result = work(); }
                catch (Exception ex) { error = ex; }
                finally
                {
                    dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                    {
                        completed = true;
                        var batch = result as IList<ExtractionResult>;
                        if (window == null || batch == null) { frame.Continue = false; return; }
                        window.Finish(batch);
                        var finishTime = System.Diagnostics.Stopwatch.StartNew();
                        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
                        timer.Tick += (s, e) =>
                        {
                            if (finishTime.ElapsedMilliseconds < 450 || (!window.Settled && !cancelled && finishTime.ElapsedMilliseconds < 3200)) return;
                            timer.Stop();
                            frame.Continue = false;
                        };
                        timer.Start();
                    }));
                }
            }) { IsBackground = true, Name = "ArcFlow task UI" };
            if (window != null) window.Show();
            worker.Start();
            Dispatcher.PushFrame(frame);
            if (error != null) throw new InvalidOperationException(error.Message, error);
            return result;
        }

        // Modal dialogs pump dispatcher messages. Serialize sibling workers outside the STA.
        private T Prompt<T>(Func<T> show)
        {
            lock (promptGate)
                return dispatcher.Invoke(() => cancelled ? default(T) : show(), DispatcherPriority.Background);
        }

        public string PromptPassword(PasswordPromptRequest request)
        {
            return Prompt(() => InteractionWindow.Password(window, request));
        }

        public bool ConfirmExisting(string archive, int count)
        {
            return Prompt(() => InteractionWindow.ConfirmExtraction(window, archive, count, null));
        }

        public VaultCredential UnlockVault(VaultUnlockRequest request)
        {
            return Prompt(() => InteractionWindow.Unlock(window, request));
        }

        public bool ConfirmMojibake(MojibakeConfirmRequest request)
        {
            var message = request.Message;
            if (String.IsNullOrEmpty(message)) message = MojibakeService.BuildConfirmMessage(request.Plan);
            return Prompt(() => InteractionWindow.Message(UiText.T("ArcFlow - 乱码文件名"), UiText.TranslateDetail(message), window, true));
        }

        public bool ConfirmArchiveCopy(string destination)
        {
            return Prompt(() => InteractionWindow.Message(UiText.T("ArcFlow - 确认复制"),
                UiText.T("解压结果仍为压缩包。是否继续复制到以下位置？") + "\n" + destination, window, true, true));
        }

        public void Dispose()
        {
            if (window != null) window.Dismiss();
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
    }
}
