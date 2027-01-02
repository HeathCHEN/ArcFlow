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
        private readonly Canvas belt = new Canvas { Height = 100 };
        private readonly TranslateTransform slide = new TranslateTransform();
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        private readonly Dictionary<string, Border> markers = new Dictionary<string, Border>();
        private readonly ExtractionProgress[] jobs;
        private int selected, lastJob = -1, lastPosition, browse;
        private bool dirty, closing, stationChanged;

        internal ProgressWindow(string action, string initial, Action stop, params FlowTraceDocument[] specs)
            : base(UiText.T("ArcFlow - 正在" + action), 660)
        {
            jobs = specs.Select(spec => new ExtractionProgress(spec)).ToArray();
            cancel = AddButton("取消", false, stop);
            elapsed = LabelText("", 12, "Muted");
            Footer.Children.Add(elapsed);
            var stack = new StackPanel();
            Body.Children.Add(stack);
            context = LabelText(UiText.T(jobs.Length > 0 ? "解压流水线" : action + "进度"), 12, "Muted");
            stack.Children.Add(context);
            status = LabelText(initial, 17);
            status.FontWeight = FontWeights.SemiBold;
            status.Margin = new Thickness(0, 4, 0, 12);
            stack.Children.Add(status);
            if (jobs.Length != 0)
            {
                var surface = new StackPanel();
                stack.Children.Add(new Border { Background = Paint("Card"), BorderBrush = Paint("Line"),
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Child = surface });
                var head = new DockPanel { Margin = new Thickness(16, 12, 16, 0) };
                badge = LabelText("", 11);
                var pill = new Border { Child = badge, CornerRadius = new CornerRadius(10), Background = Paint("SubtleHover"),
                    Padding = new Thickness(9, 2, 9, 2) };
                DockPanel.SetDock(pill, Dock.Right);
                head.Children.Add(pill);
                phase = LabelText("", 12, "Muted");
                head.Children.Add(phase);
                surface.Children.Add(head);

                var viewport = new Grid { ClipToBounds = true, Background = Brushes.Transparent };
                viewport.OpacityMask = new LinearGradientBrush(new GradientStopCollection {
                    new GradientStop(Colors.Transparent, 0), new GradientStop(Colors.Black, 0.09),
                    new GradientStop(Colors.Black, 0.91), new GradientStop(Colors.Transparent, 1)
                }, 0);
                belt.RenderTransform = slide;
                viewport.Children.Add(belt);
                viewport.MouseWheel += (s, e) =>
                {
                    browse += e.Delta > 0 ? -1 : 1;
                    DrawBelt(jobs[selected], true);
                    e.Handled = true;
                };
                surface.Children.Add(viewport);
                detail = LabelText("", 12, "Muted");
                detail.Margin = new Thickness(16, 0, 16, 13);
                detail.HorizontalAlignment = HorizontalAlignment.Center;
                surface.Children.Add(detail);
                var overview = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 11) };
                foreach (var step in specs[0].Frames.SelectMany(f => f.Steps))
                {
                    var mark = new Border { Height = 7, Width = 7, CornerRadius = new CornerRadius(4), Margin = new Thickness(4, 2, 4, 2) };
                    markers.Add(step.Id, mark);
                    overview.Children.Add(mark);
                }
                summary = LabelText("", 11, "Muted");
                summary.Margin = new Thickness(10, 0, 0, 0);
                overview.Children.Add(summary);
                surface.Children.Add(overview);
            }
            track = new Grid { Height = 6, ClipToBounds = true, Visibility = Visibility.Hidden,
                Margin = new Thickness(0, jobs.Length > 0 ? 12 : 0, 0, 0) };
            track.Children.Add(new Border { Background = Paint("Line"), CornerRadius = new CornerRadius(2) });
            fill = new Border { Background = Paint("StageOk"), CornerRadius = new CornerRadius(2),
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
            SetFraction(job.Candidates > 0 ? (double)job.Candidate / job.Candidates : job.Percent / 100.0);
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
            if (advance || job.Finished || stationChanged || badge.Text != UiText.T(job.Current == "" ? "待执行" : job.States[job.Current]))
                DrawBelt(job, false);
            if (job.TransferDetail != "") detail.ToolTip = detail.Text = job.TransferDetail;
            stationChanged = false;
            lastJob = selected;
            lastPosition = job.Position;
        }

        private void DrawBelt(ExtractionProgress job, bool manual)
        {
            var steps = job.Spec.Frames.SelectMany(f => f.Steps).ToList();
            var upcoming = steps.Where(s => job.States[s.Id] == "待执行").ToList();
            var active = steps.FirstOrDefault(s => s.Id == job.Current);
            var state = active == null ? (job.Finished ? job.Outcome : "待执行") : job.States[active.Id];
            if (active != null && job.InsideEngine && state == "执行中") upcoming.Insert(0, active);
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

            // Completed stations leave to the left. The belt advances in execution
            // order even on nested returns, not in registry or frame creation order.
            var pitch = Math.Min(184, belt.ActualWidth / 3.2);
            browse = Math.Max(-job.History.Count, Math.Min(browse, upcoming.Count));
            belt.Children.Clear();
            for (int offset = browse - 4; offset <= browse + 4; offset++)
            {
                if (offset < -job.History.Count || offset > upcoming.Count) continue;
                var x = belt.ActualWidth / 2 + (offset - browse) * pitch;
                if (offset < upcoming.Count)
                {
                    var rail = new Line { X1 = x + 25, X2 = x + pitch - 25, Y1 = 36, Y2 = 36,
                        Stroke = Paint(offset < 0 ? "StatusOk" : "StageGroup"), StrokeThickness = 2,
                        StrokeDashArray = offset < 0 ? null : new DoubleCollection { 3, 4 } };
                    belt.Children.Add(rail);
                }
                var previous = offset < 0 ? job.History[job.History.Count + offset] : null;
                var name = previous != null ? previous.Name
                    : offset == 0 ? (job.Station == "" ? UiText.T(job.Finished ? job.Outcome : "正在准备…") : job.Station)
                    : UiText.T(FlowDisplay.StepTitle(upcoming[offset - 1].Id));
                var value = previous != null ? previous.State : offset == 0 ? state : "待执行";
                var color = value == "待执行" ? Paint("Muted") : StateColor(value);
                var current = offset == 0;
                var size = current ? 40 : 28;
                var number = LabelText(value == "已完成" ? "✓" : value == "失败" || value == "已取消" ? "×"
                    : value == "已跳过" ? "–" : job.Position + offset == 0 ? "…" : (job.Position + offset).ToString("00"), current ? 15 : 12);
                number.HorizontalAlignment = HorizontalAlignment.Center;
                number.FontWeight = FontWeights.SemiBold;
                number.Foreground = current ? Paint("Canvas") : color;
                var node = new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size / 2),
                    Background = current ? color : Paint("ControlFill"), BorderBrush = color,
                    BorderThickness = new Thickness(1), Child = number };
                if (current)
                {
                    var halo = new Ellipse { Width = 52, Height = 52, Fill = color, Opacity = 0.14 };
                    Place(halo, x - 26, 10);
                }
                Place(node, x - size / 2, 36 - size / 2);
                var title = LabelText(name, current ? 14 : 12);
                title.Width = pitch - 8;
                title.TextAlignment = TextAlignment.Center;
                title.Foreground = current ? Paint("Ink") : Paint("Muted");
                title.FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal;
                title.ToolTip = name + " · " + UiText.T(value);
                AutomationProperties.SetAutomationId(title, current ? "CurrentStation" : "Station" + offset);
                Place(title, x - title.Width / 2, 65);
            }
            if (lastJob == selected && job.Position > lastPosition && !manual && SystemParameters.ClientAreaAnimation)
            {
                var distance = Math.Min(2 * pitch, slide.X + pitch * (job.Position - lastPosition));
                slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(distance, 0, TimeSpan.FromMilliseconds(240)) {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
                });
            }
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
        }

        internal void Dismiss()
        {
            closing = true;
            Close();
        }
    }
}
