using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using ArcFlow.Core;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Flow;
using ArcFlow.Core.Pipeline;

namespace ArcFlow.Cli
{
    internal sealed class ProgressWindow : InteractionWindow
    {
        private readonly TextBlock status, elapsed, context, detail, phase, badge, summary;
        private readonly Button cancel;
        private readonly Border fill;
        private readonly Grid track;
        private readonly Canvas belt = new Canvas { Height = ConveyorPath.SceneHeight };
        private readonly ConveyorFactory conveyor;
        private readonly TranslateTransform slide = new TranslateTransform();
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        private readonly Dictionary<string, Border> markers = new Dictionary<string, Border>();
        private readonly ExtractionProgress[] jobs;
        private int selected, lastJob = -1, lastPosition, browse;
        private double lastBeltWidth = -1, lastBeltHeight = -1;
        private bool dirty, closing, stationChanged;

        internal ProgressWindow(string action, string initial, Action stop, params FlowTraceDocument[] specs)
            : base(UiText.T("ArcFlow - 正在" + action), 700)
        {
            conveyor = new ConveyorFactory(belt, key => Paint(key));
            jobs = specs.Select(spec => new ExtractionProgress(spec)).ToArray();
            cancel = AddButton("取消", false, stop);
            elapsed = LabelText("", 12, "Muted");
            Footer.Children.Add(elapsed);
            var stack = new StackPanel();
            Body.Children.Add(stack);
            context = LabelText(UiText.T(jobs.Length > 0 ? "解压流水线" : action + "进度"), 12, "Muted");
            stack.Children.Add(context);
            status = LabelText(initial, 18);
            status.FontWeight = FontWeights.SemiBold;
            status.Margin = new Thickness(0, 6, 0, 12);
            stack.Children.Add(status);
            if (jobs.Length != 0)
            {
                var surface = new StackPanel();
                stack.Children.Add(new Border { Background = Paint("Card"), BorderBrush = Paint("Line"),
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Child = surface });
                var head = new DockPanel { Margin = new Thickness(16, 10, 16, 10) };
                badge = LabelText("", 11);
                badge.FontWeight = FontWeights.Medium;
                var pill = new Border { Child = badge, CornerRadius = new CornerRadius(10), Background = Paint("SubtleHover"),
                    Padding = new Thickness(10, 3, 10, 3), VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(pill, Dock.Right);
                head.Children.Add(pill);
                phase = LabelText("", 12.5, "Muted");
                phase.VerticalAlignment = VerticalAlignment.Center;
                head.Children.Add(phase);
                surface.Children.Add(new Border {
                    BorderBrush = Paint("Line"), BorderThickness = new Thickness(0, 0, 0, 1), Child = head
                });

                var viewport = new Grid { ClipToBounds = true, Background = Brushes.Transparent, Margin = new Thickness(4, 6, 4, 4) };
                belt.RenderTransform = slide;
                AutomationProperties.SetAutomationId(belt, "ConveyorScene");
                AutomationProperties.SetName(belt, "ConveyorScene");
                viewport.Children.Add(belt);
                viewport.MouseWheel += (s, e) =>
                {
                    browse += e.Delta > 0 ? -1 : 1;
                    DrawBelt(jobs[selected], true);
                    e.Handled = true;
                };
                belt.SizeChanged += (s, e) => { dirty = true; };
                surface.Children.Add(viewport);
                var cardFooter = new StackPanel { Margin = new Thickness(16, 10, 16, 10) };
                detail = LabelText("", 12, "Muted");
                detail.HorizontalAlignment = HorizontalAlignment.Center;
                detail.Margin = new Thickness(0, 0, 0, 8);
                cardFooter.Children.Add(detail);
                var overview = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
                foreach (var step in specs[0].Frames.SelectMany(f => f.Steps))
                {
                    var mark = new Border { Height = 7, Width = 7, CornerRadius = new CornerRadius(4), Margin = new Thickness(4, 2, 4, 2) };
                    markers.Add(step.Id, mark);
                    overview.Children.Add(mark);
                }
                summary = LabelText("", 11, "Muted");
                summary.Margin = new Thickness(10, 0, 0, 0);
                overview.Children.Add(summary);
                cardFooter.Children.Add(overview);
                surface.Children.Add(new Border {
                    BorderBrush = Paint("Line"), BorderThickness = new Thickness(0, 1, 0, 0), Child = cardFooter
                });
            }
            track = new Grid { Height = 6, ClipToBounds = true, Visibility = Visibility.Hidden,
                Margin = new Thickness(0, jobs.Length > 0 ? 12 : 0, 0, 0) };
            track.Children.Add(new Border { Background = Paint("Line"), CornerRadius = new CornerRadius(3) });
            fill = new Border { Background = Paint("StageOk"), CornerRadius = new CornerRadius(3),
                HorizontalAlignment = HorizontalAlignment.Left };
            track.Children.Add(fill);
            AutomationProperties.SetName(track, UiText.T(action + "进度"));
            stack.Children.Add(track);
            PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape) { stop(); e.Handled = true; } };
            Closing += (s, e) => { if (!closing) { e.Cancel = true; stop(); } };
            timer.Tick += (s, e) => Tick();
            Loaded += (s, e) => { dirty = jobs.Length > 0; Tick(); timer.Start(); };
            Closed += (s, e) => timer.Stop();
        }

