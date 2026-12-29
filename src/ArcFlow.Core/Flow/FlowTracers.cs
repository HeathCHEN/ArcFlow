using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Pipeline;

namespace ArcFlow.Core.Flow
{
    /// <summary>
    /// 解压任务的实时轨迹观察者：每个任务上下文创建独立实例，
    /// 把 Pipeline 的帧栈/步骤事件映射到 flow-extract.txt。
    /// 所有异常在内部吞掉，不影响解压主流程。
    /// </summary>
    public sealed class ExtractionFlowTrace : IPipelineObserver
    {
        private sealed class FrameComparer : IEqualityComparer<PipelineFrame>
        {
            internal static readonly FrameComparer Instance = new FrameComparer();
            public bool Equals(PipelineFrame x, PipelineFrame y) { return ReferenceEquals(x, y); }
            public int GetHashCode(PipelineFrame obj) { return RuntimeHelpers.GetHashCode(obj); }
        }

        private readonly object gate = new object();
        private readonly FlowTraceDocument doc = new FlowTraceDocument();
        private readonly Dictionary<PipelineFrame, FlowFrameInfo> frames =
            new Dictionary<PipelineFrame, FlowFrameInfo>(FrameComparer.Instance);
        private readonly Dictionary<string, int> orders = new Dictionary<string, int>(StringComparer.Ordinal);
        private int nextFrame;
        private bool ended;

        public ExtractionFlowTrace(string meta, IEnumerable<FlowStepSpec> steps)
        {
            try
            {
                doc.Title = FlowTrace.ExtractTitle;
                doc.Meta = String.IsNullOrEmpty(meta) ? "准备解压" : meta;
                doc.State = "running";
                if (steps != null)
                    foreach (var spec in steps)
                        if (spec != null && !orders.ContainsKey(spec.Id)) orders[spec.Id] = spec.Order;
                lock (gate) WriteLocked();
            }
            catch { }
        }

        public void Steps(PipelineFrame frame, IList<string> ids)
        {
            try
            {
                if (frame == null) return;
                lock (gate)
                {
                    if (ended) return;
                    var entry = GetOrCreateFrameLocked(frame);
                    if (ids != null)
                    {
                        foreach (var id in ids)
                        {
                            if (String.IsNullOrEmpty(id) || FindStep(entry, id) != null) continue;
                            entry.Steps.Add(new FlowStepInfo { Order = OrderOf(id), Id = id, Status = "等待" });
                        }
                    }
                    WriteLocked();
                }
            }
            catch { }
        }

        public void Event(string eventName, PipelineFrame frame, PipelineStepMarker step)
        {
            try
            {
                if (eventName == "run-start" || eventName == "run-done") return;
                if (frame == null) return;
                lock (gate)
                {
                    if (ended) return;
                    var entry = GetOrCreateFrameLocked(frame);
                    var stepId = step == null ? "" : (step.Id ?? "");
                    var order = step == null ? OrderOf(stepId) : step.Order;
                    if (eventName == "step-down-start")
                    {
                        entry.Status = "执行中";
                        SetStepStatus(entry, stepId, order, "执行中");
                    }
                    else if (eventName == "step-down-done")
                        SetStepStatus(entry, stepId, order, "完成");
                    else if (eventName == "frame-stop")
                    {
                        entry.Status = "提前停止（收尾中）";
                        SetStepStatus(entry, stepId, order, "已停止");
                    }
                    else if (eventName == "step-up-start")
                    {
                        entry.Status = "回溯中";
                        SetStepStatus(entry, stepId, order, "回溯中");
                    }
                    else if (eventName == "step-up-done")
                        SetStepStatus(entry, stepId, order, "回溯完成");
                    else if (eventName == "frame-done")
                        entry.Status = "完成";
                    else
                        return;
                    WriteLocked();
                }
            }
            catch { }
        }

        public void End(bool cancelled = false)
        {
            try
            {
                lock (gate)
                {
                    if (ended) return;
                    ended = true;
                    doc.State = "done";
                    doc.Meta = (doc.Meta ?? "") + (cancelled ? " · 已取消" : " · 已结束");
                    WriteLocked();
                }
            }
            catch { }
        }

        private FlowFrameInfo GetOrCreateFrameLocked(PipelineFrame frame)
        {
            FlowFrameInfo entry;
            if (frames.TryGetValue(frame, out entry)) return entry;
            nextFrame++;
            var label = "流程帧";
            var depth = 0;
            var extract = frame as ExtractionFrameContext;
            if (extract != null)
            {
                depth = extract.NestingDepth;
                if (extract.IsFinalize) label = "任务收尾";
                else
                {
                    var name = extract.Archive ?? "";
                    if (name != "") name = Path.GetFileName(name);
                    label = "嵌套解压帧" + (name != "" ? ": " + name : "");
                }
            }
            else if (!String.IsNullOrEmpty(frame.ProgressLabel))
            {
                label = frame.ProgressLabel;
            }
            entry = new FlowFrameInfo
            {
                Id = nextFrame.ToString(CultureInfo.InvariantCulture),
                Depth = depth,
                Label = label,
                Status = "等待"
            };
            frames[frame] = entry;
            doc.Frames.Add(entry);
            return entry;
        }

