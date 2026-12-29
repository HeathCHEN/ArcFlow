using System;
using System.Collections.Generic;
using ArcFlow.Core.Pipeline;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        private static void TestPipelineRepairs()
        {
            Eq("legacy configuration revision independent of product release", 174, ArcFlow.Core.ProductInfo.ConfigRevision);
            Check("display release is populated", !string.IsNullOrEmpty(ArcFlow.Core.ProductInfo.Release));
            var pipe = new Pipeline<TestCtx, TestFrame>("repairs");
            var ctx = new TestCtx();
            pipe.Add("first", 1, (c, f) => c.Log.Add("run " + f.Name), null,
                (c, f) => { c.Log.Add("select " + f.Name); return true; });
            var a = new TestFrame("a");
            var b = new TestFrame("b");
            a.ProgressLabel = "inner.zip";
            var view = pipe.ActiveSteps(ctx, a);
            view[0].Id = "changed";
            view[0].Down = null;
            view.Clear();
            ctx.Log.Clear();
            var errors = new List<string>();
            pipe.ObserverFault += (name, error) => errors.Add(name);
            var snapshots = new List<PipelineProgress>();
            var observer = PipelineProgress.Observe(p =>
            {
                snapshots.Add(p);
                if (p.EventName == "frame-steps" || p.EventName == "step-down-start")
                    throw new InvalidOperationException("test observer");
            });
            pipe.Run(ctx, new[] { a, b }, observer);
            Eq("pipeline selection and execution order", "select b|select a|run a|run b",
                string.Join("|", ctx.Log.ToArray()));
            Eq("pipeline isolates both observer callbacks",
                "frame-steps|frame-steps|step-down-start|step-down-start", string.Join("|", errors.ToArray()));
            Check("pipeline snapshot isolated", snapshots[1].StepIds.IsReadOnly &&
                snapshots[1].StepIds[0] == "first" && snapshots[snapshots.Count - 1].EventName == "run-done");
            a.ProgressLabel = "changed";
            Check("pipeline captures nested display name without exposing frame",
                snapshots.Exists(p => p.FrameLabel == "inner.zip" && p.EventName == "step-down-start"));
            a.Children.Add(new PipelineFrame());
            bool invalid = false;
            try { pipe.Run(ctx, a); }
            catch (InvalidOperationException ex) { invalid = ex.Message.Contains("TestFrame"); }
            Check("pipeline rejects incompatible child", invalid);
        }
    }
}
