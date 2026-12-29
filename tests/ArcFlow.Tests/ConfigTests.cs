using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ArcFlow.Core.Config;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Util;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        private static void TestConfigRepairs()
        {
            var requested = TempPath("SmartZip.ini");
            var emptyDir = Path.GetDirectoryName(requested);
            var freshOptions = new ConfigOptions(emptyDir, true, ArcFlow.Core.ProductInfo.ConfigRevision, false);
            var initial = ConfigService.Open(requested, freshOptions);
            var later = ConfigService.Open(requested, freshOptions);
            initial.Set("language", "en");
            later.Set("copyTo", "1");
            Check("legacy spelling never creates a second writable file",
                !File.Exists(requested) && initial.ConfigPath == later.ConfigPath &&
                later.Snapshot().Get("language") == "en" && later.Snapshot().Get("copyTo") == "1");

            var primary = TempPath("ArcFlow.ini");
            var dir = Path.GetDirectoryName(primary);
            var options = new ConfigOptions(dir, true, 174, false);
            try
            {
                var schema = (IList<ConfigSchema.Entry>)ConfigSchema.Entries;
                Check("schema lookup matches iteration", schema.All(e => object.ReferenceEquals(e, ConfigSchema.Find(e.Key))));
                ConfigReject<NotSupportedException>("schema slots frozen", () => schema[0] = schema[1]);
                Check("schema entries frozen", typeof(ConfigSchema.Entry).GetFields().All(f => f.IsInitOnly));
                Eq("missing nesting fallback", "0", new ConfigSnapshot("", dir, "").Get("nesting"));
                Eq("new nesting initial", "1", ConfigBootstrapper.CreateDefaultDocument("", options).Get("set", "nesting"));

                var legacy = Path.Combine(dir, "SmartZip.ini");
                var custom = @"%SmartZipDir%\SmartZip.exe SmartZip.log SmartZip.ini";
                File.WriteAllText(legacy, "[set]\r\nzipDir=%SmartZipDir%\\7-zip\r\nicon=%SmartZipDir%\\SmartZip.exe\r\n"
                    + "custom=" + custom + "\r\n[renameExp]\r\n1=" + custom + "\r\n[password]\r\n1=SmartZip.exe\r\n", Encoding.Unicode);
                var bytes = File.ReadAllBytes(legacy);
                Eq("config query primary only", primary, PathUtil.ConfigPath(dir));
                Check("config query no write", !File.Exists(primary));
                ConfigMigration.EnsureMigrated(dir, false);
                var first = ConfigService.Open(primary, options);
                var saved = first.Snapshot();
                Eq("copied placeholder", @"%ArcFlowDir%\7-zip", saved.Get("zipDir"));
                Eq("copied icon", @"%ArcFlowDir%\ArcFlow.exe", saved.Get("icon"));
                Eq("migration preserves custom", custom, saved.Get("set", "custom"));
                Eq("migration preserves rule", custom, saved.Get("renameExp", "1"));
                Check("migration preserves library text", saved.Get("password", "1") == "SmartZip.exe");
                Eq("migration complete", "1", saved.Get("temp", "arcFlowLegacyMigration"));

                ConfigService second;
                using (File.Open(primary, FileMode.Open, FileAccess.Read, FileShare.Read))
                    second = ConfigService.Open(legacy, options);
                Eq("explicit old path redirects", primary, second.ConfigPath);
                first.Set("language", "en");
                second.Set("copyTo", "1");
                first.Delete("set", "custom");
                IniDocument captured = null;
                second.Mutate(doc => { captured = doc; doc.Set("other", "key", "value"); });
                captured.Set("set", "copyTo", "0");
                ConfigReject<InvalidOperationException>("detached editor cannot save", captured.Save);
                Check("old snapshot stable", saved.Get("set", "custom") == custom);
                Check("interleaved changes preserved", second.Snapshot().Get("language") == "en" &&
                    second.Snapshot().Get("copyTo") == "1" && !second.Snapshot().Has("set", "custom"));
                ConfigReject<InvalidOperationException>("callback abort", () => second.Mutate(doc =>
                {
                    doc.Set("set", "language", "zh-CN");
                    throw new InvalidOperationException();
                }));
                Eq("abort preserves memory", "en", second.Snapshot().Get("language"));
                Eq("abort preserves file", "en", IniDocument.Load(primary).Get("set", "language"));
                var list = new List<string> { "one", "two" };
                var changes = new ConfigChangeSet().Set("watchAuto", "1").ReplaceList("watchDirs", list);
                list.Clear();
                first.Apply(changes);
                Check("list delta owns values", first.Snapshot().GetList("watchDirs").SequenceEqual(new[] { "one", "two" }));
                Eq("delta retains unrelated section", "value", first.Get("other", "key"));
                ConfigReject<ArgumentException>("reject multiline key value", () => first.Set("language", "en\r\nbad=1"));

                TestConfigLibraryEdits(first);
                TestConfigBackupAndFailure(first, dir);
                ConfigMigration.EnsureMigrated(dir, false);
                var reset = ConfigService.Open(primary, options).Snapshot();
                Check("reset not undone by migration", !reset.Has("set", "custom") && reset.Get("nesting") == "1");
                Check("old file byte identical after all edits", bytes.SequenceEqual(File.ReadAllBytes(legacy)));
                TestConfigSessionSources(dir);
            }
            finally
            {
                // TempPath creates a private directory. Never descend into another tree.
                foreach (var file in Directory.GetFiles(dir)) File.Delete(file);
                Directory.Delete(dir);
            }
        }

        private static void ConfigReject<T>(string name, Action action) where T : Exception
        {
            try { action(); }
            catch (T) { Check(name, true); return; }
            Check(name, false);
        }

        private static void TestConfigLibraryEdits(ConfigService service)
        {
            var path = service.ConfigPath;
            var a = PasswordLibraryStore.ReadFromIni(path, null);
            var b = PasswordLibraryStore.ReadFromIni(path, null);
            service.Set("watchAuto", "0");
            a.Values.Add("fixture-a");
            PasswordLibraryStore.WriteToIni(path, a, null);
            b.Values.Add("fixture-b");
            ConfigReject<InvalidOperationException>("reject stale library", () => PasswordLibraryStore.WriteToIni(path, b, null));
            service.Set("copyTo", "0");
            var info = PasswordLibraryStore.ReadFromIni(path, null);
            Check("settings and library merge", service.Snapshot().Get("watchAuto") == "0"
                && info.Values.Contains("fixture-a") && !info.Values.Contains("fixture-b"));
        }

        private static void TestConfigBackupAndFailure(ConfigService service, string dir)
        {
            var path = service.ConfigPath;
            var source = Path.Combine(dir, "source.ini");
            var backup = Path.Combine(dir, "backup.ini");
            var original = File.ReadAllBytes(path);
            var before = service.Snapshot();
            File.WriteAllText(source, "[set]\r\nother=1\r\n");
            ConfigReject<InvalidDataException>("reject invalid import", () => service.ImportWithBackup(source, backup));
            ConfigReject<InvalidOperationException>("reject same file", () => service.ImportWithBackup(path, backup));
            File.WriteAllText(source, "[set]\r\nzipDir=tools\r\n[passwordVault]\r\nversion=1\r\n");
            ConfigReject<InvalidOperationException>("reject invalid vault", () => service.ImportWithBackup(source, backup));
            Check("validation before backup", !File.Exists(backup));
            File.WriteAllText(source, "[set]\r\nzipDir=tools\r\nnesting=0\r\npassProbeEnabled=0\r\n"
                + "[password]\r\n1=sample\r\n[temp]\r\nlastPass=sample\r\n[passFiles]\r\n1=local.txt\r\n", Encoding.Unicode);
            File.WriteAllText(backup, "reserved");
            ConfigReject<IOException>("backup collision cancels import", () => service.ImportWithBackup(source, backup));
            ConfigReject<IOException>("backup collision cancels reset", () => service.ResetWithBackup(backup));
            Eq("backup never overwritten", "reserved", File.ReadAllText(backup));
            var recovery = Path.Combine(dir, "recovery.ini");
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                ConfigReject<IOException>("locked replacement fails", () => service.Set("language", "zh-CN"));
                ConfigReject<IOException>("locked library fails", () =>
                    PasswordLibraryStore.WriteToIni(path, PasswordLibraryStore.ReadFromIni(path, null), null));
                ConfigReject<IOException>("locked import fails", () => service.ImportWithBackup(source, recovery));
            }
            Check("replacement failure leaves recovery", original.SequenceEqual(File.ReadAllBytes(recovery)));
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                ConfigReject<IOException>("unreadable is not empty", () => service.Set("language", "zh-CN"));
            Check("failure preserves disk and memory", original.SequenceEqual(File.ReadAllBytes(path))
                && object.ReferenceEquals(before, service.Snapshot()));
            var imported = service.ImportWithBackup(source);
            Check("import verified backup", original.SequenceEqual(File.ReadAllBytes(imported)));
            Eq("import refreshes snapshot", "tools", service.Snapshot().Get("zipDir"));
            var afterImport = File.ReadAllBytes(path);
            var reset = service.ResetWithBackup();
            Check("reset verified backup", reset != imported && afterImport.SequenceEqual(File.ReadAllBytes(reset)));
            var snapshot = service.Snapshot();
            Check("reset preserves password sections and preferences", snapshot.Get("nesting") == "1"
                && snapshot.Get("password", "1") == "sample" && snapshot.Get("lastPass") == "sample"
                && snapshot.Get("passFiles", "1") == "local.txt" && !snapshot.GetBool("passProbeEnabled"));
        }

        private static void TestConfigSessionSources(string dir)
        {
            var off = new ConfigSnapshot("", dir, "[set]\r\npassProbeEnabled=0\r\nvaultPath=missing.txt\r\n"
                + "[passwordVault]\r\nversion=1\r\n");
            var manual = PasswordSession.Create(off, "manual");
            Check("master off never opens library", manual.CandidateCount == 1 && manual.Contains("manual")
                && manual.LibraryInfo == null && manual.Issue == "" && PasswordSession.Create(off, "").CandidateCount == 0);
            var config = new ConfigSnapshot("", dir, "[temp]\r\nlastPass=B\r\n[password]\r\n1=A\r\n2=B\r\n3=a\r\n");
            var session = PasswordSession.Create(config, "A");
            Check("session first occurrence and ordinal equality", session.CandidateCount == 3
                && session.Candidates.SequenceEqual(new[] { "A", "B", "a" }) && !session.Contains(""));
            session.LibraryInfo.Values.Clear();
            ConfigReject<NotSupportedException>("candidate list frozen", () => ((IList<string>)session.Candidates).Clear());
            session.RecordSuccess("A");
            session.RecordSuccess("A");
            session.RecordSuccess("");
            Check("success history and candidate snapshot", session.Used.Count == 1 && session.CandidateCount == 3);

            var main = Path.Combine(dir, "main.txt");
            File.WriteAllText(main, "entry\r\nentry\r\n", Encoding.Unicode);
            var doc = IniDocument.FromText("", "[set]\r\nvaultPath=stale.txt\r\npassDictFile=obsolete.txt\r\n"
                + "[passFiles]\r\n1=main.txt\r\n2=.\\main.txt\r\n3=extra.txt\r\n4=EXTRA.txt\r\n");
            var library = PasswordLibraryStore.ReadConfiguredLibrary(new ConfigSnapshot("", dir, doc.ToText()));
            Check("configured primary and duplicate paths", library.Status == "ok" && library.Values.Count == 1
                && PasswordLibrary.PassExtraFiles(doc, dir).SequenceEqual(new[] { Path.Combine(dir, "extra.txt") }));
            File.WriteAllText(main, "newer\r\n");
            ConfigReject<InvalidOperationException>("stale external edit rejected",
                () => PasswordLibrary.WriteExternalPasswordFile(main, library));
            Check("external edit preserves newer file", File.ReadAllText(main) == "newer\r\n");
            doc.Set("passFiles", "1", "");
            Check("explicit empty list beats stale paths", PasswordLibrary.PassFileList(doc).Count == 0
                && PasswordLibrary.ExternalVaultPath(doc, dir) == "");
        }
    }
}
