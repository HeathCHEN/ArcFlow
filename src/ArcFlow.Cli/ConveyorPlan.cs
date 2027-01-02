using System;
using System.Collections.Generic;
using System.Linq;
using ArcFlow.Core;
using ArcFlow.Core.Flow;

namespace ArcFlow.Cli
{
    // Pure stage projection shared by the progress window and host tests:
    // completed history -> current station -> pending steps, with a sliding
    // window that auto-follows the current station and supports wheel browsing.
    internal static class ConveyorPlan
    {
        internal const int Radius = 5;

        internal static List<ConveyorStage> BuildStages(ExtractionProgress job, out int currentIndex, bool includeRoute = false)
        {
            var list = new List<ConveyorStage>();
            currentIndex = -1;
            if (job == null) return list;
            foreach (var record in job.History)
            {
                if (!includeRoute && record.FrameId != job.ActiveFrame) continue;
                list.Add(new ConveyorStage { Slot = record.Slot, Name = record.Name ?? "", State = record.State ?? "", StepId = record.StepId ?? "" });
            }
            var steps = job.Spec.Frames.SelectMany(f => f.Steps).ToList();
            var active = steps.FirstOrDefault(s => s.Id == job.Current);
            var state = active == null ? (job.Finished ? job.Outcome : "待执行") : job.States[active.Id];
            var name = job.Station == "" ? UiText.T(job.Finished ? job.Outcome : "正在准备…") : job.Station;
            currentIndex = list.Count;
            list.Add(new ConveyorStage { Slot = job.Slot, Name = name, State = state, StepId = job.Current, Current = true });
            var frameSteps = (job.Finalizing && job.Spec.Frames.Count > 1 ? job.Spec.Frames[1] : job.Spec.Frames[0]).Steps;
            var pending = frameSteps.Where(s => job.States.ContainsKey(s.Id) && job.States[s.Id] == "待执行").ToList();
            if (active != null && job.InsideEngine && state == "执行中")
            {
                var activeName = UiText.T(FlowDisplay.StepTitle(active.Id));
                if (!String.Equals(activeName, name, StringComparison.Ordinal)) pending.Insert(0, active);
            }
            var slot = job.Slot;
            foreach (var step in pending)
            {
                slot = slot.Next(job.ActiveFrame, job.Depth);
                list.Add(new ConveyorStage { Slot = slot, Name = UiText.T(FlowDisplay.StepTitle(step.Id)), State = "待执行", StepId = step.Id });
            }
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

}
