using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Compression;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Util;

namespace ArcFlow.Cli
{
    // The same command table drives parsing and info. A missing option is
    // distinct from an explicit "off" when binding the configuration snapshot.
    internal sealed class CliArguments
    {
        private const string ExtractKeys = "nested folder notify open-folder mojibake source copy-source fallback rules "
            + "layout folder-name output result copy-to code-page as-ext rename-ext exclude-ext exclude-name parallel precheck password";
        internal static readonly Dictionary<string, string> Options = new Dictionary<string, string>
        {
            { "x", ExtractKeys }, { "xc", ExtractKeys },
            { "xhere", ExtractKeys.Replace(" folder ", " ").Replace("layout folder-name output ", "") },
            { "xto", ExtractKeys.Replace("output ", "") },
            { "a", "format level output name result password volume solid method threads delete-source encrypt-header exclude-ext exclude-name notify" },
            { "copy", "to result notify" }, { "t", "result notify password" },
            { "list", "result code-page password limit" },
            { "detect", "result code-page password verify encoding precheck precheck-dir deep" },
            { "plan", "result" }, { "info", "result" }, { "watch", "" }, { "preview", "code-page" },
            { "o", "result notify open-folder" }
        };

        private static readonly Dictionary<string, string> Choices = new Dictionary<string, string>
        {
            { "nested", "off|single|top|all" }, { "source", "keep|delete|delete-if-password" },
            { "copy-source", "keep|delete" }, { "fallback", "none|bsdtar|winrar|both" },
            { "layout", "smart|archive-name|archive-file-name|direct" }, { "format", "zip|7z|tar" },
            { "method", "lzma2|zstd|brotli|lz4|lz5" }
        };

        internal readonly string Command;
        internal readonly List<string> Sources = new List<string>();
        private readonly Dictionary<string, string> values = new Dictionary<string, string>();
        private readonly List<string> log = new List<string>();
        private readonly List<string> excludes = new List<string>();
        private readonly Dictionary<string, string> renames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        internal string ResultPath { get { return Get("result"); } }
        internal int CodePage { get { return Number("code-page"); } }
        internal int Limit { get { return Number("limit"); } }
        internal List<string> LogOptions { get { return new List<string>(log); } }
        internal bool Silent { get { return ResultPath != "" || Get("notify") == "off"; } }

        private CliArguments(string command) { Command = command; }

        internal string Get(string key, string fallback = "")
        {
            string value;
            return values.TryGetValue(key, out value) ? value : fallback;
        }

        internal bool Flag(string key, bool fallback = false)
        {
            return Get(key, fallback ? "on" : "off") == "on";
        }

        private int Number(string key) { return Int32.Parse(Get(key, "0")); }

