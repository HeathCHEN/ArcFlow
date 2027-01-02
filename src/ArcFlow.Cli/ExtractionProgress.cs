using System;
using System.Collections.Generic;
using System.Linq;
using ArcFlow.Core;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Flow;
using ArcFlow.Core.Pipeline;

namespace ArcFlow.Cli
{
    // Each request owns a reducer. Sibling frames are announced in reverse order,
    // so a frame-steps snapshot alone must never move the visible cursor.
    internal sealed class ExtractionProgress
    {
        private readonly Dictionary<long, Dictionary<string, string>> frames = new Dictionary<long, Dictionary<string, string>>();
        private readonly Dictionary<string, string> root;
        internal readonly FlowTraceDocument Spec;
        internal Dictionary<string, string> States { get; private set; }
        internal string Current = "";
        internal string Message = "";
        internal string FileName = "";
        internal int Depth;
        internal int Candidate, Candidates;
        internal bool Finished;
        internal string Outcome;
        internal sealed class StationRecord
        {
            internal string Name;
            internal string State;
        }
        internal readonly List<StationRecord> History = new List<StationRecord>();
        internal int Position;
        internal string Station = "";
        internal bool InsideEngine;

        private void Advance(string title)
        {
            if (Station != "")
            {
                var state = States[Current];
                History.Add(new StationRecord { Name = Station, State = state == "执行中" || state == "回溯中" ? "已完成" : state });
                if (History.Count > 64) History.RemoveAt(0);
            }
            Station = UiText.T(title);
            Position++;
        }

        internal ExtractionProgress(FlowTraceDocument spec)
        {
            Spec = spec;
            States = root = spec.Frames.SelectMany(f => f.Steps).ToDictionary(s => s.Id,
                s => s.Status == "已启用" ? "待执行" : s.Status);
        }

        internal void Apply(PipelineProgress p)
        {
            if (Finished) return;
            if (p.EventName == "frame-steps")
            {
                var state = p.Depth == 0 ? root : new Dictionary<string, string>(root);
                foreach (var step in Spec.Frames[p.Finalizing ? 1 : 0].Steps)
                    state[step.Id] = p.StepIds.Contains(step.Id) ? "待执行"
                        : step.Status == "已启用" ? "已跳过" : step.Status;
                frames[p.FrameId] = state;
                return;
            }
            if (p.EventName == "frame-done")
            {
                frames.Remove(p.FrameId);
                return;
            }
            Dictionary<string, string> active;
            if (!frames.TryGetValue(p.FrameId, out active)) return;
            if ((p.EventName == "step-up-start" || p.EventName == "step-up-done") && !p.HasReturn) return;
            var id = p.StepId;
            switch (p.EventName)
            {
                case "step-down-start":
                case "step-up-start":
                    InsideEngine = false;
                    Advance(FlowDisplay.StepTitle(id));
                    States = active;
                    FileName = p.FrameLabel;
                    Depth = p.Depth;
                    Current = id;
                    States[id] = p.EventName == "step-up-start" ? "回溯中" : "执行中";
                    Message = UiText.T(FlowDisplay.StepTitle(id));
                    break;
                case "step-skipped": active[Current] = "已跳过"; break;
                case "step-failed": active[Current] = "失败"; break;
                case "step-down-done":
                case "step-up-done":
                    if (active[id] != "已跳过" && active[id] != "失败")
                        active[id] = p.EventName == "step-down-done" && p.HasReturn ? "等待回溯" : "已完成";
                    if (p.Finalizing) Message = UiText.T("正在收尾…");
                    break;
                case "frame-stop":
                    if (!p.EmptySuccess) active[id] = "失败";
                    Message = UiText.T(p.EmptySuccess ? "空压缩包" : "失败");
                    foreach (var step in Spec.Frames[0].Steps)
                        if (active[step.Id] == "待执行") active[step.Id] = "已跳过";
                    break;
                case "password-try":
                    var parts = id.Split('/');
                    int n, total;
                    if (parts.Length != 2 || !int.TryParse(parts[0], out n) || !int.TryParse(parts[1], out total)
                        || n < 1 || n > total) return;
                    if (Candidates == 0) Advance("密码探测");
                    Candidate = n;
                    Candidates = total;
                    Message = UiText.Format("正在尝试密码库（第 {1}/{2} 条）", n, total);
                    return;
                case "list-start": InsideEngine = true; Station = Message = UiText.T("列目录 / 加密检测"); break;
                case "precheck-start": Advance("解压前预检"); Message = Station; break;
                case "extract-start": InsideEngine = false; Advance(FlowDisplay.StepTitle(Current)); Message = UiText.T("正在解压…"); break;
                case "vault-prompt": Advance("等待解锁密码库"); Message = Station; break;
                case "password-prompt": Advance("等待输入密码"); Message = Station; break;
                case "fallback-list": Advance("回退引擎"); Message = UiText.T("备用引擎检查压缩包：") + id; break;
                case "fallback-list-done": Message = UiText.T("备用引擎检查压缩包：") + id; break;
                case "fallback-verify": Message = UiText.T("备用引擎验证密码：") + id; break;
                case "fallback-extract": InsideEngine = false; Advance("回退引擎"); Message = UiText.T("正在用备用引擎解压：") + id; break;
                case "fallback-extract-done": Message = UiText.T("备用引擎处理完成：") + id; break;
                default: return;
            }
            Candidate = Candidates = 0;
        }

        internal void Finish(ExtractionResult result)
        {
            if (Finished) return;
            Finished = true;
            Candidate = Candidates = 0;
            Outcome = result.Status == "cancelled" ? "已取消" : result.Status == "skipped" ? "已跳过"
                : result.Status == "ok" ? "已完成" : result.Status == "partial" ? "部分成功" : "失败";
            Message = UiText.T(result.EmptyExtraction && Outcome == "已完成" ? "空压缩包" : Outcome);
            var issue = result.Errors.Concat(result.Skips).FirstOrDefault();
            if (issue != null) Message += UiText.T("：") + UiText.T(issue.Message);
            foreach (var id in States.Keys.ToList())
            {
                if (States[id] == "待执行" || States[id] == "等待回溯") States[id] = "已跳过";
                else if (States[id] == "执行中" || States[id] == "回溯中") States[id] = Outcome;
            }
            frames.Clear();
        }
    }
}
