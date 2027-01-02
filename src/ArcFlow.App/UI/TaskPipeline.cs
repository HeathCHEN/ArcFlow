using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ArcFlow.Core;
using ArcFlow.Core.Tasks;
using Stage = ArcFlow.Core.Tasks.TaskStage;

namespace ArcFlow.Settings
{
    internal sealed class TaskPipeline
    {
        internal sealed class Station
        {
            internal Stage Stage;
            internal int Depth;
            internal readonly List<string> Notes = new List<string>();
        }

        internal readonly List<Station> Stations = new List<Station>();
        internal readonly List<string> Outputs = new List<string>();
        internal readonly List<string> Moved = new List<string>();
        internal readonly List<string> Copies = new List<string>();
        internal readonly List<string> Renames = new List<string>();
        internal string Input, Summary, Output, Reason;

        internal bool HasDetails
        {
            get { return Outputs.Count + Moved.Count + Copies.Count + Renames.Count > 0; }
        }

        private static string First(IList<string> paths)
        {
            return paths.Count == 0 ? "" : paths[0] + (paths.Count == 1 ? "" :
                Localization.Format("（另有 {1} 项）", paths.Count - 1));
        }

        internal TaskPipeline(TaskLogEntry entry, int batchCount)
        {
            Input = First(entry.Sources);
            if (Input == "") Input = entry.File;
            Outputs.AddRange(entry.Outputs);
            Output = First(Outputs);
            var summary = new List<string> { Localization.T(TaskLog.ActionName(entry)), Localization.T(entry.Result) };
            if (batchCount > 1)
            {
                summary.Add(Localization.Format("批次共 {1} 个任务", batchCount));
                if (entry.TotalMs > 0)
                    summary.Add(Localization.Format("本任务 {1}", (entry.EndUnknown ? "≥ " : "") +
                        UiText.Measure(TaskLog.FormatDuration(entry.TotalMs))));
            }
            if (entry.PasswordUsed || entry.Password != "" || entry.Passwords.Count > 0)
            {
                // Detail text is already protection-aware: only unprotected vault matches
                // reach here as plaintext; sealed/ask/restart records stay masked.
                var shown = (entry.PasswordMode == "" && entry.Passwords.Count == 0
                    && !string.IsNullOrEmpty(entry.Password) && entry.Password != "***")
                    ? entry.Password : "***";
                summary.Add(Localization.T("密码") + " " + shown);
            }

            var depths = new Dictionary<long, int>();
            foreach (var stage in entry.Stages.OrderBy(s => s.StartMs))
            {
                int parent;
                int depth = stage.Parent != 0 && depths.TryGetValue(stage.Parent, out parent) ? parent + 1 : 0;
                depths[stage.Id] = depth;
                Stations.Add(new Station { Stage = stage, Depth = depth });
            }

            int moved = 0, renamed = 0, cursor = 0;
            string failure = null, skipped = null;
            var copies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var extra = new List<string>();
            var steps = TaskLog.FormatTaskSteps(null, entry, "");
            foreach (var step in steps)
            {
                if (step.StartsWith("移动: ")) { moved++; Moved.Add(step.Substring(4)); continue; }
                if (step.StartsWith("复制: ") || step.StartsWith("复制到: "))
                {
                    // BuildExtractionEntry also writes a destination for every recorded copy.
                    var destination = step.Substring(step.IndexOf(':') + 2);
                    if (copies.Add(destination)) Copies.Add(destination);
                    continue;
                }
                if (Regex.IsMatch(step, "^(按规则改名|改名|重命名): "))
                {
                    renamed++;
                    Renames.Add(step.Substring(step.IndexOf(": ", StringComparison.Ordinal) + 2));
                    continue;
                }
                if (step.StartsWith("失败: ") || step.StartsWith("检查失败: "))
                {
                    if (failure == null) failure = Note(step);
                    continue;
                }
                if (step.StartsWith("跳过: "))
                {
                    if (skipped == null) skipped = Note(step);
                    continue;
                }
                // Steps have no timestamps. Match only known operations, in log order;
                // unrelated notes must not inherit another station's duration or status.
                string match = null;
                if (step.StartsWith("压缩包: ")) match = "识别压缩包|格式识别";
                else if (step.StartsWith("开始解压里面的压缩包: ")) match = "嵌套解压";
                else if (step.StartsWith("调用日文乱码处理软件")) match = "调用乱码处理软件";
                else if (step.StartsWith("自动还原乱码文件名")) match = "修复乱码文件名";
                else if (Regex.IsMatch(step, "^(密码候选|密码匹配|空间预检|检查压缩包)"))
                    match = "读取压缩包|实际解压|列目录与加密检测|密码探测|空间预检";
                else if (Regex.IsMatch(step, "^(解压出 |解压完成)")) match = "读取压缩包|实际解压";
                int index = match == null ? -1 : Stations.FindIndex(cursor, s => Regex.IsMatch(s.Stage.Name, match));
                if (index < 0) extra.Add(Note(step));
                else
                {
                    Stations[index].Notes.Add(Note(step));
                    cursor = index;
                }
            }
            Reason = failure ?? skipped;
            if (Outputs.Count > 0) summary.Add(Localization.Format("产物：{1} 项", Outputs.Count));
            if (entry.Files > 0 || entry.Size > 0)
                summary.Add(Localization.Format("{1} 个文件 / {2}", entry.Files, UiText.Measure(TaskLog.FormatSize(entry.Size))));
            else
            {
                var sizes = entry.Steps.Select(s => Regex.Match(s, @"^输出: \d+ 个文件 / (\d+) 字节$"))
                    .Where(m => m.Success).ToList();
                long bytes;
                if (sizes.Count == 1 && long.TryParse(sizes[0].Groups[1].Value, out bytes))
                    summary.Add(Localization.Format("解压大小 {1}", UiText.Measure(TaskLog.FormatSize(bytes))));
            }
            if (moved > 0) summary.Add(Localization.Format("移动 {1} 项", moved));
            if (Copies.Count > 0) summary.Add(Localization.Format("复制 {1} 项", Copies.Count));
            if (renamed > 0) summary.Add(Localization.Format("重命名 {1} 项", renamed));
            Summary = string.Join("  ·  ", summary.Where(s => !string.IsNullOrEmpty(s)));
            if (extra.Count > 0)
            {
                var notes = new Station();
                notes.Notes.AddRange(extra.Take(4));
                if (extra.Count > 4) notes.Notes.Add(Localization.Format("另有 {1} 条，见原始日志", extra.Count - 4));
                Stations.Add(notes);
            }
        }

        private static string Note(string text)
        {
            var matched = Regex.Match(text, @"^密码匹配: 第 (\d+) / (\d+) 个（(.+)）$");
            if (matched.Success)
                return Localization.Format("密码匹配: 第 {1} / {2} 个（{3}）",
                    matched.Groups[1].Value, matched.Groups[2].Value, matched.Groups[3].Value);
            var repaired = Regex.Match(text, @"^自动还原乱码文件名: (\d+) 项$");
            if (repaired.Success) return Localization.Format("自动还原乱码文件名: {1} 项", repaired.Groups[1].Value);
            var space = Regex.Match(text, @"^空间预检通过：(\d+) 字节$");
            long bytes;
            if (space.Success && long.TryParse(space.Groups[1].Value, out bytes))
                return Localization.Format("空间预检通过：{1}", UiText.Measure(TaskLog.FormatSize(bytes)));
            int colon = text.IndexOf(": ", StringComparison.Ordinal);
            if (colon > 0 && Localization.HasTranslation(text.Substring(0, colon)))
                return Localization.T(text.Substring(0, colon)) + ": " + Localization.TranslateDetail(text.Substring(colon + 2));
            return Localization.TranslateDetail(text);
        }
    }
}
