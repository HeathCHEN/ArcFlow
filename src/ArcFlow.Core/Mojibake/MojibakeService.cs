using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ArcFlow.Core.Mojibake
{
    public sealed class MojibakePlanItem
    {
        public string Old = "";
        public string New = "";
        public int Depth;
    }

    public sealed class MojibakeApplyResult
    {
        public int Applied;
        public List<string> Steps = new List<string>();
        public Dictionary<string, string> Renamed = new Dictionary<string, string>(StringComparer.Ordinal);
    }

    /// <summary>SmartZip 4.16 src/SmartZip/Mojibake.ahk 的内置乱码名还原与重命名计划迁移。</summary>
    public static class MojibakeService
    {
        private static readonly string[] Markers = new[]
        {
            "縺", "繧", "譁", "荳", "繝", "譛", "譌", "隲", "陋", "髫", "銇", "銈", "銉", "锛", "鈥", "Ã", "Â", "â€"
        };

        public static bool IsGarbledName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (name.IndexOf('�') >= 0) return true;
            foreach (var marker in Markers)
                if (name.IndexOf(marker, StringComparison.Ordinal) >= 0) return true;
            var hasPua = false;
            foreach (var ch in name)
                if (ch >= 0xE000 && ch <= 0xF8FF) { hasPua = true; break; }
            if (!hasPua) return false;
            return RepairCore(name) != "";
        }

        public static string ConvertFileName(string text, int fromCP, int toCP)
        {
            try
            {
                if (string.IsNullOrEmpty(text)) return "";
                var from = Encoding.GetEncoding(fromCP);
                var to = Encoding.GetEncoding(toCP);
                var bytes = from.GetBytes(text);
                if (bytes.Length <= 0) return "";
                return to.GetString(bytes);
            }
            catch { return ""; }
        }

        public static int FileNameCharWeight(int code)
        {
            if (code >= 0x20 && code <= 0x7E) return 1;
            if (code >= 0x3040 && code <= 0x30FF) return 3;
            if (code >= 0x4E00 && code <= 0x9FFF) return 2;
            if (code >= 0xFF61 && code <= 0xFF9F) return 1;
            if (code >= 0xAC00 && code <= 0xD7AF) return 1;
            if (code >= 0x3000 && code <= 0x303F) return 1;
            if (code >= 0xFF01 && code <= 0xFF60) return 1;
            return -1;
        }

        public static bool IsPlausibleFileName(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > 200) return false;
            foreach (var ch in text)
                if (FileNameCharWeight(ch) < 0) return false;
            return true;
        }

        public static int FileNameScore(string text)
        {
            var score = 0;
            if (text == null) return 0;
            foreach (var ch in text) score += FileNameCharWeight(ch);
            return score;
        }

        private static string RepairCore(string name)
        {
            var sources = new[] { 932, 936, 1252, 950, 437, 850, 1251, 874, 949 };
            var best = "";
            var bestScore = -1;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var fromCP in sources)
            {
                var converted = ConvertFileName(name, fromCP, 65001);
                if (converted == "" || converted == name || seen.Contains(converted)) continue;
                if (!IsPlausibleFileName(converted)) continue;
                if (ConvertFileName(converted, 65001, fromCP) != name) continue;
                seen.Add(converted);
                var score = FileNameScore(converted);
                if (score > bestScore)
                {
                    best = converted;
                    bestScore = score;
                }
            }
            return best;
        }

        public static string RepairMojibakeNameCore(string name)
        {
            return RepairCore(name ?? "");
        }

        public static string RepairMojibakeName(string name)
        {
            if (!IsGarbledName(name)) return "";
            return RepairCore(name ?? "");
        }

        public static void CollectMojibakePaths(string root, List<string> paths, HashSet<string> seen)
        {
            if (seen.Contains(root)) return;
            seen.Add(root);
            if (IsGarbledName(Path.GetFileName(root))) paths.Add(root);
            if (!Directory.Exists(root)) return;
            try
            {
                foreach (var path in Directory.GetFileSystemEntries(root))
                {
                    if (seen.Contains(path)) continue;
                    seen.Add(path);
                    if (IsGarbledName(Path.GetFileName(path))) paths.Add(path);
                }
            }
            catch { }
        }

        public static int PathDepth(string path)
        {
            var depth = 0;
            foreach (var ch in path ?? "")
                if (ch == '\\') depth++;
            return depth;
        }

        public static List<MojibakePlanItem> BuildMojibakePlan(IEnumerable<string> outputs)
        {
            var paths = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (outputs != null)
                foreach (var output in outputs)
                    if (!string.IsNullOrEmpty(output) && (File.Exists(output) || Directory.Exists(output)))
                        CollectMojibakePaths(output, paths, seen);
            var plan = new List<MojibakePlanItem>();
            foreach (var path in paths)
            {
                var dir = Path.GetDirectoryName(path) ?? "";
                var name = Path.GetFileName(path);
                var newName = RepairMojibakeName(name);
                if (newName == "") continue;
                plan.Add(new MojibakePlanItem { Old = path, New = Path.Combine(dir, newName), Depth = PathDepth(path) });
            }
            // AHK 插入排序：深度大的在前，同深度保持原顺序（LINQ OrderByDescending 稳定）。
            return plan.OrderByDescending(p => p.Depth).ToList();
        }

        public static MojibakeApplyResult ApplyPlan(IEnumerable<MojibakePlanItem> plan)
        {
            var result = new MojibakeApplyResult();
            if (plan == null) return result;
            foreach (var item in plan)
            {
                if (!File.Exists(item.Old) && !Directory.Exists(item.Old)) continue;
                if (File.Exists(item.New) || Directory.Exists(item.New))
                {
                    result.Steps.Add("跳过重命名（目标已存在）: " + item.New);
                    continue;
                }
                try
                {
                    if (Directory.Exists(item.Old)) Directory.Move(item.Old, item.New);
                    else File.Move(item.Old, item.New);
                    if (File.Exists(item.New) || Directory.Exists(item.New))
                    {
                        result.Renamed[item.Old] = item.New;
                        result.Applied++;
                        result.Steps.Add("重命名: " + item.Old + " -> " + item.New);
                    }
                }
                catch { }
            }
            return result;
        }
    }
}
