using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ArcFlow.Cli;
using ArcFlow.Core;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Flow;
using ArcFlow.Core.Pipeline;
using ArcFlow.Core.Tasks;

namespace ArcFlow.Tests
{
    // Opt-in only. Feed short-lived events to the real view on a disposable
    // interactive desktop, independently of the machine's disk/engine speed.
    internal static partial class Program
    {
        private static IEnumerable<TextBlock> Labels(DependencyObject root)
        {
            var text = root as TextBlock;
            if (text != null && text.IsVisible && AutomationProperties.GetAutomationId(text) != "") yield return text;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                foreach (var child in Labels(VisualTreeHelper.GetChild(root, i))) yield return child;
        }

        private static void Pump(int ms)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
            timer.Tick += (s, e) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }

        private static Rect VisibleBounds(TextBlock label)
        {
            // UIA reports the full layout box even while a machine is scrolling
            // out of the clipped conveyor. Only painted pixels can cover a title.
            var bounds = new TextBlockAutomationPeer(label).GetBoundingRectangle();
            for (var parent = VisualTreeHelper.GetParent(label) as UIElement; parent != null;
                parent = VisualTreeHelper.GetParent(parent) as UIElement)
            {
                if (!parent.ClipToBounds) continue;
                bounds.Intersect(new Rect(parent.PointToScreen(new Point()),
                    parent.PointToScreen(new Point(parent.RenderSize.Width, parent.RenderSize.Height))));
            }
            return bounds;
        }

