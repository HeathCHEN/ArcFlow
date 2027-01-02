using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ArcFlow.Core
{
    public static class UiText
    {
        public const string Chinese = "zh-CN";
        public const string English = "en";

        private static readonly Dictionary<string, string> EnglishText = LoadStrings();
        private static readonly List<PatternRule> Patterns = BuildPatterns();

        private static string currentLanguage = Chinese;
        public static string Current { get { return currentLanguage; } }
        public static bool IsEnglish { get { return currentLanguage == English; } }

        public static string Normalize(string value)
        {
            string text = (value ?? "").Trim().ToLowerInvariant();
            if (text == "en" || text == "en-us" || text == "en-gb" || text == "english")
                return English;
            return Chinese;
        }

        public static string T(string text)
        {
            return Translate(text, Current);
        }

        public static string T(string text, string language)
        {
            return Translate(text, language);
        }

        // Localize a "{1}"-style template first, then format its arguments so
        // English and Chinese keep the same placeholders as the TSV sources.
        public static string Format(string template, params object[] args)
        {
            var translated = T(template);
            if (string.IsNullOrEmpty(translated) || args == null) return translated;
            return Regex.Replace(translated, @"\{(\d+)\}", match =>
            {
                int index;
                if (!Int32.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out index)
                    || index < 1 || index > args.Length)
                    return match.Value;
                return args[index - 1] == null ? "" : Convert.ToString(args[index - 1], CultureInfo.InvariantCulture);
            });
        }

        public static void SetCurrent(string language)
        {
            currentLanguage = Normalize(language);
        }

        private static Dictionary<string, string> LoadStrings()
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            var assembly = typeof(UiText).Assembly;
            foreach (var resourceName in new[] { "LocalizationStrings.tsv", "LocalizationExtra.tsv" })
            {
                using (Stream stream = assembly.GetManifestResourceStream(resourceName))
                using (var reader = new StreamReader(stream, new UTF8Encoding(false)))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.Length == 0 || line[0] == '#') continue;
                        int tab = line.IndexOf('\t');
                        if (tab <= 0) continue;
                        map.Add(Unescape(line.Substring(0, tab)), Unescape(line.Substring(tab + 1)));
                    }
                }
            }
            return map;
        }

        private static string Unescape(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('\\') < 0)
                return text;
            var builder = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\\' && i + 1 < text.Length)
                {
                    char next = text[i + 1];
                    if (next == 'n') { builder.Append('\n'); i++; continue; }
                    if (next == 'r') { builder.Append('\r'); i++; continue; }
                    if (next == 't') { builder.Append('\t'); i++; continue; }
                    if (next == 's' && i + 2 == text.Length) { builder.Append(' '); i++; continue; }
                    if (next == '\\') { builder.Append('\\'); i++; continue; }
                }
                builder.Append(c);
            }
            return builder.ToString();
        }

        private sealed class PatternRule
        {
            internal Regex Pattern;
            internal string Replacement;
        }

        private static void AddPattern(List<PatternRule> list, string pattern, string replacement)
        {
            list.Add(new PatternRule {
                Pattern = new Regex(pattern, RegexOptions.Singleline | RegexOptions.CultureInvariant),
                Replacement = replacement
            });
        }

        private static List<PatternRule> BuildPatterns()
        {
            var list = new List<PatternRule>();
            AddPattern(list, @"^检查完成：(\d+) 正常，(\d+) 失败，(\d+) 缺卷$", "Check complete: $1 passed, $2 failed, $3 missing volumes");
            AddPattern(list, @"^分卷齐全，检查通过: (\d+) 卷$", "Check passed: all $1 volumes present");
            AddPattern(list, @"^检查失败（7-Zip 退出码 (-?\d+)）$", "Check failed (7-Zip exit code $1)");
            AddPattern(list, @"^分卷不齐全，停止解压：找不到第一卷（(.+?)）；文件不存在或无法读取$", "Incomplete volume set: first volume not found ($1); file is missing or unreadable");
            AddPattern(list, @"^分卷不齐全，停止解压：(.+?) 之后缺少后续分卷（现有 (\d+) 卷总大小不足）$", "Incomplete volume set: missing volumes after $1 ($2 existing volumes are too small)");
            AddPattern(list, @"^分卷不齐全，停止解压：(.+?) 之后缺少后续分卷$", "Incomplete volume set: missing volumes after $1");
            AddPattern(list, @"^分卷不齐全，停止解压：(.*)$", "Incomplete volume set: $1");
            AddPattern(list, @"^分卷为空（可能还没下载完整）：(.*)$", "Empty volume (download may be incomplete): $1");
            AddPattern(list, @"^分卷不完整，可能最后一卷还没下载完：(.*)$", "Incomplete volume set; the last volume may still be downloading: $1");
            AddPattern(list, @"^找不到第一卷：（(.+?)）；文件不存在或无法读取$", "First volume not found: $1 (missing or unreadable)");
            AddPattern(list, @"^已检查 (\d+) 个候选，展开 (\d+) 个压缩包$", "Checked $1 candidates and expanded $2 archives");
            AddPattern(list, @"^输出: (\d+) 个文件 / (\d+) 字节$", "Output: $1 files / $2 bytes");
            AddPattern(list, @"^密码候选: (\d+) 个$", "Password candidates: $1");
            AddPattern(list, @"^……另有 (\d+) 项$", "…and $1 more");
            AddPattern(list, @"^流程步骤 (.*)$", "Pipeline step $1");
            AddPattern(list, @"^嵌套帧 (\d+)$", "Nested frame $1");
            AddPattern(list, @"^处理未成功，退出码 (\d+)$", "Task failed with exit code $1");
            AddPattern(list, @"^(.+)：已清理 (\d+) 条监视记录，保留 (\d+) 条。未删除源文件或解压产物。$", "$2 watch records removed, $3 retained. No sources or outputs were deleted.");
            AddPattern(list, @"^当前版本 (.+)$", "Current version $1");
            AddPattern(list, @"^修改时间 (.+)$", "Modified $1");
            AddPattern(list, @"^可更新至 (.*)$", "Update available: $1");
            AddPattern(list, @"^(\d+) 条密码$", "$1 passwords");
            AddPattern(list, @"^「(.+?)」请输入 (\d+) 到 (\d+) 之间的整数，已恢复有效值。$", "\"$1\" must be an integer between $2 and $3; restored a valid value.");
            AddPattern(list, @"^配置已导入。原配置已备份到程序目录中的「(.+)」。$", "Settings imported. The previous settings were backed up to \"$1\" in the program folder.");
            AddPattern(list, @"^保存设置失败。 (.*)$", "Failed to save settings. $1");
            AddPattern(list, @"^设置保存失败，是否关闭窗口？\n\n(.*)$", "Failed to save settings. Close the window anyway?\n\n$1");
            AddPattern(list, @"^删除空分类「(.+)」？$", "Delete empty category \"$1\"?");
            AddPattern(list, @"^(.*?) 菜单名称设为「(.+?)」。$", "$1 Menu name set to \"$2\".");
            AddPattern(list, @"^(.*) 等 (\d+) 项$", "$1 (+$2 more)");
            AddPattern(list, @"^总耗时 ≥ (.+)$", "Total time ≥ $1");
            AddPattern(list, @"^总耗时 (.+)$", "Total time $1");
            AddPattern(list, @"^共 (\d+) 条记录$", "$1 records");
            AddPattern(list, @"^共 (\d+) 条记录（筛选出 (\d+) 条）$", "$1 records ($2 shown)");
            AddPattern(list, @"^另有 (\d+) 项未显示，可切到「文字详情」查看$", "$1 more items not shown; switch to Text details to view");
            AddPattern(list, @"^开始 \+(\d+(?:\.\d+)?) 毫秒，持续 (\d+(?:\.\d+)?) 毫秒$", "Start +$1 ms, duration $2 ms");
            AddPattern(list, @"^(\d+(?:\.\d+)?) 毫秒(.*)$", "$1 ms$2");
            AddPattern(list, @"^(\d+(?:\.\d+)?) 秒$", "$1 s");
            AddPattern(list, @"^(\d+(?:\.\d+)?) 秒(.*)$", "$1 s$2");
            AddPattern(list, @"^(\d+) 分 ?(.*)$", "$1 min $2");
            AddPattern(list, @"^(.+)，未测量$", "$1, not measured");
            AddPattern(list, @"^(.+)，最耗时$", "$1, slowest");
            AddPattern(list, @"^展开剩余 (\d+) 条$", "Show $1 more");
            AddPattern(list, @"^文件夹中的 (.+) 无法读取，请检查权限。$", "Cannot read $1 in folder; check permissions.");
            AddPattern(list, @"^文件夹中没有「(.+)」。$", "No such file in folder: \"$1\".");
            AddPattern(list, @"^无法识别环境变量 (.+?)，请检查变量名或填写完整路径。$", "Unrecognized environment variable $1; check the variable name or enter a full path.");
            AddPattern(list, @"^打开(.+)$", "Open $1");
            AddPattern(list, @"^显示(.+)$", "Show $1");
            AddPattern(list, @"^界面语言$", "Interface language");
            AddPattern(list, @"^语言$", "Language");
            AddPattern(list, @"^简体中文$", "简体中文");
            AddPattern(list, @"^主页设置$", "Home settings");
            AddPattern(list, @"^(.+)设置$", "$1 settings");
            AddPattern(list, @"^(.*)，已选中；当前显示(.*)$", "$1, selected; currently $2");
            AddPattern(list, @"^(.*)；当前显示(.*)$", "$1; currently $2");
            AddPattern(list, @"^当前显示(.*)$", "Currently $1");
            AddPattern(list, @"^清空失败：(.*)$", "Clear failed: $1");
            AddPattern(list, @"^复制失败：(.*)$", "Copy failed: $1");
            AddPattern(list, @"^打开目录失败：(.*)$", "Open folder failed: $1");
            AddPattern(list, @"^打开产物失败：(.*)$", "Open output failed: $1");
            AddPattern(list, @"^检查: (.+)$", "Check: $1");
            AddPattern(list, @"^任务 (\d+)：(.+)$", "Task $1: $2");
            AddPattern(list, @"^折叠或展开 (.+)$", "Collapse or expand $1");
            AddPattern(list, @"^共 (\d+) 项 / (.+)$", "$1 items / $2");
            AddPattern(list, @"^(\d+) 个文件 / (.+)$", "$1 files / $2");
            // AHK/task/watch dynamic messages shared with Settings UI.
            AddPattern(list, @"^未知设置项：(.*)$", "Unknown setting: $1");
            AddPattern(list, @"^未知设置列表：(.*)$", "Unknown setting list: $1");
            AddPattern(list, @"^找不到文件：(.*)$", "File not found: $1");
            AddPattern(list, @"^源文件或文件夹已不存在：(.*)$", "Source file or folder no longer exists: $1");
            AddPattern(list, @"^无法打开缓存文件夹：(.*)$", "Cannot open cache folder: $1");
            AddPattern(list, @"^监视文件夹不存在：(.*)$", "Watch folder does not exist: $1");
            AddPattern(list, @"^启动更新失败：(.*)$", "Failed to start update: $1");
            AddPattern(list, @"^启动回滚失败：(.*)$", "Failed to start rollback: $1");
            AddPattern(list, @"^清理失效处理标记失败：(.*)$", "Failed to clean stale markers: $1");
            AddPattern(list, @"^保存设置失败：(.*)$", "Failed to save settings: $1");
            AddPattern(list, @"^密码库读取失败：(.*)$", "Failed to read password library: $1");
            AddPattern(list, @"^已按字典格式导出 (\d+) 条密码$", "Exported $1 passwords in dictionary format");
            AddPattern(list, @"^已导入 (\d+) 条密码$", "Imported $1 passwords");
            AddPattern(list, @"^已清理 (\d+) 个预览缓存文件。$", "Cleared $1 preview cache files.");
            AddPattern(list, @"^已清理 (\d+) 条失效处理标记，仍存在的产物标记已保留。$", "Cleaned $1 stale markers; markers for existing outputs were kept.");
            AddPattern(list, @"^已清理旧版 ArcFlow 菜单项：(.*)$", "Cleaned legacy ArcFlow menu entries: $1");
            AddPattern(list, @"^同名 ArcFlow 右键键归属不明或属于其他程序，已保留未改写：(.*)$", "Context-menu key with the same name is unowned or belongs to another program; kept unchanged: $1");
            AddPattern(list, @"^监视设置已保存，但后台进程操作失败：(.*)$", "Watch settings saved, but background process operation failed: $1");
            AddPattern(list, @"^注册表备份失败：(.*)$", "Registry backup failed: $1");
            AddPattern(list, @"^无法创建注册表备份目录：(.*)$", "Cannot create registry backup folder: $1");
            AddPattern(list, @"^已保存经典菜单设置，但重启资源管理器失败：(.*)$", "Classic menu settings saved, but restarting Explorer failed: $1");
            AddPattern(list, @"^产物已移动或删除：(.*)$", "Output moved or deleted: $1");
            AddPattern(list, @"^已注册发送到菜单$", "Registered Send To menu");
            AddPattern(list, @"^已删除发送到菜单$", "Removed Send To menu");
            AddPattern(list, @"^密码库读取超时（网络共享无响应）：(.*)$", "Password library read timed out (network share not responding): $1");
            AddPattern(list, @"^密码库文件不存在，无法导出配置：(.*)$", "Password library file does not exist; cannot export settings: $1");
            AddPattern(list, @"^密码库文件不存在：(.*)$", "Password library file does not exist: $1");
            AddPattern(list, @"^正在处理，请在任务结束后再拖入文件$", "Processing; drop files again after the current task finishes");
            AddPattern(list, @"^这条任务记录已移出列表$", "This task record is no longer in the list");
            AddPattern(list, @"^发现 (\d+) 个可解压的压缩包$", "$1 archives ready to extract");
            AddPattern(list, @"^结果：成功$", "Result: Success");
            AddPattern(list, @"^结果：失败（(.*)）$", "Result: Failed ($1)");
            AddPattern(list, @"^结果：未完成（(.*)）$", "Result: Incomplete ($1)");
            AddPattern(list, @"^结果：已取消$", "Result: Cancelled");
            AddPattern(list, @"^结果：已跳过（(.*)）$", "Result: Skipped ($1)");
            AddPattern(list, @"^监视结果: (.*)$", "Watch result: $1");
            AddPattern(list, @"^压缩包: (.*) 偏移 (\d+)（从 0 起算）$", "Archive: $1 offset $2 (0-based)");
            AddPattern(list, @"^(\.[A-Za-z0-9]+) 偏移 (\d+)（从 0 起算）$", "$1 offset $2 (0-based)");
            AddPattern(list, @"^开始解压：(.*)$", "Extraction started: $1");
            AddPattern(list, @"^解压完成：(.+)$", "Extraction completed: $1");
            AddPattern(list, @"^复制完成：(.+)$", "Copy completed: $1");
            AddPattern(list, @"^耗时 (.*)$", "Duration $1");
            AddPattern(list, @"^经过(.+)后，(.*)$", "After $1, $2");
            AddPattern(list, @"^任务 (.*)$", "Task $1");
            AddPattern(list, @"^（当前查看）$", " (current)");
            AddPattern(list, @"^等待输入$", "Waiting for input");
            AddPattern(list, @"^排队中$", "Queued");
            AddPattern(list, @"^排队等待$", "Waiting in queue");
            AddPattern(list, @"^成功$", "Success");
            AddPattern(list, @"^失败$", "Failed");
            AddPattern(list, @"^已取消$", "Cancelled");
            AddPattern(list, @"^已跳过$", "Skipped");
            AddPattern(list, @"^部分成功$", "Partial success");
            AddPattern(list, @"^已中断$", "Interrupted");
            AddPattern(list, @"^跳过$", "Skipped");
            AddPattern(list, @"^等待$", "Waiting");
            AddPattern(list, @"^处理中$", "Processing");
            AddPattern(list, @"^已解压$", "Extracted");
            AddPattern(list, @"^解压$", "Extract");
            AddPattern(list, @"^压缩$", "Compress");
            AddPattern(list, @"^复制$", "Copy");
            AddPattern(list, @"^日志$", "Log");
            AddPattern(list, @"^选择 (.+)$", "Select $1");
            // 预览密码阶段动态计数文案（英文预览不得混入中文）。
            AddPattern(list, @"^正在尝试密码库（第 (\d+)/(\d+) 条）$", "Trying password library ($1/$2)");
            AddPattern(list, @"^正在尝试用内层压缩包密码（第 (\d+)/(\d+) 条）…$", "Trying inner archive password ($1/$2)…");
            AddPattern(list, @"^正在尝试用密码（第 (\d+)/(\d+) 条）…$", "Trying password ($1/$2)…");
            AddPattern(list, @"^密码库校验超时，已试 (\d+) 条$", "Password library check timed out after $1 attempt(s)");
            AddPattern(list, @"^密码库没有解开（已试 (\d+) 条）$", "Password library could not unlock the archive ($1 tried)");
            AddPattern(list, @"^密码库没有解开内层压缩包（已试 (\d+) 条）$", "Password library could not unlock the inner archive ($1 tried)");
            AddPattern(list, @"^密码库没有解开(.+?)（已试 (\d+) 条）$", "Password library could not unlock $1 ($2 tried)");
            AddPattern(list, @"^已知密码没有解开（已试 (\d+) 条）$", "Known passwords could not unlock the archive ($1 tried)");
            AddPattern(list, @"^已知密码没有解开内层压缩包（已试 (\d+) 条）$", "Known passwords could not unlock the inner archive ($1 tried)");
            AddPattern(list, @"^已知密码没有解开(.+?)（已试 (\d+) 条）$", "Known passwords could not unlock $1 ($2 tried)");
            AddPattern(list, @"^没有可用密码解开内层压缩包$", "No available password could unlock the inner archive");
            AddPattern(list, @"^没有可用密码解开$", "No available password could unlock the archive");
            AddPattern(list, @"^没有可用密码解开(.+)$", "No available password could unlock $1");
            AddPattern(list, @"^密码库未确认（已试 (\d+) 条，其中 (\d+) 条大条目无法快速校验）$", "Password library unconfirmed ($1 tried; $2 large entries could not be verified quickly)");
            AddPattern(list, @"^密码库未命中（已试 (\d+) 条）$", "No match in the password library ($1 tried)");
            AddPattern(list, @"^密码库没有解开内层压缩包（已试 (\d+) 条）。请输入这个压缩包的密码；取消可继续只读预览。$", "Password library could not unlock the inner archive ($1 tried). Enter the password for this archive; cancel to continue with read-only preview.");
            AddPattern(list, @"^已知密码没有解开内层压缩包（已试 (\d+) 条）。请输入这个压缩包的密码；取消可继续只读预览。$", "Known passwords could not unlock the inner archive ($1 tried). Enter the password for this archive; cancel to continue with read-only preview.");
            AddPattern(list, @"^已解压 (\d+) 个文件到 (.+)$", "Extracted $1 file(s) to $2");
            AddPattern(list, @"^解压此文件失败。\n(.*)$", "Failed to extract this file.\n$1");
            AddPattern(list, @"^批量解压失败。\n(.*)$", "Batch extraction failed.\n$1");
            AddPattern(list, @"^打开文件失败。\n(.*)$", "Failed to open file.\n$1");
            AddPattern(list, @"^无法启动智能解压。\n(.*)$", "Could not start Smart Extract.\n$1");
            AddPattern(list, @"^程序异常：(.*)$", "Program error: $1");
            AddPattern(list, @"^探测节点: (.*)$", "Probe node: $1");
            AddPattern(list, @"^无效的命令参数：(.*)$", "Invalid command option: $1");
            AddPattern(list, @"^选项应写在文件路径之前：(.*)$", "Options must precede file paths: $1");
            AddPattern(list, @"^输入路径不存在：(.*)$", "Input path does not exist: $1");
            AddPattern(list, @"^输出文件夹不存在：(.*)$", "Output folder does not exist: $1");
            AddPattern(list, @"^无效的扩展名：(.*)$", "Invalid extension: $1");
            AddPattern(list, @"^([a-z]+) 不接受位置参数。$", "$1 does not accept positional arguments.");
            AddPattern(list, @"^不能重复指定 (--[a-z-]+)。$", "Cannot specify $1 more than once.");
            AddPattern(list, @"^(--[a-z-]+) 可选值：(.*)$", "Valid values for $1: $2");
            AddPattern(list, @"^(--[a-z-]+) 需要有效的单个文件名或文件夹名。$", "$1 requires a single valid file or folder name.");
            AddPattern(list, @"^(--[a-z-]+) 需要绝对文件夹路径。$", "$1 requires an absolute folder path.");
            AddPattern(list, @"^--precheck-dir 需要已存在的绝对文件夹路径。(.*)$", "--precheck-dir requires an absolute path to an existing folder: $1");
            return list;
        }

        public static string Translate(string text, string language)
        {
            if (string.IsNullOrEmpty(text) || Normalize(language) != English)
                return text;
            string translated;
            if (EnglishText.TryGetValue(text, out translated))
                return translated;
            const string examplePrefix = "ArcFlow.exe ";
            if (text.StartsWith(examplePrefix, StringComparison.Ordinal)
                && EnglishText.TryGetValue(text.Substring(examplePrefix.Length), out translated))
                return examplePrefix + translated;
            if (text.StartsWith("检查失败: ", StringComparison.Ordinal))
                return "Check failed: " + TranslateInnerValue(text.Substring(6));
            foreach (var separator in new[] { ": ", "：" })
            {
                var pos = text.IndexOf(separator, StringComparison.Ordinal);
                if (pos > 0 && EnglishText.TryGetValue(text.Substring(0, pos + separator.Length), out translated))
                    return translated + Translate(text.Substring(pos + separator.Length), English);
            }
            return TranslateComposite(text);
        }

        private static string TranslateInner(string text, string prefix, string suffix, string format)
        {
            if (text.Length <= prefix.Length + suffix.Length)
                return text;
            if (!text.StartsWith(prefix, StringComparison.Ordinal) || !text.EndsWith(suffix, StringComparison.Ordinal))
                return text;
            string inner = text.Substring(prefix.Length, text.Length - prefix.Length - suffix.Length);
            string translatedInner = TranslateInnerValue(inner);
            return string.Format(format, translatedInner);
        }

        private static string TranslateInnerValue(string text)
        {
            string translated;
            if (EnglishText.TryGetValue(text, out translated))
                return translated;
            for (int i = 0; i < Patterns.Count; i++)
            {
                var rule = Patterns[i];
                if (rule.Pattern.IsMatch(text))
                    return rule.Pattern.Replace(text, rule.Replacement);
            }
            return text;
        }

        private static string TranslateComposite(string text)
        {
            int menuIndex = text.IndexOf(" 菜单名称设为「", StringComparison.Ordinal);
            if (menuIndex > 0 && text.EndsWith("」。", StringComparison.Ordinal))
            {
                string description = text.Substring(0, menuIndex);
                string menuName = text.Substring(menuIndex + " 菜单名称设为「".Length,
                    text.Length - menuIndex - " 菜单名称设为「".Length - 2);
                return Translate(description, English) + " Menu name set to \"" + TranslateMenuName(menuName) + "\".";
            }
            if (text.StartsWith("打开", StringComparison.Ordinal) && text.Length > 2)
                return "Open " + TranslateInnerValue(text.Substring(2));
            if (text.StartsWith("显示", StringComparison.Ordinal) && text.Length > 2)
                return "Show " + TranslateInnerValue(text.Substring(2));
            if (text.StartsWith("应用", StringComparison.Ordinal) && text.EndsWith("设置", StringComparison.Ordinal) && text.Length > 4)
                return "Apply " + TranslateInnerValue(text.Substring(2, text.Length - 4)) + " settings";
            if (text.EndsWith("的路径状态", StringComparison.Ordinal) && text.Length > 5)
                return TranslateInnerValue(text.Substring(0, text.Length - 5)) + " path status";
            if (text.StartsWith("折叠或展开 ", StringComparison.Ordinal) && text.Length > 6)
                return "Collapse or expand " + TranslateInnerValue(text.Substring(6));
            if (text.StartsWith("任务 ", StringComparison.Ordinal))
            {
                Match taskMatch = Regex.Match(text, @"^任务 (\d+)：(.+)$");
                if (taskMatch.Success)
                    return "Task " + taskMatch.Groups[1].Value + ": " + TranslateInnerValue(taskMatch.Groups[2].Value);
            }
            if (text.StartsWith("总耗时 ≥ ", StringComparison.Ordinal))
                return "Total time ≥ " + TranslateMeasure(text.Substring(5));
            if (text.StartsWith("总耗时 ", StringComparison.Ordinal))
                return "Total time " + TranslateMeasure(text.Substring(4));
            if (text.IndexOf('，') > 0)
            {
                string[] pieces = text.Split('，');
                bool changed = false;
                for (int i = 0; i < pieces.Length; i++)
                {
                    string piece = pieces[i];
                    string translatedPiece = Translate(piece, English);
                    if (translatedPiece != piece)
                    {
                        pieces[i] = translatedPiece;
                        changed = true;
                    }
                }
                if (changed)
                    return string.Join(", ", pieces);
            }
            int colon = text.IndexOf('：');
            if (colon > 0 && colon < text.Length - 1)
            {
                string left = text.Substring(0, colon);
                string right = text.Substring(colon + 1);
                string translatedLeft = Translate(left, English);
                string translatedRight = Translate(right, English);
                if (translatedLeft != left || translatedRight != right)
                    return translatedLeft + ": " + translatedRight;
            }
            int dot = text.IndexOf(" · ", StringComparison.Ordinal);
            if (dot > 0)
            {
                string left = text.Substring(0, dot);
                string right = text.Substring(dot + 3);
                string translatedLeft = Translate(left, English);
                string translatedRight = Translate(right, English);
                if (translatedLeft != left || translatedRight != right)
                    return translatedLeft + " · " + translatedRight;
            }
            for (int i = 0; i < Patterns.Count; i++)
            {
                var rule = Patterns[i];
                if (rule.Pattern.IsMatch(text))
                    return rule.Pattern.Replace(text, rule.Replacement);
            }
            return text;
        }

        private static string TranslateMenuName(string name)
        {
            return Translate(name, English);
        }

        public static bool HasTranslation(string text)
        {
            string ignored;
            return !string.IsNullOrEmpty(text) && EnglishText.TryGetValue(text, out ignored);
        }

        // Legacy task detail is stored as a composed multiline Chinese report.
        // Translate known labels/steps line-by-line so historical logs stay readable in English.
        public static string TranslateDetail(string text)
        {
            if (string.IsNullOrEmpty(text) || !IsEnglish)
                return text;
            string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (int i = 0; i < lines.Length; i++)
                lines[i] = TranslateDetailLine(lines[i]);
            return string.Join("\n", lines);
        }

        private static string TranslateDetailLine(string line)
        {
            if (line.StartsWith("- ", StringComparison.Ordinal))
            {
                string rest = line.Substring(2);
                int sep = rest.IndexOf(" · ", StringComparison.Ordinal);
                if (sep > 0)
                {
                    string namePart = rest.Substring(0, sep);
                    string tail = rest.Substring(sep + 3);
                    int sep2 = tail.IndexOf(" · ", StringComparison.Ordinal);
                    if (sep2 >= 0)
                    {
                        string measure = tail.Substring(0, sep2);
                        string status = tail.Substring(sep2 + 3);
                        return "- " + Translate(namePart, English) + " · " + TranslateMeasure(measure) + " · " + Translate(status, English);
                    }
                }
            }
            Match step = Regex.Match(line, @"^(\s*)(\d+)\.\s?(.*)$");
            if (step.Success)
                return step.Groups[1].Value + step.Groups[2].Value + ". " + TranslateStep(step.Groups[3].Value);
            string exact = Translate(line, English);
            if (exact != line)
                return exact;
            if (line.StartsWith("时间: ", StringComparison.Ordinal)) return "Time: " + line.Substring(4);
            if (line.StartsWith("操作: ", StringComparison.Ordinal)) return "Action: " + Translate(line.Substring(4), English);
            if (line.StartsWith("状态: ", StringComparison.Ordinal)) return "Status: " + Translate(line.Substring(4), English);
            if (line.StartsWith("总耗时: ", StringComparison.Ordinal)) return "Total time: " + TranslateMeasure(line.Substring(5));
            if (line.StartsWith("计时起点: ", StringComparison.Ordinal)) return "Timing start: from receiving the start command (time before first mark and MSIX entry time are excluded)";
            if (line.StartsWith("批次: ", StringComparison.Ordinal)) return "Batch: " + line.Substring(4);
            if (line.StartsWith("计时说明: ", StringComparison.Ordinal)) return "Timing note: pause time is not excluded; stage durations include pauses";
            if (line.StartsWith("结束时间未知: ", StringComparison.Ordinal)) return "End time unknown: the process was force-ended; stage end times use the last recorded event";
            if (line.StartsWith("密码: 外层 ", StringComparison.Ordinal)) return "Password: outer " + line.Substring("密码: 外层 ".Length);
            Match passwordEntry = Regex.Match(line, @"^密码: 嵌套第 (\d+) 层 (.*)$");
            if (passwordEntry.Success) return "Password: nested level " + passwordEntry.Groups[1].Value + " " + passwordEntry.Groups[2].Value;
            if (line.StartsWith("密码: ", StringComparison.Ordinal)) return "Password: " + line.Substring(4);
            if (line.StartsWith("参数: ", StringComparison.Ordinal)) return "Options: " + line.Substring(4);
            if (line.StartsWith("输入: ", StringComparison.Ordinal)) return "Input: " + line.Substring(4);
            if (line.StartsWith("产物: ", StringComparison.Ordinal)) return "Output: " + line.Substring(4);
            if (line.StartsWith("输出: ", StringComparison.Ordinal))
            {
                string rest = line.Substring(4);
                rest = Regex.Replace(rest, @"^(\d+) 个文件 / (.+?)（(\d+) 字节）$", "$1 files / $2 ($3 bytes)");
                return "Output: " + rest;
            }
            if (line.StartsWith("耗时分解（共 ", StringComparison.Ordinal))
            {
                string rest = line.Substring("耗时分解".Length);
                rest = Regex.Replace(rest, @"^（共 (\d+) 项(.*)）$", "Breakdown ($1 items$2)");
                rest = rest.Replace("，任务总耗时 ", ", total task time ");
                return "Timing " + TranslateMeasure(rest).Replace("Breakdown", "breakdown");
            }
            if (line.StartsWith("处理步骤（", StringComparison.Ordinal))
                return Regex.Replace(line, @"^处理步骤（(\d+) 项）$", "Processing steps ($1 items)");
            return TranslateStep(line);
        }

        public static string Measure(string text) { return IsEnglish ? TranslateMeasure(text) : text; }

        private static string TranslateMeasure(string text)
        {
            if (string.IsNullOrEmpty(text))
                return text;
            text = Regex.Replace(text, @"(\d+(?:\.\d+)?)\s*毫秒", "$1 ms");
            text = Regex.Replace(text, @"(\d+(?:\.\d+)?)\s*秒", "$1 s");
            text = Regex.Replace(text, @"(\d+)\s*分\s*", "$1 min ");
            text = Regex.Replace(text, @"(\d+(?:\.\d+)?)\s*KB", "$1 KB");
            text = Regex.Replace(text, @"(\d+)\s*字节", "$1 bytes");
            return text;
        }

        private static string TranslateStep(string line)
        {
            var translated = Translate(line, English);
            if (translated != line) return translated;
            var engine = Regex.Match(line, @"^(\[-?\d+\] )?(解压|压缩|复制|解压嵌套) <--> (.*)$");
            if (engine.Success) return engine.Groups[1].Value + Translate(engine.Groups[2].Value, English) + " <--> " + engine.Groups[3].Value;
            line = line.Replace("压缩包所在目录", "archive folder").Replace("<tmp>", "temporary folder").Replace("临时目录", "temporary folder");
            Match archiveOffset = Regex.Match(line, @"^压缩包: (\.\w+) 偏移 (\d+)（从 0 起算）$");
            if (archiveOffset.Success)
                return "Archive: " + archiveOffset.Groups[1].Value + " offset " + archiveOffset.Groups[2].Value + " (0-based)";
            Match embeddedOffset = Regex.Match(line, @"^内嵌压缩包: (\S+) 偏移 (\d+)（从 0 起算，结束 (.*?)）$");
            if (embeddedOffset.Success)
                return "Embedded archive: " + embeddedOffset.Groups[1].Value + " offset " + embeddedOffset.Groups[2].Value + " (0-based, end " + embeddedOffset.Groups[3].Value + ")";
            if (line.StartsWith("解压完成: ", StringComparison.Ordinal)) return "Extraction complete: " + line.Substring(6);
            if (line.StartsWith("解压未成功（返回值 ", StringComparison.Ordinal))
                return Regex.Replace(line, @"^解压未成功（返回值 (-?\d+)）: (.*)$", "Extraction failed (code $1): $2");
            if (line.StartsWith("压缩完成: ", StringComparison.Ordinal)) return "Compression complete: " + line.Substring(6);
            if (line.StartsWith("压缩未成功（返回值 ", StringComparison.Ordinal))
                return Regex.Replace(line, @"^压缩未成功（返回值 (-?\d+)）: (.*)$", "Compression failed (code $1): $2");
            if (line.StartsWith("检查压缩包: ", StringComparison.Ordinal)) return "Checking archive: " + line.Substring(7);
            if (line.StartsWith("解压出 ", StringComparison.Ordinal))
                return TranslateMeasure(Regex.Replace(line, @"^解压出 (\d+) 个文件（(.*?)）$", "Extracted $1 files ($2)"));
            if (line.StartsWith("开始解压里面的压缩包: ", StringComparison.Ordinal)) return "Extracting inner archive: " + line.Substring(12);
            if (line.StartsWith("里面的压缩包解压完成: ", StringComparison.Ordinal)) return "Inner archive extracted: " + line.Substring(12);
            if (line.StartsWith("可能是分卷包: ", StringComparison.Ordinal)) return "Possible split archive: " + line.Substring(8);
            if (line.StartsWith("打开: ", StringComparison.Ordinal)) return "Open: " + line.Substring(4);
            if (line.StartsWith("移动: ", StringComparison.Ordinal)) return "Move: " + line.Substring(4);
            if (line.StartsWith("删除本地副本: ", StringComparison.Ordinal)) return "Delete local copy: " + line.Substring(8);
            if (line.StartsWith("按规则改名: ", StringComparison.Ordinal)) return "Rename by rule: " + line.Substring(7);
            if (line.StartsWith("删除: ", StringComparison.Ordinal))
            {
                string rest = line.Substring(4);
                rest = Regex.Replace(rest, @"^(.*)（命中排除规则）$", "$1 (matched exclusion rule)");
                return "Delete: " + rest;
            }
            if (line == "清理临时目录") return "Clean temporary folder";
            if (line.StartsWith("清理: ", StringComparison.Ordinal)) return "Clean: " + line.Substring(4);
            line = line.Replace("<tmp>", "temporary folder");
            line = line.Replace("临时目录", "temporary folder");
            line = line.Replace("压缩包所在目录", "archive folder");
            return line;
        }

    }
}
