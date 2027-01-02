using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ArcFlow.Cli;
using ArcFlow.Core;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Flow;
using ArcFlow.Core.Pipeline;
using ArcFlow.Core.Passwords;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        private static void TestExtractionInteraction()
        {
            var root = Path.GetDirectoryName(TempPath("x"));
            try
            {
                var zip = Path.Combine(root, "input.zip");
                File.WriteAllText(zip, "x");
                var normal = CliArguments.Parse(new[] { "x", zip });
                Check("cli extract defaults to interactive",
                    !normal.Silent && ExtractionInteraction.IsInteractive(true, normal.ResultPath, normal.Get("notify")));
                var openOff = CliArguments.Parse(new[] { "x", "--open-folder=off", zip });
                Check("cli open-folder off alone keeps interactive notify",
                    !openOff.Silent && ExtractionInteraction.IsInteractive(true, openOff.ResultPath, openOff.Get("notify")));
                var notifyOff = CliArguments.Parse(new[] { "x", "--notify=off", "--open-folder=off", zip });
                Check("cli explicit notify off is silent",
                    notifyOff.Silent && !ExtractionInteraction.IsInteractive(true, notifyOff.ResultPath, notifyOff.Get("notify")));
                var result = CliArguments.Parse(new[] { "x", "--result=" + Path.Combine(root, "r1.json"), zip });
                Check("cli result path is silent",
                    result.Silent && !ExtractionInteraction.IsInteractive(true, result.ResultPath, result.Get("notify")));
                var resultOn = CliArguments.Parse(new[] { "x", "--notify=on", "--result=" + Path.Combine(root, "r2.json"), zip });
                Check("cli result keeps silent with notify on",
                    resultOn.Silent && !ExtractionInteraction.IsInteractive(true, resultOn.ResultPath, resultOn.Get("notify")));
                var xhere = CliArguments.Parse(new[] { "xhere", zip });
                Check("cli xhere defaults to interactive", !xhere.Silent
                    && ExtractionInteraction.IsInteractive(true, xhere.ResultPath, xhere.Get("notify")));
                var xto = CliArguments.Parse(new[] { "xto", zip });
                Check("cli xto defaults to interactive", !xto.Silent
                    && ExtractionInteraction.IsInteractive(true, xto.ResultPath, xto.Get("notify")));
                var xc = CliArguments.Parse(new[] { "xc", "--code-page=936", zip });
                Check("cli xc defaults to interactive", !xc.Silent
                    && ExtractionInteraction.IsInteractive(true, xc.ResultPath, xc.Get("notify")));
                Check("non interactive host never shows ui",
                    !ExtractionInteraction.IsInteractive(false, "", "on"));

                Check("progress hidden below threshold", !ExtractionInteraction.ShouldShowProgress(10, 10L * ExtractionInteraction.Megabyte - 1));
                Check("progress shown at threshold", ExtractionInteraction.ShouldShowProgress(10, 10L * ExtractionInteraction.Megabyte));
                Check("progress shown above threshold", ExtractionInteraction.ShouldShowProgress(10, 12L * ExtractionInteraction.Megabyte));
                Check("progress threshold zero shows all", ExtractionInteraction.ShouldShowProgress(0, 1));
                TestProgressStates(root);
                TestProgressOutput();
                var prompts = 0;
                var repeated = ArcFlow.Cli.Program.WithExtractionClaims(normal, () =>
                {
                    var declined = ArcFlow.Cli.Program.WithExtractionClaims(xhere, () => 99, (path, show) =>
                    {
                        prompts++;
                        return false;
                    });
                    var accepted = ArcFlow.Cli.Program.WithExtractionClaims(normal, () => 2, (path, show) =>
                    {
                        prompts++;
                        return path == zip;
                    });
                    return declined + accepted;
                }, (path, show) => { throw new Exception("First claim should not prompt"); });
                Check("repeat claims cancel or continue across extract verbs", repeated == 3 && prompts == 2);
                var silent = ArcFlow.Cli.Program.WithExtractionClaims(normal, () =>
                    ArcFlow.Cli.Program.WithExtractionClaims(notifyOff, () =>
                        ArcFlow.Cli.Program.WithExtractionClaims(result, () => 7, (path, show) =>
                        {
                            throw new Exception("Result extraction must not prompt");
                        }), (path, show) =>
                        {
                            throw new Exception("Notify off extraction must not prompt");
                        }), (path, show) => { throw new Exception("First claim should not prompt"); });
                Check("silent and result repeat claims never prompt", silent == 7);

                Check("result summary shown when setting on", ExtractionInteraction.ShouldShowResultSummary(true, "ok"));
                Check("result summary hides success when setting off", !ExtractionInteraction.ShouldShowResultSummary(false, "ok"));
                Check("result summary still shows partial when setting off", ExtractionInteraction.ShouldShowResultSummary(false, "partial"));
                Check("result summary still shows failure when setting off", ExtractionInteraction.ShouldShowResultSummary(false, "failed"));
                Check("result summary still shows skipped when setting off", ExtractionInteraction.ShouldShowResultSummary(false, "skipped"));
                Check("result summary still shows cancelled when setting off", ExtractionInteraction.ShouldShowResultSummary(false, "cancelled"));

                Check("open folder allowed on success", ExtractionInteraction.ShouldOpenFolder(true, "ok", true));
                Check("open folder allowed on partial with success", ExtractionInteraction.ShouldOpenFolder(true, "partial", true));
                Check("open folder rejected on failure", !ExtractionInteraction.ShouldOpenFolder(true, "failed", false));
                Check("open folder rejected when disabled", !ExtractionInteraction.ShouldOpenFolder(false, "ok", true));
                Check("open folder rejected without success", !ExtractionInteraction.ShouldOpenFolder(true, "ok", false));
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        private static void TestEngineExtractionProgress()
        {
            var root = Path.GetDirectoryName(TempPath("7zprogress"));
            try
            {
                var source = Path.Combine(FixtureDir, "fixtures", "sample.7z");
                var output = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
                var events = new List<string>();
                var transfers = new List<PipelineProgress>();
                var gate = new object();
                var request = new ExtractionRequest
                {
                    Config = new ConfigSnapshot(Path.Combine(root, "ArcFlow.ini"), root,
                        "[set]\r\nwinrarFallback=0\r\nbsdtarFallback=0\r\n"),
                    SourcePath = source, OutputDir = output, SevenZipExe = selectedEngine,
                    EmbeddedAuto = false, FallbackMode = "none", MojibakeFix = false,
                    ReportTransfers = true,
                    Progress = p =>
                    {
                        lock (gate)
                        {
                            events.Add(p.EventName);
                            if (p.EventName == "transfer") transfers.Add(p);
                        }
                    }
                };
                var result = ExtractionService.Extract(request);
                List<PipelineProgress> samples;
                lock (gate) samples = new List<PipelineProgress>(transfers);
                var monotonic = true;
                for (var i = 1; i < samples.Count; i++)
                    if (samples[i].Percent < samples[i - 1].Percent) monotonic = false;
                Check("real 7z extraction reports parsed progress",
                    result.Success && File.Exists(Path.Combine(output, "a.txt"))
                    && events.Contains("extract-start") && samples.Count > 0 && monotonic
                    && samples.All(p => p.Percent >= 0 && p.Percent <= 100 && p.TotalBytes > 0 && p.FrameId > 0)
                    && samples.Last().Percent == 100,
                    "events=" + String.Join("|", events.Distinct().ToArray()) + " samples=" + samples.Count
                    + " last=" + (samples.Count > 0 ? samples[samples.Count - 1].Percent.ToString() : "none"));
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        private static void TestConveyorModel()
        {
            var path = new ConveyorPath(616);
            var top = new ConveyorSlot { Frame = 1 };
            var loop = top.Next(2, 1);
            var slot = loop;
            var distances = new List<double>();
            for (int i = 0; i < 17; i++)
            {
                distances.Add(path.Distance(slot));
                slot = slot.Next(2, 1);
            }
            Check("nested track enters a separate pair of lanes and recirculates without rewinding",
                loop.Row == 1 && slot.Level == loop.Level && slot.Row == loop.Row + 4
                && distances.Zip(distances.Skip(1), (a, b) => b > a).All(v => v));
            var deeper = slot.Next(3, 2);
            var sibling = deeper.Next(4, 2);
            var returning = sibling.Next(2, 1);
            var outer = returning.Next(1, 0);
            Check("inner siblings and parent continuation leave through lower switch",
                deeper.Level == loop.Level + 2 && sibling.Level == deeper.Level + 2
                && returning.Level == sibling.Level + 2 && outer.Level == returning.Level + 2 && !outer.Nested);
            bool smooth = true;
            foreach (var width in new double[] { 360, 510, 616, 920 })
            {
                var route = new ConveyorPath(width);
                var distance = 0.0;
                var previous = route.PointAt(0, 0, false);
                while (distance < route.Stride * 5)
                {
                    var next = ConveyorPath.Follow(distance, route.Stride * 5, distance % 3 == 0 ? 2 : 0.033);
                    int row = (int)(next / route.Stride);
                    var pt = route.PointAt(next, row == 0 ? 0 : (row % 2 == 0 ? 2 : 1), row > 0 && row % 2 == 0);
                    smooth &= next > distance && Math.Sqrt(Math.Pow(pt.X - previous.X, 2) + Math.Pow(pt.Y - previous.Y, 2)) <= 36.01
                        && pt.X > 13 && pt.X < width - 13 && pt.Y >= 47 && pt.Y + 30 <= ConveyorPath.SceneHeight + ConveyorPath.RowGap;
                    previous = pt;
                    distance = next;
                }
            }
            Check("cargo stays on continuous lanes and round trips even after dispatcher stalls", smooth);
            var gate = new ArcFlow.Core.Tasks.TaskPause { Requested = true };
            var stop = new System.Threading.ManualResetEvent(false);
            var waiting = System.Threading.Tasks.Task.Factory.StartNew(() => gate.Check(() => stop.WaitOne(0)));
            bool paused = System.Threading.SpinWait.SpinUntil(() => gate.Paused, 2000);
            gate.Requested = false;
            Check("pause acknowledges checkpoint and resumes", paused && waiting.Wait(2000) && !waiting.Result);
            gate.Requested = true;
            waiting = System.Threading.Tasks.Task.Factory.StartNew(() => gate.Check(() => stop.WaitOne(0)));
            paused = System.Threading.SpinWait.SpinUntil(() => gate.Paused, 2000);
            stop.Set();
            Check("cancel releases a paused producer", paused && waiting.Wait(2000) && waiting.Result);
            stop.Dispose();
            using (gate.Bind())
            using (ArcFlow.Core.Tasks.TaskPause.Participants(1))
            using (var parked = new System.Threading.ManualResetEvent(false))
            {
                var firstWorker = System.Threading.Tasks.Task.Factory.StartNew(() =>
                    gate.Check(null, null, value => { if (value) parked.Set(); }));
                bool pending = parked.WaitOne(2000) && !gate.Paused;
                var secondWorker = System.Threading.Tasks.Task.Factory.StartNew(() => gate.Check(null));
                bool both = System.Threading.SpinWait.SpinUntil(() => gate.Paused, 2000);
                gate.Requested = false;
                Check("parallel pause waits for all producers to park", pending && both &&
                    firstWorker.Wait(2000) && secondWorker.Wait(2000) && !firstWorker.Result && !secondWorker.Result);
            }

            var root = Path.GetDirectoryName(TempPath("conveyor"));
            try
            {
                var config = new ConfigSnapshot("", root, "[set]\r\ncopyTo=1\r\n");
                var progress = new ExtractionProgress(FlowConfigBuilder.BuildExtraction(new ExtractionRequest { Config = config }));
                var frame = new ExtractionFrameContext { ProgressLabel = "factory.zip" };
                var stream = PipelineProgress.Observe(progress.Apply);
                stream.Steps(frame, new[] { "embedded-extract", "output-rules", "layout-smart", "copy-outputs" });
                stream.Event("step-down-start", frame, new PipelineStepMarker("embedded-extract", 22));
                int currentIndex;
                var stages = ConveyorPlan.BuildStages(progress, out currentIndex);
                Check("conveyor stages lead with current station and pending steps",
                    currentIndex == 0 && stages.Count >= 2 && stages[0].Current
                    && stages[0].Name == UiText.T("7-Zip 解压") && stages[0].StepId == "embedded-extract"
                    && stages.Skip(1).Any(s => s.Name == UiText.T("智能布局") && s.State == "待执行")
                    && stages.All(s => s.Name != UiText.T("最终产物改名")));
                progress.Apply(PipelineProgress.Mark("extract-start", frame));
                progress.Apply(PipelineProgress.Transfer(frame, 42, 42, 100, "data.bin", 500));
                stages = ConveyorPlan.BuildStages(progress, out currentIndex);
                Check("conveyor current station tracks live extraction",
                    stages[currentIndex].Current && stages[currentIndex].Name == UiText.T("7-Zip 解压")
                    && stages[currentIndex].State == "执行中" && stages[currentIndex].StepId == "embedded-extract");
                progress.Finish(new ExtractionResult { Status = "ok" });
                stages = ConveyorPlan.BuildStages(progress, out currentIndex);
                Check("finished conveyor keeps completed stations without pending steps",
                    currentIndex >= 0 && currentIndex < stages.Count && stages[currentIndex].Current
                    && stages[currentIndex].State == "已完成"
                    && stages.Skip(currentIndex + 1).All(s => s.State != "待执行"));

                int visible, clamped;
                var follow = ConveyorPlan.WindowStart(24, 12, 0, out visible, out clamped);
                var followVisible = visible;
                var back = ConveyorPlan.WindowStart(24, 12, -3, out visible, out clamped);
                var backClamp = clamped;
                var forward = ConveyorPlan.WindowStart(24, 12, 5, out visible, out clamped);
                var forwardClamp = clamped;
                var tail = ConveyorPlan.WindowStart(8, 7, 0, out visible, out clamped);
                var tailVisible = visible;
                Check("conveyor shows about five stations before and after current",
                    follow == 7 && followVisible == 11 && back == 4 && backClamp == -3
                    && forward == 12 && forwardClamp == 5 && tail == 2 && tailVisible == 6 && clamped == 0);

                var nested = new ExtractionProgress(FlowConfigBuilder.BuildExtraction(new ExtractionRequest { Config = config, Nesting = true }));
                var parentFrame = new ExtractionFrameContext { ProgressLabel = "outer.zip" };
                var childFrame = new ExtractionFrameContext { NestingDepth = 1, ProgressLabel = "inner.zip" };
                var nestedStream = PipelineProgress.Observe(nested.Apply);
                var childSteps = new[] { "frame-setup", "embedded-extract", "output-rules", "layout-smart" };
                nestedStream.Steps(parentFrame, childSteps);
                nestedStream.Event("step-down-start", parentFrame, new PipelineStepMarker("frame-setup", 10));
                nestedStream.Event("step-down-start", parentFrame, new PipelineStepMarker("embedded-extract", 22));
                nestedStream.Steps(childFrame, childSteps);
                nestedStream.Event("step-down-start", childFrame, new PipelineStepMarker("frame-setup", 10));
                nestedStream.Event("step-down-start", childFrame, new PipelineStepMarker("embedded-extract", 22));
                nested.Apply(PipelineProgress.Mark("extract-start", childFrame));
                int childIndex;
                var childStages = ConveyorPlan.BuildStages(nested, out childIndex);
                Check("nested conveyor keeps only current layer history without duplicating stations",
                    childIndex >= 0 && childIndex < childStages.Count && childStages[childIndex].Current
                    && childStages[childIndex].Name == UiText.T("7-Zip 解压")
                    && childStages.Count <= ConveyorPath.Capacity
                    && childStages.Count(s => s.Name == UiText.T("帧初始化")) == 1
                    && childStages.All(s => s.Name != UiText.T("最终产物改名")));
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        private static void TestProgressOutput()
        {
            foreach (var encoding in new[] { Encoding.UTF8, Encoding.GetEncoding(936) })
            {
                var text = "  0M Scan test\r    \r  0%\r    \r 12% 3 - 目录\\文件.txt\r\n"
                    + "  9% - earlier\r 101%\rERROR: 40% broken\r\n 99％ - 末尾.bin\b\b100%\r    \rtrailing";
                var events = new List<string>();
                using (var reader = new StreamReader(new MemoryStream(encoding.GetBytes(text)), encoding))
                {
                    var diagnostics = SevenZipProgress.Read(reader, (p, file) => events.Add(p + ":" + file)).Result;
                    Check("7z overwritten progress " + encoding.WebName,
                        events.SequenceEqual(new[] { "0:", "12:目录\\文件.txt", "99:末尾.bin", "100:" })
                        && diagnostics.Contains("ERROR: 40% broken") && diagnostics.EndsWith("trailing")
                        && !diagnostics.Contains("文件.txt"), String.Join("|", events));
                }
            }
            var splitText = "  0M Scan test\r  5%\r 40% 2 - 拆分\\文件.bin\r    \r100% - 完成.bin\r";
            var splitEvents = new List<string>();
            using (var reader = new StreamReader(new ChunkedStream(Encoding.UTF8.GetBytes(splitText), 1), Encoding.UTF8))
            {
                var diagnostics = SevenZipProgress.Read(reader, (p, file) => splitEvents.Add(p + ":" + file)).Result;
                Check("7z progress survives one-character pipe chunks",
                    splitEvents.SequenceEqual(new[] { "5:", "40:拆分\\文件.bin", "100:完成.bin" })
                    && !diagnostics.Contains("文件.bin") && !diagnostics.Contains("5%"), String.Join("|", splitEvents));
            }
        }

        private sealed class ChunkedStream : Stream
        {
            private readonly byte[] data;
            private readonly int chunk;
            private int position;
            internal ChunkedStream(byte[] data, int chunk) { this.data = data; this.chunk = chunk; }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { return data.Length; } }
            public override long Position { get { return position; } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count)
            {
                var available = Math.Min(Math.Min(count, chunk), data.Length - position);
                if (available <= 0) return 0;
                Array.Copy(data, position, buffer, offset, available);
                position += available;
                return available;
            }
        }

        private static void TestProgressStates(string root)
        {
            var config = new ConfigSnapshot("", root, "[set]\r\nnesting=1\r\ncopyTo=1\r\n");
            var spec = FlowConfigBuilder.Build(FlowTraceStore.ExtractKind, config);
            var first = new ExtractionProgress(spec);
            var second = new ExtractionProgress(FlowConfigBuilder.BuildExtraction(new ExtractionRequest {
                Config = config, Layout = "direct", WatchInProgressMark = true
            }));
            Check("progress respects request overrides and registered steps",
                first.States["nested-mark"] == "嵌套帧专用" && first.States["copy-outputs"] == "待执行"
                && second.States["copy-outputs"] == "未启用" && second.States["layout-direct"] == "待执行"
                && second.States["watch-layer"] == "待执行" && second.States["layout-smart"] == "未启用"
                && first.States.Keys.SequenceEqual(spec.Frames.SelectMany(f => f.Steps).Select(s => s.Id)));
            foreach (var step in spec.Frames.SelectMany(f => f.Steps))
            {
                var detail = FlowDisplay.StepDetailFallback(step.Id);
                Check("progress translation " + step.Id, UiText.HasTranslation(FlowDisplay.StepTitle(step.Id))
                    && UiText.HasTranslation(FlowDisplay.Phase(step.Id))
                    && UiText.HasTranslation(detail == "" ? step.Detail : detail));
            }
            Check("progress English states", new[] { "待执行", "未启用", "嵌套帧专用", "已完成", "执行中", "回溯中",
                "等待回溯", "已跳过", "已取消", "失败", "空压缩包", "归档文件 {1}/{2}", "第 {1} 层 · {2}" }.All(UiText.HasTranslation));
            var frame = new ExtractionFrameContext { ProgressLabel = "same.zip" };
            var stream = PipelineProgress.Observe(first.Apply);
            stream.Steps(frame, new[] { "frame-setup", "embedded-extract", "output-rules" });
            var engine = new PipelineStepMarker("embedded-extract", 22);
            stream.Event("step-down-start", frame, engine);
            first.Apply(PipelineProgress.Mark("password-try", frame, "28/29"));
            Check("parallel progress isolates candidates and current step",
                first.Candidate == 28 && first.Candidates == 29 && first.States[engine.Id] == "执行中"
                && first.Message.Contains("28/29") && second.Candidate == 0 && second.States[engine.Id] == "待执行");
            first.Apply(PipelineProgress.Mark("extract-start", frame));
            Check("engine substage advances belt and resets candidate counter", first.Candidates == 0 && first.Current == engine.Id
                && first.History.Last().Name == UiText.T("密码探测") && first.Station == UiText.T("7-Zip 解压"));
            first.Apply(PipelineProgress.Transfer(frame, 50, 1048576, 2097152, "current.bin", 1000));
            first.Apply(PipelineProgress.Transfer(frame, 40, 0, 0, "late.bin", 1100));
            Check("actual engine progress stays at current station and rejects regression",
                first.Percent == 50 && first.TransferDetail == "current.bin" && first.Message.Contains("1.00 MB / 2.00 MB")
                && first.Message.Contains("1.00 MB/s") && first.States[engine.Id] == "执行中"
                && first.Station == UiText.T("7-Zip 解压"));
            var staged = new ExtractionProgress(spec);
            var stageFrame = new ExtractionFrameContext { ProgressLabel = "stage.zip" };
            var stagedStream = PipelineProgress.Observe(staged.Apply);
            stagedStream.Steps(stageFrame, new[] { "frame-setup", "embedded-extract", "output-rules", "layout-smart", "copy-outputs" });
            stagedStream.Event("step-down-start", stageFrame, engine);
            staged.Apply(PipelineProgress.Mark("list-start", stageFrame));
            staged.Apply(PipelineProgress.Transfer(stageFrame, 30, 3, 10, "listing.bin", 1));
            Check("transfer before extract-start is ignored", staged.Percent == -1);
            staged.Apply(PipelineProgress.Mark("extract-start", stageFrame));
            staged.Apply(PipelineProgress.Transfer(stageFrame, 10, 1, 10, "one.bin", 100));
            staged.Apply(PipelineProgress.Transfer(stageFrame, 25, 2, 10, "two.bin", 200));
            Check("extraction keeps 7-Zip station until its step finishes",
                staged.Current == engine.Id && staged.States[engine.Id] == "执行中"
                && staged.States["layout-smart"] == "待执行" && staged.States["output-rules"] == "待执行"
                && staged.Station == UiText.T("7-Zip 解压") && staged.Percent == 25);
            stagedStream.Event("step-down-done", stageFrame, engine);
            Check("step completion resets transfer measurement", staged.Percent == -1 && staged.TransferDetail == ""
                && staged.States[engine.Id] == "已完成");
            var rules = new PipelineStepMarker("output-rules", 28);
            stagedStream.Event("step-down-start", stageFrame, rules);
            stagedStream.Event("step-down-done", stageFrame, rules);
            var layout = new PipelineStepMarker("layout-smart", 30);
            stagedStream.Event("step-down-start", stageFrame, layout);
            staged.Apply(PipelineProgress.Transfer(stageFrame, 60, 6, 10, "moved.bin", 100));
            Check("cross-volume layout reports measured transfer", staged.Current == "layout-smart"
                && staged.States["layout-smart"] == "执行中" && staged.Percent == 60
                && staged.Station == UiText.T("智能布局") && staged.Message == "60%  ·  6 字节 / 10 字节");
            stagedStream.Event("step-down-done", stageFrame, layout);
            var copyFrame = new ExtractionFrameContext { IsFinalize = true, ProgressLabel = "stage.zip" };
            var copyStream = PipelineProgress.Observe(staged.Apply);
            copyStream.Steps(copyFrame, new[] { "copy-outputs" });
            copyStream.Event("step-down-start", copyFrame, new PipelineStepMarker("copy-outputs", 110));
            staged.Apply(PipelineProgress.Transfer(copyFrame, 45, 45, 100, "copy.bin", 100));
            Check("copy-outputs reports measured transfer in finalize frame", staged.Current == "copy-outputs"
                && staged.Percent == 45 && staged.TransferDetail == "copy.bin"
                && staged.States["copy-outputs"] == "执行中");
            frame.Stop = true;
            stream.Event("step-down-done", frame, engine);
            stream.Event("frame-stop", frame, engine);
            first.Finish(new ExtractionResult { Status = "failed" });
            Check("frame failure skips following phases", first.States[engine.Id] == "失败"
                && first.States["output-rules"] == "已跳过" && first.States["copy-outputs"] == "已跳过");
            stream = PipelineProgress.Observe(second.Apply);
            stream.Steps(frame, new[] { engine.Id });
            stream.Event("step-down-start", frame, engine);
            second.Apply(PipelineProgress.Mark("extract-start", frame));
            second.Apply(PipelineProgress.Transfer(frame, 72, 0, 0, "unknown.bin", 10));
            Check("unknown total shows percent and filename without invented bytes",
                second.Message == "72%" && second.TransferDetail == "unknown.bin");
            var child = new ExtractionFrameContext { NestingDepth = 1, ProgressLabel = "inner.zip" };
            stream.Steps(child, new[] { engine.Id });
            stream.Event("step-down-start", child, engine);
            second.Apply(PipelineProgress.Mark("extract-start", child));
            second.Apply(PipelineProgress.Transfer(child, 4, 0, 0, "inner.bin", 10));
            second.Apply(PipelineProgress.Transfer(frame, 85, 0, 0, "outer.bin", 20));
            Check("nested frame restarts its own measurement", second.Depth == 1 && second.Percent == 4 && second.TransferDetail == "inner.bin");
            second.Finish(new ExtractionResult { Status = "cancelled" });
            stream.Event("step-down-done", frame, engine);
            Check("cancellation wins over late callbacks", second.States[engine.Id] == "已取消" && second.Finished
                && second.Percent == -1 && second.TransferDetail == "");
            var empty = new ExtractionProgress(spec);
            frame.EmptySuccess = true;
            stream = PipelineProgress.Observe(empty.Apply);
            stream.Steps(frame, new[] { engine.Id, "output-rules" });
            stream.Event("step-down-start", frame, engine);
            stream.Event("step-down-done", frame, engine);
            stream.Event("frame-stop", frame, engine);
            empty.Finish(new ExtractionResult { Status = "ok", EmptyExtraction = true });
            Check("empty package stops successfully", empty.States[engine.Id] == "已完成" && empty.States["output-rules"] == "已跳过");
        }

        private static void TestPasswordVaultRemember()
        {
            var root = Path.GetDirectoryName(TempPath("x"));
            try
            {
                var salt = new byte[16];
                for (var i = 0; i < salt.Length; i++) salt[i] = (byte)(i * 7 + 1);
                var credential = PasswordVault.Derive("VaultPass123", salt);
                var library = "[password]\r\n1=alpha\r\n\r\n[temp]\r\nlastPass=alpha\r\n";
                var sealedRestart = PasswordVault.Seal(library, credential, "restart");
                var sealedAsk = PasswordVault.Seal(library, credential, "ask");
                var restartVault = PasswordVault.Parse(sealedRestart);
                var askVault = PasswordVault.Parse(sealedAsk);
                var iniPath = Path.Combine(root, "ArcFlow.ini");
                var restartConfig = new ConfigSnapshot(iniPath, root, "[set]\r\npassProbeEnabled=1\r\n\r\n" + sealedRestart);
                var askConfig = new ConfigSnapshot(iniPath, root, "[set]\r\npassProbeEnabled=1\r\n\r\n" + sealedAsk);
                var cache = Path.Combine(root, "vault-session.dat");
                PasswordVaultRemember.Clear(cache);
                Check("vault remember rejects ask mode",
                    !PasswordVaultRemember.Remember(askConfig, askVault, credential, cache, "logon-1"));
                Check("vault remember stores restart mode",
                    PasswordVaultRemember.Remember(restartConfig, restartVault, credential, cache, "logon-1") && File.Exists(cache));
                var raw = File.ReadAllText(cache, Encoding.UTF8);
                Check("vault remember cache is protected", raw.Length > 0 && !raw.Contains("alpha") && !raw.Contains("VaultPass123"));
                var loaded = PasswordVaultRemember.TryLoad(restartConfig, cache, "logon-1");
                Check("vault remember loads for same logon",
                    loaded != null && PasswordVault.Open(restartVault, loaded) == library);
                Check("vault remember rejects other logon", PasswordVaultRemember.TryLoad(restartConfig, cache, "logon-2") == null);
                var otherConfig = new ConfigSnapshot(Path.Combine(root, "other.ini"), root,
                    "[set]\r\npassProbeEnabled=1\r\n\r\n" + sealedRestart);
                Check("vault remember rejects other config", PasswordVaultRemember.TryLoad(otherConfig, cache, "logon-1") == null);
                Check("vault remember rejects ask vault", PasswordVaultRemember.TryLoad(askConfig, cache, "logon-1") == null);
                var salt2 = new byte[16];
                salt2[0] = 9;
                var changedVault = PasswordVault.Seal(library, PasswordVault.Derive("VaultPass123", salt2), "restart");
                var changedConfig = new ConfigSnapshot(iniPath, root, "[set]\r\npassProbeEnabled=1\r\n\r\n" + changedVault);
                Check("vault remember rejects changed vault", PasswordVaultRemember.TryLoad(changedConfig, cache, "logon-1") == null);
                var wrongKey = new VaultCredential { Id = restartVault.Id, Salt = restartVault.Salt, Key = new byte[32] };
                Check("vault remember rejects unusable credential",
                    !PasswordVaultRemember.Remember(restartConfig, restartVault, wrongKey, cache, "logon-1"));
                PasswordVaultRemember.Clear(cache);
                Check("vault remember clear removes cache", !File.Exists(cache));
                Check("vault logon key available", !string.IsNullOrEmpty(PasswordVaultRemember.CurrentLogonKey()));
                var defaultPath = PasswordVaultRemember.DefaultPath();
                var localRoot = (Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "").TrimEnd('\\') + "\\";
                Check("vault remember default path lives under isolated local app data",
                    localRoot.Length > 1 && defaultPath.StartsWith(localRoot, StringComparison.OrdinalIgnoreCase)
                    && defaultPath.EndsWith("\\ArcFlow\\vault-session.dat", StringComparison.OrdinalIgnoreCase), defaultPath);
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        private static void TestPasswordSources()
        {
            var root = Path.GetDirectoryName(TempPath("pw-sources"));
            try
            {
                var good1 = Path.Combine(root, "good1.txt");
                var wrong1 = Path.Combine(root, "wrong1.txt");
                var lines28 = Path.Combine(root, "lines28.txt");
                var goodIni = Path.Combine(root, "good-ini.txt");
                var wrongIni = Path.Combine(root, "wrong-ini.txt");
                File.WriteAllText(good1, "ArcFlowPass!\r\n", new UTF8Encoding(false));
                File.WriteAllText(wrong1, "WrongOnly\r\n", new UTF8Encoding(false));
                var sb28 = new StringBuilder();
                for (var i = 1; i <= 27; i++) sb28.Append("SynthWrong").Append(i).Append("\r\n");
                sb28.Append("ArcFlowPass!\r\n");
                File.WriteAllText(lines28, sb28.ToString(), new UTF8Encoding(false));
                File.WriteAllText(goodIni, "[password]\r\n1=ArcFlowPass!\r\n", new UTF8Encoding(false));
                File.WriteAllText(wrongIni, "[password]\r\n1=WrongOnly\r\n", new UTF8Encoding(false));
                var iniPath = Path.Combine(root, "ArcFlow.ini");
                Func<string, ConfigSnapshot> config = extra => new ConfigSnapshot(iniPath, root,
                    "[set]\r\npassProbeEnabled=1\r\n" + extra);

                var session = PasswordSession.Create(config(
                    "[passFiles]\r\n1=" + lines28 + "\r\n\r\n[temp]\r\nlastPass=SynthWrong1\r\n"), "");
                Check("password sources 28-line external primary with lastPass dedupe",
                    session.Issue == "" && session.CandidateCount == 28 && session.Candidates[0] == "SynthWrong1"
                    && session.Candidates.Contains("ArcFlowPass!"),
                    "issue=" + session.Issue + " count=" + session.CandidateCount);

                session = PasswordSession.Create(config(
                    "[passFiles]\r\n1=" + wrong1 + "\r\n2=" + good1 + "\r\n"), "");
                Check("password sources external primary plus extra passFiles",
                    session.Issue == "" && session.CandidateCount == 2 && session.Candidates[0] == "WrongOnly"
                    && session.Candidates[1] == "ArcFlowPass!",
                    "issue=" + session.Issue + " count=" + session.CandidateCount
                    + " values=" + string.Join("|", session.Candidates.ToArray()));

                session = PasswordSession.Create(config("passDictFile=" + good1 + "\r\n"), "");
                Check("password sources legacy passDictFile-only",
                    session.Issue == "" && session.CandidateCount == 1 && session.Candidates[0] == "ArcFlowPass!",
                    "issue=" + session.Issue + " count=" + session.CandidateCount);

                session = PasswordSession.Create(config(
                    "[passFiles]\r\n1=" + goodIni + "\r\n"), "");
                Check("password sources INI external primary",
                    session.Issue == "" && session.CandidateCount == 1 && session.Candidates[0] == "ArcFlowPass!",
                    "issue=" + session.Issue + " count=" + session.CandidateCount);

                session = PasswordSession.Create(config(
                    "[passFiles]\r\n1=" + wrongIni + "\r\n2=" + good1 + "\r\n"), "");
                Check("password sources INI primary plus plain extra file",
                    session.Issue == "" && session.CandidateCount == 2 && session.Candidates.Contains("ArcFlowPass!"),
                    "issue=" + session.Issue + " count=" + session.CandidateCount);

                session = PasswordSession.Create(config(
                    "passDictFile=" + good1 + "\r\nvaultPath=" + good1 + "\r\n[passFiles]\r\n1=\r\n"), "");
                Check("password sources explicit empty passFiles beats stale legacy paths",
                    session.Issue == "" && session.CandidateCount == 0,
                    "issue=" + session.Issue + " count=" + session.CandidateCount);

                session = PasswordSession.Create(new ConfigSnapshot(iniPath, root,
                    "[set]\r\npassProbeEnabled=0\r\n[passFiles]\r\n1=" + good1 + "\r\n"), "");
                Check("password sources passProbeEnabled=0 skips files", session.CandidateCount == 0);

                var salt = new byte[16];
                salt[0] = 5;
                var credential = PasswordVault.Derive("VaultPass123", salt);
                var sealedVault = PasswordVault.Seal("[password]\r\n1=ArcFlowPass!\r\n\r\n[temp]\r\nlastPass=\r\n", credential, "ask");
                session = PasswordSession.Create(config(
                    "[passFiles]\r\n1=" + good1 + "\r\n\r\n" + sealedVault), "");
                Check("password sources protected vault stays locked without credential",
                    session.Issue == "密码库已锁定，无可用密码" && session.CandidateCount == 0,
                    "issue=" + session.Issue + " count=" + session.CandidateCount);
                session = PasswordSession.Create(new ConfigSnapshot(iniPath, root,
                    "[set]\r\npassProbeEnabled=1\r\n\r\n" + sealedVault), "", credential);
                Check("password sources unlocked vault still reads inline library",
                    session.Issue == "" && session.CandidateCount == 1 && session.Candidates[0] == "ArcFlowPass!",
                    "issue=" + session.Issue + " count=" + session.CandidateCount);
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        private static void TestPasswordSourceCli()
        {
            var z7 = selectedEngine;
            var zipDir = Path.GetDirectoryName(z7);
            var archiveSource = Path.Combine(FixtureDir, "fixtures", "secret-header.7z");
            var root = Path.GetDirectoryName(TempPath("pw-cli"));
            try
            {
                var good1 = Path.Combine(root, "good1.txt");
                var wrong1 = Path.Combine(root, "wrong1.txt");
                var lines28 = Path.Combine(root, "lines28.txt");
                var goodIni = Path.Combine(root, "good-ini.txt");
                var wrongIni = Path.Combine(root, "wrong-ini.txt");
                File.WriteAllText(good1, "ArcFlowPass!\r\n", new UTF8Encoding(false));
                File.WriteAllText(wrong1, "WrongOnly\r\n", new UTF8Encoding(false));
                var sb28 = new StringBuilder();
                for (var i = 1; i <= 27; i++) sb28.Append("SynthWrong").Append(i).Append("\r\n");
                sb28.Append("ArcFlowPass!\r\n");
                File.WriteAllText(lines28, sb28.ToString(), new UTF8Encoding(false));
                File.WriteAllText(goodIni, "[password]\r\n1=ArcFlowPass!\r\n", new UTF8Encoding(false));
                File.WriteAllText(wrongIni, "[password]\r\n1=WrongOnly\r\n", new UTF8Encoding(false));
                var salt = new byte[16];
                salt[0] = 5;
                var credential = PasswordVault.Derive("VaultPass123", salt);
                var sealedVault = PasswordVault.Seal("[password]\r\n1=ArcFlowPass!\r\n\r\n[temp]\r\nlastPass=\r\n", credential, "ask");

                Action<string, string, bool, string> verify = (name, extra, expectOk, expectedError) =>
                {
                    var appDir = Path.Combine(root, "app-" + name);
                    Directory.CreateDirectory(appDir);
                    var exe = Path.Combine(appDir, "ArcFlow.exe");
                    File.Copy(Path.Combine(cliSandbox, "ArcFlow.exe"), exe);
                    File.Copy(Path.Combine(cliSandbox, "ArcFlow.Core.dll"), Path.Combine(appDir, "ArcFlow.Core.dll"));
                    File.WriteAllText(Path.Combine(appDir, "ArcFlow.ini"),
                        "[set]\r\nzipDir=" + zipDir + "\r\npassProbeEnabled=1\r\n"
                        + "delSource=0\r\ndelWhenHasPass=0\r\ndelIntermediate=0\r\ndelAfterCopy=0\r\nextractPrecheck=0\r\n"
                        + "watchEnabled=0\r\nresultNotify=0\r\nopenFolderAfter=0\r\n" + extra,
                        new UTF8Encoding(false));
                    var archive = Path.Combine(appDir, "enc.7z");
                    File.Copy(archiveSource, archive);
                    var outDir = Directory.CreateDirectory(Path.Combine(root, "out-" + name)).FullName;
                    var x = RunProcess(exe, appDir, "x", "--notify=off", "--open-folder=off",
                        "--output=" + outDir, "--result=" + Path.Combine(root, "x-" + name + ".json"), archive);
                    var t = RunProcess(exe, appDir, "t", "--notify=off", "--result=" + Path.Combine(root, "t-" + name + ".json"), archive);
                    var l = RunProcess(exe, appDir, "list", "--result=" + Path.Combine(root, "l-" + name + ".json"), archive);
                    var d = RunProcess(exe, appDir, "detect", "--verify=on", "--result=" + Path.Combine(root, "d-" + name + ".json"), archive);
                    if (expectOk)
                    {
                        Check("password source cli " + name + " x/list/t/detect succeed",
                            x.Exit == 0 && File.Exists(Path.Combine(outDir, "a.txt"))
                            && t.Exit == 0 && t.Out.Contains("\"status\":\"ok\"")
                            && l.Exit == 0 && l.Out.Contains("a.txt")
                            && d.Exit == 0 && d.Out.Contains("\"status\":\"ok\""),
                            "x=" + x.Exit + " t=" + t.Exit + " l=" + l.Exit + " d=" + d.Exit
                            + " xout=" + x.Out.Trim() + " dout=" + d.Out.Trim());
                    }
                    else
                    {
                        Check("password source cli " + name + " x/list/t/detect fail",
                            x.Exit != 0 && !File.Exists(Path.Combine(outDir, "a.txt"))
                            && t.Exit != 0 && l.Exit != 0 && d.Exit != 0,
                            "x=" + x.Exit + " t=" + t.Exit + " l=" + l.Exit + " d=" + d.Exit + " xout=" + x.Out.Trim());
                        if (expectedError != "")
                            Check("password source cli " + name + " reports reason", x.Out.Contains(expectedError), "xout=" + x.Out.Trim());
                    }
                };

                verify("passfiles-only", "[passFiles]\r\n1=" + good1 + "\r\n", true, "");
                verify("passfiles-28", "[passFiles]\r\n1=" + lines28 + "\r\n\r\n[temp]\r\nlastPass=SynthWrong1\r\n", true, "");
                verify("passfiles-extra", "[passFiles]\r\n1=" + wrong1 + "\r\n2=" + good1 + "\r\n", true, "");
                verify("passdict-only", "passDictFile=" + good1 + "\r\n", true, "");
                verify("passfiles-ini-primary", "[passFiles]\r\n1=" + goodIni + "\r\n", true, "");
                verify("passfiles-ini-extra", "[passFiles]\r\n1=" + wrongIni + "\r\n2=" + good1 + "\r\n", true, "");
                verify("passfiles-cleared-stale", "passDictFile=" + good1 + "\r\nvaultPath=" + good1 + "\r\n[passFiles]\r\n1=\r\n", false, "密码错误或压缩包已加密");
                verify("vault-locked", "\r\n" + sealedVault, false, "密码库已锁定，无可用密码");
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        private static void TestPasswordPromptHook()
        {
            var z7 = selectedEngine;
            var zipDir = Path.GetDirectoryName(z7);
            var archive = Path.Combine(FixtureDir, "fixtures", "secret-header.7z");
            var root = Path.GetDirectoryName(TempPath("x"));
            try
            {
                Func<string, ConfigSnapshot> MakeConfig = extra => new ConfigSnapshot("", root,
                    "[set]\r\nzipDir=" + zipDir + "\r\npassProbeEnabled=1\r\n"
                    + "delSource=0\r\ndelWhenHasPass=0\r\ndelIntermediate=0\r\ndelAfterCopy=0\r\nextractPrecheck=0\r\n" + extra);
                const string library = "\r\n[password]\r\n1=wrong-one\r\n2=wrong-two\r\n";

                var out1 = Directory.CreateDirectory(Path.Combine(root, "out1")).FullName;
                var prompts = new List<PasswordPromptRequest>();
                var res = ExtractionService.Extract(new ExtractionRequest
                {
                    Config = MakeConfig(library), SourcePath = archive, OutputDir = out1, SevenZipExe = z7,
                    PasswordPrompt = prompt => { prompts.Add(prompt); return "ArcFlowPass!"; }
                });
                Check("prompt hook called after candidates and extracts",
                    res.Success && File.Exists(Path.Combine(out1, "a.txt")) && prompts.Count == 1
                    && prompts[0].Attempt == 0 && prompts[0].CandidateCount == 2
                    && prompts[0].Archive.EndsWith("secret-header.7z") && !prompts[0].VaultLocked,
                    "success=" + res.Success + " prompts=" + prompts.Count + " err="
                    + string.Join("|", res.Errors.Select(e => e.Message).ToArray()));

                var out2 = Directory.CreateDirectory(Path.Combine(root, "out2")).FullName;
                prompts.Clear();
                var calls = 0;
                res = ExtractionService.Extract(new ExtractionRequest
                {
                    Config = MakeConfig(library), SourcePath = archive, OutputDir = out2, SevenZipExe = z7,
                    PasswordPrompt = prompt =>
                    {
                        prompts.Add(prompt);
                        calls++;
                        return calls == 1 ? "bad-manual" : "ArcFlowPass!";
                    }
                });
                Check("prompt hook retries wrong manual password",
                    res.Success && prompts.Count == 2 && prompts[1].Attempt == 1
                    && prompts[1].LastError.Contains("密码不正确") && File.Exists(Path.Combine(out2, "a.txt")),
                    "success=" + res.Success + " prompts=" + prompts.Count + " err="
                    + string.Join("|", res.Errors.Select(e => e.Message).ToArray()));

                var out3 = Directory.CreateDirectory(Path.Combine(root, "out3")).FullName;
                prompts.Clear();
                res = ExtractionService.Extract(new ExtractionRequest
                {
                    Config = MakeConfig(library), SourcePath = archive, OutputDir = out3, SevenZipExe = z7,
                    PasswordPrompt = prompt => { prompts.Add(prompt); return null; }
                });
                Check("prompt hook cancel records explainable failure",
                    !res.Success && res.Status == "failed" && res.Errors.Count == 1
                    && res.Errors[0].Message == "已取消输入密码" && prompts.Count == 1,
                    "status=" + res.Status + " err=" + string.Join("|", res.Errors.Select(e => e.Message).ToArray()));

                var out4 = Directory.CreateDirectory(Path.Combine(root, "out4")).FullName;
                prompts.Clear();
                calls = 0;
                res = ExtractionService.Extract(new ExtractionRequest
                {
                    Config = MakeConfig(library), SourcePath = archive, OutputDir = out4, SevenZipExe = z7,
                    PasswordPrompt = prompt =>
                    {
                        prompts.Add(prompt);
                        calls++;
                        return calls == 1 ? "still-wrong" : null;
                    }
                });
                Check("prompt hook wrong then cancel explains cancel",
                    !res.Success && res.Errors.Count == 1 && res.Errors[0].Message.Contains("已取消输入密码")
                    && prompts.Count == 2,
                    "err=" + string.Join("|", res.Errors.Select(e => e.Message).ToArray()));

                var out5 = Directory.CreateDirectory(Path.Combine(root, "out5")).FullName;
                res = ExtractionService.Extract(new ExtractionRequest
                {
                    Config = MakeConfig(library), SourcePath = archive, OutputDir = out5, SevenZipExe = z7
                });
                Check("silent request without hook fails without prompting",
                    !res.Success && res.Status == "failed" && res.Errors.Count == 1
                    && res.Errors[0].Message == "密码错误或压缩包已加密",
                    "status=" + res.Status + " err=" + string.Join("|", res.Errors.Select(e => e.Message).ToArray()));

                var salt = new byte[16];
                salt[0] = 3;
                var credential = PasswordVault.Derive("VaultPass123", salt);
                var sealedVault = PasswordVault.Seal("[password]\r\n1=ArcFlowPass!\r\n\r\n[temp]\r\nlastPass=\r\n", credential, "ask");
                var vaultConfig = MakeConfig("\r\n" + sealedVault);

                var out6 = Directory.CreateDirectory(Path.Combine(root, "out6")).FullName;
                res = ExtractionService.Extract(new ExtractionRequest
                {
                    Config = vaultConfig, SourcePath = archive, OutputDir = out6, SevenZipExe = z7
                });
                Check("silent locked vault fails with documented reason",
                    !res.Success && res.Errors.Count == 1 && res.Errors[0].Message == "密码库已锁定，无可用密码",
                    "err=" + string.Join("|", res.Errors.Select(e => e.Message).ToArray()));

                var out7 = Directory.CreateDirectory(Path.Combine(root, "out7")).FullName;
                var unlockCalls = 0;
                var promptCalls = 0;
                res = ExtractionService.Extract(new ExtractionRequest
                {
                    Config = vaultConfig, SourcePath = archive, OutputDir = out7, SevenZipExe = z7,
                    VaultUnlock = request =>
                    {
                        unlockCalls++;
                        return PasswordVault.Unlock(request.Vault, "VaultPass123");
                    },
                    PasswordPrompt = prompt => { promptCalls++; return null; }
                });
                Check("vault unlock hook unlocks library for extraction",
                    res.Success && unlockCalls == 1 && promptCalls == 0 && File.Exists(Path.Combine(out7, "a.txt")),
                    "success=" + res.Success + " unlocks=" + unlockCalls + " prompts=" + promptCalls + " err="
                    + string.Join("|", res.Errors.Select(e => e.Message).ToArray()));

                var out8 = Directory.CreateDirectory(Path.Combine(root, "out8")).FullName;
                unlockCalls = 0;
                promptCalls = 0;
                var lockedPrompt = false;
                res = ExtractionService.Extract(new ExtractionRequest
                {
                    Config = vaultConfig, SourcePath = archive, OutputDir = out8, SevenZipExe = z7,
                    VaultUnlock = request => { unlockCalls++; return null; },
                    PasswordPrompt = prompt => { promptCalls++; lockedPrompt = prompt.VaultLocked; return "ArcFlowPass!"; }
                });
                Check("cancelled vault unlock falls back to manual password",
                    res.Success && unlockCalls == 1 && promptCalls == 1 && lockedPrompt
                    && File.Exists(Path.Combine(out8, "a.txt")),
                    "success=" + res.Success + " unlocks=" + unlockCalls + " prompts=" + promptCalls + " err="
                    + string.Join("|", res.Errors.Select(e => e.Message).ToArray()));

                var out9 = Directory.CreateDirectory(Path.Combine(root, "out9")).FullName;
                promptCalls = 0;
                var noProbeConfig = new ConfigSnapshot(Path.Combine(root, "noprobe.ini"), root,
                    "[set]\r\nzipDir=" + zipDir + "\r\npassProbeEnabled=0\r\n"
                    + "delSource=0\r\ndelWhenHasPass=0\ndelIntermediate=0\ndelAfterCopy=0\nextractPrecheck=0\r\n");
                res = ExtractionService.Extract(new ExtractionRequest
                {
                    Config = noProbeConfig, SourcePath = archive, OutputDir = out9, SevenZipExe = z7,
                    PasswordPrompt = prompt =>
                    {
                        promptCalls++;
                        return prompt.CandidateCount == 0 && prompt.Attempt == 0 ? "ArcFlowPass!" : null;
                    }
                });
                Check("prompt hook still works when pass probing is disabled",
                    res.Success && promptCalls == 1 && File.Exists(Path.Combine(out9, "a.txt")),
                    "success=" + res.Success + " prompts=" + promptCalls + " err="
                    + string.Join("|", res.Errors.Select(e => e.Message).ToArray()));

                var out10 = Directory.CreateDirectory(Path.Combine(root, "out10")).FullName;
                var dict = Path.Combine(root, "pass-extra.txt");
                File.WriteAllText(dict, "wrong-other\r\nArcFlowPass!\r\n", new UTF8Encoding(false));
                promptCalls = 0;
                var extraFileConfig = new ConfigSnapshot(Path.Combine(root, "extrafiles.ini"), root,
                    "[set]\r\nzipDir=" + zipDir + "\r\npassProbeEnabled=1\r\n"
                    + "delSource=0\r\ndelWhenHasPass=0\ndelIntermediate=0\ndelAfterCopy=0\nextractPrecheck=0\r\n"
                    + "[passFiles]\r\n1=" + dict + "\r\n");
                res = ExtractionService.Extract(new ExtractionRequest
                {
                    Config = extraFileConfig, SourcePath = archive, OutputDir = out10, SevenZipExe = z7,
                    PasswordPrompt = prompt => { promptCalls++; return null; }
                });
                Check("extra passFiles candidates are tried before prompting",
                    res.Success && promptCalls == 0 && File.Exists(Path.Combine(out10, "a.txt")),
                    "success=" + res.Success + " prompts=" + promptCalls + " err="
                    + string.Join("|", res.Errors.Select(e => e.Message).ToArray()));

                var saltR = new byte[16];
                saltR[0] = 7;
                var credentialR = PasswordVault.Derive("VaultPass123", saltR);
                var sealedRestart = PasswordVault.Seal(
                    "[password]\r\n1=ArcFlowPass!\r\n\r\n[temp]\r\nlastPass=\r\n", credentialR, "restart");
                var restartConfig = new ConfigSnapshot(Path.Combine(root, "remember.ini"), root,
                    "[set]\r\nzipDir=" + zipDir + "\r\npassProbeEnabled=1\r\n"
                    + "delSource=0\r\ndelWhenHasPass=0\ndelIntermediate=0\ndelAfterCopy=0\nextractPrecheck=0\r\n\r\n"
                    + sealedRestart);
                var restartVault = PasswordVault.Parse(sealedRestart);
                PasswordVaultRemember.Clear();
                Check("remember setup stores restart credential",
                    PasswordVaultRemember.Remember(restartConfig, restartVault, credentialR));
                var out11 = Directory.CreateDirectory(Path.Combine(root, "out11")).FullName;
                res = ExtractionService.Extract(new ExtractionRequest
                {
                    Config = restartConfig, SourcePath = archive, OutputDir = out11, SevenZipExe = z7
                });
                Check("remembered restart credential unlocks extraction without UI",
                    res.Success && File.Exists(Path.Combine(out11, "a.txt")),
                    "success=" + res.Success + " err=" + string.Join("|", res.Errors.Select(e => e.Message).ToArray()));
                PasswordVaultRemember.Clear();
                var out12 = Directory.CreateDirectory(Path.Combine(root, "out12")).FullName;
                res = ExtractionService.Extract(new ExtractionRequest
                {
                    Config = restartConfig, SourcePath = archive, OutputDir = out12, SevenZipExe = z7
                });
                Check("cleared remembered credential leaves restart vault locked",
                    !res.Success && res.Errors.Count == 1 && res.Errors[0].Message == "密码库已锁定，无可用密码",
                    "err=" + string.Join("|", res.Errors.Select(e => e.Message).ToArray()));
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }
    }
}
