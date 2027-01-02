using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Compression;
using ArcFlow.Core.Config;
using ArcFlow.Core.Tasks;
using ArcFlow.Core.Util;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        private static bool CliRejects(string[] args, string expected)
        {
            try
            {
                ArcFlow.Cli.CliArguments.Parse(args);
                return false;
            }
            catch (ArgumentException ex)
            {
                return ex.Message.Contains(expected);
            }
        }

        private static void WriteStoredZip(string path, byte[] name, byte[] content)
        {
            var crc = VolumeCrc(content, 0);
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write((uint)0x04034b50);
                w.Write((ushort)20); w.Write((ushort)0); w.Write((ushort)0);
                w.Write((ushort)0); w.Write((ushort)0);
                w.Write(crc); w.Write((uint)content.Length); w.Write((uint)content.Length);
                w.Write((ushort)name.Length); w.Write((ushort)0);
                w.Write(name); w.Write(content);
                var cdOffset = (uint)ms.Position;
                w.Write((uint)0x02014b50);
                w.Write((ushort)20); w.Write((ushort)20); w.Write((ushort)0); w.Write((ushort)0);
                w.Write((ushort)0); w.Write((ushort)0);
                w.Write(crc); w.Write((uint)content.Length); w.Write((uint)content.Length);
                w.Write((ushort)name.Length);
                w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)0);
                w.Write((uint)0); w.Write((uint)0);
                w.Write(name);
                var cdSize = (uint)(ms.Position - cdOffset);
                w.Write((uint)0x06054b50); w.Write((ushort)0); w.Write((ushort)0);
                w.Write((ushort)1); w.Write((ushort)1);
                w.Write(cdSize); w.Write(cdOffset); w.Write((ushort)0);
                File.WriteAllBytes(path, ms.ToArray());
            }
        }

        private static string NewAppDir(string root, string name, string zipDir)
        {
            var app = Path.Combine(root, name);
            Directory.CreateDirectory(app);
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.exe"), Path.Combine(app, "ArcFlow.exe"));
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.Core.dll"), Path.Combine(app, "ArcFlow.Core.dll"));
            File.WriteAllText(Path.Combine(app, "ArcFlow.ini"), TestSettings + zipDir + "\r\n", new UTF8Encoding(false));
            return app;
        }

        private static void TestCliRepairs()
        {
            var z7 = selectedEngine;
            var zipDir = Path.GetDirectoryName(z7);
            var tmpDir = Path.GetDirectoryName(TempPath("cli-repairs"));
            try
            {
                var fx = Path.Combine(FixtureDir, "fixtures");
                var sample = Path.Combine(fx, "sample.zip");
                var appDir = NewAppDir(tmpDir, "app", zipDir);
                var exe = Path.Combine(appDir, "ArcFlow.exe");

                // M14: info accepts only --result, writes the same JSON and rejects existing targets.
                var infoRes = Path.Combine(tmpDir, "info.json");
                var r = RunCli("info", "--result=" + infoRes);
                var infoText = File.Exists(infoRes) ? File.ReadAllText(infoRes, Encoding.UTF8) : "";
                Check("cli info result file", r.Exit == 0 && r.Err == "" && infoText == r.Out
                    && r.Out.Contains("\"build\":174") && r.Out.Contains("\"sevenZipVersion\":")
                    && r.Out.Contains("\"aliases\":{\"xhere\":\"x\",\"xc\":\"x\",\"xto\":\"x\"}")
                    && r.Out.Contains("\"desktopCommands\":") && r.Out.Contains("\"headlessCommands\":")
                    && r.Out.Contains("\"options\":{"), "exit=" + r.Exit + " err=" + r.Err + " out=" + r.Out);
                r = RunCli("info", "--result=" + infoRes);
                Check("cli info existing result rejected", r.Exit == 2 && r.Out == ""
                    && r.Err.Contains("ArcFlow: --result 需要尚不存在的 .json 绝对路径"), "exit=" + r.Exit + " err=" + r.Err);
                r = RunCli("info", "--bad=x");
                Check("cli info invalid option", r.Exit == 2 && r.Out == "" && r.Err.Contains("ArcFlow: 无效的命令参数：--bad=x"));
                var englishApp = NewAppDir(tmpDir, "app-en", zipDir);
                var englishIni = Path.Combine(englishApp, "ArcFlow.ini");
                var englishConfig = TestSettings + zipDir + "\r\nlanguage=en\r\n";
                File.WriteAllText(englishIni, englishConfig);
                r = RunProcess(Path.Combine(englishApp, "ArcFlow.exe"), tmpDir, "info", "--bad=x");
                Check("invalid command respects language without migration", r.Exit == 2
                    && r.Err.Contains("ArcFlow: Invalid command option: --bad=x")
                    && File.ReadAllText(englishIni) == englishConfig);
                r = RunCli("info", sample);
                Check("cli info rejects positional", r.Exit == 2 && r.Out == "" && r.Err.Contains("info 不接受位置参数"));
                r = RunCli("info", "--result=" + Path.Combine(tmpDir, "missing", "out.json"));
                Check("cli info invalid result parent", r.Exit == 2 && r.Out == "" && r.Err.Contains("--result 需要尚不存在的 .json"));

                // M07: per-source targets and the first input's directory as compression default.
                var dirA = Path.Combine(tmpDir, "中文 目录A");
                var dirB = Path.Combine(tmpDir, "目录B");
                Directory.CreateDirectory(dirA);
                Directory.CreateDirectory(dirB);
                var zipA = Path.Combine(dirA, "中文 包.zip");
                var zipB = Path.Combine(dirB, "样例 包.zip");
                File.Copy(sample, zipA);
                File.Copy(sample, zipB);
                r = RunProcess(exe, tmpDir, "xhere", "--notify=off", "--open-folder=off", zipA, zipB);
                Check("xhere extracts each source beside itself", r.Exit == 0 && File.Exists(Path.Combine(dirA, "a.txt"))
                    && File.Exists(Path.Combine(dirB, "a.txt")), "exit=" + r.Exit + " err=" + r.Err + " out=" + r.Out);
                var dirC = Path.Combine(tmpDir, "dirC");
                var dirD = Path.Combine(tmpDir, "dirD");
                Directory.CreateDirectory(dirC);
                Directory.CreateDirectory(dirD);
                var zipC = Path.Combine(dirC, "sample.zip");
                var zipD = Path.Combine(dirD, "sample.zip");
                File.Copy(sample, zipC);
                File.Copy(sample, zipD);
                var sourceRes = Path.Combine(tmpDir, "source-out.json");
                r = RunProcess(exe, tmpDir, "x", "--output=source", "--notify=off", "--open-folder=off",
                    "--result=" + sourceRes, zipC, zipD);
                Check("x --output=source resolves target per input", r.Exit == 0 && File.Exists(Path.Combine(dirC, "a.txt"))
                    && File.Exists(Path.Combine(dirD, "a.txt")) && File.ReadAllText(sourceRes, Encoding.UTF8) == r.Out,
                    "exit=" + r.Exit + " err=" + r.Err + " out=" + r.Out);

                var src1 = Path.Combine(tmpDir, "srcFirst");
                var src2 = Path.Combine(tmpDir, "srcSecond");
                var otherCwd = Path.Combine(tmpDir, "workdir");
                Directory.CreateDirectory(src1);
                Directory.CreateDirectory(src2);
                Directory.CreateDirectory(otherCwd);
                File.WriteAllText(Path.Combine(src1, "one.txt"), "1");
                File.WriteAllText(Path.Combine(src2, "two.txt"), "2");
                var aRes = Path.Combine(tmpDir, "a-default.json");
                r = RunProcess(exe, otherCwd, "a", "--format=zip", "--result=" + aRes,
                    Path.Combine(src1, "one.txt"), Path.Combine(src2, "two.txt"));
                var defaultArchive = Path.Combine(src1, "srcFirst.zip");
                Check("a defaults to first input parent, not cwd", r.Exit == 0 && File.Exists(defaultArchive)
                    && !File.Exists(Path.Combine(otherCwd, "srcFirst.zip")) && r.Out.Contains("srcFirst.zip"),
                    "exit=" + r.Exit + " err=" + r.Err + " out=" + r.Out);

                // M09: typed option binding reaches requests and unsupported combinations fail early.
                var configText = new ConfigSnapshot("", tmpDir, "[set]\r\nwinrarFallback=0\r\nbsdtarFallback=0\r\nextractPrecheck=1\r\n");
                var outDir = Path.Combine(tmpDir, "typing-out");
                Directory.CreateDirectory(outDir);
                var cli = ArcFlow.Cli.CliArguments.Parse(new[] { "x", "--output=" + outDir, "--code-page=936",
                    "--as-ext=zip", "--parallel=1", "--precheck=off", "--notify=off", "--open-folder=off",
                    "--rules=off", "--mojibake=off", "--nested=all", "--copy-to=off", "--source=keep",
                    "--fallback=none", "--rename-ext=txt:md", "--exclude-ext=tmp", "--exclude-name=ignore",
                    zipA });
                var request = cli.Extraction(configText, zipA);
                Check("cli request binds options", request.OutputDir == outDir && request.CodePage == "936"
                    && request.AsExt == "zip" && request.Precheck == false && request.RulesOn == false
                    && request.MojibakeFix == false && request.Nesting && request.NestingMuilt
                    && !request.CopyTo && !request.DelSource && !request.DelWhenHasPass
                    && request.FallbackMode == "none" && request.RenameExt["txt"] == "md"
                    && request.Excludes.Count == 2 && request.SelectedSources.SequenceEqual(new[] { zipA }), "");
                var folderCli = ArcFlow.Cli.CliArguments.Parse(new[] { "x", "--folder=on", "--output=" + outDir, zipA });
                Eq("cli folder=on maps to archive-name", "archive-name", folderCli.Extraction(configText, zipA).Layout);

                // SelectedSources keeps the actual clicked volumes, never widens them to the whole group.
                var splitParts = Enumerable.Range(1, 8).Select(i => Path.Combine(fx, "split", "part.part" + i + ".rar")).ToList();
                var onePart = ArcFlow.Cli.CliArguments.Parse(new[] { "x", "--output=" + outDir, splitParts[1] });
                var partialGroup = ArchiveDetect.BuildVolumeGroups(onePart.Sources).Single();
                var partialRequest = onePart.Extraction(configText, partialGroup.Selected);
                Check("cli partial split request keeps selection", partialRequest.SelectedSources.Count == 1
                    && partialRequest.SelectedSources[0] == splitParts[1] && !partialRequest.DelSource);
                var allParts = ArcFlow.Cli.CliArguments.Parse(new[] { "x", "--source=delete", "--output=" + outDir,
                    splitParts[0], splitParts[1] });
                var fullGroup = ArchiveDetect.BuildVolumeGroups(allParts.Sources).Single();
                var fullRequest = allParts.Extraction(configText, fullGroup.Selected);
                Check("cli split request records selected volumes", fullRequest.SelectedSources.SequenceEqual(new[] { splitParts[0], splitParts[1] })
                    && fullRequest.DelSource);

                Check("cli rejects conflicting layout selectors",
                    CliRejects(new[] { "x", "--layout=smart", "--folder-name=foo", zipA }, "互斥")
                    && CliRejects(new[] { "x", "--folder=on", "--layout=smart", zipA }, "互斥"));
                Check("cli rejects unsupported parallel values",
                    CliRejects(new[] { "x", "--parallel=65", zipA }, "--parallel")
                    && CliRejects(new[] { "x", "--parallel=-1", zipA }, "--parallel"));
                Check("cli rejects invalid boolean and code page values",
                    CliRejects(new[] { "x", "--precheck=maybe", zipA }, "--precheck 可选值")
                    && CliRejects(new[] { "x", "--notify=maybe", zipA }, "--notify 可选值")
                    && CliRejects(new[] { "list", "--code-page=abc", zipA }, "--code-page 需要有效的代码页编号")
                    && CliRejects(new[] { "x", "--code-page=0", zipA }, "--code-page 需要有效的代码页编号"));
                var xcResult = Path.Combine(tmpDir, "xc.json");
                Check("xc with result requires code page",
                    CliRejects(new[] { "xc", "--result=" + xcResult, zipA }, "xc 使用 --result 时必须指定 --code-page"));
                var missingResult = Path.Combine(tmpDir, "missing-result.json");
                r = RunCli("xc", "--result=" + missingResult, zipA);
                Check("cli xc rejects result without code page", r.Exit == 2 && r.Out == "" && !File.Exists(missingResult)
                    && r.Err.Contains("xc 使用 --result 时必须指定 --code-page"), "exit=" + r.Exit + " err=" + r.Err);
                r = RunProcess(exe, tmpDir, "x", "--parallel=2", "--notify=off", "--output=" + outDir, zipA, zipB);
                Check("cli parallel keeps both colliding products", r.Exit == 0
                    && Directory.GetFileSystemEntries(outDir).Length == 2, r.Err + r.Out);
                var jobs = TaskLogWriter.SplitBlocks(File.ReadAllText(Path.Combine(appDir, "ArcFlow.log")))
                    .Reverse().Take(2).Select(TaskLog.Parse).ToArray();
                Check("cli batch retains sibling timing and measured stages", jobs.Length == 2 && jobs[0].Batch != ""
                    && jobs[0].Batch == jobs[1].Batch && jobs[0].Submitted == jobs[1].Submitted
                    && jobs.All(job => job.Started >= job.Submitted && job.Finished >= job.Started
                        && job.Stages.Any(stage => stage.Name == "读取压缩包" && stage.DurMs > 0)));
                var profile = new ConfigSnapshot("", tmpDir, "[7z]\r\nopenAdd=.7z\" -t7z -mx=3 -sdel\r\n");
                var open = ArcFlow.Cli.CliArguments.Parse(new[] { "o", src1 }).Compression(profile);
                Check("openAdd binds only supported safe options", open.Format == "7z" && open.Level == "3" && open.DeleteSource == "" && open.OpenAddProfile
                    && CompressionService.ValidateOptions(open) == "");

                // Compression request binding and validation.
                var compOut = Path.Combine(tmpDir, "comp-out");
                Directory.CreateDirectory(compOut);
                var compCli = ArcFlow.Cli.CliArguments.Parse(new[] { "a", "--format=7z", "--level=9", "--method=zstd",
                    "--solid=on", "--threads=4", "--volume=100m", "--delete-source=off", "--encrypt-header=off",
                    "--password=secret", "--output=" + compOut, "--name=保留 名", "--result=" + Path.Combine(tmpDir, "comp.json"), zipA });
                var compRequest = compCli.Compression(configText);
                var compOptions = compRequest.LogOptions;
                Check("compression request binds typed values", compRequest.Format == "7z" && compRequest.Level == "9"
                    && compRequest.Method == "zstd" && compRequest.Solid == "on" && compRequest.Threads == "4"
                    && compRequest.Volume == "100m" && compRequest.DeleteSource == "off" && compRequest.EncryptHeader == "off"
                    && compRequest.Password == "secret" && compRequest.OutputDir == compOut && compRequest.CustomName == "保留 名"
                    && compOptions.Contains("--format=7z") && !compOptions.Any(o => o.StartsWith("--password="))
                    && !compOptions.Any(o => o.StartsWith("--result=")), string.Join("|", compOptions.ToArray()));
                var zipMethod = new CompressionRequest { Config = configText, Format = "zip", Method = "zstd", Sources = new List<string> { zipA } };
                Check("compression rejects 7z-only options for zip",
                    CompressionService.ValidateOptions(zipMethod).Contains("仅适用于 7z"));
                var tarPassword = new CompressionRequest { Config = configText, Format = "tar", Password = "p", Sources = new List<string> { zipA } };
                Check("compression rejects tar password", CompressionService.ValidateOptions(tarPassword).Contains("tar 格式不支持密码"));
                var encryptHeader = new CompressionRequest { Config = configText, Format = "7z", EncryptHeader = "on",
                    Sources = new List<string> { zipA } };
                Check("compression requires password for encrypted header",
                    CompressionService.ValidateOptions(encryptHeader).Contains("需要压缩密码"));
                var outputDirRequest = new CompressionRequest { Config = configText, Sources = new List<string> { zipA }, CurrentDir = otherCwd };
                Eq("compression default output follows first input", dirA, CompressionService.OutputDirectory(outputDirRequest));

                // M15: validate every input before any command can use -sdel.
                var goodSrc = Path.Combine(tmpDir, "good.txt");
                File.WriteAllText(goodSrc, "keep-me");
                var missingSrc = Path.Combine(tmpDir, "gone.txt");
                var staleOut = Path.Combine(tmpDir, "stale-out");
                Directory.CreateDirectory(staleOut);
                var invalidRequest = new CompressionRequest
                {
                    Config = new ConfigSnapshot("", tmpDir, "[set]\r\ncompressDeleteSource=0\r\nzipDir=" + zipDir + "\r\n"),
                    Format = "zip", Sources = new List<string> { goodSrc, missingSrc }, OutputDir = staleOut,
                    SevenZipExe = z7, DeleteSource = "on"
                };
                var compressed = CompressionService.Compress(invalidRequest);
                Check("compression validates all inputs before -sdel", !compressed.Success && compressed.Errors.Count == 1
                    && File.Exists(goodSrc) && Directory.GetFiles(staleOut).Length == 0);
                r = RunProcess(exe, tmpDir, "a", "--format=zip", "--delete-source=on", "--output=" + staleOut,
                    goodSrc, missingSrc);
                Check("cli compression missing input fails before running", r.Exit == 2 && r.Out == ""
                    && r.Err.Contains("ArcFlow: 输入路径不存在：") && File.Exists(goodSrc)
                    && Directory.GetFiles(staleOut).Length == 0, "exit=" + r.Exit + " err=" + r.Err);

                // M09: code page reaches extraction and listing for a legacy GBK filename.
                var gbkDir = Path.Combine(tmpDir, "gbk");
                Directory.CreateDirectory(gbkDir);
                var gbkZip = Path.Combine(gbkDir, "gbk.zip");
                var gbkName = Encoding.GetEncoding(936).GetBytes("中文.txt");
                WriteStoredZip(gbkZip, gbkName, Encoding.UTF8.GetBytes("编码内容"));
                var gbkOut = Path.Combine(tmpDir, "gbk-out");
                Directory.CreateDirectory(gbkOut);
                var gbkRes = Path.Combine(tmpDir, "gbk.json");
                r = RunProcess(exe, tmpDir, "x", "--output=" + gbkOut, "--code-page=936", "--notify=off",
                    "--open-folder=off", "--mojibake=off", "--result=" + gbkRes, gbkZip);
                Check("x code-page decodes legacy archive name", r.Exit == 0
                    && File.Exists(Path.Combine(gbkOut, "中文.txt")), "exit=" + r.Exit + " files="
                    + string.Join(",", Directory.GetFiles(gbkOut).Select(Path.GetFileName).ToArray()) + " out=" + r.Out + " err=" + r.Err);
                r = RunProcess(exe, appDir, "list", "--code-page=936", gbkZip);
                Check("list code-page decodes legacy archive name", r.Exit == 0 && r.Out.Contains("中文.txt"),
                    "exit=" + r.Exit + " out=" + r.Out + " err=" + r.Err);

                // P1/K grouping: multi-selected volumes make one plan item and one extraction task.
                var planParts = new List<string> { "plan" };
                planParts.AddRange(splitParts);
                r = RunCli(planParts.ToArray());
                Check("cli plan deduplicates selected volumes", r.Exit == 0 && r.Out.Contains("\"selected\":8,\"groups\":1,\"expectedTasks\":1,\"blockedGroups\":0")
                    && r.Out.Contains("\"selectedCount\":8,\"volumeCount\":8,\"isFirstSelected\":true"),
                    "exit=" + r.Exit + " out=" + r.Out);
                var splitOut = Path.Combine(tmpDir, "split-two");
                Directory.CreateDirectory(splitOut);
                r = RunProcess(exe, tmpDir, "x", "--output=" + splitOut, "--notify=off", "--open-folder=off",
                    "--result=" + Path.Combine(tmpDir, "split-two.json"), splitParts[0], splitParts[1]);
                Check("cli x deduplicates one selected split group", r.Exit == 0
                    && File.Exists(Path.Combine(splitOut, "data.bin")) && r.Out.Contains("\"sources\":[\"")
                    && !r.Out.Contains("\"sources\":[\"" + splitParts[0].Replace("\\", "\\\\") + "\",{\"status\""),
                    "exit=" + r.Exit + " out=" + r.Out);

                // M01 through the CLI: missing numeric tail blocks plan, completing it reopens one task.
                var tailDir = Path.Combine(tmpDir, "tail");
                Directory.CreateDirectory(tailDir);
                File.Copy(Path.Combine(fx, "split", "num.7z.001"), Path.Combine(tailDir, "num.7z.001"));
                r = RunCli("plan", Path.Combine(tailDir, "num.7z.001"));
                Check("cli plan blocks numeric missing tail", r.Exit == 0 && r.Out.Contains("\"expectedTasks\":0,\"blockedGroups\":1")
                    && r.Out.Contains("\"completeKnown\":true"), "out=" + r.Out);
                for (var i = 2; i <= 6; i++)
                    File.Copy(Path.Combine(fx, "split", "num.7z.00" + i), Path.Combine(tailDir, "num.7z.00" + i));
                r = RunCli("plan", Path.Combine(tailDir, "num.7z.001"));
                Check("cli plan opens after tail arrives", r.Exit == 0 && r.Out.Contains("\"expectedTasks\":1,\"blockedGroups\":0"),
                    "out=" + r.Out);

                // A8: partial task status, skip reasons, log text and retry arguments agree.
                var logApp = NewAppDir(tmpDir, "app-log", zipDir);
                var logExe = Path.Combine(logApp, "ArcFlow.exe");
                var logOut = Path.Combine(tmpDir, "log-out");
                var logCopy = Path.Combine(tmpDir, "log-copy");
                Directory.CreateDirectory(logOut);
                Directory.CreateDirectory(logCopy);
                var logRes = Path.Combine(tmpDir, "log-result.json");
                r = RunProcess(logExe, tmpDir, "x", "--output=" + logOut, "--notify=off", "--open-folder=off",
                    "--nested=off", "--copy-to=" + logCopy, "--result=" + logRes, Path.Combine(fx, "nested.zip"));
                var logPath = Path.Combine(logApp, "ArcFlow.log");
                TaskLogEntry logged = null;
                if (File.Exists(logPath))
                {
                    var blocks = TaskLogWriter.SplitBlocks(File.ReadAllText(logPath, Encoding.UTF8));
                    logged = TaskLog.Parse(blocks.LastOrDefault() ?? "");
                }
                Check("cli partial result and task log agree", r.Exit == 1 && r.Out.Contains("\"status\":\"partial\"")
                    && r.Out.Contains("\"skips\":[{") && logged != null && logged.Result == "部分成功"
                    && logged.Action == "x" && logged.Options.Contains("--nested=off")
                    && !logged.Options.Any(o => o.StartsWith("--result=") || o.StartsWith("--password="))
                    && logged.Steps.Any(s => s.StartsWith("跳过:")), logged == null ? "no log" : string.Join("|", logged.Steps.ToArray()));

                // A8/L03: a failed log write is a visible warning, never a reason to retry the operation.
                var failLogApp = NewAppDir(tmpDir, "app-logfail", zipDir);
                var failLogOut = Path.Combine(tmpDir, "logfail-out");
                Directory.CreateDirectory(failLogOut);
                Directory.CreateDirectory(Path.Combine(failLogApp, "ArcFlow.log"));
                var failLogRes = Path.Combine(tmpDir, "logfail.json");
                r = RunProcess(Path.Combine(failLogApp, "ArcFlow.exe"), tmpDir, "x", "--output=" + failLogOut,
                    "--notify=off", "--open-folder=off", "--result=" + failLogRes, sample);
                Check("cli log failure warns without changing outcome", r.Exit == 0 && File.Exists(failLogRes)
                    && r.Err.Contains("任务日志写入失败"), "exit=" + r.Exit + " err=" + r.Err);

                // Result publication returns 3 and never replaces an existing file.
                var existing = Path.Combine(tmpDir, "existing.json");
                File.WriteAllText(existing, "old");
                Eq("result writer returns exit 3", 3, FileIo.WriteResultFileAtomic(existing, "new"));
                Eq("result writer preserves existing", "old", File.ReadAllText(existing));

                // Task log status mapping covers partial, skipped and cancelled.
                Eq("tasklog result text partial", "部分成功", TaskLogWriter.ResultText("partial"));
                Eq("tasklog result text cancelled", "已取消", TaskLogWriter.ResultText("cancelled"));
                Eq("tasklog timing partial fail", "fail", TaskLog.EntryTimingStatus(new TaskLogEntry { Result = "部分成功" }));
                Eq("tasklog timing cancelled", "cancel", TaskLog.EntryTimingStatus(new TaskLogEntry { Result = "已取消" }));

                r = RunProcess(exe, tmpDir, "x", "--layout=smart", "--folder-name=foo", "--output=" + outDir, sample);
                Check("cli mutually exclusive layout selectors rejected", r.Exit == 2 && r.Err.Contains("互斥"));
                r = RunProcess(exe, tmpDir, "x", "--precheck=maybe", "--output=" + outDir, sample);
                Check("cli invalid precheck rejected", r.Exit == 2 && r.Err.Contains("--precheck 可选值"));
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }
    }
}
