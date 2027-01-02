using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using ArcFlow.Core;
using ArcFlow.Core.Flow;

namespace ArcFlow.Cli
{
    internal sealed class ConveyorStage
    {
        internal string Name = "";
        internal string State = "";
        internal string StepId = "";
        internal bool Current;
    }

    // Pure stage projection shared by the progress window and host tests:
    // completed history -> current station -> pending steps, with a sliding
    // window that auto-follows the current station and supports wheel browsing.
    internal static class ConveyorPlan
    {
        internal const int Radius = 5;

        internal static List<ConveyorStage> BuildStages(ExtractionProgress job, out int currentIndex)
        {
            var list = new List<ConveyorStage>();
            currentIndex = -1;
            if (job == null) return list;
            foreach (var record in job.History)
            {
                if (record.FrameDepth != job.Depth) continue;
                list.Add(new ConveyorStage { Name = record.Name ?? "", State = record.State ?? "", StepId = record.StepId ?? "" });
            }
            var steps = job.Spec.Frames.SelectMany(f => f.Steps).ToList();
            var active = steps.FirstOrDefault(s => s.Id == job.Current);
            var state = active == null ? (job.Finished ? job.Outcome : "待执行") : job.States[active.Id];
            var name = job.Station == "" ? UiText.T(job.Finished ? job.Outcome : "正在准备…") : job.Station;
            currentIndex = list.Count;
            list.Add(new ConveyorStage { Name = name, State = state, StepId = job.Current, Current = true });
            var frameSteps = (job.Finalizing && job.Spec.Frames.Count > 1 ? job.Spec.Frames[1] : job.Spec.Frames[0]).Steps;
            var pending = frameSteps.Where(s => job.States.ContainsKey(s.Id) && job.States[s.Id] == "待执行").ToList();
            if (active != null && job.InsideEngine && state == "执行中")
            {
                var activeName = UiText.T(FlowDisplay.StepTitle(active.Id));
                if (!String.Equals(activeName, name, StringComparison.Ordinal)) pending.Insert(0, active);
            }
            foreach (var step in pending)
                list.Add(new ConveyorStage { Name = UiText.T(FlowDisplay.StepTitle(step.Id)), State = job.States[step.Id], StepId = step.Id });
            return list;
        }

        internal static int WindowStart(int total, int currentIndex, int browse, out int visibleCount, out int clampedBrowse)
        {
            visibleCount = 0;
            clampedBrowse = 0;
            if (total <= 0 || currentIndex < 0) return 0;
            var center = currentIndex + browse;
            if (center < 0) center = 0;
            if (center >= total) center = total - 1;
            var start = Math.Max(0, center - Radius);
            var end = Math.Min(total, center + Radius + 1);
            visibleCount = end - start;
            clampedBrowse = center - currentIndex;
            return start;
        }
    }

    internal sealed class ConveyorFactory
    {
        private sealed class StationVisual
        {
            internal ConveyorStage Stage;
            internal Canvas Root;
            internal TextBlock Label;
            internal Ellipse Halo;
            internal Ellipse Light;
            internal Grid MeterHost;
            internal Border MeterFill;
            internal RotateTransform Spin;
            internal double MeterWidth = 24;
            internal double X, Y;
            internal int Slot;
        }

        private readonly Canvas canvas;
        private readonly Brush ink, muted, line, card, controlFill, controlFillHover;
        private readonly Brush iconAccent, stageOk, stageGroup, stageCancel, statusOk, validation, subtleHover;
        private readonly ContentControl product;
        private readonly TextBlock productAnchor;
        private readonly List<StationVisual> stations = new List<StationVisual>();
        private readonly List<RotateTransform> idleSpins = new List<RotateTransform>();
        private ConveyorPath path;
        private Path beltBase, beltSurface, beltTread, beltProgress;
        private StationVisual currentStation;
        private int currentSlotIndex = -1;
        private double productDistance;
        private double moveFrom, moveTo, moveStart, moveDuration;
        private double lastTargetDistance = double.NaN;
        private double lastProgressGeometryDistance = -1;
        private double lastWidth = -1;
        private double lastFrameTime;
        private int lastWindowStart = -1;
        private bool moving, finished, currentSucceeded;