        private static void Capture(ProgressWindow view, string folder, string name)
        {
            view.UpdateLayout();
            var elements = Labels(view).ToDictionary(t => AutomationProperties.GetAutomationId(t), VisibleBounds);
            var overlaps = new List<string>();
            foreach (var pair in elements)
            {
                if (!pair.Key.StartsWith("StationBadge") && pair.Key != "ConveyorState"
                    && pair.Key != "ConveyorInlet" && pair.Key != "ConveyorOutlet") continue;
                foreach (var other in elements)
                {
                    if (pair.Key == other.Key || other.Key == "ConveyorProduct" || other.Key == "ConveyorTread") continue;
                    var intersection = Rect.Intersect(other.Value, pair.Value);
                    if (intersection.Width > 1 && intersection.Height > 1) overlaps.Add(pair.Key + "/" + other.Key);
                }
            }
            Check(name + " UIA bounds", elements.ContainsKey("ConveyorProduct") && !elements["ConveyorProduct"].IsEmpty
                && elements.ContainsKey("ConveyorState") && !elements["ConveyorState"].IsEmpty
                && overlaps.Count == 0, String.Join(",", overlaps));
            var shot = new RenderTargetBitmap((int)Math.Ceiling(view.ActualWidth * 1.5),
                (int)Math.Ceiling(view.ActualHeight * 1.5), 144, 144, PixelFormats.Pbgra32);
            shot.Render(view);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(shot));
            using (var output = File.Create(Path.Combine(folder, name + ".png"))) png.Save(output);
        }

        private static int ConveyorScenes(string folder)
        {
            Directory.CreateDirectory(folder);
            var config = new ConfigSnapshot("", folder, "[set]\r\ncopyTo=1\r\n");
            var spec = FlowConfigBuilder.BuildExtraction(new ExtractionRequest { Config = config, Nesting = true, CopyTo = true });
            foreach (var language in new[] { "zh-CN", "en" })
            {
                UiText.SetCurrent(language);
                typeof(ArcFlow.Cli.Program).GetProperty("Appearance", System.Reflection.BindingFlags.Static |
                    System.Reflection.BindingFlags.NonPublic).SetValue(null, language == "en" ? "dark" : "light", null);
                var pause = new TaskPause();
                var view = new ProgressWindow("解压", UiText.T("正在准备…"), () => { }, pause, spec);
                if (language == "en") view.Width = 504;
                view.Show();
                var stream = PipelineProgress.Observe(p => view.Apply(0, p));
                var root = new ExtractionFrameContext { ProgressLabel = "parts.7z" };
                var child = new ExtractionFrameContext { ProgressLabel = "instruments.7z", NestingDepth = 1, IsNested = true };
                var deep = new ExtractionFrameContext { ProgressLabel = "parts-02.7z", NestingDepth = 2, IsNested = true };
                var final = new ExtractionFrameContext { IsFinalize = true, ProgressLabel = "parts.7z" };
                var steps = new[] { "frame-setup", "archive-scan", "embedded-extract", "output-rules", "layout-smart", "nested-expand" };
                var childSteps = new[] { "nested-mark" }.Concat(steps).ToArray();
                bool smooth = true;
                int moving = 0, visits = 0;
                var samples = new List<string> { "distance,camera,tread,x,y" };
                Action sample = () =>
                {
                    var d = view.Conveyor.Distance;
                    var camera = view.Conveyor.CameraY;
                    Pump(20);
                    var delta = view.Conveyor.Distance - d;
                    if (delta > 0) moving++;
                    smooth &= delta >= -0.01 && delta <= 72.01 && Math.Abs(view.Conveyor.CameraY - camera) <= 24.01;
                    smooth &= view.Conveyor.ProductY >= 0 && view.Conveyor.ProductY + 24 <= ConveyorPath.SceneHeight;
                    samples.Add(view.Conveyor.Distance + "," + view.Conveyor.CameraY + "," + view.Conveyor.TreadOffset
                        + "," + view.Conveyor.ProductX + "," + view.Conveyor.ProductY);
                };
                Action<string> snap = n => Capture(view, folder, language + "-" + n);
                int transition = 0;
                Action settle = () =>
                {
                    Pump(55);
                    for (int j = 0; !view.Settled && j < 140; j++)
                    {
                        sample();
                        if (transition > 0 && j % 6 == 2 && j < 28) snap("transition-" + transition + "-" + j);
                    }
                    transition = 0;
                    Pump(130);
                    if (!view.Settled) return;
                    var current = Labels(view).FirstOrDefault(t => AutomationProperties.GetAutomationId(t) == "CurrentStation");
                    var product = Labels(view).First(t => AutomationProperties.GetAutomationId(t) == "ConveyorProduct");
                    if (current == null) return;
                    var box = new TextBlockAutomationPeer(product).GetBoundingRectangle();
                    var label = new TextBlockAutomationPeer(current).GetBoundingRectangle();
                    if (Math.Abs(box.X + box.Width / 2 - label.X - label.Width / 2) < 40
                        && box.Bottom <= label.Top + 2 && label.Top - box.Bottom < 20) visits++;
                };
                Action<ExtractionFrameContext, string> step = (frame, id) =>
                {
                    var marker = new PipelineStepMarker(id, 1) { HasReturn = id == "nested-mark" };
                    if (id == "nested-mark") transition = frame.NestingDepth;
                    stream.Event("step-down-start", frame, marker);
                    if (id == "embedded-extract")
                    {
                        view.Apply(0, PipelineProgress.Mark("list-start", frame));
                        settle();
                        view.Apply(0, PipelineProgress.Mark("password-try", frame, "2/30"));
                        settle();
                        snap("password-" + frame.NestingDepth);
                        view.Apply(0, PipelineProgress.Mark("precheck-start", frame));
                        settle();
                        snap("precheck-" + frame.NestingDepth);
                        view.Apply(0, PipelineProgress.Mark("extract-start", frame));
                    }
                    settle();
                    if (id == "embedded-extract" || id == "copy-outputs")
                    {
                        var start = view.Conveyor.Distance;
                        var tread = view.Conveyor.TreadOffset;
                        foreach (int percent in new[] { 16, 79 })
                        {
                            view.Apply(0, PipelineProgress.Transfer(frame, percent, percent * 1000000L, 100000000L, "batch.bin", 1000));
                            Pump(240);
                            snap(id + "-" + frame.NestingDepth + "-" + percent);
                        }
                        Check("cargo and plates move with transfer", view.Conveyor.Distance > start && view.Conveyor.TreadOffset > tread);
                    }
                    stream.Event("step-down-done", frame, marker);
                };
                settle();
                snap("waiting");
                foreach (var frame in new[] { root, child, deep })
                {
                    var sequence = frame == root ? steps : childSteps;
                    stream.Steps(frame, sequence);
                    foreach (var id in sequence)
                    {
                        step(frame, id);
                        if (id == "nested-expand") snap("switch-" + frame.NestingDepth);
                        if (id == "nested-mark") snap("enter-" + frame.NestingDepth);
                    }
                }
                foreach (var frame in new[] { deep, child })
                {
                    var marker = new PipelineStepMarker("nested-mark", 1) { HasReturn = true };
                    transition = 2 + frame.NestingDepth;
                    stream.Event("step-up-start", frame, marker);
                    settle();
                    snap("exit-" + frame.NestingDepth);
                    stream.Event("step-up-done", frame, marker);
                    stream.Event("frame-done", frame, null);
                }
                stream.Steps(final, new[] { "output-final-rename", "copy-outputs" });
                step(final, "output-final-rename");
                step(final, "copy-outputs");
                view.Finish(new[] { new ExtractionResult { Status = "ok" } });
                settle();
                snap("done");
                File.WriteAllLines(Path.Combine(folder, language + "-motion.csv"), samples);
                Check(language + " continuous movement, visits and camera", smooth && moving > 90 && visits == 34,
                    "moving=" + moving + " visits=" + visits);
                view.Dismiss();
                view = new ProgressWindow("解压", "", () => { }, new TaskPause(), spec);
                view.Show();
                Pump(150);
                view.Cancelling();
                Pump(80);
                snap("cancel");
                view.Finish(new[] { new ExtractionResult { Status = "failed" } });
                Pump(180);
                snap("failed");
                view.Dismiss();
            }
            Console.WriteLine("Assertions=" + assertions + " failures=" + failures);
            return failures == 0 ? 0 : 1;
        }
    }
}
