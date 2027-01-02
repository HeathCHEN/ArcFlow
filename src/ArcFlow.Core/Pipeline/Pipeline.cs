using System;
using System.Collections.Generic;

namespace ArcFlow.Core.Pipeline
{
    /// <summary>步骤注册 + 洋葱回溯 + 显式帧栈执行器（SmartZip 4.16 modules/Pipeline.ahk 迁移）。</summary>
    public class PipelineFrame
    {
        internal string ProgressLabel = "";
        private static long nextId;
        internal readonly long ProgressId = System.Threading.Interlocked.Increment(ref nextId);
        internal virtual int ProgressDepth { get { return 0; } }
        internal virtual bool ProgressFinal { get { return false; } }
        internal virtual bool ProgressEmpty { get { return false; } }
        public List<PipelineFrame> Children = new List<PipelineFrame>();
        public bool Stop;
    }

    public sealed class PipelineStep<TCtx, TFrame> where TFrame : PipelineFrame
    {
        public string Id = "";
        public int Order;
        public Action<TCtx, TFrame> Down;
        public Action<TCtx, TFrame> Up;
        public Func<TCtx, TFrame, bool> When;
    }

    // Compatibility hook for trusted callers that need the concrete frame.
    // Progress consumers should use PipelineProgress.Observe instead.
    public interface IPipelineObserver
    {
        void Event(string eventName, PipelineFrame frame, PipelineStepMarker step);
        void Steps(PipelineFrame frame, IList<string> stepIds);
    }

    public sealed class PipelineProgress
    {
        public readonly string EventName;
        public readonly string StepId;
        public readonly string FrameLabel;
        public readonly bool Stopped;
        public readonly long FrameId;
        public readonly int Depth;
        public readonly bool Finalizing;
        public readonly bool EmptySuccess;
        public readonly bool HasReturn;
        public readonly IList<string> StepIds;
        public int Percent { get; private set; }
        public long Bytes { get; private set; }
        public long TotalBytes { get; private set; }
        public string CurrentFile { get; private set; }
        public long ElapsedMs { get; private set; }

        internal static PipelineProgress Transfer(PipelineFrame frame, int percent, long bytes, long total, string file, long elapsed)
        {
            return new PipelineProgress("transfer", frame, "", null) {
                Percent = percent, Bytes = bytes, TotalBytes = total, CurrentFile = file, ElapsedMs = elapsed
            };
        }
        private static readonly IList<string> Empty = Array.AsReadOnly(new string[0]);

        private PipelineProgress(string name, PipelineFrame frame, string id, IList<string> ids, bool hasReturn = false)
        {
            EventName = name;
            StepId = id ?? "";
            FrameLabel = frame == null ? "" : frame.ProgressLabel;
            Stopped = frame != null && frame.Stop;
            FrameId = frame == null ? 0 : frame.ProgressId;
            Depth = frame == null ? 0 : frame.ProgressDepth;
            Finalizing = frame != null && frame.ProgressFinal;
            EmptySuccess = frame != null && frame.ProgressEmpty;
            HasReturn = hasReturn;
            StepIds = ids == null ? Empty : new List<string>(ids).AsReadOnly();
        }

        public static IPipelineObserver Observe(Action<PipelineProgress> publish)
        {
            return publish == null ? null : new SnapshotObserver(publish);
        }

        /// <summary>发布一个不属于 pipeline 步骤生命周期、但沿同一进度通道传递的明确事件。</summary>
        public static PipelineProgress Mark(string eventName, PipelineFrame frame = null, string stepId = "")
        {
            if (string.IsNullOrEmpty(eventName)) throw new ArgumentException("eventName");
            return new PipelineProgress(eventName, frame, stepId, null);
        }

        /// <summary>把多个观察者组合成一个；任一观察者失败不影响其余观察者收到事件。</summary>
        public static IPipelineObserver Chain(params IPipelineObserver[] observers)
        {
            var list = new List<IPipelineObserver>();
            if (observers != null)
                foreach (var observer in observers)
                    if (observer != null) list.Add(observer);
            if (list.Count == 0) return null;
            if (list.Count == 1) return list[0];
            return new ChainObserver(list);
        }