        internal static CliArguments Parse(string[] args)
        {
            var explicitCommand = Options.ContainsKey(args[0]);
            var cli = new CliArguments(explicitCommand ? args[0] : "x");
            var allowed = Options[cli.Command].Split(' ');
            var i = explicitCommand ? 1 : 0;
            while (i < args.Length && args[i].StartsWith("--", StringComparison.Ordinal))
            {
                var arg = args[i++];
                if (arg == "--") break;
                var m = Regex.Match(arg, "^--([a-z-]+)=([^\"\\x00-\\x1F]+)\\z");
                if (!m.Success || !allowed.Contains(m.Groups[1].Value))
                    throw new ArgumentException("无效的命令参数：" + SafeArgument(arg));
                cli.Add(m.Groups[1].Value, m.Groups[2].Value);
            }
            if (cli.Command == "info" || cli.Command == "watch")
            {
                if (i != args.Length) throw new ArgumentException(cli.Command + " 不接受位置参数。");
                return cli;
            }
            if (cli.Command == "copy" && cli.Get("to") == "") throw new ArgumentException("copy 需要 --to=目标文件夹。");
            if (new[] { "layout", "folder-name", "folder" }.Count(cli.values.ContainsKey) > 1)
                throw new ArgumentException("--layout、--folder-name 和 --folder 互斥。");
            if (cli.Command == "xhere")
            {
                cli.Add("output", "source");
                cli.Add("layout", "direct");
            }
            if (cli.Command == "xc" && cli.CodePage == 0 && cli.ResultPath != "")
                throw new ArgumentException("xc 使用 --result 时必须指定 --code-page。");
            // 预览只接受压缩包文件；解压命令保留文件夹输入，由任务阶段给出结构化失败原因，
            // 与旧版一致，避免混合拖入时因为一个文件夹中止整批。
            var filesOnly = cli.Command == "preview";
            for (; i < args.Length; i++)
            {
                var path = args[i];
                var io = cli.Command == "copy" ? PathUtil.IoPath(path) : path;
                if (!File.Exists(io) && (filesOnly || !Directory.Exists(io)))
                {
                    if (Regex.IsMatch(path, "^--[a-z-]+="))
                        throw new ArgumentException("选项应写在文件路径之前：" + SafeArgument(path));
                    throw new ArgumentException("输入路径不存在：" + path);
                }
                cli.Sources.Add(Path.GetFullPath(path));
            }
            if (cli.Sources.Count == 0) throw new ArgumentException("缺少输入路径或输入路径不存在。");
            return cli;
        }

        private static string SafeArgument(string arg)
        {
            return arg.StartsWith("--password", StringComparison.OrdinalIgnoreCase) ? "--password" : arg;
        }

        [DllImport("kernel32.dll")]
        private static extern int IsValidCodePage(uint codePage);

        internal static bool ValidCodePage(string value)
        {
            uint cp;
            return Regex.IsMatch(value, @"^[1-9][0-9]{0,4}\z") && UInt32.TryParse(value, out cp)
                && cp <= 65535 && IsValidCodePage(cp) != 0;
        }

        private static bool Absolute(string path)
        {
            return Regex.IsMatch(path, @"^(?:[a-zA-Z]:[\\/]|\\\\[^\\/?\.][^\\/]*[\\/][^\\/]+)")
                && !Regex.IsMatch(path.Substring(2), @"[:*?<>|]");
        }

        private static bool ValidOutputName(string name)
        {
            return !Regex.IsMatch(name ?? "", "(?i)[<>:\"/\\\\|?*]|[ .]$|^(?:con|prn|aux|nul|conin\\$|conout\\$|com[0-9¹²³]|lpt[0-9¹²³])\\s*(?:\\.|$)");
        }

        private static string ResultFile(string value)
        {
            if (Absolute(value) && value.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                && ValidOutputName(Path.GetFileName(value)) && Directory.Exists(Path.GetDirectoryName(value))
                && !File.Exists(value) && !Directory.Exists(value))
                return Path.GetFullPath(value);
            throw new ArgumentException("--result 需要尚不存在的 .json 绝对路径，且父目录须已存在。");
        }

