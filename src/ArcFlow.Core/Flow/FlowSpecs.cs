using System;
using System.Collections.Generic;
using System.Globalization;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Pipeline;

namespace ArcFlow.Core.Flow
{
    /// <summary>
    /// 三个流程 Tab 的配置链生成器：步骤与帧全部来自实际执行注册表/管线规格，
    /// 启用/未启用状态按当前配置开关真实计算，不维护另一份静态步骤清单。
    /// </summary>
    public static class FlowConfigBuilder
    {
        public static FlowTraceDocument Build(string kind, ConfigSnapshot config)
        {
            config = config ?? new ConfigSnapshot("", "", "");
            if (kind == FlowTraceStore.ExtractKind) return BuildExtract(config);
            if (kind == FlowTraceStore.PreviewKind) return PreviewFlowSpec.BuildConfigured(config);
            if (kind == FlowTraceStore.WatchKind) return WatchFlowSpec.BuildConfigured(config);
            return new FlowTraceDocument();
        }

        internal static bool Flag(ConfigSnapshot config, string key, bool fallback)
        {
            return config == null ? fallback : config.GetBool(key, fallback);
        }

        internal static int IntValue(ConfigSnapshot config, string key, int fallback)
        {
            if (config == null) return fallback;
            var raw = config.Get(key);
            int value;
            return Int32.TryParse((raw ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : fallback;
        }

        internal static List<string> RuleItems(ConfigSnapshot config, string section, int maxItems)
        {
            var items = new List<string>();
            if (config == null) return items;
            for (var i = 1; i <= 50; i++)
            {
                var value = (config.Get(section, i.ToString(CultureInfo.InvariantCulture), "") ?? "").Trim();
                if (value == "") continue;
                items.Add(value);
                if (items.Count >= maxItems) break;
            }
            return items;
        }

        internal static int RuleCount(ConfigSnapshot config, params string[] sections)
        {
            var count = 0;
            if (sections == null) return 0;
            foreach (var section in sections)
                count += RuleItems(config, section, 51).Count;
            return count;
        }

        internal static string JoinNames(IList<string> items, int max)
        {
            if (items == null || items.Count == 0) return "";
            var shown = new List<string>();
            for (var i = 0; i < items.Count && i < max; i++) shown.Add(items[i]);
            var text = String.Join("、", shown.ToArray());
            if (items.Count > max) text += " 等 " + items.Count + " 项";
            return text;
        }

        internal static string RulePart(string label, ConfigSnapshot config, string section, int max)
        {
            var items = RuleItems(config, section, max + 1);
            if (items.Count == 0) return null;
            return label + ": " + JoinNames(items, max);
        }

        internal static string RuleSummary(ConfigSnapshot config)
        {
            var parts = new List<string>();
            AddPart(parts, RulePart("排除扩展名", config, "excludeExt", 8));
            AddPart(parts, RulePart("排除名称", config, "excludeName", 8));
            AddPart(parts, RulePart("删除匹配(回收站)", config, "deleteExp", 6));
            AddPart(parts, RulePart("改扩展名", config, "renameExt", 6));
            AddPart(parts, RulePart("名称替换", config, "renameName", 6));
            AddPart(parts, RulePart("正则重命名", config, "renameExp", 6));
            return parts.Count > 0 ? String.Join("；", parts.ToArray()) : "未配置排除/删除/重命名规则";
        }

        private static string ExcludeDeleteSummary(ConfigSnapshot config)
        {
            var parts = new List<string>();
            AddPart(parts, RulePart("排除扩展名", config, "excludeExt", 10));
            AddPart(parts, RulePart("排除名称", config, "excludeName", 10));
            AddPart(parts, RulePart("删除匹配(回收站)", config, "deleteExp", 8));
            return parts.Count > 0 ? String.Join("；", parts.ToArray()) : "未配置排除/删除规则";
        }

        private static string RenameSummary(ConfigSnapshot config)
        {
            var parts = new List<string>();
            AddPart(parts, RulePart("改扩展名", config, "renameExt", 8));
            AddPart(parts, RulePart("名称替换", config, "renameName", 8));
            AddPart(parts, RulePart("正则重命名", config, "renameExp", 8));
            return parts.Count > 0 ? String.Join("；", parts.ToArray()) : "未配置改名规则";
        }

        private static void AddPart(List<string> parts, string value)
        {
            if (!String.IsNullOrEmpty(value)) parts.Add(value);
        }

        internal static int WatchDirCount(ConfigSnapshot config)
        {
            if (config == null) return 0;
            var count = 0;
            var present = false;
            for (var i = 1; i <= 50; i++)
            {
                var raw = config.Get("watchDirs", i.ToString(CultureInfo.InvariantCulture), "");
                if (raw == null) continue;
                var text = raw.Trim();
                if (text == "") continue;
                present = true;
                count++;
            }
            if (!present)
            {
                var single = config.Get("set", "watchDir", "");
                if (!String.IsNullOrWhiteSpace(single)) count = 1;
            }
            return count;
        }

        private static List<PipelineStep<ExtractionTaskContext, ExtractionFrameContext>> StableSteps(
            IEnumerable<PipelineStep<ExtractionTaskContext, ExtractionFrameContext>> source)
        {
            var list = new List<PipelineStep<ExtractionTaskContext, ExtractionFrameContext>>();
            if (source != null)
                foreach (var step in source) if (step != null) list.Add(step);
            for (var i = 1; i < list.Count; i++)
            {
                var current = list[i];
                var j = i - 1;
                while (j >= 0 && list[j].Order > current.Order)
                {
                    list[j + 1] = list[j];
                    j--;
                }
                list[j + 1] = current;
            }
            return list;
        }

        private static string ExtractFrameGroup(string id)
        {
            switch (id)
            {
                case "nested-mark": return "nested";
                case "output-final-rename":
                case "mojibake-auto":
                case "mojibake-tool":
                case "copy-outputs":
                    return "final";
                default:
                    return "root";
            }
        }

        private static FlowTraceDocument BuildExtract(ConfigSnapshot config)
        {
            var request = new ExtractionRequest
            {
                Config = config,
                Layout = Flag(config, "extractToSameNameFolder", false) ? "archive-name" : "smart",
                Nesting = Flag(config, "nesting", false),
                NestingMuilt = Flag(config, "nestingMuilt", false),
                DeleteIntermediate = Flag(config, "delIntermediate", true),
                CopyTo = Flag(config, "copyTo", false),
                CopyToDir = config.ResolvePath("copyToDir"),
                DelAfterCopy = Flag(config, "delAfterCopy", false),
                DelSource = Flag(config, "delSource", false),
                DelWhenHasPass = Flag(config, "delWhenHasPass", false),
                MojibakeFix = Flag(config, "mojibakeFix", true),
                RulesOn = true,
                Precheck = Flag(config, "extractPrecheck", true),
                EmbeddedAuto = Flag(config, "embeddedAuto", true)
            };
            return BuildExtraction(request);
        }

        public static FlowTraceDocument BuildExtraction(ExtractionRequest request)
        {
            var config = request.Config;
            var ctx = new ExtractionTaskContext(request);
            var pipeline = ExtractionService.BuildPipeline();
            var registered = StableSteps(pipeline.RegisteredSteps());
            var rootFrame = new ExtractionFrameContext { Layout = request.Layout, FolderName = request.FolderName ?? "", IsNested = false, NestingDepth = 0 };
            var finalFrame = new ExtractionFrameContext { IsFinalize = true };
            var nestedOn = request.Nesting || request.NestingMuilt;
            var rootSteps = new FlowFrameInfo { Id = "1", Depth = 0, Label = "嵌套解压帧", Status = "Pipeline 注册" };
            var finalSteps = new FlowFrameInfo { Id = "2", Depth = 0, Label = "任务收尾帧", Status = "Pipeline 注册" };
            var enabledCount = 0;
            var total = 0;
            foreach (var step in registered)
            {
                var group = ExtractFrameGroup(step.Id);
                if (group == "nested")
                {
                    rootSteps.Steps.Add(new FlowStepInfo
                    {
                        Order = step.Order, Id = step.Id,
                        Status = nestedOn ? "嵌套帧专用" : "未启用",
                        Detail = ExtractDetail(step.Id, config, request)
                    });
                    continue;
                }
                var frame = group == "final" ? finalFrame : rootFrame;
                var active = step.When == null || step.When(ctx, frame);
                total++;
                if (active) enabledCount++;
                var target = group == "final" ? finalSteps : rootSteps;
                target.Steps.Add(new FlowStepInfo
                {
                    Order = step.Order, Id = step.Id,
                    Status = active ? "已启用" : "未启用",
                    Detail = ExtractDetail(step.Id, config, request)
                });
            }
            var excludeCount = RuleCount(config, "excludeExt", "excludeName", "deleteExp");
            var renameCount = RuleCount(config, "renameExt", "renameName", "renameExp");
            var doc = new FlowTraceDocument
            {
                Title = FlowTrace.ExtractTitle,
                Meta = "启用 " + enabledCount + " / " + total + " 步 · 嵌套 " + (nestedOn ? "开" : "关") +
                    " · 复制 " + (request.CopyTo ? "开" : "关") +
                    " · 规则 排除/删除 " + excludeCount + " 项 · 改名 " + renameCount + " 项",
                State = "configured",
                Updated = FlowTrace.ConfiguredStamp
            };
            doc.Frames.Add(rootSteps);
            if (finalSteps.Steps.Count > 0) doc.Frames.Add(finalSteps);
            return doc;
        }

        private static string ExtractDetail(string id, ConfigSnapshot config, ExtractionRequest request)
        {
            switch (id)
            {
                case "nested-mark": return "仅嵌套帧入栈/回溯清理中间包（递归复用同一流程）";
                case "frame-setup": return "创建隔离临时目录、准备帧上下文";
                case "archive-scan":
                    return request.EmbeddedAuto == false
                        ? "自动识别已关闭：仅按扩展名门禁"
                        : "内嵌探测 / 切片 / --as-ext 别名";
                case "embedded-extract":
                    return "7-Zip 列目录 / 密码探测 / 解压 / 回退引擎；自动识别 " +
                        (request.EmbeddedAuto == false ? "关" : "开") + " · 预检 " +
                        ((request.Precheck ?? true) ? "开" : "关");
                case "output-rules":
                    return "应用排除/删除规则并清理空目录：" + ExcludeDeleteSummary(config) + "；改名规则见最终产物改名";
                case "layout-direct": return "直接输出到目标目录";
                case "layout-folder": return "同名文件夹布局" + (request.Layout == "archive-name" ? "（extractToSameNameFolder 开）" : "");
                case "layout-smart": return "智能布局：单顶层保留，多顶层直接放入";
                case "nested-expand":
                    return (request.Nesting || request.NestingMuilt)
                        ? "嵌套展开：nesting " + (request.Nesting ? "开" : "关") +
                          " · nestingMuilt " + (request.NestingMuilt ? "开" : "关")
                        : "嵌套已关闭：仅解压外层压缩包";
                case "output-final-rename":
                    return "全部嵌套完成后重命名最终产物：" + RenameSummary(config);
                case "mojibake-auto":
                    return "乱码检测 / 自动还原：" + (request.MojibakeFix ? "开" : "关");
                case "mojibake-tool":
                    return "乱码无法自动还原/用户拒绝时调用外部工具并跳过自动复制：" + (request.MojibakeFix ? "开" : "关");
                case "copy-outputs":
                    if (!request.CopyTo) return "复制到目标目录：未启用";
                    return "复制到目标目录：" + (String.IsNullOrEmpty(request.CopyToDir) ? "未设置" : request.CopyToDir) +
                        " · 复制后删除原产物：" + (request.DelAfterCopy ? "开" : "关");
                default: return "";
            }
        }
    }

    /// <summary>预览会话/探测步骤注册表（与 PreviewStandaloneHost 实际阶段一致）。</summary>
    public static class PreviewFlowSpec
    {
        public static List<FlowStepSpec> SessionSteps()
        {
            return new List<FlowStepSpec>
            {
                new FlowStepSpec("preview-connect", 10),
                new FlowStepSpec("preview-load", 20),
                new FlowStepSpec("preview-probe-plan", 30),
                new FlowStepSpec("preview-password", 40),
                new FlowStepSpec("preview-node-probe", 50),
                new FlowStepSpec("preview-close", 90)
            };
        }

        public static List<FlowStepSpec> ProbeSteps()
        {
            return new List<FlowStepSpec>
            {
                new FlowStepSpec("depth-guard", 5),
                new FlowStepSpec("direct-expand", 20),
                new FlowStepSpec("embedded-expand", 30),
                new FlowStepSpec("probe-cleanup", 40)
            };
        }

        public static string Detail(string id, ConfigSnapshot config)
        {
            config = config ?? new ConfigSnapshot("", "", "");
            var maxNested = Math.Max(1, FlowConfigBuilder.IntValue(config, "previewMaxNested", 30));
            var budget = Math.Max(1, FlowConfigBuilder.IntValue(config, "previewPasswordBudgetSec", 15));
            var maxCandidates = Math.Max(1, FlowConfigBuilder.IntValue(config, "previewMaxProbeCandidates", 60));
            var maxEmbedded = Math.Max(0, FlowConfigBuilder.IntValue(config, "previewMaxEmbeddedProbes", 12));
            var maxMb = Math.Max(1, FlowConfigBuilder.IntValue(config, "previewMaxProbeMB", 10240));
            var cacheOn = FlowConfigBuilder.Flag(config, "previewCache", true);
            var autoOn = FlowConfigBuilder.Flag(config, "previewAutoProbe", true);
            var embOn = FlowConfigBuilder.Flag(config, "embeddedAuto", true);
            switch (id)
            {
                case "preview-connect": return "连接设置窗口 / 初始化预览状态";
                case "preview-load":
                    return "读取目录 / 编码 / 规则投影（排除/删除 " +
                        FlowConfigBuilder.RuleCount(config, "excludeExt", "excludeName", "deleteExp") + " 项 · 改名 " +
                        FlowConfigBuilder.RuleCount(config, "renameExt", "renameName", "renameExp") + " 项）";
                case "preview-probe-plan":
                    return "缓存 " + (cacheOn ? "开" : "关") + " / 密码门 / 候选计划（上限 " + maxNested +
                        " 层 · 候选 " + maxCandidates + " · 内嵌探测 " + maxEmbedded + "）";
                case "preview-password": return "密码库 / 解锁 / 手动（自动尝试预算 " + budget + " 秒）";
                case "preview-node-probe": return "逐层探测（可递归嵌套）；自动探测 " + (autoOn ? "开" : "关");
                case "preview-close": return "断开连接 / 清理预览临时目录";
                case "depth-guard": return "层数 / 数量 / 体积限制（上限 " + maxNested + " 层 · " + maxMb + " MB）";
                case "direct-expand": return "按当前后缀直接展开";
                case "embedded-expand": return "内嵌压缩包探测（可递归嵌套）；内嵌识别 " + (embOn ? "开" : "关");
                case "probe-cleanup": return "回溯清理探测临时项";
                default: return "";
            }
        }

        public static FlowTraceDocument BuildConfigured(ConfigSnapshot config)
        {
            config = config ?? new ConfigSnapshot("", "", "");
            var autoOn = FlowConfigBuilder.Flag(config, "previewAutoProbe", true);
            var embOn = FlowConfigBuilder.Flag(config, "embeddedAuto", true);
            var cacheOn = FlowConfigBuilder.Flag(config, "previewCache", true);
            var maxNested = Math.Max(1, FlowConfigBuilder.IntValue(config, "previewMaxNested", 30));
            var doc = new FlowTraceDocument
            {
                Title = FlowTrace.PreviewTitle,
                Meta = "自动探测 " + (autoOn ? "开" : "关") + " · 内嵌 " + (embOn ? "开" : "关") +
                    " · 嵌套层上限 " + maxNested + " · 缓存 " + (cacheOn ? "开" : "关") +
                    "（只投影，不解压/复制/删除） · 规则 排除/删除 " +
                    FlowConfigBuilder.RuleCount(config, "excludeExt", "excludeName", "deleteExp") + " 项 · 改名 " +
                    FlowConfigBuilder.RuleCount(config, "renameExt", "renameName", "renameExp") + " 项",
                State = "configured",
                Updated = FlowTrace.ConfiguredStamp
            };
            var session = new FlowFrameInfo { Id = "1", Depth = 0, Label = "预览会话", Status = "Pipeline 注册" };
            foreach (var spec in SessionSteps())
            {
                if (spec.Id == "preview-close") continue;
                var enabled = autoOn || spec.Id == "preview-connect" || spec.Id == "preview-load" ||
                    spec.Id == "preview-probe-plan" || spec.Id == "preview-password";
                session.Steps.Add(new FlowStepInfo
                {
                    Order = spec.Order, Id = spec.Id, Status = enabled ? "已启用" : "未启用",
                    Detail = Detail(spec.Id, config)
                });
            }
            var probe = new FlowFrameInfo { Id = "2", Depth = 0, Label = "嵌套预览帧", Status = "Pipeline 注册" };
            foreach (var spec in ProbeSteps())
            {
                var enabled = autoOn;
                if (spec.Id == "embedded-expand" && !embOn) enabled = false;
                probe.Steps.Add(new FlowStepInfo
                {
                    Order = spec.Order, Id = spec.Id, Status = enabled ? "已启用" : "未启用",
                    Detail = Detail(spec.Id, config)
                });
            }
            var close = new FlowFrameInfo { Id = "3", Depth = 0, Label = "预览收尾帧", Status = "Pipeline 注册" };
            close.Steps.Add(new FlowStepInfo
            {
                Order = 90, Id = "preview-close", Status = "已启用", Detail = Detail("preview-close", config)
            });
            doc.Frames.Add(session);
            doc.Frames.Add(probe);
            doc.Frames.Add(close);
            return doc;
        }
    }

    /// <summary>监听会话/扫描周期步骤注册表（与 WatchServiceHost / WatchServiceCore 实际阶段一致）。</summary>
    public static class WatchFlowSpec
    {
        public static List<FlowStepSpec> SessionSteps()
        {
            return new List<FlowStepSpec>
            {
                new FlowStepSpec("watch-startup", 10),
                new FlowStepSpec("watch-settings", 20),
                new FlowStepSpec("watch-loop", 30),
                new FlowStepSpec("watch-cleanup", 100)
            };
        }

        public static List<FlowStepSpec> CycleSteps()
        {
            return new List<FlowStepSpec>
            {
                new FlowStepSpec("watch-notify-sync", 5),
                new FlowStepSpec("watch-notify-flush", 10),
                new FlowStepSpec("watch-prune", 20),
                new FlowStepSpec("watch-scan", 30),
                new FlowStepSpec("watch-recover", 40),
                new FlowStepSpec("watch-pending-volumes", 50),
                new FlowStepSpec("watch-stable", 60),
                new FlowStepSpec("watch-prompt", 70),
                new FlowStepSpec("watch-dispatch", 80),
                new FlowStepSpec("watch-after", 85),
                new FlowStepSpec("watch-wait", 90),
                new FlowStepSpec("watch-cycle-cleanup", 100)
            };
        }

        public static List<FlowStepSpec> AllSteps()
        {
            var steps = SessionSteps();
            steps.AddRange(CycleSteps());
            return steps;
        }

        public static string Detail(string id, ConfigSnapshot config)
        {
            config = config ?? new ConfigSnapshot("", "", "");
            var enabled = FlowConfigBuilder.Flag(config, "watchEnabled", false);
            var auto = FlowConfigBuilder.Flag(config, "watchAuto", false);
            var notifyOn = FlowConfigBuilder.Flag(config, "watchNotifyEnabled", true) &&
                (FlowConfigBuilder.Flag(config, "watchNotifyStartup", true) ||
                 FlowConfigBuilder.Flag(config, "watchNotifyExtractStart", true) ||
                 FlowConfigBuilder.Flag(config, "watchNotifyExtractDone", true)) ||
                FlowConfigBuilder.Flag(config, "watchShowChain", false);
            var recursive = FlowConfigBuilder.Flag(config, "watchRecursive", true);
            var interval = config.Get("watchInterval");
            var stable = config.Get("watchStable");
            switch (id)
            {
                case "watch-startup": return "单实例锁 / 所有权 / 状态载入";
                case "watch-settings":
                    return "读取监视/自动/通知配置（监视 " + (enabled ? "开" : "关") +
                        " · 自动解压 " + (auto ? "开" : "关") + " · 通知 " + (notifyOn ? "开" : "关") + "）";
                case "watch-loop": return "循环调度扫描周期（间隔 " + interval + " 秒）";
                case "watch-cleanup": return "回溯：关闭句柄 / 释放锁 / 清理";
                case "watch-notify-sync": return "同步目录事件通知句柄（递归 " + (recursive ? "开" : "关") + "）";
                case "watch-notify-flush": return "应用目录事件 / 溢出对账";
                case "watch-prune": return "清理失效处理标记";
                case "watch-scan": return "扫描监视目录（" + FlowConfigBuilder.WatchDirCount(config) + " 个目录）";
                case "watch-recover": return "恢复 .解压中 遗留 / 清理失效项";
                case "watch-pending-volumes": return "分卷暂存 / 补齐后继续";
                case "watch-stable": return "稳定性检查 / 占用重试（稳定期 " + stable + " 秒）";
                case "watch-prompt": return "自动处理或弹窗询问（自动解压 " + (auto ? "开" : "关") + "）";
                case "watch-dispatch": return "调用解压流水线（被监视文件）";
                case "watch-after": return "回溯：复查分卷 / 等待下一次扫描";
                case "watch-wait": return "等待目录事件 / 间隔 / 稳定期";
                case "watch-cycle-cleanup": return "回溯：清理本轮临时扫描状态";
                default: return "";
            }
        }

        public static FlowTraceDocument BuildConfigured(ConfigSnapshot config)
        {
            config = config ?? new ConfigSnapshot("", "", "");
            var enabled = FlowConfigBuilder.Flag(config, "watchEnabled", false);
            var auto = FlowConfigBuilder.Flag(config, "watchAuto", false);
            var notifyOn = FlowConfigBuilder.Flag(config, "watchNotifyEnabled", true) &&
                (FlowConfigBuilder.Flag(config, "watchNotifyStartup", true) ||
                 FlowConfigBuilder.Flag(config, "watchNotifyExtractStart", true) ||
                 FlowConfigBuilder.Flag(config, "watchNotifyExtractDone", true)) ||
                FlowConfigBuilder.Flag(config, "watchShowChain", false);
            var doc = new FlowTraceDocument
            {
                Title = FlowTrace.WatchTitle,
                State = "configured",
                Updated = FlowTrace.ConfiguredStamp
            };
            var enabledCount = 0;
            var session = new FlowFrameInfo
            {
                Id = "1", Depth = 0, Label = "监听会话", Status = enabled ? "已启用" : "未启用"
            };
            foreach (var spec in SessionSteps())
            {
                var active = spec.Id == "watch-loop" ? enabled : true;
                if (active) enabledCount++;
                session.Steps.Add(new FlowStepInfo
                {
                    Order = spec.Order, Id = spec.Id, Status = active ? "已启用" : "未启用",
                    Detail = Detail(spec.Id, config)
                });
            }
            var cycle = new FlowFrameInfo
            {
                Id = "2", Depth = 1, Label = "监听扫描周期", Status = enabled ? "已启用" : "未启用"
            };
            foreach (var spec in CycleSteps())
            {
                var active = enabled;
                var status = active ? "已启用" : "未启用";
                if (active && spec.Id == "watch-prompt" && auto) status = "已跳过";
                if (status == "已启用") enabledCount++;
                cycle.Steps.Add(new FlowStepInfo
                {
                    Order = spec.Order, Id = spec.Id, Status = status,
                    Detail = Detail(spec.Id, config)
                });
            }
            doc.Frames.Add(session);
            doc.Frames.Add(cycle);
            doc.Meta = "监视 " + (enabled ? "开" : "关") + " · 自动解压 " + (auto ? "开" : "关") +
                " · 通知 " + (notifyOn ? "开" : "关") + " · 启用 " + enabledCount + " 步";
            return doc;
        }
    }
}
