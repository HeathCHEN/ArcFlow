using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using ArcFlow.Cli;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Maintenance;
using ArcFlow.Core.Mojibake;
using ArcFlow.Core.Preview;
using ArcFlow.Core.Util;
using ArcFlow.Core.Watch;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        private static string SemanticsAppDir(string tmpDir, string name, string zipDir, string extraIni = "")
        {
            var appDir = Path.Combine(tmpDir, name);
            Directory.CreateDirectory(appDir);
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.exe"), Path.Combine(appDir, "ArcFlow.exe"));
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.Core.dll"), Path.Combine(appDir, "ArcFlow.Core.dll"));
            File.WriteAllText(Path.Combine(appDir, "ArcFlow.ini"),
                TestSettings + zipDir + "\r\n" + (extraIni ?? ""), new UTF8Encoding(false));
            return appDir;
        }

        private static void TestExtractSemantics()
        {
            // ===== 1. 空压缩包 / 仅空文件夹：引擎成功但无文件按成功 =====
            var empty = new ExtractionFixture();
            empty.Write = dir => { };
            var emptyResult = empty.Execute();
            Check("semantics empty archive succeeds with step", emptyResult.Success && emptyResult.Status == "ok"
                && emptyResult.EmptyExtraction && emptyResult.ExitCode == 0
                && emptyResult.Errors.Count == 0 && emptyResult.Outputs.Count == 0 && emptyResult.LocalOutputs.Count == 0
                && emptyResult.Steps.Any(s => s.Contains("压缩包为空或只包含空文件夹")),
                "status=" + emptyResult.Status + " steps=" + string.Join("|", emptyResult.Steps.ToArray()));
            var emptyDirs = new ExtractionFixture();
            emptyDirs.Write = dir => Directory.CreateDirectory(Path.Combine(dir, "only-empty"));
            var emptyDirsResult = emptyDirs.Execute();
            Check("semantics empty folders archive succeeds", emptyDirsResult.Success && emptyDirsResult.EmptyExtraction
                && emptyDirsResult.Outputs.Count == 0, "status=" + emptyDirsResult.Status);
            var filtered = new ExtractionFixture("[deleteExp]\r\n1=^drop\r\n");
            filtered.Request.MojibakeFix = false;
            filtered.Write = dir => File.WriteAllText(Path.Combine(dir, "drop.txt"), "x");
            var filteredResult = filtered.Execute();
            Check("semantics rules removed all files still fails", !filteredResult.Success
                && filteredResult.Errors.Any(e => e.Message.Contains("没有"))
                && !filteredResult.EmptyExtraction
                && filtered.Recycled.Any(p => p.EndsWith("drop.txt")));

            // ===== 2. successPercent 容忍（旧版 IsSuccess） =====
            Func<int, int, string, string, ExtractionFixture> toleranceFixture = (sourceSize, extractedSize, engineText, extraIni) =>
            {
                var f = new ExtractionFixture(extraIni);
                File.WriteAllBytes(f.Request.SourcePath, new byte[sourceSize]);
                f.Code = 2;
                f.ExtractOutput = engineText;
                f.Request.MojibakeFix = false;
                f.Write = dir => File.WriteAllBytes(Path.Combine(dir, "a.txt"), new byte[extractedSize]);
                return f;
            };
            var tolerated = toleranceFixture(1000, 950, "ERROR: CRC Failed : a.txt", "");
            var toleratedResult = tolerated.Execute();
            Check("semantics successPercent tolerates 95% crc exit2", toleratedResult.Success
                && toleratedResult.SuccessPercentApplied && toleratedResult.ToleratedExitCode == 2
                && toleratedResult.Outputs.Count == 1 && toleratedResult.Outputs[0].EndsWith("a.txt")
                && toleratedResult.Steps.Any(s => s.Contains("successPercent 容忍") && s.Contains("95")),
                "status=" + toleratedResult.Status + " err=" + (toleratedResult.Errors.Count > 0 ? toleratedResult.Errors[0].Message : ""));
            var below = toleranceFixture(1000, 850, "ERROR: CRC Failed : a.txt", "");
            var belowResult = below.Execute();
            Check("semantics successPercent fails below threshold", !belowResult.Success && !belowResult.SuccessPercentApplied
                && belowResult.Errors.Any(e => e.Message.Contains("CRC 校验失败")),
                belowResult.Errors.Count > 0 ? belowResult.Errors[0].Message : "");
            var boundary = toleranceFixture(1000, 900, "ERROR: CRC Failed : a.txt", "");
            var boundaryResult = boundary.Execute();
            Check("semantics successPercent boundary is strict greater", !boundaryResult.Success && !boundaryResult.SuccessPercentApplied,
                boundaryResult.Errors.Count > 0 ? boundaryResult.Errors[0].Message : "");
            boundary.Request.SuccessPercent = 89;
            var lowerThreshold = boundary.Execute();
            Check("semantics successPercent threshold setting honored", lowerThreshold.Success && lowerThreshold.SuccessPercentApplied);
            var truncated = toleranceFixture(1000, 950, "ERROR: Unexpected end of archive", "");
            var truncatedResult = truncated.Execute();
            Check("semantics successPercent never masks truncated/missing volume", !truncatedResult.Success
                && !truncatedResult.SuccessPercentApplied
                && truncatedResult.Errors.Any(e => e.Message.Contains("压缩包不完整") || e.Message.Contains("缺少后续分卷")),
                truncatedResult.Errors.Count > 0 ? truncatedResult.Errors[0].Message : "");
            var wrongPass = toleranceFixture(1000, 950, "ERROR: Wrong password : a.txt", "");
            var wrongPassResult = wrongPass.Execute();
            Check("semantics successPercent never masks wrong password", !wrongPassResult.Success
                && !wrongPassResult.SuccessPercentApplied
                && wrongPassResult.Errors.Any(e => e.Message.Contains("密码错误")),
                wrongPassResult.Errors.Count > 0 ? wrongPassResult.Errors[0].Message : "");
            var diskFull = toleranceFixture(1000, 950, "ERROR: There is not enough space on the disk", "");
            var diskFullResult = diskFull.Execute();
            Check("semantics successPercent never masks disk full", !diskFullResult.Success
                && !diskFullResult.SuccessPercentApplied
                && diskFullResult.Errors.Any(e => e.Message.Contains("磁盘空间不足")),
                diskFullResult.Errors.Count > 0 ? diskFullResult.Errors[0].Message : "");
            var engineFail = toleranceFixture(1000, 0, "ERROR: CRC Failed : a.txt", "");
            var engineFailResult = engineFail.Execute();
            Check("semantics engine failure with no output reports failure not empty success", !engineFailResult.Success
                && !engineFailResult.EmptyExtraction
                && engineFailResult.Errors.Any(e => e.Message.Contains("CRC 校验失败"))
                && !engineFailResult.Steps.Any(s => s.Contains("压缩包为空或只包含空文件夹")),
                engineFailResult.Errors.Count > 0 ? engineFailResult.Errors[0].Message : "");

            // ===== 11. 失败原因归类 =====
            string reason;
            Eq("semantics classify disk full", FailureKind.DiskFull,
                FailureClassifier.ClassifyText("ERROR: There is not enough space on the disk", out reason));
            Eq("semantics disk full reason", "磁盘空间不足", reason);
            Eq("semantics classify missing volume", FailureKind.Truncated,
                FailureClassifier.ClassifyText("ERROR: Missing volume : part.7z.003", out reason));
            Check("semantics missing volume reason", reason.Contains("缺少后续分卷"));
            Eq("semantics classify crc", FailureKind.Crc, FailureClassifier.ClassifyText("Data Error : a.txt", out reason));
            Check("semantics crc reason", reason.Contains("CRC 校验失败"));
            Eq("semantics classify permission", FailureKind.Permission,
                FailureClassifier.ClassifyText("Access is denied", out reason));
            Eq("semantics classify unsupported", FailureKind.UnsupportedFormat,
                FailureClassifier.ClassifyText("Cannot open the file as archive", out reason));
            Eq("semantics classify exit7 generic", FailureKind.Other, FailureClassifier.ClassifySevenZip("", 7, out reason));
            Eq("semantics exit7 reason", "7-Zip 退出码 7", reason);

            // ===== 3. 乱码确认 / 外部工具 / 自动关闭 / 跳过复制 =====
            var badName = Encoding.GetEncoding(936).GetString(Encoding.UTF8.GetBytes("中文.txt"));
            var mojibake = new ExtractionFixture();
            mojibake.Request.MojibakeFix = true;
            mojibake.Request.CopyTo = true;
            mojibake.Request.MojibakeExe = Path.Combine(mojibake.Root, "日文乱码处理软件.exe");
            File.WriteAllText(mojibake.Request.MojibakeExe, "");
            mojibake.Write = dir => File.WriteAllText(Path.Combine(dir, badName), "value");
            var confirmCalls = 0;
            MojibakeConfirmRequest confirmSeen = null;
            MojibakeToolRequest toolSeen = null;
            mojibake.Request.MojibakeConfirm = req => { confirmCalls++; confirmSeen = req; return false; };
            mojibake.Request.MojibakeTool = req => { toolSeen = req; return new MojibakeToolResult { Started = true, Closed = true }; };
            var mojibakeResult = mojibake.Execute();
            Check("semantics mojibake decline runs tool and skips copy", confirmCalls == 1 && confirmSeen.Plan.Count == 1
                && toolSeen != null && toolSeen.Exe.EndsWith("日文乱码处理软件.exe") && !toolSeen.Silent
                && toolSeen.Target.Contains(mojibake.Request.OutputDir)
                && mojibakeResult.Success && mojibakeResult.Status == "partial" && mojibakeResult.ExitCode == 1
                && mojibakeResult.MojibakeSkippedCopy && mojibakeResult.CopySkipped
                && mojibakeResult.Copies.Count == 0 && mojibake.Recycled.Count == 0
                && mojibakeResult.LocalOutputs.Count == 1
                && mojibakeResult.Steps.Any(s => s.Contains("调用日文乱码处理软件"))
                && mojibakeResult.Steps.Any(s => s.Contains("已自动关闭日文乱码处理软件"))
                && mojibakeResult.Steps.Any(s => s.Contains("检测到乱码，已跳过自动复制")),
                "confirm=" + confirmCalls + " steps=" + string.Join("|", mojibakeResult.Steps.ToArray()));
            var mojibakeAccepted = new ExtractionFixture();
            mojibakeAccepted.Request.MojibakeFix = true;
            mojibakeAccepted.Request.MojibakeExe = Path.Combine(mojibakeAccepted.Root, "tool.exe");
            File.WriteAllText(mojibakeAccepted.Request.MojibakeExe, "");
            mojibakeAccepted.Write = dir => File.WriteAllText(Path.Combine(dir, badName), "value");
            var acceptCalls = 0;
            var toolCalls = 0;
            mojibakeAccepted.Request.MojibakeConfirm = req => { acceptCalls++; return true; };
            mojibakeAccepted.Request.MojibakeTool = req => { toolCalls++; return new MojibakeToolResult { Started = true, Closed = true }; };
            var acceptedResult = mojibakeAccepted.Execute();
            Check("semantics mojibake confirmed auto renames without tool", acceptCalls == 1 && toolCalls == 0
                && acceptedResult.Success && !acceptedResult.MojibakeSkippedCopy
                && acceptedResult.Outputs.Single().EndsWith("中文.txt"),
                acceptedResult.Outputs.Count > 0 ? acceptedResult.Outputs[0] : "");
            var missingTool = new ExtractionFixture();
            missingTool.Request.MojibakeFix = true;
            missingTool.Request.CopyTo = true;
            missingTool.Request.MojibakeExe = Path.Combine(missingTool.Root, "no-such-tool.exe");
            missingTool.Write = dir => File.WriteAllText(Path.Combine(dir, badName), "value");
            missingTool.Request.MojibakeConfirm = req => false;
            var missingToolResult = missingTool.Execute();
            Check("semantics mojibake missing tool fails and marks copy skipped", !missingToolResult.Success
                && missingToolResult.Errors.Any(e => e.Message.Contains("未找到日文乱码处理软件"))
                && missingToolResult.MojibakeSkippedCopy && missingToolResult.CopySkipped
                && missingTool.Request.CopyToDir != "" && !Directory.Exists(missingTool.Request.CopyToDir)
                && missingTool.Recycled.Count == 0,
                missingToolResult.Errors.Count > 0 ? missingToolResult.Errors[0].Message : "");
            var toolError = new ExtractionFixture();
            toolError.Request.MojibakeFix = true;
            toolError.Request.MojibakeExe = Path.Combine(toolError.Root, "tool.exe");
            File.WriteAllText(toolError.Request.MojibakeExe, "");
            toolError.Write = dir => File.WriteAllText(Path.Combine(dir, badName), "value");
            toolError.Request.MojibakeConfirm = req => false;
            toolError.Request.MojibakeTool = req => new MojibakeToolResult { Started = true, Closed = false, Error = "调用日文乱码处理软件失败：boom" };
            var toolErrorResult = toolError.Execute();
            Check("semantics mojibake tool error recorded", !toolErrorResult.Success
                && toolErrorResult.Errors.Any(e => e.Message.Contains("调用日文乱码处理软件失败"))
                && !toolErrorResult.MojibakeSkippedCopy);

            Eq("semantics mojibake confirm message truncated", 10,
                MojibakeService.BuildConfirmMessage(Enumerable.Range(0, 12)
                    .Select(i => new MojibakePlanItem { Old = "a" + i + ".txt", New = "b" + i + ".txt" }).ToList())
                    .Split('\n').Count(l => l.Contains("→")));
            Check("semantics mojibake confirm message tail",
                MojibakeService.BuildConfirmMessage(Enumerable.Range(0, 12)
                    .Select(i => new MojibakePlanItem { Old = "a" + i + ".txt", New = "b" + i + ".txt" }).ToList())
                    .Contains("……另有 2 项") && MojibakeService.BuildConfirmMessage(Enumerable.Range(0, 12)
                    .Select(i => new MojibakePlanItem { Old = "a" + i + ".txt", New = "b" + i + ".txt" }).ToList())
                    .Contains("跳过本次自动复制"));
            var sigDir = Path.Combine(Path.GetDirectoryName(TempPath("sig")), "sig");
            Directory.CreateDirectory(sigDir);
            var sigFile = Path.Combine(sigDir, "a.txt");
            File.WriteAllText(sigFile, "x");
            var sig1 = MojibakeService.MojibakeTreeSignature(sigDir);
            File.Move(sigFile, Path.Combine(sigDir, "b.txt"));
            var sig2 = MojibakeService.MojibakeTreeSignature(sigDir);
            Check("semantics mojibake tree signature changes on rename", sig1 != sig2 && sig1.Length == 16);
            var missingToolUnit = MojibakeService.RunTool(new MojibakeToolRequest
                { Exe = Path.Combine(sigDir, "missing.exe"), Target = sigDir });
            Check("semantics mojibake run tool reports missing exe",
                missingToolUnit.Error.Contains("未找到日文乱码处理软件") && !missingToolUnit.Started);
            try
            {
                using (var quick = Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"),
                    Arguments = "/c exit 0", UseShellExecute = false, CreateNoWindow = true
                }))
                {
                    quick.WaitForExit(3000);
                    Check("semantics mojibake wait tool sees exited process",
                        MojibakeService.WaitAndCloseTool(quick, sigDir, 500, 50, 10));
                }
            }
            catch (Exception ex) { Check("semantics mojibake wait tool sees exited process", false, ex.Message); }
            try
            {
                var killer = Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"),
                    Arguments = "/c ping -n 20 127.0.0.1 > nul", UseShellExecute = false, CreateNoWindow = true
                });
                var closed = MojibakeService.WaitAndCloseTool(killer, sigDir, 80, 20, 10);
                killer.WaitForExit(3000);
                Check("semantics mojibake wait tool times out and closes process",
                    closed && killer.HasExited, "closed=" + closed + " exited=" + killer.HasExited);
            }
            catch (Exception ex) { Check("semantics mojibake wait tool times out and closes process", false, ex.Message); }

            // ===== 5. deleteExp 进回收站 + --rules=off =====
            var deleteExp = new ExtractionFixture("[deleteExp]\r\n1=^drop\r\n");
            deleteExp.Request.MojibakeFix = false;
            deleteExp.Write = dir =>
            {
                File.WriteAllText(Path.Combine(dir, "drop.txt"), "d");
                File.WriteAllText(Path.Combine(dir, "keep.txt"), "k");
            };
            var deleteExpResult = deleteExp.Execute();
            Check("semantics deleteExp recycles matched item", deleteExpResult.Success
                && deleteExpResult.Outputs.Count == 1 && deleteExpResult.Outputs[0].EndsWith("keep.txt")
                && deleteExp.Recycled.Any(p => p.EndsWith("drop.txt"))
                && !deleteExpResult.Outputs.Any(p => p.EndsWith("drop.txt"))
                && deleteExpResult.Steps.Any(s => s.Contains("删除:") && s.Contains("匹配 deleteExp")),
                "steps=" + string.Join("|", deleteExpResult.Steps.ToArray()));
            var rulesOff = new ExtractionFixture("[deleteExp]\r\n1=^drop\r\n");
            rulesOff.Request.MojibakeFix = false;
            rulesOff.Request.RulesOn = false;
            rulesOff.Write = dir =>
            {
                File.WriteAllText(Path.Combine(dir, "drop.txt"), "d");
                File.WriteAllText(Path.Combine(dir, "keep.txt"), "k");
            };
            var rulesOffResult = rulesOff.Execute();
            Check("semantics deleteExp respects rules off", rulesOffResult.Success
                && rulesOffResult.Outputs.Count == 2
                && rulesOffResult.Outputs.Any(p => p.EndsWith("drop.txt"))
                && !rulesOff.Recycled.Any(p => p.EndsWith("drop.txt")));

            // ===== 4. 请求绑定（CLI/ini 合并） =====
            var bindRoot = Path.GetDirectoryName(TempPath("bind"));
            var bindOut = Directory.CreateDirectory(Path.Combine(bindRoot, "out")).FullName;
            var bindCopy = Directory.CreateDirectory(Path.Combine(bindRoot, "copy")).FullName;
            var bindZip = Path.Combine(bindRoot, "a.zip");
            File.WriteAllBytes(bindZip, new byte[] { 1 });
            var bindConfig = new ConfigSnapshot(Path.Combine(bindRoot, "ArcFlow.ini"), bindRoot,
                "[set]\r\ncopyCancelCleanup=0\r\nsuccessPercent=85\r\nresultNotify=0\r\nopenFolderAfter=1\r\n"
                + "extractPrecheck=0\r\nmojibakeFix=0\r\ncopyTo=1\r\ncopyToDir=" + bindCopy + "\r\n"
                + "delSource=1\r\nrules=1\r\n");
            var cli = CliArguments.Parse(new[] { "x", "--output=" + bindOut, bindZip });
            var bound = cli.Extraction(bindConfig, bindZip);
            Check("semantics request binds ini defaults", !bound.CopyCancelCleanup && bound.SuccessPercent == 85
                && !bound.ResultNotify && bound.OpenFolderAfter && bound.Precheck == false
                && !bound.MojibakeFix && bound.CopyTo && bound.CopyToDir == bindCopy
                && bound.DelSource && bound.RulesOn);
            var cli2 = CliArguments.Parse(new[] { "x", "--output=" + bindOut, "--copy-to=off", "--source=keep",
                "--precheck=on", "--notify=on", "--open-folder=off", "--mojibake=on", "--rules=off", bindZip });
            var bound2 = cli2.Extraction(bindConfig, bindZip);
            Check("semantics request binds cli overrides", bound2.CopyCancelCleanup == false && bound2.SuccessPercent == 85
                && !bound2.CopyTo && !bound2.DelSource && bound2.Precheck == true
                && bound2.ResultNotify && !bound2.OpenFolderAfter && bound2.MojibakeFix && !bound2.RulesOn);
            // ===== 6. 复制保留创建时间/属性（含目录与只读文件） =====
            var copyRoot = Path.GetDirectoryName(TempPath("copymeta"));
            var srcDir = Directory.CreateDirectory(Path.Combine(copyRoot, "src")).FullName;
            var subDir = Directory.CreateDirectory(Path.Combine(srcDir, "sub")).FullName;
            var srcFile = Path.Combine(subDir, "readonly.txt");
            File.WriteAllText(srcFile, "meta");
            var creation = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
            var modified = new DateTime(2002, 3, 4, 5, 6, 7, DateTimeKind.Utc);
            var dirCreation = new DateTime(2003, 4, 5, 6, 7, 8, DateTimeKind.Utc);
            File.SetCreationTimeUtc(srcFile, creation);
            File.SetLastWriteTimeUtc(srcFile, modified);
            File.SetAttributes(srcFile, FileAttributes.ReadOnly);
            Directory.SetCreationTimeUtc(subDir, dirCreation);
            var copyDest = Directory.CreateDirectory(Path.Combine(copyRoot, "dst")).FullName;
            var copyEvents = new List<Tuple<int, string, string>>();
            var copyResult = ExtractionService.Copy(new[] { srcDir }, copyDest, null, true, null,
                (id, p1, p2) => copyEvents.Add(Tuple.Create(id, p1, p2 ?? "")));
            var dstFile = Path.Combine(copyDest, "src", "sub", "readonly.txt");
            var dstSub = Path.Combine(copyDest, "src", "sub");
            Check("semantics copy preserves creation time and attributes", copyResult.Success
                && File.Exists(dstFile)
                && Math.Abs((File.GetCreationTimeUtc(dstFile) - creation).TotalSeconds) < 1
                && Math.Abs((File.GetLastWriteTimeUtc(dstFile) - modified).TotalSeconds) < 1
                && (File.GetAttributes(dstFile) & FileAttributes.ReadOnly) != 0
                && Directory.Exists(dstSub)
                && Math.Abs((Directory.GetCreationTimeUtc(dstSub) - dirCreation).TotalSeconds) < 1,
                "exists=" + File.Exists(dstFile) + " created=" + (File.Exists(dstFile) ? File.GetCreationTimeUtc(dstFile).ToString("o") : "")
                + " attrs=" + (File.Exists(dstFile) ? File.GetAttributes(dstFile).ToString() : ""));
            Check("semantics copy refreshes target explorer only", copyEvents.Any(e => e.Item1 == ExplorerRefresh.EventUpdateDir
                && e.Item2 == copyDest) && copyEvents.Any(e => e.Item1 == ExplorerRefresh.EventUpdateDir
                && e.Item2 == Path.GetDirectoryName(copyDest)));
            try { File.SetAttributes(srcFile, FileAttributes.Normal); } catch { }
            try { File.SetAttributes(dstFile, FileAttributes.Normal); } catch { }

            // ===== 7. 启动维护：孤儿/旧临时目录、旧备份、预览缓存临时文件 =====
            var maintRoot = Path.GetDirectoryName(TempPath("maint"));
            var tempBase = Directory.CreateDirectory(Path.Combine(maintRoot, "temp")).FullName;
            var now = DateTime.UtcNow;
            Func<string, DateTime, string> mkTemp = (name, mtime) =>
            {
                var dir = Directory.CreateDirectory(Path.Combine(tempBase, name)).FullName;
                Directory.SetLastWriteTimeUtc(dir, mtime);
                return dir;
            };
            var orphan = mkTemp("ArcFlow-0123456789abcdef", now);
            var legacyPidDead = mkTemp("SmartZip-9999-1-2", now);
            var legacyPidAlive = mkTemp("SmartZip-1234-1-2", now);
            var legacySplitAlive = mkTemp("SmartZip-split-1234-2-3", now);
            var legacyNestedDead = mkTemp("SmartZip-nested-abc-9999-2-3", now);
            var legacyHostAlive = mkTemp("SmartZip-archive-1234-2", now);
            var legacyNoPidOld = mkTemp("SmartZip-100-200", now.AddMinutes(-90));
            var legacyNoPidNew = mkTemp("SmartZip-101-201", now.AddMinutes(-30));
            var szOld = mkTemp("SZ_20200101000000_9999_1", now.AddDays(-8));
            var szRecent = mkTemp("SZ_20200101000000_9999_2", now);
            var foreign = mkTemp("NotOurs-123", now.AddDays(-30));
            var alive = new HashSet<int> { 1234 };
            var removed = MaintenanceService.CleanupStaleTempDirs(tempBase, pid => alive.Contains(pid), false, now, 42);
            Check("semantics startup cleanup removes dead/orphan temp dirs",
                !Directory.Exists(orphan) && !Directory.Exists(legacyPidDead) && !Directory.Exists(legacyNestedDead)
                && !Directory.Exists(legacyNoPidOld) && !Directory.Exists(szOld)
                && Directory.Exists(legacyPidAlive) && Directory.Exists(legacySplitAlive)
                && Directory.Exists(legacyHostAlive) && Directory.Exists(legacyNoPidNew)
                && Directory.Exists(szRecent) && Directory.Exists(foreign) && removed == 5,
                "removed=" + removed);
            var tempBase2 = Directory.CreateDirectory(Path.Combine(maintRoot, "temp2")).FullName;
            Func<string, DateTime, string> mkTemp2 = (name, mtime) =>
            {
                var dir = Directory.CreateDirectory(Path.Combine(tempBase2, name)).FullName;
                Directory.SetLastWriteTimeUtc(dir, mtime);
                return dir;
            };
            var activeWhileOther = mkTemp2("ArcFlow-aaaaaaaaaaaaaaaa", now);
            var staleWhileOther = mkTemp2("ArcFlow-bbbbbbbbbbbbbbbb", now.AddDays(-8));
            MaintenanceService.CleanupStaleTempDirs(tempBase2, pid => false, true, now, 42);
            Check("semantics startup cleanup keeps active ArcFlow staging when other process runs",
                Directory.Exists(activeWhileOther) && !Directory.Exists(staleWhileOther));

            var backupDir = Directory.CreateDirectory(Path.Combine(maintRoot, "backups")).FullName;
            for (var i = 0; i < 5; i++)
            {
                var upd = Directory.CreateDirectory(Path.Combine(backupDir, "backup_update_2026010" + (i + 1) + "_010203")).FullName;
                Directory.SetLastWriteTimeUtc(upd, now.AddHours(-i));
                var bef = Directory.CreateDirectory(Path.Combine(backupDir, "backup_before_v1" + i + "_2026010" + (i + 1) + "_010203")).FullName;
                Directory.SetLastWriteTimeUtc(bef, now.AddHours(-i));
            }
            var keepNonMatching = Directory.CreateDirectory(Path.Combine(backupDir, "backup_update_keepme")).FullName;
            var keepWatch = Path.Combine(backupDir, "watch.log");
            File.WriteAllText(keepWatch, "log");
            var backupsRemoved = MaintenanceService.CleanOldBackups(backupDir, 3);
            Check("semantics startup cleanup keeps newest 3 backups and user files",
                backupsRemoved == 4 && Directory.Exists(keepNonMatching) && File.Exists(keepWatch)
                && Directory.GetDirectories(backupDir, "backup_update_*").Length == 4 /* 3 kept + 1 non-matching */
                && Directory.GetDirectories(backupDir, "backup_before_*").Length == 3,
                "removed=" + backupsRemoved);
            var cacheDir = Path.Combine(PathUtil.DataDir(Environment.GetEnvironmentVariable("LOCALAPPDATA")), "PreviewCache");
            Directory.CreateDirectory(cacheDir);
            var cacheTmp = Path.Combine(cacheDir, "preview_12345678.cache.tmp.999999");
            File.WriteAllText(cacheTmp, "tmp");
            var previewRemoved = MaintenanceService.CleanupPreviewCacheTemp();
            Check("semantics startup cleanup removes preview cache temp", previewRemoved >= 1 && !File.Exists(cacheTmp),
                "removed=" + previewRemoved);
            var startup = MaintenanceService.RunStartup(backupDir);
            Check("semantics startup maintenance tolerates missing/foreign state", startup != null && File.Exists(keepWatch));

            // ===== 8. Explorer 刷新（提取产物/改名/删源 + 不刷新无关目录） =====
            var scanEvents = new List<Tuple<int, string, string>>();
            var renameFix = new ExtractionFixture();
            renameFix.Request.MojibakeFix = false;
            renameFix.Request.ShellNotify = (id, p1, p2) => scanEvents.Add(Tuple.Create(id, p1, p2 ?? ""));
            renameFix.Request.RenameExt["txt"] = "log";
            renameFix.Write = dir => File.WriteAllText(Path.Combine(dir, "note.txt"), "n");
            var renameResult = renameFix.Execute();
            Check("semantics extraction refresh and rename events", renameResult.Success
                && renameResult.Outputs.Single().EndsWith("note.log")
                && scanEvents.Any(e => e.Item1 == ExplorerRefresh.EventUpdateDir
                    && e.Item2 == renameFix.Request.OutputDir)
                && scanEvents.Any(e => e.Item1 == ExplorerRefresh.EventRenameItem
                    && e.Item2.EndsWith("note.txt") && e.Item3.EndsWith("note.log"))
                && scanEvents.Any(e => e.Item1 == ExplorerRefresh.EventUpdateDir),
                string.Join(";", scanEvents.Select(e => e.Item1.ToString("X") + ":" + Path.GetFileName(e.Item2)).ToArray()));
            var unrelatedDir = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(TempPath("unrelated")), "unrelated")).FullName;
            var directEvents = new List<Tuple<int, string, string>>();
            var refreshDir = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(TempPath("refresh")), "target")).FullName;
            ExplorerRefresh.RefreshDirectory(refreshDir, (id, p1, p2) => directEvents.Add(Tuple.Create(id, p1, p2 ?? "")));
            Check("semantics explorer refresh updates target and parent only",
                directEvents.Count == 2
                && directEvents.Any(e => e.Item1 == ExplorerRefresh.EventUpdateDir && e.Item2 == refreshDir)
                && directEvents.Any(e => e.Item1 == ExplorerRefresh.EventUpdateDir && e.Item2 == Path.GetDirectoryName(refreshDir))
                && !directEvents.Any(e => e.Item2 == unrelatedDir),
                string.Join(";", directEvents.Select(e => e.Item2).ToArray()));
            var delFixture = new ExtractionFixture();
            delFixture.Request.MojibakeFix = false;
            var delEvents = new List<Tuple<int, string, string>>();
            delFixture.Request.ShellNotify = (id, p1, p2) => delEvents.Add(Tuple.Create(id, p1, p2 ?? ""));
            delFixture.Write = dir => File.WriteAllText(Path.Combine(dir, "a.txt"), "a");
            var delResult = ExtractionService.ExtractBatch(new[] { delFixture.Request }, true, path =>
            {
                delFixture.Recycled.Add(path);
                if (File.Exists(path)) File.Delete(path);
                else if (Directory.Exists(path)) Directory.Delete(path, true);
            }, delFixture.Engine, delFixture.Lock).Single();
            Check("semantics source recycle notifies explorer delete", delResult.Success
                && !File.Exists(delFixture.Request.SourcePath)
                && delEvents.Any(e => e.Item1 == ExplorerRefresh.EventDelete
                    && string.Equals(e.Item2, delFixture.Request.SourcePath, StringComparison.OrdinalIgnoreCase)),
                string.Join(";", delEvents.Select(e => e.Item1.ToString("X") + ":" + e.Item2).ToArray()));

            // ===== 9. 调试日志：默认不开启、脱敏、cmdLog 保护库禁用、大小上限 =====
            var defaultLogDir = Directory.CreateDirectory(Path.Combine(maintRoot, "log-default")).FullName;
            var defaultFixture = new ExtractionFixture();
            var defaultRequest = defaultFixture.Request.Snapshot();
            defaultRequest.Config = new ConfigSnapshot(Path.Combine(defaultLogDir, "ArcFlow.ini"), defaultLogDir, "[set]\r\n");
            defaultRequest.MojibakeFix = false;
            var defaultLog = new DebugLog(defaultRequest.Config);
            Check("semantics debug log disabled by default", !defaultLog.Enabled
                && !Directory.GetFiles(defaultLogDir).Any());
            var levelDir = Directory.CreateDirectory(Path.Combine(maintRoot, "log-level")).FullName;
            var levelLog = new DebugLog(levelDir, 2, false, false, 4096);
            var wroteDelete = levelLog.Log("删除: item", 1);
            var wroteRename = levelLog.Log("改名: item", 2);
            var wroteError = levelLog.Log("命令行错误: item", 3);
            var wroteOther = levelLog.Log("其他: item", 5);
            var levelText = File.ReadAllText(Path.Combine(levelDir, "log.txt"), Encoding.UTF8);
            Check("semantics debug log filters by logLevel",
                wroteDelete && wroteRename && !wroteError && !wroteOther
                && levelText.Contains("[删除]") && levelText.Contains("[重命名]")
                && !levelText.Contains("命令行错误") && !levelText.Contains("其他: item")
                && !File.Exists(Path.Combine(levelDir, "cmdLog.txt")),
                levelText);
            var logDir = Directory.CreateDirectory(Path.Combine(maintRoot, "log-on")).FullName;
            var log = new DebugLog(logDir, 5, true, false, 512);
            Check("semantics debug log redacts and bounds files",
                log.Enabled && log.LogCommand("7z x -pSecretPass --password=Other \"a.zip\"", "output ok", 2)
                && log.Log("普通日志 -pInlineSecret", 5));
            for (var i = 0; i < 20; i++) log.Log("循环日志 " + i + " " + new string('y', 40), 5);
            log.Log("匹配: TopSecret", 5);
            var logFile = Path.Combine(logDir, "log.txt");
            var cmdFile = Path.Combine(logDir, "cmdLog.txt");
            var allLogText = string.Join("\n", Directory.GetFiles(logDir, "log.txt*").Select(f => File.ReadAllText(f, Encoding.UTF8)));
            var allCmdText = string.Join("\n", Directory.GetFiles(logDir, "cmdLog.txt*").Select(f => File.ReadAllText(f, Encoding.UTF8)));
            Check("semantics debug log text redacted", File.Exists(cmdFile) && allCmdText.Contains("-p***")
                && allCmdText.Contains("--password=***") && !allCmdText.Contains("SecretPass")
                && !allCmdText.Contains("Other") && allLogText.Contains("匹配: ***")
                && !allLogText.Contains("TopSecret")
                && DebugLog.RedactSecrets("run -pInlineSecret --password=Other 匹配: Secret")
                    .Contains("-p***") && !DebugLog.RedactSecrets("run -pInlineSecret --password=Other 匹配: Secret")
                    .Contains("InlineSecret"));
            var sizesOk = new FileInfo(logFile).Length <= 512 && new FileInfo(cmdFile).Length <= 512
                && (!File.Exists(logFile + ".1") || new FileInfo(logFile + ".1").Length <= 512)
                && (!File.Exists(cmdFile + ".1") || new FileInfo(cmdFile + ".1").Length <= 512);
            Check("semantics debug log bounded size", sizesOk,
                "log=" + new FileInfo(logFile).Length + " cmd=" + new FileInfo(cmdFile).Length);
            var protectedDir = Directory.CreateDirectory(Path.Combine(maintRoot, "log-vault")).FullName;
            var protectedLog = new DebugLog(protectedDir, 5, true, true, 4096);
            Check("semantics cmdLog disabled when vault protected", !protectedLog.CmdEnabled
                && !protectedLog.LogCommand("x -pSecretVault", "out", 0)
                && !File.Exists(Path.Combine(protectedDir, "cmdLog.txt"))
                && protectedLog.Log("匹配: VaultSecret", 5)
                && !File.ReadAllText(Path.Combine(protectedDir, "log.txt"), Encoding.UTF8).Contains("VaultSecret")
                && File.ReadAllText(Path.Combine(protectedDir, "log.txt"), Encoding.UTF8).Contains("匹配: ***"));

            // ===== 10. list/preview 默认代码页自动重试（Core 逻辑，桩不需要引擎） =====
            Check("semantics garbled entry detection", MojibakeService.IsGarbledName(badName)
                && MojibakeService.IsGarbledName("涓枃.txt") && !MojibakeService.IsGarbledName("中文.txt"));

            // ===== 1/3/10 watch 语义：空包成功、乱码跳过复制通知 =====
            var watchRoot = Path.GetDirectoryName(TempPath("watchsem"));
            var watchDir = WatchFolder(watchRoot, "dir");
            var watchData = WatchFolder(watchRoot, "data");
            var watchOut = WatchFolder(watchRoot, "out");
            var watchCopy = WatchFolder(watchRoot, "copy");
            var watchConfig = new ConfigSnapshot("", watchRoot, WatchIni(watchDir,
                "watchAuto=1\r\nwatchSilent=1\r\nwatchNotifyEnabled=1\r\ntargetDir=" + watchOut +
                "\r\ncopyTo=1\r\ncopyToDir=" + watchCopy));
            var watchExtract = new Func<ExtractionRequest, ExtractionResult>(request =>
            {
                var name = Path.GetFileName(request.SourcePath);
                if (name == "empty.zip")
                    return new ExtractionResult { Status = "ok", Success = true, EmptyExtraction = true };
                var output = Path.Combine(watchOut, "gj.txt");
                File.WriteAllText(output, "x");
                return new ExtractionResult
                {
                    Status = "partial", Success = true, MojibakeSkippedCopy = true, CopySkipped = true,
                    Outputs = new List<string> { output }, LocalOutputs = new List<string> { output }
                };
            });
            var watchCore = new WatchServiceCore(watchConfig, watchData, "", watchExtract);
            var watchNotices = new List<WatchNotification>();
            watchCore.Notification += watchNotices.Add;
            var watchNow = DateTime.Now;
            WatchZip(watchDir, "empty.zip");
            WatchZip(watchDir, "mojibake.zip");
            watchCore.ScanOnce(watchNow);
            watchCore.ScanOnce(watchNow.AddSeconds(4));
            var emptyDone = watchNotices.FirstOrDefault(n => n.Kind == "done" && n.Source.EndsWith("empty.zip"));
            var mojiDone = watchNotices.FirstOrDefault(n => n.Kind == "done" && n.Source.EndsWith("mojibake.zip"));
            var mojiCopy = watchNotices.FirstOrDefault(n => n.Kind == "copy" && n.Source.EndsWith("mojibake.zip"));
            Check("semantics watch empty extraction reports success", emptyDone != null && emptyDone.Success
                && emptyDone.OutputPath == "" && !watchNotices.Any(n => n.Kind == "copy" && n.Source.EndsWith("empty.zip")),
                emptyDone == null ? "no done" : emptyDone.Message);
            Check("semantics watch mojibake skipped copy reports copy skip", mojiDone != null && mojiDone.Success
                && mojiCopy != null && !mojiCopy.Success && mojiCopy.Message.Contains("复制完成：mojibake.zip")
                && mojiCopy.Message.Contains("已跳过") && mojiCopy.Message.Contains("检测到乱码"),
                mojiCopy == null ? "no copy notice" : mojiCopy.Message);
        }

        private static void TestExtractSemanticsEngine()
        {
            var fx = Path.Combine(FixtureDir, "fixtures");
            var z7 = selectedEngine;
            var tmpDir = Path.GetDirectoryName(TempPath("sem"));
            var appDir = SemanticsAppDir(tmpDir, "app-sem", Path.GetDirectoryName(z7));

            // ===== 10. list 默认自动修复乱码，显式 --code-page 不重试 =====
            var mojibake = Path.Combine(fx, "mojibake.zip");
            var r = RunProcess(Path.Combine(appDir, "ArcFlow.exe"), appDir, "list", mojibake);
            Check("semantics cli list defaults to utf8 retry", r.Exit == 0 && r.Out.Contains("\"path\":\"中文.txt\"")
                && !r.Out.Contains("涓") && r.Out.Contains("\"detectedCodePage\":\"65001\""),
                "exit=" + r.Exit + " out=" + r.Out + " err=" + r.Err);
            r = RunProcess(Path.Combine(appDir, "ArcFlow.exe"), appDir, "list", "--code-page=936", mojibake);
            Check("semantics cli list explicit code-page skips retry", r.Exit == 0
                && !r.Out.Contains("\"path\":\"中文.txt\"") && !r.Out.Contains("detectedCodePage"),
                "exit=" + r.Exit + " out=" + r.Out);
            r = RunProcess(Path.Combine(appDir, "ArcFlow.exe"), appDir, "list", "--code-page=65001", mojibake);
            Check("semantics cli list explicit utf8 code-page works", r.Exit == 0
                && r.Out.Contains("\"path\":\"中文.txt\"") && !r.Out.Contains("detectedCodePage"),
                "exit=" + r.Exit + " out=" + r.Out);
            r = RunProcess(Path.Combine(appDir, "ArcFlow.exe"), appDir, "detect", "--encoding=on", mojibake);
            Check("semantics cli detect encoding reports detectedCodePage", r.Exit == 0
                && r.Out.Contains("\"garbled\":true") && r.Out.Contains("\"detectedCodePage\":\"65001\"")
                && r.Out.Contains("\"recommendedCodePage\":\"65001\"")
                && r.Out.Contains("检测到疑似 GBK 乱码文件名，已按 UTF-8 重试成功，建议使用 --code-page=65001"),
                "exit=" + r.Exit + " out=" + r.Out);

            // Core list/preview listing path also picks the detected codepage.
            var listing = ArchiveListService.List(mojibake, null, z7, 0, 0);
            Check("semantics archive list service retries utf8", listing.Status == "ok"
                && listing.Listing != null && listing.Listing.Entries.Any(e => e.Path == "中文.txt")
                && listing.DetectedCodePage == "65001" && listing.Listing.DetectedCodePage == "65001");
            var explicitListing = ArchiveListService.List(mojibake, null, z7, 0, 936);
            Check("semantics archive list service explicit codepage no retry", explicitListing.Status == "ok"
                && explicitListing.Listing != null && explicitListing.DetectedCodePage == ""
                && !explicitListing.Listing.Entries.Any(e => e.Path == "中文.txt"));
            var previewConfig = new ConfigSnapshot(Path.Combine(tmpDir, "pc.ini"), tmpDir,
                "[set]\r\ncopyCancelCleanup=0\r\nsuccessPercent=77\r\nresultNotify=0\r\nopenFolderAfter=1\r\nzipDir="
                + Path.GetDirectoryName(z7) + "\r\n");
            using (var preview = new PreviewEngine(previewConfig, "", 0, () => false,
                Directory.CreateDirectory(Path.Combine(tmpDir, "pw")).FullName))
            {
                var previewListing = preview.Load(Path.Combine(fx, "sample.zip"), false, false);
                var previewRequest = preview.Request(Directory.CreateDirectory(Path.Combine(tmpDir, "po")).FullName);
                Check("semantics preview request binds options", previewListing != null
                    && !previewRequest.CopyCancelCleanup && previewRequest.SuccessPercent == 77
                    && !previewRequest.ResultNotify && previewRequest.OpenFolderAfter);
                var mojiPreviewListing = preview.Load(mojibake, false, false);
                var mojiPreviewRequest = preview.Request(Directory.CreateDirectory(Path.Combine(tmpDir, "po2")).FullName);
                Check("semantics preview uses detected codepage for smart extract",
                    mojiPreviewListing != null && mojiPreviewListing.Entries.Any(e => e.Path == "中文.txt")
                    && mojiPreviewRequest.CodePage == "65001",
                    "codePage=" + mojiPreviewRequest.CodePage);
                var mojiStage = preview.Stage(mojibake, new[] { "中文.txt" }, false);
                Check("preview stages selected entry with detected code page", File.Exists(Path.Combine(mojiStage, "中文.txt")));
                preview.Workspace.Release(mojiStage);
                preview.Load(Path.Combine(fx, "sample.zip"), false, false);
                Eq("new preview does not inherit detected code page", 0, preview.ExtractionCodePage);
                using (var cachedPreview = new PreviewEngine(previewConfig, "", 0, () => false,
                    Directory.CreateDirectory(Path.Combine(tmpDir, "pw2")).FullName))
                {
                    var cachedListing = cachedPreview.Load(mojibake, false, false);
                    var cachedRequest = cachedPreview.Request(Directory.CreateDirectory(Path.Combine(tmpDir, "po3")).FullName);
                    Check("semantics preview listing cache keeps detected codepage",
                        cachedListing != null && cachedListing.DetectedCodePage == "65001"
                        && cachedRequest.CodePage == "65001",
                        "detected=" + (cachedListing == null ? "" : cachedListing.DetectedCodePage)
                        + " codePage=" + cachedRequest.CodePage);
                }
            }

            // ===== 1. 空 zip / 仅空目录 zip CLI 成功 =====
            var emptyZip = Path.Combine(tmpDir, "empty.zip");
            var eocd = new byte[22];
            eocd[0] = 0x50; eocd[1] = 0x4B; eocd[2] = 0x05; eocd[3] = 0x06;
            File.WriteAllBytes(emptyZip, eocd);
            var emptyOut = Directory.CreateDirectory(Path.Combine(tmpDir, "empty-out")).FullName;
            var emptyRes = Path.Combine(tmpDir, "empty.json");
            r = RunProcess(Path.Combine(appDir, "ArcFlow.exe"), tmpDir, "x", "--output=" + emptyOut,
                "--notify=off", "--open-folder=off", "--result=" + emptyRes, emptyZip);
            Check("semantics cli empty zip succeeds", r.Exit == 0 && r.Out.Contains("\"status\":\"ok\"")
                && r.Out.Contains("\"outputs\":[],\"localOutputs\":[],\"copies\":[],\"errors\":[],\"skips\":[]")
                && Directory.GetFileSystemEntries(emptyOut).Length == 0,
                "exit=" + r.Exit + " out=" + r.Out + " err=" + r.Err);
            var emptyDirZip = Path.Combine(tmpDir, "emptydir.zip");
            using (var stream = new FileStream(emptyDirZip, FileMode.CreateNew))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                archive.CreateEntry("emptyfolder/");
            }
            var emptyDirOut = Directory.CreateDirectory(Path.Combine(tmpDir, "emptydir-out")).FullName;
            r = RunProcess(Path.Combine(appDir, "ArcFlow.exe"), tmpDir, "x", "--output=" + emptyDirOut,
                "--notify=off", "--open-folder=off", "--result=" + Path.Combine(tmpDir, "emptydir.json"), emptyDirZip);
            Check("semantics cli empty-dir zip succeeds", r.Exit == 0 && r.Out.Contains("\"status\":\"ok\"")
                && Directory.GetFileSystemEntries(emptyDirOut).Length == 0,
                "exit=" + r.Exit + " out=" + r.Out + " err=" + r.Err);
            var emptyLog = Path.Combine(appDir, "ArcFlow.log");
            var emptyLogText = File.Exists(emptyLog) ? File.ReadAllText(emptyLog, Encoding.UTF8) : "";
            Check("semantics cli empty zip log records message", emptyLogText.Contains("压缩包为空或只包含空文件夹"),
                emptyLogText);

            // ===== 11. 截断 / CRC 失败原因（真实 7-Zip） =====
            var truncZip = Path.Combine(tmpDir, "truncated.zip");
            var sampleBytes = File.ReadAllBytes(Path.Combine(fx, "sample.zip"));
            var keep = Math.Max(0, sampleBytes.Length - 60);
            File.WriteAllBytes(truncZip, sampleBytes.Take(keep).ToArray());
            var truncOut = Directory.CreateDirectory(Path.Combine(tmpDir, "trunc-out")).FullName;
            r = RunProcess(Path.Combine(appDir, "ArcFlow.exe"), tmpDir, "x", "--output=" + truncOut,
                "--notify=off", "--open-folder=off", "--result=" + Path.Combine(tmpDir, "trunc.json"), truncZip);
            Check("semantics cli truncated archive failure reason", r.Exit == 1 && r.Out.Contains("\"status\":\"failed\"")
                && (r.Out.Contains("压缩包不完整") || r.Out.Contains("缺少后续分卷") || r.Out.Contains("无法读取压缩包")),
                "exit=" + r.Exit + " out=" + r.Out);

            var crcZip = Path.Combine(tmpDir, "crc.zip");
            var crcName = Encoding.ASCII.GetBytes("bad.txt");
            WriteStoredZip(crcZip, crcName, Encoding.ASCII.GetBytes(new string('A', 100)));
            var crcBytes = File.ReadAllBytes(crcZip);
            crcBytes[30 + crcName.Length] ^= 0xFF;
            File.WriteAllBytes(crcZip, crcBytes);
            var crcOut = Directory.CreateDirectory(Path.Combine(tmpDir, "crc-out")).FullName;
            r = RunProcess(Path.Combine(appDir, "ArcFlow.exe"), tmpDir, "x", "--output=" + crcOut,
                "--notify=off", "--open-folder=off", "--result=" + Path.Combine(tmpDir, "crc.json"), crcZip);
            Check("semantics cli crc failure reason", r.Exit == 1 && r.Out.Contains("\"status\":\"failed\"")
                && r.Out.Contains("CRC 校验失败"), "exit=" + r.Exit + " out=" + r.Out);

            // ===== 9. CLI 调试日志：脱敏、路径、默认不创建 =====
            var plainApp = SemanticsAppDir(tmpDir, "app-sem-log-off", Path.GetDirectoryName(z7));
            r = RunProcess(Path.Combine(plainApp, "ArcFlow.exe"), tmpDir, "x",
                "--output=" + Directory.CreateDirectory(Path.Combine(tmpDir, "plain-out")).FullName,
                "--notify=off", "--open-folder=off", "--result=" + Path.Combine(tmpDir, "plain.json"),
                Path.Combine(fx, "sample.zip"));
            Check("semantics cli debug logs off by default", r.Exit == 0
                && !File.Exists(Path.Combine(plainApp, "log.txt"))
                && !File.Exists(Path.Combine(plainApp, "cmdLog.txt")));

            var logApp = SemanticsAppDir(tmpDir, "app-sem-log-on", Path.GetDirectoryName(z7),
                "logLevel=5\r\ncmdLog=1\r\n");
            r = RunProcess(Path.Combine(logApp, "ArcFlow.exe"), tmpDir, "x",
                "--output=" + Directory.CreateDirectory(Path.Combine(tmpDir, "secret-out")).FullName,
                "--notify=off", "--open-folder=off", "--password=ArcFlowPass!",
                "--result=" + Path.Combine(tmpDir, "secret.json"), Path.Combine(fx, "secret-aes.zip"));
            var logText = File.Exists(Path.Combine(logApp, "log.txt")) ? File.ReadAllText(Path.Combine(logApp, "log.txt"), Encoding.UTF8) : "";
            var cmdText = File.Exists(Path.Combine(logApp, "cmdLog.txt")) ? File.ReadAllText(Path.Combine(logApp, "cmdLog.txt"), Encoding.UTF8) : "";
            Check("semantics cli debug logs write redacted", r.Exit == 0
                && logText.Length > 0 && cmdText.Length > 0
                && !logText.Contains("ArcFlowPass!") && !cmdText.Contains("ArcFlowPass!")
                && (logText.Contains("-p***") || cmdText.Contains("-p***")),
                "exit=" + r.Exit + " log=" + logText.Length + " cmd=" + cmdText.Length);
            var vaultApp = SemanticsAppDir(tmpDir, "app-sem-log-vault", Path.GetDirectoryName(z7),
                "logLevel=5\r\ncmdLog=1\r\n" + "[passwordVault]\r\nversion=1\r\nmode=ask\r\n"
                + "data1=+JAp2v55ExOhGJN4sOV6MpzBLXYOi1+UY03aTA9kY3jClEKQyyhfBRoB5Zhwgq1dISbGKLXqi7X5Mb0PiE97Feb2yekB2tD4ewTztphyrNpy5ktmAQ6lG7st+BJtY77WpL0=\r\n");
            r = RunProcess(Path.Combine(vaultApp, "ArcFlow.exe"), tmpDir, "x",
                "--output=" + Directory.CreateDirectory(Path.Combine(tmpDir, "vault-out")).FullName,
                "--notify=off", "--open-folder=off", "--result=" + Path.Combine(tmpDir, "vault.json"),
                Path.Combine(fx, "sample.zip"));
            Check("semantics cli cmdLog disabled when vault protected", r.Exit == 0
                && File.Exists(Path.Combine(vaultApp, "log.txt"))
                && !File.Exists(Path.Combine(vaultApp, "cmdLog.txt")),
                "exit=" + r.Exit + " out=" + r.Out + " err=" + r.Err);

            // ===== 6. CLI copy 保留创建时间 =====
            var metaSrc = Path.Combine(tmpDir, "meta-source.txt");
            File.WriteAllText(metaSrc, "meta-cli");
            var metaCreated = new DateTime(1999, 12, 31, 23, 58, 57, DateTimeKind.Utc);
            File.SetCreationTimeUtc(metaSrc, metaCreated);
            var metaDst = Directory.CreateDirectory(Path.Combine(tmpDir, "meta-dst")).FullName;
            r = RunProcess(Path.Combine(appDir, "ArcFlow.exe"), tmpDir, "copy", "--to=" + metaDst,
                "--result=" + Path.Combine(tmpDir, "meta.json"), metaSrc);
            var metaCopied = Path.Combine(metaDst, "meta-source.txt");
            Check("semantics cli copy preserves creation time", r.Exit == 0 && File.Exists(metaCopied)
                && Math.Abs((File.GetCreationTimeUtc(metaCopied) - metaCreated).TotalSeconds) < 1,
                "exit=" + r.Exit + " created=" + (File.Exists(metaCopied) ? File.GetCreationTimeUtc(metaCopied).ToString("o") : ""));
        }
    }
}