        internal ConveyorFactory(Canvas canvas, Func<string, Brush> paint)
        {
            this.canvas = canvas;
            ink = paint("Ink");
            muted = paint("Muted");
            line = paint("Line");
            card = paint("Card");
            controlFill = paint("ControlFill");
            controlFillHover = paint("ControlFillHover");
            iconAccent = paint("IconAccent");
            stageOk = paint("StageOk");
            stageGroup = paint("StageGroup");
            stageCancel = paint("StageCancel");
            statusOk = paint("StatusOk");
            validation = paint("Validation");
            subtleHover = paint("SubtleHover");
            product = CreateProduct();
            productAnchor = new TextBlock { Width = 26, Height = 18, Text = " ", IsHitTestVisible = false };
            AutomationProperties.SetAutomationId(productAnchor, "ConveyorProduct");
            AutomationProperties.SetName(productAnchor, "ConveyorProduct");
            Canvas.SetZIndex(productAnchor, 101);
        }

        private ContentControl CreateProduct()
        {
            var item = new Canvas { Width = 26, Height = 18 };
            var shadow = new Ellipse { Width = 20, Height = 5, Fill = ink, Opacity = 0.16 };
            Canvas.SetLeft(shadow, 3);
            Canvas.SetTop(shadow, 12);
            item.Children.Add(shadow);
            var box = new Border
            {
                Width = 20, Height = 14, CornerRadius = new CornerRadius(3),
                Background = stageOk, BorderBrush = ink, BorderThickness = new Thickness(1)
            };
            Canvas.SetLeft(box, 3);
            Canvas.SetTop(box, 2);
            item.Children.Add(box);
            var tape = new Border { Width = 4, Height = 14, Background = card, Opacity = 0.8 };
            Canvas.SetLeft(tape, 11);
            Canvas.SetTop(tape, 2);
            item.Children.Add(tape);
            var label = new Border { Width = 9, Height = 3, CornerRadius = new CornerRadius(1), Background = card, Opacity = 0.9 };
            Canvas.SetLeft(label, 5);
            Canvas.SetTop(label, 10);
            item.Children.Add(label);
            var arrow = new Path
            {
                Data = Geometry.Parse("M0,0 L3.6,3 L0,6"), Stroke = ink, StrokeThickness = 1.2,
                StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                Opacity = 0.65
            };
            Canvas.SetLeft(arrow, 17);
            Canvas.SetTop(arrow, 6);
            item.Children.Add(arrow);
            var host = new ContentControl
            {
                Width = 26, Height = 18, Content = item, IsTabStop = false, Focusable = false,
                IsHitTestVisible = false
            };
            Canvas.SetZIndex(host, 100);
            return host;
        }

        private Brush StatePaint(string state)
        {
            if (state == "失败" || state == "已取消") return validation;
            if (state == "已完成") return statusOk;
            if (state == "执行中" || state == "回溯中") return iconAccent;
            if (state == "待执行") return stageGroup;
            if (state == "未启用") return line;
            return stageCancel;
        }

