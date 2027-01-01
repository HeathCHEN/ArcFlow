using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Diagnostics;
using ArcFlow.Core;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Compression;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Maintenance;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Tasks;
using ArcFlow.Core.Util;
using ArcFlow.Core.Verification;
using ArcFlow.Core.Watch;

namespace ArcFlow.Cli
{
    internal static partial class Program
    {
        private static void WriteStdout(string text)
        {
            var bytes = new UTF8Encoding(false).GetBytes(text ?? "");
            var s = Console.OpenStandardOutput();
            s.Write(bytes, 0, bytes.Length);
            s.Flush();
        }

        private static void WriteStderr(string text)
        {
            try
            {
                var bytes = new UTF8Encoding(false).GetBytes(text ?? "");
                var s = Console.OpenStandardError();
                s.Write(bytes, 0, bytes.Length);
                s.Flush();
            }
            catch { }
        }

        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int processId);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetStdHandle(int handleId);

        private const int StdOutputHandle = -11;
        private const int StdErrorHandle = -12;
        private const int AttachParentProcess = -1;

        private static void EnsureConsoleForCli()
        {
            try
            {
                // 发布程序是 winexe（双击不弹控制台窗口）；命令行模式下若 stdout/stderr 都未被
                // 重定向，则附加到父进程控制台，让交互式命令行仍能看到输出。
                if (GetStdHandle(StdOutputHandle) == IntPtr.Zero && GetStdHandle(StdErrorHandle) == IntPtr.Zero)
                    AttachConsole(AttachParentProcess);
            }
            catch { }
        }

        private static readonly string Executable = System.Reflection.Assembly.GetExecutingAssembly().Location;
        private static readonly string AppDir = Path.GetDirectoryName(Executable);

        [STAThread]
        private static int Main(string[] args)
        {
            // 旧版 --sz-vault-probe 兼容：外部 UNC 密码库只读探测子进程，只回写状态。
            if (args.Length > 0 && args[0] == "--sz-vault-probe")
                return RunVaultProbe(args);
            if (args.Length >= 2 && args[0] == WatchNotifyQueue.HostArgument)
                return WatchNotifyHost.Run(args[1]);
            if (args.Length == 0 || (args.Length == 1 && (args[0] == "--settings" || args[0] == "--standalone")))
                return LaunchSettings("--standalone");
            if (args.Length == 1 && args[0] == "--task-list") return LaunchSettings("--task-list");
            EnsureConsoleForCli();
            try { MaintenanceService.RunStartup(AppDir); }
            catch { }
            CliArguments cli;
            try { cli = CliArguments.Parse(args); }
            catch (Exception ex) { return Invalid(ex.Message); }
            try
            {
                switch (cli.Command)
                {
                    case "info": return RunInfo(cli);
                    case "plan": return RunPlan(cli);
                    case "watch": return RunWatch();
                    case "preview": return RunPreviewWindow(cli);
                    case "xto":
                        if (!ChooseOutput(cli)) return 1;
                        break;
                    case "xc":
                        if (cli.CodePage == 0 && !ChooseCodePage(cli)) return 1;
                        break;
                }
                var options = new ConfigOptions(AppDir, true, ProductInfo.ConfigRevision);
                var configService = ConfigService.Open(PathUtil.ConfigPath(AppDir), options);
                var repair = PasswordLibraryStore.RepairPasswordDatabase(configService.ConfigPath, AppDir);
                if (repair.Repaired)
                {
                    configService = ConfigService.Open(configService.ConfigPath, options);
                    WriteStderr("ArcFlow: 已自动修复密码库，原文件已备份为 " + Path.GetFileName(repair.BackupPath) + "。\n");
                }
                var config = configService.Snapshot();
                switch (cli.Command)
                {
                    case "detect": return RunDetect(cli, config);
                    case "list": return RunList(cli, config);
                    case "t": return RunCheck(cli, config);
                    case "copy":
                        var copy = ExtractionService.Copy(cli.Sources, cli.Get("to"), null,
                            config.GetBool("copyCancelCleanup", true), config);
                        copy.LogOptions = cli.LogOptions;
                        return Finish(cli, config, "copy", new[] { copy });
                    case "a": case "o":
                        if (cli.Command == "o" && cli.Sources.Count == 1 && File.Exists(cli.Sources[0])
                            && ArchiveDetect.IsArchiveFile(cli.Sources[0])) return OpenArchive(cli, config);
                        var request = cli.Compression(config);
                        var error = CompressionService.ValidateOptions(request);
                        if (error != "") return Invalid(error);
                        return Finish(cli, config, cli.Command, new[] { CompressionService.Compress(request) });
                    default: return RunExtract(cli, config);
                }
            }
            catch (Exception ex)
            {
                WriteStderr("ArcFlow: " + ex.Message + "\n");
                return 1;
            }
        }