        private static FlowStepInfo FindStep(FlowFrameInfo frame, string id)
        {
            if (frame == null || String.IsNullOrEmpty(id)) return null;
            foreach (var step in frame.Steps)
                if (step.Id == id) return step;
            return null;
        }

        private void SetStepStatus(FlowFrameInfo frame, string id, int order, string status)
        {
            if (String.IsNullOrEmpty(id)) return;
            var step = FindStep(frame, id);
            if (step == null)
            {
                step = new FlowStepInfo { Order = order > 0 ? order : OrderOf(id), Id = id, Status = status };
                frame.Steps.Add(step);
                return;
            }
            step.Status = status;
            if (order > 0) step.Order = order;
        }

        private int OrderOf(string id)
        {
            int order;
            return !String.IsNullOrEmpty(id) && orders.TryGetValue(id, out order) ? order : 0;
        }

        private void WriteLocked()
        {
            FlowTraceStore.TryWrite(FlowTraceStore.ExtractKind, doc, null);
        }
    }

    /// <summary>
    /// 预览会话/探测节点的实时轨迹：每个预览宿主实例串行持有当前会话状态，
    /// 写入 flow-preview.txt；写入失败不影响预览操作。
    /// </summary>
    public sealed class PreviewFlowTrace
    {
        private readonly object gate = new object();
        private readonly FlowTraceDocument doc = new FlowTraceDocument();
        private readonly ConfigSnapshot config;
        private readonly Dictionary<string, FlowStepInfo> sessionSteps = new Dictionary<string, FlowStepInfo>(StringComparer.Ordinal);
        private readonly Dictionary<int, FlowFrameInfo> probeFrames = new Dictionary<int, FlowFrameInfo>();
        private readonly Dictionary<int, Dictionary<string, FlowStepInfo>> probeSteps =
            new Dictionary<int, Dictionary<string, FlowStepInfo>>();
        private readonly FlowFrameInfo sessionFrame;
        private readonly string baseMeta;
        private int nextFrame = 1;
        private bool closed;

        public PreviewFlowTrace(ConfigSnapshot config, string archivePath)
        {
            try
            {
                this.config = config ?? new ConfigSnapshot("", "", "");
                var name = String.IsNullOrEmpty(archivePath) ? "预览" : Path.GetFileName(archivePath);
                baseMeta = "文件: " + name + " · 视图: 预计解压结构";
                doc.Title = FlowTrace.PreviewTitle;
                doc.Meta = baseMeta;
                doc.State = "running";
                sessionFrame = new FlowFrameInfo { Id = "1", Depth = 0, Label = "预览会话", Status = "运行中" };
                doc.Frames.Add(sessionFrame);
                foreach (var spec in PreviewFlowSpec.SessionSteps())
                {
                    var step = new FlowStepInfo
                    {
                        Order = spec.Order, Id = spec.Id, Status = "等待",
                        Detail = PreviewFlowSpec.Detail(spec.Id, this.config)
                    };
                    sessionSteps[step.Id] = step;
                    sessionFrame.Steps.Add(step);
                }
                SetSessionStepLocked("preview-connect", "完成");
                SetSessionStepLocked("preview-load", "执行中");
                lock (gate) WriteLocked();
            }
            catch { }
        }

        public void Step(string id, string status)
        {
            try
            {
                lock (gate)
                {
                    if (closed) return;
                    SetSessionStepLocked(id, status);
                    WriteLocked();
                }
            }
            catch { }
        }

        public void Loaded(bool encrypted)
        {
            try
            {
                lock (gate)
                {
                    if (closed) return;
                    SetSessionStepLocked("preview-load", "完成");
                    SetSessionStepLocked("preview-password", encrypted ? "完成" : "已跳过");
                    WriteLocked();
                }
            }
            catch { }
        }

        public void ProbeStarted()
        {
            try
            {
                lock (gate)
                {
                    if (closed) return;
                    SetSessionStepLocked("preview-probe-plan", "完成");
                    SetSessionStepLocked("preview-node-probe", "执行中");
                    WriteLocked();
                }
            }
            catch { }
        }

