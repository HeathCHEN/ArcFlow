using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using ArcFlow.Core.Config;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Extraction;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        // No process start, shell recycle bin, production mutex or installed tools.
        private sealed class ExtractionFixture
        {
            internal readonly string Root = Path.GetDirectoryName(TempPath("fixture"));
            internal readonly string Lock = @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N");
            internal readonly List<string> Recycled = new List<string>();
            internal readonly List<string> Calls = new List<string>();
            internal readonly ExtractionRequest Request;
            internal Action<string> Write;
            internal Action<string> EngineBegin;
            internal int Attempts;
            internal bool CancelExtract;
            internal int Code;
            internal string Listing = "";
            internal string ExtractOutput = "";

            internal ExtractionFixture(string ini = "")
            {
                var source = Path.Combine(Root, "外层 包.zip");
                File.WriteAllText(source, "synthetic");
                var tool = Path.Combine(Root, "engine.stub");
                File.WriteAllText(tool, "");
                Request = new ExtractionRequest
                {
                    Config = new ConfigSnapshot(Path.Combine(Root, "fixture.ini"), Root,
                        "[set]\r\nwinrarDir=" + tool + "\r\nbsdtarExe=" + tool + "\r\n" + ini),
                    SourcePath = source, OutputDir = Directory.CreateDirectory(Path.Combine(Root, "out")).FullName,
                    SevenZipExe = tool, DelSource = true, FallbackMode = "none", EmbeddedAuto = false,
                    CopyToDir = Path.Combine(Root, "copy"), MojibakeFix = false
                };
                Write = dir => File.WriteAllText(Path.Combine(dir, "a.txt"), "new");
            }

            internal SevenZipRunResult Engine(string exe, string args, Func<bool> cancel)
            {
                Calls.Add(args);
                if (EngineBegin != null) EngineBegin(args);
                var result = new SevenZipRunResult { Started = true, ExitCode = 0 };
                if (!args.StartsWith("x ", StringComparison.Ordinal)) { result.Output = Listing; return result; }
                Attempts++;
                result.Cancelled = CancelExtract;
                result.ExitCode = CancelExtract ? -1 : Code;
                if (!string.IsNullOrEmpty(ExtractOutput)) result.Output = ExtractOutput;
                var match = Regex.Match(args, "-o\"([^\"]+)\"");
                if (!match.Success) throw new InvalidOperationException("缺少暂存路径");
                Write(match.Groups[1].Value);
                return result;
            }

            internal ExtractionResult Execute()
            {
                return ExtractionService.ExtractBatch(new[] { Request }, true, Recycled.Add, Engine, Lock).Single();
            }
        }

        private static void TestExtractionRepairs()
        {
            var repeat = new ExtractionFixture { Listing = "----------\r\nPath = folder\\a.txt\r\nSize = 3\r\n" };
            var original = Path.Combine(repeat.Request.OutputDir, "a.txt");
            File.WriteAllText(original, "original");
            var conflicts = 0;
            repeat.Request.ConfirmExisting = (path, count) => { conflicts = count; return false; };
            Check("repeat cancelled before x preserves source and output", repeat.Execute().Cancelled && conflicts == 1
                && repeat.Attempts == 0 && repeat.Recycled.Count == 0 && File.ReadAllText(original) == "original");
            repeat.Request.ConfirmExisting = (path, count) => count == 1;
            Check("repeat confirmed uses numbered output", repeat.Execute().Success && File.ReadAllText(original) == "original"
                && File.ReadAllText(Path.Combine(repeat.Request.OutputDir, "a_1.txt")) == "new");
            repeat.Request.Layout = "archive-name";
            repeat.Request.ConfirmExisting = (path, count) => false;
            Check("folder layout does not prompt for unrelated file", repeat.Execute().Success);
            Check("folder layout detects existing directory before x", repeat.Execute().Cancelled && repeat.Attempts == 2);
            repeat.Request.WatchMode = true;
            Check("watch ignores existing output prompt", repeat.Execute().Success && repeat.Attempts == 3);
            var silentRepeat = new ExtractionFixture { Listing = "----------\r\nPath = folder\\a.txt\r\nSize = 3\r\n" };
            var silentOriginal = Path.Combine(silentRepeat.Request.OutputDir, "a.txt");
            File.WriteAllText(silentOriginal, "keep");
            silentRepeat.Request.ConfirmExisting = null;
            Check("headless repeat auto-numbers without prompt", silentRepeat.Execute().Success
                && File.ReadAllText(silentOriginal) == "keep"
                && File.ReadAllText(Path.Combine(silentRepeat.Request.OutputDir, "a_1.txt")) == "new");

            var good = new ExtractionFixture();
            var result = good.Execute();
            Check("X recycle is an explicit recording action", result.Success && good.Recycled.SequenceEqual(new[] { good.Request.SourcePath })
                && File.Exists(good.Request.SourcePath) && !Directory.Exists(result.TempRoot));
            result = ExtractionService.ExtractBatch(new[] { good.Request }, true,
                p => { throw new IOException("fixture recycle failure"); }, good.Engine, good.Lock).Single();
            Check("X recycle failure visible", !result.Success && result.Errors.Any(e => e.Message.Contains("fixture recycle failure"))
                && File.Exists(good.Request.SourcePath) && result.Outputs.Single().EndsWith("a_1.txt"));

            var batch = new ExtractionFixture();
            var left = new ExtractionFixture();
            var right = new ExtractionFixture();
            using (var overlap = new CountdownEvent(2))
            {
                left.Write = right.Write = dir =>
                {
                    overlap.Signal();
                    if (!overlap.Wait(5000)) throw new TimeoutException("parallel executions did not overlap");
                    File.WriteAllText(Path.Combine(dir, "output.txt"), "both");
                };
                var simultaneous = ExtractionService.ExtractBatch(new[] { left.Request, right.Request },
                    false, left.Recycled.Add, (exe, args, cancel) =>
                        (exe == left.Request.SevenZipExe ? left : right).Engine(exe, args, cancel), left.Lock, 2);
                Check("parallel groups actually overlap under one lock", simultaneous.Count == 2
                    && simultaneous.All(item => item.Success) && left.Recycled.Count == 0);
            }
            var split = new ExtractionFixture();
            var members = Enumerable.Range(1, 8).Select(i => Path.Combine(FixtureDir, "fixtures", "split", "part.part" + i + ".rar")).ToList();
            split.Request.SourcePath = members[1];
            var duplicate = split.Request.Snapshot();
            duplicate.SourcePath = members[0];
            var held = ExtractionService.ExtractBatch(new[] { split.Request, duplicate }, true, split.Recycled.Add, split.Engine, split.Lock);
            Check("X partial selection never widens recycle scope", held.Count == 1 && split.Attempts == 1
                && held.Single().Skips.Any(s => s.Message.Contains("全部分卷")) && split.Recycled.Count == 0 && members.All(File.Exists));
            split.Request.SelectedSources.AddRange(members);
            var selected = split.Request.Snapshot();
            split.Request.SelectedSources.Clear();
            var allParts = ExtractionService.ExtractBatch(new[] { selected }, true, split.Recycled.Add, split.Engine, split.Lock);
            Check("X all selected members authorize one recorded recycle per part", allParts.Single().Success
                && split.Recycled.Count == members.Count && members.All(split.Recycled.Contains) && members.All(File.Exists));
            var missing = batch.Request.Snapshot();
            missing.SourcePath = Path.Combine(batch.Root, "missing.zip");
            var groups = ExtractionService.ExtractBatch(new[] { batch.Request, batch.Request, missing }, true,
                batch.Recycled.Add, batch.Engine, batch.Lock);
            Check("X batch dedup and all-success gate", groups.Count == 2 && groups[0].Success && !groups[1].Success
                && batch.Attempts == 1 && batch.Recycled.Count == 0 && File.Exists(batch.Request.SourcePath));
            ExtractionService.ExtractBatch(new[] { batch.Request }, false, batch.Recycled.Add, batch.Engine, batch.Lock);
            Eq("X upstream skips block recycle", 0, batch.Recycled.Count);
            batch.Request.CanRecycle = () => false;
            result = batch.Execute();
            Check("X revoked policy keeps originals", result.Skips.Count == 1 && batch.Recycled.Count == 0);
            var changed = new ExtractionFixture();
            changed.Write = dir =>
            {
                File.WriteAllText(Path.Combine(dir, "new.txt"), "ok");
                File.AppendAllText(changed.Request.SourcePath, "changed");
            };
            Check("X source changed during engine", !changed.Execute().Success && changed.Recycled.Count == 0);

            var cancelled = new ExtractionFixture();
            cancelled.Request.FallbackMode = "both";
            cancelled.Request.CopyTo = true;
            cancelled.CancelExtract = true;
            result = cancelled.Execute();
            Check("X terminal engine cancellation", result.Cancelled && result.Status == "cancelled" && result.ExitCode == 1
                && cancelled.Calls.Count == 2 && !Directory.Exists(cancelled.Request.CopyToDir)
                && cancelled.Recycled.Count == 0 && result.Outputs.Count == 0 && !Directory.Exists(result.TempRoot));
            cancelled.Request.Cancel = () => true;
            result = cancelled.Execute();
            Check("X cancelled before lock", result.Cancelled && cancelled.Calls.Count == 2);

            var progressFixture = new ExtractionFixture();
            var trace = new List<string>();
            progressFixture.Request.Progress = p => trace.Add("event:" + p.EventName + ":" + p.StepId);
            progressFixture.EngineBegin = args => trace.Add("engine:" + args.Split(' ')[0]);
            var progressResult = progressFixture.Execute();
            var xIndex = trace.IndexOf("engine:x");
            var startIndex = trace.IndexOf("event:extract-start:");
            Check("X extract-start only immediately before real x invocation",
                progressResult.Success && trace.Contains("engine:l") && xIndex > 0 && startIndex == xIndex - 1
                && trace.Count(t => t == "event:extract-start:") == 1,
                string.Join("|", trace.ToArray()));
            var missingEngine = new ExtractionFixture();
            var missingEvents = new List<string>();
            missingEngine.Request.Progress = p => missingEvents.Add(p.EventName);
            missingEngine.Request.SevenZipExe = Path.Combine(missingEngine.Root, "missing-7z.exe");
            var missingResult = missingEngine.Execute();
            Check("X no extract-start when engine is missing",
                !missingResult.Success && !missingEvents.Contains("extract-start"));
            var probeCancel = new ExtractionFixture();
            var probeEvents = new List<string>();
            var cancelProbe = false;
            probeCancel.Request.Progress = p => probeEvents.Add(p.EventName);
            probeCancel.Request.Cancel = () => cancelProbe;
            probeCancel.EngineBegin = args => { if (args.StartsWith("l ", StringComparison.Ordinal)) cancelProbe = true; };
            var probeCancelResult = probeCancel.Execute();
            Check("X no extract-start when cancelled during probe",
                probeCancelResult.Cancelled && !probeEvents.Contains("extract-start") &&
                probeCancel.Calls.All(a => !a.StartsWith("x ", StringComparison.Ordinal)));
            Eq("X non-retryable CLI error", AttemptKind.Failed, SevenZipRunner.Classify(new SevenZipRunResult { Started = true, ExitCode = 7 }));
            Eq("X unavailable engine", AttemptKind.Failed, SevenZipRunner.Classify(new SevenZipRunResult()));
            Eq("X interrupt exit code", AttemptKind.Cancelled, SevenZipRunner.Classify(new SevenZipRunResult { Started = true, ExitCode = 255 }));

            var lockTest = new ExtractionFixture();
            lockTest.Request.NonBlocking = true;
            ExtractionResult busy = null;
            using (var gate = new ExtractionLock(lockTest.Lock))
            {
                gate.Enter(false, null);
                var watcher = new Thread(() => { busy = lockTest.Execute(); });
                watcher.IsBackground = true;
                watcher.Start();
                Check("X watcher never waits on manual extraction", watcher.Join(5000) && busy != null && busy.Busy
                    && !busy.Success && busy.Status == "skipped" && lockTest.Attempts == 0);
            }
            Check("X mutex released", lockTest.Execute().Success);

            var inner = new ExtractionFixture("[deleteExp]\r\n1=^drop\r\n");
            inner.Request.Nesting = true;
            inner.Write = dir => File.WriteAllText(Path.Combine(dir, inner.Attempts == 1 ? "inner.zip" : "drop.txt"), "test");
            result = inner.Execute();
            var child = Path.Combine(inner.Request.OutputDir, "inner.zip");
            Check("X nested layout emptied keeps source and recycles only deleteExp item", inner.Attempts == 2 && !result.Success && result.EngineExitCode == 0
                && result.ExitCode == 1 && inner.Recycled.Count == 1 && inner.Recycled[0].EndsWith("drop.txt")
                && !inner.Recycled.Contains(inner.Request.SourcePath) && File.Exists(child)
                && result.LocalOutputs.Contains(child));
            var nested = new ExtractionFixture();
            nested.Request.Nesting = true;
            nested.Request.CopyTo = true;
            nested.Write = dir => File.WriteAllText(Path.Combine(dir, nested.Attempts == 1 ? "inner.zip" : "deep.txt"), "test");
            result = nested.Execute();
            Check("X child commits before root, only final artifact copied", result.Success && nested.Recycled.Count == 2
                && nested.Recycled[0].EndsWith("inner.zip") && nested.Recycled[1] == nested.Request.SourcePath
                && File.Exists(nested.Recycled[0]) && result.Copies.Single().Path.EndsWith("deep.txt"));

            var incomplete = new ExtractionFixture();
            incomplete.Request.NestingMuilt = true;
            incomplete.Write = dir =>
            {
                File.WriteAllText(Path.Combine(dir, "parts.7z.001"), "first");
                File.WriteAllText(Path.Combine(dir, "parts.7z.003"), "third");
            };
            result = incomplete.Execute();
            Check("X incomplete nested group blocked before engine", !result.Success && incomplete.Attempts == 1
                && result.Errors.Count == 1 && result.LocalOutputs.Count == 2 && incomplete.Recycled.Count == 0);

            var rules = new ExtractionFixture("[excludeExt]\r\n1=tmp\r\n[excludeName]\r\n1=忽略\r\n");
            rules.Request.Excludes.Add("-x!*hit me*");
            rules.Request.CodePage = "936";
            rules.Request.AsExt = "7z";
            rules.Write = dir =>
            {
                File.WriteAllText(Path.Combine(dir, "a.tmp"), "ini");
                File.WriteAllText(Path.Combine(dir, "忽略.txt"), "ini");
                File.WriteAllText(Path.Combine(dir, "hit me.txt"), "cli");
                File.WriteAllText(Path.Combine(dir, "keep.txt"), "ok");
            };
            result = rules.Execute();
            Check("X code page, extension alias and filters", result.Success && result.Outputs.Single().EndsWith("keep.txt")
                && rules.Calls.All(s => s.Contains("-mcp=936") && s.Contains("alias.7z"))
                && rules.Calls.Last().Contains("\"-xr!*hit me*\"") && rules.Calls.Last().Contains("-xr!*.tmp"));
            rules.Request.RulesOn = false;
            result = rules.Execute();
            Check("X rules off retains explicit excludes", result.Success && result.Outputs.Count == 3
                && !result.Outputs.Any(p => p.Contains("hit me")) && result.Outputs.Any(p => p.EndsWith("a.tmp")));
            Eq("X unpacked bytes for precheck", 42L, ExtractionService.ListedBytes("Size = 40\r\nPacked Size = 9\r\nSize = 2\n"));
            var space = new ExtractionFixture();
            using (var synthetic = File.OpenWrite(space.Request.SourcePath)) synthetic.SetLength(20L * 1024 * 1024);
            space.Listing = "Size = 9223372036854775807\r\n";
            space.Request.Precheck = true;
            result = space.Execute();
            Check("X insufficient space blocks extraction", !result.Success && space.Attempts == 0 && space.Recycled.Count == 0
                && result.Errors.Any(e => e.Message.Contains("空间不足")));
            space.Request.Precheck = false;
            Check("X disabled precheck bypasses estimate", space.Execute().Success && space.Attempts == 1);
            var alias = new ExtractionFixture();
            alias.Request.SourcePath = Path.Combine(alias.Root, "unknown.data");
            File.WriteAllText(alias.Request.SourcePath, "payload");
            Check("X disabled auto rejects unknown extension", !alias.Execute().Success && alias.Calls.Count == 0);
            alias.Request.AsExt = "zip";
            Check("X explicit alias still allowed", alias.Execute().Success && alias.Calls.Last().Contains("alias.zip"));

            TestExtractionPlacement();
            TestExtractionFallback();
        }

        private static void TestExtractionPlacement()
        {
            var f = new ExtractionFixture();
            var blocker = Path.Combine(f.Request.OutputDir, "existing");
            File.WriteAllText(blocker, "old");
            var ctx = new ExtractionTaskContext(f.Request);
            var staged = Directory.CreateDirectory(Path.Combine(f.Root, "staged")).FullName;
            var source = Path.Combine(staged, "native.txt");
            File.WriteAllText(source, "body");
            var frame = new ExtractionFrameContext
            {
                Archive = f.Request.SourcePath, TmpDir = staged, OutputDir = blocker,
                TopLevelCount = 1, FileCount = 1, LastFile = source, ExtractSucceeded = true, ExitCode = 0
            };
            ctx.PlaceSmart(frame);
            Check("X engine success distinct from placement failure", frame.Stop && !frame.Placed && frame.ExitCode == 0
                && ctx.Result.ExitCode != 0 && ctx.Result.Errors.Single().Message.Contains(blocker)
                && File.Exists(source) && File.ReadAllText(blocker) == "old");
            Eq("X same path is explicit", MoveKind.SamePath, OutputCommit.Move(source, source, null).Kind);
            var failed = false;
            try { ctx.CreateNumberedFolder(Path.Combine(blocker, "child")); }
            catch (IOException ex) { failed = ex.Message.Contains(blocker); }
            Check("X non-conflict error includes original destination", failed);
            var numbered = ctx.CreateNumberedFolder(blocker);
            Check("X directory conflicts with file", numbered == blocker + "_1" && Directory.Exists(numbered));
            var attempts = 0;
            failed = false;
            try { OutputCommit.Reserve(blocker, true, path => { attempts++; return 183; }); }
            catch (IOException ex) { failed = ex.Message.Contains(blocker); }
            Check("X numbering stops after repeated conflicts", failed && attempts == OutputCommit.Limit && attempts == 1000);
            attempts = 0;
            failed = false;
            try { OutputCommit.Reserve(blocker, true, path => { attempts++; return 112; }); }
            catch (IOException ex) { failed = ex.Message.Contains(blocker); }
            Check("X disk full is not a naming conflict", failed && attempts == 1);
            File.WriteAllText(Path.Combine(f.Request.OutputDir, "native.txt"), "old");
            var result = ExtractionService.Transfer(null, staged, f.Request.OutputDir, null, f.Lock);
            Check("X preview no clobber", result.Success && result.LocalOutputs.Single().EndsWith("native_1.txt")
                && File.ReadAllText(result.Outputs.Single()) == "body" && File.ReadAllText(Path.Combine(f.Request.OutputDir, "native.txt")) == "old");
            result = ExtractionService.Transfer(new[] { numbered }, null, Path.Combine(numbered, "inside"), null, f.Lock);
            Check("X standalone copy validates before creation", !result.Success && result.Skips.Count == 1 && !Directory.Exists(Path.Combine(numbered, "inside")));

            var partial = new ExtractionFixture();
            var measured = new ExtractionFixture();
            measured.Request.CopyTo = measured.Request.ReportTransfers = true;
            measured.Write = dir =>
            {
                File.WriteAllBytes(Path.Combine(dir, "one.bin"), new byte[120000]);
                File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(Path.Combine(dir, "sub")).FullName, "two.bin"), new byte[80000]);
            };
            var samples = new List<ArcFlow.Core.Pipeline.PipelineProgress>();
            measured.Request.Progress = p => { if (p.EventName == "transfer") samples.Add(p); };
            Check("copy reports actual writes across files and directories", measured.Execute().Success && samples.Count >= 2
                && samples.First().Bytes == 81920 && samples.Last().Bytes == 200000 && samples.Last().Percent == 100
                && samples.All(p => p.TotalBytes == 200000 && p.CurrentFile.EndsWith(".bin")));
            partial.Request.CopyTo = partial.Request.DelAfterCopy = true;
            partial.Request.CopyToDir = Path.Combine(partial.Request.OutputDir, "folder", "sub");
            partial.Write = dir =>
            {
                Directory.CreateDirectory(Path.Combine(dir, "folder"));
                File.WriteAllText(Path.Combine(dir, "folder", "a.txt"), "a");
                File.WriteAllText(Path.Combine(dir, "b.txt"), "b");
            };
            result = partial.Execute();
            Check("X mixed copy skip retains every local result", !result.Success && result.Skips.Count > 0 && result.LocalOutputs.Count == 2
                && result.LocalOutputs.All(OutputCommit.Exists) && partial.Recycled.Count == 0 && !Directory.Exists(partial.Request.CopyToDir));
            var copyFailure = new ExtractionFixture();
            copyFailure.Request.CopyTo = copyFailure.Request.DelAfterCopy = true;
            File.WriteAllText(copyFailure.Request.CopyToDir, "occupied");
            result = copyFailure.Execute();
            Check("X failed copy retains originals", result.Errors.Count > 0 && result.Copies.Count == 0 && copyFailure.Recycled.Count == 0
                && File.Exists(result.LocalOutputs.Single()) && File.ReadAllText(copyFailure.Request.CopyToDir) == "occupied");
            var interrupted = new ExtractionFixture();
            interrupted.Request.CopyTo = interrupted.Request.DelAfterCopy = true;
            interrupted.Request.Cancel = () => Directory.Exists(interrupted.Request.CopyToDir)
                && Directory.GetDirectories(interrupted.Request.CopyToDir).Length > 0;
            result = interrupted.Execute();
            Check("X copy cancellation only cleans owned staging", result.Cancelled && interrupted.Recycled.Count == 0
                && result.Copies.Count == 0 && File.Exists(result.LocalOutputs.Single())
                && Directory.GetFileSystemEntries(interrupted.Request.CopyToDir).Length == 0);
            var archive = new ExtractionFixture();
            archive.Request.CopyTo = archive.Request.DelAfterCopy = true;
            var copyProgress = new ArcFlow.Cli.ExtractionProgress(ArcFlow.Core.Flow.FlowConfigBuilder.BuildExtraction(archive.Request));
            archive.Request.Progress = copyProgress.Apply;
            archive.Write = dir => File.WriteAllText(Path.Combine(dir, "inside.zip"), "inner");
            result = archive.Execute();
            copyProgress.Finish(result);
            Check("X declined copy remains skipped after pipeline unwind",
                copyProgress.States["copy-outputs"] == "已跳过" && copyProgress.Outcome == "部分成功");
            archive.Request.Progress = null;
            Check("X archive-only skip reflected in output status", result.Status == "partial" && result.ExitCode == 1 && result.Skips.Count == 1
                && result.Copies.Count == 0 && archive.Recycled.Count == 0 && File.Exists(result.LocalOutputs.Single()));
            archive.Request.ConfirmArchiveCopy = target => target == archive.Request.CopyToDir;
            result = archive.Execute();
            Check("X archive-only copy requires affirmative consent", result.Success && result.Copies.Count == 1);
            var rename = new ExtractionFixture();
            rename.Request.CopyTo = rename.Request.MojibakeFix = rename.Request.DelAfterCopy = true;
            var badName = Encoding.GetEncoding(936).GetString(Encoding.UTF8.GetBytes("中文.txt"));
            rename.Write = dir => File.WriteAllText(Path.Combine(dir, badName), "value");
            result = rename.Execute();
            Check("X renamed paths and copy mapping agree", result.Success && result.Outputs.Single().EndsWith("中文.txt")
                && result.Copies.Single().Path == result.Outputs.Single() && result.Copies.Single().Source == result.LocalOutputs.Single()
                && result.LocalOutputs.Single().EndsWith("中文.txt") && rename.Recycled.Contains(result.LocalOutputs.Single()));
        }

        private static void TestExtractionFallback()
        {
            var f = new ExtractionFixture("[excludeExt]\r\n1=tmp\r\n");
            f.Request.FallbackMode = "bsdtar";
            f.Code = 2;
            f.Write = dir => File.WriteAllText(Path.Combine(dir, "stale.txt"), "primary");
            var fallbackCalls = 0;
            EngineRun engine = (exe, args, cancel) =>
            {
                if (!args.StartsWith("-xf ", StringComparison.Ordinal)) return f.Engine(exe, args, cancel);
                fallbackCalls++;
                var dir = Regex.Match(args, "-C \"([^\"]+)\"").Groups[1].Value;
                File.WriteAllText(Path.Combine(dir, "fallback.txt"), "fallback");
                File.WriteAllText(Path.Combine(dir, "drop.tmp"), "rule");
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var result = ExtractionService.ExtractBatch(new[] { f.Request }, true, f.Recycled.Add, engine, f.Lock).Single();
            Check("X fallback uses clean staging and identical rules", fallbackCalls == 1 && result.Success && result.EngineExitCode == 2
                && result.Outputs.Single().EndsWith("fallback.txt") && !File.Exists(Path.Combine(f.Request.OutputDir, "stale.txt")));
            f.Request.CodePage = "936";
            result = ExtractionService.ExtractBatch(new[] { f.Request }, true, f.Recycled.Add, engine, f.Lock).Single();
            Check("X unsupported fallback options stop retry", !result.Success && fallbackCalls == 1);
            string output, error;
            var count = 0;
            var first = "";
            var attempt = FallbackExtraction.TryEngines(f.Request.Config, f.Request.SourcePath, f.Root, "", "both",
                (exe, args, cancel) => { count++; first = args; return new SevenZipRunResult { Started = true, Cancelled = true }; },
                null, out output, out error);
            Check("X bsdtar first preview and fallback cancellation stops chain", attempt == AttemptKind.Cancelled && count == 1
                && first.StartsWith("-tvf ", StringComparison.Ordinal));
        }
    }
}
