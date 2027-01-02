using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Pipeline;
using ArcFlow.Core.Tasks;
using ArcFlow.Core.Watch;
using ArcFlow.Settings;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        private static string WatchFixture(string name)
        {
            return Path.Combine(FixtureDir, "fixtures", name);
        }

        private static string WatchIniFile(string dir, string options)
        {
            return WatchIni(dir, options);
        }

        private static byte[] MinimalZipBytes()
        {
            var header = new byte[22];
            header[0] = 0x50; header[1] = 0x4B; header[2] = 5; header[3] = 6;
            return header;
        }

        private static byte[] MinimalSfxExe(byte[] payload)
        {
            const int overlay = 0x400;
            var buffer = new byte[overlay + payload.Length];
            buffer[0] = (byte)'M'; buffer[1] = (byte)'Z';
            buffer[0x3C] = 0x80;
            // PE signature and COFF header.
            buffer[0x80] = (byte)'P'; buffer[0x81] = (byte)'E';
            buffer[0x84] = 0x4C; buffer[0x85] = 0x01; // machine x86
            buffer[0x86] = 1; // one section
            buffer[0x94] = 0xE0; // optional header size = 224
            buffer[0x96] = 0x02;
            // Optional header magic PE32.
            buffer[0x98] = 0x0B; buffer[0x99] = 0x01;
            // Section raw size / raw pointer -> overlay 0x400.
            buffer[0x178 + 16] = 0x00; buffer[0x178 + 17] = 0x02;
            buffer[0x178 + 20] = 0x00; buffer[0x178 + 21] = 0x02;
            Array.Copy(payload, 0, buffer, overlay, payload.Length);
            return buffer;
        }

        private static string WatchStateStatus(WatchServiceCore core, string path)
        {
            WatchStateItem item;
            return core.LoadState().Items.TryGetValue(WatchStateStore.PathKey(path), out item) ? item.Status : "";
        }

        private static void WatchContentRecognitionTests(string root)
        {
            var dir = WatchFolder(root, "content");
            var data = WatchFolder(root, "content-data");
            var extractDir = WatchFolder(root, "content-out");
            var sample = File.ReadAllBytes(WatchFixture("sample.zip"));
            File.WriteAllBytes(Path.Combine(dir, "renamed.KQ"), sample);
            File.WriteAllBytes(Path.Combine(dir, "document.docx"), sample);
            File.WriteAllBytes(Path.Combine(dir, "data.dat"), sample);
            File.WriteAllBytes(Path.Combine(dir, "installer.msi"), sample);
            File.WriteAllBytes(Path.Combine(dir, "download.zip.crdownload"), sample);
            File.WriteAllBytes(Path.Combine(dir, "download.zip.part"), sample);
            File.WriteAllBytes(Path.Combine(dir, "TempFile.tmp"), sample);
            File.WriteAllBytes(Path.Combine(dir, "download.zip.opdownload"), sample);
            File.WriteAllBytes(Path.Combine(dir, "plain.txt"), Encoding.UTF8.GetBytes("not an archive"));
            File.WriteAllBytes(Path.Combine(dir, "renamed-plain.KQ"), Encoding.UTF8.GetBytes("not an archive either"));
            File.WriteAllBytes(Path.Combine(dir, "ordinary.exe"), new byte[] { 0x4D, 0x5A, 1, 2, 3 });
            File.WriteAllBytes(Path.Combine(dir, "sfx.exe"), MinimalSfxExe(sample));
            File.WriteAllBytes(Path.Combine(dir, "polyglot.KQ"), File.ReadAllBytes(WatchFixture("polyglot.zip.mp4")));
            var locked = Path.Combine(dir, "locked.zip");
            File.WriteAllBytes(locked, sample);
            var extracted = new List<string>();
            var config = new ConfigSnapshot("", root, WatchIniFile(dir, "watchAuto=1\r\ntargetDir=" + extractDir + "\r\nwatchStable=3"));
            var core = new WatchServiceCore(config, data, "", r => { extracted.Add(r.SourcePath); return new ExtractionResult { Success = true, Status = "ok" }; });
            var now = DateTime.Now;
            core.ScanOnce(now);
            FileStream lockStream = null;
            try
            {
                lockStream = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None);
                core.ScanOnce(now.AddSeconds(4));
            }
            finally { if (lockStream != null) lockStream.Dispose(); }
            Check("watch content ignores documents/data/temp/plain/ordinary exe",
                !extracted.Any(p => p.EndsWith("document.docx", StringComparison.OrdinalIgnoreCase) || p.EndsWith("data.dat", StringComparison.OrdinalIgnoreCase)
                    || p.EndsWith("installer.msi", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase)
                    || p.EndsWith(".part", StringComparison.OrdinalIgnoreCase) || p.EndsWith("TempFile.tmp", StringComparison.OrdinalIgnoreCase)
                    || p.EndsWith(".opdownload", StringComparison.OrdinalIgnoreCase)
                    || p.EndsWith("plain.txt", StringComparison.OrdinalIgnoreCase) || p.EndsWith("renamed-plain.KQ", StringComparison.OrdinalIgnoreCase)
                    || p.EndsWith("ordinary.exe", StringComparison.OrdinalIgnoreCase)),
                string.Join("|", extracted.ToArray()));
            Check("watch content extracts renamed zip and PE SFX",
                extracted.Any(p => p.EndsWith("renamed.KQ", StringComparison.OrdinalIgnoreCase))
                && extracted.Any(p => p.EndsWith("sfx.exe", StringComparison.OrdinalIgnoreCase))
                && extracted.Any(p => p.EndsWith("polyglot.KQ", StringComparison.OrdinalIgnoreCase)),
                string.Join("|", extracted.ToArray()));
            Check("watch locked file is skipped until released", !extracted.Any(p => p.EndsWith("locked.zip", StringComparison.OrdinalIgnoreCase)));
            Check("watch locked probe released", !WatchServiceCore.FileLocked(locked));
            var afterUnlock = core.ScanOnce(now.AddSeconds(5));
            Check("watch locked file processed after unlock", extracted.Any(p => p.EndsWith("locked.zip", StringComparison.OrdinalIgnoreCase)),
                string.Join("|", extracted.ToArray()) + " state=" + WatchStateStatus(core, locked)
                + " pending=" + string.Join("|", afterUnlock.Pending.ToArray())
                + " failed=" + string.Join("|", afterUnlock.Failed.ToArray())
                + " skipped=" + string.Join("|", afterUnlock.Skipped.ToArray())
                + " log=" + File.ReadAllText(core.Store.LogPath));
            Eq("watch sfx processed once", 1, extracted.Count(p => p.EndsWith("sfx.exe", StringComparison.OrdinalIgnoreCase)));

            // Content recognition can be disabled; known archive extension still works.
            var dir2 = WatchFolder(root, "content-off");
            File.WriteAllBytes(Path.Combine(dir2, "renamed.KQ"), sample);
            File.WriteAllBytes(Path.Combine(dir2, "known.zip"), sample);
            var offExtracted = new List<string>();
            var offCore = new WatchServiceCore(new ConfigSnapshot("", root, WatchIni(dir2, "watchAuto=1\r\nembeddedAuto=0")),
                WatchFolder(root, "content-off-data"), "", r => { offExtracted.Add(r.SourcePath); return new ExtractionResult { Success = true, Status = "ok" }; });
            offCore.ScanOnce(now);
            offCore.ScanOnce(now.AddSeconds(4));
            Check("watch embeddedAuto=0 ignores renamed content but keeps known suffix",
                offExtracted.Count == 1 && offExtracted[0].EndsWith("known.zip", StringComparison.OrdinalIgnoreCase),
                string.Join("|", offExtracted.ToArray()));
        }

        private static void WatchInProgressRecoveryTests(string root)
        {
            var dir = WatchFolder(root, "recover-inprogress");
            var data = WatchFolder(root, "recover-inprogress-data");
            var original = Path.Combine(dir, "a.zip");
            File.WriteAllBytes(original, MinimalZipBytes());
            var marked = Path.Combine(dir, "a.zip.解压中");
            File.WriteAllBytes(marked, MinimalZipBytes());
            var core = new WatchServiceCore(new ConfigSnapshot("", root, WatchIni(dir, "watchAuto=0")), data, "", r => new ExtractionResult());
            var result = core.ScanOnce(DateTime.Now);
            Check("watch leftover marker restores to unique name when original exists",
                result.Recovered.Contains(Path.Combine(dir, "a_1.zip"))
                && File.Exists(original) && File.Exists(Path.Combine(dir, "a_1.zip")) && !File.Exists(marked)
                && File.ReadAllText(core.Store.LogPath).Contains("已另存为"),
                string.Join("|", result.Recovered.ToArray()));
        }

        private static void WatchVarAndOutputLedgerTests(string root)
        {
            var sample = File.ReadAllBytes(WatchFixture("sample.zip"));
            var now = DateTime.Now;

            // 1) Synthetic .var (valid ZIP content) in a watched tree must be treated like a
            //    game resource pack, not a downloaded archive: no extract, no recycle, no output,
            //    no record and no notification, across rescans and a watcher restart.
            var varDir = WatchFolder(root, "var-watch");
            var varData = WatchFolder(root, "var-data");
            var varOut = WatchFolder(root, "var-out");
            var varTop = Path.Combine(varDir, "klphgz.Standing_Pose(All).1.var");
            File.WriteAllBytes(varTop, sample);
            var varNestedDir = WatchFolder(varDir, "110g-vam-v5");
            var varNested = Path.Combine(varNestedDir, "AddonPackages", "foo.1.var");
            Directory.CreateDirectory(Path.GetDirectoryName(varNested));
            File.WriteAllBytes(varNested, sample);
            var varConfig = new ConfigSnapshot("", root,
                WatchIni(varDir, "watchAuto=1\r\ndelSource=1\r\ntargetDir=" + varOut + "\r\nwatchStable=3"));
            var varExtracts = new List<string>();
            var varNotices = new List<WatchNotification>();
            var varCore = new WatchServiceCore(varConfig, varData, "",
                r => { varExtracts.Add(r.SourcePath); return new ExtractionResult { Success = true, Status = "ok" }; });
            varCore.Notification += varNotices.Add;
            varCore.ScanOnce(now);
            varCore.ScanOnce(now.AddSeconds(4));
            varCore.ScanOnce(now.AddSeconds(8));
            var varRestarted = new WatchServiceCore(varConfig, varData, "",
                r => { varExtracts.Add(r.SourcePath); return new ExtractionResult { Success = true, Status = "ok" }; });
            varRestarted.ScanOnce(now.AddSeconds(12));
            var varRecords = File.Exists(varCore.Store.RecordsPath) ? File.ReadAllText(varCore.Store.RecordsPath, Encoding.UTF8) : "";
            var varLog = File.Exists(varCore.Store.LogPath) ? File.ReadAllText(varCore.Store.LogPath, Encoding.UTF8) : "";
            Check("watch ignores synthetic .var zip content without extract/recycle/records/notifications",
                varExtracts.Count == 0
                && File.Exists(varTop) && File.Exists(varNested)
                && !Directory.Exists(Path.Combine(varDir, "Custom"))
                && Directory.GetDirectories(varNestedDir).Length == 1 // only AddonPackages, no generated Custom*
                && varCore.LoadState().Items.Count == 0
                && varRecords.IndexOf("record\t", StringComparison.Ordinal) < 0
                && varNotices.Count == 0
                && varLog.IndexOf("开始自动解压", StringComparison.Ordinal) < 0,
                "extracts=" + string.Join("|", varExtracts.ToArray()) + " records=" + varRecords
                + " notices=" + varNotices.Count + " log=" + varLog);

            // A normal downloaded zip in the same folder is still auto-extracted.
            var normalZip = WatchZip(varDir, "normal-download.zip");
            varCore.ScanOnce(now.AddSeconds(13));
            varCore.ScanOnce(now.AddSeconds(17));
            Check("watch still auto-extracts normal downloaded zip beside ignored .var",
                varExtracts.Any(p => string.Equals(p, normalZip, StringComparison.OrdinalIgnoreCase)),
                string.Join("|", varExtracts.ToArray()));

            // 2) Manual/non-watch extraction (right-click / CLI / settings retry all flow through
            //    ExtractionService) registers its output root into the shared watch-state outputs
            //    as a tree root; watcher rescans/restarts skip .var and zip inside, including later files.
            var manualWatch = WatchFolder(root, "ledger-manual-watch");
            var sourceDir = WatchFolder(root, "ledger-manual-src");
            var sourceZip = Path.Combine(sourceDir, "110g-vam-v5.zip");
            File.WriteAllBytes(sourceZip, MinimalZipBytes());
            var manualConfig = new ConfigSnapshot("", root, WatchIni(manualWatch, "watchAuto=1\r\nwatchStable=3"));
            var manualRootName = "110g-vam-v5";
            var manualExe = Path.Combine(root, "7z-manual-stub.exe");
            File.WriteAllText(manualExe, "stub");
            EngineRun manualEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = 110g-vam-v5/a.var\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(args, "-o\"([^\"]+)\"");
                    var dir = m.Groups[1].Value;
                    var addon = Path.Combine(dir, manualRootName, "AddonPackages");
                    Directory.CreateDirectory(addon);
                    File.WriteAllBytes(Path.Combine(addon, "a.var"), sample);
                    File.WriteAllBytes(Path.Combine(addon, "b.zip"), sample);
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var manualResult = ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = manualConfig, SourcePath = sourceZip, OutputDir = manualWatch,
                    SevenZipExe = manualExe, Layout = "smart", DelSource = false
                }
            }, true, path => { }, manualEngine, @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N")).Single();
            var manualOutput = Path.Combine(manualWatch, manualRootName);
            var sharedData = WatchOutputLedger.DefaultDataDir();
            var sharedState = new WatchStateStore(sharedData).LoadWatchState();
            WatchStateOutput sharedEntry;
            var sharedRegistered = manualResult.Success && Directory.Exists(manualOutput)
                && sharedState.Outputs.TryGetValue(WatchStateStore.PathKey(manualOutput), out sharedEntry)
                && sharedEntry.Sig == WatchStateStore.OutputTreeSig;
            Check("manual extraction registers shared watch output tree root",
                sharedRegistered,
                "success=" + manualResult.Success + " errors=" + string.Join("|", manualResult.Errors.Select(e => e.Message))
                + " outputs=" + string.Join("|", manualResult.Outputs.ToArray())
                + " registered=" + string.Join("|", sharedState.Outputs.Values.Select(o => Path.GetFileName(o.Path) + ":" + o.Sig).ToArray()));

            var ledgerExtracts = new List<string>();
            var ledgerNotices = new List<WatchNotification>();
            var ledgerCore = new WatchServiceCore(manualConfig, sharedData, "",
                r => { ledgerExtracts.Add(r.SourcePath); return new ExtractionResult { Success = true, Status = "ok" }; });
            ledgerCore.Notification += ledgerNotices.Add;
            ledgerCore.ScanOnce(now);
            ledgerCore.ScanOnce(now.AddSeconds(4));
            ledgerCore.ScanOnce(now.AddSeconds(8));
            // Files added inside a registered output tree later are still part of that output.
            File.WriteAllBytes(Path.Combine(manualOutput, "AddonPackages", "added-later.zip"), sample);
            File.WriteAllBytes(Path.Combine(manualOutput, "AddonPackages", "added-later.2.var"), sample);
            ledgerCore.ScanOnce(now.AddSeconds(12));
            var ledgerRestarted = new WatchServiceCore(manualConfig, sharedData, "",
                r => { ledgerExtracts.Add(r.SourcePath); return new ExtractionResult { Success = true, Status = "ok" }; });
            ledgerRestarted.ScanOnce(now.AddSeconds(16));
            var ledgerRecords = File.Exists(ledgerCore.Store.RecordsPath)
                ? File.ReadAllText(ledgerCore.Store.RecordsPath, Encoding.UTF8) : "";
            Check("watch skips .var/zip under shared output root across rescans and restart",
                ledgerExtracts.Count == 0
                && ledgerNotices.Count == 0
                && ledgerRecords.IndexOf("record\t", StringComparison.Ordinal) < 0
                && File.Exists(Path.Combine(manualOutput, "AddonPackages", "a.var"))
                && File.Exists(Path.Combine(manualOutput, "AddonPackages", "b.zip")),
                "extracts=" + string.Join("|", ledgerExtracts.ToArray())
                + " notices=" + ledgerNotices.Count + " records=" + ledgerRecords);

            // Reject watch roots/ancestors as outputs.
            var guardData = WatchFolder(root, "ledger-guard-data");
            var guardConfig = new ConfigSnapshot("", root, WatchIni(WatchFolder(root, "ledger-guard-watch"), "watchAuto=1"));
            var guardWatch = Path.Combine(root, "ledger-guard-watch");
            var added = WatchOutputLedger.Record(guardConfig, new[] { guardWatch, root }, guardData);
            var guardState = new WatchStateStore(guardData).LoadWatchState();
            Check("shared output ledger rejects watch root and ancestors",
                added == 0 && !guardState.Outputs.ContainsKey(WatchStateStore.PathKey(guardWatch))
                && !guardState.Outputs.ContainsKey(WatchStateStore.PathKey(root)),
                "added=" + added + " outputs=" + guardState.Outputs.Count);

            // Failure / cancellation leftovers (Outputs or WatchOwnedPaths) are registered too.
            var partialDir = WatchFolder(root, "ledger-partial-watch");
            var partialArtifact = WatchFolder(partialDir, "partial-out");
            File.WriteAllBytes(Path.Combine(partialArtifact, "left.var"), sample);
            var partialConfig = new ConfigSnapshot("", root, WatchIni(partialDir, "watchAuto=1"));
            var partialResult = new ExtractionResult { Status = "failed" };
            partialResult.Errors.Add(new ExtractionIssue { Message = "fixture failure" });
            partialResult.Outputs.Add(partialArtifact);
            var ownedFile = Path.Combine(partialDir, "restored-sibling.zip");
            File.WriteAllBytes(ownedFile, sample);
            partialResult.WatchOwnedPaths.Add(ownedFile);
            var registerData = WatchFolder(root, "ledger-partial-data");
            var partialAdded = WatchOutputLedger.RecordResult(partialConfig, partialResult, registerData);
            var partialState = new WatchStateStore(registerData).LoadWatchState();
            Check("shared output ledger registers failed/partial and task-owned artifacts",
                partialAdded == 2
                && partialState.Outputs.ContainsKey(WatchStateStore.PathKey(partialArtifact))
                && partialState.Outputs[WatchStateStore.PathKey(partialArtifact)].Sig == WatchStateStore.OutputTreeSig
                && partialState.Outputs.ContainsKey(WatchStateStore.PathKey(ownedFile)),
                "added=" + partialAdded + " outputs=" + string.Join("|", partialState.Outputs.Keys.ToArray()));

            // 3) While the shared extraction lock is held by another task/process, watcher skips
            //    scanning and never treats in-flight outputs/downloads as ready; it resumes after release.
            var busyDir = WatchFolder(root, "busy-lock-watch");
            var busyData = WatchFolder(root, "busy-lock-data");
            var busyZip = WatchZip(busyDir, "busy-lock.zip");
            var lockName = @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N");
            var ready = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            var holder = new Thread(() =>
            {
                using (var mutex = new Mutex(false, lockName))
                {
                    mutex.WaitOne();
                    ready.Set();
                    release.Wait();
                    try { mutex.ReleaseMutex(); } catch { }
                }
            }) { IsBackground = true };
            holder.Start();
            Check("shared extraction lock fixture ready", ready.Wait(5000));
            var busyExtracts = new List<string>();
            var busyCore = new WatchServiceCore(new ConfigSnapshot("", root, WatchIni(busyDir, "watchAuto=1\r\nwatchStable=3")),
                busyData, "", r => { busyExtracts.Add(r.SourcePath); return new ExtractionResult { Success = true, Status = "ok" }; });
            busyCore.SharedExtractionLock = lockName;
            var busyScan1 = busyCore.ScanOnce(now);
            var busyScan2 = busyCore.ScanOnce(now.AddSeconds(4));
            Check("watch skips scan while shared extraction lock is held",
                busyExtracts.Count == 0 && busyScan1.Processed.Count == 0 && busyScan2.Processed.Count == 0
                && !File.Exists(busyCore.Store.RecordsPath)
                && busyCore.NextDelay(1000) <= 600 && ExtractionService.IsExtractionBusy(lockName),
                "extracts=" + busyExtracts.Count + " delay=" + busyCore.NextDelay(1000));
            release.Set();
            holder.Join(5000);
            Check("shared extraction lock released", !ExtractionService.IsExtractionBusy(lockName));
            busyCore.ScanOnce(now.AddSeconds(10));
            busyCore.ScanOnce(now.AddSeconds(14));
            Check("watch resumes and processes after shared extraction lock released",
                busyExtracts.Count == 1 && string.Equals(busyExtracts[0], busyZip, StringComparison.OrdinalIgnoreCase),
                string.Join("|", busyExtracts.ToArray()));
        }

        private static void WatchInteractiveHooksTests(string root)
        {
            var dir = WatchFolder(root, "interactive");
            var outDir = WatchFolder(root, "interactive-out");
            var data = WatchFolder(root, "interactive-data");
            var sample = WatchZip(dir, "enc.zip");
            var events = new List<string>();
            var config = new ConfigSnapshot("", root, WatchIni(dir,
                "watchAuto=1\r\nwatchSilent=0\r\nwatchNotifyEnabled=0\r\ntargetDir=" + outDir));
            var core = new WatchServiceCore(config, data, "", request =>
            {
                events.Add("extract");
                Check("watch display request wires interactive hooks",
                    request.WatchMode && request.WatchInProgressMark && request.PasswordPrompt != null
                    && request.VaultUnlock != null && request.Progress != null && request.BeforeCopy != null);
                var typed = request.PasswordPrompt(new PasswordPromptRequest { Archive = request.SourcePath });
                events.Add("prompt=" + typed);
                request.Progress(PipelineProgress.Mark("extract-start", null, ""));
                request.Progress(PipelineProgress.Mark("run-start"));
                var file = Path.Combine(outDir, "ok.txt");
                File.WriteAllText(file, "x");
                var ok = new ExtractionResult { Status = "ok", Success = true };
                ok.LocalOutputs.Add(file);
                ok.Outputs.Add(file);
                return ok;
            });
            core.InteractiveBegin = () => events.Add("begin");
            core.InteractiveEnd = () => events.Add("end");
            core.InteractiveProgress = p => { if (p != null) events.Add("progress:" + p.EventName); };
            core.PasswordPrompt = request => "typed-pass";
            core.VaultUnlock = request => null;
            core.InteractiveCancelled = () => false;
            var notices = new List<WatchNotification>();
            core.Notification += notices.Add;
            core.ScanOnce(DateTime.Now);
            core.ScanOnce(DateTime.Now.AddSeconds(4));
            Check("watchSilent=0 runs interactive host hooks",
                events.Contains("begin") && events.Contains("extract") && events.Contains("prompt=typed-pass")
                && events.Any(e => e.StartsWith("progress:", StringComparison.Ordinal)) && events.Contains("end")
                && events.IndexOf("begin") < events.IndexOf("extract") && events.IndexOf("extract") < events.IndexOf("end"),
                string.Join("|", events.ToArray()));
            Check("watchSilent=0 emits result notification for display summary",
                notices.Any(n => n.Kind == "result" && n.Result != null && !n.Notify && !n.Silent));
            Check("watch display start/done messages",
                notices.Any(n => n.Kind == "start" && n.Notify == false && n.Message.StartsWith("开始解压："))
                && notices.Any(n => n.Kind == "done" && n.Message.StartsWith("解压完成：", StringComparison.Ordinal)
                    && n.Message.Contains("结果：成功")));

            var silentDir = WatchFolder(root, "silent");
            var silentOut = WatchFolder(root, "silent-out");
            var silentData = WatchFolder(root, "silent-data");
            var silentZip = WatchZip(silentDir, "enc.zip");
            var silentCalls = 0;
            var silentConfig = new ConfigSnapshot("", root, WatchIni(silentDir,
                "watchAuto=1\r\nwatchSilent=1\r\nwatchNotifyEnabled=0\r\nlanguage=en\r\ntargetDir=" + silentOut));
            var silentCore = new WatchServiceCore(silentConfig, silentData, "", request =>
            {
                silentCalls++;
                Check("watch silent request keeps hooks null",
                    request.WatchMode && request.PasswordPrompt == null && request.VaultUnlock == null);
                request.Progress(PipelineProgress.Mark("extract-start"));
                var file = Path.Combine(silentOut, "ok.txt");
                File.WriteAllText(file, "x");
                var ok = new ExtractionResult { Status = "ok", Success = true };
                ok.LocalOutputs.Add(file);
                ok.Outputs.Add(file);
                return ok;
            });
            silentCore.InteractiveProgress = p => { silentCalls += 100; };
            silentCore.PasswordPrompt = request => { silentCalls += 100; return "x"; };
            silentCore.InteractiveBegin = () => { silentCalls += 100; };
            var silentNotices = new List<WatchNotification>();
            silentCore.Notification += silentNotices.Add;
            silentCore.ScanOnce(DateTime.Now);
            silentCore.ScanOnce(DateTime.Now.AddSeconds(4));
            Check("watchSilent=1 skips UI hooks and result window",
                silentCalls == 1 && !silentNotices.Any(n => n.Kind == "result")
                && silentNotices.Any(n => n.Kind == "done" && n.Message.StartsWith("Extraction completed: enc.zip", StringComparison.Ordinal)
                    && n.Message.Contains("Result: Success")));
            var recordText = File.ReadAllText(silentCore.Store.RecordsPath, Encoding.UTF8);
            Check("watch English record uses English mode name", recordText.Contains("\tSilent background"), recordText);
        }

        private static void WatchFailureSemanticsTests(string root)
        {
            var now = DateTime.Now;
            var encrypted = File.ReadAllBytes(WatchFixture("secret-aes.zip"));
            var silentDir = WatchFolder(root, "fail-silent");
            var silentOut = WatchFolder(root, "fail-silent-out");
            File.WriteAllBytes(Path.Combine(silentDir, "secret.zip"), encrypted);
            var silentNotices = new List<WatchNotification>();
            var silentCore = new WatchServiceCore(new ConfigSnapshot("", root,
                WatchIni(silentDir, "watchAuto=1\r\nwatchSilent=1\r\nwatchNotifyEnabled=1\r\nwatchNotifyExtractDone=1\r\ntargetDir=" + silentOut)),
                WatchFolder(root, "fail-silent-data"), "", request =>
                {
                    var failed = new ExtractionResult { Status = "failed" };
                    failed.Errors.Add(new ExtractionIssue { Message = "密码错误或压缩包已加密" });
                    return failed;
                });
            silentCore.Notification += silentNotices.Add;
            silentCore.ScanOnce(now);
            var silentFail = silentCore.ScanOnce(now.AddSeconds(4));
            var silentRecord = File.ReadAllText(silentCore.Store.RecordsPath, Encoding.UTF8);
            var silentDone = silentNotices.FirstOrDefault(n => n.Kind == "done");
            Check("watch silent password failure includes actionable hint",
                silentFail.Failed.Count == 1 && silentRecord.Contains("静默后台模式不弹出手动输入")
                && silentDone != null && !silentDone.Success && silentDone.Message.Contains("结果：失败（密码错误或压缩包已加密"),
                silentRecord + "|" + (silentDone == null ? "" : silentDone.Message));

            var displayDir = WatchFolder(root, "fail-display");
            var displayOut = WatchFolder(root, "fail-display-out");
            File.WriteAllBytes(Path.Combine(displayDir, "secret.zip"), encrypted);
            var displayCore = new WatchServiceCore(new ConfigSnapshot("", root,
                WatchIni(displayDir, "watchAuto=1\r\nwatchSilent=0\r\nwatchNotifyEnabled=0\r\ntargetDir=" + displayOut)),
                WatchFolder(root, "fail-display-data"), "", request =>
                {
                    var failed = new ExtractionResult { Status = "failed" };
                    failed.Errors.Add(new ExtractionIssue { Message = "密码错误或压缩包已加密" });
                    return failed;
                });
            displayCore.ScanOnce(now);
            displayCore.ScanOnce(now.AddSeconds(4));
            Check("watch display password failure has no silent hint",
                !File.ReadAllText(displayCore.Store.RecordsPath, Encoding.UTF8).Contains("静默后台模式不弹出手动输入"));

            var waitDir = WatchFolder(root, "fail-wait");
            var waitOut = WatchFolder(root, "fail-wait-out");
            WatchZip(waitDir, "incomplete.zip");
            var waitCalls = 0;
            var waitCore = new WatchServiceCore(new ConfigSnapshot("", root,
                WatchIni(waitDir, "watchAuto=1\r\nwatchSilent=1\r\ntargetDir=" + waitOut)),
                WatchFolder(root, "fail-wait-data"), "", request =>
                {
                    waitCalls++;
                    var failed = new ExtractionResult { Status = "failed" };
                    failed.Errors.Add(new ExtractionIssue { Message = "压缩包不完整：缺少后续分卷" });
                    return failed;
                });
            waitCore.ScanOnce(now);
            var waitScan = waitCore.ScanOnce(now.AddSeconds(4));
            var waitSkip = waitCore.ScanOnce(now.AddSeconds(8));
            Check("watch incomplete archive records waiting state",
                waitScan.Pending.Contains(Path.Combine(waitDir, "incomplete.zip"))
                && WatchStateStatus(waitCore, Path.Combine(waitDir, "incomplete.zip")) == "waiting"
                && File.ReadAllText(waitCore.Store.RecordsPath, Encoding.UTF8).Contains("\t等待\t")
                && waitCalls == 1 && waitSkip.Pending.Count == 0 && waitSkip.Processed.Count == 0);

            var splitDir = WatchFolder(root, "fail-split");
            var splitOut = WatchFolder(root, "fail-split-out");
            WatchZip(splitDir, "inner.zip");
            var splitCore = new WatchServiceCore(new ConfigSnapshot("", root,
                WatchIni(splitDir, "watchAuto=1\r\nwatchSilent=1\r\ntargetDir=" + splitOut)),
                WatchFolder(root, "fail-split-data"), "", request =>
                {
                    var skipped = new ExtractionResult { Status = "skipped" };
                    skipped.Skips.Add(new ExtractionIssue { Message = "分卷不齐全，停止解压" });
                    return skipped;
                });
            splitCore.ScanOnce(now);
            var splitScan = splitCore.ScanOnce(now.AddSeconds(4));
            Check("watch nested incomplete split records skipped state",
                splitScan.Skipped.Contains(Path.Combine(splitDir, "inner.zip"))
                && WatchStateStatus(splitCore, Path.Combine(splitDir, "inner.zip")) == "failed"
                && File.ReadAllText(splitCore.Store.RecordsPath, Encoding.UTF8).Contains("\t跳过\t"));

            var delDir = WatchFolder(root, "fail-delete");
            var delOut = WatchFolder(root, "fail-delete-out");
            WatchZip(delDir, "delete.zip");
            var delCore = new WatchServiceCore(new ConfigSnapshot("", root,
                WatchIni(delDir, "watchAuto=1\r\nwatchSilent=1\r\ntargetDir=" + delOut)),
                WatchFolder(root, "fail-delete-data"), "", request =>
                {
                    var partial = new ExtractionResult { Status = "partial", Success = true };
                    partial.Errors.Add(new ExtractionIssue { Message = "回收失败：拒绝访问" });
                    return partial;
                });
            delCore.ScanOnce(now);
            var delScan = delCore.ScanOnce(now.AddSeconds(4));
            var delRecord = File.ReadAllText(delCore.Store.RecordsPath, Encoding.UTF8);
            Check("watch delete source failure uses dedicated reason",
                delScan.Failed.Contains(Path.Combine(delDir, "delete.zip"))
                && delRecord.Contains("解压完成但删除源文件失败：")
                && WatchStateStatus(delCore, Path.Combine(delDir, "delete.zip")) == "failed", delRecord);

            var corruptDir = WatchFolder(root, "fail-corrupt");
            var corruptOut = WatchFolder(root, "fail-corrupt-out");
            var corrupt = Path.Combine(corruptDir, "corrupt.zip");
            var corruptBytes = new byte[] { 0x50, 0x4B, 0x03, 0x04, 1, 2, 3, 4, 5, 6, 7, 8 };
            File.WriteAllBytes(corrupt, corruptBytes);
            var corruptCore = new WatchServiceCore(new ConfigSnapshot("", root,
                WatchIni(corruptDir, "watchAuto=1\r\nwatchSilent=1\r\ntargetDir=" + corruptOut)),
                WatchFolder(root, "fail-corrupt-data"), "", request =>
                {
                    var failed = new ExtractionResult { Status = "failed" };
                    failed.Errors.Add(new ExtractionIssue { Message = "无法读取压缩包（7-Zip 退出码 2）" });
                    return failed;
                });
            corruptCore.ScanOnce(now);
            var corruptScan = corruptCore.ScanOnce(now.AddSeconds(4));
            Check("watch corrupt archive is recorded with failure reason",
                corruptScan.Failed.Contains(corrupt)
                && File.ReadAllText(corruptCore.Store.RecordsPath, Encoding.UTF8).Contains("无法读取压缩包"));
        }

        private static void WatchNotifyPhaseAndQueueTests(string root)
        {
            // Copy ordering with BeforeCopy: done notification is emitted before copying finishes.
            var dir = WatchFolder(root, "phase");
            var outDir = WatchFolder(root, "phase-out");
            var copyDir = WatchFolder(root, "phase-copy");
            var data = WatchFolder(root, "phase-data");
            WatchZip(dir, "copy.zip");
            var config = new ConfigSnapshot("", root, WatchIni(dir,
                "watchAuto=1\r\nwatchSilent=1\r\nwatchNotifyEnabled=1\r\nwatchNotifyExtractDone=1\r\ncopyTo=1\r\ncopyToDir=" + copyDir + "\r\ntargetDir=" + outDir));
            var notices = new List<WatchNotification>();
            var core = new WatchServiceCore(config, data, "", request =>
            {
                request.Progress(PipelineProgress.Mark("extract-start"));
                var file = Path.Combine(outDir, "product.txt");
                File.WriteAllText(file, "x");
                var result = new ExtractionResult { Status = "ok", Success = true };
                result.LocalOutputs.Add(file);
                result.Outputs.Add(file);
                request.BeforeCopy(result);
                var copied = Path.Combine(copyDir, "product.txt");
                File.WriteAllText(copied, "x");
                result.Copies.Add(new CopyRecord { Source = file, Path = copied });
                result.Outputs.Add(copied);
                return result;
            });
            core.Notification += notices.Add;
            core.ScanOnce(DateTime.Now);
            core.ScanOnce(DateTime.Now.AddSeconds(4));
            var start = notices.FirstOrDefault(n => n.Kind == "start");
            var done = notices.FirstOrDefault(n => n.Kind == "done");
            var copy = notices.FirstOrDefault(n => n.Kind == "copy");
            Check("watch done notification emitted before copy and copy separate",
                start != null && done != null && copy != null
                && notices.IndexOf(start) < notices.IndexOf(done) && notices.IndexOf(done) < notices.IndexOf(copy)
                && done.Success && done.OutputPath == Path.Combine(outDir, "product.txt")
                && done.Message.StartsWith("解压完成：copy.zip", StringComparison.Ordinal) && done.Message.Contains("结果：成功")
                && copy.Success && copy.OutputPath == Path.Combine(copyDir, "product.txt")
                && copy.Message.StartsWith("复制完成：copy.zip", StringComparison.Ordinal) && copy.Message.Contains("结果：成功")
                && notices.Count(n => n.Kind == "done" && n.Source.EndsWith("copy.zip")) == 1
                && notices.Count(n => n.Kind == "copy" && n.Source.EndsWith("copy.zip")) == 1,
                "counts=" + notices.Count + " kinds=" + string.Join(",", notices.Select(n => n.Kind).ToArray()));

            // Notification queue persistence and click resolution.
            var queueDir = WatchNotifyQueue.QueueDirectory(data, Path.Combine(root, "ArcFlow.exe"));
            Check("watch notify queue directory stable",
                WatchNotifyQueue.QueueDirectory(data, Path.Combine(root, "arcflow.EXE")) == queueDir
                && queueDir.StartsWith(WatchNotifyQueue.QueueRoot(data), StringComparison.OrdinalIgnoreCase));
            var product = Path.Combine(outDir, "product.txt");
            var firstNotice = new WatchNotification { Kind = "done", Message = "解压完成：copy.zip\n结果：成功", Success = true, OutputPath = product };
            var secondNotice = new WatchNotification { Kind = "tray", Message = "已暂停扫描", Success = true };
            Check("watch notify queue publishes atomically",
                WatchNotifyQueue.Publish(queueDir, "ArcFlow 下载监视", firstNotice)
                && WatchNotifyQueue.Publish(queueDir, "ArcFlow 下载监视", secondNotice));
            var queued = WatchNotifyQueue.Drain(queueDir);
            Check("watch notify queue drain returns ordered structured notifications",
                queued.Count == 2 && queued[0].Body.Contains("解压完成：copy.zip") && queued[0].Kind == "done"
                && queued[0].Success && queued[0].OutputPath == product && queued[1].Kind == "tray"
                && Directory.GetFiles(queueDir, "*.txt").Length == 0);
            var location = WatchNotifyQueue.ResolveClick(queued[0]);
            var fallback = WatchNotifyQueue.ResolveClick(queued[1]);
            Check("watch notify queue click keeps product location and task-list fallback",
                location.Action == "location" && location.SelectFile == product
                && fallback.Action == "task-list");

            // English notification text and watchShowChain record includes product.
            var dir2 = WatchFolder(root, "phase-chain");
            var out2 = WatchFolder(root, "phase-chain-out");
            var data2 = WatchFolder(root, "phase-chain-data");
            WatchZip(dir2, "outer.zip");
            var cfg2 = new ConfigSnapshot("", root, WatchIni(dir2,
                "watchAuto=1\r\nwatchShowChain=1\r\nwatchSilent=1\r\nwatchNotifyEnabled=0\r\nlanguage=en\r\ntargetDir=" + out2));
            var core2 = new WatchServiceCore(cfg2, data2, "", request =>
            {
                request.Progress(PipelineProgress.Mark("extract-start"));
                request.Progress(PipelineProgress.Mark("step-down-start", null, "nested-mark"));
                request.Progress(PipelineProgress.Mark("step-up-done", null, "nested-mark"));
                var file = Path.Combine(out2, "final.txt");
                File.WriteAllText(file, "x");
                var ok = new ExtractionResult { Status = "ok", Success = true };
                ok.LocalOutputs.Add(file);
                ok.Outputs.Add(file);
                return ok;
            });
            var n2 = new List<WatchNotification>();
            core2.Notification += n2.Add;
            core2.ScanOnce(DateTime.Now);
            core2.ScanOnce(DateTime.Now.AddSeconds(4));
            var rec = WatchStateStore.ParseRecordLine(File.ReadAllLines(core2.Store.RecordsPath, Encoding.UTF8).First(l => l.StartsWith("record\t", StringComparison.Ordinal)));
            Check("watch record chain includes layers and product",
                rec != null && rec.Result == "已解压" && rec.Chain.Contains("→") && rec.Chain.EndsWith("final.txt", StringComparison.Ordinal)
                && rec.Mode == "Silent background", rec == null ? "null" : rec.Chain);
        }

        private static void WatchConfigRefreshTests(string root)
        {
            var dir = WatchFolder(root, "refresh-config");
            var data = WatchFolder(root, "refresh-config-data");
            var ini = Path.Combine(root, "refresh.ini");
            var baseText = WatchIni(dir, "watchAuto=0\r\nwatchStable=3\r\n");
            File.WriteAllText(ini, baseText, new UTF8Encoding(false));
            WatchZip(dir, "a.zip");
            var config = new ConfigSnapshot(ini, root, baseText);
            var core = new WatchServiceCore(config, data, "", r => new ExtractionResult { Success = true, Status = "ok" });
            var now = DateTime.Now;
            core.ScanOnce(now);
            // Unrelated setting change must not reset stability timers/seen items.
            var unrelated = baseText.Replace("[set]\r\n", "[set]\r\ncompressLevel=9\r\n");
            File.WriteAllText(ini, unrelated, new UTF8Encoding(false));
            var prompted = core.ScanOnce(now.AddSeconds(4));
            Check("watch unrelated config change keeps stability timer",
                prompted.Prompted.Count == 1, "prompted=" + prompted.Prompted.Count);
            // Watch-relevant change resets stability timer.
            var changed = WatchIni(dir, "watchAuto=0\r\nwatchSilent=0\r\n");
            File.WriteAllText(ini, changed, new UTF8Encoding(false));
            var reset = core.ScanOnce(now.AddSeconds(5));
            Check("watch related config change resets stability", reset.Prompted.Count == 0 && core.AppliedVersion > 1,
                "prompted=" + reset.Prompted.Count + " version=" + core.AppliedVersion);
            var later = core.ScanOnce(now.AddSeconds(11));
            Check("watch stability resumes after watch config change", later.Prompted.Contains(Path.Combine(dir, "a.zip")),
                "prompted=" + string.Join("|", later.Prompted.ToArray()));
        }

        private static void WatchSettingsSaveTests(string root)
        {
            var appDir = WatchFolder(root, "settings-save-app");
            var ini = Path.Combine(appDir, "ArcFlow.ini");
            ConfigService.Open(ini, new ConfigOptions(appDir, true, 174, false));
            var messages = new List<string[]>();
            var started = 0;
            var host = new SettingsStandaloneHost(appDir, values => messages.Add(values), new MemoryRunKeyStore(),
                () => null, (owner, same, timeout) => true, () => { started++; });
            messages.Clear();
            SendSettingsSave(host, new Dictionary<string, string> { { "compressLevel", "9" } }, null);
            var unrelatedWatchBusy = messages.Any(m => m[0] == "watch-busy");
            Check("settings unrelated save does not touch watcher", !unrelatedWatchBusy && started == 0);
            SendSettingsSave(host, new Dictionary<string, string> { { "unZipName", "Extract with ArcFlow" } }, null);
            Check("settings menu label save refreshes labels without watcher",
                messages.Any(m => m[0] == "menu-labels") && !messages.Any(m => m[0] == "watch-busy"));
            messages.Clear();
            SendSettingsSave(host, new Dictionary<string, string> { { "language", "en" } }, null);
            Check("settings language save restarts watcher and resends menu labels",
                messages.Any(m => m[0] == "watch-busy") && messages.Any(m => m[0] == "menu-labels"));
            WaitSettingsWatchWork(host);
            var buildStatus = typeof(SettingsStandaloneHost).GetMethod("BuildWatchStatus",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var snap = ConfigService.Open(ini, new ConfigOptions(appDir, true, 174, false)).Snapshot();
            var statusStore = new WatchStateStore(Path.Combine(root, "status-data"), new string[0]);
            var statusText = buildStatus == null ? "" : (string)buildStatus.Invoke(host,
                new object[] { snap, statusStore, new List<string>(), null, new List<string>() });
            Check("settings English watch status uses English text",
                statusText.StartsWith("Disabled.", StringComparison.Ordinal), statusText);
            messages.Clear();
            SendSettingsSave(host, new Dictionary<string, string> { { "watchSilent", "0" } }, null);
            Check("settings watch-related save queues watcher apply", messages.Any(m => m[0] == "watch-busy"));
            WaitSettingsWatchWork(host);
            Check("settings watcher restart starts watcher only when enabled", started == 0);
        }

        private static void WatchInternalConfigWriteTests(string root)
        {
            var dir = WatchFolder(root, "config-write-watch");
            var data = WatchFolder(root, "config-write-data");
            var outDir = WatchFolder(root, "config-write-out");
            var ini = Path.Combine(root, "config-write.ini");
            var initial = WatchIni(dir, "watchAuto=1\r\nwatchSilent=0\r\ndelSource=0\r\n" +
                "winrarFallback=0\r\nbsdtarFallback=0\r\ntargetDir=" + outDir + "\r\nzipDir=" + root);
            File.WriteAllText(ini, initial, new UTF8Encoding(false));
            var source = Path.Combine(dir, "encrypted.zip");
            File.WriteAllBytes(source, MinimalZipBytes());
            var dummyExe = Path.Combine(root, "7z.exe");
            File.WriteAllText(dummyExe, "stub");
            var lockName = @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N");
            EngineRun engine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = secret.txt\nEncrypted = +\n" };
                if (args.StartsWith("t ", StringComparison.Ordinal))
                {
                    if (args.Contains("ArcFlowPass"))
                        return new SevenZipRunResult { Started = true, ExitCode = 0 };
                    return new SevenZipRunResult { Started = true, ExitCode = 2, Diagnostics = "ERROR: Wrong password" };
                }
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var match = System.Text.RegularExpressions.Regex.Match(args, "-o\"([^\"]+)\"");
                    var tmp = match.Success ? match.Groups[1].Value : outDir;
                    Directory.CreateDirectory(tmp);
                    File.WriteAllText(Path.Combine(tmp, "secret.txt"), "secret");
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var prompts = 0;
            Func<ExtractionRequest, ExtractionResult> extract = request =>
            {
                request.SevenZipExe = dummyExe;
                return ExtractionService.ExtractBatch(new[] { request }, true, path => { }, engine, lockName).Single();
            };
            var config = new ConfigSnapshot(ini, root, initial);
            var core = new WatchServiceCore(config, data, "", extract);
            core.PasswordPrompt = req =>
            {
                prompts++;
                return prompts == 1 ? "WrongPassword!" : "ArcFlowPass!";
            };
            var now = DateTime.Now;
            core.ScanOnce(now);
            var scan = core.ScanOnce(now.AddSeconds(4));
            var recordText = File.Exists(core.Store.RecordsPath)
                ? File.ReadAllText(core.Store.RecordsPath, Encoding.UTF8) : "";
            Check("watch password maintenance write does not cancel in-flight extraction",
                prompts >= 2 && scan.Processed.Contains(source) && StateHasDone(core, source)
                && recordText.Contains("\t已解压\t") && !recordText.Contains("批次已取消"),
                "prompts=" + prompts + " processed=" + scan.Processed.Count + " failed=" + scan.Failed.Count
                + " cancelled=" + scan.Cancelled.Count + " records=" + recordText);
            var iniText = File.ReadAllText(ini, Encoding.UTF8);
            Check("watch password maintenance write keeps lastPass and other settings",
                iniText.Contains("lastPass=ArcFlowPass!") && iniText.Contains("watchSilent=0")
                && iniText.Contains("watchStable=3") && iniText.Contains("1=" + dir),
                "ini=" + iniText);
        }

        private static void SendSettingsSave(SettingsStandaloneHost host, IDictionary<string, string> fields,
            IDictionary<string, string[]> rules)
        {
            var request = new SettingsSaveRequest("apply", fields, rules ?? new Dictionary<string, string[]>());
            host.HandleUiMessage(request.Encode());
        }

        private static void WaitSettingsWatchWork(SettingsStandaloneHost host)
        {
            var field = typeof(SettingsStandaloneHost).GetField("watchWork",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            if (field == null) return;
            var task = field.GetValue(host) as System.Threading.Tasks.Task;
            if (task != null) { try { task.Wait(3000); } catch { } }
        }

        private static void WatchPendingStateMachineTests(string root)
        {
            var dir = WatchFolder(root, "pending");
            var data = WatchFolder(root, "pending-data");
            var split = Path.Combine("split");
            foreach (var name in new[] { "part.part1.rar", "part.part2.rar", "part.part4.rar" })
                File.Copy(WatchFixture(Path.Combine(split, name)), Path.Combine(dir, name));
            var calls = 0;
            ExtractionRequest lastRequest = null;
            var config = new ConfigSnapshot("", root, WatchIni(dir, "watchAuto=1\r\nwatchStable=3\r\ndelSource=0"));
            var core = new WatchServiceCore(config, data, "", request =>
            {
                calls++;
                lastRequest = request;
                var ok = new ExtractionResult { Status = "ok", Success = true };
                return ok;
            });
            core.RecycleAction = path => { try { if (File.Exists(path)) File.Delete(path); } catch { } };
            var now = DateTime.Now;
            var pendingScan = core.ScanOnce(now);
            var store = WatchVolumes.Load(core.Store);
            var entry = store.Entries.FirstOrDefault(e => e.First == Path.Combine(dir, "part.part1.rar"));
            Check("watch pending volume recorded with legacy fields",
                pendingScan.Pending.Count == 1 && entry != null && entry.Dir == dir && entry.BaseName == "part"
                && !string.IsNullOrEmpty(entry.Format) && entry.Members.Count >= 3
                && entry.Reason.Contains("part.part3.rar") && store.Entries.Count == 1,
                entry == null ? "no entry" : (entry.Format + "|" + entry.BaseName + "|" + entry.Reason));
            var pendingText = File.ReadAllText(WatchVolumes.PendingVolumesPath(core.Store), Encoding.UTF8);
            Check("watch pending file format legacy compatible",
                pendingText.StartsWith("version\t1\n", StringComparison.Ordinal) && pendingText.Contains("pending\t"));
            foreach (var i in new[] { 3, 5, 6, 7, 8 })
                File.Copy(WatchFixture(Path.Combine(split, "part.part" + i + ".rar")), Path.Combine(dir, "part.part" + i + ".rar"));
            core.ScanOnce(now.AddSeconds(1));
            var completed = core.ScanOnce(now.AddSeconds(5));
            Check("watch pending group resumes from first volume once complete",
                completed.Processed.Contains(Path.Combine(dir, "part.part1.rar")) && calls == 1
                && lastRequest != null && lastRequest.SelectedSources.Count >= 8
                && WatchVolumes.Load(core.Store).Entries.Count == 0,
                "calls=" + calls + " processed=" + string.Join("|", completed.Processed.ToArray()));
            var afterStore = WatchVolumes.Load(core.Store);
            Check("watch completed volume set marks done fingerprint and members",
                afterStore.Done.Count > 0 && StateHasDone(core, Path.Combine(dir, "part.part1.rar")));
            // Re-insert a pending entry for an already completed group: Done fingerprint must prevent re-extraction.
            var report = ArchiveDetect.InspectSplit(Path.Combine(dir, "part.part1.rar"));
            var members = WatchVolumes.ReportMemberPaths(report);
            var fp = WatchVolumes.VolumeGroupFingerprint(report.First, report.Kind, members);
            var reEntry = new PendingVolumeEntry
            {
                Id = report.Kind + "|" + WatchStateStore.PathKey(dir) + "|part", Dir = dir, BaseName = "part",
                Format = report.Kind, Kind = report.Kind, First = report.First,
                Members = new List<string>(members), Sources = new List<string>(),
                Seed = report.First, Created = "t", Updated = "t", Reason = "test"
            };
            afterStore.Entries.Add(reEntry);
            WatchVolumes.Save(core.Store, afterStore);
            var before = calls;
            var reloaded = new WatchServiceCore(config, data, "", request => { calls++; return new ExtractionResult { Status = "ok", Success = true }; });
            reloaded.RecycleAction = path => { try { if (File.Exists(path)) File.Delete(path); } catch { } };
            reloaded.ScanOnce(now.AddSeconds(6));
            reloaded.ScanOnce(now.AddSeconds(10));
            reloaded.ScanOnce(now.AddSeconds(14));
            Check("watch pending done fingerprint skips duplicate extraction",
                calls == before && WatchVolumes.Load(reloaded.Store).Entries.Count == 0
                && File.ReadAllText(reloaded.Store.LogPath).Contains("分卷组已处理过"),
                "calls=" + calls + " before=" + before + " entries=" + WatchVolumes.Load(reloaded.Store).Entries.Count
                + " log=" + File.ReadAllText(reloaded.Store.LogPath));
            // Stale pending entry cleanup.
            var stale = WatchVolumes.Load(reloaded.Store);
            stale.Entries.Add(new PendingVolumeEntry
            {
                Id = "stale", Dir = Path.Combine(root, "missing-dir-xyz"), First = Path.Combine(root, "missing-dir-xyz", "none.001"),
                Created = "t", Updated = "t", Reason = "x"
            });
            WatchVolumes.Save(reloaded.Store, stale);
            var reloaded2 = new WatchServiceCore(config, data, "", request => { calls++; return new ExtractionResult { Status = "ok", Success = true }; });
            reloaded2.ScanOnce(now.AddSeconds(15));
            Check("watch stale pending entries cleaned", WatchVolumes.Load(reloaded2.Store).Entries.Count == 0
                && File.ReadAllText(reloaded2.Store.LogPath).Contains("清理失效的分卷等待项"),
                "entries=" + WatchVolumes.Load(reloaded2.Store).Entries.Count + " log=" + File.ReadAllText(reloaded2.Store.LogPath));

            // Nested completed volume set: matching pending entry removed, members marked done,
            // fingerprint recorded and nested members cleaned through the injected recycle action.
            var nestedDir = WatchFolder(root, "pending-nested");
            var nestedOut = WatchFolder(root, "pending-nested-out");
            var nestedData = WatchFolder(root, "pending-nested-data");
            WatchZip(nestedDir, "outer.zip");
            foreach (var n in new[] { 1, 2, 3, 4, 5, 6, 7, 8 })
                File.Copy(WatchFixture(Path.Combine("split", "part.part" + n + ".rar")), Path.Combine(nestedOut, "part.part" + n + ".rar"));
            var nestedFirst = Path.Combine(nestedOut, "part.part1.rar");
            var nestedStore = new WatchStateStore(nestedData, new[] { nestedDir });
            var nestedSeedStore = WatchVolumes.Load(nestedStore);
            nestedSeedStore.Entries.Add(new PendingVolumeEntry
            {
                Id = "nested-pending", Dir = nestedOut, BaseName = "part", Format = "rar5", Kind = "rar5",
                First = nestedFirst, Members = new List<string> { nestedFirst },
                Sources = new List<string>(), Seed = nestedFirst, Created = "t", Updated = "t", Reason = "missing"
            });
            WatchVolumes.Save(nestedStore, nestedSeedStore);
            var nestedCleaned = new List<string>();
            var nestedCore = new WatchServiceCore(new ConfigSnapshot("", root,
                WatchIni(nestedDir, "watchAuto=1\r\nwatchSilent=1\r\ntargetDir=" + nestedOut)),
                nestedData, "", request =>
                {
                    var ok = new ExtractionResult { Status = "ok", Success = true };
                    var note = new CompletedVolumeNote
                    {
                        Report = ArchiveDetect.InspectSplit(nestedFirst),
                        Path = nestedFirst, Nested = true, Output = nestedOut
                    };
                    ok.CompletedVolumes.Add(note);
                    return ok;
                });
            nestedCore.RecycleAction = path => { nestedCleaned.Add(path); try { if (File.Exists(path)) File.Delete(path); } catch { } };
            nestedCore.ScanOnce(now);
            nestedCore.ScanOnce(now.AddSeconds(4));
            Check("watch nested completed volumes resolve pending and clean members",
                StateHasDone(nestedCore, nestedFirst) && WatchVolumes.Load(nestedCore.Store).Entries.Count == 0
                && WatchVolumes.Load(nestedCore.Store).Done.Count > 0
                && nestedCleaned.Count >= 8 && !File.Exists(nestedFirst)
                && File.ReadAllText(nestedCore.Store.LogPath).Contains("分卷已齐全并完成解压清理"),
                "cleaned=" + nestedCleaned.Count + " pending=" + WatchVolumes.Load(nestedCore.Store).Entries.Count
                + " done=" + WatchVolumes.Load(nestedCore.Store).Done.Count);
        }

        private static bool StateHasDone(WatchServiceCore core, string path)
        {
            WatchStateItem item;
            return core.LoadState().Items.TryGetValue(WatchStateStore.PathKey(path), out item) && item.Status == "done";
        }

        private static void WatchInProgressPipelineTests(string root)
        {
            var dummyExe = Path.Combine(root, "7z.exe");
            File.WriteAllText(dummyExe, "stub");
            var config = new ConfigSnapshot("", root, "[set]\r\ndelIntermediate=1\r\nnesting=1\r\nnestingMuilt=1\r\n");
            var lockName = @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N");
            var watchDir = WatchFolder(root, "pipeline-watch");
            var outDir = WatchFolder(root, "pipeline-out");
            var source = Path.Combine(watchDir, "outer.zip");
            File.WriteAllBytes(source, MinimalZipBytes());
            var recycled = new List<string>();
            var sawOuterMarked = false;
            var sawOuterRestoredForChild = false;
            var sawChildMarked = false;
            EngineRun engine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = inner.zip\nSize = 1\n---\nPath = final.txt\nSize = 1\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(args, "-o\"([^\"]+)\"");
                    var dir = m.Groups[1].Value;
                    Directory.CreateDirectory(dir);
                    if (args.Contains("outer.zip"))
                    {
                        sawOuterMarked = File.Exists(source + ".解压中") && !File.Exists(source);
                        File.WriteAllBytes(Path.Combine(dir, "inner.zip"), MinimalZipBytes());
                    }
                    else if (args.Contains("inner.zip"))
                    {
                        sawOuterRestoredForChild = File.Exists(source) && !File.Exists(source + ".解压中");
                        var innerPath = Path.Combine(outDir, "inner.zip");
                        sawChildMarked = File.Exists(innerPath + ".解压中") && !File.Exists(innerPath);
                        File.WriteAllText(Path.Combine(dir, "final.txt"), "final");
                    }
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var result = ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = config, SourcePath = source, OutputDir = outDir, SevenZipExe = dummyExe,
                    WatchMode = true, WatchInProgressMark = true, Nesting = true, NestingMuilt = true,
                    DeleteIntermediate = true, Layout = "smart"
                }
            }, true, path => { recycled.Add(path); try { if (File.Exists(path)) File.Delete(path); } catch { } }, engine, lockName).Single();
            Check("watch pipeline marks outer then child and restores current layer",
                result.Success && sawOuterMarked && sawOuterRestoredForChild && sawChildMarked
                && File.Exists(source) && !File.Exists(source + ".解压中")
                && File.Exists(Path.Combine(outDir, "final.txt"))
                && !Directory.GetFiles(watchDir, "*.解压中").Any() && !Directory.GetFiles(outDir, "*.解压中").Any(),
                "success=" + result.Success + " outer=" + sawOuterMarked + " outerRestored=" + sawOuterRestoredForChild
                + " child=" + sawChildMarked + " errors=" + string.Join("|", result.Errors.Select(e => e.Message).ToArray()));
            Check("watch pipeline recycled nested intermediate with original name",
                recycled.Any(p => p.EndsWith("inner.zip", StringComparison.OrdinalIgnoreCase) && !p.EndsWith(".解压中", StringComparison.OrdinalIgnoreCase)),
                string.Join("|", recycled.ToArray()));

            // Failure restores original name and leaves no residue.
            var failDir = WatchFolder(root, "pipeline-fail");
            var failSource = Path.Combine(failDir, "broken.zip");
            File.WriteAllBytes(failSource, MinimalZipBytes());
            var failSawMarked = false;
            EngineRun failEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = a.txt\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    failSawMarked = File.Exists(failSource + ".解压中") && !File.Exists(failSource);
                    return new SevenZipRunResult { Started = true, ExitCode = 2, Diagnostics = "ERROR: Can not open the file as archive" };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var failResult = ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = config, SourcePath = failSource, OutputDir = WatchFolder(root, "pipeline-fail-out"),
                    SevenZipExe = dummyExe, WatchMode = true, WatchInProgressMark = true, Layout = "smart"
                }
            }, true, path => { }, failEngine, @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N")).Single();
            Check("watch pipeline failure restores source and removes marker",
                failSawMarked && !failResult.Success && File.Exists(failSource) && !File.Exists(failSource + ".解压中")
                && !Directory.GetFiles(failDir, "*.解压中").Any());

            // Cancellation restores original name.
            var cancelDir = WatchFolder(root, "pipeline-cancel");
            var cancelSource = Path.Combine(cancelDir, "cancel.zip");
            File.WriteAllBytes(cancelSource, MinimalZipBytes());
            var cancelSawMarked = false;
            EngineRun cancelEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = a.txt\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    cancelSawMarked = File.Exists(cancelSource + ".解压中") && !File.Exists(cancelSource);
                    return new SevenZipRunResult { Started = true, Cancelled = true, ExitCode = 255 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var cancelResult = ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = config, SourcePath = cancelSource, OutputDir = WatchFolder(root, "pipeline-cancel-out"),
                    SevenZipExe = dummyExe, WatchMode = true, WatchInProgressMark = true, Layout = "smart"
                }
            }, true, path => { }, cancelEngine, @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N")).Single();
            Check("watch pipeline cancellation restores source",
                cancelSawMarked && cancelResult.Cancelled && File.Exists(cancelSource) && !File.Exists(cancelSource + ".解压中"));

            // watchInProgressMark off and normal CLI requests never rename.
            var plainDir = WatchFolder(root, "pipeline-plain");
            var plainSource = Path.Combine(plainDir, "plain.zip");
            File.WriteAllBytes(plainSource, MinimalZipBytes());
            var sawSuffix = false;
            EngineRun plainEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = a.txt\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    if (File.Exists(plainSource + ".解压中") || !File.Exists(plainSource)) sawSuffix = true;
                    var m = System.Text.RegularExpressions.Regex.Match(args, "-o\"([^\"]+)\"");
                    Directory.CreateDirectory(m.Groups[1].Value);
                    File.WriteAllText(Path.Combine(m.Groups[1].Value, "a.txt"), "x");
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = config, SourcePath = plainSource, OutputDir = WatchFolder(root, "pipeline-plain-out1"),
                    SevenZipExe = dummyExe, WatchMode = true, WatchInProgressMark = false, Layout = "smart"
                }
            }, true, path => { }, plainEngine, @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N"));
            var plainCheck1 = !sawSuffix && File.Exists(plainSource);
            sawSuffix = false;
            ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = config, SourcePath = plainSource, OutputDir = WatchFolder(root, "pipeline-plain-out2"),
                    SevenZipExe = dummyExe, WatchMode = false, WatchInProgressMark = false, Layout = "smart"
                }
            }, true, path => { }, plainEngine, @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N"));
            Check("watch pipeline does not rename when mark disabled or normal CLI", plainCheck1 && !sawSuffix);

            // Volume group members are never renamed (rename would break 7-Zip volume numbering).
            var volDir = WatchFolder(root, "pipeline-vol");
            foreach (var name in new[] { "part.part1.rar", "part.part2.rar", "part.part3.rar", "part.part4.rar",
                "part.part5.rar", "part.part6.rar", "part.part7.rar", "part.part8.rar" })
                File.Copy(WatchFixture(Path.Combine("split", name)), Path.Combine(volDir, name));
            var volSource = Path.Combine(volDir, "part.part1.rar");
            var volSuffixSeen = false;
            EngineRun volEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = a.txt\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    if (Directory.GetFiles(volDir, "*.解压中").Length > 0) volSuffixSeen = true;
                    return new SevenZipRunResult { Started = true, ExitCode = 2, Diagnostics = "ERROR: Can not open the file as archive" };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = config, SourcePath = volSource,
                    SelectedSources = Directory.GetFiles(volDir).ToList(),
                    OutputDir = WatchFolder(root, "pipeline-vol-out"), SevenZipExe = dummyExe,
                    WatchMode = true, WatchInProgressMark = true, Layout = "smart"
                }
            }, true, path => { }, volEngine, @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N"));
            Check("watch pipeline never renames split volume members", !volSuffixSeen && File.Exists(volSource));

            // delSource deletes the restored source (not a .解压中 file) through the recycle hook.
            var delDir = WatchFolder(root, "pipeline-del");
            var delOut = WatchFolder(root, "pipeline-del-out");
            var delSource = Path.Combine(delDir, "del.zip");
            File.WriteAllBytes(delSource, MinimalZipBytes());
            var delRecycled = new List<string>();
            EngineRun delEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = a.txt\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(args, "-o\"([^\"]+)\"");
                    Directory.CreateDirectory(m.Groups[1].Value);
                    File.WriteAllText(Path.Combine(m.Groups[1].Value, "a.txt"), "x");
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var delResult = ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = config, SourcePath = delSource, OutputDir = delOut, SevenZipExe = dummyExe,
                    WatchMode = true, WatchInProgressMark = true, DelSource = true, Layout = "smart"
                }
            }, true, path => { delRecycled.Add(path); try { if (File.Exists(path)) File.Delete(path); } catch { } },
                delEngine, @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N")).Single();
            Check("watch pipeline delSource recycles restored original",
                delResult.Success && !File.Exists(delSource) && !Directory.GetFiles(delDir, "*.解压中").Any()
                && delRecycled.Any(p => string.Equals(p, delSource, StringComparison.OrdinalIgnoreCase)),
                string.Join("|", delRecycled.ToArray()));

            // Nested output with the same name as the inner archive restores to a unique name and is recycled.
            var collisionDir = WatchFolder(root, "pipeline-collision");
            var collisionOut = WatchFolder(root, "pipeline-collision-out");
            var collisionSource = Path.Combine(collisionDir, "outer.zip");
            File.WriteAllBytes(collisionSource, MinimalZipBytes());
            var collisionRecycled = new List<string>();
            EngineRun collisionEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = b.zip\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(args, "-o\"([^\"]+)\"");
                    var dir = m.Groups[1].Value;
                    Directory.CreateDirectory(dir);
                    if (args.Contains("outer.zip"))
                    {
                        File.WriteAllBytes(Path.Combine(dir, "b.zip"), MinimalZipBytes());
                        File.WriteAllText(Path.Combine(dir, "readme.txt"), "x");
                    }
                    else
                    {
                        var folder = Path.Combine(dir, "b.zip");
                        Directory.CreateDirectory(folder);
                        File.WriteAllText(Path.Combine(folder, "plain.txt"), "content");
                        File.WriteAllText(Path.Combine(folder, "second.txt"), "content");
                    }
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var collisionResult = ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = config, SourcePath = collisionSource, OutputDir = collisionOut, SevenZipExe = dummyExe,
                    WatchMode = true, WatchInProgressMark = true, Nesting = true, NestingMuilt = true,
                    DeleteIntermediate = true, Layout = "smart"
                }
            }, true, path => { collisionRecycled.Add(path); try { if (File.Exists(path)) File.Delete(path); } catch { } },
                collisionEngine, @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N")).Single();
            Check("watch pipeline nested collision numbers output and cleans intermediate",
                collisionResult.Success && Directory.Exists(Path.Combine(collisionOut, "b.zip_1"))
                && File.Exists(Path.Combine(collisionOut, "b.zip_1", "plain.txt"))
                && !File.Exists(Path.Combine(collisionOut, "b.zip"))
                && !Directory.Exists(Path.Combine(collisionOut, "b.zip.解压中"))
                && !File.Exists(Path.Combine(collisionOut, "b_1.zip"))
                && collisionRecycled.Any(p => p.EndsWith("b.zip", StringComparison.OrdinalIgnoreCase)),
                "recycled=" + string.Join("|", collisionRecycled.ToArray())
                + " files=" + string.Join("|", Directory.GetFileSystemEntries(collisionOut)));

            // Single-stream output naming ignores the temporary .解压中 suffix:
            // sample.bz2 must decompress to "sample", not back to the source name "sample.bz2".
            var singleDir = WatchFolder(root, "pipeline-single-stream");
            var singleSource = Path.Combine(singleDir, "sample.bz2");
            File.WriteAllBytes(singleSource, new byte[] { 0x42, 0x5A, 0x68, 0x39, 1, 2, 3, 4 });
            EngineRun singleEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = sample\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(args, "-o\"([^\"]+)\"");
                    var dir = m.Groups[1].Value;
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "sample.bz2"), "raw-bzip2-content");
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var singleResult = ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = config, SourcePath = singleSource, OutputDir = singleDir, SevenZipExe = dummyExe,
                    WatchMode = true, WatchInProgressMark = true, Layout = "smart"
                }
            }, true, path => { }, singleEngine, @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N")).Single();
            Check("watch pipeline single-stream output uses unmarked name",
                singleResult.Success && File.Exists(Path.Combine(singleDir, "sample"))
                && !File.Exists(Path.Combine(singleDir, "sample_1.bz2"))
                && File.Exists(singleSource)
                && File.ReadAllText(Path.Combine(singleDir, "sample")) == "raw-bzip2-content",
                "files=" + string.Join("|", Directory.GetFileSystemEntries(singleDir).Select(Path.GetFileName))
                + " errors=" + string.Join("|", singleResult.Errors.Select(e => e.Message)));

            // Publishing must treat the marked source's original name as occupied, so an
            // extracted item with the same name gets numbered instead of replacing the source.
            var reserveDir = WatchFolder(root, "pipeline-reserve-origin");
            var reserveSource = Path.Combine(reserveDir, "outer.zip");
            var reserveOriginal = MinimalZipBytes();
            File.WriteAllBytes(reserveSource, reserveOriginal);
            EngineRun reserveEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = outer.zip\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(args, "-o\"([^\"]+)\"");
                    var dir = m.Groups[1].Value;
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "outer.zip"), "inner-product");
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var reserveResult = ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = config, SourcePath = reserveSource, OutputDir = reserveDir, SevenZipExe = dummyExe,
                    WatchMode = true, WatchInProgressMark = true, Layout = "smart"
                }
            }, true, path => { }, reserveEngine, @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N")).Single();
            Check("watch pipeline collision numbering reserves marked source name",
                reserveResult.Success && File.Exists(reserveSource)
                && File.ReadAllBytes(reserveSource).SequenceEqual(reserveOriginal)
                && File.Exists(Path.Combine(reserveDir, "outer_1.zip"))
                && File.ReadAllText(Path.Combine(reserveDir, "outer_1.zip")) == "inner-product"
                && !File.Exists(Path.Combine(reserveDir, "outer_1.zip.解压中")),
                "files=" + string.Join("|", Directory.GetFileSystemEntries(reserveDir).Select(Path.GetFileName))
                + " outputs=" + string.Join("|", reserveResult.Outputs.Select(Path.GetFileName))
                + " errors=" + string.Join("|", reserveResult.Errors.Select(e => e.Message)));

            // A nested restored collision target that survives a failing task is cleaned up
            // instead of remaining as an untracked sibling archive for the next scan.
            var leakDir = WatchFolder(root, "pipeline-restored-leak");
            var leakSource = Path.Combine(leakDir, "outer.zip");
            File.WriteAllBytes(leakSource, MinimalZipBytes());
            var leakRecycled = new List<string>();
            EngineRun leakEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = b.zip\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(args, "-o\"([^\"]+)\"");
                    var dir = m.Groups[1].Value;
                    Directory.CreateDirectory(dir);
                    if (args.Contains("outer.zip"))
                    {
                        File.WriteAllBytes(Path.Combine(dir, "b.zip"), MinimalZipBytes());
                        return new SevenZipRunResult { Started = true, ExitCode = 0 };
                    }
                    // Simulate an external file occupying the nested original while it is marked.
                    File.WriteAllText(Path.Combine(leakDir, "b.zip"), "external-occupier");
                    File.WriteAllText(Path.Combine(dir, "blocked.txt"), "x");
                    return new SevenZipRunResult { Started = true, ExitCode = 2, Diagnostics = "ERROR: Wrong password?" };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var leakResult = ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = config, SourcePath = leakSource, OutputDir = leakDir, SevenZipExe = dummyExe,
                    WatchMode = true, WatchInProgressMark = true, Nesting = true, NestingMuilt = true,
                    DeleteIntermediate = true, Layout = "smart"
                }
            }, true, path => { leakRecycled.Add(path); try { if (File.Exists(path)) File.Delete(path); } catch { } },
                leakEngine, @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N")).Single();
            Check("watch pipeline cleans nested restored collision target on failure",
                !leakResult.Success && File.Exists(Path.Combine(leakDir, "b.zip"))
                && File.ReadAllText(Path.Combine(leakDir, "b.zip")) == "external-occupier"
                && !File.Exists(Path.Combine(leakDir, "b_1.zip"))
                && !File.Exists(Path.Combine(leakDir, "b.zip.解压中"))
                && leakRecycled.Any(p => p.EndsWith("b_1.zip", StringComparison.OrdinalIgnoreCase)),
                "recycled=" + string.Join("|", leakRecycled.ToArray())
                + " files=" + string.Join("|", Directory.GetFileSystemEntries(leakDir).Select(Path.GetFileName))
                + " owned=" + string.Join("|", leakResult.WatchOwnedPaths.Select(Path.GetFileName))
                + " errors=" + string.Join("|", leakResult.Errors.Select(e => e.Message)));

            // Root source restored to a collision sibling must be reported as task-owned so
            // the watch state can register it, and RememberOutputs rejects roots/ancestors/missing paths.
            var rootExtDir = WatchFolder(root, "pipeline-root-external");
            var rootExtSource = Path.Combine(rootExtDir, "orig.zip");
            File.WriteAllBytes(rootExtSource, MinimalZipBytes());
            EngineRun rootExtEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = a.txt\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(args, "-o\"([^\"]+)\"");
                    var dir = m.Groups[1].Value;
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "a.txt"), "ok");
                    // External recreation of the original name during extraction.
                    File.WriteAllText(rootExtSource, "external-original");
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var rootExtResult = ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = config, SourcePath = rootExtSource, OutputDir = rootExtDir, SevenZipExe = dummyExe,
                    WatchMode = true, WatchInProgressMark = true, Layout = "smart"
                }
            }, true, path => { }, rootExtEngine, @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N")).Single();
            var rootSibling = Path.Combine(rootExtDir, "orig_1.zip");
            Check("watch pipeline root restored sibling is reported as task-owned",
                File.Exists(rootSibling) && rootExtResult.WatchOwnedPaths.Any(p => OutputCommit.Same(p, rootSibling))
                && File.ReadAllText(rootExtSource) == "external-original",
                "owned=" + string.Join("|", rootExtResult.WatchOwnedPaths.Select(Path.GetFileName))
                + " files=" + string.Join("|", Directory.GetFileSystemEntries(rootExtDir).Select(Path.GetFileName)));

            // RememberOutputs ignores missing paths and watch roots/ancestors, and remembers owned paths.
            var guardDir = WatchFolder(root, "output-guard");
            var guardData = WatchFolder(root, "output-guard-data");
            var guardSource = WatchZip(guardDir, "guard-source.zip");
            var guardOwned = Path.Combine(guardDir, "owned.txt");
            File.WriteAllText(guardOwned, "owned");
            var guardCore = new WatchServiceCore(new ConfigSnapshot("", root, WatchIni(guardDir, "watchAuto=1")), guardData, "",
                request =>
                {
                    var ownedResult = new ExtractionResult { Status = "failed" };
                    ownedResult.Errors.Add(new ExtractionIssue { Message = "fixture failure" });
                    ownedResult.WatchOwnedPaths.Add(guardOwned);
                    ownedResult.WatchOwnedPaths.Add(Path.Combine(guardDir, "missing.txt"));
                    ownedResult.WatchOwnedPaths.Add(guardDir);
                    ownedResult.WatchOwnedPaths.Add(root);
                    return ownedResult;
                });
            var guardNow = DateTime.Now;
            guardCore.ScanOnce(guardNow);
            guardCore.ScanOnce(guardNow.AddSeconds(4));
            var guardState = guardCore.LoadState();
            Check("watch outputs remember owned paths and reject missing/root/ancestor",
                guardState.Outputs.ContainsKey(WatchStateStore.PathKey(guardOwned))
                && !guardState.Outputs.ContainsKey(WatchStateStore.PathKey(Path.Combine(guardDir, "missing.txt")))
                && !guardState.Outputs.ContainsKey(WatchStateStore.PathKey(guardDir))
                && !guardState.Outputs.ContainsKey(WatchStateStore.PathKey(root)),
                "outputs=" + string.Join("|", guardState.Outputs.Values.Select(o => Path.GetFileName(o.Path)).ToArray()));
        }

        private static void DeleteSandboxPath(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                else if (Directory.Exists(path)) Directory.Delete(path, true);
            }
            catch { }
        }

        private static byte[] EmbeddedZipWithFolder(string folder, params string[] names)
        {
            using (var stream = new MemoryStream())
            {
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
                {
                    foreach (var name in names)
                    {
                        var entry = zip.CreateEntry(folder + "/" + name);
                        using (var writer = new StreamWriter(entry.Open()))
                            writer.Write("content-" + name);
                    }
                }
                return stream.ToArray();
            }
        }

        private static void WatchSameNameFolderLayoutTests(string root)
        {
            var dummyExe = Path.Combine(root, "same-name-stub-7z.exe");
            File.WriteAllText(dummyExe, "stub");
            var config = new ConfigSnapshot("", root,
                "[set]\r\nextractToSameNameFolder=0\r\nnesting=1\r\nnestingMuilt=1\r\ndelIntermediate=1\r\ndelSource=0\r\n");
            var delete = new Action<string>(path =>
            {
                DeleteSandboxPath(path);
            });
            EngineRun simpleEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = C5817.mp4\nSize = 11\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var m = Regex.Match(args, "-o\"([^\"]+)\"");
                    var dir = m.Groups[1].Value;
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "C5817.mp4"), "video-bytes");
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };

            // 1. ExtractionService smart layout in watch mode: single-file archive into a
            // target that already has a same-name folder and same-name file must produce the
            // numbered file without touching the old folder or old file.
            var watchOut = WatchFolder(root, "same-name-layout-out");
            var oldFolder = Path.Combine(watchOut, "C5817");
            Directory.CreateDirectory(Path.Combine(oldFolder, "sub"));
            File.WriteAllText(Path.Combine(oldFolder, "old.txt"), "old");
            File.WriteAllText(Path.Combine(oldFolder, "sub", "old2.txt"), "old2");
            var oldFile = Path.Combine(watchOut, "C5817.mp4");
            File.WriteAllText(oldFile, "existing-video");
            var layoutDir = WatchFolder(root, "same-name-layout-src");
            var layoutSource = Path.Combine(layoutDir, "C5817_0103_012250.zip");
            File.WriteAllBytes(layoutSource, MinimalZipBytes());
            var watchResult = ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = config, SourcePath = layoutSource, OutputDir = watchOut, SevenZipExe = dummyExe,
                    Layout = "smart", Nesting = true, NestingMuilt = true, DeleteIntermediate = true,
                    WatchMode = true, WatchInProgressMark = true, DelSource = false
                }
            }, true, delete, simpleEngine, @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N")).Single();
            var numbered = Path.Combine(watchOut, "C5817_1.mp4");
            Check("watch smart layout single-file zip numbers conflict and keeps old folder/file",
                watchResult.Success && File.Exists(numbered) && File.ReadAllText(numbered) == "video-bytes"
                && File.Exists(oldFile) && File.ReadAllText(oldFile) == "existing-video"
                && File.ReadAllText(Path.Combine(oldFolder, "old.txt")) == "old"
                && File.ReadAllText(Path.Combine(oldFolder, "sub", "old2.txt")) == "old2"
                && watchResult.LocalOutputs.Count == 1 && OutputCommit.Same(watchResult.LocalOutputs[0], numbered)
                && !watchResult.Outputs.Any(p => OutputCommit.Same(p, oldFolder) || OutputCommit.Same(p, oldFile))
                && !File.Exists(layoutSource + ".解压中") && File.Exists(layoutSource),
                "outputs=" + string.Join("|", watchResult.Outputs.Select(Path.GetFileName).ToArray())
                + " errors=" + string.Join("|", watchResult.Errors.Select(e => e.Message).ToArray()));

            // Same semantics for CLI/right-click requests (no watch marking).
            var cliOut = WatchFolder(root, "same-name-cli-out");
            var cliOldFolder = Path.Combine(cliOut, "C5817");
            Directory.CreateDirectory(cliOldFolder);
            File.WriteAllText(Path.Combine(cliOldFolder, "old.txt"), "old");
            var cliOldFile = Path.Combine(cliOut, "C5817.mp4");
            File.WriteAllText(cliOldFile, "existing-video");
            var cliSource = Path.Combine(layoutDir, "C5817_0103_012251.zip");
            File.WriteAllBytes(cliSource, MinimalZipBytes());
            var cliResult = ExtractionService.ExtractBatch(new[]
            {
                new ExtractionRequest
                {
                    Config = config, SourcePath = cliSource, OutputDir = cliOut, SevenZipExe = dummyExe,
                    Layout = "smart", Nesting = true, NestingMuilt = true, DeleteIntermediate = true,
                    WatchMode = false, WatchInProgressMark = false, DelSource = false
                }
            }, true, delete, simpleEngine, @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N")).Single();
            Check("cli smart layout single-file zip numbers conflict without watch marking",
                cliResult.Success && File.Exists(Path.Combine(cliOut, "C5817_1.mp4"))
                && File.ReadAllText(Path.Combine(cliOut, "C5817_1.mp4")) == "video-bytes"
                && File.ReadAllText(cliOldFile) == "existing-video"
                && File.ReadAllText(Path.Combine(cliOldFolder, "old.txt")) == "old"
                && File.Exists(cliSource) && !File.Exists(cliSource + ".解压中")
                && !cliResult.Outputs.Any(p => OutputCommit.Same(p, cliOldFolder) || OutputCommit.Same(p, cliOldFile)),
                "outputs=" + string.Join("|", cliResult.Outputs.Select(Path.GetFileName).ToArray()));

            // 2. Watch service records/notifications/state must point at the real numbered file
            // and must not register the pre-existing same-name folder or file as this task's output.
            var wDir = WatchFolder(root, "same-name-watch");
            var wData = WatchFolder(root, "same-name-watch-data");
            var wOldFolder = Path.Combine(wDir, "C5817");
            Directory.CreateDirectory(Path.Combine(wOldFolder, "sub"));
            File.WriteAllText(Path.Combine(wOldFolder, "old.txt"), "old");
            var wOldFile = Path.Combine(wDir, "C5817.mp4");
            File.WriteAllText(wOldFile, "existing-video");
            var wSource = Path.Combine(wDir, "C5817_0103_012250.zip");
            File.WriteAllBytes(wSource, MinimalZipBytes());
            var wConfig = new ConfigSnapshot("", root, WatchIni(wDir,
                "watchAuto=1\r\nwatchSilent=1\r\nwatchNotifyEnabled=1\r\nwatchNotifyExtractDone=1\r\n"
                + "targetDir=" + wDir + "\r\nextractToSameNameFolder=0\r\nnesting=1\r\nnestingMuilt=1\r\n"
                + "delIntermediate=1\r\ndelSource=0"));
            var wLock = @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N");
            var wNotice = new List<WatchNotification>();
            var wCore = new WatchServiceCore(wConfig, wData, dummyExe, request =>
                ExtractionService.ExtractBatch(new[] { request }, true, delete, simpleEngine, wLock).Single());
            wCore.Notification += wNotice.Add;
            var wNow = new DateTime(2026, 1, 2, 0, 0, 0);
            wCore.ScanOnce(wNow);
            var wScan = wCore.ScanOnce(wNow.AddSeconds(4));
            var wOutput = Path.Combine(wDir, "C5817_1.mp4");
            var wRecord = WatchStateStore.ParseRecordLine(File.ReadAllLines(wCore.Store.RecordsPath, Encoding.UTF8)
                .FirstOrDefault(l => l.StartsWith("record\t", StringComparison.Ordinal)));
            var wState = wCore.LoadState();
            var wDone = wNotice.FirstOrDefault(n => n.Kind == "done");
            var wClick = WatchNotificationClick.Resolve(wDone);
            Check("watch records/notifies real numbered product and ignores old same-name folder",
                wScan.Processed.Contains(wSource)
                && File.Exists(wOutput) && File.ReadAllText(wOutput) == "video-bytes"
                && File.ReadAllText(wOldFile) == "existing-video"
                && File.ReadAllText(Path.Combine(wOldFolder, "old.txt")) == "old"
                && wRecord != null && OutputCommit.Same(wRecord.Output, wOutput)
                && wDone != null && wDone.Success && OutputCommit.Same(wDone.OutputPath, wOutput)
                && wClick.OpensLocation && OutputCommit.Same(wClick.SelectFile, wOutput)
                && wState.Outputs.ContainsKey(WatchStateStore.PathKey(wOutput))
                && !wState.Outputs.ContainsKey(WatchStateStore.PathKey(wOldFolder))
                && !wState.Outputs.ContainsKey(WatchStateStore.PathKey(wOldFile))
                && !wState.Outputs.Keys.Any(k => k.StartsWith(WatchStateStore.PathKey(wOldFolder) + "\\", StringComparison.OrdinalIgnoreCase)),
                "record=" + (wRecord == null ? "null" : wRecord.Output)
                + " outputs=" + string.Join("|", wState.Outputs.Values.Select(o => Path.GetFileName(o.Path)).ToArray()));

            // 3. Polyglot MP4+ZIP single-file product keeps its user-facing carrier file while
            // the embedded archive still expands and its own same-name folder is numbered safely.
            var polyDir = WatchFolder(root, "same-name-poly");
            var polyData = WatchFolder(root, "same-name-poly-data");
            var polyOldFolder = Path.Combine(polyDir, "C5817");
            Directory.CreateDirectory(polyOldFolder);
            File.WriteAllText(Path.Combine(polyOldFolder, "old.txt"), "old");
            var polyOldFile = Path.Combine(polyDir, "C5817.mp4");
            File.WriteAllText(polyOldFile, "existing-video");
            var embedded = EmbeddedZipWithFolder("C5817", "game1.txt", "game2.txt");
            var polyglot = new byte[4096 + embedded.Length];
            Encoding.ASCII.GetBytes("ftypisom").CopyTo(polyglot, 0);
            Buffer.BlockCopy(embedded, 0, polyglot, 4096, embedded.Length);
            var polySource = Path.Combine(polyDir, "C5817_0103_012250.zip");
            File.WriteAllBytes(polySource, MinimalZipBytes());
            EngineRun polyEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult
                    {
                        Started = true, ExitCode = 0,
                        Output = args.Contains("C5817_0103_012250.zip")
                            ? "Path = C5817.mp4\nSize = " + polyglot.Length + "\n"
                            : "Path = C5817/game1.txt\nPath = C5817/game2.txt\n"
                    };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var m = Regex.Match(args, "-o\"([^\"]+)\"");
                    var dir = m.Groups[1].Value;
                    Directory.CreateDirectory(dir);
                    if (args.Contains("C5817_0103_012250.zip"))
                        File.WriteAllBytes(Path.Combine(dir, "C5817.mp4"), polyglot);
                    else
                    {
                        Directory.CreateDirectory(Path.Combine(dir, "C5817"));
                        File.WriteAllText(Path.Combine(dir, "C5817", "game1.txt"), "content-game1.txt");
                        File.WriteAllText(Path.Combine(dir, "C5817", "game2.txt"), "content-game2.txt");
                    }
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var pConfig = new ConfigSnapshot("", root, WatchIni(polyDir,
                "watchAuto=1\r\nwatchSilent=1\r\nwatchNotifyEnabled=1\r\nwatchNotifyExtractDone=1\r\n"
                + "targetDir=" + polyDir + "\r\nextractToSameNameFolder=0\r\nnesting=1\r\nnestingMuilt=1\r\n"
                + "embeddedAuto=1\r\ndelIntermediate=1\r\ndelSource=0"));
            var pLock = @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N");
            var pRecycled = new List<string>();
            Action<string> pDelete = path =>
            {
                pRecycled.Add(Path.GetFullPath(path));
                DeleteSandboxPath(path);
            };
            var pNotices = new List<WatchNotification>();
            var pCore = new WatchServiceCore(pConfig, polyData, dummyExe, request =>
                ExtractionService.ExtractBatch(new[] { request }, true, pDelete, polyEngine, pLock).Single());
            pCore.Notification += pNotices.Add;
            pCore.ScanOnce(wNow);
            var pScan = pCore.ScanOnce(wNow.AddSeconds(4));
            var pCarrier = Path.Combine(polyDir, "C5817_1.mp4");
            var pFolder = Path.Combine(polyDir, "C5817_1");
            var pRecord = WatchStateStore.ParseRecordLine(File.ReadAllLines(pCore.Store.RecordsPath, Encoding.UTF8)
                .FirstOrDefault(l => l.StartsWith("record\t", StringComparison.Ordinal)));
            var pState = pCore.LoadState();
            var pDone = pNotices.FirstOrDefault(n => n.Kind == "done");
            var pClick = WatchNotificationClick.Resolve(pDone);
            Check("watch polyglot keeps carrier product, numbers extracted folder, ignores old folder",
                pScan.Processed.Contains(polySource)
                && File.Exists(pCarrier) && File.ReadAllBytes(pCarrier).SequenceEqual(polyglot)
                && File.Exists(Path.Combine(pFolder, "game1.txt")) && File.Exists(Path.Combine(pFolder, "game2.txt"))
                && File.ReadAllText(polyOldFile) == "existing-video"
                && File.ReadAllText(Path.Combine(polyOldFolder, "old.txt")) == "old"
                && pRecord != null && OutputCommit.Same(pRecord.Output, pCarrier)
                && pDone != null && pDone.Success && OutputCommit.Same(pDone.OutputPath, pCarrier)
                && pClick.OpensLocation && OutputCommit.Same(pClick.SelectFile, pCarrier)
                && !pRecycled.Any(p => OutputCommit.Same(p, pCarrier) || p.EndsWith("C5817_1.mp4", StringComparison.OrdinalIgnoreCase))
                && pState.Outputs.ContainsKey(WatchStateStore.PathKey(pCarrier))
                && pState.Outputs.ContainsKey(WatchStateStore.PathKey(pFolder))
                && !pState.Outputs.ContainsKey(WatchStateStore.PathKey(polyOldFolder))
                && !pState.Outputs.ContainsKey(WatchStateStore.PathKey(polyOldFile))
                && !pState.Outputs.Keys.Any(k => k.StartsWith(WatchStateStore.PathKey(polyOldFolder) + "\\", StringComparison.OrdinalIgnoreCase)),
                "record=" + (pRecord == null ? "null" : pRecord.Output)
                + " recycled=" + string.Join("|", pRecycled.Select(Path.GetFileName).ToArray())
                + " outputs=" + string.Join("|", pState.Outputs.Values.Select(o => Path.GetFileName(o.Path)).ToArray()));
        }

        private static TaskLogEntry ReadLastTaskLog(string appDir)
        {
            var logPath = Path.Combine(appDir, "ArcFlow.log");
            if (!File.Exists(logPath)) return null;
            var blocks = TaskLogWriter.SplitBlocks(File.ReadAllText(logPath, Encoding.UTF8));
            return blocks.Length == 0 ? null : TaskLog.Parse(blocks[blocks.Length - 1]);
        }

        private static WatchServiceCore WatchTaskLogCore(string appDir, string dataDir, string watchDir,
            string options, string dummyExe, EngineRun engine, Action<string> recycle)
        {
            Directory.CreateDirectory(appDir);
            Directory.CreateDirectory(watchDir);
            var ini = WatchIni(watchDir,
                "watchAuto=1\r\nwatchSilent=1\r\nwatchNotifyEnabled=0\r\ntargetDir=" + watchDir + "\r\n"
                + "extractToSameNameFolder=0\r\nextractPrecheck=0\r\nmojibakeFix=0\r\n"
                + "winrarFallback=0\r\nbsdtarFallback=0\r\nautoUpdate=0\r\nresultNotify=0\r\n"
                + "delSource=0\r\ndelWhenHasPass=0\r\n" + options);
            var config = new ConfigSnapshot("", appDir, ini);
            var lockName = @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N");
            return new WatchServiceCore(config, dataDir, dummyExe, request =>
                ExtractionService.ExtractBatch(new[] { request }, true, recycle, engine, lockName).Single());
        }

        private static void WatchTaskLogTests(string root)
        {
            var dummyExe = Path.Combine(root, "watch-tasklog-7z.exe");
            File.WriteAllText(dummyExe, "stub");
            var t0 = new DateTime(2026, 1, 2, 0, 0, 0);
            Action<string> delete = DeleteSandboxPath;

            // 1. Success: one task log entry with original source, real product, stages and
            // watch options; repeated scans do not add duplicates and no .解压中 path leaks.
            var okApp = WatchFolder(root, "tasklog-ok-app");
            var okWatch = WatchFolder(root, "tasklog-ok-watch");
            File.WriteAllBytes(Path.Combine(okWatch, "sample.zip"), MinimalZipBytes());
            EngineRun okEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = a.txt\nSize = 2\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var dir = Regex.Match(args, "-o\"([^\"]+)\"").Groups[1].Value;
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "a.txt"), "ok");
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var okSrc = Path.Combine(okWatch, "sample.zip");
            var okCore = WatchTaskLogCore(okApp, Path.Combine(root, "tasklog-ok-data"), okWatch, "nesting=0\r\nnestingMuilt=0\r\n", dummyExe, okEngine, delete);
            okCore.ScanOnce(t0);
            okCore.ScanOnce(t0.AddSeconds(4));
            okCore.ScanOnce(t0.AddSeconds(9));
            okCore.ScanOnce(t0.AddSeconds(13));
            var okEntry = ReadLastTaskLog(okApp);
            var okText = File.Exists(Path.Combine(okApp, "ArcFlow.log")) ? File.ReadAllText(Path.Combine(okApp, "ArcFlow.log"), Encoding.UTF8) : "";
            Check("watch task log success entry fields, stages and options",
                okEntry != null && okEntry.Action == "x" && okEntry.Result == "成功"
                && OutputCommit.Same(okEntry.File, okSrc)
                && okEntry.Sources.Count == 1 && OutputCommit.Same(okEntry.Sources[0], okSrc)
                && okEntry.Outputs.Any(p => p.EndsWith("a.txt", StringComparison.OrdinalIgnoreCase) && File.Exists(p))
                && okEntry.Options.Contains("--notify=off") && okEntry.Options.Contains("--open-folder=off")
                && okEntry.Stages.Any(s => s.Name == "准备解压") && okEntry.Stages.Any(s => s.Name == "读取压缩包")
                && okEntry.Stages.All(s => s.StartMs >= 0 && s.DurMs >= 0)
                && okText.IndexOf(".解压中", StringComparison.Ordinal) < 0
                && TaskLogWriter.SplitBlocks(okText).Length == 1
                && okEntry.Steps.Any(s => s.StartsWith("监视结果: 已解压", StringComparison.Ordinal)),
                "entry=" + (okEntry == null ? "null" : okEntry.Result + " file=" + okEntry.File + " outputs=" + string.Join("|", okEntry.Outputs.ToArray())
                    + " stages=" + okEntry.Stages.Count + " steps=" + string.Join("|", okEntry.Steps.Take(4).ToArray())));

            // 2. Failure: one entry with failure reason, no duplicate on repeated scans, no marker path.
            var failApp = WatchFolder(root, "tasklog-fail-app");
            var failWatch = WatchFolder(root, "tasklog-fail-watch");
            File.WriteAllBytes(Path.Combine(failWatch, "broken.zip"), MinimalZipBytes());
            EngineRun failEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = a.txt\nSize = 2\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 2, Diagnostics = "ERROR: Can not open the file as archive" };
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var failSrc = Path.Combine(failWatch, "broken.zip");
            var failCore = WatchTaskLogCore(failApp, Path.Combine(root, "tasklog-fail-data"), failWatch, "nesting=0\r\nnestingMuilt=0\r\n", dummyExe, failEngine, delete);
            failCore.ScanOnce(t0);
            failCore.ScanOnce(t0.AddSeconds(4));
            failCore.ScanOnce(t0.AddSeconds(9));
            var failEntry = ReadLastTaskLog(failApp);
            var failText = File.Exists(Path.Combine(failApp, "ArcFlow.log")) ? File.ReadAllText(Path.Combine(failApp, "ArcFlow.log"), Encoding.UTF8) : "";
            Check("watch task log failure entry written once without marker paths",
                failEntry != null && failEntry.Result == "失败" && OutputCommit.Same(failEntry.File, failSrc)
                && failEntry.Steps.Any(s => s.StartsWith("失败:", StringComparison.Ordinal))
                && failText.IndexOf(".解压中", StringComparison.Ordinal) < 0
                && TaskLogWriter.SplitBlocks(failText).Length == 1,
                "entry=" + (failEntry == null ? "null" : failEntry.Result + " steps=" + string.Join("|", failEntry.Steps.Take(3).ToArray())));

            // 3. Cancelled extraction records 已取消.
            var cancelApp = WatchFolder(root, "tasklog-cancel-app");
            var cancelWatch = WatchFolder(root, "tasklog-cancel-watch");
            File.WriteAllBytes(Path.Combine(cancelWatch, "cancel.zip"), MinimalZipBytes());
            EngineRun cancelEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = a.txt\nSize = 2\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, Cancelled = true, ExitCode = 255 };
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var cancelSrc = Path.Combine(cancelWatch, "cancel.zip");
            var cancelCore = WatchTaskLogCore(cancelApp, Path.Combine(root, "tasklog-cancel-data"), cancelWatch, "nesting=0\r\nnestingMuilt=0\r\n", dummyExe, cancelEngine, delete);
            cancelCore.ScanOnce(t0);
            cancelCore.ScanOnce(t0.AddSeconds(4));
            var cancelEntry = ReadLastTaskLog(cancelApp);
            Check("watch task log cancelled entry",
                cancelEntry != null && cancelEntry.Result == "已取消" && OutputCommit.Same(cancelEntry.File, cancelSrc)
                && cancelEntry.Steps.All(s => s.IndexOf(".解压中", StringComparison.Ordinal) < 0),
                "entry=" + (cancelEntry == null ? "null" : cancelEntry.Result + " file=" + cancelEntry.File));

            // 4. Missing nested volumes (watch waits) records a single skipped entry with the reason.
            var waitApp = WatchFolder(root, "tasklog-wait-app");
            var waitWatch = WatchFolder(root, "tasklog-wait-watch");
            File.WriteAllBytes(Path.Combine(waitWatch, "outer.zip"), MinimalZipBytes());
            EngineRun waitEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = num.7z.001\nSize = 100\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var dir = Regex.Match(args, "-o\"([^\"]+)\"").Groups[1].Value;
                    Directory.CreateDirectory(dir);
                    File.Copy(WatchFixture(Path.Combine("split", "num.7z.001")), Path.Combine(dir, "num.7z.001"), true);
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var waitSrc = Path.Combine(waitWatch, "outer.zip");
            var waitCore = WatchTaskLogCore(waitApp, Path.Combine(root, "tasklog-wait-data"), waitWatch,
                "nesting=1\r\nnestingMuilt=0\r\ndelIntermediate=1\r\n", dummyExe, waitEngine, delete);
            waitCore.ScanOnce(t0);
            waitCore.ScanOnce(t0.AddSeconds(4));
            var waitEntry = ReadLastTaskLog(waitApp);
            Check("watch task log missing-volume waiting entry",
                waitEntry != null && waitEntry.Result == "跳过" && OutputCommit.Same(waitEntry.File, waitSrc)
                && waitEntry.Steps.Any(s => s.Contains("分卷不齐全"))
                && waitEntry.Steps.All(s => s.IndexOf(".解压中", StringComparison.Ordinal) < 0),
                "entry=" + (waitEntry == null ? "null" : waitEntry.Result + " steps=" + string.Join("|", waitEntry.Steps.Take(6).ToArray())));

            // 5. Nested chain records nested stages/steps and keeps only original source names.
            var nestApp = WatchFolder(root, "tasklog-nest-app");
            var nestWatch = WatchFolder(root, "tasklog-nest-watch");
            File.WriteAllBytes(Path.Combine(nestWatch, "outer.zip"), MinimalZipBytes());
            var nestStep = 0;
            EngineRun nestEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = inner.zip\nSize = 22\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var dir = Regex.Match(args, "-o\"([^\"]+)\"").Groups[1].Value;
                    Directory.CreateDirectory(dir);
                    nestStep++;
                    if (nestStep == 1) File.WriteAllBytes(Path.Combine(dir, "inner.zip"), MinimalZipBytes());
                    else File.WriteAllText(Path.Combine(dir, "leaf.txt"), "leaf");
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var nestSrc = Path.Combine(nestWatch, "outer.zip");
            var nestCore = WatchTaskLogCore(nestApp, Path.Combine(root, "tasklog-nest-data"), nestWatch,
                "nesting=1\r\nnestingMuilt=1\r\ndelIntermediate=1\r\n", dummyExe, nestEngine, delete);
            nestCore.ScanOnce(t0);
            nestCore.ScanOnce(t0.AddSeconds(4));
            var nestEntry = ReadLastTaskLog(nestApp);
            var nestText = File.Exists(Path.Combine(nestApp, "ArcFlow.log")) ? File.ReadAllText(Path.Combine(nestApp, "ArcFlow.log"), Encoding.UTF8) : "";
            Check("watch task log nested chain entry with nested stages",
                nestEntry != null && nestEntry.Result == "成功" && OutputCommit.Same(nestEntry.File, nestSrc)
                && nestEntry.Outputs.Any(p => p.EndsWith("leaf.txt", StringComparison.OrdinalIgnoreCase))
                && nestEntry.Stages.Count(s => s.Name == "嵌套解压") >= 1
                && nestEntry.Steps.Any(s => s.Contains("嵌套"))
                && nestText.IndexOf(".解压中", StringComparison.Ordinal) < 0,
                "entry=" + (nestEntry == null ? "null" : nestEntry.Result + " stages=" + nestEntry.Stages.Count
                    + " steps=" + string.Join("|", nestEntry.Steps.Take(5).ToArray())));

            // 6. Copy records the copy destination in outputs/steps.
            var copyApp = WatchFolder(root, "tasklog-copy-app");
            var copyWatch = WatchFolder(root, "tasklog-copy-watch");
            var copyDir = WatchFolder(root, "tasklog-copy-dest");
            File.WriteAllBytes(Path.Combine(copyWatch, "copy.zip"), MinimalZipBytes());
            EngineRun copyEngine = (exe, args, cancel) =>
            {
                if (args.StartsWith("l ", StringComparison.Ordinal))
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Path = a.txt\nSize = 2\n" };
                if (args.StartsWith("x ", StringComparison.Ordinal))
                {
                    var dir = Regex.Match(args, "-o\"([^\"]+)\"").Groups[1].Value;
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "a.txt"), "ok");
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                }
                return new SevenZipRunResult { Started = true, ExitCode = 0 };
            };
            var copySrc = Path.Combine(copyWatch, "copy.zip");
            var copyCore = WatchTaskLogCore(copyApp, Path.Combine(root, "tasklog-copy-data"), copyWatch,
                "nesting=0\r\nnestingMuilt=0\r\ncopyTo=1\r\ncopyToDir=" + copyDir + "\r\ndelAfterCopy=0\r\n", dummyExe, copyEngine, delete);
            copyCore.ScanOnce(t0);
            copyCore.ScanOnce(t0.AddSeconds(4));
            var copyEntry = ReadLastTaskLog(copyApp);
            var copied = Path.Combine(copyDir, "a.txt");
            Check("watch task log copy entry records copy destination",
                copyEntry != null && copyEntry.Result == "成功" && OutputCommit.Same(copyEntry.File, copySrc)
                && File.Exists(copied)
                && copyEntry.Outputs.Any(p => OutputCommit.Same(p, copied))
                && copyEntry.Steps.Any(s => s.Contains("复制") && s.Contains(copied)),
                "entry=" + (copyEntry == null ? "null" : copyEntry.Result + " outputs=" + string.Join("|", copyEntry.Outputs.ToArray())
                    + " steps=" + string.Join("|", copyEntry.Steps.Take(5).ToArray())));

            // 7. Watch task password policy (item 553): unprotected extracts show the real
            // password; protected vault extracts seal it with PasswordMode and stay masked
            // until unlocked; watcher entries use the same ToText/PasswordDisplay rules.
            var plainApp = WatchFolder(root, "tasklog-pw-plain-app");
            var plainWatch = WatchFolder(root, "tasklog-pw-plain-watch");
            File.WriteAllBytes(Path.Combine(plainWatch, "plain.zip"), MinimalZipBytes());
            var plainSrc = Path.Combine(plainWatch, "plain.zip");
            var plainOut = Path.Combine(plainWatch, "plain-out.txt");
            var plainCore = new WatchServiceCore(
                new ConfigSnapshot("", plainApp, WatchIni(plainWatch,
                    "watchAuto=1\r\nwatchSilent=1\r\nwatchNotifyEnabled=0\r\ntargetDir=" + plainWatch)),
                Path.Combine(root, "tasklog-pw-plain-data"), dummyExe, request =>
                {
                    File.WriteAllText(plainOut, "plain");
                    var r = new ExtractionResult
                    {
                        Success = true, Status = "ok", TaskId = Guid.NewGuid().ToString().ToUpperInvariant(),
                        StartTime = DateTime.Now, StartQpc = 1, EndQpc = 2, DurationMs = 1,
                        ExtractedPassword = "PlainWatch553"
                    };
                    r.Sources.Add(request.SourcePath);
                    r.Outputs.Add(plainOut);
                    r.LocalOutputs.Add(plainOut);
                    r.Steps.Add("密码匹配: 7-Zip");
                    return r;
                });
            plainCore.ScanOnce(t0);
            plainCore.ScanOnce(t0.AddSeconds(4));
            var plainEntry = ReadLastTaskLog(plainApp);
            var plainLogText = File.Exists(Path.Combine(plainApp, "ArcFlow.log"))
                ? File.ReadAllText(Path.Combine(plainApp, "ArcFlow.log"), Encoding.UTF8) : "";
            var plainDetail = plainEntry == null ? "" : TaskLog.ToText(new TaskLogPaths(), plainEntry, null, true, false);
            var plainProtectedDetail = plainEntry == null ? "" : TaskLog.ToText(new TaskLogPaths(), plainEntry, null, true, true);
            Check("watch task log unprotected password follows 553 display policy",
                plainEntry != null && plainEntry.PasswordUsed && plainEntry.Password == "PlainWatch553"
                && plainEntry.PasswordMode == "" && plainEntry.Passwords.Count == 0
                && plainLogText.Contains("  密码: PlainWatch553\n")
                && plainDetail.Contains("  密码: PlainWatch553\n")
                && plainProtectedDetail.Contains("  密码: ***\n")
                && plainProtectedDetail.IndexOf("PlainWatch553", StringComparison.Ordinal) < 0
                && TaskLog.PasswordDisplay(plainEntry, false) == "PlainWatch553"
                && TaskLog.PasswordDisplay(plainEntry, true) == "***"
                && plainCore.LoadState().Items.ContainsKey(WatchStateStore.PathKey(plainSrc)),
                "entry=" + (plainEntry == null ? "null" : plainEntry.Result + " pwd=" + plainEntry.Password + " mode=" + plainEntry.PasswordMode)
                + " log=" + plainLogText);

            var protApp = WatchFolder(root, "tasklog-pw-prot-app");
            var protWatch = WatchFolder(root, "tasklog-pw-prot-watch");
            File.WriteAllBytes(Path.Combine(protWatch, "prot.zip"), MinimalZipBytes());
            var protSrc = Path.Combine(protWatch, "prot.zip");
            var protOut = Path.Combine(protWatch, "prot-out.txt");
            var protSalt = new byte[16];
            for (var i = 0; i < protSalt.Length; i++) protSalt[i] = (byte)(i * 7 + 3);
            var protGrant = PasswordVault.Derive("VaultUnlock553", protSalt);
            var protSealed = PasswordVault.Seal("[password]\r\n1=ProtWatch553\r\n", protGrant, "ask");
            var protText = WatchIni(protWatch,
                "watchAuto=1\r\nwatchSilent=1\r\nwatchNotifyEnabled=0\r\ntargetDir=" + protWatch) + protSealed + "\r\n";
            var protConfig = new ConfigSnapshot("", protApp, protText);
            var protCore = new WatchServiceCore(protConfig, Path.Combine(root, "tasklog-pw-prot-data"), dummyExe, request =>
            {
                File.WriteAllText(protOut, "prot");
                var r = new ExtractionResult
                {
                    Success = true, Status = "ok", TaskId = Guid.NewGuid().ToString().ToUpperInvariant(),
                    StartTime = DateTime.Now, StartQpc = 1, EndQpc = 2, DurationMs = 1,
                    ExtractedPassword = "ProtWatch553", TaskCredential = protGrant
                };
                r.Sources.Add(request.SourcePath);
                r.Outputs.Add(protOut);
                r.LocalOutputs.Add(protOut);
                r.Steps.Add("密码匹配: 7-Zip");
                return r;
            });
            protCore.ScanOnce(t0);
            protCore.ScanOnce(t0.AddSeconds(4));
            var protEntry = ReadLastTaskLog(protApp);
            var protLogText = File.Exists(Path.Combine(protApp, "ArcFlow.log"))
                ? File.ReadAllText(Path.Combine(protApp, "ArcFlow.log"), Encoding.UTF8) : "";
            var protMasked = protEntry == null ? "" : TaskLog.ToText(new TaskLogPaths(), protEntry, null, true, false);
            var protMaskedProtected = protEntry == null ? "" : TaskLog.ToText(new TaskLogPaths(), protEntry, null, true, true);
            Check("watch task log protected vault entry is sealed and revealable per 553",
                protEntry != null && protEntry.PasswordUsed && protEntry.Password == "***"
                && protEntry.PasswordMode == "ask" && protEntry.Passwords.Count == 1
                && protLogText.Contains("  密码: ***\n") && protLogText.Contains("  密码模式: ask\n")
                && protLogText.IndexOf("ProtWatch553", StringComparison.Ordinal) < 0
                && protMasked.Contains("  密码: ***\n") && protMasked.IndexOf("ProtWatch553", StringComparison.Ordinal) < 0
                && protMaskedProtected.Contains("  密码: ***\n") && protMaskedProtected.IndexOf("ProtWatch553", StringComparison.Ordinal) < 0
                && TaskLog.PasswordDisplay(protEntry, false) == "***"
                && TaskLog.PasswordDisplay(protEntry, true) == "***"
                && TaskLogWriter.RevealPassword(protEntry, "VaultUnlock553") == "ProtWatch553",
                "entry=" + (protEntry == null ? "null" : protEntry.Result + " pwd=" + protEntry.Password + " mode=" + protEntry.PasswordMode
                    + " entries=" + protEntry.Passwords.Count) + " log=" + protLogText);

            // Settings deep links and English labels for the new Watch history page.
            var normalize = typeof(ArcFlow.Settings.SettingsWindow).GetMethod("NormalizeSettingsPageKey",
                BindingFlags.NonPublic | BindingFlags.Static);
            Func<string, string> pageKey = value => normalize == null ? ""
                : (string)normalize.Invoke(null, new object[] { value });
            Check("settings deep link maps watch records keys",
                pageKey("watch-records") == "watch-records" && pageKey("监听记录") == "watch-records"
                && pageKey("监视记录") == "watch-records" && pageKey("tasks") == "tasks"
                && pageKey("任务列表") == "tasks"
                && ArcFlow.Core.UiText.T("监听记录", ArcFlow.Core.UiText.English) == "Watch history"
                && ArcFlow.Core.UiText.T("产物路径", ArcFlow.Core.UiText.English) == "Output path"
                && ArcFlow.Core.UiText.T("结果筛选", ArcFlow.Core.UiText.English) == "Result filter",
                "keys=" + string.Join("|", new[] { pageKey("watch-records"), pageKey("监听记录"), pageKey("tasks") })
                + " en=" + ArcFlow.Core.UiText.T("监听记录", ArcFlow.Core.UiText.English));
        }

        private static void WatchBehaviorEngineTests()
        {
            WatchEngineNestedPending();
            WatchEngineCopyNotificationOrder();
            WatchEngineMarkedSingleStreamLoop();
            WatchEngineSameNameFolderLayout();
            WatchEngineTaskLogEncrypted();
            WatchManualExtractionLedgerEngineTests();
        }

        private static WatchServiceCore WatchTaskLogEngineCore(string root, string z7, string watchDir,
            string dataDir, string password, out string appDir, out List<string> recycled)
        {
            appDir = Directory.CreateDirectory(Path.Combine(root, "tasklog-app-" + Guid.NewGuid().ToString("N"))).FullName;
            var iniPath = Path.Combine(appDir, "ArcFlow.ini");
            File.WriteAllText(iniPath,
                "[set]\r\nzipDir=" + Path.GetDirectoryName(z7) + "\r\n"
                + "watchEnabled=1\r\nwatchAuto=1\r\nwatchRecursive=1\r\nwatchSilent=1\r\n"
                + "watchInterval=2\r\nwatchStable=3\r\nwatchInProgressMark=1\r\n"
                + "extractToSameNameFolder=0\r\nextractPrecheck=0\r\n"
                + "nesting=0\r\nnestingMuilt=0\r\nembeddedAuto=1\r\nmojibakeFix=0\r\n"
                + "winrarFallback=0\r\nbsdtarFallback=0\r\nautoUpdate=0\r\nresultNotify=0\r\nopenFolderAfter=0\r\ncopyTo=0\r\n"
                + "delSource=1\r\ndelWhenHasPass=0\r\ndelIntermediate=1\r\nautoAddPass=0\r\n"
                + "targetDir=" + watchDir + "\r\n"
                + "[watchDirs]\r\n1=" + watchDir + "\r\n"
                + "[password]\r\n1=" + password + "\r\n",
                new UTF8Encoding(false));
            var config = ConfigService.Open(iniPath, new ConfigOptions(appDir, false, 174, false)).Snapshot();
            var lockName = @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N");
            var list = new List<string>();
            recycled = list;
            Action<string> delete = path =>
            {
                lock (list) list.Add(Path.GetFullPath(path));
                try
                {
                    if (File.Exists(path)) File.Delete(path);
                    else if (Directory.Exists(path)) Directory.Delete(path, true);
                }
                catch { }
            };
            var core = new WatchServiceCore(config, dataDir, z7, request =>
                ExtractionService.ExtractBatch(new[] { request }, true, delete, SevenZipRunner.RunEngine, lockName).Single());
            core.RecycleAction = delete;
            return core;
        }

        private static void WatchEngineTaskLogEncrypted()
        {
            var z7 = selectedEngine;
            var tmpRoot = Path.GetDirectoryName(TempPath("watch-tasklog-engine"));
            var t0 = new DateTime(2026, 1, 2, 0, 0, 0);
            try
            {
                var stage = WatchFolder(tmpRoot, "tasklog-stage");
                File.WriteAllText(Path.Combine(stage, "secret.txt"), "engine-secret-content");
                if (RunTool(z7, "a -tzip -pTestPass123 -mem=ZipCrypto secret.zip secret.txt", stage).ExitCode != 0)
                    throw new InvalidOperationException("failed to build encrypted zip");
                var watchDir = WatchFolder(tmpRoot, "tasklog-watch");
                var dataDir = Path.Combine(tmpRoot, "tasklog-data");
                var source = Path.Combine(watchDir, "secret.zip");
                File.Copy(Path.Combine(stage, "secret.zip"), source);
                List<string> recycled;
                string appDir;
                var core = WatchTaskLogEngineCore(tmpRoot, z7, watchDir, dataDir, "TestPass123", out appDir, out recycled);
                core.ScanOnce(t0);
                var scan = core.ScanOnce(t0.AddSeconds(5));
                var output = Path.Combine(watchDir, "secret.txt");
                var logPath = Path.Combine(appDir, "ArcFlow.log");
                var logText = File.Exists(logPath) ? File.ReadAllText(logPath, Encoding.UTF8) : "";
                var blocks = TaskLogWriter.SplitBlocks(logText);
                var entry = blocks.Length == 0 ? null : TaskLog.Parse(blocks[blocks.Length - 1]);
                var unprotectedDisplay = entry == null ? "" : TaskLog.ToText(new TaskLogPaths(), entry, null, true, false);
                var protectedDisplay = entry == null ? "" : TaskLog.ToText(new TaskLogPaths(), entry, null, true, true);
                Check("watch engine encrypted auto-password task log follows 553 unprotected display policy",
                    scan.Processed.Contains(source) && File.Exists(output)
                    && entry != null && entry.Action == "x" && entry.Result == "成功"
                    && OutputCommit.Same(entry.File, source)
                    && entry.Sources.Count >= 1 && OutputCommit.Same(entry.Sources[0], source)
                    && entry.Outputs.Any(p => OutputCommit.Same(p, output))
                    && entry.PasswordUsed && entry.Password == "TestPass123"
                    && entry.PasswordMode == "" && entry.Passwords.Count == 0
                    && entry.Options.Contains("--notify=off") && entry.Options.Contains("--open-folder=off")
                    && entry.Stages.Count >= 3
                    && entry.Stages.Any(s => s.Name == "准备解压") && entry.Stages.Any(s => s.Name == "读取压缩包")
                    && entry.Steps.Any(s => s.Contains("密码匹配"))
                    && entry.Steps.Any(s => s.StartsWith("监视结果: 已解压（加密压缩包已自动匹配密码）", StringComparison.Ordinal))
                    && logText.Contains("  密码: TestPass123\n")
                    && logText.IndexOf(".解压中", StringComparison.Ordinal) < 0
                    && unprotectedDisplay.Contains("  密码: TestPass123\n")
                    && protectedDisplay.Contains("  密码: ***\n") && protectedDisplay.IndexOf("TestPass123", StringComparison.Ordinal) < 0
                    && TaskLog.PasswordDisplay(entry, false) == "TestPass123"
                    && TaskLog.PasswordDisplay(entry, true) == "***"
                    && blocks.Length == 1,
                    "blocks=" + blocks.Length + " entry=" + (entry == null ? "null" : entry.Result + " file=" + entry.File
                        + " sources=" + string.Join("|", entry.Sources.ToArray()) + " outputs=" + string.Join("|", entry.Outputs.ToArray())
                        + " pwdUsed=" + entry.PasswordUsed + " pwd=" + entry.Password + " mode=" + entry.PasswordMode
                        + " stages=" + entry.Stages.Count
                        + " steps=" + string.Join("|", entry.Steps.Take(8).ToArray())));
                var extra = core.ScanOnce(t0.AddSeconds(9));
                var after = File.Exists(logPath) ? TaskLogWriter.SplitBlocks(File.ReadAllText(logPath, Encoding.UTF8)).Length : 0;
                Check("watch engine encrypted task log is not duplicated across scans",
                    extra.Processed.Count + extra.Failed.Count == 0 && after == 1,
                    "blocks=" + after + " processed=" + string.Join("|", extra.Processed.ToArray()));
            }
            finally
            {
                try { Directory.Delete(tmpRoot, true); } catch { }
            }
        }

        private static WatchServiceCore WatchSameNameLoopCore(string root, string z7, string watchDir,
            string dataDir, List<string> recycled, string password)
        {
            var appDir = Directory.CreateDirectory(Path.Combine(root, "same-name-app-" + Guid.NewGuid().ToString("N"))).FullName;
            var iniPath = Path.Combine(appDir, "ArcFlow.ini");
            File.WriteAllText(iniPath,
                "[set]\r\nzipDir=" + Path.GetDirectoryName(z7) + "\r\n"
                + "watchEnabled=1\r\nwatchAuto=1\r\nwatchRecursive=1\r\nwatchSilent=1\r\n"
                + "watchInterval=2\r\nwatchStable=3\r\nwatchInProgressMark=1\r\n"
                + "extractToSameNameFolder=0\r\nextractPrecheck=0\r\n"
                + "nesting=1\r\nnestingMuilt=1\r\nembeddedAuto=1\r\nmojibakeFix=0\r\n"
                + "winrarFallback=0\r\nbsdtarFallback=0\r\nautoUpdate=0\r\nresultNotify=0\r\nopenFolderAfter=0\r\ncopyTo=0\r\n"
                + "delSource=1\r\ndelWhenHasPass=0\r\ndelIntermediate=1\r\n"
                + "targetDir=" + watchDir + "\r\n"
                + "[watchDirs]\r\n1=" + watchDir + "\r\n"
                + "[password]\r\n1=" + password + "\r\n",
                new UTF8Encoding(false));
            var config = ConfigService.Open(iniPath, new ConfigOptions(appDir, false, 174, false)).Snapshot();
            var lockName = @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N");
            Action<string> delete = path =>
            {
                lock (recycled) recycled.Add(Path.GetFullPath(path));
                try
                {
                    if (File.Exists(path)) File.Delete(path);
                    else if (Directory.Exists(path)) Directory.Delete(path, true);
                }
                catch { }
            };
            var core = new WatchServiceCore(config, dataDir, z7, request =>
                ExtractionService.ExtractBatch(new[] { request }, true, delete, SevenZipRunner.RunEngine, lockName).Single());
            core.RecycleAction = delete;
            return core;
        }

        private static void WatchEngineSameNameFolderLayout()
        {
            var z7 = selectedEngine;
            var tmpRoot = Path.GetDirectoryName(TempPath("watch-same-name-engine"));
            var t0 = new DateTime(2026, 1, 2, 0, 0, 0);
            try
            {
                // A. Encrypted single-file MP4 zip into a folder that already contains a
                // same-name directory and a same-name file: output is the numbered MP4 and
                // the old folder/file stay untouched and unregistered.
                var stageA = WatchFolder(tmpRoot, "same-name-a-stage");
                File.WriteAllText(Path.Combine(stageA, "C5817.mp4"), "video-content-a");
                if (RunTool(z7, "a -tzip -pTestPass123 -mem=ZipCrypto a.zip C5817.mp4", stageA).ExitCode != 0)
                    throw new InvalidOperationException("failed to build encrypted single-file zip");
                var wDirA = WatchFolder(tmpRoot, "same-name-a-watch");
                var dataA = Path.Combine(tmpRoot, "same-name-a-data");
                var oldDirA = Path.Combine(wDirA, "C5817");
                Directory.CreateDirectory(oldDirA);
                File.WriteAllText(Path.Combine(oldDirA, "old.txt"), "old");
                var oldFileA = Path.Combine(wDirA, "C5817.mp4");
                File.WriteAllText(oldFileA, "old-video");
                var srcA = Path.Combine(wDirA, "C5817_0103_012250.zip");
                File.Copy(Path.Combine(stageA, "a.zip"), srcA);
                var recycledA = new List<string>();
                var coreA = WatchSameNameLoopCore(tmpRoot, z7, wDirA, dataA, recycledA, "TestPass123");
                coreA.ScanOnce(t0);
                var scanA = coreA.ScanOnce(t0.AddSeconds(5));
                var outA = Path.Combine(wDirA, "C5817_1.mp4");
                var recA = WatchStateStore.ParseRecordLine(File.ReadAllLines(coreA.Store.RecordsPath, Encoding.UTF8)
                    .FirstOrDefault(l => l.StartsWith("record\t", StringComparison.Ordinal)));
                var stateA = coreA.LoadState();
                Check("watch engine smart layout encrypted single-file zip numbers conflict and keeps old folder/file",
                    scanA.Processed.Contains(srcA)
                    && File.Exists(outA) && File.ReadAllText(outA) == "video-content-a"
                    && !File.Exists(srcA) && recycledA.Any(p => OutputCommit.Same(p, srcA))
                    && File.Exists(oldFileA) && File.ReadAllText(oldFileA) == "old-video"
                    && File.ReadAllText(Path.Combine(oldDirA, "old.txt")) == "old"
                    && !Directory.Exists(Path.Combine(wDirA, "C5817_1"))
                    && !Directory.GetFiles(wDirA, "*.解压中").Any()
                    && recA != null && OutputCommit.Same(recA.Output, outA)
                    && stateA.Outputs.ContainsKey(WatchStateStore.PathKey(outA))
                    && !stateA.Outputs.ContainsKey(WatchStateStore.PathKey(oldDirA))
                    && !stateA.Outputs.ContainsKey(WatchStateStore.PathKey(oldFileA))
                    && !stateA.Outputs.Keys.Any(k => k.StartsWith(WatchStateStore.PathKey(oldDirA) + "\\", StringComparison.OrdinalIgnoreCase)),
                    "files=" + string.Join("|", Directory.GetFileSystemEntries(wDirA).Select(Path.GetFileName).ToArray())
                    + " record=" + (recA == null ? "null" : recA.Output)
                    + " recycled=" + string.Join("|", recycledA.Select(Path.GetFileName).ToArray())
                    + " errors=" + string.Join("|", scanA.Results.SelectMany(r => r.Errors).Select(e => e.Message).ToArray()));

                // B. Polyglot MP4+ZIP chain (outer encrypted zip -> C5177.mp4 with an
                // embedded zip containing C5177.zip -> root folder C5177): the user-facing
                // carrier C5177_1.mp4 stays, the embedded archive extracts to C5177_1, the
                // nested intermediate is recycled, and the old C5177 folder/file are untouched.
                var stageB = WatchFolder(tmpRoot, "same-name-b-stage");
                var innerStage = WatchFolder(stageB, "C5177");
                File.WriteAllText(Path.Combine(innerStage, "game1.txt"), "g1");
                File.WriteAllText(Path.Combine(innerStage, "game2.txt"), "g2");
                if (RunTool(z7, "a -tzip inner.zip C5177", stageB).ExitCode != 0)
                    throw new InvalidOperationException("failed to build inner game zip");
                var midStage = WatchFolder(tmpRoot, "same-name-b-mid");
                File.Copy(Path.Combine(stageB, "inner.zip"), Path.Combine(midStage, "C5177.zip"));
                if (RunTool(z7, "a -tzip mid.zip C5177.zip", midStage).ExitCode != 0)
                    throw new InvalidOperationException("failed to build middle zip");
                var midBytes = File.ReadAllBytes(Path.Combine(midStage, "mid.zip"));
                var polyglot = new byte[4096 + midBytes.Length];
                Encoding.ASCII.GetBytes("ftypisom").CopyTo(polyglot, 0);
                Buffer.BlockCopy(midBytes, 0, polyglot, 4096, midBytes.Length);
                File.WriteAllBytes(Path.Combine(stageB, "C5177.mp4"), polyglot);
                if (RunTool(z7, "a -tzip -pTestPass123 -mem=ZipCrypto outer.zip C5177.mp4", stageB).ExitCode != 0)
                    throw new InvalidOperationException("failed to build encrypted outer polyglot zip");
                var wDirB = WatchFolder(tmpRoot, "same-name-b-watch");
                var dataB = Path.Combine(tmpRoot, "same-name-b-data");
                var oldDirB = Path.Combine(wDirB, "C5177");
                Directory.CreateDirectory(oldDirB);
                File.WriteAllText(Path.Combine(oldDirB, "old.txt"), "old");
                var oldFileB = Path.Combine(wDirB, "C5177.mp4");
                File.WriteAllText(oldFileB, "old-video");
                var srcB = Path.Combine(wDirB, "C5177_0103_012551.zip");
                File.Copy(Path.Combine(stageB, "outer.zip"), srcB);
                var recycledB = new List<string>();
                var noticesB = new List<WatchNotification>();
                var coreB = WatchSameNameLoopCore(tmpRoot, z7, wDirB, dataB, recycledB, "TestPass123");
                coreB.Notification += noticesB.Add;
                coreB.ScanOnce(t0);
                var scanB = coreB.ScanOnce(t0.AddSeconds(5));
                var carrierB = Path.Combine(wDirB, "C5177_1.mp4");
                var folderB = Path.Combine(wDirB, "C5177_1");
                var recB = WatchStateStore.ParseRecordLine(File.ReadAllLines(coreB.Store.RecordsPath, Encoding.UTF8)
                    .FirstOrDefault(l => l.StartsWith("record\t", StringComparison.Ordinal)));
                var stateB = coreB.LoadState();
                var doneB = noticesB.FirstOrDefault(n => n.Kind == "done");
                var clickB = WatchNotificationClick.Resolve(doneB);
                Check("watch engine polyglot keeps carrier product and numbers embedded folder",
                    scanB.Processed.Contains(srcB)
                    && File.Exists(carrierB) && File.ReadAllBytes(carrierB).SequenceEqual(polyglot)
                    && File.Exists(Path.Combine(folderB, "game1.txt")) && File.Exists(Path.Combine(folderB, "game2.txt"))
                    && !File.Exists(Path.Combine(wDirB, "C5177.zip"))
                    && !File.Exists(srcB)
                    && recycledB.Any(p => OutputCommit.Same(p, srcB))
                    && recycledB.Any(p => p.EndsWith("C5177.zip", StringComparison.OrdinalIgnoreCase))
                    && !recycledB.Any(p => OutputCommit.Same(p, carrierB) || p.EndsWith("C5177_1.mp4", StringComparison.OrdinalIgnoreCase))
                    && File.Exists(oldFileB) && File.ReadAllText(oldFileB) == "old-video"
                    && File.ReadAllText(Path.Combine(oldDirB, "old.txt")) == "old"
                    && recB != null && OutputCommit.Same(recB.Output, carrierB)
                    && doneB != null && doneB.Success && OutputCommit.Same(doneB.OutputPath, carrierB)
                    && clickB.OpensLocation && OutputCommit.Same(clickB.SelectFile, carrierB)
                    && stateB.Outputs.ContainsKey(WatchStateStore.PathKey(carrierB))
                    && stateB.Outputs.ContainsKey(WatchStateStore.PathKey(folderB))
                    && !stateB.Outputs.ContainsKey(WatchStateStore.PathKey(oldDirB))
                    && !stateB.Outputs.ContainsKey(WatchStateStore.PathKey(oldFileB))
                    && !stateB.Outputs.Keys.Any(k => k.StartsWith(WatchStateStore.PathKey(oldDirB) + "\\", StringComparison.OrdinalIgnoreCase)),
                    "files=" + string.Join("|", Directory.GetFileSystemEntries(wDirB).Select(Path.GetFileName).ToArray())
                    + " record=" + (recB == null ? "null" : recB.Output)
                    + " recycled=" + string.Join("|", recycledB.Select(Path.GetFileName).ToArray())
                    + " outputs=" + string.Join("|", stateB.Outputs.Values.Select(o => Path.GetFileName(o.Path)).ToArray())
                    + " errors=" + string.Join("|", scanB.Results.SelectMany(r => r.Errors).Select(e => e.Message).ToArray()));
                var extraB = coreB.ScanOnce(t0.AddSeconds(9));
                var extraB2 = coreB.ScanOnce(t0.AddSeconds(13));
                Check("watch engine polyglot product is not redispatched",
                    extraB.Processed.Count + extraB.Failed.Count == 0
                    && extraB2.Processed.Count + extraB2.Failed.Count == 0
                    && File.Exists(carrierB) && File.Exists(Path.Combine(folderB, "game1.txt")),
                    "files=" + string.Join("|", Directory.GetFileSystemEntries(wDirB).Select(Path.GetFileName).ToArray()));
            }
            finally
            {
                try { Directory.Delete(tmpRoot, true); } catch { }
            }
        }

        private static void WatchManualExtractionLedgerEngineTests()
        {
            var z7 = selectedEngine;
            var tmpRoot = Path.GetDirectoryName(TempPath("watch-ledger-engine"));
            var fx = Path.Combine(FixtureDir, "fixtures");
            var sampleBytes = File.ReadAllBytes(Path.Combine(fx, "sample.zip"));
            var appDir = WatchFolder(tmpRoot, "ledger-app");
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.exe"),
                Path.Combine(appDir, "ArcFlow.exe"), true);
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.Core.dll"),
                Path.Combine(appDir, "ArcFlow.Core.dll"), true);
            var exe = Path.Combine(appDir, "ArcFlow.exe");
            var engineDir = Path.GetDirectoryName(z7);

            // Build a 110g-style archive: one top-level folder holding .var (ZIP containers) and a zip.
            var stage = WatchFolder(tmpRoot, "ledger-stage");
            var sourceZip = Path.Combine(stage, "110g-vam-v5.zip");
            using (var zip = ZipFile.Open(sourceZip, ZipArchiveMode.Create))
            {
                using (var s = zip.CreateEntry("110g-vam-v5/AddonPackages/klphgz.Standing_Pose(All).1.var").Open())
                    s.Write(sampleBytes, 0, sampleBytes.Length);
                using (var s = zip.CreateEntry("110g-vam-v5/AddonPackages/nested.zip").Open())
                    s.Write(sampleBytes, 0, sampleBytes.Length);
                using (var s = zip.CreateEntry("110g-vam-v5/readme.txt").Open())
                {
                    var text = Encoding.UTF8.GetBytes("vam");
                    s.Write(text, 0, text.Length);
                }
            }

            var watchDir = WatchFolder(tmpRoot, "ledger-watch");
            var iniPath = Path.Combine(appDir, "ArcFlow.ini");
            var iniText = TestSettings + engineDir + "\r\nwatchEnabled=1\r\nwatchAuto=1\r\nwatchRecursive=1\r\n"
                + "watchStable=3\r\nembeddedAuto=1\r\nextractToSameNameFolder=0\r\n"
                + "[watchDirs]\r\n1=" + watchDir + "\r\n";
            File.WriteAllText(iniPath, iniText, new UTF8Encoding(false));
            var config = ConfigService.Open(iniPath, new ConfigOptions(appDir, false, 174, false)).Snapshot();

            // Manual CLI extraction (same path as settings retry; --shell x routes here too)
            // writes its output root into the shared watch-state ledger.
            var cli = RunProcess(exe, appDir, "x", "--output=" + watchDir, "--notify=off",
                "--open-folder=off", sourceZip);
            var outputRoot = Path.Combine(watchDir, "110g-vam-v5");
            var sharedData = WatchOutputLedger.DefaultDataDir();
            var sharedState = new WatchStateStore(sharedData).LoadWatchState();
            WatchStateOutput entry;
            Check("cli manual extraction registers shared watch tree output",
                cli.Exit == 0 && Directory.Exists(outputRoot)
                && sharedState.Outputs.TryGetValue(WatchStateStore.PathKey(outputRoot), out entry)
                && entry.Sig == WatchStateStore.OutputTreeSig
                && File.Exists(Path.Combine(outputRoot, "AddonPackages", "klphgz.Standing_Pose(All).1.var"))
                && File.Exists(Path.Combine(outputRoot, "AddonPackages", "nested.zip")),
                "exit=" + cli.Exit + " err=" + cli.Err + " out=" + cli.Out
                + " outputs=" + string.Join("|", sharedState.Outputs.Values.Select(o => Path.GetFileName(o.Path) + ":" + o.Sig).ToArray()));

            var extracted = new List<string>();
            var now = DateTime.Now;
            var watcher = new WatchServiceCore(config, sharedData, z7,
                r => { extracted.Add(r.SourcePath); return new ExtractionResult { Success = true, Status = "ok" }; });
            var notices = new List<WatchNotification>();
            watcher.Notification += notices.Add;
            watcher.ScanOnce(now);
            watcher.ScanOnce(now.AddSeconds(4));
            watcher.ScanOnce(now.AddSeconds(8));
            var restarted = new WatchServiceCore(config, sharedData, z7,
                r => { extracted.Add(r.SourcePath); return new ExtractionResult { Success = true, Status = "ok" }; });
            restarted.ScanOnce(now.AddSeconds(12));
            var records = File.Exists(watcher.Store.RecordsPath)
                ? File.ReadAllText(watcher.Store.RecordsPath, Encoding.UTF8) : "";
            Check("watcher skips cli extraction .var/zip outputs across rescans and restart",
                extracted.Count == 0 && notices.Count == 0
                && records.IndexOf("record\t", StringComparison.Ordinal) < 0
                && File.Exists(Path.Combine(outputRoot, "AddonPackages", "klphgz.Standing_Pose(All).1.var"))
                && File.Exists(Path.Combine(outputRoot, "AddonPackages", "nested.zip")),
                "extracts=" + string.Join("|", extracted.ToArray()) + " records=" + records);

            // --shell x (Explorer right-click entry) must go through the same ledger.
            var shellWatch = WatchFolder(tmpRoot, "shell-watch");
            var shellIni = Path.Combine(appDir, "ArcFlow.ini");
            var shellConfigText = TestSettings + engineDir + "\r\nwatchEnabled=1\r\nwatchAuto=1\r\nwatchRecursive=1\r\n"
                + "watchStable=3\r\nembeddedAuto=1\r\nextractToSameNameFolder=0\r\n"
                + "[watchDirs]\r\n1=" + shellWatch + "\r\n";
            File.WriteAllText(shellIni, shellConfigText, new UTF8Encoding(false));
            var shellSource = Path.Combine(shellWatch, "shell-src.zip");
            File.Copy(sourceZip, shellSource, true);
            var shellRun = RunProcess(exe, appDir, "--shell", "x", shellSource);
            var shellOutput = Path.Combine(shellWatch, "110g-vam-v5");
            // Remove the source download so this case isolates the extracted output tree.
            try { File.Delete(shellSource); } catch { }
            var shellConfig = ConfigService.Open(shellIni, new ConfigOptions(appDir, false, 174, false)).Snapshot();
            var shellState = new WatchStateStore(sharedData).LoadWatchState();
            WatchStateOutput shellEntry;
            var shellExtracts = new List<string>();
            var shellWatcher = new WatchServiceCore(shellConfig, sharedData, z7,
                r => { shellExtracts.Add(r.SourcePath); return new ExtractionResult { Success = true, Status = "ok" }; });
            shellWatcher.ScanOnce(now);
            shellWatcher.ScanOnce(now.AddSeconds(4));
            Check("shell right-click extraction registers output and watcher skips it",
                shellRun.Exit == 0 && Directory.Exists(shellOutput)
                && shellState.Outputs.TryGetValue(WatchStateStore.PathKey(shellOutput), out shellEntry)
                && shellEntry.Sig == WatchStateStore.OutputTreeSig
                && shellExtracts.Count == 0
                && File.Exists(Path.Combine(shellOutput, "AddonPackages", "klphgz.Standing_Pose(All).1.var")),
                "exit=" + shellRun.Exit + " err=" + shellRun.Err
                + " extracts=" + string.Join("|", shellExtracts.ToArray())
                + " outputs=" + string.Join("|", shellState.Outputs.Values.Select(o => Path.GetFileName(o.Path) + ":" + o.Sig).ToArray()));

            // Real-engine watcher: synthetic .var (valid ZIP content) is ignored and never recycled;
            // a normal downloaded zip beside it is still auto-extracted.
            var engineWatch = WatchFolder(tmpRoot, "real-var-watch");
            var engineData = Path.Combine(tmpRoot, "real-var-data");
            var engineVar = Path.Combine(engineWatch, "klphgz.Standing_Pose(All).1.var");
            File.Copy(Path.Combine(fx, "sample.zip"), engineVar, true);
            var varBytes = File.ReadAllBytes(engineVar);
            var normalZip = Path.Combine(engineWatch, "normal.zip");
            File.Copy(Path.Combine(fx, "sample.zip"), normalZip, true);
            var realCore = WatchEngineLoopCore(tmpRoot, z7, engineWatch, engineData, true);
            var t0 = new DateTime(2026, 1, 3, 4, 0, 0);
            realCore.ScanOnce(t0);
            var realScan = realCore.ScanOnce(t0.AddSeconds(5));
            var realVarNow = File.Exists(engineVar) ? File.ReadAllBytes(engineVar) : new byte[0];
            var realLog = File.Exists(realCore.Store.LogPath) ? File.ReadAllText(realCore.Store.LogPath, Encoding.UTF8) : "";
            var realRecords = File.Exists(realCore.Store.RecordsPath)
                ? File.ReadAllText(realCore.Store.RecordsPath, Encoding.UTF8) : "";
            Check("real engine watcher ignores synthetic .var and still extracts normal zip",
                realScan.Processed.Any(p => string.Equals(p, normalZip, StringComparison.OrdinalIgnoreCase))
                && !realScan.Processed.Any(p => p.EndsWith(".var", StringComparison.OrdinalIgnoreCase))
                && File.Exists(engineVar) && realVarNow.SequenceEqual(varBytes)
                && !realLog.Contains("开始自动解压: " + engineVar)
                && realRecords.IndexOf(".var", StringComparison.Ordinal) < 0
                && !File.Exists(Path.Combine(engineWatch, "a.txt.var"))
                && File.Exists(Path.Combine(engineWatch, "a.txt")),
                "processed=" + string.Join("|", realScan.Processed.ToArray())
                + " failed=" + string.Join("|", realScan.Failed.ToArray())
                + " files=" + string.Join("|", Directory.GetFileSystemEntries(engineWatch).Select(Path.GetFileName).ToArray())
                + " log=" + realLog);
            try { Directory.Delete(tmpRoot, true); } catch { }
        }

        private static string BuildWatchNestedChain(string root, string z7, int levels, string stageName)
        {
            var stage = WatchFolder(root, stageName);
            File.WriteAllText(Path.Combine(stage, "hello.txt"), "deep-hello");
            if (RunTool(z7, "a -t7z lvl1.7z hello.txt", stage).ExitCode != 0)
                throw new InvalidOperationException("failed to build leaf 7z");
            var current = Path.Combine(stage, "lvl1.7z");
            for (var i = 2; i <= levels; i++)
            {
                var dir = Directory.CreateDirectory(Path.Combine(stage, "l" + i)).FullName;
                File.Copy(current, Path.Combine(dir, "X.7z"), true);
                if (RunTool(z7, "a -t7z lvl" + i + ".7z X.7z", dir).ExitCode != 0)
                    throw new InvalidOperationException("failed to build nested 7z level " + i);
                current = Path.Combine(dir, "lvl" + i + ".7z");
            }
            var wrap = Directory.CreateDirectory(Path.Combine(stage, "wrap")).FullName;
            File.Copy(current, Path.Combine(wrap, "X.7z"), true);
            if (RunTool(z7, "a -t7z wrapped.7z X.7z", wrap).ExitCode != 0)
                throw new InvalidOperationException("failed to build wrapped 7z");
            return Path.Combine(wrap, "wrapped.7z");
        }

        private static WatchServiceCore WatchEngineLoopCore(string root, string z7, string watchDir, string dataDir, bool delSource)
        {
            var appDir = Directory.CreateDirectory(Path.Combine(root, "app-" + Guid.NewGuid().ToString("N"))).FullName;
            var iniPath = Path.Combine(appDir, "ArcFlow.ini");
            File.WriteAllText(iniPath,
                "[set]\r\nzipDir=" + Path.GetDirectoryName(z7) + "\r\n"
                + "watchEnabled=1\r\nwatchAuto=1\r\nwatchRecursive=1\r\nwatchSilent=1\r\n"
                + "watchInterval=2\r\nwatchStable=3\r\nwatchInProgressMark=1\r\n"
                + "extractToSameNameFolder=0\r\nextractPrecheck=0\r\n"
                + "nesting=1\r\nnestingMuilt=1\r\nembeddedAuto=1\r\nmojibakeFix=0\r\n"
                + "winrarFallback=0\r\nbsdtarFallback=0\r\nautoUpdate=0\r\nresultNotify=0\r\nopenFolderAfter=0\r\ncopyTo=0\r\n"
                + "delSource=" + (delSource ? "1" : "0") + "\r\ndelWhenHasPass=0\r\ndelIntermediate=1\r\n"
                + "targetDir=" + watchDir + "\r\n[watchDirs]\r\n1=" + watchDir + "\r\n",
                new UTF8Encoding(false));
            var config = ConfigService.Open(iniPath, new ConfigOptions(appDir, false, 174, false)).Snapshot();
            var lockName = @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N");
            Action<string> delete = path =>
            {
                try { if (File.Exists(path)) File.Delete(path); else if (Directory.Exists(path)) Directory.Delete(path, true); }
                catch { }
            };
            var core = new WatchServiceCore(config, dataDir, z7, request =>
                ExtractionService.ExtractBatch(new[] { request }, true, delete, SevenZipRunner.RunEngine, lockName).Single());
            core.RecycleAction = delete;
            return core;
        }

        private static void WatchEngineMarkedSingleStreamLoop()
        {
            var z7 = selectedEngine;
            var tmpRoot = Path.GetDirectoryName(TempPath("watch-single-loop"));
            var t0 = new DateTime(2026, 1, 2, 0, 0, 0);

            // BZh single-stream outer archive whose nested chain exceeds the depth limit.
            var deepStage = WatchFolder(tmpRoot, "marked-deep-stage");
            var wrapped = BuildWatchNestedChain(tmpRoot, z7, 10, "marked-deep-chain");
            File.Copy(wrapped, Path.Combine(deepStage, "wrapped.7z"), true);
            if (RunTool(z7, "a -tbzip2 sample.bz2 wrapped.7z", deepStage).ExitCode != 0)
                throw new InvalidOperationException("failed to build bzip2 fixture");
            var deepWatch = WatchFolder(tmpRoot, "marked-deep-watch");
            var deepData = Path.Combine(tmpRoot, "marked-deep-data");
            File.Copy(Path.Combine(deepStage, "sample.bz2"), Path.Combine(deepWatch, "sample.bz2"));
            var deepSource = Path.Combine(deepWatch, "sample.bz2");
            var deepBytes = File.ReadAllBytes(deepSource);
            var deepCore = WatchEngineLoopCore(tmpRoot, z7, deepWatch, deepData, true);
            deepCore.ScanOnce(t0);
            var deepScan = deepCore.ScanOnce(t0.AddSeconds(5));
            var deepErrors = deepScan.Results.SelectMany(r => r.Errors).Select(e => e.Message).ToArray();
            var deepFiles = Directory.GetFiles(deepWatch).Select(Path.GetFileName).OrderBy(n => n).ToArray();
            var deepState = deepCore.LoadState();
            var deepBytesNow = Directory.GetFiles(deepWatch).Sum(f => new FileInfo(f).Length);
            var deepSourceUnchanged = File.Exists(deepSource) && File.ReadAllBytes(deepSource).SequenceEqual(deepBytes);
            var deepResidualsRegistered = deepFiles
                .Where(n => !string.Equals(n, "sample.bz2", StringComparison.OrdinalIgnoreCase))
                .All(n => deepState.Outputs.ContainsKey(WatchStateStore.PathKey(Path.Combine(deepWatch, n)))
                    && deepState.Outputs[WatchStateStore.PathKey(Path.Combine(deepWatch, n))].Sig != "");
            Check("watch engine marked bzip2 nested failure keeps source and registers residues",
                deepErrors.Any(m => m.Contains("嵌套层数超过上限"))
                && deepSourceUnchanged
                && deepFiles.All(n => !n.EndsWith(".解压中", StringComparison.OrdinalIgnoreCase))
                && !deepFiles.Any(n => n.StartsWith("sample_", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".bz2", StringComparison.OrdinalIgnoreCase))
                && deepFiles.Contains("sample", StringComparer.OrdinalIgnoreCase)
                && deepResidualsRegistered,
                "files=" + string.Join("|", deepFiles) + " errors=" + string.Join("|", deepErrors)
                + " outputs=" + string.Join("|", deepState.Outputs.Values.Select(o => Path.GetFileName(o.Path)).ToArray()));
            var deepCount = deepFiles.Length;
            var deepLogStarts = File.ReadAllText(deepCore.Store.LogPath).Split(new[] { "开始自动解压:" }, StringSplitOptions.None).Length - 1;
            var deepStable = true;
            foreach (var offset in new[] { 9, 13, 17 })
            {
                var extra = deepCore.ScanOnce(t0.AddSeconds(offset));
                if (extra.Processed.Count + extra.Failed.Count + extra.Pending.Count != 0) deepStable = false;
            }
            // Simulate watcher restart with the persisted state.
            var restarted = WatchEngineLoopCore(tmpRoot, z7, deepWatch, deepData, true);
            foreach (var offset in new[] { 21, 25 })
            {
                var extra = restarted.ScanOnce(t0.AddSeconds(offset));
                if (extra.Processed.Count + extra.Failed.Count + extra.Pending.Count != 0) deepStable = false;
            }
            Check("watch engine marked bzip2 failure does not multiply across scans and restart",
                deepStable && deepLogStarts == 1
                && Directory.GetFiles(deepWatch).Length == deepCount
                && Directory.GetFiles(deepWatch).Sum(f => new FileInfo(f).Length) == deepBytesNow
                && restarted.LoadState().Items.Count == 1,
                "count=" + deepCount + " starts=" + deepLogStarts
                + " files=" + string.Join("|", Directory.GetFiles(deepWatch).Select(Path.GetFileName).ToArray()));

            // 7z content disguised as .bz2 follows the same nested chain without multiplying the source.
            var disguisedWatch = WatchFolder(tmpRoot, "marked-disguised-watch");
            var disguisedData = Path.Combine(tmpRoot, "marked-disguised-data");
            File.Copy(wrapped, Path.Combine(disguisedWatch, "disguised.bz2"), true);
            var disguisedSource = Path.Combine(disguisedWatch, "disguised.bz2");
            var disguisedBytes = File.ReadAllBytes(disguisedSource);
            var disguisedCore = WatchEngineLoopCore(tmpRoot, z7, disguisedWatch, disguisedData, true);
            disguisedCore.ScanOnce(t0);
            var disguisedScan = disguisedCore.ScanOnce(t0.AddSeconds(5));
            var disguisedFiles = Directory.GetFiles(disguisedWatch).Select(Path.GetFileName).OrderBy(n => n).ToArray();
            var disguisedState = disguisedCore.LoadState();
            Check("watch engine disguised bz2 nested failure registers residues and keeps source",
                disguisedScan.Results.SelectMany(r => r.Errors).Any(e => e.Message.Contains("嵌套层数超过上限"))
                && File.Exists(disguisedSource) && File.ReadAllBytes(disguisedSource).SequenceEqual(disguisedBytes)
                && disguisedFiles.All(n => !n.EndsWith(".解压中", StringComparison.OrdinalIgnoreCase))
                && !disguisedFiles.Any(n => n.StartsWith("disguised_", StringComparison.OrdinalIgnoreCase))
                && disguisedFiles.Where(n => !string.Equals(n, "disguised.bz2", StringComparison.OrdinalIgnoreCase))
                    .All(n => disguisedState.Outputs.ContainsKey(WatchStateStore.PathKey(Path.Combine(disguisedWatch, n)))),
                "files=" + string.Join("|", disguisedFiles));
            var disguisedCount = disguisedFiles.Length;
            var disguisedLogStarts = File.ReadAllText(disguisedCore.Store.LogPath).Split(new[] { "开始自动解压:" }, StringSplitOptions.None).Length - 1;
            var disguisedStable = true;
            foreach (var offset in new[] { 9, 13 })
            {
                var extra = disguisedCore.ScanOnce(t0.AddSeconds(offset));
                if (extra.Processed.Count + extra.Failed.Count + extra.Pending.Count != 0) disguisedStable = false;
            }
            var disguisedRestart = WatchEngineLoopCore(tmpRoot, z7, disguisedWatch, disguisedData, true);
            var disguisedRestartScan = disguisedRestart.ScanOnce(t0.AddSeconds(17));
            Check("watch engine disguised bz2 does not redispatch after restart",
                disguisedStable && disguisedLogStarts == 1
                && disguisedRestartScan.Processed.Count + disguisedRestartScan.Failed.Count == 0
                && Directory.GetFiles(disguisedWatch).Length == disguisedCount,
                "count=" + disguisedCount + " starts=" + disguisedLogStarts);

            // Nested same-name collision on success cleans intermediates and leaves the source intact.
            var okStage = WatchFolder(tmpRoot, "marked-ok-stage");
            var okWrapped = BuildWatchNestedChain(tmpRoot, z7, 3, "marked-ok-chain");
            File.Copy(okWrapped, Path.Combine(okStage, "wrapped.7z"), true);
            if (RunTool(z7, "a -tbzip2 ok.bz2 wrapped.7z", okStage).ExitCode != 0)
                throw new InvalidOperationException("failed to build ok bzip2 fixture");
            var okWatch = WatchFolder(tmpRoot, "marked-ok-watch");
            var okData = Path.Combine(tmpRoot, "marked-ok-data");
            File.Copy(Path.Combine(okStage, "ok.bz2"), Path.Combine(okWatch, "ok.bz2"));
            var okCore = WatchEngineLoopCore(tmpRoot, z7, okWatch, okData, false);
            okCore.ScanOnce(t0);
            var okScan = okCore.ScanOnce(t0.AddSeconds(5));
            var okFiles = Directory.GetFiles(okWatch).Select(Path.GetFileName).OrderBy(n => n).ToArray();
            Check("watch engine nested same-name success leaves only source and final output",
                okScan.Processed.Contains(Path.Combine(okWatch, "ok.bz2"))
                && okFiles.Length == 2
                && okFiles.Contains("ok.bz2") && okFiles.Contains("hello.txt")
                && !okFiles.Any(n => n.EndsWith(".解压中", StringComparison.OrdinalIgnoreCase))
                && okCore.LoadState().Outputs.ContainsKey(WatchStateStore.PathKey(Path.Combine(okWatch, "hello.txt"))),
                "files=" + string.Join("|", okFiles) + " processed=" + string.Join("|", okScan.Processed.ToArray())
                + " errors=" + string.Join("|", okScan.Results.SelectMany(r => r.Errors).Select(e => e.Message).ToArray()));
            var okExtra1 = okCore.ScanOnce(t0.AddSeconds(9));
            var okExtra2 = okCore.ScanOnce(t0.AddSeconds(13));
            var okRestart = WatchEngineLoopCore(tmpRoot, z7, okWatch, okData, false);
            var okRestartScan = okRestart.ScanOnce(t0.AddSeconds(17));
            Check("watch engine nested same-name success is not redispatched",
                okExtra1.Processed.Count + okExtra1.Failed.Count == 0
                && okExtra2.Processed.Count + okExtra2.Failed.Count == 0
                && okRestartScan.Processed.Count + okRestartScan.Failed.Count == 0
                && Directory.GetFiles(okWatch).Length == 2,
                "files=" + string.Join("|", Directory.GetFiles(okWatch).Select(Path.GetFileName).ToArray()));
        }

        private static WatchServiceCore IsolatedWatchEngine(ConfigSnapshot config, string dataDir, string engine)
        {
            // Non-blocking watch scans must not compete with a deployed app or a parallel test suite.
            var lockName = @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N");
            return new WatchServiceCore(config, dataDir, engine, request =>
                ExtractionService.ExtractBatch(new[] { request }, true,
                    path => { throw new InvalidOperationException("Unexpected recycle in watch fixture"); },
                    SevenZipRunner.RunEngine, lockName).Single());
        }

        private static void WatchEngineNestedPending()
        {
            var z7 = selectedEngine;
            var fx = Path.Combine(FixtureDir, "fixtures");
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var appDir = Directory.CreateDirectory(Path.Combine(tmpDir, "app")).FullName;
            var wd = Directory.CreateDirectory(Path.Combine(tmpDir, "watch")).FullName;
            var outDir = Directory.CreateDirectory(Path.Combine(tmpDir, "out")).FullName;
            var dataDir = Path.Combine(tmpDir, "data");
            var iniPath = Path.Combine(appDir, "ArcFlow.ini");
            File.WriteAllText(iniPath,
                TestSettings + Path.GetDirectoryName(z7) + "\r\nwatchEnabled=1\r\nwatchAuto=1\r\nwatchRecursive=1\r\nwatchSilent=1\r\n"
                + "watchStable=3\r\nembeddedAuto=1\r\nnesting=1\r\nnestingMuilt=1\r\ndelIntermediate=0\r\ndelSource=0\r\n"
                + "watchNotifyEnabled=0\r\ntargetDir=" + wd + "\r\n[watchDirs]\r\n1=" + wd + "\r\n",
                new UTF8Encoding(false));
            var config = ConfigService.Open(iniPath, new ConfigOptions(appDir, false, 174, false)).Snapshot();
            // Outer archive containing only the first part of an inner split 7z group.
            var outer = Path.Combine(tmpDir, "outer.zip");
            using (var zip = ZipFile.Open(outer, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("num.7z.001");
                using (var stream = entry.Open())
                using (var input = File.OpenRead(Path.Combine(fx, "split", "num.7z.001")))
                    input.CopyTo(stream);
            }
            File.Copy(outer, Path.Combine(wd, "outer.zip"));
            var service = IsolatedWatchEngine(config, dataDir, z7);
            service.RecycleAction = path => { try { if (File.Exists(path)) File.Delete(path); } catch { } };
            var notices = new List<WatchNotification>();
            service.Notification += notices.Add;
            var t0 = new DateTime(2026, 1, 2, 0, 0, 0);
            service.ScanOnce(t0);
            var scanned = service.ScanOnce(t0.AddSeconds(4));
            var pendingStore = WatchVolumes.Load(service.Store);
            Check("watch nested incomplete volumes recorded pending",
                pendingStore.Entries.Count >= 1 && scanned.Pending.Count >= 1,
                "pending=" + pendingStore.Entries.Count + " scanPending=" + string.Join("|", scanned.Pending.ToArray())
                + " failed=" + string.Join("|", scanned.Failed.ToArray()) + " skip=" + string.Join("|", scanned.Skipped.ToArray()));
            // Remaining volumes arrive in the watched folder (extracted inner group lives there).
            foreach (var i in new[] { 2, 3, 4, 5, 6 })
                File.Copy(Path.Combine(fx, "split", "num.7z.00" + i), Path.Combine(wd, "num.7z.00" + i));
            service.ScanOnce(t0.AddSeconds(5));
            var resumed = service.ScanOnce(t0.AddSeconds(9));
            var resumedAgain = service.ScanOnce(t0.AddSeconds(10));
            Check("watch nested pending resumes when missing volumes arrive",
                resumed.Processed.Contains(Path.Combine(wd, "num.7z.001")) || resumedAgain.Processed.Contains(Path.Combine(wd, "num.7z.001")),
                "resumed=" + string.Join("|", resumed.Processed.ToArray()) + "/" + string.Join("|", resumedAgain.Processed.ToArray())
                + " pending=" + WatchVolumes.Load(service.Store).Entries.Count
                + " log=" + (File.Exists(service.Store.LogPath) ? File.ReadAllText(service.Store.LogPath).Substring(Math.Max(0, (int)new FileInfo(service.Store.LogPath).Length - 400)) : ""));
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void WatchEngineCopyNotificationOrder()
        {
            var z7 = selectedEngine;
            var fx = Path.Combine(FixtureDir, "fixtures");
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var appDir = Directory.CreateDirectory(Path.Combine(tmpDir, "app")).FullName;
            var wd = Directory.CreateDirectory(Path.Combine(tmpDir, "watch")).FullName;
            var outDir = Directory.CreateDirectory(Path.Combine(tmpDir, "out")).FullName;
            var copyDir = Directory.CreateDirectory(Path.Combine(tmpDir, "copy")).FullName;
            var dataDir = Path.Combine(tmpDir, "data");
            var iniPath = Path.Combine(appDir, "ArcFlow.ini");
            File.WriteAllText(iniPath,
                TestSettings + Path.GetDirectoryName(z7) + "\r\nwatchEnabled=1\r\nwatchAuto=1\r\nwatchRecursive=1\r\nwatchSilent=1\r\n"
                + "watchStable=3\r\nembeddedAuto=1\r\ncopyTo=1\r\ncopyToDir=" + copyDir + "\r\ndelSource=0\r\ndelAfterCopy=0\r\n"
                + "watchShowChain=1\r\nwatchNotifyEnabled=1\r\nwatchNotifyExtractStart=1\r\nwatchNotifyExtractDone=1\r\n"
                + "targetDir=" + outDir + "\r\n[watchDirs]\r\n1=" + wd + "\r\n",
                new UTF8Encoding(false));
            var config = ConfigService.Open(iniPath, new ConfigOptions(appDir, false, 174, false)).Snapshot();
            File.Copy(Path.Combine(fx, "sample.zip"), Path.Combine(wd, "sample.zip"));
            var service = IsolatedWatchEngine(config, dataDir, z7);
            var notices = new List<WatchNotification>();
            service.Notification += notices.Add;
            var t0 = DateTime.Now;
            service.ScanOnce(t0);
            var scan = service.ScanOnce(t0.AddSeconds(4));
            var start = notices.FirstOrDefault(n => n.Kind == "start");
            var done = notices.FirstOrDefault(n => n.Kind == "done");
            var copy = notices.FirstOrDefault(n => n.Kind == "copy");
            Check("watch engine extraction+copy emits start, pre-copy done, then copy",
                scan.Processed.Contains(Path.Combine(wd, "sample.zip")) && start != null && done != null && copy != null
                && notices.IndexOf(start) < notices.IndexOf(done) && notices.IndexOf(done) < notices.IndexOf(copy)
                && done.Success && done.OutputPath == Path.Combine(outDir, "a.txt")
                && copy.Success && copy.OutputPath == Path.Combine(copyDir, "a.txt")
                && File.Exists(Path.Combine(outDir, "a.txt")) && File.Exists(Path.Combine(copyDir, "a.txt"))
                && !File.Exists(Path.Combine(wd, "sample.zip.解压中")) && File.Exists(Path.Combine(wd, "sample.zip")),
                "processed=" + string.Join("|", scan.Processed.ToArray()) + " kinds=" + string.Join(",", notices.Select(n => n.Kind).ToArray())
                + " errs=" + string.Join("|", scan.Results.SelectMany(r => r.Errors).Select(e => e.Message).ToArray()));
            var rec = WatchStateStore.ParseRecordLine(File.ReadAllLines(service.Store.RecordsPath, Encoding.UTF8).FirstOrDefault(l => l.StartsWith("record\t", StringComparison.Ordinal)));
            Check("watch engine record chain includes product name", rec != null && rec.Chain.EndsWith("a.txt", StringComparison.Ordinal),
                rec == null ? "null" : rec.Chain);
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }
}