        internal void Rebuild(IList<ConveyorStage> stages, int currentIndex, int windowStart, int visibleCount, double time, bool done, bool ok)
        {
            finished = done;
            currentSucceeded = ok;
            var width = canvas.ActualWidth > 0.5 ? canvas.ActualWidth : 616;
            var widthChanged = Math.Abs(width - lastWidth) > 0.5;
            lastWidth = width;
            if (path == null || widthChanged) path = new ConveyorPath(width);
            canvas.Children.Clear();
            stations.Clear();
            idleSpins.Clear();
            currentStation = null;
            currentSlotIndex = -1;
            var snap = widthChanged || windowStart != lastWindowStart || double.IsNaN(lastTargetDistance);
            lastWindowStart = windowStart;

            var geometry = path.BuildGeometry();
            beltBase = new Path
            {
                Data = geometry, Stroke = line, StrokeThickness = 12,
                StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            };
            canvas.Children.Add(beltBase);
            beltSurface = new Path
            {
                Data = geometry, Stroke = stageGroup, StrokeThickness = 8, Opacity = 0.85,
                StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            };
            canvas.Children.Add(beltSurface);
            beltProgress = new Path
            {
                Data = null, Stroke = iconAccent, StrokeThickness = 4, Opacity = 0.92,
                StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            };
            canvas.Children.Add(beltProgress);
            beltTread = new Path
            {
                Data = geometry, Stroke = ink, StrokeThickness = 2, Opacity = 0.34,
                StrokeDashArray = new DoubleCollection { 3, 5 },
                StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            };
            canvas.Children.Add(beltTread);
            DrawFactoryDecor();

            var visible = 0;
            if (stages != null)
                visible = Math.Min(Math.Min(visibleCount, ConveyorPath.Capacity), Math.Max(0, stages.Count - windowStart));
            for (var offset = 0; offset < visible; offset++)
            {
                var stage = stages[windowStart + offset];
                var point = path.SlotPoint(offset);
                var visual = BuildStation(stage, offset, point, currentIndex == windowStart + offset);
                stations.Add(visual);
                if (stage.Current)
                {
                    currentStation = visual;
                    currentSlotIndex = offset;
                }
                canvas.Children.Add(visual.Root);
                canvas.Children.Add(visual.Label);
            }
            DrawIdleSlots(visible);
            canvas.Children.Add(product);
            canvas.Children.Add(productAnchor);
            lastProgressGeometryDistance = -1;
            var target = currentSlotIndex >= 0 ? path.SlotDistance(currentSlotIndex) : double.NaN;
            if (double.IsNaN(target))
            {
                productVisibility(false);
                moving = false;
                lastTargetDistance = double.NaN;
                return;
            }
            productVisibility(true);
            if (snap)
            {
                productDistance = target;
                moveFrom = target;
                moveTo = target;
                moving = false;
            }
            else if (Math.Abs(target - lastTargetDistance) > 0.5)
            {
                moveFrom = productDistance;
                moveTo = target;
                moveStart = time;
                var delta = Math.Abs(moveTo - moveFrom);
                moveDuration = Math.Max(0.34, Math.Min(0.85, delta / 520.0 + 0.28));
                moving = true;
            }
            else
            {
                moveTo = target;
            }
            lastTargetDistance = target;
            UpdateProduct(time);
        }

        private void productVisibility(bool visible)
        {
            product.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
            if (productAnchor != null) productAnchor.Visibility = product.Visibility;
            if (!visible && beltProgress != null)
            {
                beltProgress.Data = null;
                lastProgressGeometryDistance = -1;
            }
        }

        private void DrawIdleSlots(int fromSlot)
        {
            for (var slot = fromSlot; slot < ConveyorPath.Capacity; slot++)
            {
                var point = path.SlotPoint(slot);
                var decor = new Canvas { Width = 56, Height = 26, Opacity = 0.42, IsHitTestVisible = false };
                Canvas.SetLeft(decor, point.X - 28);
                Canvas.SetTop(decor, point.Y - 36);
                var variant = slot % 4;
                if (variant == 0)
                {
                    var crate = new Border
                    {
                        Width = 14, Height = 10, CornerRadius = new CornerRadius(2),
                        BorderBrush = stageGroup, BorderThickness = new Thickness(1.1), Background = controlFill
                    };
                    Canvas.SetLeft(crate, 21);
                    Canvas.SetTop(crate, 8);
                    decor.Children.Add(crate);
                    decor.Children.Add(LineShape(27, 8, 27, 18, stageGroup));
                }
                else if (variant == 1)
                {
                    var gear = BuildGear(stageGroup);
                    var spin = new RotateTransform(0);
                    gear.RenderTransformOrigin = new Point(0.5, 0.5);
                    gear.RenderTransform = spin;
                    idleSpins.Add(spin);
                    Canvas.SetLeft(gear, 22);
                    Canvas.SetTop(gear, 5);
                    decor.Children.Add(gear);
                }
                else if (variant == 2)
                {
                    var robot = BuildMachineIcon(new ConveyorStage { Name = "robot" }, stageGroup);
                    Canvas.SetLeft(robot, 21);
                    Canvas.SetTop(robot, 8);
                    decor.Children.Add(robot);
                }
                else
                {
                    var a = new Border { Width = 11, Height = 6, CornerRadius = new CornerRadius(1.5), BorderBrush = stageGroup, BorderThickness = new Thickness(1.1) };
                    Canvas.SetLeft(a, 18); Canvas.SetTop(a, 12);
                    var b = new Border { Width = 11, Height = 6, CornerRadius = new CornerRadius(1.5), BorderBrush = stageGroup, BorderThickness = new Thickness(1.1) };
                    Canvas.SetLeft(b, 27); Canvas.SetTop(b, 7);
                    decor.Children.Add(a); decor.Children.Add(b);
                }
                canvas.Children.Add(decor);
            }
        }