        public void ProbeDisabled(string reason)
        {
            try
            {
                lock (gate)
                {
                    if (closed) return;
                    SetSessionStepLocked("preview-probe-plan", "已跳过");
                    SetSessionStepLocked("preview-node-probe", "已跳过");
                    sessionFrame.Status = "完成";
                    doc.State = "done";
                    doc.Meta = baseMeta + (String.IsNullOrEmpty(reason) ? "" : " · " + reason);
                    WriteLocked();
                }
            }
            catch { }
        }

        public void ProbesCompleted(string note)
        {
            try
            {
                lock (gate)
                {
                    if (closed) return;
                    SetSessionStepLocked("preview-node-probe", "完成");
                    sessionFrame.Status = "完成";
                    doc.State = "done";
                    doc.Meta = baseMeta + (String.IsNullOrEmpty(note) ? "" : " · " + note);
                    WriteLocked();
                }
            }
            catch { }
        }

        public void Fail(string reason)
        {
            try
            {
                lock (gate)
                {
                    if (closed) return;
                    var load = FindSessionStep("preview-load");
                    if (load != null && (load.Status == "执行中" || load.Status == "等待")) load.Status = "已停止";
                    if (sessionFrame.Status == "运行中") sessionFrame.Status = "提前停止";
                    doc.State = "done";
                    doc.Meta = baseMeta + (String.IsNullOrEmpty(reason) ? "" : " · " + reason);
                    WriteLocked();
                }
            }
            catch { }
        }

        public void ResumeForManualProbe()
        {
            try
            {
                lock (gate)
                {
                    if (closed) return;
                    doc.State = "running";
                    sessionFrame.Status = "运行中";
                    SetSessionStepLocked("preview-node-probe", "执行中");
                    WriteLocked();
                }
            }
            catch { }
        }

        public void EndManualProbe(string note)
        {
            try
            {
                lock (gate)
                {
                    if (closed) return;
                    SetSessionStepLocked("preview-node-probe", "完成");
                    sessionFrame.Status = "完成";
                    doc.State = "done";
                    doc.Meta = baseMeta + (String.IsNullOrEmpty(note) ? "" : " · " + note);
                    WriteLocked();
                }
            }
            catch { }
        }

        public int BeginProbe(string label, int depth)
        {
            try
            {
                lock (gate)
                {
                    if (closed) return 0;
                    nextFrame++;
                    var frame = new FlowFrameInfo
                    {
                        Id = nextFrame.ToString(CultureInfo.InvariantCulture),
                        Depth = Math.Max(1, Math.Min(8, depth)),
                        Label = "探测节点: " + (String.IsNullOrEmpty(label) ? "预览探测" : label),
                        Status = "检查中"
                    };
                    var map = new Dictionary<string, FlowStepInfo>(StringComparer.Ordinal);
                    foreach (var spec in PreviewFlowSpec.ProbeSteps())
                    {
                        var step = new FlowStepInfo
                        {
                            Order = spec.Order, Id = spec.Id, Status = "等待",
                            Detail = PreviewFlowSpec.Detail(spec.Id, config)
                        };
                        map[step.Id] = step;
                        frame.Steps.Add(step);
                    }
                    probeFrames[nextFrame] = frame;
                    probeSteps[nextFrame] = map;
                    doc.Frames.Add(frame);
                    doc.State = "running";
                    WriteLocked();
                    return nextFrame;
                }
            }
            catch { return 0; }
        }

        public void ProbeStep(int probeId, string id, string status)
        {
            try
            {
                lock (gate)
                {
                    if (closed) return;
                    Dictionary<string, FlowStepInfo> map;
                    FlowStepInfo step;
                    if (!probeSteps.TryGetValue(probeId, out map) || !map.TryGetValue(id ?? "", out step)) return;
                    step.Status = status ?? "";
                    WriteLocked();
                }
            }
            catch { }
        }

        public void EndProbe(int probeId, string frameStatus)
        {
            try
            {
                lock (gate)
                {
                    if (closed) return;
                    FlowFrameInfo frame;
                    if (!probeFrames.TryGetValue(probeId, out frame)) return;
                    frame.Status = String.IsNullOrEmpty(frameStatus) ? "完成" : frameStatus;
                    WriteLocked();
                }
            }
            catch { }
        }

        public void Close()
        {
            try
            {
                lock (gate)
                {
                    if (closed) return;
                    closed = true;
                    SetSessionStepLocked("preview-close", "完成");
                    sessionFrame.Status = "完成";
                    doc.State = "done";
                    doc.Meta = baseMeta + " · 已关闭";
                    WriteLocked();
                }
            }
            catch { }
        }

        private FlowStepInfo FindSessionStep(string id)
        {
            FlowStepInfo step;
            return !String.IsNullOrEmpty(id) && sessionSteps.TryGetValue(id, out step) ? step : null;
        }

