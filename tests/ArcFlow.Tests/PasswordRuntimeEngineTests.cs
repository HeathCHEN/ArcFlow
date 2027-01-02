using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using ArcFlow.Core.Cache;
using ArcFlow.Core.Config;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Preview;
using ArcFlow.Core.Tasks;
using ArcFlow.Core.Watch;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        private static void TestPasswordProbeTail(string root)
        {
            var dir = Path.Combine(root, "probe-tail");
            Directory.CreateDirectory(dir);
            var archive = Path.Combine(dir, "probe.zip");
            File.WriteAllBytes(archive, new byte[] { 0x50, 0x4B, 0x05, 0x06 });
            var cacheDir = Path.Combine(dir, "cache");
            var store = new ProbeCacheStore(cacheDir, 0);
            var order = new List<string>();
            var second = false;
            EngineRun stub = (exe, args, cancel) =>
            {
                var m = System.Text.RegularExpressions.Regex.Match(args, "\"-p([^\"]*)\"");
                var cand = m.Success ? m.Groups[1].Value : "";
                order.Add(cand);
                if (second && cand == "tail-hit")
                    return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Everything is Ok" };
                return new SevenZipRunResult { Started = true, ExitCode = 2, Output = "ERROR: Wrong password : x" };
            };
            var first = PasswordProbe.Run(new PasswordProbeRequest
            {
                SevenZipExe = "stub7z", Archive = archive,
                Primary = new List<string> { "primary-fail" },
                Extra = new List<string> { "extra-fail" },
                Tail = new List<string> { "tail-hit" },
                Run = stub, MaxThreads = 1, UseProbeCache = true, Cache = store
            });
            var cacheKey = ProbeCacheStore.ArchiveKey(archive);
            var cacheFile = store.FileFor(cacheKey);
            var cacheText = File.Exists(cacheFile) ? File.ReadAllText(cacheFile, Encoding.UTF8) : "";
            Check("pw probe stages primary then extra then tail",
                order.SequenceEqual(new[] { "primary-fail", "extra-fail", "tail-hit" })
                && first.Password == "" && File.Exists(cacheFile)
                && !cacheText.Contains("extra-fail") && cacheText.Contains(ProbeCacheStore.Hash64("extra-fail")),
                string.Join("|", order.ToArray()));
            order.Clear();
            second = true;
            var hit = PasswordProbe.Run(new PasswordProbeRequest
            {
                SevenZipExe = "stub7z", Archive = archive,
                Primary = new List<string> { "primary-fail" },
                Extra = new List<string> { "extra-fail" },
                Tail = new List<string> { "tail-hit" },
                Run = stub, MaxThreads = 1, UseProbeCache = true, Cache = store
            });
            Check("pw probe tail never skipped by cache and hit clears cache",
                hit.Password == "tail-hit" && !order.Contains("extra-fail") && order.Contains("tail-hit")
                && !File.Exists(cacheFile),
                string.Join("|", order.ToArray()));
        }

        private static void TestPasswordRuntimeEngine()
        {
            var z7 = selectedEngine;
            var z7Dir = Path.GetDirectoryName(z7);
            var fx = Path.Combine(FixtureDir, "fixtures");
            var root = Path.GetDirectoryName(TempPath("pwrt-eng"));
            try
            {
                Action<string> copyCli = appDir =>
                {
                    Directory.CreateDirectory(appDir);
                    File.Copy(Path.Combine(cliSandbox, "ArcFlow.exe"), Path.Combine(appDir, "ArcFlow.exe"));
                    File.Copy(Path.Combine(cliSandbox, "ArcFlow.Core.dll"), Path.Combine(appDir, "ArcFlow.Core.dll"));
                };
                const string safeSettings = "delSource=0\r\ndelWhenHasPass=0\r\ndelIntermediate=0\r\ndelAfterCopy=0\r\n"
                    + "extractPrecheck=0\r\nwatchEnabled=0\r\nresultNotify=0\r\nopenFolderAfter=0\r\nwinrarFallback=0\r\nbsdtarFallback=0\r\n";

                // addDir2Pass 目录名命中 + autoAddPass 写回。
                {
                    var appDir = Path.Combine(root, "adddir-app");
                    copyCli(appDir);
                    var iniPath = Path.Combine(appDir, "ArcFlow.ini");
                    File.WriteAllText(iniPath, "[set]\r\nzipDir=" + z7Dir + "\r\npassProbeEnabled=1\r\n"
                        + "addDir2Pass=1\r\nautoAddPass=1\r\ndynamicPassSort=1\r\nautoRemovePass=0\r\n"
                        + safeSettings, new UTF8Encoding(false));
                    var folder = Path.Combine(appDir, "ArcFlowPass!");
                    Directory.CreateDirectory(folder);
                    var archive = Path.Combine(folder, "secret-header.7z");
                    File.Copy(Path.Combine(fx, "secret-header.7z"), archive);
                    var outDir = Directory.CreateDirectory(Path.Combine(root, "adddir-out")).FullName;
                    var r = RunProcess(Path.Combine(appDir, "ArcFlow.exe"), appDir, "x", "--notify=off", "--open-folder=off",
                        "--output=" + outDir, "--result=" + Path.Combine(root, "adddir.json"), archive);
                    var stored = PasswordLibrary.ParsePasswordLibrary(File.ReadAllText(iniPath, Encoding.UTF8));
                    var addLogPath = Path.Combine(appDir, "ArcFlow.log");
                    var addLog = File.Exists(addLogPath) ? File.ReadAllText(addLogPath, Encoding.UTF8) : "";
                    var addEntry = TaskLog.Parse(TaskLogWriter.SplitBlocks(addLog).LastOrDefault() ?? "");
                    var addDisplay = TaskLog.ToText(null, addEntry, null, true, false);
                    Check("engine addDir2Pass candidate extracts and autoAddPass writes library",
                        r.Exit == 0 && File.Exists(Path.Combine(outDir, "a.txt"))
                        && stored.Values.Contains("ArcFlowPass!") && stored.LastPass == "ArcFlowPass!"
                        && stored.Counts[stored.Values.IndexOf("ArcFlowPass!")] == 1
                        && addLog.Contains("  密码: ArcFlowPass!")
                        && addDisplay.Contains("  密码: ArcFlowPass!"),
                        "exit=" + r.Exit + " values=" + string.Join("|", stored.Values.ToArray())
                        + " err=" + r.Err + " out=" + r.Out + " log=" + addLog);
                }

                // autoAddPass 成功后回写；未保护时任务日志按旧版保存明文密码，但结果 JSON 不泄露。
                {
                    var appDir = Path.Combine(root, "autoadd-app");
                    copyCli(appDir);
                    var iniPath = Path.Combine(appDir, "ArcFlow.ini");
                    File.WriteAllText(iniPath, "[set]\r\nzipDir=" + z7Dir + "\r\npassProbeEnabled=1\r\n"
                        + "autoAddPass=1\r\ndynamicPassSort=1\r\nautoRemovePass=0\r\n" + safeSettings,
                        new UTF8Encoding(false));
                    var archive = Path.Combine(appDir, "secret-aes.zip");
                    File.Copy(Path.Combine(fx, "secret-aes.zip"), archive);
                    var outDir = Directory.CreateDirectory(Path.Combine(root, "autoadd-out")).FullName;
                    var r = RunProcess(Path.Combine(appDir, "ArcFlow.exe"), appDir, "x", "--notify=off", "--open-folder=off",
                        "--password=ArcFlowPass!", "--output=" + outDir,
                        "--result=" + Path.Combine(root, "autoadd.json"), archive);
                    var stored = PasswordLibrary.ParsePasswordLibrary(File.ReadAllText(iniPath, Encoding.UTF8));
                    var logPath = Path.Combine(appDir, "ArcFlow.log");
                    var logText = File.Exists(logPath) ? File.ReadAllText(logPath, Encoding.UTF8) : "";
                    Check("engine autoAddPass writes library and records unprotected password per legacy",
                        r.Exit == 0 && File.Exists(Path.Combine(outDir, "secret.txt"))
                        && stored.Values.Contains("ArcFlowPass!") && stored.LastPass == "ArcFlowPass!"
                        && !r.Out.Contains("ArcFlowPass!") && logText.Contains("  密码: ArcFlowPass!"),
                        "exit=" + r.Exit + " out=" + r.Out + " log=" + logText);
                }

                // 外部库：dynamicPassSort 排序、[passwordMeta] 次数写回。
                {
                    var appDir = Path.Combine(root, "extsort-app");
                    copyCli(appDir);
                    var iniPath = Path.Combine(appDir, "ArcFlow.ini");
                    var extFile = Path.Combine(appDir, "passwords.txt");
                    File.WriteAllText(extFile, "SynthAlpha\r\nSynthBeta\r\nArcFlowPass!\r\n", new UTF8Encoding(false));
                    var betaKey = PasswordLibrary.PasswordMetaKey("SynthBeta");
                    var passKey = PasswordLibrary.PasswordMetaKey("ArcFlowPass!");
                    File.WriteAllText(iniPath, "[set]\r\nzipDir=" + z7Dir + "\r\npassProbeEnabled=1\r\n"
                        + "autoAddPass=1\r\ndynamicPassSort=1\r\nautoRemovePass=0\r\nvaultPath=" + extFile + "\r\n"
                        + safeSettings + "[passFiles]\r\n1=" + extFile + "\r\n"
                        + "[passwordMeta]\r\n" + betaKey + "=5|0\r\n[temp]\r\nlastPass=SynthAlpha\r\n",
                        new UTF8Encoding(false));
                    var archive = Path.Combine(appDir, "secret-aes.zip");
                    File.Copy(Path.Combine(fx, "secret-aes.zip"), archive);
                    var outDir = Directory.CreateDirectory(Path.Combine(root, "extsort-out")).FullName;
                    var r = RunProcess(Path.Combine(appDir, "ArcFlow.exe"), appDir, "x", "--notify=off", "--open-folder=off",
                        "--password=ArcFlowPass!", "--output=" + outDir,
                        "--result=" + Path.Combine(root, "extsort.json"), archive);
                    var lines = File.ReadAllText(extFile, Encoding.UTF8).Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
                    var meta = PasswordLibrary.ReadExternalPasswordMetadata(File.ReadAllText(iniPath, Encoding.UTF8));
                    Check("engine external dynamicPassSort reorders and writes metadata",
                        r.Exit == 0 && lines.SequenceEqual(new[] { "SynthBeta", "ArcFlowPass!", "SynthAlpha" })
                        && meta.Counts[betaKey] == 5 && meta.Counts[passKey] == 1,
                        "exit=" + r.Exit + " lines=" + string.Join("|", lines));
                }

                // 外部只读：回写失败不影响任务，原库不变，日志无明文。
                {
                    var appDir = Path.Combine(root, "extro-app");
                    copyCli(appDir);
                    var iniPath = Path.Combine(appDir, "ArcFlow.ini");
                    var extFile = Path.Combine(appDir, "passwords.txt");
                    File.WriteAllText(extFile, "SynthOnly\r\n", new UTF8Encoding(false));
                    File.WriteAllText(iniPath, "[set]\r\nzipDir=" + z7Dir + "\r\npassProbeEnabled=1\r\n"
                        + "autoAddPass=1\r\ndynamicPassSort=1\r\nvaultPath=" + extFile + "\r\n"
                        + safeSettings + "[passFiles]\r\n1=" + extFile + "\r\n",
                        new UTF8Encoding(false));
                    var archive = Path.Combine(appDir, "secret-aes.zip");
                    File.Copy(Path.Combine(fx, "secret-aes.zip"), archive);
                    File.SetAttributes(extFile, FileAttributes.ReadOnly);
                    var outDir = Directory.CreateDirectory(Path.Combine(root, "extro-out")).FullName;
                    var r = RunProcess(Path.Combine(appDir, "ArcFlow.exe"), appDir, "x", "--notify=off", "--open-folder=off",
                        "--password=ArcFlowPass!", "--output=" + outDir,
                        "--result=" + Path.Combine(root, "extro.json"), archive);
                    File.SetAttributes(extFile, FileAttributes.Normal);
                    Check("engine external readonly write failure preserves file and task",
                        r.Exit == 0 && File.Exists(Path.Combine(outDir, "secret.txt"))
                        && File.ReadAllText(extFile, Encoding.UTF8) == "SynthOnly\r\n"
                        && !r.Out.Contains("ArcFlowPass!"),
                        "exit=" + r.Exit + " out=" + r.Out + " file=" + File.ReadAllText(extFile, Encoding.UTF8));
                }

                // restart 记住凭据统一覆盖 list/detect/t/x；ask 未解锁明确失败。
                {
                    var appDir = Path.Combine(root, "remember-app");
                    copyCli(appDir);
                    var iniPath = Path.Combine(appDir, "ArcFlow.ini");
                    var salt = new byte[16];
                    for (var i = 0; i < salt.Length; i++) salt[i] = (byte)(i * 3 + 7);
                    var cred = PasswordVault.Derive("VaultPass123", salt);
                    var library = "[password]\r\n1=ArcFlowPass!\r\n[temp]\r\nlastPass=ArcFlowPass!\r\n";
                    var sealedRestart = PasswordVault.Seal(library, cred, "restart");
                    var text = "[set]\r\nzipDir=" + z7Dir + "\r\npassProbeEnabled=1\r\n"
                        + "autoAddPass=0\r\ndynamicPassSort=0\r\n" + safeSettings + "\r\n" + sealedRestart;
                    File.WriteAllText(iniPath, text, new UTF8Encoding(false));
                    var config = new ConfigSnapshot(iniPath, appDir, text);
                    var vault = PasswordVault.Parse(sealedRestart);
                    PasswordVaultRemember.Clear();
                    Check("engine remember seed restart credential",
                        PasswordVaultRemember.Remember(config, vault, cred));
                    var archive = Path.Combine(appDir, "secret-header.7z");
                    File.Copy(Path.Combine(fx, "secret-header.7z"), archive);
                    var outDir = Directory.CreateDirectory(Path.Combine(root, "remember-out")).FullName;
                    var exe = Path.Combine(appDir, "ArcFlow.exe");
                    var l = RunProcess(exe, appDir, "list", "--result=" + Path.Combine(root, "remember-l.json"), archive);
                    var d = RunProcess(exe, appDir, "detect", "--verify=on", "--result=" + Path.Combine(root, "remember-d.json"), archive);
                    var t = RunProcess(exe, appDir, "t", "--notify=off", "--result=" + Path.Combine(root, "remember-t.json"), archive);
                    var x = RunProcess(exe, appDir, "x", "--notify=off", "--open-folder=off",
                        "--output=" + outDir, "--result=" + Path.Combine(root, "remember-x.json"), archive);
                    Check("engine remembered restart credential covers list/detect/t/x",
                        l.Exit == 0 && l.Out.Contains("a.txt")
                        && d.Exit == 0 && d.Out.Contains("\"status\":\"ok\"")
                        && t.Exit == 0 && t.Out.Contains("\"status\":\"ok\"")
                        && x.Exit == 0 && File.Exists(Path.Combine(outDir, "a.txt")),
                        "l=" + l.Exit + " d=" + d.Exit + " t=" + t.Exit + " x=" + x.Exit
                        + " lout=" + l.Out.Trim());
                    var protectedLogPath = Path.Combine(appDir, "ArcFlow.log");
                    var protectedLog = File.Exists(protectedLogPath) ? File.ReadAllText(protectedLogPath, Encoding.UTF8) : "";
                    var protectedEntry = TaskLog.Parse(TaskLogWriter.SplitBlocks(protectedLog).LastOrDefault() ?? "");
                    var protectedDisplay = TaskLog.ToText(null, protectedEntry, null, true, true);
                    Check("engine protected extraction task log sealed and unlockable",
                        protectedLog.Contains("  密码模式: restart\n") && !protectedLog.Contains("ArcFlowPass!")
                        && protectedEntry != null && protectedEntry.PasswordUsed && protectedEntry.PasswordMode == "restart"
                        && protectedEntry.Passwords.Count == 1
                        && TaskLogWriter.RevealPassword(protectedEntry, "VaultPass123") == "ArcFlowPass!"
                        && protectedDisplay.Contains("  密码: ***\n") && !protectedDisplay.Contains("ArcFlowPass!"),
                        "log=" + protectedLog + " display=" + protectedDisplay);
                    PasswordVaultRemember.Clear();

                    var askDir = Path.Combine(root, "remember-ask-app");
                    copyCli(askDir);
                    var askIni = Path.Combine(askDir, "ArcFlow.ini");
                    var sealedAsk = PasswordVault.Seal(library, cred, "ask");
                    File.WriteAllText(askIni, "[set]\r\nzipDir=" + z7Dir + "\r\npassProbeEnabled=1\r\n"
                        + "autoAddPass=0\r\ndynamicPassSort=0\r\n" + safeSettings + "\r\n" + sealedAsk,
                        new UTF8Encoding(false));
                    var askArchive = Path.Combine(askDir, "secret-header.7z");
                    File.Copy(Path.Combine(fx, "secret-header.7z"), askArchive);
                    var askExe = Path.Combine(askDir, "ArcFlow.exe");
                    var at = RunProcess(askExe, askDir, "t", "--notify=off", "--result=" + Path.Combine(root, "ask-t.json"), askArchive);
                    var ax = RunProcess(askExe, askDir, "x", "--notify=off", "--open-folder=off",
                        "--output=" + Directory.CreateDirectory(Path.Combine(root, "ask-out")).FullName,
                        "--result=" + Path.Combine(root, "ask-x.json"), askArchive);
                    Check("engine ask vault without remember reports locked",
                        at.Exit != 0 && at.Out.Contains("密码库已锁定") && ax.Exit != 0 && ax.Out.Contains("密码库已锁定"),
                        "t=" + at.Exit + " x=" + ax.Exit + " tout=" + at.Out.Trim());
                }

                // Preview 统一凭据：restart remember 自动复用、ask 按需回调解锁。
                {
                    var appDir = Path.Combine(root, "preview-app");
                    Directory.CreateDirectory(appDir);
                    var iniPath = Path.Combine(appDir, "ArcFlow.ini");
                    var salt = new byte[16];
                    for (var i = 0; i < salt.Length; i++) salt[i] = (byte)(i * 5 + 2);
                    var cred = PasswordVault.Derive("VaultPass123", salt);
                    var library = "[password]\r\n1=ArcFlowPass!\r\n[temp]\r\nlastPass=ArcFlowPass!\r\n";
                    var sealedRestart = PasswordVault.Seal(library, cred, "restart");
                    var text = "[set]\r\nzipDir=" + z7Dir + "\r\npassProbeEnabled=1\r\ndynamicPassSort=0\r\nautoAddPass=0\r\npreviewCache=0\r\n\r\n" + sealedRestart;
                    File.WriteAllText(iniPath, text, new UTF8Encoding(false));
                    var restartCfg = new ConfigSnapshot(iniPath, appDir, text);
                    var vault = PasswordVault.Parse(sealedRestart);
                    PasswordVaultRemember.Clear();
                    PasswordVaultRemember.Remember(restartCfg, vault, cred);
                    var archive = Path.Combine(appDir, "secret-header.7z");
                    File.Copy(Path.Combine(fx, "secret-header.7z"), archive);
                    var tempDir = Directory.CreateDirectory(Path.Combine(root, "preview-restart-temp")).FullName;
                    using (var engine = new PreviewEngine(restartCfg, "", 0, () => false, tempDir,
                        Path.Combine(root, "preview-restart-cache")))
                    {
                        var listing = engine.Load(archive, false, false);
                        Check("engine preview reuses remembered restart credential",
                            listing != null && listing.Entries.Any(e => e.Path == "a.txt"),
                            listing == null ? "null" : string.Join("|", listing.Entries.Select(e => e.Path).ToArray()));
                    }
                    PasswordVaultRemember.Clear();
                    var askIni = Path.Combine(appDir, "ArcFlow-ask.ini");
                    var sealedAsk = PasswordVault.Seal(library, cred, "ask");
                    var askText = "[set]\r\nzipDir=" + z7Dir + "\r\npassProbeEnabled=1\r\ndynamicPassSort=0\r\nautoAddPass=0\r\npreviewCache=0\r\n\r\n" + sealedAsk;
                    File.WriteAllText(askIni, askText, new UTF8Encoding(false));
                    var askCfg = new ConfigSnapshot(askIni, appDir, askText);
                    var asks = 0;
                    var tempAsk = Directory.CreateDirectory(Path.Combine(root, "preview-ask-temp")).FullName;
                    using (var engine = new PreviewEngine(askCfg, "", 0, () => false, tempAsk,
                        Path.Combine(root, "preview-ask-cache")))
                    {
                        engine.VaultUnlock = request => { asks++; return PasswordVault.Unlock(request.Vault, "VaultPass123"); };
                        var listing = engine.Load(archive, false, false);
                        Check("engine preview unlocks ask vault on demand",
                            listing != null && asks == 1 && listing.Entries.Any(e => e.Path == "a.txt"),
                            "asks=" + asks + " listing=" + (listing == null ? "null" : listing.Archive));
                    }
                    using (var locked = new PreviewEngine(askCfg, "", 0, () => false,
                        Directory.CreateDirectory(Path.Combine(root, "preview-locked-temp")).FullName,
                        Path.Combine(root, "preview-locked-cache")))
                    {
                        Check("engine preview ask vault locked without callback", locked.Load(archive, false, false) == null);
                    }
                }

                // Watch：restart remember 让下载监视自动解压加密包。
                {
                    var appDir = Path.Combine(root, "watch-app");
                    var watchDir = Directory.CreateDirectory(Path.Combine(root, "watch-in")).FullName;
                    var outDir = Directory.CreateDirectory(Path.Combine(root, "watch-out")).FullName;
                    Directory.CreateDirectory(appDir);
                    var iniPath = Path.Combine(appDir, "ArcFlow.ini");
                    var salt = new byte[16];
                    for (var i = 0; i < salt.Length; i++) salt[i] = (byte)(i * 7 + 5);
                    var cred = PasswordVault.Derive("VaultPass123", salt);
                    var library = "[password]\r\n1=ArcFlowPass!\r\n[temp]\r\nlastPass=ArcFlowPass!\r\n";
                    var sealedRestart = PasswordVault.Seal(library, cred, "restart");
                    File.WriteAllText(iniPath, "[set]\r\nzipDir=" + z7Dir + "\r\npassProbeEnabled=1\r\n"
                        + "autoAddPass=0\r\ndynamicPassSort=0\r\n" + safeSettings.Replace("watchEnabled=0\r\n", "")
                        + "watchEnabled=1\r\nwatchAuto=1\r\nwatchRecursive=1\r\nwatchSilent=1\r\nwatchStable=3\r\n"
                        + "watchNotifyEnabled=0\r\ntargetDir=" + outDir + "\r\n"
                        + sealedRestart + "\r\n[watchDirs]\r\n1=" + watchDir + "\r\n",
                        new UTF8Encoding(false));
                    var snapshot = ConfigService.Open(iniPath, new ConfigOptions(appDir, false, 174, false)).Snapshot();
                    var vault = PasswordVault.Parse(snapshot.ToText());
                    PasswordVaultRemember.Clear();
                    PasswordVaultRemember.Remember(snapshot, vault, cred);
                    var sample = Path.Combine(watchDir, "secret-aes.zip");
                    File.Copy(Path.Combine(fx, "secret-aes.zip"), sample);
                    var dataDir = Path.Combine(root, "watch-data");
                    var service = IsolatedWatchEngine(snapshot, dataDir, z7);
                    var t0 = new DateTime(2026, 1, 1, 0, 0, 0);
                    service.ScanOnce(t0);
                    var scan = service.ScanOnce(t0.AddSeconds(4));
                    var extracted = Path.Combine(outDir, "secret.txt");
                    for (var attempt = 0; attempt < 3 && !File.Exists(extracted) && scan.Pending.Contains(sample); attempt++)
                    {
                        Thread.Sleep(3500);
                        scan = service.ScanOnce(t0.AddSeconds(8 + attempt * 4));
                    }
                    Check("engine watch reuses remembered restart credential",
                        scan.Processed.Contains(sample) && File.Exists(extracted)
                        && File.ReadAllText(extracted).Contains("ArcFlow secret content"),
                        "processed=" + string.Join("|", scan.Processed.ToArray()) + " out=" + File.Exists(extracted));
                    PasswordVaultRemember.Clear();
                }

                // item524 CLI：passFiles[1]=错 + vaultPath=对，x/list/t/detect 共用。
                {
                    var appDir = Path.Combine(root, "item524-cli");
                    copyCli(appDir);
                    var wrong = Path.Combine(appDir, "wrong.txt");
                    var good = Path.Combine(appDir, "good.txt");
                    File.WriteAllText(wrong, "WrongOnly\r\n", new UTF8Encoding(false));
                    File.WriteAllText(good, "ArcFlowPass!\r\n", new UTF8Encoding(false));
                    var iniPath = Path.Combine(appDir, "ArcFlow.ini");
                    File.WriteAllText(iniPath, "[set]\r\nzipDir=" + z7Dir + "\r\npassProbeEnabled=1\r\n"
                        + "vaultPath=" + good + "\r\n" + safeSettings + "[passFiles]\r\n1=" + wrong + "\r\n",
                        new UTF8Encoding(false));
                    var archive = Path.Combine(appDir, "secret-header.7z");
                    File.Copy(Path.Combine(fx, "secret-header.7z"), archive);
                    var outDir = Directory.CreateDirectory(Path.Combine(root, "item524-out")).FullName;
                    var exe = Path.Combine(appDir, "ArcFlow.exe");
                    var x = RunProcess(exe, appDir, "x", "--notify=off", "--open-folder=off",
                        "--output=" + outDir, "--result=" + Path.Combine(root, "item524-x.json"), archive);
                    var t = RunProcess(exe, appDir, "t", "--notify=off", "--result=" + Path.Combine(root, "item524-t.json"), archive);
                    var l = RunProcess(exe, appDir, "list", "--result=" + Path.Combine(root, "item524-l.json"), archive);
                    var d = RunProcess(exe, appDir, "detect", "--verify=on", "--result=" + Path.Combine(root, "item524-d.json"), archive);
                    Check("engine item524 passFiles wrong plus vaultPath good x/list/t/detect",
                        x.Exit == 0 && File.Exists(Path.Combine(outDir, "a.txt"))
                        && t.Exit == 0 && t.Out.Contains("\"status\":\"ok\"")
                        && l.Exit == 0 && l.Out.Contains("a.txt")
                        && d.Exit == 0 && d.Out.Contains("\"status\":\"ok\""),
                        "x=" + x.Exit + " t=" + t.Exit + " l=" + l.Exit + " d=" + d.Exit + " err=" + x.Err);
                }

                // --sz-vault-probe 只读探测子进程与启动密码库修复备份。
                {
                    var appDir = Path.Combine(root, "probe-cli");
                    copyCli(appDir);
                    var source = Path.Combine(appDir, "local.txt");
                    File.WriteAllText(source, "ProbePass\r\n", new UTF8Encoding(false));
                    var outFile = Path.Combine(appDir, "probe-out.txt");
                    var exe = Path.Combine(appDir, "ArcFlow.exe");
                    var ok = RunProcess(exe, appDir, "--sz-vault-probe", "--sz-vault-path=" + source,
                        "--sz-vault-probe-out=" + outFile);
                    var missingOut = Path.Combine(appDir, "probe-missing.txt");
                    var missing = RunProcess(exe, appDir, "--sz-vault-probe",
                        "--sz-vault-path=" + Path.Combine(appDir, "nope.txt"), "--sz-vault-probe-out=" + missingOut);
                    Check("engine vault probe subprocess statuses",
                        ok.Exit == 0 && File.Exists(outFile) && File.ReadAllText(outFile).Trim() == "ok"
                        && missing.Exit != 0 && File.Exists(missingOut) && File.ReadAllText(missingOut).Trim() == "missing",
                        "ok=" + ok.Exit + " missing=" + missing.Exit);
                }
                {
                    var appDir = Path.Combine(root, "startup-repair");
                    copyCli(appDir);
                    var iniPath = Path.Combine(appDir, "ArcFlow.ini");
                    File.WriteAllText(iniPath, "[set]\r\nzipDir=" + z7Dir + "\r\npassProbeEnabled=1\r\n"
                        + safeSettings + "[password]\r\n1=Alpha\r\n2=Alpha\r\n3=bad\uFFFD\r\n", new UTF8Encoding(false));
                    var archive = Path.Combine(appDir, "sample.zip");
                    File.Copy(Path.Combine(fx, "sample.zip"), archive);
                    var r = RunProcess(Path.Combine(appDir, "ArcFlow.exe"), appDir, "list",
                        "--result=" + Path.Combine(root, "startup-repair.json"), archive);
                    var backups = Directory.GetFiles(appDir, "ArcFlow.ini.passwordbak_*");
                    var repairedInfo = PasswordLibrary.ParsePasswordLibrary(File.ReadAllText(iniPath, Encoding.UTF8));
                    Check("engine startup repairs damaged password library with backup",
                        r.Exit == 0 && backups.Length == 1
                        && repairedInfo.Values.SequenceEqual(new[] { "Alpha" })
                        && r.Err.Contains("已自动修复密码库"),
                        "exit=" + r.Exit + " backups=" + backups.Length + " err=" + r.Err);
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }
    }
}