        private sealed class ChainObserver : IPipelineObserver
        {
            private readonly List<IPipelineObserver> observers;
            internal ChainObserver(List<IPipelineObserver> observers) { this.observers = observers; }
            public void Event(string name, PipelineFrame frame, PipelineStepMarker step)
            {
                Exception first = null;
                foreach (var observer in observers)
                {
                    try { observer.Event(name, frame, step); }
                    catch (Exception ex) { if (first == null) first = ex; }
                }
                if (first != null) throw first;
            }
            public void Steps(PipelineFrame frame, IList<string> ids)
            {
                Exception first = null;
                foreach (var observer in observers)
                {
                    try { observer.Steps(frame, ids); }
                    catch (Exception ex) { if (first == null) first = ex; }
                }
                if (first != null) throw first;
            }
        }

        private sealed class SnapshotObserver : IPipelineObserver
        {
            private readonly Action<PipelineProgress> publish;
            internal SnapshotObserver(Action<PipelineProgress> publish) { this.publish = publish; }
            public void Event(string name, PipelineFrame frame, PipelineStepMarker step)
            {
                publish(new PipelineProgress(name, frame, step == null ? null : step.Id, null, step != null && step.HasReturn));
            }
            public void Steps(PipelineFrame frame, IList<string> ids)
            {
                publish(new PipelineProgress("frame-steps", frame, null, ids));
            }
        }
    }

    public sealed class PipelineStepMarker
    {
        internal bool HasReturn;
        public string Id = "";
        public int Order;
        public PipelineStepMarker(string id, int order) { Id = id; Order = order; }
    }

    public sealed class Pipeline<TCtx, TFrame> where TFrame : PipelineFrame
    {
        private readonly List<PipelineStep<TCtx, TFrame>> steps = new List<PipelineStep<TCtx, TFrame>>();
        public string Name { get; private set; }

        public Pipeline(string name = "")
        {
            Name = name ?? "";
        }

        public Pipeline<TCtx, TFrame> Add(string id, int order, Action<TCtx, TFrame> down = null, Action<TCtx, TFrame> up = null, Func<TCtx, TFrame, bool> when = null)
        {
            steps.Add(new PipelineStep<TCtx, TFrame> { Id = id ?? "", Order = order, Down = down, Up = up, When = when });
            return this;
        }

        public List<PipelineStep<TCtx, TFrame>> ActiveSteps(TCtx ctx, TFrame frame)
        {
            // Keep the old query signature without handing out the registered delegates' slots.
            return SelectSteps(ctx, frame).ConvertAll(s => new PipelineStep<TCtx, TFrame>
            {
                Id = s.Id, Order = s.Order, Down = s.Down, Up = s.Up, When = s.When
            });
        }

        /// <summary>返回全部注册步骤的独立副本（不暴露内部列表）。</summary>
        public List<PipelineStep<TCtx, TFrame>> RegisteredSteps()
        {
            return steps.ConvertAll(s => new PipelineStep<TCtx, TFrame>
            {
                Id = s.Id, Order = s.Order, Down = s.Down, Up = s.Up, When = s.When
            });
        }

        // Preserve eager, reverse push-order selection. Predicates must only inspect
        // inputs fixed before the sibling group is pushed, never earlier siblings' results.
        private List<PipelineStep<TCtx, TFrame>> SelectSteps(TCtx ctx, TFrame frame)
        {
            var list = new List<PipelineStep<TCtx, TFrame>>();
            foreach (var step in steps)
            {
                if (step.When != null && !step.When(ctx, frame)) continue;
                list.Add(step);
            }
            // 稳定插入排序（与 AHK 实现一致，同 order 保持注册顺序）。
            for (var i = 1; i < list.Count; i++)
            {
                var cur = list[i];
                var j = i - 1;
                while (j >= 0 && list[j].Order > cur.Order)
                {
                    list[j + 1] = list[j];
                    j--;
                }
                list[j + 1] = cur;
            }
            return list;
        }

        private enum Phase { Enter, Children, Leave }

        private sealed class RunNode
        {
            public TFrame Frame;
            public List<PipelineStep<TCtx, TFrame>> Steps;
            public int Index;
            public Phase Phase;
            public List<PipelineStep<TCtx, TFrame>> Entered = new List<PipelineStep<TCtx, TFrame>>();
        }