        private void SetSessionStepLocked(string id, string status)
        {
            var step = FindSessionStep(id);
            if (step != null) step.Status = status ?? "";
        }

        private void WriteLocked()
        {
            FlowTraceStore.TryWrite(FlowTraceStore.PreviewKind, doc, null);
        }
    }

    /// <summary>
    /// 监听进程的实时轨迹：每个 WatchServiceCore 实例持有，写入该实例数据目录的 flow-watch.txt。
    /// 步骤来自 WatchFlowSpec 注册表，运行/等待/完成/跳过状态随实际阶段更新。
    /// </summary>
    public sealed class WatchFlowTrace
    {
        private readonly object gate = new object();
        private readonly string dataDir;
        private readonly FlowTraceDocument doc = new FlowTraceDocument();
        private readonly Dictionary<string, FlowStepInfo> steps = new Dictionary<string, FlowStepInfo>(StringComparer.Ordinal);
        private FlowFrameInfo sessionFrame;
        private FlowFrameInfo cycleFrame;
        private bool started;
        private bool stopped;

        public WatchFlowTrace(string dataDir = null)
        {
            this.dataDir = dataDir;
        }

        public void Begin(ConfigSnapshot config)
        {
            try
            {
                lock (gate) ResetLocked(config);
            }
            catch { }
        }

        public void EnsureStarted(ConfigSnapshot config)
        {
            try
            {
                lock (gate)
                {
                    if (started || stopped) return;
                    ResetLocked(config);
                }
            }
            catch { }
        }

        public void SetStep(string id, string status)
        {
            try
            {
                lock (gate)
                {
                    if (!started) return;
                    FlowStepInfo step;
                    if (String.IsNullOrEmpty(id) || !steps.TryGetValue(id, out step)) return;
                    step.Status = status ?? "";
                    if (sessionFrame != null && sessionFrame.Steps.Contains(step))
                    {
                        if (sessionFrame.Status == "等待" || sessionFrame.Status == "已完成") sessionFrame.Status = "运行中";
                    }
                    else if (cycleFrame != null && cycleFrame.Steps.Contains(step))
                    {
                        if (cycleFrame.Status == "等待") cycleFrame.Status = "运行中";
                    }
                    if (!stopped) doc.State = "running";
                    WriteLocked();
                }
            }
            catch { }
        }

        public void SetMeta(string text)
        {
            try
            {
                lock (gate)
                {
                    if (!started || stopped) return;
                    doc.Meta = text ?? "";
                    WriteLocked();
                }
            }
            catch { }
        }

        public string StatusOf(string id)
        {
            lock (gate)
            {
                FlowStepInfo step;
                return !String.IsNullOrEmpty(id) && steps.TryGetValue(id, out step) ? step.Status : "";
            }
        }

        public void Stop(string reason)
        {
            try
            {
                lock (gate)
                {
                    if (!started || stopped) return;
                    stopped = true;
                    doc.State = "done";
                    doc.Meta = String.IsNullOrEmpty(reason) ? "监听已停止" : reason;
                    if (sessionFrame != null) sessionFrame.Status = "已完成";
                    if (cycleFrame != null) cycleFrame.Status = "已完成";
                    WriteLocked();
                }
            }
            catch { }
        }

        private void ResetLocked(ConfigSnapshot config)
        {
            config = config ?? new ConfigSnapshot("", "", "");
            doc.Frames.Clear();
            steps.Clear();
            stopped = false;
            doc.Title = FlowTrace.WatchTitle;
            doc.Meta = "监听运行中";
            doc.State = "running";
            sessionFrame = new FlowFrameInfo { Id = "1", Depth = 0, Label = "监听会话", Status = "运行中" };
            cycleFrame = new FlowFrameInfo { Id = "2", Depth = 1, Label = "监听扫描周期", Status = "等待" };
            foreach (var spec in WatchFlowSpec.SessionSteps())
                AddStepLocked(sessionFrame, spec, config);
            foreach (var spec in WatchFlowSpec.CycleSteps())
                AddStepLocked(cycleFrame, spec, config);
            doc.Frames.Add(sessionFrame);
            doc.Frames.Add(cycleFrame);
            started = true;
            WriteLocked();
        }

        private void AddStepLocked(FlowFrameInfo frame, FlowStepSpec spec, ConfigSnapshot config)
        {
            var step = new FlowStepInfo
            {
                Order = spec.Order, Id = spec.Id, Status = "等待",
                Detail = WatchFlowSpec.Detail(spec.Id, config)
            };
            frame.Steps.Add(step);
            steps[step.Id] = step;
        }

        private void WriteLocked()
        {
            FlowTraceStore.TryWrite(FlowTraceStore.WatchKind, doc, dataDir);
        }
    }
}