        private void Add(string key, string value)
        {
            if (values.ContainsKey(key) && key != "exclude-name" && key != "exclude-ext" && key != "rename-ext")
                throw new ArgumentException("不能重复指定 --" + key + "。");
            const string ext = @"[a-zA-Z0-9_+\-]{1,24}";
            string choices;
            if (Choices.TryGetValue(key, out choices))
            {
                value = value.ToLowerInvariant();
                if (!choices.Split('|').Contains(value)) throw new ArgumentException("--" + key + " 可选值：" + choices);
            }
            else switch (key)
            {
                case "result": value = ResultFile(value); break;
                case "password": break;
                case "name": case "folder-name":
                    if (!ValidOutputName(value)) throw new ArgumentException("--" + key + " 需要有效的单个文件名或文件夹名。");
                    break;
                case "output": case "precheck-dir": case "to": case "copy-to":
                    if (key == "output" && Command != "a" && value == "source") break;
                    if (key == "copy-to" && value == "off") break;
                    if (!Absolute(value)) throw new ArgumentException("--" + key + " 需要绝对文件夹路径。");
                    if ((key == "output" || key == "precheck-dir") && !Directory.Exists(value))
                        throw new ArgumentException((key == "output" ? "输出文件夹不存在：" : "--precheck-dir 需要已存在的绝对文件夹路径。") + value);
                    value = Path.GetFullPath(value);
                    break;
                case "code-page":
                    if (!ValidCodePage(value)) throw new ArgumentException("--code-page 需要有效的代码页编号，例如 936。");
                    break;
                case "parallel":
                    if (!Regex.IsMatch(value, @"^[0-9]{1,2}\z") || Int32.Parse(value) > 64)
                        throw new ArgumentException("--parallel 需要 0 到 64 的整数。");
                    break;
                case "limit":
                    if (!Regex.IsMatch(value, @"^[0-9]{1,7}$") || Int32.Parse(value) > 1000000)
                        throw new ArgumentException("--limit 需要 0 到 1000000 的整数（0 表示不限制）。");
                    break;
                case "level":
                    if (!Regex.IsMatch(value, "^[0-9]$")) throw new ArgumentException("--level 需要 0 到 9 的整数。");
                    break;
                case "threads":
                    if (!Regex.IsMatch(value, "^[0-9]{1,2}$") || Int32.Parse(value) > 64)
                        throw new ArgumentException("--threads 需要 0 到 64 的整数。");
                    break;
                case "volume":
                    if (!Regex.IsMatch(value, "(?i)^[1-9][0-9]{0,5}[bkmg]?$"))
                        throw new ArgumentException("--volume 需要类似 100m、1g 的大小（可用 b/k/m/g 结尾）。");
                    break;
                case "as-ext": case "exclude-ext":
                    value = value.TrimStart('.').ToLowerInvariant();
                    if (!Regex.IsMatch(value, "^" + ext + (key == "as-ext" ? @"(?:\." + ext + ")?" : "") + "$"))
                        throw new ArgumentException("无效的扩展名：" + value);
                    if (key == "exclude-ext") excludes.Add("-x!*." + value);
                    break;
                case "exclude-name":
                    if (Regex.IsMatch(value, @"[*?<>:/\\|]")) throw new ArgumentException("--exclude-name 需要文件名中的普通文字。");
                    excludes.Add("-x!*" + value + "*");
                    break;
                case "rename-ext":
                    var rename = Regex.Match(value.ToLowerInvariant(), @"^\.?(" + ext + @"):\.?(" + ext + ")$");
                    if (!rename.Success) throw new ArgumentException("--rename-ext 用法：旧后缀:新后缀。");
                    renames[rename.Groups[1].Value] = rename.Groups[2].Value;
                    break;
                default:
                    value = value.ToLowerInvariant();
                    if (value != "on" && value != "off") throw new ArgumentException("--" + key + " 可选值：on|off");
                    break;
            }
            values[key] = value;
            if (key != "password" && key != "result") log.Add("--" + key + "=" + value);
        }

        internal void SetInteractive(string key, string value) { Add(key, value); }

        [Flags]
        private enum Nested { Off = 0, Single = 1, Top = 2, All = Single | Top }

        internal ExtractionRequest Extraction(ConfigSnapshot config, string source)
        {
            return Extraction(config, source, new[] { source });
        }

        internal ExtractionRequest Extraction(ConfigSnapshot config, System.Collections.Generic.IEnumerable<string> selected)
        {
            var list = new List<string>(selected);
            var request = Extraction(config, list[0]);
            request.SelectedSources = list;
            return request;
        }

