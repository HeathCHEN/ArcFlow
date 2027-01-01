using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using ArcFlow.Core.Util;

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

    public sealed class MojibakeConfirmRequest
    {
        public string Archive = "";
        public List<MojibakePlanItem> Plan = new List<MojibakePlanItem>();
        public string Message = "";
    }

    public sealed class MojibakeToolRequest
    {
        public string Exe = "";
        public string Target = "";
        public bool Silent = true;
        public int MaxWaitMs = 600000;
        public int StableMs = 4000;
        public int PollMs = 300;
        public Func<bool> Cancel;
    }

    public sealed class MojibakeToolResult
    {
        public bool Started;
        public bool Closed;
        public string Error = "";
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
                if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return;
                foreach (var path in Directory.GetFileSystemEntries(root))
                {
                    if (seen.Contains(path)) continue;
                    CollectMojibakePaths(path, paths, seen);
                }
            }
            catch { }
        }

        public static bool HasMojibake(IEnumerable<string> outputs)
        {
            if (outputs == null) return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var output in outputs)
            {
                if (string.IsNullOrEmpty(output) || (!File.Exists(output) && !Directory.Exists(output))) continue;
                var paths = new List<string>();
                CollectMojibakePaths(output, paths, seen);
                if (paths.Count > 0) return true;
            }
            return false;
        }

        public static string BuildConfirmMessage(IEnumerable<MojibakePlanItem> plan)
        {
            var list = plan == null ? new List<MojibakePlanItem>() : plan.ToList();
            var sb = new StringBuilder();
            sb.Append("检测到解压结果中有疑似乱码的文件名，可以按下面的结果重命名：\n\n");
            for (var i = 0; i < list.Count; i++)
            {
                if (i >= 10)
                {
                    sb.Append("……另有 ").Append(list.Count - 10).Append(" 项\n");
                    break;
                }
                sb.Append(Path.GetFileName(list[i].Old)).Append("  →  ").Append(Path.GetFileName(list[i].New)).Append('\n');
            }
            sb.Append("\n是否立即重命名？\n选择“否”将打开日文乱码处理软件手动处理，并跳过本次自动复制。");
            return sb.ToString();
        }

        public static string MojibakeTreeSignature(string root)
        {
            if (string.IsNullOrEmpty(root) || !File.Exists(root) && !Directory.Exists(root)) return "";
            ulong hash = 14695981039346656037UL;
            try
            {
                var entries = new List<FileInfo>();
                Action<string> collect = null;
                collect = path =>
                {
                    var info = new FileInfo(path);
                    entries.Add(info);
                    if (!Directory.Exists(path)) return;
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
                    foreach (var child in Directory.GetFileSystemEntries(path)) collect(child);
                };
                if (Directory.Exists(root))
                {
                    collect(root);
                }
                else entries.Add(new FileInfo(root));
                foreach (var info in entries.OrderBy(i => i.FullName, StringComparer.OrdinalIgnoreCase))
                {
                    var isDir = Directory.Exists(info.FullName);
                    var mtime = isDir ? Directory.GetLastWriteTimeUtc(info.FullName) : info.LastWriteTimeUtc;
                    var line = info.Name + "|" + (isDir ? "D" : info.Length.ToString()) + "|"
                        + mtime.Ticks + "\n";
                    foreach (var b in Encoding.UTF8.GetBytes(line))
                    {
                        hash ^= b;
                        hash *= 1099511628211UL;
                    }
                }
            }
            catch { }
            return hash.ToString("X16");
        }

        public static bool WaitAndCloseTool(Process process, string target, int maxWaitMs, int stableMs, int pollMs,
            Func<bool> cancel = null)
        {
            if (process == null) return true;
            var started = Environment.TickCount;
            var initial = MojibakeTreeSignature(target);
            var changedAt = 0;
            var poll = Math.Max(10, pollMs);
            try
            {
                while (true)
                {
                    if (process.HasExited) return true;
                    var now = Environment.TickCount;
                    if (maxWaitMs > 0 && unchecked(now - started) > maxWaitMs) break;
                    if (cancel != null && cancel()) break;
                    var signature = MojibakeTreeSignature(target);
                    if (signature != initial)
                    {
                        if (changedAt == 0) changedAt = now;
                        else if (unchecked(now - changedAt) > stableMs) break;
                    }
                    Thread.Sleep(poll);
                }
                for (var i = 0; i < 4; i++)
                {
                    if (process.HasExited) return true;
                    try { process.CloseMainWindow(); } catch { }
                    if (process.WaitForExit(180)) return true;
                }
                try { process.Kill(); } catch { }
                process.WaitForExit(2000);
                return process.HasExited;
            }
            catch
            {
                try { return process.HasExited; } catch { return false; }
            }
        }

        public static MojibakeToolResult RunTool(MojibakeToolRequest request)
        {
            var result = new MojibakeToolResult();
            if (request == null) return result;
            if (string.IsNullOrEmpty(request.Exe) || !File.Exists(request.Exe))
            {
                result.Error = "检测到解压结果疑似乱码，但未找到日文乱码处理软件：" + (string.IsNullOrEmpty(request.Exe) ? "(未设置)" : request.Exe);
                return result;
            }
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = request.Exe,
                    Arguments = PathUtil.QuoteArg(request.Target ?? ""),
                    UseShellExecute = true,
                    WorkingDirectory = Directory.Exists(request.Target) ? request.Target : Path.GetDirectoryName(request.Exe) ?? ""
                };
                if (request.Silent) psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (var process = Process.Start(psi))
                {
                    if (process == null)
                    {
                        result.Error = "调用日文乱码处理软件失败：未能启动进程";
                        return result;
                    }
                    result.Started = true;
                    result.Closed = WaitAndCloseTool(process, request.Target, request.MaxWaitMs, request.StableMs,
                        request.PollMs, request.Cancel);
                }
            }
            catch (Exception ex)
            {
                result.Error = "调用日文乱码处理软件失败：" + ex.Message;
            }
            return result;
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