        private static int RunVaultProbe(string[] args)
        {
            var probePath = "";
            var probeOut = "";
            foreach (var arg in args)
            {
                if (arg.StartsWith("--sz-vault-path=", StringComparison.Ordinal))
                    probePath = arg.Substring("--sz-vault-path=".Length);
                else if (arg.StartsWith("--sz-vault-probe-out=", StringComparison.Ordinal))
                    probeOut = arg.Substring("--sz-vault-probe-out=".Length);
            }
            var status = PasswordExternalProbe.ReadStatusForChild(probePath);
            if (probeOut != "")
            {
                try { File.WriteAllText(probeOut, status, new UTF8Encoding(false)); }
                catch { }
            }
            return status == "ok" ? 0 : 1;
        }

        private static int Invalid(string message)
        {
            WriteStderr("ArcFlow: " + message + "\n");
            return 2;
        }

        private static string FileVersion(string path)
        {
            if (!File.Exists(path)) return "";
            try { return FileVersionInfo.GetVersionInfo(path).FileVersion ?? ""; }
            catch (Exception) { return ""; }
        }

        private static int RunInfo(CliArguments cli)
        {
            var iniPath = PathUtil.ConfigPath(AppDir);
            // Reading metadata must never bootstrap, import or write settings.
            var config = new ConfigSnapshot(iniPath, AppDir, File.Exists(iniPath) ? IniDocument.Load(iniPath).ToText() : "");
            var bundled = Path.Combine(AppDir, "7-zip");
            var zipDir = config.ResolvePath("zipDir");
            if (zipDir == "") zipDir = bundled;
            var engine = Path.Combine(zipDir, "7z.exe");
            var commands = new[] { "x", "a", "copy", "t", "plan", "list", "detect", "info", "watch" };
            var options = CliArguments.Options.Select(pair => Json(pair.Key) + ":" +
                JsonStringArray(pair.Value.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)));
            var info = "{\"version\":" + Json(ProductInfo.Release) + ",\"app\":\"ArcFlow\",\"executable\":" + Json(Executable)
                + ",\"build\":" + ProductInfo.ConfigRevision + ",\"configRevision\":" + ProductInfo.ConfigRevision
                + ",\"buildTime\":" + Json(File.GetLastWriteTimeUtc(Executable).ToString("o"))
                + ",\"scriptPath\":" + Json(Executable) + ",\"scriptDir\":" + Json(AppDir)
                + ",\"iniPath\":" + Json(iniPath) + ",\"iniExists\":" + Bool(File.Exists(iniPath))
                + ",\"sevenZipDir\":" + Json(zipDir) + ",\"sevenZipExe\":" + Json(engine)
                + ",\"sevenZipExists\":" + Bool(File.Exists(engine)) + ",\"sevenZipVersion\":" + Json(FileVersion(engine))
                + ",\"bundledSevenZipVersion\":" + Json(FileVersion(Path.Combine(bundled, "7z.exe")))
                + ",\"vaultProtected\":" + Bool(config.IsVaultProtected())
                + ",\"resultVersion\":1,\"commands\":" + JsonStringArray(commands)
                + ",\"aliases\":{\"xhere\":\"x\",\"xc\":\"x\",\"xto\":\"x\"}"
                + ",\"desktopCommands\":[\"xc\",\"xto\",\"o\",\"preview\",\"watch\",\"--settings\",\"--standalone\",\"--task-list\"]"
                + ",\"headlessCommands\":[\"x\",\"xhere\",\"a\",\"copy\",\"t\",\"plan\",\"list\",\"detect\",\"info\"]"
                + ",\"parallel\":[1],\"options\":{" + string.Join(",", options) + "}}";
            return Publish(cli, info, "ok");
        }

        private static int RunDetect(CliArguments cli, ConfigSnapshot config)
        {
            var options = new DetectOptions
            {
                Verify = cli.Flag("verify"), Encoding = cli.Flag("encoding"), Precheck = cli.Flag("precheck"),
                PrecheckDir = cli.Get("precheck-dir", Path.GetDirectoryName(cli.Sources[0])),
                Deep = cli.Flag("deep"), CodePage = cli.Get("code-page"),
                ConfiguredExts = config.GetList("ext"), Passwords = PasswordSession.Create(config, cli.Get("password"), null),
                SevenZipExe = Path.Combine(config.ResolvePath("zipDir"), "7z.exe")
            };
            var items = new List<string>();
            var statuses = new List<string>();
            foreach (var source in cli.Sources)
            {
                var item = ArchiveDetect.Detect(source, options);
                items.Add(ArchiveDetect.ToDetectItemJson(item));
                statuses.Add(item.Status);
            }
            var status = Aggregate(statuses);
            return Publish(cli, Report("detect", status, items, "items"), status);
        }

        private static string BuildListingJson(ArchiveListing listing)
        {
            if (listing == null) return "";
            var sb = new StringBuilder();
            sb.Append("{\"archive\":").Append(ArchiveDetect.JsonString(listing.Archive))
              .Append(",\"readable\":").Append(listing.Readable ? "true" : "false")
              .Append(",\"encrypted\":").Append(listing.Encrypted ? "true" : "false")
              .Append(",\"locked\":").Append(listing.Locked ? "true" : "false")
              .Append(",\"incomplete\":").Append(listing.Incomplete ? "true" : "false")
              .Append(",\"files\":").Append(listing.Files)
              .Append(",\"folders\":").Append(listing.Folders)
              .Append(",\"bytes\":").Append(listing.Bytes)
              .Append(",\"totalEntries\":").Append(listing.TotalEntries)
              .Append(",\"returnedEntries\":").Append(listing.ReturnedEntries)
              .Append(",\"truncated\":").Append(listing.Truncated ? "true" : "false");
            if (!string.IsNullOrEmpty(listing.DetectedCodePage))
                sb.Append(",\"detectedCodePage\":").Append(ArchiveDetect.JsonString(listing.DetectedCodePage));
            sb.Append(",\"entries\":[");
            for (var i = 0; i < listing.Entries.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var e = listing.Entries[i];
                sb.Append("{\"path\":").Append(ArchiveDetect.JsonString(e.Path))
                  .Append(",\"folder\":").Append(e.Folder ? "true" : "false")
                  .Append(",\"size\":").Append(e.Size)
                  .Append(",\"time\":").Append(ArchiveDetect.JsonString(e.Time))
                  .Append(",\"encrypted\":").Append(e.Encrypted ? "true" : "false").Append("}");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static int RunList(CliArguments cli, ConfigSnapshot config)
        {
            var passwords = PasswordSession.Create(config, cli.Get("password"), null);
            var sevenZip = Path.Combine(config.ResolvePath("zipDir"), "7z.exe");
            var tasks = new List<string>();
            var statuses = new List<string>();
            foreach (var group in ArchiveDetect.BuildVolumeGroups(cli.Sources))
            {
                var result = ArchiveListService.ListGroup(group, passwords, sevenZip, cli.Limit, cli.CodePage);
                var sb = new StringBuilder();
                sb.Append("{\"status\":").Append(ArchiveDetect.JsonString(result.Status))
                  .Append(",\"sources\":").Append(JsonStringArray(group.Selected))
                  .Append(",\"outputs\":[],\"localOutputs\":[],\"copies\":[],\"errors\":[");
                for (var ei = 0; ei < result.Issues.Count; ei++)
                {
                    if (ei > 0) sb.Append(",");
                    sb.Append("{\"path\":").Append(ArchiveDetect.JsonString(result.Issues[ei].Path))
                      .Append(",\"message\":").Append(ArchiveDetect.JsonString(result.Issues[ei].Message)).Append("}");
                }
                sb.Append("],\"skips\":[]");
                if (result.Listing != null) sb.Append(",\"listing\":").Append(BuildListingJson(result.Listing));
                sb.Append("}");
                tasks.Add(sb.ToString());
                statuses.Add(result.Status);
            }
            var status = Aggregate(statuses);
            return Publish(cli, Report("list", status, tasks), status);
        }

        private static int RunPlan(CliArguments cli)
        {
            var selected = cli.Sources;
            var groups = ArchiveDetect.BuildVolumeGroups(selected);
            var items = new List<string>();
            var spawnable = 0;
            var blocked = 0;
            foreach (var group in groups)
            {
                var groupBlocked = !group.Complete;
                if (!groupBlocked) spawnable++; else blocked++;
                var sb = new StringBuilder();
                sb.Append("{\"first\":").Append(ArchiveDetect.JsonString(group.First))
                  .Append(",\"firstExists\":").Append(group.FirstExists ? "true" : "false")
                  .Append(",\"kind\":").Append(ArchiveDetect.JsonString(group.Kind))
                  .Append(",\"selectedCount\":").Append(group.Selected.Count)
                  .Append(",\"volumeCount\":").Append(group.Volumes.Count)
                  .Append(",\"isFirstSelected\":").Append(group.IsFirstSelected ? "true" : "false")
                  .Append(",\"missing\":").Append(JsonStringArray(group.Missing))
                  .Append(",\"zero\":").Append(JsonStringArray(group.Zero))
                  .Append(",\"setBytes\":").Append(group.SetBytes)
                  .Append(",\"expectedTasks\":").Append(groupBlocked ? 0 : 1)
                  .Append(",\"completeKnown\":").Append(Bool(group.CompleteKnown))
                  .Append(",\"canProbe\":").Append(Bool(group.CanProbe))
                  .Append(",\"reason\":").Append(Json(group.Reason))
                  .Append(",\"selected\":").Append(JsonStringArray(group.Selected))
                  .Append(",\"members\":").Append(JsonStringArray(group.Volumes)).Append("}");
                items.Add(sb.ToString());
            }
            var text = "{\"selected\":" + selected.Count + ",\"groups\":" + groups.Count
                + ",\"expectedTasks\":" + spawnable + ",\"blockedGroups\":" + blocked
                + ",\"items\":[" + string.Join(",", items.ToArray()) + "]}";
            return Publish(cli, text, "ok");
        }

        private static int RunCheck(CliArguments cli, ConfigSnapshot config)
        {
            var selected = cli.Sources;
            var sevenZip = Path.Combine(config.ResolvePath("zipDir"), "7z.exe");
            var passwords = PasswordSession.Create(config, cli.Get("password"), null);
            var service = new ArchiveCheckService(config, passwords, sevenZip, null);
            var statuses = new List<string>();
            var passwordUsed = false;
            var checks = new List<string>();
            var errors = new List<string>();
            var logSteps = new List<string>();
            var logStartTime = DateTime.Now;
            var logStartQpc = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (var group in ArchiveDetect.BuildVolumeGroups(selected))
            {
                var result = service.CheckGroup(group);
                passwordUsed |= result.PasswordUsed;
                statuses.Add(result.Ok ? "ok" : result.Code == 255 ? "cancelled" : "failed");
                logSteps.Add("检查: " + result.Path);
                if (!result.Ok && result.Code == -1)
                {
                    if (result.Reason.StartsWith("缺少分卷：", StringComparison.Ordinal))
                        logSteps.Add("缺少分卷: " + result.Reason.Substring("缺少分卷：".Length));
                    else if (result.Reason.StartsWith("找不到第一卷：", StringComparison.Ordinal))
                        logSteps.Add("缺少: " + result.Reason);
                    else logSteps.Add(result.Reason);
                }
                else
                {
                    logSteps.Add("7-Zip 测试: " + (result.PasswordUsed ? "使用密码库中的密码" : "无密码"));
                    if (result.Ok)
                    {
                        logSteps.Add(result.Volumes > 1 ? "分卷齐全，检查通过: " + result.Volumes + " 卷" : "检查通过");
                        if (!string.IsNullOrEmpty(result.Warning)) logSteps.Add("警告: " + result.Warning);
                    }
                    else logSteps.Add("检查失败: " + result.Reason);
                }
                var sb = new StringBuilder();
                sb.Append("{\"path\":").Append(ArchiveDetect.JsonString(result.Path))
                  .Append(",\"name\":").Append(ArchiveDetect.JsonString(result.Name))
                  .Append(",\"ok\":").Append(result.Ok ? "true" : "false")
                  .Append(",\"reason\":").Append(ArchiveDetect.JsonString(result.Reason))
                  .Append(",\"warning\":").Append(ArchiveDetect.JsonString(result.Warning))
                  .Append(",\"volumes\":").Append(result.Volumes)
                  .Append(",\"size\":").Append(result.Size).Append("}");
                checks.Add(sb.ToString());
                if (!result.Ok) errors.Add("{\"path\":" + ArchiveDetect.JsonString(result.Path) + ",\"message\":" + ArchiveDetect.JsonString(result.Reason) + "}");
            }
            var status = Aggregate(statuses);
            var entry = TaskLogWriter.BuildEntry("t", status, selected, cli.LogOptions, logSteps, logStartTime,
                logStartQpc, Stopwatch.GetTimestamp());
            entry.PasswordUsed = passwordUsed;
            var task = "{\"status\":" + ArchiveDetect.JsonString(status)
                + ",\"sources\":" + JsonStringArray(selected)
                + ",\"outputs\":[],\"localOutputs\":[],\"copies\":[],\"errors\":[" + string.Join(",", errors.ToArray())
                + "],\"skips\":[],\"checks\":[" + string.Join(",", checks.ToArray()) + "]}";
            return Publish(cli, Report("t", status, new[] { task }), status, config, new[] { entry });
        }

        private static int RunExtract(CliArguments cli, ConfigSnapshot config)
        {
            var groups = ArchiveDetect.BuildVolumeGroups(cli.Sources);
            var interactive = ExtractionInteraction.IsInteractive(Environment.UserInteractive, cli.ResultPath, cli.Get("notify"));
            var requests = new List<ExtractionRequest>();
            var planned = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var results = new ExtractionResult[groups.Count];
            for (var i = 0; i < groups.Count; i++)
            {
                var group = groups[i];
                if (!group.Complete)
                {
                    results[i] = Blocked(cli, group, group.Reason);
                    continue;
                }
                // Keep the clicked path for Core to revalidate under its lock. In
                // particular a missing first volume must not become another input.
                var request = cli.Extraction(config, group.Selected);
                planned[group.First] = i;
                planned[request.SourcePath] = i;
                requests.Add(request);
            }
            if (requests.Count > 0)
            {
                IList<ExtractionResult> batch = interactive
                    ? RunInteractiveBatch(config, groups, requests)
                    : ExtractionService.ExtractBatch(requests, requests.Count == groups.Count);
                foreach (var result in batch)
                {
                    int index;
                    if (result.Sources.Count == 0 || !planned.TryGetValue(result.Sources[0], out index))
                        throw new InvalidOperationException("无法匹配解压结果，请核对任务产物。");
                    results[index] = result;
                }
            }
            for (var i = 0; i < groups.Count; i++)
                if (results[i] == null) results[i] = Blocked(cli, groups[i], "分卷组已变化，未取得独立任务结果。");
            return Finish(cli, config, "x", results, groups);
        }

        private static IList<ExtractionResult> RunInteractiveBatch(ConfigSnapshot config,
            IList<ArchiveDetect.VolumeGroup> groups, List<ExtractionRequest> requests)
        {
            long totalBytes = groups.Sum(group => group.SetBytes);
            var showProgress = ExtractionInteraction.ShouldShowProgress(config.GetInt("hideRunSize", 10), totalBytes);
            var names = groups.Select(group => Path.GetFileName(group.First))
                .Where(name => !string.IsNullOrEmpty(name)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var initial = names.Count == 1
                ? "正在解压：" + names[0]
                : "正在处理 " + names.Count + " 个压缩包";
            using (var session = new InteractiveExtractionSession(showProgress, initial))
            {
                foreach (var request in requests)
                {
                    request.Cancel = session.IsCancelled;
                    request.Progress = session.UpdateProgress;
                    request.PasswordPrompt = session.PromptPassword;
                    request.VaultUnlock = session.UnlockVault;
                    request.MojibakeConfirm = session.ConfirmMojibake;
                }
                return session.Run(() => (IList<ExtractionResult>)ExtractionService.ExtractBatch(
                    requests, requests.Count == groups.Count));
            }
        }

        private static ExtractionResult Blocked(CliArguments cli, ArchiveDetect.VolumeGroup group, string reason)
        {
            var now = Stopwatch.GetTimestamp();
            var result = new ExtractionResult
            {
                Status = "failed", ExitCode = 1, Sources = new List<string>(group.Selected),
                StartTime = DateTime.Now, StartQpc = now, EndQpc = now, LogOptions = cli.LogOptions
            };
            result.Errors.Add(new ExtractionIssue { Path = group.Selected[0], Message = reason });
            return result;
        }

        private static int Finish(CliArguments cli, ConfigSnapshot config, string command,
            IList<ExtractionResult> results, IList<ArchiveDetect.VolumeGroup> groups = null)
        {
            var tasks = new List<string>();
            var logs = new List<TaskLogEntry>();
            var status = Aggregate(results.Select(r => r.Status));
            var batchId = results.Count > 1 ? Guid.NewGuid().ToString().ToUpperInvariant() : "";
            for (var i = 0; i < results.Count; i++)
            {
                var group = groups == null ? null : groups[i];
                var result = results[i];
                tasks.Add(BuildTask(result, group));
                var entry = TaskLogWriter.BuildExtractionEntry(result, group == null ? "" : group.First, command);
                entry.Batch = batchId;
                if (group != null)
                {
                    entry.Sources = new List<string>(group.Selected);
                    if (group.Kind != "single") entry.Steps.Insert(0, "分卷: " + string.Join(" | ", group.Volumes));
                }
                logs.Add(entry);
            }
            return Publish(cli, Report(command, status, tasks), status, config, logs);
        }

        private static string Json(string value) { return ArchiveDetect.JsonString(value); }
        private static string Bool(bool value) { return value ? "true" : "false"; }

        private static string JsonStringArray(IEnumerable<string> values)
        {
            return "[" + string.Join(",", values.Select(Json)) + "]";
        }

        private static string Issues(IEnumerable<ExtractionIssue> values)
        {
            return "[" + string.Join(",", values.Select(issue =>
                "{\"path\":" + Json(issue.Path) + ",\"message\":" + Json(issue.Message) + "}")) + "]";
        }

        private static string BuildTask(ExtractionResult result, ArchiveDetect.VolumeGroup group)
        {
            var copies = result.Copies.Select(copy =>
                "{\"source\":" + Json(copy.Source) + ",\"path\":" + Json(copy.Path) + "}");
            var split = group == null || group.Kind == "single" ? "" :
                ",\"first\":" + Json(group.First) + ",\"members\":" + JsonStringArray(group.Volumes);
            return "{\"status\":" + Json(result.Status)
                + ",\"sources\":" + JsonStringArray(group == null ? result.Sources : group.Selected) + split
                + ",\"outputs\":" + JsonStringArray(result.Outputs)
                + ",\"localOutputs\":" + JsonStringArray(result.LocalOutputs)
                + ",\"copies\":[" + string.Join(",", copies) + "]"
                + ",\"errors\":" + Issues(result.Errors) + ",\"skips\":" + Issues(result.Skips) + "}";
        }

        private static string Aggregate(IEnumerable<string> statuses)
        {
            var kinds = new HashSet<string>(statuses);
            if (kinds.Count == 1) return kinds.First();
            if (kinds.Contains("ok") || kinds.Contains("partial")) return "partial";
            return kinds.Contains("cancelled") ? "cancelled" : "failed";
        }

        private static string Report(string command, string status, IEnumerable<string> tasks, string field = "tasks")
        {
            return "{\"version\":1,\"command\":" + Json(command) + ",\"status\":" + Json(status)
                + ",\"" + field + "\":[" + string.Join(",", tasks) + "]}";
        }

        private static int Publish(CliArguments cli, string report, string status,
            ConfigSnapshot config = null, IList<TaskLogEntry> logs = null)
        {
            // A broken stdout pipe must not prevent delivery to --result. Keep the
            // operation outcome independent from report publication and logging.
            var code = cli.ResultPath == "" ? 0 : FileIo.WriteResultFileAtomic(cli.ResultPath, report);
            try { WriteStdout(report + "\n"); }
            catch (Exception ex)
            {
                WriteStderr("ArcFlow: 无法写入标准输出：" + ex.Message + "\n");
                if (cli.ResultPath == "") code = 3;
            }
            if (logs != null)
            {
                foreach (var entry in logs)
                {
                    try
                    {
                        if (code == 3) entry.Steps.Add("结果发布失败，请核对实际产物后再决定是否重试。");
                        var paths = new TaskLogPaths { SevenZipExe = Path.Combine(config.ResolvePath("zipDir"), "7z.exe") };
                        TaskLogWriter.AppendEntry(config.AppDir, config.GetInt("logMax", 100), paths, entry);
                    }
                    catch (Exception ex)
                    {
                        WriteStderr("ArcFlow: 任务日志写入失败，请先核对结果，避免重复执行：" + ex.Message + "\n");
                    }
                }
                if (!cli.Silent && cli.Command != "copy")
                    try { ShowOutcome(cli, config, status, logs); }
                    catch (Exception ex) { WriteStderr("ArcFlow: 显示任务结果失败：" + ex.Message + "\n"); }
            }
            try { MaintenanceService.CleanupPreviewCacheTemp(); } catch { }
            return code != 0 ? code : status == "ok" ? 0 : 1;
        }
    }
}
