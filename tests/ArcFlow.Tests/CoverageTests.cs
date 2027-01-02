using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using ArcFlow.Cli;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Cache;
using ArcFlow.Core.Compression;
using ArcFlow.Core.Config;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Mojibake;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Util;
using ArcFlow.Core.Verification;
using ArcFlow.Core.Watch;
using ArcFlow.Settings;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        private static void TestCoverageRepairs()
        {
            var root = Path.GetDirectoryName(TempPath("coverage"));
            try
            {
                TestArchiveCheckCoverage(root);
                TestExtractionEdgeCoverage(root);
                TestEmbeddedAndSplitCoverage(root);
                TestPreviewListingCacheCoverage(root);
                TestCompressionPureCoverage(root);
                TestCliArgumentsCoverage(root);
                TestLocalizationCoverage();
                TestUtilCoverage(root);
                TestMojibakeCoverage(root);
                TestWatchStatePruneAndVolumesCoverage(root);
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        }

        private static void TestArchiveCheckCoverage(string root)
        {
            var cfg = new ConfigSnapshot("", root, "[set]\r\npassProbeEnabled=0\r\n");
            var openVault = PasswordSession.Create(cfg, "");
            var checker = new ArchiveCheckService(cfg, openVault, Path.Combine(root, "7z.exe"));

            var missing = checker.AnalyzeTestOutput("Missing volume : pack.z02\r\nMissing volume : pack.z02\r\nMissing volume : pack.z03\n", 2);
            Check("verify analyzes deduplicated missing volumes",
                !missing.Ok && missing.Incomplete && missing.Missing.Count == 2
                && missing.Missing[0] == "pack.z02" && missing.Missing[1] == "pack.z03");

            var eof = checker.AnalyzeTestOutput("ERROR: Unexpected end of archive\n", 2);
            Check("verify analyzes unexpected eof", !eof.Ok && eof.Incomplete && !eof.Corrupt);

            var crc = checker.AnalyzeTestOutput("ERROR: CRC Failed : a.txt\nData Error : b.txt\n", 2);
            Check("verify analyzes crc and captures first detail",
                !crc.Ok && crc.Corrupt && crc.Detail == "ERROR: CRC Failed : a.txt");

            var headers = checker.AnalyzeTestOutput("Headers Error\n", 2);
            Check("verify analyzes headers error", !headers.Ok && headers.Corrupt && headers.Detail == "Headers Error");

            foreach (var msg in new[] { "Can not open the file as archive", "Cannot open the file as archive", "Can't open as archive" })
                Check("verify analyzes invalid message: " + msg, checker.AnalyzeTestOutput(msg, 2).Invalid);

            var tail = checker.AnalyzeTestOutput("Warnings: 1\nThere are data after the end of archive\n", 0);
            Check("verify warning data after end stays ok", tail.Ok && tail.Warning == "压缩包末尾有多余数据");

            var method = checker.AnalyzeTestOutput("Unsupported Method : foo\n", 0);
            Check("verify warning unsupported method stays ok", method.Ok && method.Warning == "包含无法校验的压缩方式");

            var warnExit1 = checker.AnalyzeTestOutput("Warnings: 1\n", 1);
            Check("verify exit code 1 warning tolerance", warnExit1.Ok && warnExit1.Warning == "7-Zip 报告 1 个警告");

            var enc = checker.AnalyzeTestOutput("Can not open encrypted archive. Wrong password?\n", 2);
            Check("verify encrypted output not tolerated on exit 1",
                !checker.AnalyzeTestOutput("Wrong password\n", 1).Ok && enc.Encrypted);

            var singleVol = new VolumeSet { First = Path.Combine(root, "a.zip"), Volumes = new List<string> { Path.Combine(root, "a.zip") } };
            var multiVol = new VolumeSet { First = Path.Combine(root, "a.part1.rar"), Volumes = new List<string> { Path.Combine(root, "a.part1.rar"), Path.Combine(root, "a.part2.rar") } };

            var cancelledRes = checker.ApplyVerifyInfo(new ArchiveCheckResult(), singleVol, new VerifyInfo { Ok = false, Code = 2 }, true);
            Check("check cancellation overrides previous failed password attempt", cancelledRes.Code == 255 && !cancelledRes.Ok);
            Eq("verify apply cancelled reason", "检查已取消", cancelledRes.Reason);
            var cancelService = new ArchiveCheckService(cfg, openVault, Path.Combine(root, "7z.exe"), () => true);
            var cancelledCheck = cancelService.Check(Path.Combine(FixtureDir, "fixtures", "sample.zip"));
            Check("check cancel returns cancelled result",
                cancelledCheck.Code == 255 && cancelledCheck.Reason == "检查已取消" && !cancelledCheck.Ok,
                cancelledCheck.Reason);

            var singleInc = checker.ApplyVerifyInfo(new ArchiveCheckResult(), singleVol, new VerifyInfo { Incomplete = true, Code = 2 });
            Check("verify apply single volume incomplete", singleInc.Reason.Contains("压缩包不完整"));

            var multiInc = checker.ApplyVerifyInfo(new ArchiveCheckResult(), multiVol, new VerifyInfo { Incomplete = true, Code = 2 });
            Check("verify apply multi volume incomplete names last", multiInc.Reason.Contains("a.part2.rar"));

            var missRes = checker.ApplyVerifyInfo(new ArchiveCheckResult(), multiVol, new VerifyInfo { Missing = new List<string> { "a.part3.rar" }, Incomplete = true, Code = 2 });
            Check("verify apply missing volume reason", missRes.Reason == "缺少分卷：a.part3.rar");

            var crcRes = checker.ApplyVerifyInfo(new ArchiveCheckResult(), singleVol, crc);
            Check("verify apply corrupt reason includes detail", crcRes.Reason.Contains("CRC 校验失败") && crcRes.Reason.Contains("ERROR: CRC Failed : a.txt"));

            var invRes = checker.ApplyVerifyInfo(new ArchiveCheckResult(), singleVol, new VerifyInfo { Invalid = true, Code = 2 });
            Check("verify apply invalid reason", invRes.Reason.Contains("无法读取压缩包"));

            var warnOnly = checker.ApplyVerifyInfo(new ArchiveCheckResult(), singleVol, new VerifyInfo { Ok = false, Warning = "自定义警告", Code = 2 });
            Eq("verify apply warning fallback", "自定义警告", warnOnly.Reason);

            var codeFallback = checker.ApplyVerifyInfo(new ArchiveCheckResult(), singleVol, new VerifyInfo { Ok = false, Code = 7 });
            Eq("verify apply exit code fallback", "检查失败（7-Zip 退出码 7）", codeFallback.Reason);

            var lockedCfg = new ConfigSnapshot("", root, "[set]\r\npassProbeEnabled=1\r\n[passwordVault]\r\nversion=1\r\nmode=ask\r\n");
            var lockedSession = PasswordSession.Create(lockedCfg, "");
            var lockedChecker = new ArchiveCheckService(lockedCfg, lockedSession, Path.Combine(root, "7z.exe"));
            var lockedRes = lockedChecker.ApplyVerifyInfo(new ArchiveCheckResult(), singleVol, new VerifyInfo { Encrypted = true, Code = 2 });
            Eq("verify apply locked vault reason", "密码库已锁定，无可用密码", lockedRes.Reason);
            var unlockedRes = checker.ApplyVerifyInfo(new ArchiveCheckResult(), singleVol, new VerifyInfo { Encrypted = true, Code = 2 });
            Eq("verify apply no password reason", "压缩包已加密，密码库中没有可用密码", unlockedRes.Reason);
        }

        private static void TestExtractionEdgeCoverage(string root)
        {
            var cfg = new ConfigSnapshot("", root, "[set]\r\ndelSource=0\r\ndelWhenHasPass=0\r\ndelIntermediate=1\r\n");
            var dummyExe = Path.Combine(root, "fake-7z.exe");
            File.WriteAllText(dummyExe, "stub");
            var taskCtx = new ExtractionTaskContext(new ExtractionRequest { Config = cfg, SevenZipExe = dummyExe, OutputDir = root });

            Eq("folder name strips tar.gz", "pkg", taskCtx.ArchiveOutputFolderName(@"C:\d\pkg.tar.gz", "archive-name", ""));
            Eq("folder name strips tar.bz2", "pkg", taskCtx.ArchiveOutputFolderName(@"C:\d\pkg.tar.bz2", "archive-name", ""));
            Eq("folder name strips tar.xz", "pkg", taskCtx.ArchiveOutputFolderName(@"C:\d\pkg.tar.xz", "archive-name", ""));
            Eq("folder name strips tar.zst", "pkg", taskCtx.ArchiveOutputFolderName(@"C:\d\pkg.tar.zst", "archive-name", ""));
            Eq("folder name strips 7z.001", "pkg", taskCtx.ArchiveOutputFolderName(@"C:\d\pkg.7z.001", "archive-name", ""));
            Eq("folder name strips part1.rar", "pkg", taskCtx.ArchiveOutputFolderName(@"C:\d\pkg.part1.rar", "archive-name", ""));
            Eq("folder name trims trailing dots/spaces", "pkg", taskCtx.ArchiveOutputFolderName(@"C:\d\pkg . .zip", "archive-name", ""));
            Eq("folder name keeps full on archive-file-name", "pkg.tar.gz", taskCtx.ArchiveOutputFolderName(@"C:\d\pkg.tar.gz", "archive-file-name", ""));
            Eq("folder name prefers custom", "custom", taskCtx.ArchiveOutputFolderName(@"C:\d\pkg.zip", "archive-name", "custom"));
            Eq("folder name empty strip falls back", ".zip", taskCtx.ArchiveOutputFolderName(@"C:\d\.zip", "archive-name", ""));

            Eq("listed bytes sums entries", 1250L, ExtractionService.ListedBytes("Size = 1000\r\nPath = a\r\nSize = 250\n"));
            Eq("listed bytes empty", 0L, ExtractionService.ListedBytes(""));
            var overflow = false;
            try { ExtractionService.ListedBytes("Size = " + long.MaxValue + "\nSize = 1\n"); }
            catch (OverflowException) { overflow = true; }
            Check("listed bytes throws on overflow", overflow);

            // Rename longest suffix match and guard against turning non-archive into archive extension.
            var renameCfg = new ConfigSnapshot("", root,
                "[set]\r\ndelSource=0\r\n[renameExt]\r\n1=txt<--->md\r\n2=tar.txt<--->log\r\n3=dat<--->zip\r\n");
            var renameOut = Directory.CreateDirectory(Path.Combine(root, "rename-out")).FullName;
            var fileLong = Path.Combine(renameOut, "report.tar.txt");
            var filePlain = Path.Combine(renameOut, "notes.txt");
            var fileGuard = Path.Combine(renameOut, "plain.dat");
            File.WriteAllText(fileLong, "hello");
            File.WriteAllText(filePlain, "notes");
            File.WriteAllText(fileGuard, "not-a-zip");
            var renameCtx = new ExtractionTaskContext(new ExtractionRequest { Config = renameCfg, RulesOn = true, SevenZipExe = dummyExe, OutputDir = renameOut });
            renameCtx.Result.LocalOutputs.AddRange(new[] { fileLong, filePlain, fileGuard });
            renameCtx.FinalizeOutputRenames();
            Check("rename picks longest suffix match",
                File.Exists(Path.Combine(renameOut, "report.log")) && !File.Exists(fileLong));
            Check("rename applies plain extension map",
                File.Exists(Path.Combine(renameOut, "notes.md")) && !File.Exists(filePlain));
            Check("rename guards non-archive to archive ext",
                File.Exists(fileGuard) && !File.Exists(Path.Combine(renameOut, "plain.zip")));

            // Invalid rename target (empty/reserved) should skip cleanly without losing file.
            var invalidRenameCfg = new ConfigSnapshot("", root, "[set]\r\ndelSource=0\r\n[renameName]\r\n1=bad<--->con\r\n");
            var invOut = Directory.CreateDirectory(Path.Combine(root, "rename-inv")).FullName;
            var invFile = Path.Combine(invOut, "bad.txt");
            File.WriteAllText(invFile, "keep");
            var invCtx = new ExtractionTaskContext(new ExtractionRequest { Config = invalidRenameCfg, RulesOn = true, SevenZipExe = dummyExe, OutputDir = invOut });
            invCtx.Result.LocalOutputs.Add(invFile);
            invCtx.FinalizeOutputRenames();
            Check("rename skips reserved target name",
                File.Exists(invFile) && invCtx.Result.Skips.Any(s => s.Message.Contains("改名目标无效")));

            // delWhenHasPass: recycle only when a password was actually used.
            var passDir = Directory.CreateDirectory(Path.Combine(root, "if-pass")).FullName;
            var plainZip = Path.Combine(passDir, "plain.zip");
            var encZip = Path.Combine(passDir, "enc.zip");
            File.Copy(Path.Combine(FixtureDir, "fixtures", "sample.zip"), plainZip);
            File.Copy(Path.Combine(FixtureDir, "fixtures", "secret-aes.zip"), encZip);
            var passCfg = new ConfigSnapshot("", root, "[set]\r\ndelSource=0\r\ndelWhenHasPass=1\r\ndelIntermediate=1\r\n[password]\r\n1=ArcFlowPass!\r\n");
            var recycled = new List<string>();
            EngineRun fakeEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                {
                    var isEnc = args.Contains("enc.zip");
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = isEnc ? "Encrypted = +\n" : "Path = a.txt\n" };
                }
                if (args.StartsWith("t ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = args.Contains("ArcFlowPass!") ? 0 : 2 };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(args, "-o\"([^\"]+)\"");
                    var dir = m.Groups[1].Value;
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "ok.txt"), "data");
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var lockName = @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N");
            var plainOut = Directory.CreateDirectory(Path.Combine(root, "if-pass-plain")).FullName;
            var rPlain = ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = passCfg, SourcePath = plainZip, SelectedSources = new List<string> { plainZip },
                    OutputDir = plainOut, SevenZipExe = dummyExe, DelWhenHasPass = true, Layout = "direct"
                }
            }, true, p => recycled.Add(p), fakeEngine, lockName).Single();
            Check("delWhenHasPass keeps non-encrypted source",
                rPlain.Success && recycled.Count == 0 && File.Exists(plainZip));

            var encOut = Directory.CreateDirectory(Path.Combine(root, "if-pass-enc")).FullName;
            var rEnc = ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = passCfg, SourcePath = encZip, SelectedSources = new List<string> { encZip },
                    OutputDir = encOut, SevenZipExe = dummyExe, DelWhenHasPass = true, Layout = "direct"
                }
            }, true, p => recycled.Add(p), fakeEngine, lockName).Single();
            Check("delWhenHasPass recycles encrypted source via delegate",
                rEnc.Success && recycled.Contains(Path.GetFullPath(encZip)));

            // 8-layer nesting cap via fake engine.
            var chainDir = Directory.CreateDirectory(Path.Combine(root, "nest-cap")).FullName;
            var chainSrc = Path.Combine(chainDir, "layer0.zip");
            File.Copy(Path.Combine(FixtureDir, "fixtures", "sample.zip"), chainSrc);
            var layer = 0;
            EngineRun deepEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = next.zip\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(args, "-o\"([^\"]+)\"");
                    var dir = m.Groups[1].Value;
                    Directory.CreateDirectory(dir);
                    layer++;
                    if (layer <= 10)
                        File.Copy(Path.Combine(FixtureDir, "fixtures", "sample.zip"), Path.Combine(dir, "layer" + layer + ".zip"));
                    else
                        File.WriteAllText(Path.Combine(dir, "bottom.txt"), "done");
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var capOut = Directory.CreateDirectory(Path.Combine(root, "nest-cap-out")).FullName;
            var capRecycled = new List<string>();
            var capRes = ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = cfg, SourcePath = chainSrc, SelectedSources = new List<string> { chainSrc },
                    OutputDir = capOut, SevenZipExe = dummyExe, Nesting = true, DeleteIntermediate = true,
                    DelSource = true, Layout = "direct"
                }
            }, true, p => capRecycled.Add(p), deepEngine, lockName).Single();
            Check("nesting enforces 8-layer cap and preserves sources",
                !capRes.Success && capRes.Errors.Any(e => e.Message.Contains("超过上限（8 层）"))
                && capRecycled.Count == 0 && File.Exists(chainSrc));

            // DeleteIntermediate = false retains inner archive.
            var keepIntDir = Directory.CreateDirectory(Path.Combine(root, "keep-int")).FullName;
            var keepIntSrc = Path.Combine(keepIntDir, "outer.zip");
            File.Copy(Path.Combine(FixtureDir, "fixtures", "sample.zip"), keepIntSrc);
            var stepCount = 0;
            EngineRun oneNestEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = x\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(args, "-o\"([^\"]+)\"");
                    var dir = m.Groups[1].Value;
                    Directory.CreateDirectory(dir);
                    stepCount++;
                    if (stepCount == 1)
                        File.Copy(Path.Combine(FixtureDir, "fixtures", "sample.zip"), Path.Combine(dir, "inner.zip"));
                    else
                        File.WriteAllText(Path.Combine(dir, "leaf.txt"), "leaf");
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var keepIntOut = Directory.CreateDirectory(Path.Combine(root, "keep-int-out")).FullName;
            var keepIntRecycled = new List<string>();
            var keepIntRes = ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = cfg, SourcePath = keepIntSrc, SelectedSources = new List<string> { keepIntSrc },
                    OutputDir = keepIntOut, SevenZipExe = dummyExe, Nesting = true, DeleteIntermediate = false,
                    Layout = "direct"
                }
            }, true, p => keepIntRecycled.Add(p), oneNestEngine, lockName).Single();
            Check("deleteIntermediate=false retains inner archive",
                keepIntRes.Success && File.Exists(Path.Combine(keepIntOut, "inner.zip"))
                && File.Exists(Path.Combine(keepIntOut, "leaf.txt")) && keepIntRecycled.Count == 0);

            // NestingMuilt = true expands multiple inner archives inside a single top-level folder.
            var multiNestDir = Directory.CreateDirectory(Path.Combine(root, "multi-nest")).FullName;
            var multiNestSrc = Path.Combine(multiNestDir, "bundle.zip");
            File.Copy(Path.Combine(FixtureDir, "fixtures", "sample.zip"), multiNestSrc);
            var mStep = 0;
            EngineRun multiNestEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = x\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(args, "-o\"([^\"]+)\"");
                    var dir = m.Groups[1].Value;
                    Directory.CreateDirectory(dir);
                    mStep++;
                    if (mStep == 1)
                    {
                        var top = Directory.CreateDirectory(Path.Combine(dir, "pack")).FullName;
                        File.Copy(Path.Combine(FixtureDir, "fixtures", "sample.zip"), Path.Combine(top, "one.zip"));
                        File.Copy(Path.Combine(FixtureDir, "fixtures", "sample.zip"), Path.Combine(top, "two.zip"));
                    }
                    else File.WriteAllText(Path.Combine(dir, "done" + mStep + ".txt"), "ok");
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var multiNestOut = Directory.CreateDirectory(Path.Combine(root, "multi-nest-out")).FullName;
            var multiNestRes = ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = cfg, SourcePath = multiNestSrc, SelectedSources = new List<string> { multiNestSrc },
                    OutputDir = multiNestOut, SevenZipExe = dummyExe, Nesting = false, NestingMuilt = true,
                    DeleteIntermediate = false, Layout = "smart"
                }
            }, true, p => { }, multiNestEngine, lockName).Single();
            Check("nestingMuilt top expands multiple inner archives in folder",
                multiNestRes.Success && File.Exists(Path.Combine(multiNestOut, "pack", "done2.txt"))
                && File.Exists(Path.Combine(multiNestOut, "pack", "done3.txt")));

            // SourceGroup rejects unverifiable numeric chain (Unknown -> Complete=false -> Failure!=null).
            var sgDir = Directory.CreateDirectory(Path.Combine(root, "sg-unsafe")).FullName;
            var sg1 = Path.Combine(sgDir, "raw.bin.001");
            var sg2 = Path.Combine(sgDir, "raw.bin.002");
            File.WriteAllBytes(sg1, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
            File.WriteAllBytes(sg2, new byte[] { 9, 10, 11, 12, 13, 14, 15, 16 });
            var sg = new SourceGroup(sg1);
            Check("source group blocks unverifiable numeric chain",
                sg.IsVolume && sg.Failure != null);

            // Nested split group containing an external member must fail and keep the group.
            var extSplitOut = Directory.CreateDirectory(Path.Combine(root, "ext-split-out")).FullName;
            var foreignPart = Path.Combine(extSplitOut, "inner.7z.002");
            File.Copy(Path.Combine(FixtureDir, "fixtures", "split", "num.7z.002"), foreignPart);
            var extSrc = Path.Combine(root, "ext-split.zip");
            File.Copy(Path.Combine(FixtureDir, "fixtures", "sample.zip"), extSrc);
            var extCalled = 0;
            EngineRun extEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = inner.7z.001\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(args, "-o\"([^\"]+)\"");
                    var dir = m.Groups[1].Value;
                    Directory.CreateDirectory(dir);
                    extCalled++;
                    File.Copy(Path.Combine(FixtureDir, "fixtures", "split", "num.7z.001"), Path.Combine(dir, "inner.7z.001"));
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var extRes = ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = cfg, SourcePath = extSrc, SelectedSources = new List<string> { extSrc },
                    OutputDir = extSplitOut, SevenZipExe = dummyExe, Nesting = true, Layout = "direct"
                }
            }, true, p => { }, extEngine, lockName).Single();
            Check("nested split with external member fails safely",
                !extRes.Success && File.Exists(foreignPart)
                && extRes.Errors.Any(e => e.Message.Contains("分卷") || e.Message.Contains("非本次产物")));
        }

        private static void TestEmbeddedAndSplitCoverage(string root)
        {
            var fx = Path.Combine(FixtureDir, "fixtures");
            var zip = Path.Combine(fx, "sample.zip");
            var d = Directory.CreateDirectory(Path.Combine(root, "emb-split")).FullName;

            // Slice bounds & cancellation.
            var sliced = Path.Combine(d, "slice.zip");
            Check("slice rejects negative offset", !EmbeddedArchive.Slice(zip, -1, 10, sliced));
            Check("slice rejects empty range", !EmbeddedArchive.Slice(zip, 10, 10, sliced));
            Check("slice rejects past eof", !EmbeddedArchive.Slice(zip, 0, new FileInfo(zip).Length + 100, sliced));
            Check("slice honors cancellation", !EmbeddedArchive.Slice(zip, 0, new FileInfo(zip).Length, sliced, () => true));

            // Large (>=1MB) non-PK .z01 is still rejected as split-part.
            var bigZ01 = Path.Combine(d, "big.z01");
            using (var fs = new FileStream(bigZ01, FileMode.Create, FileAccess.Write))
            {
                fs.SetLength(1048576);
            }
            var bigZ01Probe = EmbeddedArchive.Probe(bigZ01);
            Check("large non-pk z01 rejected as split-part",
                !bigZ01Probe.Found && bigZ01Probe.Failure == "split-part" && bigZ01Probe.SplitPart == "zip-split");

            // Damaged ZIP header (valid PK\x03\x04 prefix, truncated/corrupt body).
            var damaged = Path.Combine(d, "damaged.zip");
            File.WriteAllBytes(damaged, new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
            var damagedProbe = EmbeddedArchive.Probe(damaged);
            Check("damaged zip reports failure without false match", !damagedProbe.Found && damagedProbe.Failure != "none");

            // Browser-renamed main ZIP paired with .z01 (e.g. pack (01).zip + pack.z01).
            var brDir = Directory.CreateDirectory(Path.Combine(d, "browser")).FullName;
            var brZ01 = Path.Combine(brDir, "pack.z01");
            var brMain = Path.Combine(brDir, "pack (01).zip");
            File.WriteAllBytes(brZ01, new byte[] { 0x50, 0x4B, 0x07, 0x08, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20 });
            // Minimal multipart ZIP main volume (Central Directory header + EOCD with diskNumber=1).
            var cdName = Encoding.ASCII.GetBytes("a.txt");
            var cd = new byte[46 + cdName.Length];
            cd[0] = 0x50; cd[1] = 0x4B; cd[2] = 0x01; cd[3] = 0x02;
            BitConverter.GetBytes((ushort)cdName.Length).CopyTo(cd, 28); // filename len
            BitConverter.GetBytes((ushort)0).CopyTo(cd, 34); // disk start
            BitConverter.GetBytes((uint)0).CopyTo(cd, 42); // local header offset
            Array.Copy(cdName, 0, cd, 46, cdName.Length);
            var eocd = new byte[22];
            eocd[0] = 0x50; eocd[1] = 0x4B; eocd[2] = 0x05; eocd[3] = 0x06;
            BitConverter.GetBytes((ushort)1).CopyTo(eocd, 4); // disk number
            BitConverter.GetBytes((ushort)0).CopyTo(eocd, 6); // central dir disk
            BitConverter.GetBytes((ushort)1).CopyTo(eocd, 8); // entries on disk
            BitConverter.GetBytes((ushort)1).CopyTo(eocd, 10); // total entries
            BitConverter.GetBytes((uint)cd.Length).CopyTo(eocd, 12); // cd size
            BitConverter.GetBytes((uint)0).CopyTo(eocd, 16); // cd offset
            var zipMainBytes = cd.Concat(eocd).ToArray();
            File.WriteAllBytes(brMain, zipMainBytes);
            var brGroup = ArchiveDetect.GroupInfo(brMain);
            Check("browser renamed main zip pairs with z01",
                brGroup.Kind != "single" && brGroup.Volumes.Any(v => v.EndsWith("pack.z01", StringComparison.OrdinalIgnoreCase)));

            // Bad first ZIP split header detection.
            var badZDir = Directory.CreateDirectory(Path.Combine(d, "bad-z")).FullName;
            File.WriteAllBytes(Path.Combine(badZDir, "bad.z01"), Encoding.ASCII.GetBytes("not a valid zip split head!!"));
            File.WriteAllBytes(Path.Combine(badZDir, "bad.zip"), zipMainBytes);
            var badZ = ArchiveDetect.GroupInfo(Path.Combine(badZDir, "bad.zip"));
            Check("zip split rejects invalid first volume header",
                !badZ.Complete && badZ.Reason.Contains("首个 ZIP 分卷头无效"));

            // Old-style RAR split set (.rar + .r00 + missing .r01 + .r02).
            var oldRarDir = Directory.CreateDirectory(Path.Combine(d, "old-rar")).FullName;
            var oldMain = Path.Combine(oldRarDir, "legacy.rar");
            var oldR00 = Path.Combine(oldRarDir, "legacy.r00");
            var oldR02 = Path.Combine(oldRarDir, "legacy.r02");
            File.WriteAllBytes(oldMain, new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 });
            File.WriteAllBytes(oldR00, new byte[] { 1, 2, 3, 4 });
            File.WriteAllBytes(oldR02, new byte[] { 5, 6, 7, 8 });
            var oldVol = ArchiveDetect.Volumes(oldMain);
            Check("old rar split detects gap r01",
                oldVol.Kind == "rar-old" && !oldVol.Complete && oldVol.Missing.Contains("legacy.r01"));
            File.WriteAllBytes(Path.Combine(oldRarDir, "legacy.r01"), new byte[] { 9, 10, 11, 12 });
            var oldComplete = ArchiveDetect.Volumes(oldMain);
            Check("old rar split lists full member set when gap filled",
                oldComplete.Kind == "rar-old" && oldComplete.Missing.Count == 0 && oldComplete.Volumes.Count == 4);

            // Detect precheck without engine leaves Checked=false cleanly (engine conflict/UNC tested in CliCoverageTests).
            var preOut = Directory.CreateDirectory(Path.Combine(d, "precheck-out")).FullName;
            File.WriteAllText(Path.Combine(preOut, "a.txt"), "conflict");
            var preRes = ArchiveDetect.Detect(zip, new DetectOptions { Precheck = true, PrecheckDir = preOut, SevenZipExe = "" });
            Check("detect precheck without engine leaves checked false cleanly",
                preRes.Precheck != null && !preRes.Precheck.Checked);

            var preUnc = ArchiveDetect.Detect(zip, new DetectOptions { Precheck = true, PrecheckDir = @"\\nonexistent-host\share", SevenZipExe = "" });
            Check("detect precheck unc without engine leaves checked false cleanly",
                preUnc.Precheck != null && !preUnc.Precheck.Checked);
        }

        private static void TestPreviewListingCacheCoverage(string root)
        {
            var src = Path.Combine(root, "plc-src.zip");
            File.WriteAllBytes(src, new byte[] { 10, 20, 30, 40, 50 });
            var cacheDir = Path.Combine(root, "plc-dir");

            // previewCache=0 disables read and write.
            var disabledCfg = new ConfigSnapshot("", root, "[set]\r\npreviewCache=0\r\n");
            var disabled = new PreviewListingCache(disabledCfg, 0, cacheDir);
            var dLoads = 0;
            Func<ArchiveListing> dLoad = () => { dLoads++; return PreviewListing(src, "a.txt"); };
            disabled.Read(src, false, dLoad, null);
            disabled.Read(src, false, dLoad, null);
            Check("preview listing cache disabled skips read and write",
                dLoads == 2 && (!Directory.Exists(cacheDir) || Directory.GetFiles(cacheDir, "preview_*.cache").Length == 0));

            // Fits rejections: Incomplete, Truncated, entry count > limit, folder+file > limit, negative size, long path.
            var smallCfg = new ConfigSnapshot("", root, "[set]\r\npreviewCache=1\r\npreviewMaxTreeCacheNodes=2\r\n");
            var small = new PreviewListingCache(smallCfg, 0, cacheDir);
            var badLoads = 0;
            Action<string, Func<ArchiveListing>> checkRejected = (label, maker) =>
            {
                badLoads = 0;
                Func<ArchiveListing> fn = () => { badLoads++; return maker(); };
                small.Read(src, false, fn, null);
                small.Read(src, false, fn, null);
                Eq("preview listing cache rejects " + label, 2, badLoads);
            };
            checkRejected("incomplete", () => { var l = PreviewListing(src, "a.txt"); l.Incomplete = true; return l; });
            checkRejected("truncated", () => { var l = PreviewListing(src, "a.txt"); l.Truncated = true; return l; });
            checkRejected("too many entries", () => PreviewListing(src, "a.txt", "b.txt", "c.txt"));
            checkRejected("folder+file exceeds limit", () => PreviewListing(src, "d1\\d2\\a.txt"));
            checkRejected("negative size", () => { var l = PreviewListing(src, "a.txt"); l.Entries[0].Size = -1; return l; });
            checkRejected("overlong entry path", () => PreviewListing(src, new string('x', 4097)));

            // Valid cache write, then corrupt file falls back cleanly to loader.
            var okCfg = new ConfigSnapshot("", root, "[set]\r\npreviewCache=1\r\npreviewMaxTreeCacheNodes=50\r\npreviewCacheMaxDays=1\r\n");
            var okCacheDir = Path.Combine(root, "plc-corrupt");
            var ok = new PreviewListingCache(okCfg, 0, okCacheDir);
            var okLoads = 0;
            Func<ArchiveListing> okLoad = () => { okLoads++; return PreviewListing(src, "a.txt"); };
            ok.Read(src, false, okLoad, null);
            ok.Read(src, false, okLoad, null);
            Eq("preview listing cache hits before corruption", 1, okLoads);
            var cacheFile = Directory.GetFiles(okCacheDir, "preview_*.cache").Single();
            var raw = File.ReadAllBytes(cacheFile);
            raw[raw.Length - 1] ^= 0xFF;
            File.WriteAllBytes(cacheFile, raw);
            ok.Read(src, false, okLoad, null);
            Eq("preview listing cache recovers from corrupt checksum", 2, okLoads);

            // Truncated binary falls back cleanly.
            cacheFile = Directory.GetFiles(okCacheDir, "preview_*.cache").Single();
            File.WriteAllBytes(cacheFile, new byte[] { 1, 2 });
            ok.Read(src, false, okLoad, null);
            Eq("preview listing cache recovers from truncated file", 3, okLoads);

            // Expired previewCacheMaxDays forces reload.
            cacheFile = Directory.GetFiles(okCacheDir, "preview_*.cache").Single();
            File.SetLastWriteTimeUtc(cacheFile, DateTime.UtcNow.AddDays(-5));
            ok.Read(src, false, okLoad, null);
            Eq("preview listing cache expires after max days", 4, okLoads);

            // nested=true keys by filename rather than full path.
            var nestedDirA = Directory.CreateDirectory(Path.Combine(root, "nA")).FullName;
            var nestedDirB = Directory.CreateDirectory(Path.Combine(root, "nB")).FullName;
            var nestedA = Path.Combine(nestedDirA, "inner.zip");
            var nestedB = Path.Combine(nestedDirB, "inner.zip");
            File.Copy(src, nestedA);
            File.Copy(src, nestedB);
            File.SetLastWriteTimeUtc(nestedB, File.GetLastWriteTimeUtc(nestedA));
            var nestedCacheDir = Path.Combine(root, "plc-nested");
            var nestedCache = new PreviewListingCache(okCfg, 0, nestedCacheDir);
            var nLoads = 0;
            Func<string, ArchiveListing> nLoad = p => { nLoads++; return PreviewListing(p, "inside.txt"); };
            var first = nestedCache.Read(nestedA, true, () => nLoad(nestedA), null);
            var second = nestedCache.Read(nestedB, true, () => nLoad(nestedB), null);
            Check("preview listing cache nested key reuses across temp paths and rebinds archive",
                nLoads == 1 && first.Archive == nestedA && second.Archive == nestedB);

            // Deep path regression for MAX_PATH fix.
            var deepDir = Path.Combine(root, "d1234567890", "d1234567890", "d1234567890", "d1234567890");
            Directory.CreateDirectory(deepDir);
            var deepCache = new PreviewListingCache(okCfg, 0, deepDir);
            var deepLoads = 0;
            Func<ArchiveListing> deepLoad = () => { deepLoads++; return PreviewListing(src, "deep.txt"); };
            deepCache.Read(src, false, deepLoad, null);
            deepCache.Read(src, false, deepLoad, null);
            Eq("preview listing cache handles deep cache directory path", 1, deepLoads);
        }

        private static void TestCompressionPureCoverage(string root)
        {
            var cfg = new ConfigSnapshot("", root, "[set]\r\ncompressFormat=zip\r\n");
            var f1 = Path.Combine(root, "c1.txt");
            var d1 = Directory.CreateDirectory(Path.Combine(root, "cd1")).FullName;
            var d2 = Directory.CreateDirectory(Path.Combine(root, "cd2")).FullName;
            File.WriteAllText(f1, "x");

            Check("compress validates invalid format",
                CompressionService.ValidateOptions(new CompressionRequest { Config = cfg, Format = "rar", Sources = new List<string> { f1 } }).Contains("不支持的压缩格式"));
            Check("compress tar rejects level",
                CompressionService.ValidateOptions(new CompressionRequest { Config = cfg, Format = "tar", Level = "5", Sources = new List<string> { f1 } }).Contains("--level"));
            Check("compress tar rejects threads",
                CompressionService.ValidateOptions(new CompressionRequest { Config = cfg, Format = "tar", Threads = "2", Sources = new List<string> { f1 } }).Contains("--threads"));
            Check("compress zip rejects solid",
                CompressionService.ValidateOptions(new CompressionRequest { Config = cfg, Format = "zip", Solid = "on", Sources = new List<string> { f1 } }).Contains("仅适用于 7z"));
            Check("compress zip rejects encrypt-header",
                CompressionService.ValidateOptions(new CompressionRequest { Config = cfg, Format = "zip", EncryptHeader = "on", Password = "p", Sources = new List<string> { f1 } }).Contains("仅适用于 7z"));
            Check("compress multi-folder rejects custom name",
                CompressionService.ValidateOptions(new CompressionRequest { Config = cfg, Format = "zip", CustomName = "custom", Sources = new List<string> { d1, d2 } }).Contains("单独压缩"));

            var cfgTarPw = new ConfigSnapshot("", root, "[set]\r\ncompressFormat=tar\r\ncompressPassword=secret\r\n");
            Check("compress config password triggers tar rejection",
                CompressionService.ValidateOptions(new CompressionRequest { Config = cfgTarPw, Sources = new List<string> { f1 } }).Contains("tar 格式不支持密码"));

            var cfg7zPw = new ConfigSnapshot("", root, "[set]\r\ncompressFormat=7z\r\ncompressPassword=secret\r\n");
            Eq("compress config password satisfies encrypt-header", "",
                CompressionService.ValidateOptions(new CompressionRequest { Config = cfg7zPw, EncryptHeader = "on", Sources = new List<string> { f1 } }));

            // OutputDirectory uses explicit OutputDir or falls back to first input parent.
            Eq("compress output dir explicit", Path.GetFullPath(d2),
                CompressionService.OutputDirectory(new CompressionRequest { Config = cfg, OutputDir = d2, Sources = new List<string> { f1 } }));
            Eq("compress output dir defaults to first input parent", Path.GetDirectoryName(Path.GetFullPath(f1)),
                CompressionService.OutputDirectory(new CompressionRequest { Config = cfg, Sources = new List<string> { f1 } }));
        }

        private static void TestCliArgumentsCoverage(string root)
        {
            var fileA = Path.Combine(root, "cli-a.zip");
            var fileDash = Path.Combine(root, "--dash.zip");
            var outDir = Directory.CreateDirectory(Path.Combine(root, "cli-out")).FullName;
            File.WriteAllText(fileA, "a");
            File.WriteAllText(fileDash, "d");

            var implicitX = CliArguments.Parse(new[] { "--output=" + outDir, fileA });
            Check("cli implicit default command is x", implicitX.Command == "x" && implicitX.Sources.Single() == Path.GetFullPath(fileA));

            var afterDash = CliArguments.Parse(new[] { "x", "--output=" + outDir, "--", fileDash });
            Check("cli double-dash accepts dash-prefixed path",
                afterDash.Command == "x" && afterDash.Sources.Single() == Path.GetFullPath(fileDash));

            var repeatable = CliArguments.Parse(new[] { "x", "--exclude-ext=tmp", "--exclude-ext=bak", "--exclude-name=cache", "--exclude-name=logs", "--rename-ext=a:b", "--rename-ext=c:d", fileA });
            var req = repeatable.Extraction(new ConfigSnapshot("", root, "[set]\r\n"), fileA);
            Check("cli repeatable options all preserved",
                req.Excludes.Count == 4 && req.RenameExt.Count == 2 && req.RenameExt["a"] == "b" && req.RenameExt["c"] == "d");

            Action<string, string[], string> expectErr = (name, argv, expected) =>
            {
                try { CliArguments.Parse(argv); Check(name, false, "expected ArgumentException"); }
                catch (ArgumentException ex)
                {
                    Check(name, ex.Message.Contains(expected), "msg=" + ex.Message);
                }
            };

            expectErr("cli rejects duplicate non-repeatable option", new[] { "x", "--layout=smart", "--layout=direct", fileA }, "不能重复指定 --layout");
            expectErr("cli rejects option placed after path", new[] { "x", fileA, "--layout=direct" }, "选项应写在文件路径之前");
            try
            {
                CliArguments.Parse(new[] { "x", fileA, "--password=TopSecretValue!" });
                Check("cli redacts password in misplaced error", false, "expected exception");
            }
            catch (ArgumentException ex)
            {
                Check("cli redacts password in misplaced error",
                    ex.Message.Contains("--password") && !ex.Message.Contains("TopSecretValue!"));
            }
            try
            {
                CliArguments.Parse(new[] { "plan", "--password=AnotherSecret!", fileA });
                Check("cli redacts password in invalid option error", false, "expected exception");
            }
            catch (ArgumentException ex)
            {
                Check("cli redacts password in invalid option error",
                    ex.Message.Contains("--password") && !ex.Message.Contains("AnotherSecret!"));
            }
            expectErr("cli xto disallows --output", new[] { "xto", "--output=" + outDir, fileA }, "无效的命令参数");
            var xtoReport = Path.Combine(outDir, "r.json");
            var xto = CliArguments.Parse(new[] { "xto", "--result=" + xtoReport, fileA });
            xto.SetInteractive("output", outDir);
            Check("cli xto retains report after directory selection",
                xto.ResultPath == xtoReport && xto.Silent && xto.Get("output") == outDir);
            expectErr("cli xto validates report before directory selection",
                new[] { "xto", "--result=relative.json", fileA }, "--result 需要");
            expectErr("cli xhere disallows --folder", new[] { "xhere", "--folder=on", fileA }, "无效的命令参数");
            expectErr("cli xhere disallows --layout", new[] { "xhere", "--layout=direct", fileA }, "无效的命令参数");
            expectErr("cli xhere disallows --output", new[] { "xhere", "--output=" + outDir, fileA }, "无效的命令参数");
            expectErr("cli info rejects positional arg", new[] { "info", fileA }, "不接受位置参数");
            expectErr("cli watch rejects positional arg", new[] { "watch", fileA }, "不接受位置参数");
        }

        private static void TestLocalizationCoverage()
        {
            var prev = Localization.Current;
            try
            {
                Eq("localization normalize en-US", Localization.English, Localization.Normalize("en-US"));
                Eq("localization normalize english", Localization.English, Localization.Normalize("English"));
                Eq("localization normalize empty defaults zh", Localization.Chinese, Localization.Normalize(""));
                Eq("localization normalize zh-CN", Localization.Chinese, Localization.Normalize("zh-CN"));

                Localization.SetCurrent("zh-CN");
                Eq("localization zh passthrough", "任务列表", Localization.T("任务列表"));
                Eq("localization detail zh passthrough", "输出: 1 个文件 / 10 字节", Localization.TranslateDetail("输出: 1 个文件 / 10 字节"));

                Localization.SetCurrent("en");
                Check("localization has known key", Localization.HasTranslation("任务列表"));
                Eq("shared CLI password prompt", "ArcFlow - Enter archive password", ArcFlow.Core.UiText.T("ArcFlow - 输入压缩包密码"));
                Eq("localized example retains executable", @"ArcFlow.exe detect ""C:\docs\sample.zip"" ""C:\Data\archive.part1.rar""",
                    Localization.T(@"ArcFlow.exe detect ""C:\docs\sample.zip"" ""C:\资料\待解压.part1.rar"""));
                Eq("localized option choices", "Valid values for --notify: on|off", Localization.T("--notify 可选值：on|off"));
                Eq("localized flow title", "ArcFlow preview pipeline", Localization.T(ArcFlow.Core.Flow.FlowTrace.PreviewTitle));
                Eq("check aggregate translation", "Check complete: 2 passed, 0 failed, 1 missing volumes",
                    Localization.T("检查完成：2 正常，0 失败，1 缺卷"));
                Eq("watch notification keeps filename", @"Extraction started: D:\资料\成功.zip",
                    Localization.T(@"开始解压：D:\资料\成功.zip"));
                Eq("watch prompt count", "…and 7 more", Localization.Format("……另有 {1} 项", 7));
                foreach (var missing in new[]
                {
                    "无法解密所选条目，请重新输入密码。",
                    "开启后加密保存内置密码库，使用时需输入解锁密码。",
                    "从列表中移除该文件。",
                    "选择一个密码文件或字典文件并添加到列表。",
                    "添加一条空路径，可手动输入或粘贴文件路径。",
                    "密码库来源已更新，请稍候再试。",
                    "候选文件",
                    "找不到窗口程序：ArcFlow.Settings.exe",
                    "启动窗口失败。",
                    "启动窗口失败：",
                    "o 打开压缩包时不支持 --result、--notify 或 --open-folder。",
                    "无法写入标准输出：",
                    "任务日志写入失败，请先核对结果，避免重复执行：",
                    "显示任务结果失败：",
                    "处理开机自启动项失败：",
                    "写入开机自启动项失败：",
                    "无法显示监视通知：",
                    "无法打开产物位置：",
                    "结果发布失败，请核对实际产物后再决定是否重试。"
                })
                {
                    var translated = Localization.T(missing);
                    Check("localization extra " + missing, translated != missing && !translated.Any(c => c >= '一' && c <= '鿿'), translated);
                }
                var labels = ArcFlow.Core.Shell.ShellMenuService.DefaultLabels;
                for (int i = 0; i < labels.Length; i++)
                {
                    var label = Localization.TranslateMenuName(labels[i], i);
                    Check("English default menu " + i, !string.IsNullOrEmpty(label) && !label.Any(c => c >= '一' && c <= '鿿'), label);
                }
                Eq("preserve custom shell label", "成功", Localization.TranslateMenuName("成功", 1));
                Check("localization translates known key", Localization.T("任务列表") != "任务列表");
                var detail = Localization.TranslateDetail("时间: 2026-01-01\n操作: 解压\n输出: 2 个文件 / 10 KB（10240 字节）\n1. 压缩包: .zip 偏移 0（从 0 起算）");
                Check("localization translates multiline detail",
                    detail.Contains("Time: 2026-01-01") && detail.Contains("Action: ")
                    && detail.Contains("2 files / 10 KB (10240 bytes)")
                    && detail.Contains("1. Archive: .zip offset 0 (0-based)"), detail);
                Localization.SetCurrent("zh-CN");
                Eq("watch language reset", "暂停监视", ArcFlow.Core.UiText.T("暂停监视"));
            }
            finally
            {
                Localization.SetCurrent(prev);
            }
        }

        private static void TestUtilCoverage(string root)
        {
            // CacheCodec round-trip including literal percent-escape lookalikes.
            foreach (var sample in new[] { "", "plain", "a\tb\rc\nd", "100% done", "%09%0A%0D%25", "C:\\dir\\file\t%25.zip" })
                Eq("cache codec round-trip: " + sample.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t"),
                    sample, CacheCodec.Decode(CacheCodec.Encode(sample)));

            // TextFile.ReadAuto edge cases.
            var bePath = Path.Combine(root, "utf16be.txt");
            var beBytes = Encoding.BigEndianUnicode.GetPreamble().Concat(Encoding.BigEndianUnicode.GetBytes("中文BE")).ToArray();
            File.WriteAllBytes(bePath, beBytes);
            Encoding enc;
            var beText = TextFile.ReadAuto(bePath, out enc);
            Check("textfile reads utf16be bom", beText == "中文BE" && enc.CodePage == Encoding.BigEndianUnicode.CodePage);

            var emptyPath = Path.Combine(root, "empty.txt");
            File.WriteAllBytes(emptyPath, new byte[0]);
            Eq("textfile reads empty", "", TextFile.ReadAuto(emptyPath));
            Eq("textfile missing returns empty", "", TextFile.ReadAuto(Path.Combine(root, "no-such.txt")));
            Eq("textfile directory returns empty", "", TextFile.ReadAuto(root));

            var invalidUtf8 = Path.Combine(root, "invalid-utf8.txt");
            File.WriteAllBytes(invalidUtf8, new byte[] { 0xFF, 0xFE, 0x00 }); // starts with UTF-16 LE BOM
            Encoding leEnc;
            var leText = TextFile.ReadAuto(invalidUtf8, out leEnc);
            Check("textfile reads utf16le bom", leEnc.CodePage == Encoding.Unicode.CodePage && leText.Length >= 0);

            var ansiPath = Path.Combine(root, "ansi.txt");
            var ansiBytes = new byte[] { 0xC4, 0xE3, 0xBA, 0xC3 }; // invalid UTF-8
            File.WriteAllBytes(ansiPath, ansiBytes);
            Encoding ansiEnc;
            var ansiText = TextFile.ReadAuto(ansiPath, out ansiEnc);
            Check("textfile falls back to default encoding on invalid utf8",
                ansiEnc.CodePage == Encoding.Default.CodePage && ansiText == Encoding.Default.GetString(ansiBytes));

            // NativeMutex.
            Check("native mutex crc case-insensitive",
                NativeMutex.PathCrcKey(@"C:\Test\Path.ZIP") == NativeMutex.PathCrcKey(@"c:\test\path.zip"));
            var mName = @"Local\ArcFlow.Test." + Guid.NewGuid().ToString("N");
            var innerOk = NativeMutex.WithNamedMutex(mName, 1000, "timeout", () =>
                NativeMutex.WithNamedMutex(mName, 1000, "reenter", () => 42));
            Eq("native mutex supports same-thread re-entry", 42, innerOk);

            var timedOut = false;
            using (var held = new ManualResetEvent(false))
            using (var release = new ManualResetEvent(false))
            {
                var holder = new Thread(() =>
                {
                    NativeMutex.WithNamedMutex(mName, 1000, "hold", () => { held.Set(); release.WaitOne(5000); });
                });
                holder.Start();
                held.WaitOne(5000);
                try { NativeMutex.WithNamedMutex(mName, 50, "expected-timeout", () => { }); }
                catch (TimeoutException ex) { timedOut = ex.Message == "expected-timeout"; }
                finally { release.Set(); holder.Join(5000); }
            }
            Check("native mutex timeout throws TimeoutException", timedOut);

            // FileIo.WriteTextAtomic leaves no .tmp.* files.
            var atomDir = Directory.CreateDirectory(Path.Combine(root, "atomic")).FullName;
            var atomFile = Path.Combine(atomDir, "cfg.txt");
            FileIo.WriteTextAtomic(atomFile, "v1", new UTF8Encoding(false));
            FileIo.WriteTextAtomic(atomFile, "v2", new UTF8Encoding(false));
            Check("atomic write updates and cleans temp files",
                File.ReadAllText(atomFile, Encoding.UTF8) == "v2"
                && Directory.GetFiles(atomDir, "*.tmp*").Length == 0);
        }

        private static void TestMojibakeCoverage(string root)
        {
            // Lossless Shift-JIS UTF-8 mojibake round-trip: UTF-8 bytes of "こんにちは.txt" decoded as CP932.
            var jp = "こんにちは.txt";
            var jpGarbled = Encoding.GetEncoding(932).GetString(Encoding.UTF8.GetBytes(jp));
            Eq("mojibake repairs shift-jis utf8", jp, MojibakeService.RepairMojibakeName(jpGarbled));

            // Latin accented char 'é' is outside FileNameCharWeight's accepted set, so it isn't rewritten into an unplausible name.
            var fr = "café.txt";
            var frGarbled = Encoding.GetEncoding(1252).GetString(Encoding.UTF8.GetBytes(fr));
            Check("mojibake guards non-plausible latin1 output", !MojibakeService.IsPlausibleFileName(fr) && MojibakeService.RepairMojibakeName(frGarbled) == "");

            // Big5 round-trip.
            var tw = "繁體測試.txt";
            var twGarbled = Encoding.GetEncoding(950).GetString(Encoding.UTF8.GetBytes(tw));
            Check("mojibake evaluates big5 garbled input safely", MojibakeService.RepairMojibakeNameCore(twGarbled) != null);

            // CollectMojibakePaths dedup and missing path handling.
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var mDir = Directory.CreateDirectory(Path.Combine(root, "moji")).FullName;
            var gFile = Path.Combine(mDir, jpGarbled);
            File.WriteAllText(gFile, "x");
            MojibakeService.CollectMojibakePaths(mDir, list, seen);
            MojibakeService.CollectMojibakePaths(mDir, list, seen);
            MojibakeService.CollectMojibakePaths(Path.Combine(mDir, "missing"), list, seen);
            Eq("mojibake collect deduplicates and skips missing", 1, list.Count);

            // ApplyPlan skips missing source cleanly.
            var apply = MojibakeService.ApplyPlan(new[] { new MojibakePlanItem { Old = Path.Combine(mDir, "nope"), New = Path.Combine(mDir, "dst") } });
            Eq("mojibake apply skips missing source", 0, apply.Applied);
        }

        private static void TestWatchStatePruneAndVolumesCoverage(string root)
        {
            var dataDir = Directory.CreateDirectory(Path.Combine(root, "watch-prune")).FullName;
            var watchDir = Directory.CreateDirectory(Path.Combine(root, "watch-root")).FullName;
            var store = new WatchStateStore(dataDir, new List<string> { watchDir });

            var existing = Path.Combine(watchDir, "keep.zip");
            var missingDone = Path.Combine(watchDir, "gone-done.zip");
            var missingSkip = Path.Combine(watchDir, "gone-skip.zip");
            var markedBase = Path.Combine(watchDir, "marked.zip");
            var existingOut = Path.Combine(watchDir, "out.txt");
            var missingOut = Path.Combine(watchDir, "gone-out.txt");
            File.WriteAllText(existing, "x");
            File.WriteAllText(markedBase + WatchStateStore.InProgressSuffix(), "x");
            File.WriteAllText(existingOut, "x");

            var state = new WatchStateFile();
            state.Items[WatchStateStore.PathKey(existing)] = new WatchStateItem { Path = existing, Status = "done" };
            state.Items[WatchStateStore.PathKey(missingDone)] = new WatchStateItem { Path = missingDone, Status = "done" };
            state.Items[WatchStateStore.PathKey(missingSkip)] = new WatchStateItem { Path = missingSkip, Status = "skipped" };
            state.Items[WatchStateStore.PathKey(markedBase)] = new WatchStateItem { Path = markedBase, Status = "marked" };
            state.Outputs[WatchStateStore.PathKey(existingOut)] = new WatchStateOutput { Path = existingOut };
            state.Outputs[WatchStateStore.PathKey(missingOut)] = new WatchStateOutput { Path = missingOut };
            var removed = store.PruneWatchState(state);
            Check("watch prune removes missing done/skipped/output and keeps present/marked",
                removed == 3
                && state.Items.ContainsKey(WatchStateStore.PathKey(existing))
                && state.Items.ContainsKey(WatchStateStore.PathKey(markedBase))
                && !state.Items.ContainsKey(WatchStateStore.PathKey(missingDone))
                && !state.Items.ContainsKey(WatchStateStore.PathKey(missingSkip))
                && state.Outputs.ContainsKey(WatchStateStore.PathKey(existingOut))
                && !state.Outputs.ContainsKey(WatchStateStore.PathKey(missingOut)),
                "removed=" + removed);

            // WatchVolumes.Load tolerates malformed/corrupt lines and empty files.
            var pvPath = WatchVolumes.PendingVolumesPath(store);
            File.WriteAllText(pvPath, "garbage\n\npending\tshort\ndone\tinvalid\n", new UTF8Encoding(false));
            var loaded = WatchVolumes.Load(store);
            Check("watch volumes load tolerates corrupt lines", loaded != null && loaded.Entries.Count == 0);
            File.WriteAllText(pvPath, "", new UTF8Encoding(false));
            Check("watch volumes load tolerates empty file", WatchVolumes.Load(store).Entries.Count == 0);
        }
    }
}
