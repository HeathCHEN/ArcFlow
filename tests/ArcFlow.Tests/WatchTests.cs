using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Pipeline;
using ArcFlow.Core.Watch;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        private static void TestWatchRepairs()
        {
            var root = Path.GetDirectoryName(TempPath("watch-repairs"));
            var fake = new WatchOwnerInfo { Pid = 42, Exe = Path.Combine(root, "ArcFlow.exe") };
            Check("watch rejects PID-only owner without consulting registry",
                !WatchOwnership.RequestStop(fake, root, 0) && !WatchOwnership.RequestRefresh(fake, root));
            fake.StartTicks = 1;
            fake.Instance = Guid.NewGuid().ToString("N");
            Check("watch refuses mismatched installation before lookup",
                !WatchOwnership.RequestStop(fake, Path.Combine(root, "other"), 0));
            fake.Legacy = true;
            Check("watch refuses legacy stop", !WatchOwnership.StopOwnerProcess(fake));
            WatchOwnership.StopLegacyWatcher(new FakeLegacyWatcherControl());
            WatchManyEntries(root);
            WatchPromptAndErrors(root);
            WatchLegacyState(root);
            WatchReloadAndOutputs(root);
            WatchMissingTail(root);
            WatchSlowStop(root);
            WatchNotificationTests(root);
            WatchClickPlanTests(root);
            WatchLogBounds(root);
            WatchStagingAndScanErrors(root);
            WatchHostConfigBackoff(root);
            TestWatchAutoStartAndOwnership(root);
            WatchContentRecognitionTests(root);
            WatchVarAndOutputLedgerTests(root);
            WatchInProgressRecoveryTests(root);
            WatchInteractiveHooksTests(root);
            WatchFailureSemanticsTests(root);
            WatchNotifyPhaseAndQueueTests(root);
            WatchConfigRefreshTests(root);
            WatchInternalConfigWriteTests(root);
            WatchSettingsSaveTests(root);
            WatchPendingStateMachineTests(root);
            WatchInProgressPipelineTests(root);
            WatchSameNameFolderLayoutTests(root);
            WatchTaskLogTests(root);
        }

        private static string WatchFolder(string root, string name)
        {
            return Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        }

        private static string WatchZip(string dir, string name)
        {
            var path = Path.Combine(dir, name);
            var header = new byte[22];
            header[0] = 0x50; header[1] = 0x4b; header[2] = 5; header[3] = 6;
            File.WriteAllBytes(path, header);
            return path;
        }

        private static string WatchIni(string dir, string options)
        {
            return "[set]\r\nwatchEnabled=1\r\nwatchInterval=60\r\nwatchStable=3\r\nwatchRecursive=1\r\n" +
                options + "\r\n[watchDirs]\r\n1=" + dir + "\r\n";
        }

        private static void WatchManyEntries(string root)
        {
            var store = new WatchStateStore(WatchFolder(root, "many"));
            var state = new WatchStateFile();
            for (var i = 0; i < 5001; i++)
            {
                var path = Path.Combine(root, i + ".zip");
                var key = WatchStateStore.PathKey(path);
                state.Items[key] = new WatchStateItem { Path = path, Sig = "g2|x", Status = "done" };
                state.Outputs[key] = new WatchStateOutput { Path = path, Sig = "22|1|1" };
            }
            store.SaveWatchState(state);
            for (var i = 0; i < 3; i++)
            {
                state = store.LoadWatchState();
                Eq("watch all live signatures " + i, 5001, state.Items.Count);
                Eq("watch all output identities " + i, 5001, state.Outputs.Count);
                if (i != 2) store.SaveWatchState(state);
            }
        }

        private static void WatchPromptAndErrors(string root)
        {
            var dir = WatchFolder(root, "prompt");
            var data = WatchFolder(root, "prompt-data");
            var blocked = WatchFolder(dir, "blocked");
            var sample = WatchZip(WatchFolder(dir, "readable"), "中文 a.zip");
            var foreign = WatchZip(dir, "foreign.zip.解压中");
            var config = new ConfigSnapshot("", root, WatchIni(dir, "watchAuto=0"));
            var extracts = 0;
            var notices = new List<WatchNotification>();
            var now = DateTime.Now;
            var core = new WatchServiceCore(config, data, "", r => { extracts++; return new ExtractionResult(); },
                d => { if (d == blocked) throw new UnauthorizedAccessException("denied"); return Directory.GetFiles(d); });
            core.Notification += n => { throw new InvalidOperationException("observer"); };
            core.Notification += notices.Add;
            var first = core.ScanOnce(now);
            Check("watch recovers unregistered leftover marker", first.Recovered.Contains(WatchStateStore.StripInProgressSuffix(foreign))
                && File.Exists(WatchStateStore.StripInProgressSuffix(foreign)) && !File.Exists(foreign));
            var scan = core.ScanOnce(now.AddSeconds(4));
            Check("watch readable sibling prompts despite failed observer",
                scan.Prompted.Contains(sample) && notices.Count(n => n.Kind == "prompt") == 1
                && notices.First(n => n.Kind == "prompt").Source == sample
                && notices.First(n => n.Kind == "prompt").Notify
                && notices.First(n => n.Kind == "prompt").Items.Contains(sample));
            Check("watch logs inaccessible child", File.ReadAllText(core.Store.LogPath).Contains(blocked));
            var again = core.ScanOnce(now.AddSeconds(8));
            Check("watch prompt window waits for user decision",
                !again.Prompted.Contains(sample)
                && notices.Count(n => n.Kind == "prompt" && n.Items != null && n.Items.Contains(sample)) == 1);
            core.PromptLater(new[] { sample });
            core.ScanOnce(now.AddSeconds(9));
            Check("watch prompt later records prompted state",
                core.LoadState().Items[WatchStateStore.PathKey(sample)].Status == "prompted"
                && File.ReadAllText(core.Store.RecordsPath).Contains("\t已提示\t")
                && File.ReadAllText(core.Store.RecordsPath).Contains("已选择稍后"));
            var restart = new WatchServiceCore(config, data, "", r => { extracts++; return new ExtractionResult(); });
            Check("watch prompted item stays skipped while watchAuto=0",
                !restart.ScanOnce(now.AddSeconds(12)).Prompted.Contains(sample));
            Eq("watch prompt never extracts", 0, extracts);
            var autoConfig = new ConfigSnapshot("", root, WatchIni(dir, "watchAuto=1"));
            var autoCore = new WatchServiceCore(autoConfig, data, "", r => { extracts++; return new ExtractionResult { Status = "ok", Success = true }; });
            autoCore.ScanOnce(now.AddSeconds(20));
            autoCore.ScanOnce(now.AddSeconds(24));
            Check("watch prompted item reprocessed after watchAuto=1", extracts >= 1
                && autoCore.LoadState().Items[WatchStateStore.PathKey(sample)].Status == "done"
                && !autoCore.ScanOnce(now.AddSeconds(25)).Prompted.Contains(sample));

            var mutedDir = WatchFolder(root, "muted-dir");
            var mutedSample = WatchZip(mutedDir, "muted.zip");
            var mutedCore = new WatchServiceCore(new ConfigSnapshot("", root, WatchIni(mutedDir, "watchAuto=0\r\nwatchNotifyEnabled=0")),
                WatchFolder(root, "muted"), "", r => new ExtractionResult());
            notices.Clear();
            mutedCore.Notification += notices.Add;
            mutedCore.ScanOnce(now);
            mutedCore.ScanOnce(now.AddSeconds(4));
            Check("watch muted prompt still notifies window without system toast",
                notices.Count == 1 && notices[0].Kind == "prompt" && !notices[0].Notify
                && notices[0].Items.Contains(mutedSample));
            mutedCore.PromptLater(new[] { mutedSample });
            mutedCore.ScanOnce(now.AddSeconds(5));
            Check("watch muted prompt later recorded", File.ReadAllText(mutedCore.Store.RecordsPath).Contains("已选择稍后"));
        }

        private static void WatchLegacyState(string root)
        {
            var dir = WatchFolder(root, "legacy");
            var original = WatchZip(dir, "previous.zip");
            var output = WatchFolder(dir, "previous-output");
            var child = WatchZip(output, "kept.zip");
            var target = Path.Combine(dir, "registered.zip");
            var marked = new FileInfo(WatchZip(dir, "registered.zip.解压中"));
            var core = new WatchServiceCore(new ConfigSnapshot("", root, WatchIni(dir, "watchAuto=0")),
                WatchFolder(root, "legacy-data"), "", r => new ExtractionResult());
            var state = new WatchStateFile();
            var previous = new FileInfo(original);
            state.Items[WatchStateStore.PathKey(original)] = new WatchStateItem
            {
                Status = "done", Path = original, Sig = previous.Length + "|" + previous.LastWriteTime.ToString("yyyyMMddHHmmss")
            };
            state.Items[WatchStateStore.PathKey(target)] = new WatchStateItem
            {
                Status = "marked", Path = target,
                Sig = marked.Length + "|" + marked.LastWriteTimeUtc.Ticks + "|" + marked.CreationTimeUtc.Ticks
            };
            state.Outputs[WatchStateStore.PathKey(output)] = new WatchStateOutput { Path = output };
            core.Store.SaveWatchState(state);
            var now = DateTime.Now;
            Check("watch registered marker restored", core.ScanOnce(now).Recovered.Contains(target) && File.Exists(target));
            core.ScanOnce(now.AddSeconds(5));
            var prompts = core.ScanOnce(now.AddSeconds(10)).Prompted;
            Check("watch upgrades prior items without replay", prompts.Count == 1 && prompts.Contains(target) &&
                core.LoadState().Items[WatchStateStore.PathKey(original)].Sig.StartsWith("g2|") &&
                core.LoadState().Outputs.ContainsKey(WatchStateStore.PathKey(child)));
        }

        private static void WatchReloadAndOutputs(string root)
        {
            var dir = WatchFolder(root, "reload");
            var data = WatchFolder(root, "reload-data");
            var ini = Path.Combine(root, "reload.ini");
            var old = WatchIni(dir, "watchAuto=1\r\ndelSource=1\r\ndelAfterCopy=1\r\ncopyTo=1");
            var updated = WatchIni(dir, "watchAuto=1\r\ndelSource=0\r\ndelAfterCopy=0\r\ncopyTo=1\r\n" +
                "targetDir=dest\r\nzipDir=engine2\r\nwatchShowChain=1\r\nwatchSilent=0\r\nwatchNotifyExtractStart=0");
            File.WriteAllText(ini, old, Encoding.UTF8);
            var first = WatchZip(dir, "source.zip");
            var now = DateTime.Now;
            var calls = 0;
            var revoked = false;
            var fresh = false;
            var local = Path.Combine(dir, "local.zip");
            var copied = Path.Combine(dir, "copy.zip");
            var folder = Path.Combine(dir, "tree");
            var inner = Path.Combine(folder, "inner.zip");
            Func<ExtractionRequest, ExtractionResult> extract = request =>
            {
                calls++;
                var name = Path.GetFileName(request.SourcePath);
                if (name == "source.zip" && calls == 1)
                {
                    var allowed = request.DelSource && request.DelAfterCopy && request.CanRecycle();
                    File.WriteAllText(ini, updated, Encoding.UTF8);
                    revoked = allowed && !request.CanRecycle() && request.Cancel();
                    return new ExtractionResult { Cancelled = true, Status = "cancelled" };
                }
                if (name == "source.zip" && calls == 2) return new ExtractionResult { Busy = true };
                if (name == "source.zip") return new ExtractionResult { Success = true, Status = "ok" };
                if (name == "partial.zip")
                {
                    fresh = request.NonBlocking && !request.DelSource && !request.DelAfterCopy && !request.Cancel() &&
                        request.OutputDir == Path.Combine(root, "dest") && request.SevenZipExe == Path.Combine(root, "engine2", "7z.exe")
                        && request.WatchMode && request.WatchInProgressMark;
                    WatchZip(dir, "local.zip");
                    WatchZip(dir, "copy.zip");
                    WatchZip(WatchFolder(dir, "tree"), "inner.zip");
                    var partial = new ExtractionResult { Status = "partial" };
                    partial.LocalOutputs.Add(local);
                    partial.Outputs.Add(folder);
                    partial.Copies.Add(new CopyRecord { Source = local, Path = copied });
                    partial.Errors.Add(new ExtractionIssue { Message = "partial" });
                    return partial;
                }
                return new ExtractionResult { Success = true, Status = "ok" };
            };
            var cfg = new ConfigSnapshot(ini, root, old);
            var core = new WatchServiceCore(cfg, data, "", extract);
            var notices = new List<WatchNotification>();
            core.Notification += notices.Add;
            core.ScanOnce(now);
            var cancelled = core.ScanOnce(now.AddSeconds(4));
            Check("watch in-flight revoke and cancel", revoked && cancelled.Cancelled.Contains(first) && File.Exists(first));
            core.ScanOnce(now.AddSeconds(5));
            var busy = core.ScanOnce(now.AddSeconds(9));
            Check("watch busy skips without retry or rename",
                busy.Skipped.Contains(first) && busy.Pending.Count == 0 && !busy.Processed.Contains(first)
                && File.Exists(first) && !File.Exists(first + ".解压中")
                && core.LoadState().Items[WatchStateStore.PathKey(first)].Status == "failed");
            var records = File.ReadAllText(core.Store.RecordsPath, Encoding.UTF8);
            Check("watch busy records skip reason and no start notification",
                records.Contains("\t跳过\t") && records.Contains("已有解压任务正在运行")
                && !notices.Any(n => n.Kind == "start" && n.Source == first));
            var afterBusy = core.ScanOnce(now.AddSeconds(13));
            var afterBusy2 = core.ScanOnce(now.AddSeconds(17));
            Check("watch busy never auto-retries", afterBusy.Skipped.Count + afterBusy2.Skipped.Count == 0
                && afterBusy.Processed.Count + afterBusy2.Processed.Count == 0 && calls == 2, "calls=" + calls);

            var partialZip = WatchZip(dir, "partial.zip");
            core.ScanOnce(now.AddSeconds(18));
            var failed = core.ScanOnce(now.AddSeconds(22));
            Check("watch complete config refreshed", fresh && core.AppliedVersion > 1 && failed.Failed.Contains(partialZip));
            Check("watch notification policy", notices.All(n => n.Kind != "start")
                && notices.Any(n => n.Kind == "done" && n.Notify && !n.Success && n.Chain.StartsWith("partial.zip", StringComparison.Ordinal) && n.OutputPath == ""));
            foreach (var path in new[] { local, copied, folder, inner })
                Check("watch partial output retained " + Path.GetFileName(path), core.LoadState().Outputs.ContainsKey(WatchStateStore.PathKey(path)));
            for (var i = 0; i < 3; i++)
            {
                core = new WatchServiceCore(cfg, data, "", extract);
                core.ScanOnce(now.AddSeconds(30));
                core.ScanOnce(now.AddSeconds(34));
            }
            Eq("watch no re-entry after partial output and restart", 3, calls);
            File.AppendAllText(inner, "replacement");
            core.ScanOnce(now.AddSeconds(40));
            Check("watch replaced child becomes candidate", core.ScanOnce(now.AddSeconds(44)).Processed.Contains(inner));
            Eq("watch only replaced child runs", 4, calls);
            var newDownload = WatchZip(folder, "added-later.zip");
            core.ScanOnce(now.AddSeconds(50));
            Check("watch accepts a later download in an indexed output folder",
                core.ScanOnce(now.AddSeconds(54)).Processed.SequenceEqual(new[] { newDownload }));
        }

        private static void WatchMissingTail(string root)
        {
            var dir = WatchFolder(root, "split");
            var first = Path.Combine(dir, "num.7z.001");
            var tail = Path.Combine(dir, "num.7z.002");
            var header = new byte[32];
            new byte[] { 0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c, 0, 4 }.CopyTo(header, 0);
            header[20] = 8;
            // 固定小端起始头的 CRC32，声明后续 8 字节。
            BitConverter.GetBytes(0x09d9ed73u).CopyTo(header, 8);
            File.WriteAllBytes(first, header);
            var count = 0;
            var core = new WatchServiceCore(new ConfigSnapshot("", root, WatchIni(dir, "watchAuto=1")),
                WatchFolder(root, "vol-data"), "", request => { count++; return new ExtractionResult(); });
            var now = DateTime.Now;
            Check("watch missing tail pending", core.ScanOnce(now).Pending.Contains(first));
            File.WriteAllBytes(tail, new byte[0]);
            Check("watch empty tail remains pending", core.ScanOnce(now.AddSeconds(5)).Pending.Contains(first) && count == 0);
            File.WriteAllBytes(tail, new byte[8]);
            core.ScanOnce(now.AddSeconds(6));
            core.ScanOnce(now.AddSeconds(10));
            core.ScanOnce(now.AddSeconds(14));
            Eq("watch unchanged failed group only once", 1, count);
            File.SetLastWriteTimeUtc(tail, File.GetLastWriteTimeUtc(tail).AddMinutes(1));
            core.ScanOnce(now.AddSeconds(15));
            core.ScanOnce(now.AddSeconds(19));
            Eq("watch changed tail retries without changing first", 2, count);
            Eq("watch pending cleared", 0, WatchVolumes.Load(core.Store).Entries.Count);
        }

        private static void WatchSlowStop(string root)
        {
            var dir = WatchFolder(root, "slow");
            var data = WatchFolder(root, "slow-data");
            var ini = Path.Combine(root, "host.ini");
            var initial = WatchIni(WatchFolder(root, "initial"), "watchAuto=1");
            File.WriteAllText(ini, initial, Encoding.UTF8);
            var cfg = new ConfigSnapshot(ini, root, initial);
            var mutex = @"Local\ArcFlow.Watch.Tests." + Guid.NewGuid().ToString("N");
            var cancelled = false;
            using (var entered = new ManualResetEvent(false))
            using (var release = new ManualResetEvent(false))
            using (var host = new WatchServiceHost(cfg, data, "", mutex, false, request =>
            {
                entered.Set();
                release.WaitOne(12000);
                cancelled = request.Cancel() && !request.CanRecycle();
                return new ExtractionResult { Status = "cancelled", Cancelled = true };
            }))
            using (var other = new WatchServiceHost(cfg, data, "", mutex, false, r => new ExtractionResult()))
            {
                try
                {
                    Check("watch private owner starts", host.Start());
                    host.SetPaused(true);
                    var version = host.AppliedVersion;
                    File.WriteAllText(ini, WatchIni(dir, "watchAuto=1"), Encoding.UTF8);
                    host.RequestRefresh();
                    Check("watch paused refresh reconciles roots", SpinWait.SpinUntil(() =>
                        host.AppliedVersion > version && host.Store.ModeInfo().AppliedVersion == host.AppliedVersion, 4000)
                        && host.Store.WatchDirs.Contains(dir));
                    WatchZip(dir, "slow.zip");
                    host.ScanOnceNow();
                    Check("watch paused rejects direct scan", host.Paused && !entered.WaitOne(100) && !File.ReadAllText(host.Store.RecordsPath).Contains("record\t"));
                    host.SetPaused(false);
                    Check("watch stability rescan precedes long poll", entered.WaitOne(8000));
                    Check("watch timeout retains ownership", !host.TryStop(20) && host.State == WatchHostState.Stopping &&
                        File.Exists(host.Store.PidPath) && File.Exists(host.Store.ModePath) && !other.Start());
                }
                finally { release.Set(); }
                Check("watch cooperative cancellation precedes cleanup", host.TryStop(5000) && cancelled &&
                    host.State == WatchHostState.Stopped && !File.Exists(host.Store.PidPath) && !File.Exists(host.Store.ModePath));
                Check("watch lock available after cleanup", other.Start());
                other.Stop();
                host.Dispose();
                host.RequestScan();
                Check("watch disposed rejects restart", !host.Start() && host.State == WatchHostState.Disposed);
            }
        }

        private static void WatchNotificationTests(string root)
        {
            var dir = WatchFolder(root, "notify-dir");
            var data = WatchFolder(root, "notify-data");
            var outDir = WatchFolder(root, "notify-out");
            var copyDir = WatchFolder(root, "notify-copy");
            var config = new ConfigSnapshot("", root, WatchIni(dir,
                "watchAuto=1\r\nwatchSilent=1\r\nwatchNotifyEnabled=1\r\nwatchNotifyStartup=1\r\n" +
                "watchNotifyExtractStart=1\r\nwatchNotifyExtractDone=1\r\ntargetDir=" + outDir +
                "\r\ncopyTo=1\r\ncopyToDir=" + copyDir));
            Func<ExtractionRequest, ExtractionResult> extract = request =>
            {
                var name = Path.GetFileName(request.SourcePath);
                if (name == "probe-only.zip")
                {
                    request.Progress(PipelineProgress.Mark("run-start"));
                    request.Progress(PipelineProgress.Mark("step-down-start", null, "embedded-extract"));
                    request.Progress(PipelineProgress.Mark("step-down-done", null, "embedded-extract"));
                    var failed = new ExtractionResult { Status = "failed" };
                    failed.Errors.Add(new ExtractionIssue { Path = request.SourcePath, Message = "密码错误或压缩包已加密" });
                    return failed;
                }
                if (name == "cancelled.zip") return new ExtractionResult { Status = "cancelled", Cancelled = true };
                if (name == "skipped.zip")
                {
                    var skipped = new ExtractionResult { Status = "skipped" };
                    skipped.Skips.Add(new ExtractionIssue { Path = request.SourcePath, Message = "已跳过" });
                    return skipped;
                }
                if (name == "folder.zip")
                {
                    request.Progress(PipelineProgress.Mark("run-start"));
                    request.Progress(PipelineProgress.Mark("extract-start"));
                    request.Progress(PipelineProgress.Mark("extract-start"));
            var folder = WatchFolder(outDir, "folder-out");
                    File.WriteAllText(Path.Combine(folder, "a.txt"), "x");
                    var copied = Path.Combine(copyDir, "folder-copied.txt");
                    File.WriteAllText(copied, "x");
                    var ok = new ExtractionResult { Status = "ok", Success = true };
                    ok.LocalOutputs.Add(folder);
                    ok.Outputs.Add(folder);
                    ok.Copies.Add(new CopyRecord { Source = folder, Path = copied });
                    return ok;
                }
                if (name == "file.zip")
                {
                    request.Progress(PipelineProgress.Mark("extract-start"));
                    var file = Path.Combine(outDir, "single.txt");
                    File.WriteAllText(file, "x");
                    var ok = new ExtractionResult { Status = "ok", Success = true };
                    ok.LocalOutputs.Add(file);
                    ok.Outputs.Add(file);
                    return ok;
                }
                if (name == "copyskip.zip")
                {
                    request.Progress(PipelineProgress.Mark("extract-start"));
                    request.Progress(PipelineProgress.Mark("step-down-start", null, "copy-outputs"));
                    var skipped = new ExtractionResult { Status = "skipped" };
                    skipped.Skips.Add(new ExtractionIssue { Path = request.SourcePath, Message = "解压结果仍为压缩包，已跳过复制" });
                    return skipped;
                }
                return new ExtractionResult { Status = "failed" };
            };
            var core = new WatchServiceCore(config, data, "", extract);
            var notices = new List<WatchNotification>();
            core.Notification += notices.Add;
            var now = DateTime.Now;
            foreach (var name in new[] { "probe-only.zip", "cancelled.zip", "skipped.zip", "folder.zip", "file.zip", "copyskip.zip" })
                WatchZip(dir, name);
            core.ScanOnce(now);
            Check("watch notify silent while waiting for stability",
                !notices.Any(n => n.Kind == "start" || n.Kind == "done"));
            core.ScanOnce(now.AddSeconds(4));

            Check("watch notify no start before actual extraction",
                !notices.Any(n => n.Kind == "start" && (n.Source.EndsWith("probe-only.zip") ||
                    n.Source.EndsWith("cancelled.zip") || n.Source.EndsWith("skipped.zip"))));
            var probeDone = notices.FirstOrDefault(n => n.Kind == "done" && n.Source.EndsWith("probe-only.zip"));
            var cancelledDone = notices.FirstOrDefault(n => n.Kind == "done" && n.Source.EndsWith("cancelled.zip"));
            var skippedDone = notices.FirstOrDefault(n => n.Kind == "done" && n.Source.EndsWith("skipped.zip"));
            Check("watch notify failure/cancel/skip done has no location",
                probeDone != null && !probeDone.Success && probeDone.OutputPath == "" &&
                cancelledDone != null && !cancelledDone.Success && cancelledDone.OutputPath == "" &&
                skippedDone != null && !skippedDone.Success && skippedDone.OutputPath == "");
            var log = File.ReadAllText(core.Store.LogPath, Encoding.UTF8);
            Check("watch log start only for real extraction",
                !log.Contains("开始自动解压: " + Path.Combine(dir, "probe-only.zip")) &&
                !log.Contains("开始自动解压: " + Path.Combine(dir, "cancelled.zip")) &&
                log.Contains("开始自动解压: " + Path.Combine(dir, "folder.zip")));

            var folderStarts = notices.Where(n => n.Kind == "start" && n.Source.EndsWith("folder.zip")).ToList();
            var folderDone = notices.FirstOrDefault(n => n.Kind == "done" && n.Source.EndsWith("folder.zip"));
            var folderCopy = notices.FirstOrDefault(n => n.Kind == "copy" && n.Source.EndsWith("folder.zip"));
            Check("watch notify start once when extraction starts",
                folderStarts.Count == 1 && folderStarts[0].Notify && folderStarts[0].Silent && folderDone != null &&
                notices.IndexOf(folderStarts[0]) < notices.IndexOf(folderDone));
            Check("watch notify done carries product location",
                folderDone != null && folderDone.Success && folderDone.Notify &&
                folderDone.OutputPath == Path.Combine(outDir, "folder-out"));
            Check("watch notify copy carries copy location",
                folderCopy != null && folderCopy.Success && folderCopy.Notify &&
                folderCopy.OutputPath == Path.Combine(copyDir, "folder-copied.txt"),
                folderCopy == null ? "missing copy notice" : (folderCopy.Success + "|" + folderCopy.Notify + "|" + folderCopy.OutputPath + "|" + folderCopy.Message));
            var fileDone = notices.FirstOrDefault(n => n.Kind == "done" && n.Source.EndsWith("file.zip"));
            Check("watch notify single file product location",
                fileDone != null && fileDone.Success && fileDone.OutputPath == Path.Combine(outDir, "single.txt")
                && !notices.Any(n => n.Kind == "copy" && n.Source.EndsWith("file.zip")));
            var copySkip = notices.FirstOrDefault(n => n.Kind == "copy" && n.Source.EndsWith("copyskip.zip"));
            var copySkipDone = notices.FirstOrDefault(n => n.Kind == "done" && n.Source.EndsWith("copyskip.zip"));
            Check("watch notify failed copy keeps task-list fallback",
                copySkip != null && !copySkip.Success && copySkip.OutputPath == "" &&
                copySkipDone != null && !copySkipDone.Success && copySkipDone.OutputPath == "");

            var toggleDir = WatchFolder(root, "notify-toggle");
            var toggleData = WatchFolder(root, "notify-toggle-data");
            var toggleOut = WatchFolder(root, "notify-toggle-out");
            var toggleConfig = new ConfigSnapshot("", root, WatchIni(toggleDir,
                "watchAuto=1\r\nwatchSilent=1\r\nwatchNotifyEnabled=1\r\nwatchNotifyExtractStart=0\r\n" +
                "watchNotifyExtractDone=0\r\ntargetDir=" + toggleOut));
            var toggleNotices = new List<WatchNotification>();
            var toggleCore = new WatchServiceCore(toggleConfig, toggleData, "", request =>
            {
                request.Progress(PipelineProgress.Mark("extract-start"));
                var file = Path.Combine(toggleOut, "toggled.txt");
                File.WriteAllText(file, "x");
                var ok = new ExtractionResult { Status = "ok", Success = true };
                ok.LocalOutputs.Add(file);
                ok.Outputs.Add(file);
                return ok;
            });
            toggleCore.Notification += toggleNotices.Add;
            WatchZip(toggleDir, "toggle.zip");
            toggleCore.ScanOnce(now);
            toggleCore.ScanOnce(now.AddSeconds(4));
            Check("watch notify switches still gate start and done",
                toggleNotices.Any(n => n.Kind == "start" && !n.Notify) &&
                toggleNotices.Any(n => n.Kind == "done" && !n.Notify && n.OutputPath == Path.Combine(toggleOut, "toggled.txt")));

            var mutedDir = WatchFolder(root, "notify-muted");
            var mutedData = WatchFolder(root, "notify-muted-data");
            var mutedOut = WatchFolder(root, "notify-muted-out");
            var mutedConfig = new ConfigSnapshot("", root, WatchIni(mutedDir,
                "watchAuto=1\r\nwatchSilent=1\r\nwatchNotifyEnabled=0\r\nwatchNotifyExtractStart=1\r\n" +
                "watchNotifyExtractDone=1\r\ntargetDir=" + mutedOut));
            var mutedNotices = new List<WatchNotification>();
            var mutedCore = new WatchServiceCore(mutedConfig, mutedData, "", request =>
            {
                request.Progress(PipelineProgress.Mark("extract-start"));
                var file = Path.Combine(mutedOut, "muted.txt");
                File.WriteAllText(file, "x");
                var ok = new ExtractionResult { Status = "ok", Success = true };
                ok.LocalOutputs.Add(file);
                ok.Outputs.Add(file);
                return ok;
            });
            mutedCore.Notification += mutedNotices.Add;
            WatchZip(mutedDir, "muted.zip");
            mutedCore.ScanOnce(now);
            mutedCore.ScanOnce(now.AddSeconds(4));
            Check("watch master notify switch gates all",
                mutedNotices.Any(n => n.Kind == "start" && !n.Notify) &&
                mutedNotices.Any(n => n.Kind == "done" && !n.Notify));
        }

        private static void WatchClickPlanTests(string root)
        {
            var dir = WatchFolder(root, "click");
            var file = Path.Combine(dir, "single.txt");
            File.WriteAllText(file, "x");
            var folder = WatchFolder(dir, "folder");
            var missing = Path.Combine(dir, "missing.txt");
            var dirPlan = WatchNotificationClick.Resolve("done", true, folder);
            Check("watch click done folder opens location",
                dirPlan.Action == "location" && dirPlan.Folder == folder && dirPlan.SelectFile == "");
            var filePlan = WatchNotificationClick.Resolve("done", true, file);
            Check("watch click done file selects file",
                filePlan.Action == "location" && filePlan.Folder == dir && filePlan.SelectFile == file);
            var copyPlan = WatchNotificationClick.Resolve("copy", true, file);
            Check("watch click copy success opens copy location",
                copyPlan.Action == "location" && copyPlan.Folder == dir && copyPlan.SelectFile == file);
            var failure = WatchNotificationClick.Resolve("done", false, folder);
            Check("watch click failure falls back to task list",
                failure.Action == "task-list" && failure.Folder == "" && failure.SelectFile == "");
            Check("watch click other kinds and missing paths fall back",
                WatchNotificationClick.Resolve("start", true, file).Action == "task-list" &&
                WatchNotificationClick.Resolve("startup", true, file).Action == "task-list" &&
                WatchNotificationClick.Resolve("prompt", true, file).Action == "task-list" &&
                WatchNotificationClick.Resolve("copy", false, file).Action == "task-list" &&
                WatchNotificationClick.Resolve("done", true, missing).Action == "task-list" &&
                WatchNotificationClick.Resolve("done", true, "").Action == "task-list" &&
                WatchNotificationClick.Resolve((WatchNotification)null).Action == "task-list");
            var injected = WatchNotificationClick.Resolve("done", true, @"X:\product\a.txt", p => false, p => p == @"X:\product\a.txt");
            Check("watch click injected existence",
                injected.Action == "location" && injected.Folder == @"X:\product" && injected.SelectFile == @"X:\product\a.txt");
            var state = new WatchBalloonClickState();
            state.OnShown(new WatchNotification { Kind = "done", Success = true, OutputPath = file });
            var first = state.ResolveClick();
            state.OnShown(new WatchNotification { Kind = "done", Success = true, OutputPath = folder });
            var second = state.ResolveClick();
            state.OnShown(null);
            var cleared = state.ResolveClick();
            Check("watch click follows most recent shown notification",
                first.SelectFile == file && second.Folder == folder && second.SelectFile == "" && cleared.Action == "task-list");
            var notice = new WatchNotification { Kind = "done", Success = true, OutputPath = file };
            Check("watch click resolves notification directly", WatchNotificationClick.Resolve(notice).SelectFile == file);
        }

        private static int WatchCountFileLines(string path, string needle)
        {
            return File.Exists(path)
                ? File.ReadAllLines(path, Encoding.UTF8).Count(l => l.IndexOf(needle, StringComparison.Ordinal) >= 0)
                : 0;
        }

        private static string[] WatchLogArchives(string dir)
        {
            // Windows/.NET 的 "watch.log.*" 通配也会返回 watch.log 本身，按前缀再过滤一次。
            return Directory.GetFiles(dir, "watch.log.*")
                .Where(f => Path.GetFileName(f).StartsWith("watch.log.", StringComparison.Ordinal)).ToArray();
        }

        private static void WatchLogBounds(string root)
        {
            var store = new WatchStateStore(WatchFolder(root, "log-throttle"));
            store.LogThrottleSeconds = 60;
            for (var i = 0; i < 1000; i++)
                store.Log("监视异常：监视配置不可用，拒绝按旧策略继续");
            var lines = File.ReadAllLines(store.LogPath, Encoding.UTF8);
            Check("watch log throttles identical errors",
                lines.Length == 1 && lines[0].Contains("监视配置不可用"), "lines=" + lines.Length);
            store.Log("无法扫描，轮询时重试：C:\\x / denied");
            lines = File.ReadAllLines(store.LogPath, Encoding.UTF8);
            Check("watch log keeps distinct error", lines.Length == 2 && lines[1].Contains("C:\\x / denied"));
            store.Log("自动解压完成: C:\\dl\\a.zip");
            store.Log("自动解压完成: C:\\dl\\a.zip");
            lines = File.ReadAllLines(store.LogPath, Encoding.UTF8);
            Check("watch log never throttles record lines",
                lines.Length == 4 && lines.Count(l => l.Contains("自动解压完成: C:\\dl\\a.zip")) == 2,
                "lines=" + lines.Length);
            store.LogThrottleSeconds = 0.05;
            Thread.Sleep(120);
            store.Log("监视异常：监视配置不可用，拒绝按旧策略继续");
            lines = File.ReadAllLines(store.LogPath, Encoding.UTF8);
            Check("watch log throttle window reports suppressed count",
                lines.Length == 5 && lines[4].Contains("已抑制 999 次重复"), lines[4]);

            var rotateData = WatchFolder(root, "log-rotate");
            var rotate = new WatchStateStore(rotateData);
            rotate.LogMaxBytes = 1024;
            rotate.LogArchiveKeep = 2;
            rotate.LogThrottleSeconds = 0;
            for (var i = 0; i < 200; i++)
                rotate.Log("msg-" + i + "-" + new string('x', 60));
            var currentLength = new FileInfo(rotate.LogPath).Length;
            var archives = WatchLogArchives(rotateData);
            Check("watch log rotation bounds current file",
                currentLength > 0 && currentLength <= rotate.LogMaxBytes && File.ReadAllText(rotate.LogPath, Encoding.UTF8).Contains("msg-199-"),
                "current=" + currentLength);
            Check("watch log rotation keeps bounded archives",
                !rotate.HasOversizedLogArchive() && archives.Length == 2 && archives.All(f => new FileInfo(f).Length > 0 && new FileInfo(f).Length <= rotate.LogMaxBytes),
                "archives=" + archives.Length);

            var legacyData = WatchFolder(root, "log-legacy");
            var legacy = new WatchStateStore(legacyData);
            legacy.LogMaxBytes = 512;
            legacy.LogArchiveKeep = 1;
            legacy.LogThrottleSeconds = 0;
            var legacyText = string.Concat(Enumerable.Repeat("old line 0123456789\n", 200));
            var legacyBytes = new UTF8Encoding(false).GetByteCount(legacyText);
            File.WriteAllText(legacy.LogPath, legacyText, new UTF8Encoding(false));
            legacy.Log("first new line");
            var legacyArchive = WatchLogArchives(legacyData).Single();
            Check("watch log archives oversized legacy log",
                new FileInfo(legacyArchive).Length == legacyBytes && File.ReadAllText(legacyArchive, Encoding.UTF8).Contains("old line 0123456789")
                && new FileInfo(legacy.LogPath).Length < legacy.LogMaxBytes
                && File.ReadAllText(legacy.LogPath, Encoding.UTF8).Contains("first new line"));
            for (var i = 0; i < 60; i++)
                legacy.Log("rot-" + i + "-" + new string('y', 70));
            var allLegacy = WatchLogArchives(legacyData);
            Check("watch log preserves oversized archive while pruning bounded ones",
                legacy.HasOversizedLogArchive() && allLegacy.Length == 2 && File.Exists(legacyArchive)
                && new FileInfo(legacyArchive).Length == legacyBytes
                && new FileInfo(legacy.LogPath).Length <= legacy.LogMaxBytes,
                "archives=" + allLegacy.Length);

            var tailStore = new WatchStateStore(WatchFolder(root, "log-tail"), new[] { WatchFolder(root, "log-tail-dl") });
            tailStore.LegacyLogTailBytes = 128;
            File.WriteAllText(tailStore.LogPath,
                new string('z', 400) + "\n[2026-01-01 00:00:01] 自动解压完成: C:\\dl\\tail.zip\n", new UTF8Encoding(false));
            var tailRecords = tailStore.ParseLegacyLog();
            Check("watch legacy log tail parse is bounded",
                tailRecords.Any(r => r.Path == @"C:\dl\tail.zip" && r.Result == "已解压") && tailRecords.Count == 1,
                "records=" + tailRecords.Count);
        }

        private static void WatchStagingAndScanErrors(string root)
        {
            var dir = WatchFolder(root, "stage");
            var data = WatchFolder(root, "stage-data");
            var config = new ConfigSnapshot("", root, WatchIni(dir, "watchAuto=0"));
            var staging = WatchFolder(dir, "ArcFlow-0123456789abcdef");
            var nested = WatchFolder(staging, "item");
            var drawable = WatchFolder(nested, "drawable-mdpi");
            WatchZip(drawable, "inside.zip");
            var upper = WatchFolder(dir, "ArcFlow-ABCDEF0123456789");
            WatchZip(upper, "upper.zip");
            WatchFolder(dir, "ArcFlow-0123456789abcde");
            WatchFolder(dir, "ArcFlow-nothex");
            var normal = WatchFolder(dir, "normal");
            var normalZip = WatchZip(normal, "real.zip");
            var blocked = WatchFolder(dir, "blocked");
            var ghost = Path.Combine(dir, "ghost.zip");
            var listed = new List<string>();
            var blockOn = true;
            var ghostOn = true;
            var extracts = 0;
            Func<string, string[]> listFiles = d =>
            {
                lock (listed) listed.Add(d);
                if (blockOn && string.Equals(d, blocked, StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("denied");
                var files = new List<string>(Directory.GetFiles(d));
                if (ghostOn && string.Equals(d, dir, StringComparison.OrdinalIgnoreCase)) files.Add(ghost);
                return files.ToArray();
            };
            var core = new WatchServiceCore(config, data, "", r => { extracts++; return new ExtractionResult(); }, listFiles);
            core.Store.LogThrottleSeconds = 0;
            var now = DateTime.Now;
            core.ScanOnce(now);
            var prompted = core.ScanOnce(now.AddSeconds(4)).Prompted;
            Check("watch skips ArcFlow staging directories",
                listed.All(p => !WatchStateStore.IsArcFlowStagingPath(p))
                && !listed.Any(p => p.IndexOf("ArcFlow-0123456789abcdef", StringComparison.OrdinalIgnoreCase) >= 0)
                && !listed.Any(p => p.IndexOf("ArcFlow-ABCDEF0123456789", StringComparison.OrdinalIgnoreCase) >= 0)
                && listed.Any(p => string.Equals(p, Path.Combine(dir, "ArcFlow-0123456789abcde"), StringComparison.OrdinalIgnoreCase))
                && listed.Any(p => string.Equals(p, Path.Combine(dir, "ArcFlow-nothex"), StringComparison.OrdinalIgnoreCase)),
                "listed=" + listed.Count);
            Check("watch prompts real sibling but not staging archive",
                prompted.Count == 1 && prompted[0] == normalZip && extracts == 0,
                "prompted=" + string.Join(",", prompted.ToArray()));
            core.ScanOnce(now.AddSeconds(5));
            core.ScanOnce(now.AddSeconds(6));
            Eq("watch repeated scan error logged once blocked", 1, WatchCountFileLines(core.Store.LogPath, blocked));
            Eq("watch repeated scan error logged once ghost", 1, WatchCountFileLines(core.Store.LogPath, ghost));
            core.Scan(now.AddSeconds(7), new[] { drawable, Path.Combine(staging, "deleted-child") });
            Check("watch changed staging path never logged",
                WatchCountFileLines(core.Store.LogPath, "ArcFlow-") == 0 && WatchCountFileLines(core.Store.LogPath, "drawable-mdpi") == 0);

            blockOn = false;
            ghostOn = false;
            Directory.Delete(blocked, true);
            core.ScanOnce(now.AddSeconds(8));
            Directory.CreateDirectory(blocked);
            blockOn = true;
            ghostOn = true;
            core.ScanOnce(now.AddSeconds(9));
            Eq("watch stale blocked error pruned after disappearance", 2, WatchCountFileLines(core.Store.LogPath, blocked));
            Eq("watch stale ghost error pruned after disappearance", 2, WatchCountFileLines(core.Store.LogPath, ghost));

            var dir2 = WatchFolder(root, "stage2");
            var data2 = WatchFolder(root, "stage2-data");
            var config2 = new ConfigSnapshot("", root, WatchIni(dir2, "watchAuto=0"));
            var flaky = Path.Combine(dir2, "flaky.zip");
            var flakyOn = true;
            Func<string, string[]> listFiles2 = d =>
            {
                var files = new List<string>(Directory.GetFiles(d));
                if (flakyOn && string.Equals(d, dir2, StringComparison.OrdinalIgnoreCase)) files.Add(flaky);
                return files.ToArray();
            };
            var core2 = new WatchServiceCore(config2, data2, "", r => new ExtractionResult(), listFiles2);
            core2.Store.LogThrottleSeconds = 0;
            core2.ScanOnce(now);
            Eq("watch flaky scan error first logged", 1, WatchCountFileLines(core2.Store.LogPath, flaky));
            WatchZip(dir2, "flaky.zip");
            core2.ScanOnce(now.AddSeconds(1));
            Eq("watch scan error cleared after success", 1, WatchCountFileLines(core2.Store.LogPath, flaky));
            File.Delete(flaky);
            core2.ScanOnce(now.AddSeconds(2));
            Eq("watch scan error logs again after success then failure", 2, WatchCountFileLines(core2.Store.LogPath, flaky));

            var tmpParent = WatchFolder(root, "staging-name");
            var outputStaging = OutputCommit.Temporary(tmpParent);
            Check("watch staging helper matches OutputCommit.Temporary",
                WatchStateStore.IsArcFlowStagingPath(outputStaging) && WatchStateStore.IsArcFlowStagingName(Path.GetFileName(outputStaging))
                && WatchStateStore.IsArcFlowStagingPath(@"E:\Downloads\D114\工具\ArcFlow-e5eb212d5f244021\item\drawable-mdpi")
                && !WatchStateStore.IsArcFlowStagingPath(@"C:\dl\ArcFlow-0123456789abcde\a.zip")
                && !WatchStateStore.IsArcFlowStagingPath(@"C:\dl\ArcFlow-0123456789abcdef0\a.zip")
                && !WatchStateStore.IsArcFlowStagingPath(@"C:\dl\ArcFlow-nothex\a.zip"));
            OutputCommit.Clean(outputStaging);
        }

        private static void WatchHostConfigBackoff(string root)
        {
            var dirA = WatchFolder(root, "backoff-a");
            var dirB = WatchFolder(root, "backoff-b");
            var data = WatchFolder(root, "backoff-data");
            var ini = Path.Combine(root, "backoff.ini");
            var initial = WatchIni(dirA, "watchAuto=0");
            File.WriteAllText(ini, initial, new UTF8Encoding(false));
            var cfg = new ConfigSnapshot(ini, root, initial);
            var mutex = @"Local\ArcFlow.Watch.Tests." + Guid.NewGuid().ToString("N");
            WatchZip(dirB, "recovered.zip");
            var promptedEvent = new ManualResetEvent(false);
            using (var host = new WatchServiceHost(cfg, data, "", mutex, false, r => new ExtractionResult()))
            {
                host.Notification += n => { if (n.Kind == "prompt") promptedEvent.Set(); };
                Check("watch host starts backoff case", host.Start() && host.State == WatchHostState.Running);
                SpinWait.SpinUntil(() => File.Exists(host.Store.ModePath) && host.Store.ModeInfo().AppliedVersion == host.AppliedVersion, 3000);
                Thread.Sleep(150);
                var beforeBytes = File.Exists(host.Store.LogPath) ? new FileInfo(host.Store.LogPath).Length : 0;
                var beforeLines = File.Exists(host.Store.LogPath) ? File.ReadAllLines(host.Store.LogPath, Encoding.UTF8).Length : 0;
                File.WriteAllText(ini, "", new UTF8Encoding(false));
                var process = Process.GetCurrentProcess();
                var cpu0 = process.TotalProcessorTime;
                host.RequestScan();
                Thread.Sleep(6000);
                process.Refresh();
                var cpuMs = (long)(process.TotalProcessorTime - cpu0).TotalMilliseconds;
                var afterBytes = new FileInfo(host.Store.LogPath).Length;
                var afterLines = File.ReadAllLines(host.Store.LogPath, Encoding.UTF8);
                var newLines = afterLines.Length - beforeLines;
                var configErrors = afterLines.Count(l => l.Contains("监视配置不可用"));
                Check("watch host config failure does not busy loop",
                    host.State == WatchHostState.Running && configErrors >= 1 && configErrors <= 2
                    && newLines <= 4 && afterBytes - beforeBytes < 2048 && cpuMs < 1500,
                    "state=" + host.State + " configErrors=" + configErrors + " newLines=" + newLines
                    + " newBytes=" + (afterBytes - beforeBytes) + " cpuMs=" + cpuMs);
                var versionBefore = host.AppliedVersion;
                File.WriteAllText(ini, WatchIni(dirB, "watchAuto=0"), new UTF8Encoding(false));
                var recovered = SpinWait.SpinUntil(() =>
                    host.AppliedVersion > versionBefore && host.Store.WatchDirs.Contains(dirB)
                    && host.Store.ModeInfo().AppliedVersion == host.AppliedVersion, 8000);
                Check("watch host recovers after config restored", recovered && host.State == WatchHostState.Running);
                var prompted = promptedEvent.WaitOne(6000);
                Check("watch host scans after config recovery", prompted);
                var versionAfter = host.AppliedVersion;
                File.WriteAllText(ini, WatchIni(dirA, "watchAuto=0"), new UTF8Encoding(false));
                host.RequestRefresh();
                var refreshed = SpinWait.SpinUntil(() =>
                    host.AppliedVersion > versionAfter && host.Store.WatchDirs.Contains(dirA), 3000);
                Check("watch host manual refresh still works", refreshed);
                Check("watch host stops after backoff test", host.TryStop(3000));
            }
        }

        private static string WatchReadTextShared(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : ""; }
            catch (IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
        }
    }
}