        private ExtractionRequest Extraction(ConfigSnapshot config, string source, System.Collections.Generic.IEnumerable<string> selected)
        {
            var target = Get("output", config.ResolvePath("targetDir"));
            if (target == "source" || !Directory.Exists(target)) target = Path.GetDirectoryName(source);
            var nested = (config.GetBool("nesting") ? Nested.Single : Nested.Off)
                | (config.GetBool("nestingMuilt") ? Nested.Top : Nested.Off);
            if (Get("nested") != "") nested = (Nested)Enum.Parse(typeof(Nested), Get("nested"), true);
            var copy = Get("copy-to", config.GetBool("copyTo") ? config.ResolvePath("copyToDir") : "off");
            var sourceMode = Get("source", config.GetBool("delSource") ? "delete" :
                config.GetBool("delWhenHasPass") ? "delete-if-password" : "keep");
            return new ExtractionRequest
            {
                Config = config, SourcePath = source, OutputDir = target,
                SelectedSources = new List<string>(selected),
                Layout = Get("layout", Flag("folder", config.GetBool("extractToSameNameFolder")) ? "archive-name" : "smart"),
                FolderName = Get("folder-name"), Password = Get("password"), CodePage = Get("code-page"),
                SevenZipExe = Path.Combine(config.ResolvePath("zipDir"), "7z.exe"),
                Nesting = (nested & Nested.Single) != 0, NestingMuilt = (nested & Nested.Top) != 0,
                AsExt = Get("as-ext"), Precheck = Flag("precheck", config.GetBool("extractPrecheck", true)),
                EmbeddedAuto = config.GetBool("embeddedAuto", true), DeleteIntermediate = config.GetBool("delIntermediate", true),
                CopyTo = copy != "off", CopyToDir = copy == "off" ? "" : copy,
                CopyCancelCleanup = config.GetBool("copyCancelCleanup", true),
                DelAfterCopy = Get("copy-source", config.GetBool("delAfterCopy") ? "delete" : "keep") == "delete",
                DelSource = sourceMode == "delete", DelWhenHasPass = sourceMode == "delete-if-password",
                FallbackMode = Get("fallback"), RulesOn = Flag("rules", true),
                MojibakeFix = Flag("mojibake", config.GetBool("mojibakeFix", true)),
                MojibakeExe = config.ResolvePath("mojibakeExe"),
                SuccessPercent = config.GetInt("successPercent", 90),
                ResultNotify = Flag("notify", config.GetBool("resultNotify", true)),
                OpenFolderAfter = Flag("open-folder", config.GetBool("openFolderAfter")),
                Excludes = new List<string>(excludes), RenameExt = new Dictionary<string, string>(renames),
                LogOptions = LogOptions
            };
        }

        internal CompressionRequest Compression(ConfigSnapshot config)
        {
            var request = new CompressionRequest
            {
                Config = config, Format = Get("format"), Level = Get("level"), Password = Get("password"),
                EncryptHeader = Get("encrypt-header"), Method = Get("method"), Solid = Get("solid"),
                Threads = Get("threads"), Volume = Get("volume"), DeleteSource = Get("delete-source"),
                CustomName = Get("name"), OutputDir = Get("output"), Sources = new List<string>(Sources),
                CurrentDir = Path.GetDirectoryName(Sources[0].TrimEnd('\\', '/')),
                SevenZipExe = Path.Combine(config.ResolvePath("zipDir"), "7z.exe"),
                ExtraExcludes = excludes.Select(PathUtil.QuoteArg).ToList(), LogOptions = LogOptions
            };
            if (Command == "o")
            {
                // Interpret the legacy profile rather than passing arbitrary INI switches to an engine.
                request.OpenAddProfile = true;
                var profile = config.Get("openAdd");
                var format = Regex.Match(profile, @"(?i)^\.(zip|7z|tar)""");
                request.Format = format.Success ? format.Groups[1].Value.ToLowerInvariant() : "zip";
                var level = Regex.Match(profile, @"(?i)(?:^|\s)-mx=?([0-9])(?:\s|$)");
                if (level.Success && request.Format != "tar") request.Level = level.Groups[1].Value;
                else request.Level = "";
            }
            return request;
        }
    }
}