        internal void Apply(int index, PipelineProgress progress)
        {
            if (!cancel.IsEnabled) return;
            var before = jobs[index].Position;
            jobs[index].Apply(progress);
            if (jobs[index].Position != before || (progress.EventName == "transfer" && jobs[selected].Percent < 0))
                selected = index;
            if (progress.EventName == "list-start") stationChanged = true;
            dirty = true;
        }

        internal void ApplyCopy(PipelineProgress progress)
        {
            if (!cancel.IsEnabled) return;
            context.Text = UiText.T("正在复制：") + progress.CurrentFile;
            status.Text = ExtractionProgress.TransferText(progress, false);
            SetFraction(progress.Percent / 100.0);
        }

        private void Tick()
        {
            if (!cancel.IsEnabled) return;
            elapsed.Text = UiText.Format("已用时 {1} 秒（按 Esc 可取消）", (int)clock.Elapsed.TotalSeconds);
            if (dirty) Render();
            var job = jobs.Length > 0 ? jobs[selected] : null;
            if (job == null) return;
            var fraction = job.Candidates > 0 ? (double)job.Candidate / job.Candidates : job.Percent / 100.0;
            SetFraction(fraction);
            conveyor.Update(clock.Elapsed.TotalSeconds, fraction, !job.Finished);
        }

        private void SetFraction(double fraction)
        {
            if (fraction < 0)
            {
                track.Visibility = Visibility.Hidden;
                fill.Width = 0;
                return;
            }
            if (track.Visibility != Visibility.Visible)
            {
                track.Visibility = Visibility.Visible;
                // A newly visible element has no measured width until the next layout pass.
                track.UpdateLayout();
            }
            fill.Width = track.ActualWidth * Math.Min(1, fraction);
        }

        private Brush StateColor(string state)
        {
            return Paint(state == "失败" || state == "已取消" ? "Validation" : state == "已完成" ? "StatusOk"
                : state == "执行中" || state == "回溯中" ? "IconAccent"
                : state == "待执行" ? "StageGroup" : state == "未启用" ? "Line" : "StageCancel");
        }

        private void Render()
        {
            dirty = false;
            var job = jobs[selected];
            var prefix = jobs.Length > 1 ? UiText.Format("归档文件 {1}/{2}", selected + 1, jobs.Length) : UiText.T("解压流水线");
            context.Text = prefix + (job.FileName == "" ? "" : "  ·  " + UiText.Format("第 {1} 层 · {2}", job.Depth + 1, job.FileName));
            context.ToolTip = context.Text;
            if (job.Message != "") status.Text = job.Message;
            status.ToolTip = status.Text;
            var advance = lastJob != selected || lastPosition != job.Position;
            if (advance || job.Finished || stationChanged) browse = 0;
            var resized = Math.Abs(belt.ActualWidth - lastBeltWidth) > 0.5 || Math.Abs(belt.ActualHeight - lastBeltHeight) > 0.5;
            if (advance || job.Finished || stationChanged || resized
                || badge.Text != UiText.T(job.Current == "" ? "待执行" : job.States[job.Current]))
                DrawBelt(job, false);
            if (job.TransferDetail != "") detail.ToolTip = detail.Text = job.TransferDetail;
            stationChanged = false;
            lastJob = selected;
            lastPosition = job.Position;
        }

