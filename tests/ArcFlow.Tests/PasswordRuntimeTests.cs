using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using ArcFlow.Core.Util;
using ArcFlow.Core.Watch;
using ArcFlow.Settings;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        private static ConfigSnapshot SealedVaultConfig(string root, string name, string mode, string library,
            out VaultCredential credential, string extra = "")
        {
            var salt = new byte[16];
            for (var i = 0; i < salt.Length; i++) salt[i] = (byte)(i * 11 + 3);
            credential = PasswordVault.Derive("VaultPass123", salt);
            var sealedText = PasswordVault.Seal(library, credential, mode);
            var iniPath = Path.Combine(root, name + ".ini");
            var text = "[set]\r\npassProbeEnabled=1\r\ndynamicPassSort=0\r\nautoAddPass=0\r\n" + extra + "\r\n" + sealedText;
            File.WriteAllText(iniPath, text, new UTF8Encoding(false));
            return new ConfigSnapshot(iniPath, root, text);
        }

        private static void TestPasswordRuntimePure()
        {
            var root = Path.GetDirectoryName(TempPath("pwrt"));
            try
            {
                // 剪贴板候选限制：长度 < 100、去除换行并 Trim。
                Eq("pw clipboard strips newlines", "ClipPass", PasswordSession.FormatClipboard("  ClipPass\r\n"));
                Eq("pw clipboard rejects 100 chars", "", PasswordSession.FormatClipboard(new string('x', 100)));
                Eq("pw clipboard accepts 99 chars", new string('x', 99), PasswordSession.FormatClipboard(new string('x', 99)));
                Eq("pw clipboard trims multiline", "line1line2", PasswordSession.FormatClipboard(" line1\r\nline2 "));
                Eq("pw clipboard rejects empty", "", PasswordSession.FormatClipboard(""));
                var freeConfig = new ConfigSnapshot(Path.Combine(root, "free.ini"), root,
                    "[set]\r\npassProbeEnabled=1\r\n");
                var freeSession = PasswordSession.Create(freeConfig, "", null);
                Check("pw unprotected empty library never reports locked",
                    freeSession.Issue == "" && freeSession.LibraryStatus == "ok"
                    && freeSession.CandidateCount == 0 && !freeSession.VaultProtected,
                    freeSession.Issue + "/" + freeSession.LibraryStatus);

                // 候选顺序：命令密码 → lastPass → 剪贴板 → 主库 → 额外字典。
                var dict = Path.Combine(root, "dict.txt");
                File.WriteAllText(dict, "DictOne\r\nDictTwo\r\nAlpha\r\n", new UTF8Encoding(false));
                var orderIni = Path.Combine(root, "order.ini");
                var orderText = "[set]\r\npassProbeEnabled=1\r\npassDictFile=" + dict + "\r\n"
                    + "[password]\r\n1=Alpha\r\n2=Beta\r\n[temp]\r\nlastPass=LastPass\r\n";
                File.WriteAllText(orderIni, orderText, new UTF8Encoding(false));
                var orderConfig = new ConfigSnapshot(orderIni, root, orderText);
                var oldClip = PasswordSession.ClipboardReader;
                try
                {
                    PasswordSession.ClipboardReader = () => " ClipPass\n";
                    var session = PasswordSession.Create(orderConfig, "CmdPass", null);
                    Check("pw candidate order command,lastPass,clip,library,extras",
                        session.Candidates.SequenceEqual(new[] { "CmdPass", "LastPass", "ClipPass", "Alpha", "Beta", "DictOne", "DictTwo" }),
                        string.Join("|", session.Candidates.ToArray()));
                    Check("pw primary/extra split with clipboard",
                        session.PrimaryCandidates.SequenceEqual(new[] { "CmdPass", "LastPass", "ClipPass", "Alpha", "Beta" })
                        && session.ExtraCandidates.SequenceEqual(new[] { "DictOne", "DictTwo" }),
                        "primary=" + string.Join("|", session.PrimaryCandidates.ToArray())
                        + " extra=" + string.Join("|", session.ExtraCandidates.ToArray()));
                }
                finally { PasswordSession.ClipboardReader = oldClip; }
                var noClip = PasswordSession.Create(orderConfig, "", null);
                Check("pw empty clipboard adds no candidate", noClip.Candidates.SequenceEqual(new[] { "LastPass", "Alpha", "Beta", "DictOne", "DictTwo" }),
                    string.Join("|", noClip.Candidates.ToArray()));

                // addDir2Pass 目录名候选。
                var dirCfg = new ConfigSnapshot(orderIni, root, "[set]\r\naddDir2Pass=1\r\n");
                var dirCands = ExtractionService.DirectoryPasswordCandidates(dirCfg, Path.Combine(root, "FolderPass", "a.zip"));
                var offCands = ExtractionService.DirectoryPasswordCandidates(orderConfig, Path.Combine(root, "FolderPass", "a.zip"));
                Check("pw addDir2Pass directory candidate", dirCands.Count == 1 && dirCands[0] == "FolderPass"
                    && offCands.Count == 0, string.Join("|", dirCands.ToArray()));

                // 字典编码检测与行上限。
                Eq("pw dictionary max lines constant", 2000000, PasswordDictionary.DefaultMaxLines);
                var bomFile = Path.Combine(root, "bom.txt");
                File.WriteAllBytes(bomFile, new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("中文密码\r\nsecond\r\n")).ToArray());
                var encUtf8 = PasswordDictionary.DetectEncoding(bomFile);
                int rawUsed;
                var bomLines = PasswordDictionary.ReadCandidates(bomFile, 10, out rawUsed);
                Check("pw dictionary utf8 bom lines", encUtf8.CodePage == 65001 && bomLines.Count == 2
                    && bomLines[0] == "中文密码" && bomLines[1] == "second" && rawUsed == 2,
                    encUtf8.CodePage + "/" + string.Join("|", bomLines.ToArray()));
                var u16File = Path.Combine(root, "u16.txt");
                File.WriteAllBytes(u16File, Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("alpha\r\nbeta\r\n")).ToArray());
                var enc16 = PasswordDictionary.DetectEncoding(u16File);
                var u16Lines = PasswordDictionary.ReadCandidates(u16File, 10, out rawUsed);
                Check("pw dictionary utf16 bom lines", enc16.CodePage == 1200 && u16Lines.SequenceEqual(new[] { "alpha", "beta" })
                    && rawUsed == 2, enc16.CodePage + "/" + string.Join("|", u16Lines.ToArray()));
                var ansiFile = Path.Combine(root, "ansi.txt");
                File.WriteAllBytes(ansiFile, Encoding.Default.GetBytes("ansi-pass\r\nother\r\n"));
                var ansiLines = PasswordDictionary.ReadCandidates(ansiFile, 1, out rawUsed);
                Check("pw dictionary raw line cap", ansiLines.Count == 1 && ansiLines[0] == "ansi-pass" && rawUsed == 1,
                    "lines=" + ansiLines.Count + " raw=" + rawUsed);
                var emptyLineFile = Path.Combine(root, "emptylines.txt");
                File.WriteAllText(emptyLineFile, "\r\nfirst\r\n\r\nsecond\r\n", new UTF8Encoding(false));
                var emptyLines = PasswordDictionary.ReadCandidates(emptyLineFile, 4, out rawUsed);
                Check("pw dictionary skips empty lines but counts raw", emptyLines.SequenceEqual(new[] { "first", "second" }) && rawUsed == 4,
                    "lines=" + string.Join("|", emptyLines.ToArray()) + " raw=" + rawUsed);

                TestPasswordMaintenancePure(root);
                TestPasswordProbeTail(root);
                TestExternalVaultRuntime(root);
                TestSettingsPasswordMigration(root);
                TestItem524Sources(root);
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        private static void TestPasswordMaintenancePure(string root)
        {
            // 内置明文库：autoAddPass + dynamicPassSort + 计数 + 排序。
            var ini = Path.Combine(root, "maint-internal.ini");
            var text = "[set]\r\npassProbeEnabled=1\r\nautoAddPass=1\r\ndynamicPassSort=1\r\nautoRemovePass=0\r\n"
                + "[password]\r\n1=old-one\r\n2=old-two\r\n[passwordSort]\r\n1=1\r\n2=3\r\n[temp]\r\nlastPass=old-two\r\n";
            File.WriteAllText(ini, text, new UTF8Encoding(false));
            var config = new ConfigSnapshot(ini, root, text);
            var session = PasswordSession.Create(config, "", null);
            var maint = PasswordMaintenance.For(config, session);
            maint.RecordSuccess("old-one", "7-Zip");
            maint.RecordSuccess("new-one", "7-Zip");
            maint.Finish();
            var stored = PasswordLibrary.ParsePasswordLibrary(File.ReadAllText(ini, Encoding.UTF8));
            Check("pw maintain internal autoAdd/sort",
                stored.Values.SequenceEqual(new[] { "old-two", "old-one", "new-one" })
                && stored.Counts[0] == 3 && stored.Counts[1] == 2 && stored.Counts[2] == 1
                && stored.LastPass == "new-one" && maint.LastWarning == "",
                string.Join("|", stored.Values.ToArray()) + " counts=" + string.Join(",", stored.Counts.Select(c => c.ToString()).ToArray())
                + " last=" + stored.LastPass + " warn=" + maint.LastWarning);

            // autoRemovePass 裁剪保留上限。
            var trimIni = Path.Combine(root, "maint-trim.ini");
            var trimText = "[set]\r\npassProbeEnabled=1\r\nautoAddPass=1\r\ndynamicPassSort=1\r\nautoRemovePass=2\r\n"
                + "[password]\r\n1=a\r\n2=b\r\n3=c\r\n4=d\r\n[passwordSort]\r\n1=1\r\n2=5\r\n3=4\r\n4=2\r\n";
            File.WriteAllText(trimIni, trimText, new UTF8Encoding(false));
            var trimConfig = new ConfigSnapshot(trimIni, root, trimText);
            var trimMaint = PasswordMaintenance.For(trimConfig, PasswordSession.Create(trimConfig, "", null));
            trimMaint.RecordSuccess("d", "7-Zip");
            trimMaint.Finish();
            var trimmed = PasswordLibrary.ParsePasswordLibrary(File.ReadAllText(trimIni, Encoding.UTF8));
            Check("pw maintain autoRemovePass trims", trimmed.Values.SequenceEqual(new[] { "b", "c" })
                && trimmed.Counts[0] == 5 && trimmed.Counts[1] == 4,
                string.Join("|", trimmed.Values.ToArray()));

            // 保护库写回（加密保存），锁定库绝不写入。
            var salt = new byte[16];
            for (var i = 0; i < salt.Length; i++) salt[i] = (byte)(i + 9);
            var credential = PasswordVault.Derive("VaultPass123", salt);
            var sealedAsk = PasswordVault.Seal("[password]\r\n1=alpha\r\n[passwordSort]\r\n1=0\r\n[temp]\r\nlastPass=alpha\r\n", credential, "ask");
            var vaultIni = Path.Combine(root, "maint-vault.ini");
            var vaultText = "[set]\r\npassProbeEnabled=1\r\nautoAddPass=1\r\ndynamicPassSort=1\r\n\r\n" + sealedAsk;
            File.WriteAllText(vaultIni, vaultText, new UTF8Encoding(false));
            var vaultConfig = new ConfigSnapshot(vaultIni, root, vaultText);
            var vaultSession = PasswordSession.Create(vaultConfig, "", credential);
            var vaultMaint = PasswordMaintenance.For(vaultConfig, vaultSession);
            vaultMaint.RecordSuccess("vault-new", "7-Zip");
            vaultMaint.Finish();
            var sealedAfter = File.ReadAllText(vaultIni, Encoding.UTF8);
            var unlocked = PasswordLibrary.ParsePasswordLibrary(sealedAfter, credential);
            Check("pw maintain protected vault writes sealed",
                sealedAfter.Contains("[passwordVault]") && unlocked.Values.Contains("vault-new")
                && unlocked.LastPass == "vault-new" && !sealedAfter.Contains("vault-new"),
                string.Join("|", unlocked.Values.ToArray()));
            var lockedConfig = new ConfigSnapshot(vaultIni, root, sealedAfter);
            var lockedSession = PasswordSession.Create(lockedConfig, "", null);
            var lockedMaint = PasswordMaintenance.For(lockedConfig, lockedSession);
            lockedMaint.RecordSuccess("must-not-write", "7-Zip");
            lockedMaint.Finish();
            Check("pw maintain locked vault never writes",
                lockedSession.Issue == "密码库已锁定，无可用密码"
                && File.ReadAllText(vaultIni, Encoding.UTF8) == sealedAfter
                && lockedMaint.LastWarning == "");

            // 外部主库：写回 + [passwordMeta] 计数 + 排序 + 只读失败不改坏原库。
            var extDir = Path.Combine(root, "maint-ext");
            Directory.CreateDirectory(extDir);
            var extFile = Path.Combine(extDir, "passwords.txt");
            var extIni = Path.Combine(extDir, "ArcFlow.ini");
            File.WriteAllText(extFile, "SynthAlpha\r\nSynthBeta\r\nArcFlowPass!\r\n", new UTF8Encoding(false));
            var betaKey = PasswordLibrary.PasswordMetaKey("SynthBeta");
            var extText = "[set]\r\npassProbeEnabled=1\r\nautoAddPass=1\r\ndynamicPassSort=1\r\nautoRemovePass=0\r\nvaultPath=" + extFile + "\r\n"
                + "[passFiles]\r\n1=" + extFile + "\r\n"
                + "[passwordMeta]\r\n" + betaKey + "=5|0\r\n[temp]\r\nlastPass=SynthBeta\r\n";
            File.WriteAllText(extIni, extText, new UTF8Encoding(false));
            var extConfig = new ConfigSnapshot(extIni, extDir, extText);
            var extMaint = PasswordMaintenance.For(extConfig, PasswordSession.Create(extConfig, "", null));
            extMaint.RecordSuccess("ArcFlowPass!", "7-Zip");
            extMaint.RecordSuccess("SynthGamma", "7-Zip");
            extMaint.Finish();
            var extLines = File.ReadAllText(extFile, Encoding.UTF8).Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
            var extIniAfter = File.ReadAllText(extIni, Encoding.UTF8);
            var gammaKey = PasswordLibrary.PasswordMetaKey("SynthGamma");
            var passKey = PasswordLibrary.PasswordMetaKey("ArcFlowPass!");
            var extMeta = PasswordLibrary.ReadExternalPasswordMetadata(extIniAfter);
            Check("pw maintain external sort/meta",
                extLines.SequenceEqual(new[] { "SynthBeta", "ArcFlowPass!", "SynthGamma", "SynthAlpha" })
                && extMeta.Counts[betaKey] == 5 && extMeta.Counts[passKey] == 1 && extMeta.Counts[gammaKey] == 1
                && extMeta.LastPass == "SynthGamma" && extMaint.LastWarning == ""
                && !PasswordLibrary.PasswordIniSection(extIniAfter, "passwordMeta").Contains("ArcFlowPass!"),
                string.Join("|", extLines) + " warn=" + extMaint.LastWarning);
            File.SetAttributes(extFile, FileAttributes.ReadOnly);
            var beforeReadonly = File.ReadAllText(extFile, Encoding.UTF8);
            var failMaint = PasswordMaintenance.For(extConfig, PasswordSession.Create(extConfig, "", null));
            failMaint.RecordSuccess("SynthDelta", "7-Zip");
            failMaint.Finish();
            File.SetAttributes(extFile, FileAttributes.Normal);
            Check("pw maintain external readonly fails safely",
                failMaint.LastWarning.Contains("回写失败")
                && File.ReadAllText(extFile, Encoding.UTF8) == beforeReadonly,
                "warn=" + failMaint.LastWarning);
        }

        private static void TestExternalVaultRuntime(string root)
        {
            // 外部探测：本地 ok/empty/missing 与模拟超时（不访问真实 NAS）。
            var extDir = Path.Combine(root, "probe");
            Directory.CreateDirectory(extDir);
            var localFile = Path.Combine(extDir, "pw.txt");
            File.WriteAllText(localFile, "alpha\r\n", new UTF8Encoding(false));
            PasswordExternalProbe.ClearCache();
            var ok = PasswordExternalProbe.Probe(localFile, extDir, 200);
            Check("pw external probe local ok", ok.Status == "ok" && ok.Text.Contains("alpha"));
            var emptyFile = Path.Combine(extDir, "empty.txt");
            File.WriteAllText(emptyFile, "");
            PasswordExternalProbe.ClearCache();
            Check("pw external probe local empty", PasswordExternalProbe.Probe(emptyFile, extDir, 200).Status == "empty");
            PasswordExternalProbe.ClearCache();
            Check("pw external probe local missing", PasswordExternalProbe.Probe(Path.Combine(extDir, "none.txt"), extDir, 200).Status == "missing");

            var oldTimeout = PasswordExternalProbe.DefaultTimeoutMs;
            var oldReader = PasswordExternalProbe.ReadOverride;
            try
            {
                PasswordExternalProbe.DefaultTimeoutMs = 40;
                PasswordExternalProbe.ReadOverride = path => { Thread.Sleep(400); return ""; };
                PasswordExternalProbe.ClearCache();
                var sw = Stopwatch.StartNew();
                var timeout = PasswordExternalProbe.Probe(localFile, extDir, 40, true);
                sw.Stop();
                Check("pw external probe timeout bounded",
                    timeout.Status == "timeout" && sw.ElapsedMilliseconds < 1000,
                    timeout.Status + "/" + sw.ElapsedMilliseconds);
            }
            finally
            {
                PasswordExternalProbe.ReadOverride = null;
                PasswordExternalProbe.DefaultTimeoutMs = oldTimeout;
                PasswordExternalProbe.ClearCache();
            }

            // 设置宿主：外部库超时/恢复状态、额外文件合并显示、元数据写回。
            var hostDir = Path.Combine(root, "host-pw");
            Directory.CreateDirectory(hostDir);
            var primary = Path.Combine(hostDir, "primary.txt");
            var extra = Path.Combine(hostDir, "extra.txt");
            File.WriteAllText(primary, "HostOne\r\nHostTwo\r\n", new UTF8Encoding(false));
            File.WriteAllText(extra, "HostExtra\r\nHostTwo\r\n", new UTF8Encoding(false));
            var hostIni = Path.Combine(hostDir, "ArcFlow.ini");
            File.WriteAllText(hostIni, "[set]\r\npassProbeEnabled=1\r\n[passFiles]\r\n1=" + primary + "\r\n2=" + extra + "\r\n", new UTF8Encoding(false));
            var messages = new List<string[]>();
            Func<WatchOwnerInfo> noOwner = () => null;
            Func<WatchOwnerInfo, bool, int, bool> noStop = (owner, same, timeout) => true;
            Action noStart = () => { };
            Func<WatchOwnerInfo, bool> noRefresh = owner => true;
            var host = new SettingsStandaloneHost(hostDir, values => { lock (messages) messages.Add(values); }, new MemoryRunKeyStore(),
                noOwner, noStop, noStart, noRefresh);
            host.HandleUiMessage(new[] { "password-list" });
            var list = messages.FirstOrDefault(m => m[0] == "passwords");
            Check("pw settings merges extra password file",
                list != null && list.Contains("HostOne") && list.Contains("HostTwo") && list.Contains("HostExtra")
                && File.ReadAllText(primary, Encoding.UTF8).Contains("HostExtra"),
                list == null ? "no list" : string.Join("|", list.Skip(4).Where((v, i) => i % 3 == 0).ToArray()));

            // 分类 + 使用次数（外部 metadata 写回）。
            messages.Clear();
            host.HandleUiMessage(new[] { "password-category-change", "add", "Work" });
            var categoryId = "1";
            var afterCategory = messages.LastOrDefault(m => m[0] == "passwords-changed");
            if (afterCategory != null && afterCategory.Length > 2)
            {
                for (var i = 2; i + 1 < afterCategory.Length; i += 2)
                    if (afterCategory[i + 1] == "Work") { categoryId = afterCategory[i]; break; }
            }
            messages.Clear();
            host.HandleUiMessage(new[] { "password-change", "add", "HostCategorized", categoryId });
            var meta = PasswordLibrary.ReadExternalPasswordMetadata(File.ReadAllText(hostIni, Encoding.UTF8));
            var catKey = PasswordLibrary.PasswordMetaKey("HostCategorized");
            Check("pw settings external category metadata",
                meta.CategoryIds.ContainsKey(catKey) && meta.CategoryIds[catKey] == 1
                && File.ReadAllText(primary, Encoding.UTF8).Contains("HostCategorized")
                && !PasswordLibrary.PasswordIniSection(File.ReadAllText(hostIni, Encoding.UTF8), "passwordMeta").Contains("HostCategorized"),
                "cid=" + categoryId);

            // 超时状态 + 清除旧状态。
            var timeoutMessages = new List<string[]>();
            var timeoutHost = new SettingsStandaloneHost(hostDir, values => { lock (timeoutMessages) timeoutMessages.Add(values); }, new MemoryRunKeyStore(),
                noOwner, noStop, noStart, noRefresh);
            try
            {
                PasswordExternalProbe.DefaultTimeoutMs = 40;
                PasswordExternalProbe.ReadOverride = path => { Thread.Sleep(400); return ""; };
                PasswordExternalProbe.ClearCache();
                timeoutHost.HandleUiMessage(new[] { "password-list" });
                Check("pw settings external timeout status",
                    timeoutMessages.Any(m => m[0] == "status" && m[1].StartsWith("密码库读取超时（网络共享无响应）：", StringComparison.Ordinal)),
                    string.Join("|", timeoutMessages.Where(m => m[0] == "status").Select(m => m[1]).ToArray()));
                PasswordExternalProbe.ReadOverride = null;
                PasswordExternalProbe.ClearCache();
                timeoutMessages.Clear();
                timeoutHost.HandleUiMessage(new[] { "password-list" });
                Check("pw settings external recovers clears status",
                    timeoutMessages.Any(m => m[0] == "clear-password-read-status"),
                    string.Join("|", timeoutMessages.Select(m => m[0]).ToArray()));
            }
            finally
            {
                PasswordExternalProbe.ReadOverride = null;
                PasswordExternalProbe.DefaultTimeoutMs = oldTimeout;
                PasswordExternalProbe.ClearCache();
            }

            // SetVaultLocation 迁移（内部 → 外部 → 内部；外部合并）。
            var migDir = Path.Combine(root, "vault-migration");
            Directory.CreateDirectory(migDir);
            var migIni = Path.Combine(migDir, "ArcFlow.ini");
            var migText = "[set]\r\npassProbeEnabled=1\r\n[password]\r\n1=alpha\r\n2=beta\r\n"
                + "[passwordSort]\r\n1=2\r\n2=0\r\n[passwordCategories]\r\nlastId=1\r\n1=Work\r\n"
                + "[passwordCategory]\r\n1=1\r\n[temp]\r\nlastPass=beta\r\n";
            File.WriteAllText(migIni, migText, new UTF8Encoding(false));
            var targetExt = Path.Combine(migDir, "external.txt");
            Check("pw SetVaultLocation internal to external",
                PasswordLibraryStore.SetVaultLocation(migIni, migDir, targetExt, null)
                && File.Exists(targetExt));
            var extData = PasswordLibrary.ReadExternalPasswordLibrary(
                IniDocument.Load(migIni), migDir);
            var migIniText = File.ReadAllText(migIni, Encoding.UTF8);
            Check("pw SetVaultLocation external metadata",
                extData.Values.SequenceEqual(new[] { "alpha", "beta" }) && extData.Counts[0] == 2
                && extData.Memberships["alpha"] == 1 && extData.LastPass == "beta"
                && migIniText.Contains("vaultPath=" + targetExt)
                && !migIniText.Contains("\r\n[password]\r\n")
                && migIniText.Contains("[passwordMeta]"),
                string.Join("|", extData.Values.ToArray()));
            var target2 = Path.Combine(migDir, "external2.txt");
            File.WriteAllText(target2, "gamma\r\n", new UTF8Encoding(false));
            Check("pw SetVaultLocation external merge other",
                PasswordLibraryStore.SetVaultLocation(migIni, migDir, target2, null)
                && File.ReadAllText(target2, Encoding.UTF8).Contains("alpha")
                && File.ReadAllText(target2, Encoding.UTF8).Contains("beta")
                && File.ReadAllText(target2, Encoding.UTF8).Contains("gamma"));
            Check("pw SetVaultLocation external to internal",
                PasswordLibraryStore.SetVaultLocation(migIni, migDir, "", null));
            var backIni = IniDocument.Load(migIni);
            var backInfo = PasswordLibrary.ParsePasswordLibrary(File.ReadAllText(migIni, Encoding.UTF8));
            Check("pw SetVaultLocation back internal",
                PasswordLibrary.ExternalVaultPath(backIni, migDir) == ""
                && backInfo.Values.Contains("alpha") && backInfo.Values.Contains("gamma")
                && backInfo.Categories.ContainsKey(1),
                string.Join("|", backInfo.Values.ToArray()));

            // 启动修复损坏密码库并备份 passwordbak_*。
            var repairDir = Path.Combine(root, "vault-repair");
            Directory.CreateDirectory(repairDir);
            var repairIni = Path.Combine(repairDir, "ArcFlow.ini");
            var broken = "[set]\r\nkeep=1\r\n[password]\r\n1=alpha\r\n2=alpha\r\n3=bad\uFFFD\r\n[temp]\r\nlastPass=alpha\r\n";
            File.WriteAllText(repairIni, broken, new UTF8Encoding(false));
            var repaired = PasswordLibraryStore.RepairPasswordDatabase(repairIni, repairDir);
            var fixedInfo = PasswordLibrary.ParsePasswordLibrary(File.ReadAllText(repairIni, Encoding.UTF8));
            Check("pw repair backs up and rewrites damaged library",
                repaired.Repaired && File.Exists(repaired.BackupPath)
                && Path.GetFileName(repaired.BackupPath).Contains(".passwordbak_")
                && File.ReadAllText(repaired.BackupPath, Encoding.UTF8) == broken
                && fixedInfo.Values.SequenceEqual(new[] { "alpha" })
                && File.ReadAllText(repairIni, Encoding.UTF8).Contains("keep=1"),
                repaired.BackupPath);
            var again = PasswordLibraryStore.RepairPasswordDatabase(repairIni, repairDir);
            Check("pw repair idempotent", !again.Repaired && again.BackupPath == "");
            var extRepairIni = Path.Combine(repairDir, "ext-repair.ini");
            File.WriteAllText(extRepairIni, "[set]\r\nvaultPath=" + targetExt + "\r\n[password]\r\n1=alpha\r\n2=alpha\r\n", new UTF8Encoding(false));
            Check("pw repair skips external library",
                !PasswordLibraryStore.RepairPasswordDatabase(extRepairIni, repairDir).Repaired);
        }

        private static void TestItem524Sources(string root)
        {
            var dir = Path.Combine(root, "item524");
            Directory.CreateDirectory(dir);
            var good = Path.Combine(dir, "good.txt");
            var wrong = Path.Combine(dir, "wrong.txt");
            var extra = Path.Combine(dir, "extra.txt");
            File.WriteAllText(good, "GoodPass\r\n", new UTF8Encoding(false));
            File.WriteAllText(wrong, "WrongPass\r\n", new UTF8Encoding(false));
            File.WriteAllText(extra, "ExtraPass\r\n", new UTF8Encoding(false));
            var iniPath = Path.Combine(dir, "ArcFlow.ini");
            var wrongPassFiles = "[set]\r\npassProbeEnabled=1\r\nvaultPath=" + good + "\r\n"
                + "[passFiles]\r\n1=" + wrong + "\r\n2=" + extra + "\r\n";
            var session = PasswordSession.Create(new ConfigSnapshot(iniPath, dir, wrongPassFiles), "", null);
            Check("item524 wrong passFiles primary plus vaultPath good",
                session.Candidates.Contains("GoodPass") && session.Candidates.Contains("WrongPass")
                && session.Candidates.Contains("ExtraPass")
                && session.PrimaryCandidates.Contains("GoodPass")
                && session.ExtraCandidates.Contains("WrongPass")
                && session.ExternalPath == Path.GetFullPath(good),
                string.Join("|", session.Candidates.ToArray()));
            var reverse = "[set]\r\npassProbeEnabled=1\r\nvaultPath=" + wrong + "\r\n"
                + "[passFiles]\r\n1=" + good + "\r\n";
            var session2 = PasswordSession.Create(new ConfigSnapshot(iniPath, dir, reverse), "", null);
            Check("item524 wrong vaultPath plus passFiles good",
                session2.Candidates.Contains("GoodPass") && session2.Candidates.Contains("WrongPass"),
                string.Join("|", session2.Candidates.ToArray()));
            var missingVault = Path.Combine(dir, "missing-vault.txt");
            var missingPrimary = "[set]\r\npassProbeEnabled=1\r\nvaultPath=" + missingVault + "\r\n"
                + "[passFiles]\r\n1=" + good + "\r\n";
            var session3 = PasswordSession.Create(new ConfigSnapshot(iniPath, dir, missingPrimary), "", null);
            Check("item524 missing vaultPath falls back to passFiles primary",
                session3.ExternalPath == Path.GetFullPath(good) && session3.Candidates.Contains("GoodPass"),
                session3.ExternalPath + "/" + session3.LibraryStatus);
            var previewDir = Path.Combine(dir, "app");
            Directory.CreateDirectory(previewDir);
            var previewIni = Path.Combine(previewDir, "ArcFlow.ini");
            File.WriteAllText(previewIni, wrongPassFiles, new UTF8Encoding(false));
            var previewCfg = new ConfigSnapshot(previewIni, previewDir, wrongPassFiles);
            using (var engine = new PreviewEngine(previewCfg, "", 0, () => false,
                Directory.CreateDirectory(Path.Combine(dir, "preview-temp")).FullName, Path.Combine(dir, "preview-cache")))
            {
                // 预览候选共享同一套 524 源装配。
                var candidates = engine.Candidates(Path.Combine(dir, "a.7z")).ToList();
                Check("item524 preview candidates include vaultPath and passFiles",
                    candidates.Contains("GoodPass") && candidates.Contains("WrongPass") && candidates.Contains("ExtraPass"),
                    string.Join("|", candidates.ToArray()));
            }
        }

        private static void TestSettingsPasswordMigration(string root)
        {
            var appDir = Path.Combine(root, "settings-migrate");
            Directory.CreateDirectory(appDir);
            var iniPath = Path.Combine(appDir, "ArcFlow.ini");
            var iniText = "[set]\r\npassProbeEnabled=1\r\ndynamicPassSort=1\r\nautoAddPass=0\r\n"
                + "[password]\r\n1=alpha\r\n2=beta\r\n[passwordSort]\r\n1=2\r\n2=0\r\n"
                + "[temp]\r\nlastPass=beta\r\n";
            File.WriteAllText(iniPath, iniText, new UTF8Encoding(false));
            var messages = new List<string[]>();
            Func<WatchOwnerInfo> noOwner = () => null;
            Func<WatchOwnerInfo, bool, int, bool> noStop = (owner, same, timeout) => true;
            Action noStart = () => { };
            Func<WatchOwnerInfo, bool> noRefresh = owner => true;
            var host = new SettingsStandaloneHost(appDir, values => { lock (messages) messages.Add(values); }, new MemoryRunKeyStore(),
                noOwner, noStop, noStart, noRefresh);
            host.HandleUiMessage(new[] { "password-list" });
            var external = Path.Combine(appDir, "external.txt");
            var extra = Path.Combine(appDir, "extra.txt");
            File.WriteAllText(extra, "ExtraPass\r\n", new UTF8Encoding(false));
            var fields = new Dictionary<string, string>();
            var rules = new Dictionary<string, string[]>();
            rules["passFiles"] = new[] { external };
            host.HandleUiMessage(new SettingsSaveRequest(Guid.NewGuid().ToString("N"), fields, rules).Encode());
            var firstIni = IniDocument.Load(iniPath);
            Check("settings passFiles save migrates internal to external",
                File.Exists(external) && File.ReadAllText(external, Encoding.UTF8).Contains("alpha")
                && File.ReadAllText(external, Encoding.UTF8).Contains("beta")
                && firstIni.Get("set", "vaultPath") == external
                && firstIni.Get("passFiles", "1") == external
                && !File.ReadAllText(iniPath, Encoding.UTF8).Contains("\r\n[password]\r\n"),
                File.ReadAllText(iniPath, Encoding.UTF8));

            rules["passFiles"] = new[] { external, extra };
            host.HandleUiMessage(new SettingsSaveRequest(Guid.NewGuid().ToString("N"), fields, rules).Encode());
            Check("settings passFiles save merges added extra file",
                File.ReadAllText(external, Encoding.UTF8).Contains("ExtraPass")
                && IniDocument.Load(iniPath).Get("passFiles", "2") == extra,
                File.ReadAllText(external, Encoding.UTF8));

            // 开启保护前清空外部列表：Save 先把外部库迁回内置，再由 protection 动作加密。
            rules["passFiles"] = new string[0];
            host.HandleUiMessage(new SettingsSaveRequest(Guid.NewGuid().ToString("N"), fields, rules).Encode());
            var movedIni = IniDocument.Load(iniPath);
            var movedInfo = PasswordLibrary.ParsePasswordLibrary(File.ReadAllText(iniPath, Encoding.UTF8));
            Check("settings clearing passFiles migrates external back to internal",
                PasswordLibrary.ExternalVaultPath(movedIni, appDir) == ""
                && movedInfo.Values.Contains("alpha") && movedInfo.Values.Contains("ExtraPass"),
                string.Join("|", movedInfo.Values.ToArray()));
            messages.Clear();
            host.HandleUiMessage(new[] { "password-protection", "ask", "VaultPass123" });
            var sealedText = File.ReadAllText(iniPath, Encoding.UTF8);
            var vault = PasswordVault.Parse(sealedText);
            VaultCredential credential = null;
            if (vault != null)
            {
                try { credential = PasswordVault.Unlock(vault, "VaultPass123"); } catch { credential = null; }
            }
            var protectedInfo = credential == null ? null : PasswordLibrary.ParsePasswordLibrary(sealedText, credential);
            Check("settings protection action encrypts migrated library",
                vault != null && vault.Mode == "ask" && protectedInfo != null
                && protectedInfo.Values.Contains("alpha") && protectedInfo.Values.Contains("ExtraPass")
                && !sealedText.Contains("ExtraPass\r\n"),
                vault == null ? "no vault" : vault.Mode);
        }
    }
}
