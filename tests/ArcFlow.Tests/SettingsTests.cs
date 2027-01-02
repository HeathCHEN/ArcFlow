using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using ArcFlow.Core.Config;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Shell;
using ArcFlow.Core.Tasks;
using ArcFlow.Core.Watch;
using ArcFlow.Settings;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        private static void SettingsFieldAdapterTests()
        {
            var changes = 0;
            System.Windows.Controls.CheckBox check = null;
            var checkAdapter = SettingsFieldAdapter.Bind(
                check = new System.Windows.Controls.CheckBox(), () => changes++, null, null);
            Eq("adapter check load on", "1", checkAdapter.Load("1"));
            Eq("adapter check load off", "0", checkAdapter.Load("0"));
            Eq("adapter check read", "0", checkAdapter.Read());
            var beforeManual = changes;
            check.IsChecked = true;
            Check("adapter check notifies change", changes == beforeManual + 1 && checkAdapter.Read() == "1");

            var textAdapter = SettingsFieldAdapter.Bind(new System.Windows.Controls.TextBox(), () => changes++, null,
                value => (value ?? "").Trim());
            Eq("adapter text load normalizes", "abc", textAdapter.Load("  abc  "));
            Eq("adapter text read normalizes", "abc", textAdapter.Read());

            var combo = new System.Windows.Controls.ComboBox();
            combo.Items.Add("zip");
            combo.Items.Add("7z");
            var comboAdapter = SettingsFieldAdapter.Bind(combo, () => changes++, null, null);
            Eq("adapter combo selects value", "7z", comboAdapter.Load("7z"));
            Eq("adapter combo unknown falls back", "zip", comboAdapter.Load("rar"));
            Eq("adapter combo read", "zip", comboAdapter.Read());

            var number = new SettingsNumberBox(0, 100);
            number.AutoDisplayValue = 8;
            var numberAdapter = SettingsFieldAdapter.Bind(number, () => changes++, c => { }, null);
            Eq("adapter number auto stored value", "0", numberAdapter.Load("0"));
            Check("adapter number auto display", number.Text == "8" && number.IsAuto);
            Eq("adapter number read auto", "0", numberAdapter.Read());
            Eq("adapter number explicit value", "42", numberAdapter.Load("42"));
            Eq("adapter number read explicit", "42", numberAdapter.Read());
            number.Text = "999";
            Check("adapter number invalid read is null", numberAdapter.Read() == null);
            var restore = numberAdapter.Load("42");
            Check("adapter number load restores valid text", restore == "42" && number.Text == "42");
        }

        private static void SettingsRequestTests(string root)
        {
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            fields["language"] = "en";
            fields["targetDir"] = @"C:\输出 目录";
            fields["copyTo"] = "1";
            var rules = new Dictionary<string, string[]>();
            rules["watchDirs"] = new[] { @"C:\watch", @"D:\间隔 目录" };
            rules["passFiles"] = new[] { "main.txt" };
            rules["renameExt"] = new[] { "txt<--->md" };
            var id = Guid.NewGuid().ToString("N");
            var request = new SettingsSaveRequest(id, fields, rules);
            fields["language"] = "zh-CN";
            fields["extra"] = "mutated";
            rules["watchDirs"][0] = "changed";
            var encoded = request.Encode();
            Eq("save request starts with save", "save", encoded[0]);
            Eq("save request keeps id", id, encoded[1]);
            var decoded = SettingsSaveRequest.Decode(encoded);
            Eq("save request decodes id", id, decoded.Id);
            Eq("save request owns field values", "en", decoded.Fields["language"]);
            Eq("save request owns rules", @"C:\watch", decoded.Rules["watchDirs"][0]);
            Check("save request frozen", decoded.Fields.Count == 3 && !decoded.Fields.ContainsKey("extra")
                && decoded.Rules["passFiles"].Count == 1);
            var readOnly = false;
            var ruleList = (IList<string>)decoded.Rules["watchDirs"];
            try { ruleList[0] = "mutate"; }
            catch (NotSupportedException) { readOnly = true; }
            Check("save request rule collection read-only", readOnly);
            var changes = decoded.Changes();
            var appDir = Path.Combine(root, "save-app");
            Directory.CreateDirectory(appDir);
            var ini = Path.Combine(appDir, "ArcFlow.ini");
            var service = ConfigService.Open(ini, new ConfigOptions(appDir, true, 174, false));
            service.Apply(changes);
            var snapshot = service.Snapshot();
            Check("save request changes persisted", snapshot.Get("language") == "en"
                && snapshot.Get("targetDir") == @"C:\输出 目录" && snapshot.GetBool("copyTo")
                && snapshot.GetList("watchDirs").SequenceEqual(new[] { @"C:\watch", @"D:\间隔 目录" })
                && snapshot.GetList("passFiles").SequenceEqual(new[] { "main.txt" })
                && snapshot.GetList("renameExt").SequenceEqual(new[] { "txt<--->md" }));

            Check("save request matches current id", decoded.Matches(id) && !decoded.Matches(Guid.NewGuid().ToString("N"))
                && new SettingsSaveRequest("apply", fields, rules).Matches("apply")
                && new SettingsSaveRequest("apply", fields, rules).Matches(""));
            var rejected = 0;
            try { SettingsSaveRequest.Decode(new[] { "save", "bad-id", "0" }); } catch (FormatException) { rejected++; }
            try { SettingsSaveRequest.Decode(new[] { "save", id, "1", "unknownKey", "v" }); } catch (FormatException) { rejected++; }
            try { SettingsSaveRequest.Decode(new[] { "save", id, "0", "badRule", "1", "x" }); } catch (FormatException) { rejected++; }
            try { SettingsSaveRequest.Decode(new[] { "save", id, "9" }); } catch (FormatException) { rejected++; }
            Eq("save request rejects malformed payloads", 4, rejected);
        }

        private static void SettingsHostTests(string root)
        {
            // 隔离真实部署版 watcher/runtime：测试宿主不得读取或停止主机上真实运行的 ArcFlow 监视进程。
            Func<string, Action<string[]>, SettingsStandaloneHost> isolated = (dir, send) =>
                new SettingsStandaloneHost(dir, send, new MemoryRunKeyStore(),
                    () => null, (owner, same, timeout) => false, () => { }, owner => true);
            var appDir = Path.Combine(root, "host-app");
            Directory.CreateDirectory(appDir);
            var ini = Path.Combine(appDir, "ArcFlow.ini");
            ConfigService.Open(ini, new ConfigOptions(appDir, true, 174, false));

            var firstMessages = new List<string[]>();
            var secondMessages = new List<string[]>();
            var first = isolated(appDir, values => firstMessages.Add(values));
            var second = isolated(appDir, values => secondMessages.Add(values));
            var id1 = Guid.NewGuid().ToString("N");
            var id2 = Guid.NewGuid().ToString("N");
            var req1 = new SettingsSaveRequest(id1, new Dictionary<string, string> { { "language", "en" } },
                new Dictionary<string, string[]>());
            var req2 = new SettingsSaveRequest(id2, new Dictionary<string, string> { { "copyTo", "1" } },
                new Dictionary<string, string[]> { { "watchDirs", new[] { @"C:\watched" } } });
            first.HandleUiMessage(req1.Encode());
            second.HandleUiMessage(req2.Encode());
            Check("settings host emits saved with request id",
                firstMessages.Any(m => m[0] == "saved" && m[1] == id1)
                && secondMessages.Any(m => m[0] == "saved" && m[1] == id2));
            var disk = ConfigService.Open(ini, new ConfigOptions(appDir, true, 174, false)).Snapshot();
            Check("two settings hosts interleave saves", disk.Get("language") == "en" && disk.GetBool("copyTo")
                && disk.GetList("watchDirs").SequenceEqual(new[] { @"C:\watched" }));
            var badId = Guid.NewGuid().ToString("N");
            var bad = new SettingsSaveRequest(badId,
                new Dictionary<string, string> { { "language", "en\r\nbad=1" } }, new Dictionary<string, string[]>());
            first.HandleUiMessage(bad.Encode());
            Check("settings host correlates save errors by id",
                firstMessages.Any(m => m[0] == "save-error" && m[2] == badId)
                && !firstMessages.Any(m => m[0] == "saved" && m[1] == badId));
            first.HandleUiMessage(new[] { "rollback-update" });
            first.HandleUiMessage(new[] { "install-update" });
            first.HandleUiMessage(new[] { "unknown-command" });
            Check("settings host reports unavailable update and unknown actions",
                firstMessages.Count(m => m[0] == "notice" && m[1].Contains("不提供自动更新或回滚")) == 2
                && firstMessages.Any(m => m[0] == "status" && m[1].Contains("不支持此操作")));

            var watchField = typeof(SettingsStandaloneHost).GetField("watchWork", BindingFlags.NonPublic | BindingFlags.Instance);
            if (watchField != null)
            {
                var t1 = watchField.GetValue(first) as Task;
                var t2 = watchField.GetValue(second) as Task;
                if (t1 != null) t1.Wait(3000);
                if (t2 != null) t2.Wait(3000);
            }

            var ownerRoot = Path.Combine(root, "owner");
            Directory.CreateDirectory(ownerRoot);
            var ownerExe = Path.Combine(ownerRoot, "ArcFlow.exe");
            Check("settings host owns only matching non-legacy watcher",
                SettingsStandaloneHost.OwnsWatcher(new WatchOwnerInfo { Exe = ownerExe }, ownerRoot)
                && !SettingsStandaloneHost.OwnsWatcher(new WatchOwnerInfo { Exe = ownerExe, Legacy = true }, ownerRoot)
                && !SettingsStandaloneHost.OwnsWatcher(new WatchOwnerInfo { Exe = ownerExe }, Path.Combine(root, "other")));

            var externalDir = Path.Combine(root, "external-app");
            Directory.CreateDirectory(externalDir);
            var externalFile = Path.Combine(externalDir, "passwords.txt");
            File.WriteAllText(externalFile, "pw-one\r\npw-two\r\n", new UTF8Encoding(false));
            var extIni = Path.Combine(externalDir, "ArcFlow.ini");
            File.WriteAllText(extIni, "[set]\r\npassProbeEnabled=1\r\n[passFiles]\r\n1=" + externalFile + "\r\n", new UTF8Encoding(false));
            var externalSnapshot = new ConfigSnapshot(extIni, externalDir, File.ReadAllText(extIni, Encoding.UTF8));
            Check("settings host detects external password source",
                SettingsStandaloneHost.ExternalSource(externalSnapshot) == externalFile
                && SettingsStandaloneHost.ExternalSource(new ConfigSnapshot(extIni, externalDir,
                    "[set]\r\npassProbeEnabled=1\r\n[passwordVault]\r\nversion=1\r\n")) == "");
            var externalMessages = new List<string[]>();
            var externalHost = isolated(externalDir, values => externalMessages.Add(values));
            externalHost.HandleUiMessage(new[] { "password-list" });
            Check("external password source is readable",
                externalMessages.Any(m => m[0] == "password-protection-state" && m[1] == "" && m[2] == "1" && m[3] == "external")
                && externalMessages.Any(m => m[0] == "passwords" && m.Contains("pw-one") && m.Contains("pw-two")));
            var exportPath = Path.Combine(root, "exported.txt");
            externalHost.HandleUiMessage(new[] { "export-passwords", exportPath });
            Check("external password source can be exported", File.Exists(exportPath)
                && File.ReadAllText(exportPath).Contains("pw-one") && File.ReadAllText(exportPath).Contains("pw-two"));
            externalHost.HandleUiMessage(new[] { "password-change", "add", "pw-three", "" });
            Check("external password source accepts writes",
                externalMessages.Any(m => m[0] == "passwords-changed" && m.Contains("pw-three"))
                && File.ReadAllText(externalFile).Contains("pw-three")
                && File.ReadAllText(externalFile).Contains("pw-one"));
            Check("external metadata section written",
                File.ReadAllText(extIni, Encoding.UTF8).Contains("[passwordMeta]")
                && !File.ReadAllText(extIni, Encoding.UTF8).Contains("pw-three"));

            var taskApp = Path.Combine(root, "task-app");
            var portable = Path.Combine(root, "portable.ini");
            externalHost.HandleUiMessage(new[] { "export-config", portable });
            var portableDoc = IniDocument.Load(portable);
            Check("portable export includes external password values and no source binding",
                PasswordLibrary.ExternalVaultPath(portableDoc, root) == ""
                && PasswordLibrary.ParsePasswordLibrary(portableDoc.ToText()).Values.Contains("pw-three")
                && File.ReadAllText(extIni).Contains("[passwordMeta]"));
            Directory.CreateDirectory(taskApp);
            var taskIni = Path.Combine(taskApp, "ArcFlow.ini");
            ConfigService.Open(taskIni, new ConfigOptions(taskApp, true, 174, false));
            var missingSource = Path.Combine(taskApp, "gone.zip");
            var entry = new TaskLogEntry
            {
                Time = "2026-01-02 03:04:05", File = missingSource, Result = "失败", Action = "x",
                Id = Guid.NewGuid().ToString().ToUpperInvariant(), Key = Guid.Empty.ToString("N"),
                Timing = true, TotalMs = 12
            };
            entry.Key = entry.Id;
            entry.Sources.Add(missingSource);
            entry.Options.Add("--output=" + taskApp);
            TaskLogWriter.AppendEntry(taskApp, 100, null, entry);
            var taskMessages = new List<string[]>();
            var taskHost = isolated(taskApp, values => taskMessages.Add(values));
            taskHost.HandleUiMessage(new[] { "refresh-tasks" });
            var tasksMessage = taskMessages.FirstOrDefault(m => m[0] == "tasks");
            var generation = tasksMessage != null && tasksMessage.Length > 1 ? tasksMessage[1] : "";
            var retryIndex = tasksMessage == null ? -1 : Array.IndexOf(tasksMessage, entry.Id);
            Check("task list exposes retry for failed structured task", tasksMessage != null
                && retryIndex > 0 && retryIndex + 6 < tasksMessage.Length
                && tasksMessage[retryIndex + 3] == "解压" && tasksMessage[retryIndex + 6] == "1", "");
            taskHost.HandleUiMessage(new[] { "retry-task", entry.Id, "stale-generation" });
            Check("stale task retry is rejected before launching",
                taskMessages.Any(m => m[0] == "status" && m[1].Contains("任务列表已刷新")));
            taskHost.HandleUiMessage(new[] { "retry-task", entry.Id, generation });
            Check("retry validates source existence before launch",
                taskMessages.Any(m => m[0] == "error" && m[1].Contains("源文件或文件夹已不存在")));
            using (var live = new LiveTask(taskApp, "x", new[] { missingSource }, System.Diagnostics.Stopwatch.GetTimestamp()))
            {
                Check("live task waits for extraction gate", LiveTask.Read(taskApp).Single().Result == "排队中");
                live.Started();
                taskHost.HandleUiMessage(new[] { "pause-task", entry.Id });
                taskHost.HandleUiMessage(new[] { "refresh-tasks" });
                taskHost.HandleUiMessage(new[] { "pause-task", live.Id });
                Check("live task pauses without affecting historical rows", LiveTask.Read(taskApp).Single().Result == "已暂停");
                taskHost.HandleUiMessage(new[] { "resume-task", live.Id });
                Check("live task resumes", LiveTask.Read(taskApp).Single().Result == "进行中" && !live.Check(null));
            taskHost.HandleUiMessage(new[] { "cancel-task", live.Id });
            Check("live task cancellation reaches worker", live.Check(null));
            }
            Check("live task removed on close", LiveTask.Read(taskApp).Count == 0);
            var importSource = Path.Combine(taskApp, "import-source.ini");
            File.WriteAllText(importSource, "[set]\r\nparallel=2\r\n", new UTF8Encoding(false));
            using (var running = new LiveTask(taskApp, "x", new[] { missingSource }, System.Diagnostics.Stopwatch.GetTimestamp()))
            {
                taskMessages.Clear();
                taskHost.HandleUiMessage(new[] { "import-config", importSource });
                var blockedImport = taskMessages.Any(m => m[0] == "config-import-error"
                    && m[1].Contains("请等待运行中的任务"));
                taskMessages.Clear();
                taskHost.HandleUiMessage(new[] { "reset-settings" });
                var blockedReset = taskMessages.Any(m => m[0] == "settings-reset-error"
                    && m[1].Contains("请等待运行中的任务"));
                Check("running task blocks config import and reset", blockedImport && blockedReset,
                    "import=" + blockedImport + " reset=" + blockedReset);
            }
            var grant = PasswordVault.Derive("test-grant");
            var vault = PasswordVault.Parse(PasswordVault.Seal("test", grant, "ask"));
            TaskLogWriter.RecordPassword(entry, "synthetic-secret", vault, grant);
            var stored = TaskLog.ToText(new TaskLogPaths(), entry);
            Check("protected task record is sealed and unlocks after parse", !stored.Contains("synthetic-secret")
                && TaskLogWriter.RevealPassword(TaskLog.Parse(stored), "test-grant") == "synthetic-secret");

            // Task detail / reveal policy depends on current vault protection:
            // unprotected plaintext record shows the real password; enabling protection masks it
            // and requires the vault unlock password via RevealPassword.
            var displayApp = Path.Combine(root, "display-app");
            Directory.CreateDirectory(displayApp);
            var displayIni = Path.Combine(displayApp, "ArcFlow.ini");
            File.WriteAllText(displayIni, "[set]\r\nresultNotify=0\r\n", new UTF8Encoding(false));
            var plainEntry = new TaskLogEntry
            {
                Time = "2026-01-02 03:04:06", File = @"C:\plain553.zip", Result = "成功", Action = "x",
                Id = Guid.NewGuid().ToString().ToUpperInvariant()
            };
            plainEntry.Key = plainEntry.Id;
            TaskLogWriter.RecordPassword(plainEntry, "BAKJ553", false, null, null);
            TaskLogWriter.AppendEntry(displayApp, 100, null, plainEntry);
            var sealedEntry = new TaskLogEntry
            {
                Time = "2026-01-02 03:04:07", File = @"C:\sealed553.zip", Result = "成功", Action = "x",
                Id = Guid.NewGuid().ToString().ToUpperInvariant()
            };
            sealedEntry.Key = sealedEntry.Id;
            TaskLogWriter.RecordPassword(sealedEntry, "BAKJ553", true, vault, grant);
            TaskLogWriter.AppendEntry(displayApp, 100, null, sealedEntry);
            Check("unprotected task log stores plaintext but protected task log stays sealed",
                File.ReadAllText(Path.Combine(displayApp, "ArcFlow.log"), Encoding.UTF8).Contains("  密码: BAKJ553")
                && !TaskLogWriter.SplitBlocks(File.ReadAllText(Path.Combine(displayApp, "ArcFlow.log"), Encoding.UTF8))
                    .Select(TaskLog.Parse).Where(e => e != null && e.Id == sealedEntry.Id)
                    .Any(e => TaskLog.ToText(null, e).Contains("BAKJ553")));
            var displayMessages = new List<string[]>();
            var displayHost = isolated(displayApp, values => displayMessages.Add(values));
            displayHost.HandleUiMessage(new[] { "refresh-tasks" });
            displayMessages.Clear();
            displayHost.HandleUiMessage(new[] { "detail", "1", plainEntry.Id });
            var plainDetail = displayMessages.FirstOrDefault(m => m[0] == "detail" && m.Length > 4 && m[2] == plainEntry.Id);
            Check("unprotected task detail shows plaintext password",
                plainDetail != null && plainDetail[3].Contains("  密码: BAKJ553") && plainDetail[4] == "0",
                plainDetail == null ? "no detail" : string.Join("|", plainDetail.Take(5).ToArray()));
            displayMessages.Clear();
            displayHost.HandleUiMessage(new[] { "detail", "1", sealedEntry.Id });
            var sealedDetail = displayMessages.FirstOrDefault(m => m[0] == "detail" && m.Length > 4 && m[2] == sealedEntry.Id);
            Check("unprotected task detail keeps sealed record masked",
                sealedDetail != null && sealedDetail[3].Contains("  密码: ***\n")
                && !sealedDetail[3].Contains("BAKJ553") && sealedDetail[4] == "0",
                sealedDetail == null ? "no detail" : string.Join("|", sealedDetail.Take(5).ToArray()));
            File.WriteAllText(displayIni, "[set]\r\nresultNotify=0\r\n" + PasswordVault.Seal("[password]\r\n1=other\r\n", grant, "ask"),
                new UTF8Encoding(false));
            displayMessages.Clear();
            displayHost.HandleUiMessage(new[] { "detail", "1", plainEntry.Id });
            var protectedPlainDetail = displayMessages.FirstOrDefault(m => m[0] == "detail" && m.Length > 4 && m[2] == plainEntry.Id);
            Check("protected task detail masks plaintext record and offers reveal",
                protectedPlainDetail != null && protectedPlainDetail[3].Contains("  密码: ***")
                && !protectedPlainDetail[3].Contains("BAKJ553") && protectedPlainDetail[4] == "1",
                protectedPlainDetail == null ? "no detail" : string.Join("|", protectedPlainDetail.Take(5).ToArray()));
            displayMessages.Clear();
            displayHost.HandleUiMessage(new[] { "show-task-password", plainEntry.Id, "test-grant" });
            Check("protected plaintext record reveals after vault unlock",
                displayMessages.Any(m => m[0] == "notice" && m.Length > 1 && m[1] == "密码：BAKJ553"));
            displayMessages.Clear();
            displayHost.HandleUiMessage(new[] { "show-task-password", plainEntry.Id, "wrong-grant" });
            Check("protected plaintext record rejects wrong unlock",
                displayMessages.Any(m => m[0] == "error"));
            displayMessages.Clear();
            displayHost.HandleUiMessage(new[] { "detail", "1", sealedEntry.Id });
            var protectedSealedDetail = displayMessages.FirstOrDefault(m => m[0] == "detail" && m.Length > 4 && m[2] == sealedEntry.Id);
            Check("protected task detail masks sealed record and offers reveal",
                protectedSealedDetail != null && protectedSealedDetail[3].Contains("  密码: ***\n")
                && !protectedSealedDetail[3].Contains("BAKJ553") && protectedSealedDetail[4] == "1");
            displayMessages.Clear();
            displayHost.HandleUiMessage(new[] { "show-task-password", sealedEntry.Id, "test-grant" });
            Check("protected sealed record reveals after vault unlock",
                displayMessages.Any(m => m[0] == "notice" && m.Length > 1 && m[1] == "密码：BAKJ553"));
        }

        private static void SettingsShellAndLogTests(string root)
        {
            var watchDir = Path.Combine(root, "watch-log");
            var store = new WatchStateStore(watchDir, new[] { Path.Combine(root, "watch-root") });
            store.AppendRecord("2026-01-02 03:04:05", @"C:\downloads\a.zip", "a.zip", @"C:\downloads", "已解压", "", @"C:\out\a.txt", "ask", "chain");
            var entries = WatchLogStore.Load(watchDir);
            Check("watch log store reads structured records", entries.Count == 1 && entries[0].Time == "2026-01-02 03:04:05"
                && entries[0].Path == @"C:\downloads\a.zip" && entries[0].Result == "已解压"
                && entries[0].Output == @"C:\out\a.txt" && entries[0].Mode == "ask" && entries[0].Chain == "chain");
            var legacyDir = Path.Combine(root, "watch-legacy");
            Directory.CreateDirectory(legacyDir);
            File.WriteAllText(Path.Combine(legacyDir, "watch.log"),
                "[2026-01-01 00:00:00] 自动解压完成: C:\\x\\old.zip\r\n", new UTF8Encoding(false));
            var legacy = WatchLogStore.Load(legacyDir);
            Check("watch log store reads legacy log", legacy.Count == 1 && legacy[0].Path == @"C:\x\old.zip"
                && legacy[0].Result == "已解压");
            WatchLogStore.Clear(watchDir);
            Check("watch log clear resets records and legacy log", File.Exists(WatchLogStore.RecordsPath(watchDir))
                && File.ReadAllText(WatchLogStore.RecordsPath(watchDir)).Contains("version\t1")
                && WatchLogStore.Load(watchDir).Count == 0);
            var legacyBase = Path.Combine(root, "ladata");
            var legacyData = Path.Combine(legacyBase, "SmartZip");
            Directory.CreateDirectory(legacyData);
            Eq("watch log resolves legacy SmartZip data dir", legacyData, WatchLogStore.ResolveDataDir(legacyBase));
            var primaryData = Path.Combine(legacyBase, "ArcFlow");
            Directory.CreateDirectory(primaryData);
            Eq("watch log prefers primary ArcFlow data dir", primaryData, WatchLogStore.ResolveDataDir(legacyBase));

            var appDir = @"C:\Program Files\ArcFlow 测试";
            var verbs = new[] { "o", "x", "a", "xc", "", "preview", "t", "xto", "xhere" };
            for (var i = 0; i < verbs.Length; i++)
                if (verbs[i] != "") Eq("shell selection " + verbs[i], "\"" + appDir + "\\ArcFlow.exe\" --shell "
                    + verbs[i] + " \"%1\"", ShellMenuService.CommandFor(i, appDir));
            Eq("shell command panel", "\"C:\\Program Files\\ArcFlow 测试\\ArcFlow.Settings.exe\" --standalone", ShellMenuService.CommandFor(4, appDir));
            Check("shell menu enabled commands keep interactive flags",
                ShellMenuService.Items.All(item => !item.Arguments.Contains("--notify=off")
                    && !item.Arguments.Contains("--open-folder=off")));
            Eq("shell label legacy replacement", "ArcFlow", ShellMenuService.NormalizeLabel("SmartZip", 0));
            Eq("shell item keys align with legacy order", "openZipName,unZipName,addZipName,unZipCPName,panelName,previewName,checkZipName,unZipToName,unZipHereName",
                string.Join(",", ShellMenuService.Keys));
            Check("shell legacy menu value detects smartzip exe", ShellMenuService.IsLegacySmartZipMenuValue("\"F:\\系统软件\\SmartZip\\SmartZip.exe\""));
            Check("shell legacy menu value detects context menu helper", ShellMenuService.IsLegacySmartZipMenuValue("\"C:\\Tools\\SmartZip_4.0\\Contextmenu.exe\" t"));
            Check("shell legacy menu value detects legacy settings exe", ShellMenuService.IsLegacySmartZipMenuValue("\"D:\\LegacySmartZip\\SmartZip.Settings.exe\",0"));
            Check("shell legacy menu value ignores arcflow command", !ShellMenuService.IsLegacySmartZipMenuValue("\"F:\\系统软件\\ArcFlow\\ArcFlow.exe\" x \"%1\""));
            Check("shell legacy menu value ignores unrelated smartzip viewer", !ShellMenuService.IsLegacySmartZipMenuValue("\"C:\\Tools\\SmartZipViewer\\SmartZip.exe\""));
            Check("shell legacy menu value ignores empty", !ShellMenuService.IsLegacySmartZipMenuValue(""));

            var source = Path.Combine(root, "retry-source.zip");
            File.WriteAllText(source, "x");
            var retryEntry = new TaskLogEntry
            {
                Time = "2026-01-02 03:04:05", File = source, Result = "失败", Action = "x",
                Id = Guid.NewGuid().ToString().ToUpperInvariant(), CodePage = "936"
            };
            retryEntry.Key = retryEntry.Id;
            retryEntry.Sources.Add(source);
            retryEntry.Options.Add("--output=C:\\out dir");
            retryEntry.Options.Add("--notify=off");
            var args = ShellTaskRetry.Arguments(retryEntry);
            Check("retry arguments preserve options and code page", args != null
                && args.StartsWith("x \"--output=C:\\out dir\" \"--notify=off\" \"--code-page=936\" -- \"")
                && args.Contains(source), args ?? "null");
            retryEntry.Options.Add("--password=hidden");
            Check("retry rejects password-bearing records", ShellTaskRetry.Arguments(retryEntry) == null);
            retryEntry.Options.Remove("--password=hidden");
            retryEntry.Result = "成功";
            Check("retry rejects successful records", ShellTaskRetry.Arguments(retryEntry) == null);
            retryEntry.Result = "失败";
            retryEntry.Sources.Clear();
            retryEntry.Sources.Add("relative.zip");
            Check("retry rejects relative paths", ShellTaskRetry.Arguments(retryEntry) == null);
            var compressEntry = new TaskLogEntry
            {
                Time = "2026-01-02 03:04:05", File = source, Result = "部分成功", Action = "a",
                Id = Guid.NewGuid().ToString().ToUpperInvariant(), PasswordUsed = true
            };
            compressEntry.Key = compressEntry.Id;
            compressEntry.Sources.Add(source);
            compressEntry.Options.Add("--format=zip");
            Check("retry rejects compressed records that used passwords", ShellTaskRetry.Arguments(compressEntry) == null);
            compressEntry.PasswordUsed = false;
            Check("retry accepts partial compression without password",
                ShellTaskRetry.Arguments(compressEntry) == "a \"--format=zip\" -- \"" + source + "\"");
        }

        private static void TestSettingsRepairs()
        {
            var root = Path.GetDirectoryName(TempPath("settings"));
            try
            {
                SettingsFieldAdapterTests();
                SettingsRequestTests(root);
                SettingsHostTests(root);
                SettingsShellAndLogTests(root);
                WatchSettingsHostTests(root);
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        }
    }
}