        private void DrawFactoryDecor()
        {
            // Input feeder near the start of the first lane.
            var feeder = new Canvas { Width = 28, Height = 18 };
            var hopper = new Path
            {
                Data = Geometry.Parse("M2,1 L24,1 L19,10 L7,10 Z"), Fill = subtleHover,
                Stroke = muted, StrokeThickness = 1.2, StrokeLineJoin = PenLineJoin.Round
            };
            feeder.Children.Add(hopper);
            var feedBox = new Border { Width = 9, Height = 6, CornerRadius = new CornerRadius(1.5), Background = stageOk, BorderBrush = ink, BorderThickness = new Thickness(0.8) };
            Canvas.SetLeft(feedBox, 9);
            Canvas.SetTop(feedBox, 3);
            feeder.Children.Add(feedBox);
            var feedArrow = new Path
            {
                Data = Geometry.Parse("M0,4 L6,4 M3.5,1.5 L6,4 L3.5,6.5"), Stroke = muted,
                StrokeThickness = 1.2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            };
            Canvas.SetLeft(feedArrow, 21);
            Canvas.SetTop(feedArrow, 10);
            feeder.Children.Add(feedArrow);
            Canvas.SetLeft(feeder, Math.Max(6, path.Left - 38));
            Canvas.SetTop(feeder, path.LaneY(0) - 22);
            canvas.Children.Add(feeder);

            // Output bin at the end of the last lane.
            var output = new Canvas { Width = 28, Height = 18 };
            var tray = new Path
            {
                Data = Geometry.Parse("M3,6 L25,6 L22,16 L6,16 Z"), Fill = subtleHover,
                Stroke = muted, StrokeThickness = 1.2, StrokeLineJoin = PenLineJoin.Round
            };
            output.Children.Add(tray);
            var line1 = new Line { X1 = 8, Y1 = 10, X2 = 20, Y2 = 10, Stroke = muted, StrokeThickness = 1.1, Opacity = 0.75 };
            var line2 = new Line { X1 = 9, Y1 = 13, X2 = 19, Y2 = 13, Stroke = muted, StrokeThickness = 1.1, Opacity = 0.55 };
            output.Children.Add(line1);
            output.Children.Add(line2);
            var done = new Ellipse { Width = 8, Height = 8, Fill = card, Stroke = statusOk, StrokeThickness = 1.2 };
            Canvas.SetLeft(done, 17);
            Canvas.SetTop(done, 0);
            output.Children.Add(done);
            var tick = new TextBlock { Text = "✓", FontSize = 6.5, FontWeight = FontWeights.Bold, Foreground = statusOk };
            Canvas.SetLeft(tick, 18.5);
            Canvas.SetTop(tick, -0.5);
            output.Children.Add(tick);
            Canvas.SetLeft(output, Math.Min(path.Width - 34, path.Right + 10));
            Canvas.SetTop(output, path.HorizontalEndY - 9);
            canvas.Children.Add(output);
        }

