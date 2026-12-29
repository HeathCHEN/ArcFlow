using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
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
            WatchOwnership.StopLegacyWatcher();
            WatchManyEntries(root);
            WatchPromptAndErrors(root);
            WatchLegacyState(root);
            WatchReloadAndOutputs(root);
            WatchMissingTail(root);
            WatchSlowStop(root);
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
            for (var i = 0; i < 3; i++)
            {
                var core = new WatchServiceCore(config, data, "", r => { extracts++; return new ExtractionResult(); },
                    d => { if (d == blocked) throw new UnauthorizedAccessException("denied"); return Directory.GetFiles(d); });
                core.Notification += n => { throw new InvalidOperationException("observer"); };
                core.Notification += notices.Add;
                core.ScanOnce(now);
                var scan = core.ScanOnce(now.AddSeconds(4));
                Eq("watch prompt once across restarts " + i, i == 0 ? 1 : 0, scan.Prompted.Count);
                Check("watch keeps unrelated marked file", File.Exists(foreign) && scan.Recovered.Count == 0);
                Check("watch logs inaccessible child", File.ReadAllText(core.Store.LogPath).Contains(blocked));
            }
            Check("watch readable sibling prompts despite failed observer",
                notices.Count == 1 && notices[0].Kind == "prompt" && notices[0].Source == sample && notices[0].Notify);
            Eq("watch prompt never extracts", 0, extracts);
            var muted = new WatchServiceCore(new ConfigSnapshot("", root, WatchIni(dir, "watchAuto=0\r\nwatchNotifyEnabled=0")),
                WatchFolder(root, "muted"), "", r => new ExtractionResult());
            notices.Clear();
            muted.Notification += notices.Add;
            muted.ScanOnce(now);
            muted.ScanOnce(now.AddSeconds(4));
            Check("watch muted prompts remain recorded", notices.Count == 1 && !notices[0].Notify &&
                File.ReadAllText(muted.Store.RecordsPath).Contains("可以解压"));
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
                if (calls == 1)
                {
                    var allowed = request.DelSource && request.DelAfterCopy && request.CanRecycle();
                    File.WriteAllText(ini, updated, Encoding.UTF8);
                    revoked = allowed && !request.CanRecycle() && request.Cancel();
                    return new ExtractionResult { Cancelled = true, Status = "cancelled" };
                }
                if (calls == 2) return new ExtractionResult { Busy = true };
                if (calls > 3) return new ExtractionResult { Success = true, Status = "ok" };
                fresh = request.NonBlocking && !request.DelSource && !request.DelAfterCopy && !request.Cancel() &&
                    request.OutputDir == Path.Combine(root, "dest") && request.SevenZipExe == Path.Combine(root, "engine2", "7z.exe");
                WatchZip(dir, "local.zip");
                WatchZip(dir, "copy.zip");
                WatchZip(WatchFolder(dir, "tree"), "inner.zip");
                var partial = new ExtractionResult { Status = "partial" };
                partial.LocalOutputs.Add(local);
                partial.Outputs.Add(folder);
                partial.Copies.Add(new CopyRecord { Source = local, Path = copied });
                partial.Errors.Add(new ExtractionIssue { Message = "partial" });
                return partial;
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
            Check("watch busy retryable", busy.Pending.Contains(first) && core.LoadState().Items.Count == 0);
            var failed = core.ScanOnce(now.AddSeconds(13));
            Check("watch complete config refreshed", fresh && core.AppliedVersion > 1 && failed.Failed.Contains(first));
            Check("watch notification policy", notices.Any(n => n.Kind == "start" && !n.Notify && !n.Silent)
                && notices.Any(n => n.Kind == "done" && n.Notify && !n.Success && n.Chain == "source.zip"));
            foreach (var path in new[] { local, copied, folder, inner })
                Check("watch partial output retained " + Path.GetFileName(path), core.LoadState().Outputs.ContainsKey(WatchStateStore.PathKey(path)));
            for (var i = 0; i < 3; i++)
            {
                core = new WatchServiceCore(cfg, data, "", extract);
                core.ScanOnce(now.AddSeconds(20));
                core.ScanOnce(now.AddSeconds(24));
            }
            Eq("watch no re-entry after partial output and restart", 3, calls);
            File.AppendAllText(inner, "replacement");
            core.ScanOnce(now.AddSeconds(30));
            Check("watch replaced child becomes candidate", core.ScanOnce(now.AddSeconds(34)).Processed.Contains(inner));
            Eq("watch only replaced child runs", 4, calls);
            var newDownload = WatchZip(folder, "added-later.zip");
            core.ScanOnce(now.AddSeconds(40));
            Check("watch accepts a later download in an indexed output folder",
                core.ScanOnce(now.AddSeconds(44)).Processed.SequenceEqual(new[] { newDownload }));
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
    }
}
