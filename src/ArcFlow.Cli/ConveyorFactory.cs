using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ArcFlow.Cli
{
    internal sealed class ConveyorStage
    {
        internal string Name = "", State = "", StepId = "";
        internal bool Current;
        internal ConveyorSlot Slot;
    }

    // Retain the rails, cargo and machines across updates. Only the visible
    // neighborhood is materialized. Camera and cargo sample the same route.
    internal sealed class ConveyorFactory
    {
        private sealed class Machine
        {
            internal ConveyorStage Stage;
            internal bool Finished;
            internal Canvas Face;
            internal TextBlock Label;
            internal RotateTransform Wheel;
            internal Border Meter;
        }

        private readonly Canvas scene, world = new Canvas();
        private readonly TranslateTransform camera = new TranslateTransform();
        private readonly TranslateTransform cargo = new TranslateTransform();
        private readonly Brush ink, muted, line, card, accent, ok, error, track, metal;
        private readonly bool compact;
        private readonly Dictionary<int, Machine> machines = new Dictionary<int, Machine>();
        private readonly Dictionary<int, ConveyorSlot> rows = new Dictionary<int, ConveyorSlot>();
        private readonly List<Path> treads = new List<Path>();
        private readonly Canvas rails = new Canvas();
        private readonly Canvas input, output;
        private readonly Canvas parcel;
        private readonly HashSet<int> visible = new HashSet<int>();
        private readonly List<int> expired = new List<int>();
        private readonly TranslateTransform chain = new TranslateTransform();
        private ConveyorPath path;
        private IList<ConveyorStage> stages;
        private int current, browse;
        private double distance, lastTime, phase, focus;
        private string railKey;
        private bool finished, deliver;

        internal bool Settled { get; private set; }
        internal double Distance { get { return distance; } }
        internal double CameraY { get { return camera.Y; } }
        internal double TreadOffset { get { return phase; } }

        internal ConveyorFactory(Canvas canvas, Func<string, Brush> paint, bool compact = false)
        {
            this.compact = compact;
            scene = canvas;
            scene.ClipToBounds = true;
            scene.Children.Add(world);
            world.RenderTransform = camera;
            ink = paint("Ink");
            muted = paint("Muted");
            line = paint("Line");
            card = paint("DialogSurface");
            accent = paint("IconAccent");
            ok = paint("StatusOk");
            error = paint("Validation");
            track = paint("StageTrack");
            metal = paint("StageGroup");
            world.Children.Add(rails);
            input = Port(false);
            output = Port(true);
            world.Children.Add(input);
            world.Children.Add(output);
            parcel = Package();
            parcel.RenderTransform = cargo;
            Canvas.SetZIndex(parcel, 20);
            world.Children.Add(parcel);
            var pin = new Ellipse { Width = 4, Height = 4, Fill = muted, RenderTransform = chain };
            world.Children.Add(pin);
        }

        private static void Place(Canvas host, UIElement item, double x, double y)
        {
            Canvas.SetLeft(item, x);
            Canvas.SetTop(item, y);
            host.Children.Add(item);
        }

        private static TextBlock Anchor(string id, double width, double height)
        {
            var text = new TextBlock { Text = " ", Width = width, Height = height, IsHitTestVisible = false };
            AutomationProperties.SetAutomationId(text, id);
            AutomationProperties.SetName(text, id);
            return text;
        }

        private static Brush ColorBrush(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        private static Path Plate(string geometry, Brush fill, Brush stroke)
        {
            var shape = PathShape(geometry, stroke);
            shape.Fill = fill;
            return shape;
        }

        private Canvas Package()
        {
            var c = new Canvas { Width = 26, Height = 24, IsHitTestVisible = false };
            var edge = ColorBrush("#724623");
            c.Children.Add(Plate("M1,5 L16,5 25,1 25,18 16,23 1,23 Z", ColorBrush("#D88B42"), edge));
            c.Children.Add(Plate("M1,5 L16,5 16,23 1,23 Z", ColorBrush("#F6BD70"), edge));
            c.Children.Add(Plate("M1,5 L10,1 25,1 16,5 Z", ColorBrush("#FFE2A1"), edge));
            c.Children.Add(Plate("M6,5 L15,1 20,1 11,5 11,11 8.5,10 6,11 Z", ColorBrush("#FFF2CB"), null));
            c.Children.Add(Plate("M3,15 H11 V20 H3 Z", Brushes.White, null));
            c.Children.Add(PathShape("M5,16 V19 M7,16 V18 M9,16 V19 M19,10 L22,8 M19,13 L22,11", edge));
            c.Children.Add(Anchor("ConveyorProduct", 26, 24));
            return c;
        }

        private Canvas Port(bool exit)
        {
            var c = new Canvas { Width = 42, Height = 42 };
            var flange = new Border { Width = 13, Height = 13, CornerRadius = new CornerRadius(2),
                BorderThickness = new Thickness(1), BorderBrush = muted, Background = metal };
            Place(c, flange, exit ? -1 : 33, 23.5);
            Place(c, new Ellipse { Width = 6, Height = 6, Stroke = muted, Fill = card }, exit ? 2 : 37, 27);
            if (exit)
            {
                c.Children.Add(Plate("M2,27 H12 L17,32 H32 L36,21 H41 L36,39 H10 Z", track, muted));
                c.Children.Add(Plate("M6,29 L11,35 H35 L34,38 H11 Z", metal, null));
                c.Children.Add(PathShape("M14,16 H28 M23,11 L28,16 23,21", accent));
                c.Children.Add(LineShape(18, 35, 28, 35, muted));
            }
            else
            {
                c.Children.Add(Plate("M3,5 H35 L28,20 V28 H34 V33 H21 L14,24 Z", track, muted));
                c.Children.Add(Plate("M2,3 H36 V8 H2 Z M15,22 H28 V26 H17 Z", metal, muted));
                c.Children.Add(PathShape("M19,11 V18 M15,15 L19,19 23,15 M31,18 H40 M37,15 L40,18 37,21", accent));
                c.Children.Add(PathShape("M8,16 V39 H34 M10,33 H17 M11,30 V38", muted));
            }
            c.Children.Add(Anchor(exit ? "ConveyorOutlet" : "ConveyorInlet", 42, 42));
            return c;
        }

        private Machine BuildStation(ConveyorStage stage, int id)
        {
            bool active = stage.Current && !finished;
            bool done = stage.State == "已完成" || stage.State == "等待回溯";
            bool failed = stage.State == "失败" || stage.State == "已取消";
            var color = failed ? error : active ? accent : done ? ok : muted;
            var item = new Machine { Stage = stage, Finished = finished };
            var root = item.Face = new Canvas { Width = 66, Height = 78 };
            var face = new Border { Width = 66, Height = 26, Background = active ? accent : track,
                BorderBrush = active || done || failed ? color : line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5) };
            Place(root, face, 0, 0);
            var front = active ? card : color;
            var icon = BuildMachineIcon(stage, front);
            icon.RenderTransform = new ScaleTransform(1.15, 1.15);
            Place(root, icon, 8, 6);
            Place(root, Anchor("MachineIcon" + id, 17, 15), 8, 6);
            if (active)
            {
                var gear = BuildGear(front);
                gear.Fill = null;
                gear.RenderTransformOrigin = new Point(0.5, 0.5);
                gear.RenderTransform = item.Wheel = new RotateTransform();
                Place(root, gear, 47, 7);
                Place(root, new Border { Width = 15, Height = 3, CornerRadius = new CornerRadius(1.5),
                    Background = front, Opacity = 0.3 }, 28, 12);
                item.Meter = new Border { Height = 3, Background = front, CornerRadius = new CornerRadius(1.5) };
                Place(root, item.Meter, 28, 12);
            }
            else
            {
                for (int i = 0; i < 3; i++)
                    Place(root, new Border { Width = 2, Height = 7, Background = color, Opacity = 0.45 }, 29 + i * 4, 10);
                if (done || failed)
                {
                    Place(root, new Ellipse { Width = 14, Height = 14, Fill = color }, 46, 6);
                    Place(root, PathShape(failed ? "M4,4 L10,10 M4,10 L10,4" : "M3,7 L6,10 11,4.5", card), 46, 6);
                    Place(root, Anchor("StationBadge" + id, 14, 14), 46, 6);
                }
                else
                    Place(root, new Ellipse { Width = 6, Height = 6, Fill = metal }, 50, 10);
            }
            foreach (int x in new[] { 5, 57 })
                Place(root, new Border { Width = 4, Height = 16, Background = active ? accent : metal }, x, 26);
            var label = item.Label = new TextBlock { Text = stage.Name, ToolTip = stage.Name, Foreground = active ? accent : done ? ink : muted,
                FontSize = 11.5, FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Width = path.Pitch - 5, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = compact ? TextWrapping.NoWrap : TextWrapping.Wrap, MaxHeight = 32 };
            AutomationProperties.SetName(label, stage.Name);
            AutomationProperties.SetAutomationId(label, stage.Current ? "CurrentStation" : "Station" + id);
            Place(root, label, 33 - label.Width / 2, 58);
            return item;
        }

        // Each lane and bend is retained until the visible set changes. Moving
        // dash offset animates the chain plates without rebuilding geometry.
        private void Rail(int level, bool bend, bool up, bool nested)
        {
            var y = ConveyorPath.TopY + level * ConveyorPath.RowGap;
            bool right = (level & 1) == 0;
            var end = right ? path.Right : path.Left;
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(bend ? end : path.Width - end, y), false, false);
                if (!bend) c.LineTo(new Point(end, y), true, false);
                else c.ArcTo(new Point(end, y + (up ? -1 : 1) * ConveyorPath.RowGap),
                    new Size(ConveyorPath.Radius, ConveyorPath.Radius), 0, false,
                    right != up ? SweepDirection.Clockwise : SweepDirection.Counterclockwise, true, false);
            }
            g.Freeze();
            var edge = nested ? accent : muted;
            rails.Children.Add(new Path { Data = g, Stroke = edge, StrokeThickness = 14, Opacity = 0.85 });
            rails.Children.Add(new Path { Data = g, Stroke = track, StrokeThickness = 11 });
            var tread = new Path { Data = g, Stroke = nested ? accent : metal, StrokeThickness = 8,
                StrokeDashArray = new DoubleCollection { 1.25, 0.5 }, Opacity = nested ? 0.72 : 1 };
            rails.Children.Add(tread);
            treads.Add(tread);
            if (bend) return;
            // Registration marks and axle pins on the straight runs.
            for (int i = 0; i < ConveyorPath.Columns - 1; i++)
            {
                double x = path.Left + (i + 1) * path.Pitch;
                Place(rails, PathShape(right ? "M0,0 L3,3 0,6" : "M3,0 L0,3 3,6", edge), x - 1.5, y - 3);
            }
        }

        internal void Set(IList<ConveyorStage> list, int index, int offset, bool done, bool success)
        {
            stages = list;
            current = index;
            browse = offset;
            finished = done;
            deliver = done && success;
            Settled = false;
            rows.Clear();
            foreach (var s in stages)
            {
                var slot = s.Slot;
                rows[slot.Row] = slot;
                if (slot.Nested && !slot.Lower)
                {
                    slot.Row++;
                    slot.Level++;
                    slot.Lower = true;
                    rows[slot.Row] = slot;
                }
            }
        }

        private ConveyorSlot Row(int row)
        {
            ConveyorSlot slot;
            if (rows.TryGetValue(row, out slot)) return slot;
            return new ConveyorSlot { Level = row, Row = row };
        }

        private ConveyorPoint Sample(double d)
        {
            int row = (int)Math.Floor(d / path.Stride);
            var slot = Row(row);
            ConveyorSlot next;
            bool up = slot.Lower && rows.TryGetValue(row + 1, out next) && next.Level < slot.Level;
            return path.PointAt(d, slot.Level, up);
        }

        private void LayoutRails(int row, int endRow)
        {
            var first = Math.Max(0, row - 3);
            var last = Math.Min(endRow, row + 3);
            var key = first + "/" + last + "/" + endRow + "/" + Row(row).Level + "/" + Row(last).Nested;
            if (key == railKey) return;
            railKey = key;
            rails.Children.Clear();
            treads.Clear();
            var levels = new HashSet<int>();
            for (int i = first; i <= last; i++)
            {
                var slot = Row(i);
                if (!levels.Add(slot.Level)) continue;
                Rail(slot.Level, false, false, slot.Nested);
                if (slot.Lower) Rail(slot.Level, true, true, true);
                if (slot.Level < Row(endRow).Level && (!slot.Lower || rows.Values.Any(r => r.Level == slot.Level + 1)))
                    Rail(slot.Level, true, false, slot.Nested && !slot.Lower);
            }
            input.Visibility = first == 0 ? Visibility.Visible : Visibility.Hidden;
            Canvas.SetLeft(input, path.Left - 45);
            Canvas.SetTop(input, ConveyorPath.TopY - 30);
            var tail = Row(endRow);
            output.Visibility = last == endRow && !tail.Nested ? Visibility.Visible : Visibility.Hidden;
            bool left = (tail.Level & 1) == 1;
            output.RenderTransform = new ScaleTransform(left ? -1 : 1, 1, 21, 21);
            Canvas.SetLeft(output, left ? path.Left - 43 : path.Right + 1);
            Canvas.SetTop(output, ConveyorPath.TopY + tail.Level * ConveyorPath.RowGap - 30);
        }

        private void LayoutStations(double center, double fraction)
        {
            visible.Clear();
            int nearest = current + browse;
            while (nearest > 0 && path.Distance(stages[nearest].Slot) > center) nearest--;
            while (nearest + 1 < stages.Count && path.Distance(stages[nearest].Slot)
                + path.Distance(stages[nearest + 1].Slot) < 2 * center) nearest++;
            for (int i = Math.Max(0, nearest - 5); i <= Math.Min(stages.Count - 1, nearest + 5); i++)
            {
                var stage = stages[i];
                var slot = stage.Slot;
                var d = path.Distance(slot);
                var point = Sample(d);
                var y = point.Y + camera.Y;
                if (y < -28 || y > scene.Height + 52) continue;
                double gap = Math.Abs(center - d);
                // The same physical socket can be reused on a later lap.
                // Retire its previous occupant before revealing the next.
                double alpha = 1;
                if (slot.Nested)
                {
                    var other = d < center ? i + 2 * ConveyorPath.Columns : i - 2 * ConveyorPath.Columns;
                    if (other >= 0 && other < stages.Count && stages[other].Slot.Level == slot.Level)
                        alpha = Math.Min(1, (path.Stride - gap) / 60);
                }
                if (alpha <= 0) continue;
                int id = slot.Row * ConveyorPath.Columns + slot.Column;
                visible.Add(id);
                Machine machine;
                if (!machines.TryGetValue(id, out machine) || machine.Finished != finished ||
                    machine.Stage.Name != stage.Name || machine.Stage.State != stage.State || machine.Stage.Current != stage.Current)
                {
                    if (machine != null) world.Children.Remove(machine.Face);
                    machines[id] = machine = BuildStation(stage, id);
                    Place(world, machine.Face, point.X - 33, point.Y - 47);
                }
                // A paused camera can stop half way between rows. Fade the
                // outgoing caption before the viewport can cut through a line.
                var caption = machine.Label;
                double room = scene.Height - y - 11 - caption.ActualHeight;
                caption.Opacity = Math.Min(1, Math.Max(0, room / 5));
                machine.Face.Opacity = alpha * Math.Min(1, Math.Max(0, (y - 6) / 38));
                if (machine.Wheel != null)
                {
                    machine.Wheel.Angle = phase * 3.6;
                    machine.Meter.Width = fraction < 0 ? 9 + 5 * Math.Sin(phase * 0.08) : 15 * Math.Min(1, fraction);
                }
            }
            expired.Clear();
            foreach (var id in machines.Keys) if (!visible.Contains(id)) expired.Add(id);
            foreach (var id in expired)
            {
                world.Children.Remove(machines[id].Face);
                machines.Remove(id);
            }
        }

        private double CameraTarget(int row, int endRow)
        {
            if (compact) return 0;
            if (endRow == 0) return -ConveyorPath.RowGap / 2;
            var lane = Row(row);
            int top = Math.Min(Row(endRow).Level - 1, lane.Level - (lane.Lower ? 1 : 0));
            return Math.Max(0, top) * ConveyorPath.RowGap;
        }

        internal double ProductY { get { return camera.Y + cargo.Y; } }
        internal double ProductX { get { return cargo.X; } }

        internal void Update(double time, double fraction, bool paused)
        {
            var dt = Math.Min(0.05, Math.Max(0, time - lastTime));
            lastTime = time;
            if (stages == null || scene.ActualWidth < 1 || paused) return;
            if (path == null || Math.Abs(path.Width - scene.ActualWidth) > 0.5)
            {
                var old = path;
                path = new ConveyorPath(scene.ActualWidth, compact);
                if (old != null)
                {
                    distance = distance / old.Stride * path.Stride;
                    focus = focus / old.Stride * path.Stride;
                }
                foreach (var m in machines.Values) world.Children.Remove(m.Face);
                machines.Clear();
                railKey = null;
            }
            phase += dt * 54;
            var target = stages[current].Slot;
            var tail = stages[stages.Count - 1].Slot;
            int endRow = tail.Row + (tail.Nested && !tail.Lower ? 1 : 0);
            var goal = path.Distance(target);
            if (deliver) goal = endRow * path.Stride + path.LaneLength;
            else if (!finished && fraction >= 0) goal += 36 * (Math.Min(1, fraction) - 0.5);
            distance = ConveyorPath.Follow(distance, goal, dt);
            var pos = Sample(distance);
            var look = browse == 0 ? distance : path.Distance(stages[current + browse].Slot);
            focus = Math.Abs(focus - look) <= 36 ? look : ConveyorPath.Follow(focus, look, dt);
            int row = (int)(focus / path.Stride);
            var offset = CameraTarget(row, endRow);
            if (row < endRow)
            {
                // Start panning before the turn so even a rapid burst of
                // completed stages keeps the parcel inside the viewport.
                double turn = Math.Max(0, 1 - ((row + 1) * path.Stride - focus) / (ConveyorPath.BendLength + path.Pitch / 2));
                offset += (CameraTarget(row + 1, endRow) - offset) * turn * turn * (3 - 2 * turn);
            }
            camera.Y += Math.Max(-12, Math.Min(12, (-offset - camera.Y) * Math.Min(1, dt * 14)));
            Settled = Math.Abs(distance - goal) < 0.25 && Math.Abs(focus - look) < 0.25 && Math.Abs(camera.Y + offset) < 1;
            LayoutRails(row, endRow);
            LayoutStations(focus, fraction);
            foreach (var tread in treads) tread.StrokeDashOffset = -(phase % 14) / 8;
            cargo.X = pos.X - 13;
            cargo.Y = pos.Y - 17;
            chain.X = path.Left + 3 + phase % 14;
            chain.Y = ConveyorPath.TopY - 2;
        }

        private Canvas BuildMachineIcon(ConveyorStage stage, Brush color)
        {
            var icon = new Canvas { Width = 14, Height = 12 };
            var text = stage.Name.ToLowerInvariant();
            if (!text.Contains("列目录") && !text.Contains("list") && !text.Contains("检测") && !text.Contains("预检")
                && !text.Contains("precheck") && !text.Contains("preflight"))
                text = stage.StepId + " " + text;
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
                     text.Contains("list") || text.Contains("precheck") || text.Contains("scan") || text.Contains("preflight") || text.Contains("slice"))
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

    }
}
