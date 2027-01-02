using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Text.RegularExpressions;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Flow;
using ArcFlow.Core.Pipeline;
using ArcFlow.Core.Util;
using ArcFlow.Core.Watch;
using ArcFlow.Settings;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        private static FlowFrameInfo FlowFindFrame(FlowTraceDocument doc, string labelContains)
        {
            if (doc == null) return null;
            foreach (var frame in doc.Frames)
                if ((frame.Label ?? "").Contains(labelContains)) return frame;
            return null;
        }

        private static FlowStepInfo FlowFindStep(FlowTraceDocument doc, string id)
        {
            if (doc == null) return null;
            foreach (var frame in doc.Frames)
                foreach (var step in frame.Steps)
                    if (step.Id == id) return step;
            return null;
        }

        private static FlowFrameInfo FlowFindFrameWithStep(FlowTraceDocument doc, string id)
        {
            if (doc == null) return null;
            foreach (var frame in doc.Frames)
                foreach (var step in frame.Steps)
                    if (step.Id == id) return frame;
            return null;
        }

        private static int FlowCountSteps(FlowTraceDocument doc, string status)
        {
            var count = 0;
            if (doc == null) return 0;
            foreach (var frame in doc.Frames)
                foreach (var step in frame.Steps)
                    if (step.Status == status) count++;
            return count;
        }

        private static string DefaultFlowPath(string kind)
        {
            return Path.Combine(FlowTraceStore.ResolveDataDir(), "flow-" + kind + ".txt");
        }

        private static void DeleteDefaultFlowFiles()
        {
            foreach (var kind in FlowTraceStore.KindList())
            {
                try { File.Delete(DefaultFlowPath(kind)); } catch { }
            }
        }

        private static void TestFlowRepairs()
        {
            var root = Path.GetDirectoryName(TempPath("flow-repairs"));
            try
            {
                FlowConfigGenerationTests(root);
                FlowTraceRoundTripTests();
                FlowFileStoreTests(root);
                FlowExtractionLiveTests(root);
                FlowPreviewTraceTests(root);
                FlowWatchLiveTests(root);
                FlowSettingsHostTests(root);
                TestPipelineChainObserver();
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        }

        private static void FlowConfigGenerationTests(string root)
        {
            var defaults = new ConfigSnapshot(Path.Combine(root, "default.ini"), root, "[set]\r\n");
            var extract = FlowConfigBuilder.Build(FlowTraceStore.ExtractKind, defaults);
            Eq("flow config extract title", FlowTrace.ExtractTitle, extract.Title);
            Eq("flow config extract state", "configured", extract.State);
            Eq("flow config extract stamp", FlowTrace.ConfiguredStamp, extract.Updated);
            Eq("flow config extract frames", 2, extract.Frames.Count);
            Eq("flow config extract root label", "嵌套解压帧", extract.Frames[0].Label);
            Eq("flow config extract final label", "任务收尾帧", extract.Frames[1].Label);
            Eq("flow config extract smart layout enabled", "已启用", FlowFindStep(extract, "layout-smart").Status);
            Eq("flow config extract folder layout disabled", "未启用", FlowFindStep(extract, "layout-folder").Status);
            Eq("flow config extract nested expand disabled", "未启用", FlowFindStep(extract, "nested-expand").Status);
            Eq("flow config extract nested mark disabled", "未启用", FlowFindStep(extract, "nested-mark").Status);
            Eq("flow config extract copy disabled", "未启用", FlowFindStep(extract, "copy-outputs").Status);
            Eq("flow config extract mojibake enabled", "已启用", FlowFindStep(extract, "mojibake-auto").Status);
            Check("flow config extract derives every registered pipeline step",
                ExtractionService.BuildPipeline().RegisteredSteps().All(s => FlowFindStep(extract, s.Id) != null)
                && extract.Frames.SelectMany(f => f.Steps).Select(s => s.Id).Distinct().Count()
                    == ExtractionService.BuildPipeline().RegisteredSteps().Select(s => s.Id).Distinct().Count());

            var switched = new ConfigSnapshot(Path.Combine(root, "switched.ini"), root,
                "[set]\r\nnesting=1\r\nnestingMuilt=1\r\ncopyTo=1\r\ncopyToDir=C:\\out copy\r\ndelAfterCopy=1\r\n" +
                "extractToSameNameFolder=1\r\nembeddedAuto=0\r\nextractPrecheck=0\r\nmojibakeFix=0\r\n" +
                "[excludeExt]\r\n1=tmp\r\n[excludeName]\r\n1=thumbs.db\r\n[deleteExp]\r\n1=^x.*\r\n" +
                "[renameExt]\r\n1=jpg<--->png\r\n[renameName]\r\n1=old<--->new\r\n[renameExp]\r\n1=^a<--->b\r\n");
            var extract2 = FlowConfigBuilder.Build(FlowTraceStore.ExtractKind, switched);
            Check("flow config extract switch changes layout/nesting/copy",
                FlowFindStep(extract2, "layout-folder").Status == "已启用"
                && FlowFindStep(extract2, "layout-smart").Status == "未启用"
                && FlowFindStep(extract2, "layout-direct").Status == "未启用"
                && FlowFindStep(extract2, "nested-expand").Status == "已启用"
                && FlowFindStep(extract2, "nested-mark").Status == "嵌套帧专用"
                && FlowFindStep(extract2, "mojibake-auto").Status == "未启用");
            Check("flow config extract meta reflects switches and rules",
                extract2.Meta.Contains("嵌套 开") && extract2.Meta.Contains("复制 开")
                && extract2.Meta.Contains("排除/删除 3 项") && extract2.Meta.Contains("改名 3 项"),
                extract2.Meta);
            Check("flow config extract details reflect settings",
                FlowFindStep(extract2, "embedded-extract").Detail.Contains("自动识别 关")
                && FlowFindStep(extract2, "embedded-extract").Detail.Contains("预检 关")
                && FlowFindStep(extract2, "output-rules").Detail.Contains("tmp")
                && FlowFindStep(extract2, "output-rules").Detail.Contains("thumbs.db")
                && FlowFindStep(extract2, "output-rules").Detail.Contains("^x.*")
                && FlowFindStep(extract2, "output-final-rename").Detail.Contains("jpg<--->png")
                && FlowFindStep(extract2, "output-final-rename").Detail.Contains("old<--->new")
                && FlowFindStep(extract2, "output-final-rename").Detail.Contains("^a<--->b")
                && FlowFindStep(extract2, "copy-outputs").Detail.Contains("C:\\out copy")
                && FlowFindStep(extract2, "copy-outputs").Detail.Contains("复制后删除原产物：开"),
                "detail mismatch");
            Check("flow config extract switches change enabled steps",
                FlowFindStep(extract, "mojibake-auto").Status == "已启用"
                && FlowFindStep(extract, "mojibake-tool").Status == "已启用"
                && FlowFindStep(extract2, "mojibake-tool").Status == "未启用"
                && FlowFindStep(extract2, "copy-outputs").Status == "已启用"
                && FlowFindStep(extract, "copy-outputs").Status == "未启用",
                "before=" + FlowCountSteps(extract, "已启用") + " after=" + FlowCountSteps(extract2, "已启用"));

            var preview = FlowConfigBuilder.Build(FlowTraceStore.PreviewKind, defaults);
            Eq("flow config preview title", FlowTrace.PreviewTitle, preview.Title);
            Eq("flow config preview frames", 3, preview.Frames.Count);
            Check("flow config preview default enabled",
                FlowFindStep(preview, "preview-connect").Status == "已启用"
                && FlowFindStep(preview, "preview-load").Status == "已启用"
                && FlowFindStep(preview, "preview-node-probe").Status == "已启用"
                && FlowFindStep(preview, "depth-guard").Status == "已启用"
                && FlowFindStep(preview, "direct-expand").Status == "已启用"
                && FlowFindStep(preview, "embedded-expand").Status == "已启用"
                && FlowFindStep(preview, "probe-cleanup").Status == "已启用"
                && FlowFindStep(preview, "preview-close").Status == "已启用"
                && preview.Meta.Contains("自动探测 开") && preview.Meta.Contains("内嵌 开")
                && preview.Meta.Contains("嵌套层上限 30") && preview.Meta.Contains("缓存 开"), preview.Meta);

            var previewOff = new ConfigSnapshot(Path.Combine(root, "preview.ini"), root,
                "[set]\r\npreviewAutoProbe=0\r\npreviewMaxNested=5\r\nembeddedAuto=0\r\npreviewCache=0\r\n" +
                "[excludeExt]\r\n1=log\r\n[renameName]\r\n1=a<--->b\r\n");
            var preview2 = FlowConfigBuilder.Build(FlowTraceStore.PreviewKind, previewOff);
            Check("flow config preview switches update steps and meta",
                FlowFindStep(preview2, "preview-connect").Status == "已启用"
                && FlowFindStep(preview2, "preview-node-probe").Status == "未启用"
                && FlowFindStep(preview2, "direct-expand").Status == "未启用"
                && FlowFindStep(preview2, "embedded-expand").Status == "未启用"
                && preview2.Meta.Contains("自动探测 关") && preview2.Meta.Contains("内嵌 关")
                && preview2.Meta.Contains("嵌套层上限 5") && preview2.Meta.Contains("缓存 关")
                && FlowFindStep(preview2, "preview-load").Detail.Contains("排除/删除 1 项")
                && FlowFindStep(preview2, "preview-load").Detail.Contains("改名 1 项"),
                preview2.Meta);
            var previewEmbeddedOff = new ConfigSnapshot(Path.Combine(root, "preview-embedded.ini"), root,
                "[set]\r\npreviewAutoProbe=1\r\nembeddedAuto=0\r\n");
            var preview3 = FlowConfigBuilder.Build(FlowTraceStore.PreviewKind, previewEmbeddedOff);
            Check("flow config preview embedded switch only disables embedded probe",
                FlowFindStep(preview3, "direct-expand").Status == "已启用"
                && FlowFindStep(preview3, "embedded-expand").Status == "未启用"
                && FlowFindStep(preview3, "preview-node-probe").Status == "已启用");

            var watch = FlowConfigBuilder.Build(FlowTraceStore.WatchKind, defaults);
            Eq("flow config watch title", FlowTrace.WatchTitle, watch.Title);
            Eq("flow config watch frames", 2, watch.Frames.Count);
            Check("flow config watch disabled by default",
                FlowFindStep(watch, "watch-loop").Status == "未启用"
                && FlowFindStep(watch, "watch-scan").Status == "未启用"
                && watch.Meta.Contains("监视 关") && watch.Meta.Contains("自动解压 关")
                && watch.Meta.Contains("通知 开"), watch.Meta);

            var watchOn = new ConfigSnapshot(Path.Combine(root, "watch.ini"), root,
                "[set]\r\nwatchEnabled=1\r\nwatchAuto=1\r\nwatchInterval=7\r\nwatchStable=4\r\n" +
                "watchNotifyEnabled=0\r\nwatchShowChain=0\r\n" +
                "[watchDirs]\r\n1=C:\\dl\r\n2=D:\\dl2\r\n");
            var watch2 = FlowConfigBuilder.Build(FlowTraceStore.WatchKind, watchOn);
            Check("flow config watch auto/notify switches update steps and meta",
                FlowFindStep(watch2, "watch-loop").Status == "已启用"
                && FlowFindStep(watch2, "watch-scan").Status == "已启用"
                && FlowFindStep(watch2, "watch-prompt").Status == "已跳过"
                && watch2.Meta.Contains("监视 开") && watch2.Meta.Contains("自动解压 开")
                && watch2.Meta.Contains("通知 关")
                && FlowFindStep(watch2, "watch-scan").Detail.Contains("2 个目录")
                && FlowFindStep(watch2, "watch-loop").Detail.Contains("7 秒")
                && FlowFindStep(watch2, "watch-stable").Detail.Contains("4 秒"), watch2.Meta);
            var watchManual = new ConfigSnapshot(Path.Combine(root, "watch-manual.ini"), root,
                "[set]\r\nwatchEnabled=1\r\nwatchAuto=0\r\nwatchNotifyEnabled=1\r\nwatchNotifyStartup=0\r\n" +
                "watchNotifyExtractStart=0\r\nwatchNotifyExtractDone=0\r\nwatchShowChain=1\r\n");
            var watch3 = FlowConfigBuilder.Build(FlowTraceStore.WatchKind, watchManual);
            Check("flow config watch manual prompt and chain notify switch",
                FlowFindStep(watch3, "watch-prompt").Status == "已启用"
                && watch3.Meta.Contains("自动解压 关") && watch3.Meta.Contains("通知 开"), watch3.Meta);
            var watchMuted = new ConfigSnapshot(Path.Combine(root, "watch-muted.ini"), root,
                "[set]\r\nwatchEnabled=1\r\nwatchAuto=0\r\nwatchNotifyEnabled=1\r\nwatchNotifyStartup=0\r\n" +
                "watchNotifyExtractStart=0\r\nwatchNotifyExtractDone=0\r\nwatchShowChain=0\r\n");
            Check("flow config watch notification off when all sub-switches off",
                FlowConfigBuilder.Build(FlowTraceStore.WatchKind, watchMuted).Meta.Contains("通知 关"));
        }

        private static void FlowTraceRoundTripTests()
        {
            var doc = new FlowTraceDocument
            {
                Title = "ArcFlow 解压流程", Meta = "输入: a.zip · 已结束",
                State = "done", Updated = "2026-01-02 03:04:05"
            };
            var root = new FlowFrameInfo { Id = "1", Depth = 0, Label = "嵌套解压帧: a.zip", Status = "执行中" };
            root.Steps.Add(new FlowStepInfo { Order = 10, Id = "frame-setup", Status = "完成", Detail = "创建隔离临时目录" });
            root.Steps.Add(new FlowStepInfo { Order = 19, Id = "archive-scan", Status = "执行中", Detail = "含\t制表符\n换行" });
            root.Steps.Add(new FlowStepInfo { Order = 32, Id = "nested-expand", Status = "回溯中", Detail = "嵌套" });
            var nested = new FlowFrameInfo { Id = "2", Depth = 1, Label = "嵌套解压帧: inner.zip", Status = "等待" };
            nested.Steps.Add(new FlowStepInfo { Order = 1, Id = "nested-mark", Status = "日志", Detail = "回溯完成" });
            nested.Steps.Add(new FlowStepInfo { Order = 22, Id = "embedded-extract", Status = "已停止", Detail = "" });
            var final = new FlowFrameInfo { Id = "3", Depth = 0, Label = "任务收尾", Status = "完成" };
            final.Steps.Add(new FlowStepInfo { Order = 110, Id = "copy-outputs", Status = "已跳过", Detail = "复制" });
            doc.Frames.Add(root);
            doc.Frames.Add(nested);
            doc.Frames.Add(final);

            var text = FlowTrace.Format(doc);
            Check("flow trace format lines", text.Contains("title=ArcFlow 解压流程\n")
                && text.Contains("meta=输入: a.zip · 已结束\n") && text.Contains("state=done\n")
                && text.Contains("updated=2026-01-02 03:04:05\n")
                && text.Contains("frame=1\t0\t嵌套解压帧: a.zip\t执行中\n")
                && text.Contains("step=1\t19\tarchive-scan\t执行中\t含 制表符 换行\n"), text);
            var parsed = FlowTrace.Parse(text);
            Eq("flow trace roundtrip title", doc.Title, parsed.Title);
            Eq("flow trace roundtrip meta", doc.Meta, parsed.Meta);
            Eq("flow trace roundtrip state", doc.State, parsed.State);
            Eq("flow trace roundtrip updated", doc.Updated, parsed.Updated);
            Eq("flow trace roundtrip frames", 3, parsed.Frames.Count);
            Eq("flow trace roundtrip frame depth", 1, parsed.Frames[1].Depth);
            Eq("flow trace roundtrip frame label", "嵌套解压帧: inner.zip", parsed.Frames[1].Label);
            Eq("flow trace roundtrip frame status", "等待", parsed.Frames[1].Status);
            Eq("flow trace roundtrip step count", 2, parsed.Frames[1].Steps.Count);
            Eq("flow trace roundtrip step order", 1, parsed.Frames[1].Steps[0].Order);
            Eq("flow trace roundtrip step id", "nested-mark", parsed.Frames[1].Steps[0].Id);
            Eq("flow trace roundtrip step status", "日志", parsed.Frames[1].Steps[0].Status);
            Eq("flow trace roundtrip step detail", "回溯完成", parsed.Frames[1].Steps[0].Detail);
            Eq("flow trace sanitizes tabs/newlines", "含 制表符 换行", parsed.Frames[0].Steps[1].Detail);
            Check("flow trace preserves every status",
                FlowFindStep(parsed, "frame-setup").Status == "完成"
                && FlowFindStep(parsed, "archive-scan").Status == "执行中"
                && FlowFindStep(parsed, "nested-expand").Status == "回溯中"
                && FlowFindStep(parsed, "nested-mark").Status == "日志"
                && FlowFindStep(parsed, "embedded-extract").Status == "已停止"
                && FlowFindStep(parsed, "copy-outputs").Status == "已跳过"
                && parsed.Frames[0].Status == "执行中" && parsed.Frames[1].Status == "等待");
            var stamped = FlowTrace.Format(new FlowTraceDocument { Title = "t", State = "running" }, new DateTime(2026, 2, 3, 4, 5, 6));
            Check("flow trace format stamps current time when updated empty",
                stamped.Contains("updated=2026-02-03 04:05:06\n"));

            var legacy = "\uFEFFtitle=SmartZip 监听流水线\r\nmeta=监听运行中\r\nstate=done\r\n" +
                "updated=2026-01-02 03:04:05\r\nframe=1\t0\t监听主循环\t已完成\r\n" +
                "step=1\t10\twatch-scan\t完成\r\nstep=1\tbad\twatch-wait\t等待\r\n" +
                "step=2\t1\tpreview-close\t已启用\r\nstep=9\t1\tdirect-expand\t完成\textra detail\r\n" +
                "frame=broken\r\nunknown=1\r\nstep=1\t5\ttooShort\r\n";
            var oldDoc = FlowTrace.Parse(legacy);
            Eq("legacy flow title", "SmartZip 监听流水线", oldDoc.Title);
            Eq("legacy flow state", "done", oldDoc.State);
            Eq("legacy flow frame count", 3, oldDoc.Frames.Count);
            Eq("legacy flow missing frame created from step", "2", oldDoc.Frames[1].Id);
            Eq("legacy flow 4-column step detail empty", "", FlowFindStep(oldDoc, "watch-scan").Detail);
            Eq("legacy flow optional detail preserved", "extra detail", FlowFindStep(oldDoc, "direct-expand").Detail);
            Eq("legacy flow malformed order defaults zero", 0, FlowFindStep(oldDoc, "watch-wait").Order);
            Check("legacy flow tolerates malformed lines", FlowFindStep(oldDoc, "tooShort") == null
                && FlowFindStep(oldDoc, "watch-scan").Status == "完成");
            var emptyDoc = FlowTrace.Parse("");
            Check("empty flow parse safe", emptyDoc.Frames.Count == 0 && emptyDoc.Title == "");
        }

        private static void FlowFileStoreTests(string root)
        {
            var dataDir = Path.Combine(root, "flow-store-data");
            var doc = new FlowTraceDocument { Title = "ArcFlow 解压流程", Meta = "输入: x.zip", State = "done" };
            var frame = new FlowFrameInfo { Id = "1", Depth = 0, Label = "嵌套解压帧", Status = "完成" };
            frame.Steps.Add(new FlowStepInfo { Order = 10, Id = "frame-setup", Status = "完成", Detail = "临时目录" });
            doc.Frames.Add(frame);
            Check("flow store writes file atomically", FlowTraceStore.TryWrite(FlowTraceStore.ExtractKind, doc, dataDir));
            var path = Path.Combine(dataDir, "flow-extract.txt");
            Check("flow store path uses data dir", File.Exists(path) && FlowTraceStore.PathFor(FlowTraceStore.ExtractKind, dataDir) == path);
            var readText = FlowTraceStore.ReadAt(FlowTraceStore.ExtractKind, dataDir);
            var parsed = FlowTrace.Parse(readText);
            Check("flow store read back parse", parsed.Title == doc.Title && parsed.State == "done"
                && parsed.Updated.Length == 19 && parsed.Frames.Count == 1
                && parsed.Frames[0].Steps.Count == 1 && parsed.Frames[0].Steps[0].Id == "frame-setup");
            Check("flow store missing read empty", FlowTraceStore.ReadAt(FlowTraceStore.PreviewKind, dataDir) == "");
            var blocker = Path.Combine(root, "flow-store-blocker");
            File.WriteAllText(blocker, "x");
            var failed = FlowTraceStore.TryWriteText(Path.Combine(blocker, "flow-extract.txt"), "x");
            Check("flow store write failure is swallowed", !failed && FlowTraceStore.TryWrite(FlowTraceStore.ExtractKind, doc, blocker) == false);

            var baseLegacy = Path.Combine(root, "base-legacy");
            Directory.CreateDirectory(Path.Combine(baseLegacy, "SmartZip"));
            var legacyText = "title=SmartZip 预览流程\r\nmeta=文件: old.zip\r\nstate=closed\r\nupdated=2025-12-31 23:59:59\r\n" +
                "frame=1\t0\t预览会话\t完成\r\nstep=1\t20\tpreview-load\t完成\r\n";
            File.WriteAllText(Path.Combine(baseLegacy, "SmartZip", "flow-preview.txt"), legacyText, new UTF8Encoding(false));
            Eq("flow store data dir compatibility", PathUtil.DataDir(baseLegacy), FlowTraceStore.ResolveDataDir(baseLegacy));
            Check("flow store reads legacy SmartZip data dir",
                FlowTraceStore.ReadFromBase(baseLegacy, FlowTraceStore.PreviewKind).Contains("SmartZip 预览流程"));
            Directory.CreateDirectory(Path.Combine(baseLegacy, "ArcFlow"));
            Check("flow store falls back to legacy flow file when primary missing",
                FlowTraceStore.ReadFromBase(baseLegacy, FlowTraceStore.PreviewKind).Contains("SmartZip 预览流程"));
            Check("flow store writes primary ArcFlow data dir once present",
                FlowTraceStore.TryWrite(FlowTraceStore.PreviewKind, doc, Path.Combine(baseLegacy, "ArcFlow"))
                && FlowTraceStore.ReadFromBase(baseLegacy, FlowTraceStore.PreviewKind).Contains("ArcFlow 解压流程"));
            var baseUtf16 = Path.Combine(root, "base-utf16");
            Directory.CreateDirectory(Path.Combine(baseUtf16, "SmartZip"));
            File.WriteAllText(Path.Combine(baseUtf16, "SmartZip", "flow-watch.txt"), legacyText, Encoding.Unicode);
            Check("flow store reads UTF-16 legacy flow file",
                FlowTraceStore.ReadFromBase(baseUtf16, "watch").Contains("SmartZip 预览流程"));
        }

        private static void FlowExtractionLiveTests(string root)
        {
            DeleteDefaultFlowFiles();
            // 嵌套解压：验证观察者事件、帧递归、结束时间与用户进度回调并存。
            var nested = new ExtractionFixture("nesting=1\r\n");
            nested.Request.Nesting = true;
            nested.Request.CopyTo = true;
            nested.Write = dir => File.WriteAllText(Path.Combine(dir, nested.Attempts == 1 ? "inner.zip" : "deep.txt"), "test");
            var progressEvents = new List<string>();
            var progress = new ArcFlow.Cli.ExtractionProgress(FlowConfigBuilder.BuildExtraction(nested.Request));
            bool enteredChild = false, returned = false, finalCopy = false;
            nested.Request.Progress = p =>
            {
                progressEvents.Add(p.EventName + ":" + p.StepId);
                progress.Apply(p);
                if (progress.Depth == 1 && progress.FileName == "inner.zip" && progress.States["embedded-extract"] == "执行中")
                    enteredChild = true;
                if (progress.Depth == 1 && progress.States["nested-mark"] == "回溯中") returned = true;
                if (p.Finalizing && progress.Depth == 0 && progress.States["copy-outputs"] == "执行中"
                    && progress.States["nested-expand"] == "已完成") finalCopy = true;
            };
            var nestedResult = nested.Execute();
            progress.Finish(nestedResult);
            Check("progress follows child, real return delegate and parent finalization",
                enteredChild && returned && finalCopy && progress.States["copy-outputs"] == "已完成");
            var extractText = FlowTraceStore.Read(FlowTraceStore.ExtractKind);
            var extractDoc = FlowTrace.Parse(extractText);
            Check("extraction live flow writes structured header",
                extractDoc.Title == FlowTrace.ExtractTitle && extractDoc.State == "done"
                && extractDoc.Meta.Contains("输入: 外层 包.zip") && extractDoc.Meta.Contains("已结束")
                && Regex.IsMatch(extractDoc.Updated, @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$"), extractDoc.Meta);
            Check("extraction live flow records outer/final frames",
                nestedResult.Copies.Count > 0
                && FlowFindFrame(extractDoc, "嵌套解压帧") != null
                && FlowFindFrame(extractDoc, "任务收尾") != null,
                "frames=" + extractDoc.Frames.Count);
            var nestedFrame = extractDoc.Frames.FirstOrDefault(f => f.Depth >= 1 && f.Label.Contains("inner.zip"));
            Check("extraction live flow records nested frame recursion",
                nestedFrame != null && nestedFrame.Label.StartsWith("嵌套解压帧: "),
                nestedFrame == null ? "missing" : nestedFrame.Label);
            Check("extraction live flow maps waiting/down/up/done statuses",
                FlowFindStep(extractDoc, "nested-expand") != null
                && FlowFindStep(extractDoc, "nested-expand").Status == "回溯完成"
                && FlowFindStep(extractDoc, "copy-outputs") != null
                && FlowFindStep(extractDoc, "copy-outputs").Status == "回溯完成"
                && FlowFindStep(extractDoc, "frame-setup").Status == "回溯完成"
                && FlowFindFrame(extractDoc, "任务收尾").Status == "完成"
                && FlowCountSteps(extractDoc, "完成") + FlowCountSteps(extractDoc, "回溯完成") > 0,
                "nested-expand=" + (FlowFindStep(extractDoc, "nested-expand") == null ? "null" : FlowFindStep(extractDoc, "nested-expand").Status));
            Check("extraction live flow keeps user progress observer",
                progressEvents.Contains("run-start:") && progressEvents.Contains("run-done:")
                && progressEvents.Any(e => e.StartsWith("step-down-start:")), "events=" + progressEvents.Count);

            // 取消：仍以 done + updated 收尾，并在 meta 标注已取消。
            var cancelledFixture = new ExtractionFixture();
            cancelledFixture.Request.FallbackMode = "none";
            cancelledFixture.CancelExtract = true;
            cancelledFixture.Execute();
            var cancelledDoc = FlowTrace.Parse(FlowTraceStore.Read(FlowTraceStore.ExtractKind));
            Check("cancelled extraction live flow ends done with updated",
                cancelledDoc.State == "done" && cancelledDoc.Meta.Contains("已取消")
                && Regex.IsMatch(cancelledDoc.Updated, @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$"), cancelledDoc.Meta);
        }

        private static void FlowPreviewTraceTests(string root)
        {
            DeleteDefaultFlowFiles();
            var config = new ConfigSnapshot("", root,
                "[set]\r\npreviewAutoProbe=1\r\nembeddedAuto=1\r\npreviewCache=0\r\n");
            var trace = new PreviewFlowTrace(config, Path.Combine(root, "nested.zip"));
            trace.Loaded(false);
            trace.ProbeStarted();
            var probeId = trace.BeginProbe("inner.zip", 1);
            Check("preview trace registers probe frame", probeId > 0);
            trace.ProbeStep(probeId, "depth-guard", "完成");
            trace.ProbeStep(probeId, "direct-expand", "执行中");
            trace.ProbeStep(probeId, "embedded-expand", "已跳过");
            trace.ProbeStep(probeId, "direct-expand", "完成");
            trace.ProbeStep(probeId, "probe-cleanup", "回溯完成");
            trace.EndProbe(probeId, "完成");
            trace.ProbesCompleted("已检查 1 个候选，展开 1 个压缩包");
            var doc = FlowTrace.Parse(FlowTraceStore.Read(FlowTraceStore.PreviewKind));
            Check("preview trace header/meta/updated",
                doc.Title == FlowTrace.PreviewTitle && doc.State == "done"
                && doc.Meta.Contains("文件: nested.zip") && doc.Meta.Contains("视图: 预计解压结构")
                && doc.Meta.Contains("已检查 1 个候选")
                && Regex.IsMatch(doc.Updated, @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$"), doc.Meta);
            var session = FlowFindFrame(doc, "预览会话");
            Check("preview trace session steps update",
                session != null && session.Status == "完成"
                && FlowFindStep(doc, "preview-connect").Status == "完成"
                && FlowFindStep(doc, "preview-load").Status == "完成"
                && FlowFindStep(doc, "preview-password").Status == "已跳过"
                && FlowFindStep(doc, "preview-probe-plan").Status == "完成"
                && FlowFindStep(doc, "preview-node-probe").Status == "完成"
                && FlowFindStep(doc, "preview-close").Status == "等待");
            var probe = doc.Frames.FirstOrDefault(f => f.Depth >= 1 && f.Label.StartsWith("探测节点:"));
            Check("preview trace nested probe frame and statuses",
                probe != null && probe.Label == "探测节点: inner.zip" && probe.Status == "完成"
                && FlowFindStep(doc, "depth-guard").Status == "完成"
                && FlowFindStep(doc, "direct-expand").Status == "完成"
                && FlowFindStep(doc, "embedded-expand").Status == "已跳过"
                && FlowFindStep(doc, "probe-cleanup").Status == "回溯完成",
                probe == null ? "no probe frame" : probe.Label);
            trace.Close();
            var closed = FlowTrace.Parse(FlowTraceStore.Read(FlowTraceStore.PreviewKind));
            Check("preview trace close records close step",
                closed.State == "done" && closed.Meta.Contains("已关闭")
                && FlowFindStep(closed, "preview-close").Status == "完成");

            DeleteDefaultFlowFiles();
            var failed = new PreviewFlowTrace(config, Path.Combine(root, "locked.zip"));
            failed.Fail("此压缩包已加密，需要密码");
            var failedDoc = FlowTrace.Parse(FlowTraceStore.Read(FlowTraceStore.PreviewKind));
            Check("preview trace failure ends done",
                failedDoc.State == "done" && failedDoc.Meta.Contains("此压缩包已加密")
                && FlowFindStep(failedDoc, "preview-load").Status == "已停止"
                && FlowFindFrame(failedDoc, "预览会话").Status == "提前停止");

            DeleteDefaultFlowFiles();
            var disabled = new PreviewFlowTrace(config, Path.Combine(root, "simple.zip"));
            disabled.Loaded(false);
            disabled.ProbeDisabled("自动探测已关闭");
            var disabledDoc = FlowTrace.Parse(FlowTraceStore.Read(FlowTraceStore.PreviewKind));
            Check("preview trace auto probe off skips probe steps",
                disabledDoc.State == "done" && disabledDoc.Meta.Contains("自动探测已关闭")
                && FlowFindStep(disabledDoc, "preview-probe-plan").Status == "已跳过"
                && FlowFindStep(disabledDoc, "preview-node-probe").Status == "已跳过"
                && FlowFindFrameWithStep(disabledDoc, "preview-node-probe").Depth == 0);
        }

        private static void TestPipelineChainObserver()
        {
            var pipe = new Pipeline<TestCtx, TestFrame>("flow-chain");
            pipe.Add("one", 1, (c, f) => c.Log.Add("run"), null, (c, f) => true);
            var frame = new TestFrame("r");
            var errors = new List<string>();
            pipe.ObserverFault += (name, error) => errors.Add(name);
            var received = new List<string>();
            var broken = PipelineProgress.Observe(p => { throw new InvalidOperationException("broken observer"); });
            var healthy = PipelineProgress.Observe(p =>
            {
                received.Add(p.EventName + ":" + p.StepId);
                throw new InvalidOperationException("healthy observer failure");
            });
            var chain = PipelineProgress.Chain(broken, healthy);
            pipe.Run(new TestCtx(), frame, chain);
            Check("pipeline chain still delivers events after observer failure",
                received.Contains("run-start:") && received.Contains("step-down-start:one")
                && received.Contains("run-done:") && errors.Count > 0,
                "received=" + received.Count + " errors=" + errors.Count);
        }

        private static string WatchFlowZip(string dir, string name)
        {
            var path = Path.Combine(dir, name);
            var header = new byte[22];
            header[0] = 0x50; header[1] = 0x4b; header[2] = 5; header[3] = 6;
            File.WriteAllBytes(path, header);
            return path;
        }

        private static string WatchFlowIni(string dir, string options)
        {
            return "[set]\r\nwatchEnabled=1\r\nwatchInterval=60\r\nwatchStable=3\r\nwatchRecursive=1\r\n" +
                options + "\r\n[watchDirs]\r\n1=" + dir + "\r\n";
        }

        private static void FlowWatchLiveTests(string root)
        {
            DeleteDefaultFlowFiles();
            var dir = Path.Combine(root, "watch-flow-dir");
            Directory.CreateDirectory(dir);
            WatchFlowZip(dir, "watched.zip");
            var data = Path.Combine(root, "watch-flow-data");
            var config = new ConfigSnapshot("", root, WatchFlowIni(dir, "watchAuto=1"));
            var extracts = 0;
            var core = new WatchServiceCore(config, data, "", request =>
            {
                extracts++;
                return new ExtractionResult { Status = "ok", Success = true };
            });
            var now = DateTime.Now;
            core.ScanOnce(now);
            var waitDoc = FlowTrace.Parse(FlowTraceStore.ReadAt(FlowTraceStore.WatchKind, data));
            Check("watch live flow stable wait state",
                waitDoc.Title == FlowTrace.WatchTitle && waitDoc.State == "running"
                && waitDoc.Meta.Contains("等待稳定: watched.zip")
                && FlowFindStep(waitDoc, "watch-scan").Status == "完成"
                && FlowFindStep(waitDoc, "watch-stable").Status == "等待"
                && FlowFindStep(waitDoc, "watch-dispatch").Status == "已跳过", waitDoc.Meta);
            core.ScanOnce(now.AddSeconds(4));
            var doneCycle = FlowTrace.Parse(FlowTraceStore.ReadAt(FlowTraceStore.WatchKind, data));
            Check("watch live flow auto dispatch completes cycle",
                extracts == 1 && doneCycle.Meta.Contains("等待下一次扫描")
                && FlowFindStep(doneCycle, "watch-prompt").Status == "已跳过"
                && FlowFindStep(doneCycle, "watch-dispatch").Status == "完成"
                && FlowFindStep(doneCycle, "watch-after").Status == "完成"
                && FlowFindStep(doneCycle, "watch-cycle-cleanup").Status == "回溯完成",
                "extracts=" + extracts + " meta=" + doneCycle.Meta);
            var cycleFrame = FlowFindFrameWithStep(doneCycle, "watch-scan");
            Check("watch live flow nested cycle frame",
                cycleFrame != null && cycleFrame.Depth == 1 && cycleFrame.Label == "监听扫描周期");

            var manualDir = Path.Combine(root, "watch-flow-manual");
            Directory.CreateDirectory(manualDir);
            WatchFlowZip(manualDir, "manual.zip");
            var manualData = Path.Combine(root, "watch-flow-manual-data");
            var manual = new WatchServiceCore(new ConfigSnapshot("", root,
                WatchFlowIni(manualDir, "watchAuto=0")), manualData, "", r => new ExtractionResult());
            manual.ScanOnce(now);
            manual.ScanOnce(now.AddSeconds(4));
            var manualDoc = FlowTrace.Parse(FlowTraceStore.ReadAt(FlowTraceStore.WatchKind, manualData));
            Check("watch live flow manual prompt path",
                FlowFindStep(manualDoc, "watch-prompt").Status == "完成"
                && FlowFindStep(manualDoc, "watch-dispatch").Status == "已跳过");

            var hostDir = Path.Combine(root, "watch-flow-host");
            Directory.CreateDirectory(hostDir);
            var hostData = Path.Combine(root, "watch-flow-host-data");
            var hostIni = Path.Combine(root, "watch-flow-host.ini");
            var hostIniText = WatchFlowIni(hostDir, "watchAuto=1");
            File.WriteAllText(hostIni, hostIniText, Encoding.UTF8);
            var hostCfg = new ConfigSnapshot(hostIni, root, hostIniText);
            var mutex = @"Local\ArcFlow.Watch.Tests." + Guid.NewGuid().ToString("N");
            WatchServiceHost host = null;
            try
            {
                host = new WatchServiceHost(hostCfg, hostData, "", mutex, false, r => new ExtractionResult { Status = "ok", Success = true });
                Check("watch host starts for flow trace", host.Start());
                Check("watch host writes running flow",
                    SpinWait.SpinUntil(() => FlowTraceStore.ReadAt(FlowTraceStore.WatchKind, hostData).Contains("state=running"), 5000));
                host.Stop();
                var hostDoc = FlowTrace.Parse(FlowTraceStore.ReadAt(FlowTraceStore.WatchKind, hostData));
                Check("watch host stop writes done flow",
                    hostDoc.State == "done" && hostDoc.Meta.Contains("监听已停止")
                    && FlowFindStep(hostDoc, "watch-loop").Status == "完成"
                    && FlowFindStep(hostDoc, "watch-cleanup").Status == "回溯完成"
                    && FlowFindFrame(hostDoc, "监听会话").Status == "已完成"
                    && FlowFindFrame(hostDoc, "监听扫描周期").Status == "已完成"
                    && Regex.IsMatch(hostDoc.Updated, @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$"),
                    "state=" + hostDoc.State + " meta=" + hostDoc.Meta);
            }
            finally
            {
                if (host != null) host.Dispose();
            }
        }

        // Dispose signals the worker asynchronously. A previous preview can still publish
        // its close event after cleanup, so assert against the matching snapshot itself.
        private static FlowTraceDocument WaitForPreviewFlow(string check, string archive, List<string[]> messages, bool closed = false)
        {
            var doc = new FlowTraceDocument();
            var ready = SpinWait.SpinUntil(() =>
            {
                if (!PreviewHasMessage(messages, m => m[0] == "tree")) return false;
                doc = FlowTrace.Parse(FlowTraceStore.Read(FlowTraceStore.PreviewKind));
                return doc.State == "done" && doc.Meta.StartsWith("文件: " + Path.GetFileName(archive) + " · ", StringComparison.Ordinal)
                    && doc.Meta.EndsWith(" · 已关闭", StringComparison.Ordinal) == closed;
            }, closed ? 6000 : 12000);
            Check(check, ready, doc.Meta);
            return doc;
        }

        /// <summary>预览宿主集成测试在 engine 组运行（需要 7-Zip 读取目录/探测内层包）。</summary>
        private static void TestFlowPreviewHostLive()
        {
            var root = Path.GetDirectoryName(TempPath("flow-preview-host"));
            try
            {
                DeleteDefaultFlowFiles();
                var engineDir = Path.GetDirectoryName(selectedEngine);
                var nestedZip = Path.Combine(FixtureDir, "fixtures", "nested.zip");
                var config = new ConfigSnapshot("", root,
                    "[set]\r\nzipDir=" + engineDir + "\r\nnesting=1\r\npreviewAutoProbe=1\r\nembeddedAuto=1\r\npreviewCache=0\r\n");
                var messages = new List<string[]>();
                PreviewStandaloneHost host = null;
                try
                {
                    host = new PreviewStandaloneHost(new[] { nestedZip }, config, 0,
                        action => action(), fields => { lock (messages) messages.Add(fields); });
                    host.SelectArchive(1);
                    var doc = WaitForPreviewFlow("preview live flow waits for load state", nestedZip, messages);
                    Check("preview live flow header and meta",
                        doc.Title == FlowTrace.PreviewTitle && doc.State == "done"
                        && doc.Meta.Contains("文件: nested.zip") && doc.Meta.Contains("视图: 预计解压结构")
                        && Regex.IsMatch(doc.Updated, @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$"), doc.Meta);
                    var session = FlowFindFrame(doc, "预览会话");
                    Check("preview live flow session steps update",
                        session != null && session.Status == "完成"
                        && FlowFindStep(doc, "preview-connect").Status == "完成"
                        && FlowFindStep(doc, "preview-load").Status == "完成"
                        && FlowFindStep(doc, "preview-node-probe").Status == "完成"
                        && FlowFindStep(doc, "preview-close").Status == "等待");
                    var probe = doc.Frames.FirstOrDefault(f => f.Depth >= 1 && f.Label.StartsWith("探测节点:"));
                    Check("preview live flow nested probe frame and statuses",
                        probe != null && FlowFindStep(doc, "depth-guard").Status == "完成"
                        && (FlowFindStep(doc, "direct-expand").Status == "完成" || FlowFindStep(doc, "embedded-expand").Status == "完成")
                        && FlowFindStep(doc, "probe-cleanup").Status == "回溯完成",
                        probe == null ? "no probe frame" : probe.Label);
                    host.Dispose();
                    host = null;
                    var closed = WaitForPreviewFlow("preview live flow closes with done", nestedZip, messages, true);
                    Check("preview close records close step", closed.State == "done"
                        && FlowFindStep(closed, "preview-close").Status == "完成");
                }
                finally
                {
                    if (host != null) host.Dispose();
                }

                DeleteDefaultFlowFiles();
                var sampleZip = Path.Combine(FixtureDir, "fixtures", "sample.zip");
                var noAuto = new ConfigSnapshot("", root,
                    "[set]\r\nzipDir=" + engineDir + "\r\npreviewAutoProbe=0\r\nembeddedAuto=1\r\npreviewCache=0\r\n");
                var offMessages = new List<string[]>();
                PreviewStandaloneHost offHost = null;
                try
                {
                    offHost = new PreviewStandaloneHost(new[] { sampleZip }, noAuto, 0,
                        action => action(), fields => { lock (offMessages) offMessages.Add(fields); });
                    offHost.SelectArchive(1);
                    var offDoc = WaitForPreviewFlow("preview live flow auto probe off completes", sampleZip, offMessages);
                    Check("preview live flow auto probe off skips probe steps",
                        offDoc.Meta.Contains("自动探测已关闭")
                        && FlowFindStep(offDoc, "preview-probe-plan").Status == "已跳过"
                        && FlowFindStep(offDoc, "preview-node-probe").Status == "已跳过"
                        && FlowFindFrameWithStep(offDoc, "preview-node-probe").Depth == 0);
                }
                finally
                {
                    if (offHost != null) offHost.Dispose();
                }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        }

        private static void FlowSettingsHostTests(string root)
        {
            DeleteDefaultFlowFiles();
            var appDir = Path.Combine(root, "flow-settings-app");
            Directory.CreateDirectory(appDir);
            var ini = Path.Combine(appDir, "ArcFlow.ini");
            ConfigService.Open(ini, new ConfigOptions(appDir, true, 174, false));
            var messages = new List<string[]>();
            var host = new SettingsStandaloneHost(appDir, values => { lock (messages) messages.Add(values); }, new MemoryRunKeyStore(),
                () => null, (owner, same, timeout) => false, () => { }, owner => true);
            host.Start();
            string[][] flows;
            lock (messages) flows = messages.Where(m => m[0] == "flow-state").ToArray();
            Check("settings host pushes all three configured flows on start",
                flows.Length >= 3 && new[] { "extract", "preview", "watch" }.All(k => flows.Any(m => m.Length > 2 && m[1] == k))
                && flows.All(m => m.Length > 3 && FlowTrace.Parse(m[2]).State == "configured"
                    && FlowTrace.Parse(m[2]).Title.StartsWith("ArcFlow ")),
                "flows=" + flows.Length);
            var extractFlow = flows.First(m => m[1] == "extract");
            var diskSnapshot = ConfigService.Open(ini, new ConfigOptions(appDir, true, 174, false)).Snapshot();
            var expectedExtract = FlowTrace.Format(FlowConfigBuilder.Build(FlowTraceStore.ExtractKind, diskSnapshot));
            Check("settings host configured extract flow parses into UI frames",
                extractFlow[2] == expectedExtract
                && FlowTrace.Parse(extractFlow[2]).Frames.Count == 2
                && FlowFindStep(FlowTrace.Parse(extractFlow[2]), "nested-expand") != null
                && FlowFindStep(FlowTrace.Parse(extractFlow[2]), "frame-setup").Status == "已启用");

            // 运行时文件变化后宿主推送 live 文本。
            var live = new FlowTraceDocument { Title = "ArcFlow 解压流程", Meta = "输入: live.zip", State = "running" };
            var liveFrame = new FlowFrameInfo { Id = "1", Depth = 0, Label = "嵌套解压帧: live.zip", Status = "执行中" };
            liveFrame.Steps.Add(new FlowStepInfo { Order = 10, Id = "frame-setup", Status = "执行中", Detail = "临时目录" });
            live.Frames.Add(liveFrame);
            live.Updated = "2026-01-02 03:04:05";
            var livePath = DefaultFlowPath(FlowTraceStore.ExtractKind);
            Directory.CreateDirectory(Path.GetDirectoryName(livePath));
            FlowTraceStore.TryWriteText(livePath, FlowTrace.Format(live));
            int before;
            lock (messages) before = messages.Count;
            host.RefreshFlowState(false);
            string[] liveMessage;
            lock (messages) liveMessage = messages.Skip(before).FirstOrDefault(m => m[0] == "flow-state" && m[1] == "extract");
            Check("settings host pushes changed live run state",
                liveMessage != null && liveMessage.Length > 3 && liveMessage[3].Contains("live.zip")
                && FlowTrace.Parse(liveMessage[3]).State == "running"
                && FlowFindStep(FlowTrace.Parse(liveMessage[3]), "frame-setup").Status == "执行中");

            var saveId = Guid.NewGuid().ToString("N");
            var request = new SettingsSaveRequest(saveId,
                new Dictionary<string, string> { { "nesting", "1" }, { "copyTo", "1" }, { "copyToDir", "C:\\flow-copy" } },
                new Dictionary<string, string[]>());
            host.HandleUiMessage(request.Encode());
            string[] updatedFlow = null;
            lock (messages)
                updatedFlow = messages.LastOrDefault(m => m[0] == "flow-state" && m[1] == "extract"
                    && m[2].Contains("嵌套 开") && m[2].Contains("复制 开"));
            Check("settings host recomputes configured flow after save",
                updatedFlow != null && FlowFindStep(FlowTrace.Parse(updatedFlow[2]), "nested-expand").Status == "已启用"
                && FlowFindStep(FlowTrace.Parse(updatedFlow[2]), "copy-outputs").Status == "已启用",
                updatedFlow == null ? "missing" : updatedFlow[2].Split('\n')[1]);
            var watchField = typeof(SettingsStandaloneHost).GetField("watchWork", BindingFlags.NonPublic | BindingFlags.Instance);
            if (watchField != null)
            {
                var task = watchField.GetValue(host) as System.Threading.Tasks.Task;
                if (task != null) task.Wait(3000);
            }
        }
    }
}