        public void Run(TCtx ctx, TFrame root)
        {
            Run(ctx, root == null ? new TFrame[0] : new[] { root }, null);
        }

        public void Run(TCtx ctx, TFrame root, IPipelineObserver observer)
        {
            Run(ctx, root == null ? new TFrame[0] : new[] { root }, observer);
        }

        public void Run(TCtx ctx, IEnumerable<TFrame> roots, IPipelineObserver observer = null)
        {
            var rootList = new List<TFrame>();
            if (roots != null)
                foreach (var r in roots) if (r != null) rootList.Add(r);
            Trace(observer, "run-start", null, null);
            var stack = new List<RunNode>();
            for (var idx = rootList.Count - 1; idx >= 0; idx--)
                stack.Add(NewNode(ctx, rootList[idx], observer));
            while (stack.Count > 0)
            {
                var top = stack[stack.Count - 1];
                if (top.Phase == Phase.Enter)
                {
                    if (top.Index <= top.Steps.Count)
                    {
                        var step = top.Steps[top.Index - 1];
                        top.Index++;
                        Trace(observer, "step-down-start", top.Frame, step);
                        if (step.Down != null) step.Down(ctx, top.Frame);
                        top.Entered.Add(step);
                        Trace(observer, "step-down-done", top.Frame, step);
                        if (top.Frame.Stop)
                        {
                            Trace(observer, "frame-stop", top.Frame, step);
                            top.Index = top.Steps.Count + 1;
                        }
                    }
                    else top.Phase = Phase.Children;
                }
                else if (top.Phase == Phase.Children)
                {
                    top.Phase = Phase.Leave;
                    if (top.Frame.Children != null && top.Frame.Children.Count > 0)
                    {
                        for (var ci = top.Frame.Children.Count - 1; ci >= 0; ci--)
                        {
                            var child = top.Frame.Children[ci] as TFrame;
                            if (child == null)
                                throw new InvalidOperationException("Invalid child frame in pipeline " + Name + ", expected " + typeof(TFrame).Name);
                            stack.Add(NewNode(ctx, child, observer));
                        }
                    }
                }
                else
                {
                    if (top.Entered.Count > 0)
                    {
                        var step = top.Entered[top.Entered.Count - 1];
                        top.Entered.RemoveAt(top.Entered.Count - 1);
                        Trace(observer, "step-up-start", top.Frame, step);
                        if (step.Up != null) step.Up(ctx, top.Frame);
                        Trace(observer, "step-up-done", top.Frame, step);
                    }
                    else
                    {
                        stack.RemoveAt(stack.Count - 1);
                        Trace(observer, "frame-done", top.Frame, null);
                    }
                }
            }
            Trace(observer, "run-done", null, null);
        }

        private RunNode NewNode(TCtx ctx, TFrame frame, IPipelineObserver observer)
        {
            var node = new RunNode { Frame = frame, Steps = SelectSteps(ctx, frame), Index = 1, Phase = Phase.Enter };
            if (observer != null)
            {
                var ids = new List<string>();
                foreach (var s in node.Steps) ids.Add(s.Id);
                try { observer.Steps(frame, ids.AsReadOnly()); }
                catch (Exception ex) { ObserverFailure("frame-steps", ex); }
            }
            return node;
        }

        private void Trace(IPipelineObserver observer, string eventName, PipelineFrame frame, PipelineStep<TCtx, TFrame> step)
        {
            if (observer == null) return;
            try { observer.Event(eventName, frame, step == null ? null : new PipelineStepMarker(step.Id, step.Order) { HasReturn = step.Up != null }); }
            catch (Exception ex) { ObserverFailure(eventName, ex); }
        }

        // Diagnostics must never turn a completed operation into a retry. Do not log payloads.
        public event Action<string, Type> ObserverFault;
        private void ObserverFailure(string name, Exception error)
        {
            var sink = ObserverFault;
            if (sink == null) return;
            try { sink(name, error.GetType()); }
            catch (Exception) { /* Last-resort diagnostic sink. */ }
        }
    }
}
