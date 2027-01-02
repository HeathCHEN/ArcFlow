using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Flow
{
    /// <summary>一条流程步骤的显示信息（顺序、ID、状态、说明）。</summary>
    public sealed class FlowStepInfo
    {
        public int Order;
        public string Id = "";
        public string Status = "";
        public string Detail = "";
    }

    /// <summary>流程帧（外层帧/嵌套帧/收尾帧）及其步骤。</summary>
    public sealed class FlowFrameInfo
    {
        public string Id = "";
        public int Depth;
        public string Label = "";
        public string Status = "";
        public List<FlowStepInfo> Steps = new List<FlowStepInfo>();
    }

    /// <summary>flow-extract.txt / flow-preview.txt / flow-watch.txt 的结构化文档。</summary>
    public sealed class FlowTraceDocument
    {
        public string Title = "";
        public string Meta = "";
        public string State = "configured";
        public string Updated = "";
        public List<FlowFrameInfo> Frames = new List<FlowFrameInfo>();
    }

    /// <summary>共享步骤规格（顺序与 ID），供配置链与实时轨迹复用。</summary>
    public sealed class FlowStepSpec
    {
        public readonly string Id;
        public readonly int Order;
        public FlowStepSpec(string id, int order)
        {
            Id = id ?? "";
            Order = order;
        }
    }

    /// <summary>
    /// SmartZip 4.16 FlowTraceFormat/FlowTraceSafe 的 C# 迁移：
    /// 文本格式与设置窗口 AppendFlowSection 的解析规则保持一致（UTF-8 行式，TAB 分隔）。
    /// 纯函数、无可变静态任务状态。
    /// </summary>
    public static class FlowTrace
    {
        public const string ExtractTitle = "ArcFlow 解压流程";
        public const string PreviewTitle = "ArcFlow 预览流程";
        public const string WatchTitle = "ArcFlow 监听流水线";
        public const string ConfiguredStamp = "实时配置";

        public static string Safe(string value)
        {
            return (value ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }

        public static string Format(FlowTraceDocument document, DateTime? now = null)
        {
            var doc = document ?? new FlowTraceDocument();
            var stamp = !String.IsNullOrEmpty(doc.Updated)
                ? doc.Updated
                : (now ?? DateTime.Now).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            var text = new StringBuilder();
            text.Append("title=").Append(Safe(doc.Title)).Append('\n');
            text.Append("meta=").Append(Safe(doc.Meta)).Append('\n');
            text.Append("state=").Append(Safe(doc.State)).Append('\n');
            text.Append("updated=").Append(Safe(stamp)).Append('\n');
            foreach (var frame in doc.Frames ?? new List<FlowFrameInfo>())
            {
                if (frame == null) continue;
                text.Append("frame=").Append(Safe(frame.Id)).Append('\t')
                    .Append(frame.Depth.ToString(CultureInfo.InvariantCulture)).Append('\t')
                    .Append(Safe(frame.Label)).Append('\t')
                    .Append(Safe(frame.Status)).Append('\n');
                foreach (var step in frame.Steps ?? new List<FlowStepInfo>())
                {
                    if (step == null) continue;
                    text.Append("step=").Append(Safe(frame.Id)).Append('\t')
                        .Append(step.Order.ToString(CultureInfo.InvariantCulture)).Append('\t')
                        .Append(Safe(step.Id)).Append('\t')
                        .Append(Safe(step.Status)).Append('\t')
                        .Append(Safe(step.Detail)).Append('\n');
                }
            }
            return text.ToString();
        }

        /// <summary>
        /// 容错解析 flow 文件/文本：兼容旧 SmartZip 留下的 4 列步骤行、BOM、CRLF、
        /// 未知行、畸形行，以及先出现 step 后出现 frame 的文件。
        /// </summary>
        public static FlowTraceDocument Parse(string text)
        {
            var doc = new FlowTraceDocument { State = "" };
            if (String.IsNullOrEmpty(text)) return doc;
            if (text[0] == '\uFEFF') text = text.Substring(1);
            var map = new Dictionary<string, FlowFrameInfo>(StringComparer.Ordinal);
            foreach (var rawLine in text.Replace("\r", "").Split('\n'))
            {
                var line = rawLine.TrimEnd();
                if (line.StartsWith("title=", StringComparison.Ordinal)) { doc.Title = line.Substring(6); continue; }
                if (line.StartsWith("meta=", StringComparison.Ordinal)) { doc.Meta = line.Substring(5); continue; }
                if (line.StartsWith("state=", StringComparison.Ordinal)) { doc.State = line.Substring(6); continue; }
                if (line.StartsWith("updated=", StringComparison.Ordinal)) { doc.Updated = line.Substring(8); continue; }
                if (line.StartsWith("frame=", StringComparison.Ordinal))
                {
                    var parts = line.Substring(6).Split('\t');
                    if (parts.Length < 4) continue;
                    int depth;
                    if (!Int32.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out depth)) depth = 0;
                    var frame = new FlowFrameInfo { Id = parts[0], Depth = depth, Label = parts[2], Status = parts[3] };
                    doc.Frames.Add(frame);
                    map[frame.Id] = frame;
                    continue;
                }
                if (line.StartsWith("step=", StringComparison.Ordinal))
                {
                    var parts = line.Substring(5).Split('\t');
                    if (parts.Length < 4) continue;
                    int order;
                    if (!Int32.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out order)) order = 0;
                    FlowFrameInfo frame;
                    if (!map.TryGetValue(parts[0], out frame))
                    {
                        frame = new FlowFrameInfo { Id = parts[0] };
                        doc.Frames.Add(frame);
                        map[frame.Id] = frame;
                    }
                    frame.Steps.Add(new FlowStepInfo
                    {
                        Order = order, Id = parts[2], Status = parts[3],
                        Detail = parts.Length > 4 ? parts[4] : ""
                    });
                }
            }
            return doc;
        }
    }

    /// <summary>
    /// flow-*.txt 路径解析与容错原子写入。
    /// 数据目录沿用 PathUtil.DataDir 的 ArcFlow→legacy SmartZip 兼容规则；
    /// 读取时主目录没有内容会回退读取旧 SmartZip 留下的同名 flow 文件。
    /// </summary>
    public static class FlowTraceStore
    {
        public const string ExtractKind = "extract";
        public const string PreviewKind = "preview";
        public const string WatchKind = "watch";
        private static readonly string[] Kinds = { ExtractKind, PreviewKind, WatchKind };
        // 同进程读取期间禁止替换，否则 Windows 的读句柄可能阻止最后一次状态写入。
        private static readonly object FileGate = new object();

        public static string[] KindList()
        {
            return new[] { ExtractKind, PreviewKind, WatchKind };
        }

        public static string EnvironmentBaseDir()
        {
            var baseDir = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (String.IsNullOrEmpty(baseDir)) baseDir = Environment.GetEnvironmentVariable("APPDATA");
            if (String.IsNullOrEmpty(baseDir)) baseDir = Path.GetTempPath();
            return baseDir;
        }

        public static string ResolveDataDir(string baseDir = null)
        {
            return PathUtil.DataDir(String.IsNullOrEmpty(baseDir) ? EnvironmentBaseDir() : baseDir);
        }

        public static string PathFor(string kind, string dataDir = null)
        {
            var dir = String.IsNullOrEmpty(dataDir) ? ResolveDataDir() : dataDir;
            return Path.Combine(dir, "flow-" + (kind ?? "") + ".txt");
        }

        public static string LegacyPathFor(string baseDir, string kind)
        {
            return Path.Combine(baseDir ?? "", "SmartZip", "flow-" + (kind ?? "") + ".txt");
        }

        /// <summary>读取指定数据目录的 flow 文件；不存在或失败返回空串。</summary>
        public static string ReadAt(string kind, string dataDir)
        {
            try { return ReadPath(Path.Combine(dataDir ?? "", "flow-" + (kind ?? "") + ".txt")); }
            catch { return ""; }
        }

        /// <summary>按默认环境数据目录读取，并在主目录为空时兼容读取旧 SmartZip 的 flow 文件。</summary>
        public static string Read(string kind)
        {
            return ReadFromBase(EnvironmentBaseDir(), kind);
        }

        /// <summary>按指定 %LOCALAPPDATA% 基目录读取，遵守 PathUtil.DataDir 与旧 SmartZip flow 兼容回退。</summary>
        public static string ReadFromBase(string baseDir, string kind)
        {
            try
            {
                var primary = Path.Combine(PathUtil.DataDir(baseDir), "flow-" + (kind ?? "") + ".txt");
                var text = ReadPath(primary);
                if (!String.IsNullOrWhiteSpace(text)) return text;
                var legacy = LegacyPathFor(baseDir, kind);
                if (!String.Equals(Path.GetFullPath(legacy), Path.GetFullPath(primary), StringComparison.OrdinalIgnoreCase))
                {
                    var legacyText = ReadPath(legacy);
                    if (!String.IsNullOrWhiteSpace(legacyText)) return legacyText;
                }
                return text ?? "";
            }
            catch { return ""; }
        }

        public static string ReadPath(string path)
        {
            try
            {
                lock (FileGate) return TextFile.ReadAuto(path) ?? "";
            }
            catch { return ""; }
        }

        public static bool TryWrite(string kind, FlowTraceDocument document, string dataDir = null, DateTime? now = null)
        {
            try
            {
                return TryWriteText(PathFor(kind, dataDir), FlowTrace.Format(document, now));
            }
            catch { return false; }
        }

        /// <summary>写入轨迹文件；任何失败都返回 false，不抛出，避免影响主流程。</summary>
        public static bool TryWriteText(string path, string text)
        {
            try
            {
                if (String.IsNullOrEmpty(path)) return false;
                lock (FileGate)
                {
                    var full = Path.GetFullPath(path);
                    var dir = Path.GetDirectoryName(full);
                    if (!String.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);
                    FileIo.WriteTextAtomic(full, text ?? "", new UTF8Encoding(false));
                }
                return true;
            }
            catch { return false; }
        }
    }
}