        private void DrawBelt(ExtractionProgress job, bool manual)
        {
            var steps = job.Spec.Frames.SelectMany(f => f.Steps).ToList();
            var active = steps.FirstOrDefault(s => s.Id == job.Current);
            var state = active == null ? (job.Finished ? job.Outcome : "待执行") : job.States[active.Id];
            phase.Text = active == null ? UiText.T(job.Finished ? "解压流水线" : "正在准备…")
                : UiText.T(FlowDisplay.Phase(active.Id)) + "  /  " + UiText.T(FlowDisplay.StepTitle(active.Id));
            badge.Text = UiText.T(state);
            badge.Foreground = state == "待执行" ? Paint("Muted") : StateColor(state);
            if (job.TransferDetail != "") detail.ToolTip = detail.Text = job.TransferDetail;
            else if (active != null)
            {
                var fallback = FlowDisplay.StepDetailFallback(active.Id);
                detail.Text = UiText.T((UiText.IsEnglish || active.Detail == "") && fallback != "" ? fallback : active.Detail);
                detail.ToolTip = detail.Text;
            }
            foreach (var step in steps)
            {
                var mark = markers[step.Id];
                mark.Background = StateColor(job.States[step.Id]);
                var label = UiText.T(FlowDisplay.StepTitle(step.Id)) + " · " + UiText.T(job.States[step.Id]);
                mark.ToolTip = label;
                AutomationProperties.SetName(mark, label);
            }
            summary.Text = String.Join("   ·   ", new[] { "已完成", "已跳过", "未启用", "嵌套帧专用" }
                .Where(s => job.States.ContainsValue(s))
                .Select(s => UiText.T(s) + " " + job.States.Values.Count(v => v == s)));
            int currentIndex;
            var stages = ConveyorPlan.BuildStages(job, out currentIndex);
            int visibleCount;
            int clampedBrowse;
            var windowStart = ConveyorPlan.WindowStart(stages.Count, currentIndex, browse, out visibleCount, out clampedBrowse);
            browse = clampedBrowse;
            conveyor.Rebuild(stages, currentIndex, windowStart, visibleCount, clock.Elapsed.TotalSeconds, job.Finished, state == "已完成");
            lastBeltWidth = belt.ActualWidth;
            lastBeltHeight = belt.ActualHeight;
        }

        private void Place(UIElement item, double left, double top)
        {
            Canvas.SetLeft(item, left);
            Canvas.SetTop(item, top);
            belt.Children.Add(item);
        }

        internal void Cancelling()
        {
            cancel.IsEnabled = false;
            track.Visibility = Visibility.Hidden;
            status.Text = UiText.T("正在取消…");
            elapsed.Text = UiText.T("等待 7-Zip 结束当前步骤");
        }

        internal void Finish(IList<ExtractionResult> results)
        {
            timer.Stop();
            cancel.IsEnabled = false;
            for (int i = 0; i < jobs.Length && i < results.Count; i++)
            {
                jobs[i].Finish(results[i]);
                if (results[i].Status != "ok") selected = i;
            }
            Render();
            elapsed.Text = "";
            var ok = results.All(r => r.Status == "ok");
            track.Visibility = ok ? Visibility.Visible : Visibility.Hidden;
            track.UpdateLayout();
            fill.Width = ok ? track.ActualWidth : 0;
            fill.Background = Paint(ok ? "StatusOk" : "Validation");
            conveyor.Complete(ok);
        }

        internal void Dismiss()
        {
            closing = true;
            Close();
        }
    }
}
