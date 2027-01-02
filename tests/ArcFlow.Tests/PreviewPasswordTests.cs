using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Flow;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Preview;
using ArcFlow.Settings;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        private const string PreviewOuterPass = "PreviewOuter31";
        private const string PreviewInnerPass = "PreviewInner31";
        private const string PreviewSamePass = "PreviewSame31";
        private const string PreviewMissingPass = "PreviewMissing31";
        private const string PreviewEmbeddedPass = "PreviewEmbedded31";
        private const string PreviewSplitPass = "PreviewSplit31";
        private const string PreviewWrongA = "PreviewWrongA31";
        private const string PreviewWrongB = "PreviewWrongB31";

        private static string PreviewTestIni(string zipDir, string targetDir, int autoProbe, string extra)
        {
            return "[set]\r\nzipDir=" + zipDir + "\r\ntargetDir=" + targetDir
                + "\r\nextractToSameNameFolder=0\r\npreviewCache=0\r\npreviewAutoProbe=" + autoProbe
                + "\r\nembeddedAuto=1\r\nnesting=1\r\nnestingMuilt=1\r\npassProbeEnabled=1\r\npreviewPageSize=50\r\npreviewMaxNested=8\r\n"
                + "winrarFallback=0\r\nbsdtarFallback=0\r\ncopyTo=0\r\ndelSource=0\r\ndelWhenHasPass=0\r\ndelAfterCopy=0\r\n"
                + (extra ?? "");
        }

        private static void PreviewRun7z(string z7, string args, string cwd)
        {
            var made = RunTool(z7, args, cwd);
            if (made.ExitCode != 0)
                throw new InvalidOperationException("7z failed (" + made.ExitCode + "): " + args + " | " + made.Error);
        }

        private static string PreviewStringArray(List<string[]> messages, Func<string[], bool> predicate)
        {
            lock (messages)
                return String.Join(" || ", messages.Where(predicate).Select(m => String.Join("|", m)).ToArray());
        }

        private static bool PreviewWait(List<string[]> messages, Func<string[], bool> predicate, int ms = 15000)
        {
            return SpinWait.SpinUntil(() => PreviewHasMessage(messages, predicate), ms);
        }

        private static PreviewStandaloneHost PreviewHost(string[] archives, ConfigSnapshot config, List<string[]> messages,
            Action<string[]> filter = null, Func<VaultUnlockRequest, VaultCredential> vaultUnlock = null)
        {
            PreviewStandaloneHost host = null;
            host = new PreviewStandaloneHost(archives, config, 0,
                action => action(),
                fields =>
                {
                    lock (messages) messages.Add(fields);
                    if (filter != null) filter(fields);
                }, null, vaultUnlock);
            return host;
        }

        private static void TestPreviewPasswordFlow()
        {
            var z7 = selectedEngine;
            var z7Dir = Path.GetDirectoryName(z7);
            var fx = Path.Combine(FixtureDir, "fixtures");
            var root = Path.GetDirectoryName(TempPath("preview-password-flow"));
            try
            {
                var work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
                var arch = Directory.CreateDirectory(Path.Combine(root, "arch")).FullName;
                var outDir = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
                var splitWork = Directory.CreateDirectory(Path.Combine(work, "split")).FullName;
                var rnd = new Random(541);
                var payload = new byte[26000];
                rnd.NextBytes(payload);
                File.WriteAllBytes(Path.Combine(splitWork, "big.bin"), payload);
                File.WriteAllText(Path.Combine(splitWork, "secret.txt"), "preview secret payload", new UTF8Encoding(false));
                var splitHeader = Path.Combine(arch, "split-header.7z");
                var splitContent = Path.Combine(arch, "split-content.7z");
                var splitZip = Path.Combine(arch, "split.zip");
                PreviewRun7z(z7, "a -t7z -mhe=on -p" + PreviewSplitPass + " -v10k -bsp0 -bd -y \"" + splitHeader
                    + "\" big.bin secret.txt", splitWork);
                PreviewRun7z(z7, "a -t7z -p" + PreviewSplitPass + " -v10k -bsp0 -bd -y \"" + splitContent
                    + "\" big.bin secret.txt", splitWork);
                PreviewRun7z(z7, "a -tzip -mem=AES256 -p" + PreviewSplitPass + " -v10k -bsp0 -bd -y \"" + splitZip
                    + "\" big.bin secret.txt", splitWork);
                Check("preview split fixtures created",
                    File.Exists(splitHeader + ".001") && File.Exists(splitHeader + ".002")
                    && File.Exists(splitContent + ".002") && File.Exists(splitZip + ".002"));
                var singleHeader = Path.Combine(root, "single-header.7z");
                File.Copy(Path.Combine(fx, "secret-header.7z"), singleHeader);
                var singleAes = Path.Combine(root, "single-aes.zip");
                File.Copy(Path.Combine(fx, "secret-aes.zip"), singleAes);

                // Outer / inner synthetic archives.
                var sameWork = Directory.CreateDirectory(Path.Combine(work, "same")).FullName;
                File.WriteAllText(Path.Combine(sameWork, "deep-same.txt"), "deep same", new UTF8Encoding(false));
                PreviewRun7z(z7, "a -tzip -mem=AES256 -p" + PreviewSamePass + " -bsp0 -bd -y inner-same.zip deep-same.txt", sameWork);
                var sameInner = Path.Combine(sameWork, "inner-same.zip");
                var outerSame = Path.Combine(arch, "outer-same.zip");
                PreviewRun7z(z7, "a -tzip -mem=AES256 -p" + PreviewSamePass + " -bsp0 -bd -y \"" + outerSame
                    + "\" \"" + sameInner + "\"", sameWork);

                var diffWork = Directory.CreateDirectory(Path.Combine(work, "diff")).FullName;
                File.WriteAllText(Path.Combine(diffWork, "deep-diff.txt"), "deep diff", new UTF8Encoding(false));
                PreviewRun7z(z7, "a -tzip -mem=AES256 -p" + PreviewInnerPass + " -bsp0 -bd -y inner-diff.zip deep-diff.txt", diffWork);
                var diffInner = Path.Combine(diffWork, "inner-diff.zip");
                var outerDiff = Path.Combine(arch, "outer-diff.zip");
                PreviewRun7z(z7, "a -tzip -mem=AES256 -p" + PreviewOuterPass + " -bsp0 -bd -y \"" + outerDiff
                    + "\" \"" + diffInner + "\"", diffWork);

                var missWork = Directory.CreateDirectory(Path.Combine(work, "miss")).FullName;
                File.WriteAllText(Path.Combine(missWork, "deep-missing.txt"), "deep missing", new UTF8Encoding(false));
                PreviewRun7z(z7, "a -tzip -mem=AES256 -p" + PreviewMissingPass + " -bsp0 -bd -y inner-missing.zip deep-missing.txt", missWork);
                var missInner = Path.Combine(missWork, "inner-missing.zip");
                var outerMiss = Path.Combine(arch, "outer-missing.zip");
                PreviewRun7z(z7, "a -tzip -mem=AES256 -p" + PreviewOuterPass + " -bsp0 -bd -y \"" + outerMiss
                    + "\" \"" + missInner + "\"", missWork);

                var embedWork = Directory.CreateDirectory(Path.Combine(work, "embed")).FullName;
                File.WriteAllText(Path.Combine(embedWork, "deep-embed.txt"), "deep embed", new UTF8Encoding(false));
                PreviewRun7z(z7, "a -tzip -mem=AES256 -p" + PreviewEmbeddedPass + " -bsp0 -bd -y inner-embed.zip deep-embed.txt", embedWork);
                var innerEmbed = Path.Combine(embedWork, "inner-embed.zip");
                var imagePrefix = new byte[512];
                for (var i = 0; i < imagePrefix.Length; i++) imagePrefix[i] = (byte)(i * 7 + 3);
                imagePrefix[0] = 0xFF; imagePrefix[1] = 0xD8; imagePrefix[2] = 0xFF; imagePrefix[3] = 0xE0;
                var carrier = Path.Combine(embedWork, "carrier.jpg");
                using (var stream = File.Create(carrier))
                {
                    stream.Write(imagePrefix, 0, imagePrefix.Length);
                    var zipBytes = File.ReadAllBytes(innerEmbed);
                    stream.Write(zipBytes, 0, zipBytes.Length);
                }
                var outerEmbed = Path.Combine(arch, "outer-embed.zip");
                PreviewRun7z(z7, "a -tzip -bsp0 -bd -y \"" + outerEmbed + "\" \"" + carrier + "\"", embedWork);

                // Source categories stay internal and never appear in logs/cache.
                var sourceIni = PreviewTestIni(z7Dir, outDir, 0, "[password]\r\n1=LibPass\r\n");
                var sourceConfig = new ConfigSnapshot(Path.Combine(root, "source.ini"), root, sourceIni);
                var sourceSession = PasswordSession.Create(sourceConfig, "CliPass", null);
                Check("preview password session tracks candidate source",
                    sourceSession.SourceOf("CliPass") == "user" && sourceSession.SourceOf("LibPass") == "library");

                // --- A. Engine: split volumes, content verification, extraction reuse ---
                var libExtra = "[password]\r\n1=" + PreviewWrongA + "\r\n2=" + PreviewWrongB + "\r\n3=" + PreviewSplitPass + "\r\n";
                var splitConfig = new ConfigSnapshot("", root, PreviewTestIni(z7Dir, outDir, 0, libExtra));
                foreach (var pair in new[]
                {
                    Tuple.Create(splitHeader + ".001", "split header 7z"),
                    Tuple.Create(splitContent + ".001", "split content 7z"),
                    Tuple.Create(splitZip + ".001", "split zip")
                })
                {
                    var engineTemp = Directory.CreateDirectory(Path.Combine(root, "eng-" + pair.Item2.Replace(' ', '-'))).FullName;
                    using (var engine = new PreviewEngine(splitConfig, "", 0, () => false, engineTemp, Path.Combine(root, "cache-" + pair.Item2.Replace(' ', '-'))))
                    {
                        var events = new List<PreviewPasswordEvent>();
                        engine.PasswordEvent = ev => { lock (events) events.Add(ev); };
                        var listing = engine.Load(pair.Item1, false, true, "outer");
                        Check("preview auto unlocks " + pair.Item2,
                            listing != null && listing.Encrypted && listing.Files == 2
                            && engine.LastPassword.Outcome == "matched" && engine.LastPassword.Source == "library"
                            && engine.LastPassword.Tried == 3 && engine.VerifiedPassword(engine.Archive) == PreviewSplitPass,
                            listing == null ? "null" : ("files=" + listing.Files + " outcome=" + engine.LastPassword.Outcome
                                + " tried=" + engine.LastPassword.Tried + " src=" + engine.LastPassword.Source));
                        lock (events)
                            Check("preview progress events for " + pair.Item2,
                                events.Count(e => e.Kind == "trying" && e.Scope == "outer") == 3
                                && events.Any(e => e.Kind == "matched" && e.Password == PreviewSplitPass
                                    && e.Source == "library" && e.Scope == "outer"));
                        if (pair.Item1.EndsWith("split-content.7z.001", StringComparison.OrdinalIgnoreCase))
                        {
                            var committed = engine.Commit(engine.Archive, new[] { "secret.txt" }, outDir, true, "split-secret.txt");
                            Check("preview split content extraction reuses verified password",
                                committed.Success && committed.Outputs.Count == 1
                                && File.ReadAllText(committed.Outputs[0]).Contains("preview secret payload"),
                                "status=" + committed.Status + " err=" + String.Join("|",
                                    committed.Errors.Select(e => e.Message).ToArray()));
                        }
                        if (pair.Item1.EndsWith("split-header.7z.001", StringComparison.OrdinalIgnoreCase))
                        {
                            var smartOut = Directory.CreateDirectory(Path.Combine(root, "smart-split")).FullName;
                            var smart = engine.Smart(smartOut);
                            Check("preview split header smart extraction reuses verified password",
                                smart.Success && File.Exists(Path.Combine(smartOut, "secret.txt"))
                                && File.Exists(Path.Combine(smartOut, "big.bin")),
                                "status=" + smart.Status + " err=" + String.Join("|",
                                    smart.Errors.Select(e => e.Message).ToArray()));
                        }
                    }
                }

                // --- B. Host: split .7z.001 auto-try progress + found-password + no plaintext in logs/cache ---
                var splitMessages = new List<string[]>();
                PreviewStandaloneHost splitHost = null;
                try
                {
                    var splitIni = PreviewTestIni(z7Dir, outDir, 0,
                        "[password]\r\n1=" + PreviewWrongA + "\r\n2=" + PreviewWrongB + "\r\n3=" + PreviewSplitPass + "\r\n");
                    splitHost = PreviewHost(new[] { splitHeader + ".001" }, new ConfigSnapshot("", root, splitIni), splitMessages);
                    splitHost.SelectArchive(1);
                    Check("preview host split header auto load",
                        PreviewWait(splitMessages, m => m[0] == "state" && m[1].StartsWith("2 个文件")
                            && m[1].Contains("已加密") && m[5] == "0")
                        && PreviewWait(splitMessages, m => m[0] == "items" && m[1] == "0"
                            && m.Contains("big.bin") && m.Contains("secret.txt")),
                        PreviewStringArray(splitMessages, m => m[0] == "state" || m[0] == "password"));
                    Check("preview host split progress text",
                        PreviewHasMessage(splitMessages, m => m[0] == "password" && m[1] == "1"
                            && m[4].Contains("正在尝试密码库（第 3/3 条）")),
                        PreviewStringArray(splitMessages, m => m[0] == "password"));
                    Check("preview host found-password outer library",
                        PreviewHasMessage(splitMessages, m => m[0] == "found-password"
                            && m[1] == PreviewSplitPass && m[2] == "library" && m[3] == "outer"),
                        PreviewStringArray(splitMessages, m => m[0] == "found-password"));
                    Check("preview host password row cleared after hit",
                        PreviewHasMessage(splitMessages, m => m[0] == "password" && m[1] == "0"
                            && m[2] == "0" && m[4] == ""));
                }
                finally
                {
                    if (splitHost != null) splitHost.Dispose();
                }

                // --- C. External passFiles plaintext / INI + protected vault ask/restart/remember ---
                var plainPass = Path.Combine(root, "pass-plain.txt");
                File.WriteAllText(plainPass, PreviewWrongA + "\r\n" + PreviewSplitPass + "\r\n", new UTF8Encoding(false));
                var plainIniText = "[set]\r\nzipDir=" + z7Dir + "\r\ntargetDir=" + outDir
                    + "\r\npreviewCache=0\r\npreviewAutoProbe=0\r\npassProbeEnabled=1\r\n"
                    + "[passFiles]\r\n1=" + plainPass + "\r\n";
                var plainIniPath = Path.Combine(root, "plain.ini");
                File.WriteAllText(plainIniPath, plainIniText, new UTF8Encoding(false));
                var plainCfg = new ConfigSnapshot(plainIniPath, root, plainIniText);
                using (var engine = new PreviewEngine(plainCfg, "", 0, () => false,
                    Directory.CreateDirectory(Path.Combine(root, "plain-temp")).FullName, Path.Combine(root, "plain-cache")))
                {
                    var listing = engine.Load(splitHeader + ".001", false, true, "outer");
                    Check("preview external plaintext passFiles auto hit",
                        listing != null && engine.LastPassword.Outcome == "matched"
                        && engine.LastPassword.Source == "library" && engine.LastPassword.Tried == 2,
                        "listing=" + (listing == null ? "null" : "ok") + " outcome=" + engine.LastPassword.Outcome
                            + " tried=" + engine.LastPassword.Tried);
                }
                var iniPass = Path.Combine(root, "pass-ini.ini");
                File.WriteAllText(iniPass, "[password]\r\n1=" + PreviewWrongB + "\r\n2=" + PreviewSplitPass + "\r\n", new UTF8Encoding(false));
                var iniLibText = PreviewTestIni(z7Dir, outDir, 0, "[passFiles]\r\n1=" + iniPass + "\r\n");
                var iniLibCfg = new ConfigSnapshot(Path.Combine(root, "ini-lib.ini"), root, iniLibText);
                using (var engine = new PreviewEngine(iniLibCfg, "", 0, () => false,
                    Directory.CreateDirectory(Path.Combine(root, "inilib-temp")).FullName, Path.Combine(root, "inilib-cache")))
                {
                    var listing = engine.Load(splitContent + ".001", false, true, "outer");
                    Check("preview external INI passFiles auto hit",
                        listing != null && engine.LastPassword.Outcome == "matched"
                        && engine.LastPassword.Source == "library",
                        "listing=" + (listing == null ? "null" : "ok") + " outcome=" + engine.LastPassword.Outcome);
                }

                var salt = new byte[16];
                for (var i = 0; i < salt.Length; i++) salt[i] = (byte)(i * 9 + 5);
                var cred = PasswordVault.Derive("VaultPass123", salt);
                var vaultLibrary = "[password]\r\n1=" + PreviewWrongA + "\r\n2=" + PreviewSplitPass + "\r\n";
                foreach (var mode in new[] { "restart", "ask" })
                {
                    var sealedVault = PasswordVault.Seal(vaultLibrary, cred, mode);
                    var vaultText = PreviewTestIni(z7Dir, outDir, 0, "\r\n" + sealedVault + "\r\n");
                    var vaultIni = Path.Combine(root, "vault-" + mode + ".ini");
                    File.WriteAllText(vaultIni, vaultText, new UTF8Encoding(false));
                    var vaultCfg = new ConfigSnapshot(vaultIni, root, vaultText);
                    PasswordVaultRemember.Clear();
                    if (mode == "restart")
                        Check("preview restart vault seed remember", PasswordVaultRemember.Remember(vaultCfg, PasswordVault.Parse(sealedVault), cred));
                    var asks = 0;
                    var vaultMessages = new List<string[]>();
                    PreviewStandaloneHost vaultHost = null;
                    try
                    {
                        vaultHost = PreviewHost(new[] { splitHeader + ".001" }, vaultCfg, vaultMessages, null,
                            request =>
                            {
                                Interlocked.Increment(ref asks);
                                return PasswordVault.Unlock(request.Vault, "VaultPass123");
                            });
                        vaultHost.SelectArchive(1);
                        Check("preview " + mode + " vault auto unlock hit",
                            PreviewWait(vaultMessages, m => m[0] == "state" && m[1].StartsWith("2 个文件")
                                && m[1].Contains("已加密"))
                            && PreviewWait(vaultMessages, m => m[0] == "found-password"
                                && m[1] == PreviewSplitPass && m[2] == "library" && m[3] == "outer"),
                            "asks=" + asks + " " + PreviewStringArray(vaultMessages, m => m[0] == "state" || m[0] == "found-password" || m[0] == "password"));
                        if (mode == "restart")
                            Check("preview restart vault reuses remembered credential", asks == 0, "asks=" + asks);
                        else
                            Check("preview ask vault prompts once and does not remember",
                                asks == 1 && PasswordVaultRemember.TryLoad(vaultCfg) == null, "asks=" + asks);
                    }
                    finally
                    {
                        if (vaultHost != null) vaultHost.Dispose();
                        PasswordVaultRemember.Clear();
                    }
                }
                // restart without remember: prompt unlock must write the restart credential cache.
                {
                    var sealedRestart = PasswordVault.Seal(vaultLibrary, cred, "restart");
                    var vaultText = PreviewTestIni(z7Dir, outDir, 0, "\r\n" + sealedRestart + "\r\n");
                    var vaultIni = Path.Combine(root, "vault-restart-prompt.ini");
                    File.WriteAllText(vaultIni, vaultText, new UTF8Encoding(false));
                    var vaultCfg = new ConfigSnapshot(vaultIni, root, vaultText);
                    PasswordVaultRemember.Clear();
                    var asks = 0;
                    var vaultMessages = new List<string[]>();
                    PreviewStandaloneHost vaultHost = null;
                    try
                    {
                        vaultHost = PreviewHost(new[] { splitHeader + ".001" }, vaultCfg, vaultMessages, null,
                            request =>
                            {
                                Interlocked.Increment(ref asks);
                                return PasswordVault.Unlock(request.Vault, "VaultPass123");
                            });
                        vaultHost.SelectArchive(1);
                        Check("preview restart vault prompts then remembers",
                            PreviewWait(vaultMessages, m => m[0] == "state" && m[1].StartsWith("2 个文件"))
                            && asks == 1 && PasswordVaultRemember.TryLoad(vaultCfg) != null,
                            "asks=" + asks + " remembered=" + (PasswordVaultRemember.TryLoad(vaultCfg) != null));
                    }
                    finally
                    {
                        if (vaultHost != null) vaultHost.Dispose();
                        PasswordVaultRemember.Clear();
                    }
                }
                // ask vault cancelled: stays locked with manual entry, no crash.
                {
                    var sealedAsk = PasswordVault.Seal(vaultLibrary, cred, "ask");
                    var vaultText = PreviewTestIni(z7Dir, outDir, 0, "\r\n" + sealedAsk + "\r\n");
                    var vaultIni = Path.Combine(root, "vault-ask-cancel.ini");
                    File.WriteAllText(vaultIni, vaultText, new UTF8Encoding(false));
                    var vaultCfg = new ConfigSnapshot(vaultIni, root, vaultText);
                    PasswordVaultRemember.Clear();
                    var vaultMessages = new List<string[]>();
                    PreviewStandaloneHost vaultHost = null;
                    try
                    {
                        vaultHost = PreviewHost(new[] { splitHeader + ".001" }, vaultCfg, vaultMessages, null, request => null);
                        vaultHost.SelectArchive(1);
                        Check("preview ask vault cancel keeps locked entry",
                            PreviewWait(vaultMessages, m => m[0] == "state" && m[1] == "已加密 · 目录需要密码" && m[5] == "1")
                            && PreviewWait(vaultMessages, m => m[0] == "password" && m[2] == "1"
                                && m[4].Contains("密码库")),
                            PreviewStringArray(vaultMessages, m => m[0] == "state" || m[0] == "password"));
                    }
                    finally
                    {
                        if (vaultHost != null) vaultHost.Dispose();
                    }
                }

                // --- D. All candidates miss -> needs-password state + manual retry / wrong password ---
                var missMessages = new List<string[]>();
                PreviewStandaloneHost missHost = null;
                try
                {
                    var missIni = PreviewTestIni(z7Dir, outDir, 0,
                        "[password]\r\n1=" + PreviewWrongA + "\r\n2=" + PreviewWrongB + "\r\n");
                    missHost = PreviewHost(new[] { singleHeader }, new ConfigSnapshot("", root, missIni), missMessages);
                    missHost.SelectArchive(1);
                    Check("preview host all candidates miss stops at needs-password",
                        PreviewWait(missMessages, m => m[0] == "state" && m[1] == "已加密 · 目录需要密码" && m[5] == "1")
                        && PreviewWait(missMessages, m => m[0] == "tree" && m[2] == "需要密码才能查看目录")
                        && PreviewWait(missMessages, m => m[0] == "password" && m[2] == "1"
                            && m[4].Contains("密码库未命中（已试 2 条）"))
                        && PreviewHasMessage(missMessages, m => m[0] == "password" && m[1] == "1"
                            && m[4].Contains("正在尝试密码库（第 2/2 条）")),
                        PreviewStringArray(missMessages, m => m[0] == "state" || m[0] == "password" || m[0] == "tree"));
                    missHost.HandleUiMessage(new[] { "unlock", "WrongManual" });
                    Check("preview host wrong manual password shows wrong hint and keeps entry",
                        PreviewWait(missMessages, m => m[0] == "password" && m[2] == "1"
                            && m[4].Contains("密码不正确，请重试"))
                        && PreviewWait(missMessages, m => m[0] == "state" && m[1] == "已加密 · 目录需要密码"
                            && m[2] == "密码未能打开目录，请检查密码后重试。"),
                        PreviewStringArray(missMessages, m => m[0] == "state" || m[0] == "password"));
                    int beforeManual;
                    lock (missMessages) beforeManual = missMessages.Count;
                    missHost.HandleUiMessage(new[] { "unlock", "ArcFlowPass!" });
                    Check("preview host manual password retry loads content",
                        PreviewWait(missMessages, m => m[0] == "state" && m[1].StartsWith("1 个文件"))
                        && SpinWait.SpinUntil(() => PreviewHasMessageAfter(missMessages, beforeManual,
                            m => m[0] == "items" && m[1] == "0" && m.Contains("a.txt")), 12000)
                        && SpinWait.SpinUntil(() => PreviewHasMessageAfter(missMessages, beforeManual,
                            m => m[0] == "found-password" && m[1] == "ArcFlowPass!" && m[2] == "user" && m[3] == "outer"), 8000),
                        PreviewStringArray(missMessages, m => m[0] == "state" || m[0] == "found-password" || m[0] == "password"));
                }
                finally
                {
                    if (missHost != null) missHost.Dispose();
                }

                // --- E. Cancel during automatic password attempts (header-locked and content-encrypted) ---
                foreach (var cancelPair in new[]
                {
                    Tuple.Create(splitHeader + ".001", true, "split header"),
                    Tuple.Create(splitContent + ".001", false, "split content")
                })
                {
                    var cancelMessages = new List<string[]>();
                    PreviewStandaloneHost cancelHost = null;
                    var triggered = false;
                    try
                    {
                        var cancelIni = PreviewTestIni(z7Dir, outDir, 0,
                            "[password]\r\n1=" + PreviewWrongA + "\r\n2=" + PreviewWrongB + "\r\n3=" + PreviewSplitPass + "\r\n");
                        Action<string[]> filter = fields =>
                        {
                            if (!triggered && fields[0] == "password" && fields[1] == "1"
                                && fields.Length > 4 && fields[4].Contains("正在尝试密码库"))
                            {
                                triggered = true;
                                cancelHost.HandleUiMessage(new[] { "cancel-password" });
                            }
                        };
                        cancelHost = PreviewHost(new[] { cancelPair.Item1 },
                            new ConfigSnapshot("", root, cancelIni), cancelMessages, filter);
                        cancelHost.SelectArchive(1);
                        if (cancelPair.Item2)
                        {
                            Check("preview cancel header-locked stops at locked with cancel notice",
                                PreviewWait(cancelMessages, m => m[0] == "password" && m[2] == "1"
                                    && m[4].Contains("已取消密码库尝试，继续只读预览。"))
                                && PreviewHasMessage(cancelMessages, m => m[0] == "state" && m[1] == "已加密 · 目录需要密码")
                                && !PreviewHasMessage(cancelMessages, m => m[0] == "state" && m[1].Contains("个文件")),
                                PreviewStringArray(cancelMessages, m => m[0] == "state" || m[0] == "password"));
                        }
                        else
                        {
                            Check("preview cancel content-encrypted shows tree with cancel notice",
                                PreviewWait(cancelMessages, m => m[0] == "state" && m[1].StartsWith("2 个文件")
                                    && m[1].Contains("已加密"))
                                && PreviewWait(cancelMessages, m => m[0] == "password" && m[2] == "1"
                                    && m[4].Contains("已取消密码库尝试，继续只读预览。"))
                                && !PreviewHasMessage(cancelMessages, m => m[0] == "found-password" && m[1] == PreviewSplitPass),
                                PreviewStringArray(cancelMessages, m => m[0] == "state" || m[0] == "password"));
                        }
                    }
                    finally
                    {
                        if (cancelHost != null) cancelHost.Dispose();
                    }
                }

                // --- F. Inner reuse (same/different password), inner manual flow, embedded manual flow ---
                var innerLib = "[password]\r\n1=" + PreviewWrongA + "\r\n2=" + PreviewSamePass + "\r\n3="
                    + PreviewOuterPass + "\r\n4=" + PreviewInnerPass + "\r\n5=" + PreviewEmbeddedPass + "\r\n";
                var innerIni = PreviewTestIni(z7Dir, outDir, 1, innerLib);
                var innerCfg = new ConfigSnapshot("", root, innerIni);
                foreach (var pair in new[]
                {
                    Tuple.Create(outerSame, PreviewSamePass, "same password"),
                    Tuple.Create(outerDiff, PreviewInnerPass, "library password")
                })
                {
                    var messages = new List<string[]>();
                    PreviewStandaloneHost host = null;
                    try
                    {
                        host = PreviewHost(new[] { pair.Item1 }, innerCfg, messages);
                        host.SelectArchive(1);
                        Check("preview " + pair.Item3 + " inner auto unlock found-password",
                            PreviewWait(messages, m => m[0] == "found-password" && m[1] == pair.Item2
                                && m[2] == "library" && m[3] == "inner")
                            && PreviewWait(messages, m => m[0] == "items" && m[1] == "0"
                                && m.Length > 10 && m[4] == "nested" && m[10] == pair.Item2),
                            PreviewStringArray(messages, m => m[0] == "found-password" || m[0] == "items" || m[0] == "password"));
                        string nodeId = null;
                        lock (messages)
                        {
                            foreach (var m in messages.Where(x => x[0] == "items" && x[1] == "0").Reverse())
                            {
                                for (var i = 3; i + 7 < m.Length; i += 8)
                                    if (m[i + 1] == "nested" && m[i + 7] == pair.Item2) { nodeId = m[i]; break; }
                                if (nodeId != null) break;
                            }
                        }
                        if (nodeId != null)
                        {
                            int beforePage;
                            lock (messages) beforePage = messages.Count;
                            host.HandleUiMessage(new[] { "expand", nodeId });
                            Check("preview " + pair.Item3 + " inner children planned",
                                SpinWait.SpinUntil(() => PreviewHasMessageAfter(messages, beforePage,
                                    m => m[0] == "items" && m[1] == nodeId
                                        && m.Any(x => x == "deep-same.txt" || x == "deep-diff.txt")), 8000),
                                "nodeId=" + nodeId + " " + PreviewStringArray(messages, m => m[0] == "items" && m[1] == nodeId));
                        }
                        else Check("preview " + pair.Item3 + " nested node id", false);
                    }
                    finally
                    {
                        if (host != null) host.Dispose();
                    }
                }

                // Inner missing password: auto miss notice -> wrong manual -> correct manual -> children.
                {
                    var missInnerIni = PreviewTestIni(z7Dir, outDir, 1,
                        "[password]\r\n1=" + PreviewWrongA + "\r\n2=" + PreviewOuterPass + "\r\n");
                    var messages = new List<string[]>();
                    PreviewStandaloneHost host = null;
                    try
                    {
                        host = PreviewHost(new[] { outerMiss }, new ConfigSnapshot("", root, missInnerIni), messages);
                        host.SelectArchive(1);
                        Check("preview inner password miss keeps outer tree and shows notice",
                            PreviewWait(messages, m => m[0] == "state" && m[1].StartsWith("1 个文件"))
                            && PreviewWait(messages, m => m[0] == "password" && m[2] == "1"
                                && m[4].Contains("部分内层或内藏压缩包已加密"))
                            && !PreviewHasMessage(messages, m => m[0] == "found-password" && m[1] == PreviewMissingPass),
                            PreviewStringArray(messages, m => m[0] == "state" || m[0] == "password"));
                        string nodeId = null;
                        lock (messages)
                        {
                            var rootItems = messages.LastOrDefault(m => m[0] == "items" && m[1] == "0");
                            if (rootItems != null)
                                for (var i = 3; i + 7 < rootItems.Length; i += 8)
                                    if (rootItems[i + 2] == "inner-missing.zip") nodeId = rootItems[i];
                        }
                        Check("preview inner missing node present", nodeId != null);
                        if (nodeId != null)
                        {
                            host.HandleUiMessage(new[] { "unlock", "WrongInner31" });
                            Check("preview inner wrong manual password notice",
                                PreviewWait(messages, m => m[0] == "password" && m[2] == "1"
                                    && m[4].Contains("密码不正确，请重试")),
                                PreviewStringArray(messages, m => m[0] == "password"));
                            int beforeUnlock;
                            lock (messages) beforeUnlock = messages.Count;
                            host.HandleUiMessage(new[] { "unlock", PreviewMissingPass });
                            Check("preview inner manual password unlocks and tags node",
                                SpinWait.SpinUntil(() => PreviewHasMessageAfter(messages, beforeUnlock,
                                    m => m[0] == "found-password" && m[1] == PreviewMissingPass
                                        && m[2] == "user" && m[3] == "inner"), 12000)
                                && SpinWait.SpinUntil(() => PreviewHasMessageAfter(messages, beforeUnlock,
                                    m => m[0] == "update" && m[2] == nodeId && m.Length > 10
                                        && m[4] == "nested" && m[10] == PreviewMissingPass), 12000),
                                PreviewStringArray(messages, m => m[0] == "found-password" || m[0] == "update" || m[0] == "password" || m[0] == "error"));
                            int beforeExpand;
                            lock (messages) beforeExpand = messages.Count;
                            host.HandleUiMessage(new[] { "expand", nodeId });
                            Check("preview inner manual children planned",
                                SpinWait.SpinUntil(() => PreviewHasMessageAfter(messages, beforeExpand,
                                    m => m[0] == "items" && m[1] == nodeId && m.Any(x => x == "deep-missing.txt")), 12000),
                                PreviewStringArray(messages, m => m[0] == "items" && m[1] == nodeId));
                        }
                    }
                    finally
                    {
                        if (host != null) host.Dispose();
                    }
                }

                // Embedded archive missing password -> manual entry re-probes carrier and tags node.
                {
                    var embedIni = PreviewTestIni(z7Dir, outDir, 1,
                        "[password]\r\n1=" + PreviewWrongA + "\r\n2=" + PreviewWrongB + "\r\n");
                    var messages = new List<string[]>();
                    PreviewStandaloneHost host = null;
                    try
                    {
                        host = PreviewHost(new[] { outerEmbed }, new ConfigSnapshot("", root, embedIni), messages);
                        host.SelectArchive(1);
                        Check("preview embedded password miss shows notice",
                            PreviewWait(messages, m => m[0] == "state" && m[1].StartsWith("1 个文件"))
                            && PreviewWait(messages, m => m[0] == "password" && m[2] == "1"
                                && m[4].Contains("部分内层或内藏压缩包已加密")),
                            PreviewStringArray(messages, m => m[0] == "state" || m[0] == "password"));
                        string nodeId = null;
                        lock (messages)
                        {
                            var rootItems = messages.LastOrDefault(m => m[0] == "items" && m[1] == "0");
                            if (rootItems != null)
                                for (var i = 3; i + 7 < rootItems.Length; i += 8)
                                    if (rootItems[i + 2] == "carrier.jpg") nodeId = rootItems[i];
                        }
                        Check("preview embedded carrier node present", nodeId != null);
                        if (nodeId != null)
                        {
                            int beforeUnlock;
                            lock (messages) beforeUnlock = messages.Count;
                            host.HandleUiMessage(new[] { "unlock", PreviewEmbeddedPass });
                            Check("preview embedded manual password unlocks and tags node",
                                SpinWait.SpinUntil(() => PreviewHasMessageAfter(messages, beforeUnlock,
                                    m => m[0] == "found-password" && m[1] == PreviewEmbeddedPass
                                        && m[2] == "user" && m[3] == "embedded"), 15000)
                                && SpinWait.SpinUntil(() => PreviewHasMessageAfter(messages, beforeUnlock,
                                    m => m[0] == "update" && m[2] == nodeId && m.Length > 10
                                        && m[4] == "nested" && m[10] == PreviewEmbeddedPass), 12000),
                                PreviewStringArray(messages, m => m[0] == "found-password" || m[0] == "update"
                                    || m[0] == "password" || m[0] == "error"));
                            int beforeExpand;
                            lock (messages) beforeExpand = messages.Count;
                            host.HandleUiMessage(new[] { "expand", nodeId });
                            Check("preview embedded manual children planned",
                                SpinWait.SpinUntil(() => PreviewHasMessageAfter(messages, beforeExpand,
                                    m => m[0] == "items" && m[1] == nodeId && m.Any(x => x == "deep-embed.txt")), 12000),
                                PreviewStringArray(messages, m => m[0] == "items" && m[1] == nodeId));
                        }
                    }
                    finally
                    {
                        if (host != null) host.Dispose();
                    }
                }

                // --- G. No plaintext password leaks into preview flow trace or cache files ---
                var trace = FlowTraceStore.Read(FlowTraceStore.PreviewKind);
                var cacheDirs = Directory.GetDirectories(root, "cache-*").Concat(new[]
                {
                    Path.Combine(root, "plain-cache"), Path.Combine(root, "inilib-cache")
                }).Where(Directory.Exists).ToList();
                var secrets = new[]
                {
                    PreviewOuterPass, PreviewInnerPass, PreviewSamePass, PreviewMissingPass,
                    PreviewEmbeddedPass, PreviewSplitPass, PreviewWrongA, PreviewWrongB, "ArcFlowPass!", "VaultPass123"
                };
                var leaked = new List<string>();
                foreach (var secret in secrets)
                {
                    if (trace.IndexOf(secret, StringComparison.Ordinal) >= 0) leaked.Add("trace:" + secret);
                    foreach (var dir in cacheDirs)
                        foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                        {
                            try
                            {
                                var text = File.ReadAllText(file, Encoding.UTF8);
                                if (text.IndexOf(secret, StringComparison.Ordinal) >= 0) leaked.Add(file + ":" + secret);
                            }
                            catch { }
                        }
                }
                Check("preview password plaintext not in flow trace or caches",
                    leaked.Count == 0, String.Join("|", leaked.ToArray()));
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        }
    }
}