        private StationVisual BuildStation(ConveyorStage stage, int slot, ConveyorPoint point, bool isCurrent)
        {
            var state = stage.State ?? "";
            var completed = state == "已完成";
            var failed = state == "失败" || state == "已取消";
            var color = StatePaint(state);
            if (isCurrent && state == "执行中") color = iconAccent;
            var root = new Canvas { Width = 58, Height = 34 };
            // Place station body cleanly above the belt (belt top is point.Y - 6; box bottom is point.Y - 10).
            Canvas.SetLeft(root, point.X - 29);
            Canvas.SetTop(root, point.Y - 38);

            var stem = new Border { Width = 2, Height = 5, Background = color, Opacity = 0.55, IsHitTestVisible = false };
            Canvas.SetLeft(stem, 28);
            Canvas.SetTop(stem, 28);
            root.Children.Add(stem);

            var halo = new Ellipse
            {
                Width = 54, Height = 32, Fill = color, Opacity = isCurrent ? 0.16 : 0,
                Visibility = isCurrent ? Visibility.Visible : Visibility.Collapsed, IsHitTestVisible = false
            };
            Canvas.SetLeft(halo, 2);
            Canvas.SetTop(halo, 0);
            root.Children.Add(halo);

            var body = new Border
            {
                Width = 46, Height = 22, CornerRadius = new CornerRadius(6),
                Background = isCurrent ? controlFillHover : controlFill,
                BorderBrush = color, BorderThickness = new Thickness(isCurrent ? 2 : 1.2)
            };
            if (completed) body.Opacity = 0.92;
            else if (state == "待执行") body.Opacity = 0.80;
            Canvas.SetLeft(body, 6);
            Canvas.SetTop(body, 6);
            root.Children.Add(body);

            var iconColor = isCurrent ? iconAccent : (completed ? statusOk : (failed ? validation : muted));
            var icon = BuildMachineIcon(stage, iconColor);
            Canvas.SetLeft(icon, 12);
            Canvas.SetTop(icon, 11);
            root.Children.Add(icon);

            var meterHost = new Grid { Width = 24, Height = 3, Background = line, ClipToBounds = true, Visibility = Visibility.Collapsed };
            var meterFill = new Border { Background = isCurrent ? iconAccent : color, HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
            meterHost.Children.Add(meterFill);
            Canvas.SetLeft(meterHost, 20);
            Canvas.SetTop(meterHost, 22);
            root.Children.Add(meterHost);

            var light = new Ellipse { Width = 5, Height = 5, Fill = color };
            Canvas.SetLeft(light, 42);
            Canvas.SetTop(light, 9);
            root.Children.Add(light);

            RotateTransform spin = null;
            if (completed)
            {
                var badge = new Border
                {
                    Width = 15, Height = 15, CornerRadius = new CornerRadius(8),
                    Background = card, BorderBrush = statusOk, BorderThickness = new Thickness(1.3)
                };
                badge.Child = new TextBlock
                {
                    Text = "✓", FontSize = 9, FontWeight = FontWeights.Bold, Foreground = statusOk,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                };
                Canvas.SetLeft(badge, 40);
                Canvas.SetTop(badge, 0);
                root.Children.Add(badge);
            }
            else if (isCurrent && !failed)
            {
                spin = new RotateTransform(0);
                var gear = BuildGear(iconAccent);
                gear.RenderTransformOrigin = new Point(0.5, 0.5);
                gear.RenderTransform = spin;
                Canvas.SetLeft(gear, 39);
                Canvas.SetTop(gear, 1);
                root.Children.Add(gear);
            }
            else if (!isCurrent)
            {
                var idle = new Ellipse { Width = 7, Height = 7, Stroke = stageGroup, StrokeThickness = 1.2, Fill = card };
                Canvas.SetLeft(idle, 43);
                Canvas.SetTop(idle, 3);
                root.Children.Add(idle);
            }

            var pitch = path.LaneLength / ConveyorPath.Columns;
            var labelWidth = Math.Max(72, pitch - 10);
            var label = new TextBlock
            {
                Text = stage.Name ?? "", Width = labelWidth, FontSize = 11,
                Foreground = isCurrent ? ink : muted,
                FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal,
                TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
            };
            label.ToolTip = (stage.Name ?? "") + " · " + UiText.T(state);
            AutomationProperties.SetAutomationId(label, isCurrent ? "CurrentStation" : "Station" + slot);
            Canvas.SetLeft(label, point.X - label.Width / 2);
            // Place label cleanly below belt (belt bottom is point.Y + 6; label starts at point.Y + 10).
            Canvas.SetTop(label, point.Y + 10);
            return new StationVisual
            {
                Stage = stage, Root = root, Label = label, Halo = halo, Light = light,
                MeterHost = meterHost, MeterFill = meterFill, Spin = spin, MeterWidth = 24,
                Slot = slot, X = point.X, Y = point.Y
            };
        }

        private Canvas BuildMachineIcon(ConveyorStage stage, Brush color)
        {
            var icon = new Canvas { Width = 14, Height = 12 };
            var text = ((stage.StepId ?? "") + " " + (stage.Name ?? "")).ToLowerInvariant();
            if (text.Contains("密码") || text.Contains("password") || text.Contains("解锁") || text.Contains("vault"))
            {
                icon.Children.Add(new Ellipse { Width = 5.5, Height = 5.5, Stroke = color, StrokeThickness = 1.3, Margin = new Thickness(0, 0, 0, 0) });
                Canvas.SetLeft(icon.Children[0], 0.5);
                Canvas.SetTop(icon.Children[0], 2.5);
                icon.Children.Add(LineShape(5.5, 5.2, 12, 5.2, color));
                icon.Children.Add(LineShape(10, 5.2, 10, 8, color));
                icon.Children.Add(LineShape(12, 5.2, 12, 7.4, color));
            }
            else if (text.Contains("7-zip") || text.Contains("extract") || text.Contains("正在解压") ||
                     (text.Contains("解压") && !text.Contains("预检") && !text.Contains("规则") && !text.Contains("引擎")))
            {
                var box = new Border { Width = 11, Height = 8, CornerRadius = new CornerRadius(1.5), BorderBrush = color, BorderThickness = new Thickness(1.2) };
                Canvas.SetLeft(box, 1.5);
                Canvas.SetTop(box, 3);
                icon.Children.Add(box);
                icon.Children.Add(PathShape("M6.8,4.5 L6.8,8 M5.2,6.4 L6.8,8 L8.4,6.4", color));
            }
            else if (text.Contains("列目录") || text.Contains("扫描") || text.Contains("检测") || text.Contains("预检") ||
                     text.Contains("list") || text.Contains("scan") || text.Contains("preflight") || text.Contains("slice"))
            {
                var lens = new Ellipse { Width = 7, Height = 7, Stroke = color, StrokeThickness = 1.3 };
                Canvas.SetLeft(lens, 1);
                Canvas.SetTop(lens, 1);
                icon.Children.Add(lens);
                icon.Children.Add(LineShape(7, 7, 11.8, 11.2, color));
            }
            else if (text.Contains("布局") || text.Contains("layout") || text.Contains("排序"))
            {
                var a = new Border { Width = 4, Height = 3.5, BorderBrush = color, BorderThickness = new Thickness(1.1) };
                var b = new Border { Width = 4, Height = 3.5, BorderBrush = color, BorderThickness = new Thickness(1.1) };
                var c = new Border { Width = 4, Height = 3.5, BorderBrush = color, BorderThickness = new Thickness(1.1) };
                var d = new Border { Width = 4, Height = 3.5, BorderBrush = color, BorderThickness = new Thickness(1.1) };
                Canvas.SetLeft(a, 1); Canvas.SetTop(a, 1);
                Canvas.SetLeft(b, 8); Canvas.SetTop(b, 1);
                Canvas.SetLeft(c, 1); Canvas.SetTop(c, 7);
                Canvas.SetLeft(d, 8); Canvas.SetTop(d, 7);
                icon.Children.Add(a); icon.Children.Add(b); icon.Children.Add(c); icon.Children.Add(d);
            }
            else if (text.Contains("复制") || text.Contains("copy") || text.Contains("输出"))
            {
                var back = new Border { Width = 8, Height = 6, CornerRadius = new CornerRadius(1), BorderBrush = color, BorderThickness = new Thickness(1.1), Opacity = 0.55 };
                Canvas.SetLeft(back, 4); Canvas.SetTop(back, 1);
                var front = new Border { Width = 8, Height = 6, CornerRadius = new CornerRadius(1), BorderBrush = color, BorderThickness = new Thickness(1.1) };
                Canvas.SetLeft(front, 1); Canvas.SetTop(front, 5);
                icon.Children.Add(back); icon.Children.Add(front);
            }
            else if (text.Contains("改名") || text.Contains("重命名") || text.Contains("rename"))
            {
                icon.Children.Add(PathShape("M1,3 L7,3 L12.5,6 L7,9 L1,9 Z", color));
                var dot = new Ellipse { Width = 2, Height = 2, Fill = color };
                Canvas.SetLeft(dot, 3);
                Canvas.SetTop(dot, 5);
                icon.Children.Add(dot);
            }
            else if (text.Contains("嵌套") || text.Contains("nested") || text.Contains("回溯") || text.Contains("压入"))
            {
                var back = new Border { Width = 9, Height = 5.5, CornerRadius = new CornerRadius(1), BorderBrush = color, BorderThickness = new Thickness(1.1), Opacity = 0.55 };
                Canvas.SetLeft(back, 3); Canvas.SetTop(back, 1);
                var front = new Border { Width = 9, Height = 5.5, CornerRadius = new CornerRadius(1), BorderBrush = color, BorderThickness = new Thickness(1.1) };
                Canvas.SetLeft(front, 1); Canvas.SetTop(front, 5.5);
                icon.Children.Add(back); icon.Children.Add(front);
            }
            else if (text.Contains("乱码") || text.Contains("回退") || text.Contains("fallback") || text.Contains("引擎") || text.Contains("engine"))
            {
                icon.Children.Add(PathShape("M6.5,0.8 L7.6,2.8 L9.8,2.3 L9.7,4.6 L11.5,5.8 L9.7,7 L9.8,9.3 L7.6,8.8 L6.5,10.8 L5.4,8.8 L3.2,9.3 L3.3,7 L1.5,5.8 L3.3,4.6 L3.2,2.3 L5.4,2.8 Z", color));
                var wheel = new Ellipse { Width = 3, Height = 3, Stroke = color, StrokeThickness = 1 };
                Canvas.SetLeft(wheel, 5);
                Canvas.SetTop(wheel, 4.3);
                icon.Children.Add(wheel);
            }
            else
            {
                var head = new Border { Width = 9, Height = 7, CornerRadius = new CornerRadius(3), BorderBrush = color, BorderThickness = new Thickness(1.2) };
                Canvas.SetLeft(head, 2.5);
                Canvas.SetTop(head, 3);
                icon.Children.Add(head);
                var eye1 = new Ellipse { Width = 1.6, Height = 1.6, Fill = color };
                var eye2 = new Ellipse { Width = 1.6, Height = 1.6, Fill = color };
                Canvas.SetLeft(eye1, 4.6); Canvas.SetTop(eye1, 5.6);
                Canvas.SetLeft(eye2, 8); Canvas.SetTop(eye2, 5.6);
                icon.Children.Add(eye1); icon.Children.Add(eye2);
                icon.Children.Add(LineShape(7, 3, 7, 1.2, color));
                var antenna = new Ellipse { Width = 2, Height = 2, Fill = color };
                Canvas.SetLeft(antenna, 6);
                Canvas.SetTop(antenna, 0);
                icon.Children.Add(antenna);
            }
            return icon;
        }

        private static Line LineShape(double x1, double y1, double x2, double y2, Brush stroke)
        {
            return new Line
            {
                X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = stroke, StrokeThickness = 1.3,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            };
        }

        private static Path PathShape(string data, Brush stroke)
        {
            return new Path
            {
                Data = Geometry.Parse(data), Stroke = stroke, StrokeThickness = 1.25,
                StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            };
        }

        private Path BuildGear(Brush stroke)
        {
            return new Path
            {
                Width = 12, Height = 12,
                Data = Geometry.Parse("M6,0.8 L7.3,2.6 L9.4,2.2 L9.3,4.4 L11.2,5.6 L9.7,7 L10.1,9.2 L8,8.8 L6.7,10.7 L5.3,8.8 L3.2,9.2 L3.6,7 L2.1,5.6 L4,4.4 L3.9,2.2 L6,2.6 Z"),
                Stroke = stroke, StrokeThickness = 1.2, StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                Fill = card
            };
        }

        internal void Update(double elapsed, double fraction, bool working)
        {
            lastFrameTime = elapsed;
            if (beltTread != null)
                beltTread.StrokeDashOffset = -((elapsed * 24.0) % 16.0);
            for (var i = 0; i < idleSpins.Count; i++)
                idleSpins[i].Angle = (elapsed * 36.0 + i * 47.0) % 360.0;
            if (currentStation != null)
            {
                if (currentStation.Halo != null)
                    currentStation.Halo.Opacity = working ? 0.14 + 0.12 * (0.5 + 0.5 * Math.Sin(elapsed * 4.4)) : 0.12;
                if (currentStation.Light != null)
                    currentStation.Light.Opacity = working ? 0.4 + 0.6 * (0.5 + 0.5 * Math.Sin(elapsed * 5.6)) : 1.0;
                if (currentStation.Spin != null)
                    currentStation.Spin.Angle = working ? (elapsed * 140.0) % 360.0 : 0;
                if (currentStation.MeterHost != null)
                {
                    var show = fraction >= 0 && fraction <= 1.0001;
                    currentStation.MeterHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                    if (show)
                    {
                        var width = currentStation.MeterWidth * Math.Max(0, Math.Min(1, fraction));
                        if (Math.Abs(currentStation.MeterFill.Width - width) > 0.05) currentStation.MeterFill.Width = width;
                    }
                }
            }
            UpdateProduct(elapsed);
        }

        private void UpdateProduct(double time)
        {
            if (product == null || currentSlotIndex < 0 || double.IsNaN(moveTo))
            {
                if (product != null) product.Visibility = Visibility.Hidden;
                if (productAnchor != null) productAnchor.Visibility = Visibility.Hidden;
                if (beltProgress != null) beltProgress.Data = null;
                lastProgressGeometryDistance = -1;
                return;
            }
            if (moving)
            {
                var t = moveDuration <= 0 ? 1 : (time - moveStart) / moveDuration;
                if (t >= 1)
                {
                    t = 1;
                    moving = false;
                    productDistance = moveTo;
                }
                else
                {
                    if (t < 0) t = 0;
                    var eased = t * t * (3 - 2 * t);
                    productDistance = moveFrom + (moveTo - moveFrom) * eased;
                }
            }
            else productDistance = moveTo;
            double bobX = 0, bobY = 0;
            if (!finished && currentSlotIndex >= 0)
            {
                if (moving) bobY = Math.Sin(time * 9.0) * 0.7;
                else
                {
                    bobX = Math.Sin(time * 5.2) * 2.1;
                    bobY = Math.Cos(time * 3.4) * 2.5;
                }
            }
            var point = path.PointAt(productDistance);
            Canvas.SetLeft(product, point.X - 13 + bobX);
            Canvas.SetTop(product, point.Y - 9 + bobY);
            if (productAnchor != null)
            {
                Canvas.SetLeft(productAnchor, point.X - 13 + bobX);
                Canvas.SetTop(productAnchor, point.Y - 9 + bobY);
            }
            if (product.Visibility != Visibility.Visible) product.Visibility = Visibility.Visible;
            if (productAnchor != null && productAnchor.Visibility != Visibility.Visible) productAnchor.Visibility = Visibility.Visible;
            if (beltProgress != null && Math.Abs(productDistance - lastProgressGeometryDistance) > 0.75)
            {
                beltProgress.Data = path.BuildGeometry(0, productDistance);
                lastProgressGeometryDistance = productDistance;
            }
        }

        internal void Complete(bool ok)
        {
            finished = true;
            currentSucceeded = ok;
            moving = false;
            if (currentStation != null)
            {
                if (currentStation.Halo != null) currentStation.Halo.Opacity = 0.1;
                if (currentStation.Light != null) currentStation.Light.Opacity = 1;
                if (currentStation.Spin != null) currentStation.Spin.Angle = 0;
                if (currentStation.MeterHost != null)
                {
                    currentStation.MeterHost.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
                    if (ok)
                    {
                        currentStation.MeterFill.Background = statusOk;
                        currentStation.MeterFill.Width = currentStation.MeterWidth;
                    }
                }
            }
            if (currentSlotIndex >= 0 && !double.IsNaN(moveTo))
            {
                productDistance = moveTo;
                UpdateProduct(lastFrameTime);
            }
            if (ok && beltProgress != null && path != null)
            {
                beltProgress.Data = path.BuildGeometry();
                lastProgressGeometryDistance = path.TotalLength;
            }
        }
    }
}
