using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Cache;
using ArcFlow.Core.Compression;
using ArcFlow.Core.Config;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Mojibake;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Pipeline;
using ArcFlow.Core.Preview;
using ArcFlow.Core.Shell;
using ArcFlow.Core.Tasks;
using ArcFlow.Core.Util;
using ArcFlow.Core.Watch;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        private static int failures;

        private static void Check(string name, bool ok, string detail = "")
        {
            Console.WriteLine((ok ? "PASS " : "FAIL ") + name + (detail.Length > 0 ? " | " + detail : ""));
            assertions++;
            if (!ok) failures++;
        }

        private static void Eq<T>(string name, T expected, T actual)
        {
            Check(name, EqualityComparer<T>.Default.Equals(expected, actual), "expected=[" + expected + "] actual=[" + actual + "]");
        }

        private static string FixtureDir;
        private static string cliSandbox;
        private static string selectedEngine;
        private static int skipped;
        private static int assertions;
        private const string TestSettings = "[set]\r\ndelSource=0\r\ndelWhenHasPass=0\r\ndelIntermediate=0\r\n"
            + "delAfterCopy=0\r\ncompressDeleteSource=0\r\nwinrarFallback=0\r\nbsdtarFallback=0\r\n"
            + "autoUpdate=0\r\nresultNotify=0\r\nopenFolderAfter=0\r\nwatchNotifyEnabled=0\r\nzipDir=";

        private static string TempPath(string name)
        {
            var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, name);
        }

        private static void PrepareSandbox(string sandbox, bool includeEngine)
        {
            var source = Environment.GetEnvironmentVariable("ARCFLOW_FIXTURES");
            if (string.IsNullOrWhiteSpace(source)) source = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "tests");
            source = Path.GetFullPath(source);
            var archives = Path.Combine(source, "fixtures");
            if (!Directory.Exists(archives) && Directory.Exists(source) &&
                Path.GetFileName(source.TrimEnd('\\', '/')).Equals("fixtures", StringComparison.OrdinalIgnoreCase))
            {
                archives = source;
                source = Directory.GetParent(source.TrimEnd('\\', '/')).FullName;
            }

            var engine = includeEngine ? Environment.GetEnvironmentVariable("ARCFLOW_TEST_7Z") : null;
            if (!string.IsNullOrWhiteSpace(engine))
                selectedEngine = Path.GetFullPath(Directory.Exists(engine) ? Path.Combine(engine, "7z.exe") : engine);
            Environment.SetEnvironmentVariable("ARCFLOW_TEST_7Z", selectedEngine);
            Environment.SetEnvironmentVariable("ARCFLOW_DISABLE_LEGACY_DISCOVERY", "1");
            Environment.SetEnvironmentVariable("ARCFLOW_DISABLE_CLIPBOARD", "1");
            PasswordSession.ClipboardReader = () => "";
            foreach (var key in new[] { "LOCALAPPDATA", "APPDATA", "USERPROFILE", "HOME", "TEMP", "TMP" })
            {
                var folder = Path.Combine(sandbox, key == "TMP" ? "TEMP" : key);
                Directory.CreateDirectory(folder);
                Environment.SetEnvironmentVariable(key, folder);
            }
            Directory.SetCurrentDirectory(sandbox);
            FixtureDir = Path.Combine(sandbox, "tests");
            Environment.SetEnvironmentVariable("ARCFLOW_FIXTURES", FixtureDir);
            var target = Path.Combine(FixtureDir, "fixtures");
            Directory.CreateDirectory(Path.Combine(target, "split"));
            foreach (var file in new[] { "SmartZip416-fresh.ini", "SmartZip416-legacy-input.ini", "SmartZip416-legacy-expected.ini" })
                CopyFixture(source, FixtureDir, file);
            foreach (var file in new[] {
                "sample.zip", "sample.7z", "sample-rar5.rar", "sample-rar5-hp.rar", "sample-rar5.r32",
                "polyglot.7z.bin", "polyglot.zip.mp4", "secret-aes.zip", "secret-header.7z", "secret-zipcrypto.zip",
                "cleanup.zip", "embedded-in-zip.zip", "mojibake.zip", "multi.zip", "nested.zip", "onedir.zip",
                "tasklog-smartzip416.log", "vault-smartzip416-ask.txt" })
                CopyFixture(archives, target, file);
            foreach (var file in SplitFixtures()) CopyFixture(archives, target, file);
            cliSandbox = Path.Combine(sandbox, "cli");
        }

        private static IEnumerable<string> SplitFixtures()
        {
            for (int i = 1; i <= 6; i++) yield return @"split\num.7z.00" + i;
            for (int i = 1; i <= 8; i++) yield return @"split\part.part" + i + ".rar";
        }

        private static void CopyFixture(string source, string target, string file)
        {
            var from = Path.Combine(source, file);
            if (!File.Exists(from)) return;
            var to = Path.Combine(target, file);
            File.Copy(from, to);
            File.SetAttributes(to, FileAttributes.Normal);
        }

        private static void Skip(string name, string reason)
        {
            skipped++;
            Console.WriteLine("SKIP " + name + " | " + reason);
        }

        private static void RunCase(Action test, params string[] files)
        {
            var name = test.Method.Name;
            var missing = files.SelectMany(f => f == "split" ? SplitFixtures() : new[] { f })
                .Where(f => !File.Exists(Path.Combine(FixtureDir, f.EndsWith(".ini") ? "" : "fixtures", f))).ToArray();
            if (missing.Length != 0) { Skip(name, "missing fixture " + string.Join(", ", missing)); return; }
            var previous = assertions;
            try
            {
                test();
                if (assertions == previous) Skip(name, "no assertions");
            }
            catch (Exception ex) { Check(name, false, ex.ToString()); }
        }

        private static void RunRepair(string module)
        {
            var name = "Test" + module + "Repairs";
            var method = typeof(Program).GetMethod(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            if (method == null) { Skip(name, "test module missing"); return; }
            RunCase((Action)Delegate.CreateDelegate(typeof(Action), method));
        }

        private static void RunPure()
        {
            Console.WriteLine("GROUP pure");
            Check("isolated temp", string.Equals(Path.GetTempPath().TrimEnd('\\'), Path.Combine(Directory.GetCurrentDirectory(), "TEMP"), StringComparison.OrdinalIgnoreCase));
            Check("legacy discovery disabled", Environment.GetEnvironmentVariable("ARCFLOW_DISABLE_LEGACY_DISCOVERY") == "1");
            RunCase(TestPathUtil);
            RunCase(TestIniDocument);
            var samples = new[] { "sample.zip", "sample.7z", "sample-rar5.rar", "sample-rar5-hp.rar", "sample-rar5.r32", "polyglot.zip.mp4", "polyglot.7z.bin" };
            RunCase(TestEmbeddedArchive, samples);
            RunCase(TestEmbeddedSplitAndTail, "sample.zip", "sample.7z", "sample-rar5.rar");
            RunCase(TestArchiveDetectCore, samples);
            RunCase(TestArchiveDetectSplit, "sample.zip", "split");
            RunCase(TestArchiveDetectDetect, samples.Concat(new[] { "split" }).ToArray());
            RunCase(TestZipProbe, "sample.zip", "sample.7z", "sample-rar5.rar", "polyglot.zip.mp4", "secret-aes.zip", "secret-zipcrypto.zip");
            RunCase(TestPasswordLibrary);
            RunCase(TestPasswordFilesAndMetadata);
            RunCase(TestPasswordSources);
            RunCase(TestPasswordVault, "vault-smartzip416-ask.txt");
            RunCase(TestPipelineEngine);
            RunCase(TestFlowRepairs);
            RunCase(TestConfigFreshParity, "SmartZip416-fresh.ini");
            RunCase(TestConfigServiceAndSnapshot, "SmartZip416-legacy-input.ini");
            RunCase(TestProbeCache);
            RunCase(TestFallbackUnit);
            RunCase(TestPreviewCache, "split");
            RunCase(TestWatchStateStore);
            RunCase(TestWatchVolumes);
            RunCase(TestWatchOwnership);
            RunCase(TestPasswordLibraryStore);
            RunCase(TestWatchStatePersistence);
            RunCase(TestPreviewProbePolicy);
            RunCase(TestMojibake);
            RunCase(TestExtractSemantics);
            RunCase(TestShellMenu);
            RunCase(TestExtractionInteraction);
            RunCase(TestConveyorModel);
            RunCase(TestPasswordVaultRemember);
            RunCase(TestPasswordRuntimePure);
            RunCase(TestTaskLog, "tasklog-smartzip416.log", "sample.zip");
            RunCase(TestConfigLegacyMigrationParity, "SmartZip416-legacy-input.ini", "SmartZip416-legacy-expected.ini");
            RunCase(TestConfigSmartZipAutoMigration);
            RunCase(TestPreviewProjection);
            foreach (var module in new[] { "Watch", "Extraction", "Config", "Volume", "Preview", "Settings", "Pipeline", "Coverage" })
                RunRepair(module);
        }

        private static void RunEngine()
        {
            Console.WriteLine("GROUP engine");
            var engineReady = File.Exists(selectedEngine) && string.Equals(Path.GetFileName(selectedEngine), "7z.exe", StringComparison.OrdinalIgnoreCase);
            if (engineReady && !File.Exists(Path.Combine(Path.GetDirectoryName(selectedEngine), "7z.dll")))
            {
                Skip("7-Zip", "missing 7z.dll beside ARCFLOW_TEST_7Z");
                engineReady = false;
            }
            else if (!engineReady) Skip("7-Zip", "set ARCFLOW_TEST_7Z to 7z.exe");
            var cliReady = File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.exe"));
            if (!cliReady) Skip("CLI", "missing ArcFlow.exe");
            if (cliReady)
            {
                Directory.CreateDirectory(cliSandbox);
                foreach (var file in new[] { "ArcFlow.exe", "ArcFlow.Core.dll" })
                    File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, file), Path.Combine(cliSandbox, file));
                File.WriteAllText(Path.Combine(cliSandbox, "ArcFlow.ini"), TestSettings +
                    (engineReady ? Path.GetDirectoryName(selectedEngine) : cliSandbox) + "\r\n", new UTF8Encoding(false));
                RunCase(TestCliPlan, "sample.zip", "split");
                RunCase(TestCliCopy);
                RunCase(TestCliInfo);
                RunCase(TestCliPreview, "sample.zip");
            }
            if (!engineReady || !cliReady) Skip("TestCliRepairs", !cliReady ? "missing CLI" : "missing engine");
            if (!engineReady) return;
            RunCase(TestWatchServiceCore, "sample.zip", "secret-aes.zip", "split");
            RunCase(WatchBehaviorEngineTests, "sample.zip", "split", "polyglot.zip.mp4");
            RunCase(TestFallbackExtraction, "sample-rar5.rar");
            RunCase(TestFallbackEnginesReal);
            RunCase(TestFallbackIntegration);
            RunRepair("PreviewEngine");
            RunCase(TestPreviewProjectionHost);
            RunCase(TestFlowPreviewHostLive);
            if (!cliReady) return;
            RunCase(TestCliDetect, "sample.zip", "nested.zip", "polyglot.zip.mp4", "secret-aes.zip", "split");
            RunCase(TestCliExtract, "cleanup.zip", "mojibake.zip", "multi.zip", "nested.zip", "onedir.zip", "sample.zip", "secret-aes.zip", "secret-zipcrypto.zip", "split");
            RunCase(TestCliCompress);
            RunCase(TestCliList, "sample.zip", "multi.zip", "nested.zip", "secret-aes.zip", "split");
            RunCase(TestCliCheck, "sample.zip", "secret-aes.zip", "split");
            RunCase(TestCliOpen);
            RunCase(TestExtractSemanticsEngine, "mojibake.zip", "sample.zip", "secret-aes.zip");
            TestEngineExtractionProgress();
            RunRepair("Cli");
            RunRepair("CliCoverage");
            RunCase(TestPasswordPromptHook, "secret-header.7z");
            RunCase(TestPasswordSourceCli, "secret-header.7z");
            RunCase(TestPasswordRuntimeEngine, "secret-aes.zip", "secret-header.7z");
            RunCase(TestPreviewPasswordFlow);
        }

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--isolated-conveyor-ui") return ConveyorScenes(args[1]);
            var strict = args.Contains("--strict");
            var groups = args.Where(a => a != "--strict").ToArray();
            var group = groups.Length == 0 ? "pure" : groups[0];
            if (groups.Length > 1 || (group != "pure" && group != "engine" && group != "all"))
            {
                Console.Error.WriteLine("ArcFlow.Tests.exe [pure|engine|all] [--strict]");
                return 2;
            }
            var cwd = Directory.GetCurrentDirectory();
            var sandbox = Path.Combine(Path.GetTempPath(), "af-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(sandbox);
                PrepareSandbox(sandbox, group != "pure");
                if (group != "engine") RunPure();
                if (group != "pure") RunEngine();
            }
            catch (Exception ex) { Check("test host", false, ex.ToString()); }
            finally
            {
                Directory.SetCurrentDirectory(cwd);
                try { Directory.Delete(sandbox, true); }
                catch (Exception ex) { Console.Error.WriteLine("Temporary files remain: " + ex.Message); }
            }
            Console.WriteLine("PASS={0} FAIL={1} SKIP={2}", assertions - failures, failures, skipped);
            return failures != 0 || (strict && skipped != 0) ? 1 : 0;
        }

        private static void TestPathUtil()
        {
            Eq("trim ascii/unicode", "abc", PathUtil.TrimPathText("\u3000 \t abc \u00A0\uFEFF"));
            Eq("quote plain", "\"abc\"", PathUtil.QuoteArg("abc"));
            Eq("quote space", "\"a b\"", PathUtil.QuoteArg("a b"));
            Eq("quote inner quote", "\"a\\\"b\"", PathUtil.QuoteArg("a\"b"));
            Eq("quote trailing slash", "\"a\\\\\"", PathUtil.QuoteArg("a\\"));
            Eq("quote slash quote", "\"a\\\\\\\"b\"", PathUtil.QuoteArg("a\\\"b"));
            Environment.SetEnvironmentVariable("ARCFLOW_TEST_ENV", @"C:\EnvValue");
            Eq("expand env", @"x\C:\EnvValue\y", PathUtil.ExpandEnvVariables("x\\%ARCFLOW_TEST_ENV%\\y"));
            Eq("expand unknown env", "x\\%ARCFLOW_UNKNOWN_X%\\y", PathUtil.ExpandEnvVariables("x\\%ARCFLOW_UNKNOWN_X%\\y"));
            Eq("expand unclosed", "x\\%ARCFLOW", PathUtil.ExpandEnvVariables("x\\%ARCFLOW"));
            var appDir = @"C:\Apps\ArcFlow";
            Eq("relative simple", @"C:\Apps\ArcFlow\data\a.txt", PathUtil.RelativePath("data\\a.txt", appDir));
            Eq("relative arcflowdir", @"C:\Apps\ArcFlow\7-zip", PathUtil.RelativePath("%ArcFlowDir%\\7-zip", appDir));
            Eq("relative smartzipdir legacy", @"C:\Apps\ArcFlow\7-zip", PathUtil.RelativePath("%SmartZipDir%\\7-zip", appDir));
            Eq("to app dir placeholder", "%ArcFlowDir%\\7-zip", PathUtil.ToAppPath(@"C:\Apps\ArcFlow\7-zip", appDir));
            var pathRoot = Path.Combine(Path.GetDirectoryName(TempPath("x")), "pathcompat-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(pathRoot);
            try
            {
                Eq("config path primary default", Path.Combine(pathRoot, "ArcFlow.ini"), PathUtil.ConfigPath(pathRoot));
                File.WriteAllText(Path.Combine(pathRoot, "SmartZip.ini"), "[set]\r\n");
                Eq("config path remains primary", Path.Combine(pathRoot, "ArcFlow.ini"), PathUtil.ConfigPath(pathRoot));
                Check("path query alone does not migrate", !File.Exists(Path.Combine(pathRoot, "ArcFlow.ini")));
                File.WriteAllText(Path.Combine(pathRoot, "ArcFlow.ini"), "[set]\r\n");
                Eq("config path prefers primary", Path.Combine(pathRoot, "ArcFlow.ini"), PathUtil.ConfigPath(pathRoot));
                File.WriteAllText(Path.Combine(pathRoot, "SmartZip.log"), "old");
                Eq("log path legacy fallback", Path.Combine(pathRoot, "SmartZip.log"), PathUtil.LogPath(pathRoot));
                File.WriteAllText(Path.Combine(pathRoot, "ArcFlow.log"), "new");
                Eq("log path prefers primary", Path.Combine(pathRoot, "ArcFlow.log"), PathUtil.LogPath(pathRoot));
                Directory.CreateDirectory(Path.Combine(pathRoot, "SmartZip"));
                Eq("data dir legacy fallback", Path.Combine(pathRoot, "SmartZip"), PathUtil.DataDir(pathRoot));
                Directory.CreateDirectory(Path.Combine(pathRoot, "ArcFlow"));
                Eq("data dir prefers primary", Path.Combine(pathRoot, "ArcFlow"), PathUtil.DataDir(pathRoot));
                File.WriteAllText(Path.Combine(pathRoot, "SmartZip-Agent.md"), "legacy");
                Eq("agent doc legacy fallback", Path.Combine(pathRoot, "SmartZip-Agent.md"), PathUtil.AgentDocPath(pathRoot));
                File.WriteAllText(Path.Combine(pathRoot, "ArcFlow-Agent.md"), "new");
                Eq("agent doc prefers primary", Path.Combine(pathRoot, "ArcFlow-Agent.md"), PathUtil.AgentDocPath(pathRoot));
            }
            finally { try { Directory.Delete(pathRoot, true); } catch { } }
            Eq("relative unc", @"\\nas\share\p.txt", PathUtil.RelativePath("\\\\nas\\share\\p.txt", appDir));
            Eq("relative abs", @"D:\x\a.txt", PathUtil.RelativePath("D:\\x\\a.txt", appDir));
            Eq("relative empty", "", PathUtil.RelativePath(" \t\u3000", appDir));
            Environment.SetEnvironmentVariable("ARCFLOW_TEST_ENV", null);
        }

        private static void TestIniDocument()
        {
            var path = TempPath("ArcFlow.ini");
            File.WriteAllBytes(path, new UTF8Encoding(false).GetBytes("[set]\r\nzipDir=%SmartZipDir%\\7-zip\r\nicon=\r\n\r\n[renameExp]\r\n1=^[ \\t]+<--->\r\n"));
            var doc = IniDocument.Load(path);
            Eq("ini get", "%SmartZipDir%\\7-zip", doc.Get("set", "zipDir"));
            Eq("ini get case-insensitive key", "%SmartZipDir%\\7-zip", doc.Get("SET", "ZIPDIR"));
            Eq("ini get missing default", "fallback", doc.Get("set", "missing", "fallback"));
            Check("ini has", doc.Has("renameExp", "1") && !doc.Has("renameExp", "2"));
            doc.Set("set", "zipDir", @"C:\Tools\7-zip");
            doc.Set("set", "newKey", "v");
            doc.Set("newSection", "k", "v1");
            doc.Save();
            var raw = File.ReadAllBytes(path);
            Check("ini save no bom", raw.Length >= 3 && !(raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF));
            Check("ini save crlf", Encoding.UTF8.GetString(raw).Contains("\r\n"));
            var doc2 = IniDocument.Load(path);
            Eq("ini update persisted", @"C:\Tools\7-zip", doc2.Get("set", "zipDir"));
            Eq("ini insert key", "v", doc2.Get("set", "newKey"));
            Eq("ini create section", "v1", doc2.Get("newSection", "k"));
            Eq("ini preserve other section", "^[ \\t]+<--->", doc2.Get("renameExp", "1"));
            doc2.Delete("set", "newKey");
            doc2.Save();
            var doc3 = IniDocument.Load(path);
            Check("ini delete key", !doc3.Has("set", "newKey"));
            var utf16 = TempPath("utf16.ini");
            File.WriteAllBytes(utf16, Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("[set]\r\na=中文\r\n")).ToArray());
            Eq("ini read utf16", "中文", IniDocument.Load(utf16).Get("set", "a"));
            var bom = TempPath("bom.ini");
            File.WriteAllBytes(bom, Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("[set]\r\na=值\r\n")).ToArray());
            Eq("ini read utf8 bom", "值", IniDocument.Load(bom).Get("set", "a"));
            var missing = TempPath("none.ini");
            File.Delete(missing);
            var empty = IniDocument.Load(missing);
            Eq("ini missing default", "d", empty.Get("set", "x", "d"));
            foreach (var p in new[] { path, utf16, bom })
            {
                try { Directory.Delete(Path.GetDirectoryName(p), true); } catch { }
            }
        }

        private static List<string> SemanticLines(string path, bool skipPasswordSections)
        {
            var lines = new List<string>();
            var section = "";
            foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
            {
                if (line.Length == 0) continue;
                if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
                {
                    section = line.Substring(1, line.Length - 2);
                    if (skipPasswordSections && (section == "password" || section.StartsWith("password", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    lines.Add(line);
                    continue;
                }
                if (skipPasswordSections && (section == "password" || section.StartsWith("password", StringComparison.OrdinalIgnoreCase)))
                    continue;
                lines.Add(line);
            }
            return lines;
        }

        private static void CompareFiles(string name, string expectedPath, string actualPath, bool skipPassword)
        {
            var expected = SemanticLines(expectedPath, skipPassword);
            var actual = SemanticLines(actualPath, skipPassword);
            var firstDiff = -1;
            var n = Math.Max(expected.Count, actual.Count);
            for (var i = 0; i < n; i++)
            {
                var e = i < expected.Count ? expected[i] : "<EOF>";
                var a = i < actual.Count ? actual[i] : "<EOF>";
                if (e != a) { firstDiff = i; break; }
            }
            Check(name, firstDiff < 0, firstDiff < 0 ? "" : ("line " + firstDiff + " expected=[" + (firstDiff < expected.Count ? expected[firstDiff] : "<EOF>") + "] actual=[" + (firstDiff < actual.Count ? actual[firstDiff] : "<EOF>") + "]"));
        }

        private static void TestEmbeddedArchive()
        {
            var fx = Path.Combine(FixtureDir, "fixtures");
            var zip = Path.Combine(fx, "sample.zip");
            var seven = Path.Combine(fx, "sample.7z");
            var rar5 = Path.Combine(fx, "sample-rar5.rar");
            var rar5hp = Path.Combine(fx, "sample-rar5-hp.rar");
            var rar5r32 = Path.Combine(fx, "sample-rar5.r32");
            var polyZip = Path.Combine(fx, "polyglot.zip.mp4");
            var poly7z = Path.Combine(fx, "polyglot.7z.bin");

            var p = EmbeddedArchive.Probe(zip);
            Check("embedded zip found", p.Found && p.Format == "ZIP" && p.Ext == "zip" && p.Offset == 0 && p.End == new FileInfo(zip).Length && p.Candidates == 1 && p.Failure == "none");
            Check("native zip at zero", EmbeddedArchive.NativeAtZero(zip) != null && EmbeddedArchive.NativeMagic(zip) == "ZIP");

            p = EmbeddedArchive.Probe(seven);
            Check("embedded 7z found", p.Found && p.Format == "7z" && p.Ext == "7z" && p.Offset == 0 && p.End == new FileInfo(seven).Length && p.Candidates == 1);
            Check("native 7z at zero", EmbeddedArchive.NativeAtZero(seven) != null && EmbeddedArchive.NativeMagic(seven) == "7z");

            p = EmbeddedArchive.Probe(rar5);
            Check("embedded rar5 found", p.Found && p.Format == "RAR5" && p.Ext == "rar" && p.Offset == 0 && p.End == new FileInfo(rar5).Length && !p.Encrypted && p.EndKnown);
            Check("native rar5 at zero", EmbeddedArchive.NativeAtZero(rar5) != null && EmbeddedArchive.NativeMagic(rar5) == "RAR5");

            p = EmbeddedArchive.Probe(rar5hp);
            Check("embedded rar5 header-encrypted found", p.Found && p.Format == "RAR5" && p.Offset == 0 && p.End == new FileInfo(rar5hp).Length && p.Encrypted && !p.EndKnown);
            Check("native rar5 hp at zero", EmbeddedArchive.NativeAtZero(rar5hp) != null && EmbeddedArchive.Rar5HeaderEncrypted(rar5hp));

            p = EmbeddedArchive.Probe(rar5r32);
            Check("rar5 renamed .r32 detected", p.Found && p.Format == "RAR5" && p.Offset == 0 && p.End == new FileInfo(rar5r32).Length && !EmbeddedArchive.Rar5HeaderEncrypted(rar5r32));

            p = EmbeddedArchive.Probe(polyZip);
            Check("polyglot zip offset/end", p.Found && p.Format == "ZIP" && p.Offset == 4096 && p.End == new FileInfo(polyZip).Length && p.Candidates == 1);
            Check("polyglot zip not native at zero", EmbeddedArchive.NativeAtZero(polyZip) == null && EmbeddedArchive.NativeMagic(polyZip) == "");
            var sliced = TempPath("sliced.zip");
            Check("slice polyglot zip", EmbeddedArchive.Slice(polyZip, p.Offset, p.End, sliced) && new FileInfo(sliced).Length == p.End - p.Offset && EmbeddedArchive.NativeAtZero(sliced) != null);
            try { Directory.Delete(Path.GetDirectoryName(sliced), true); } catch { }

            p = EmbeddedArchive.Probe(poly7z);
            Check("polyglot 7z offset/end", p.Found && p.Format == "7z" && p.Offset == 100 && p.End == new FileInfo(poly7z).Length && p.Candidates == 1);

            var junk = TempPath("junk.bin");
            File.WriteAllBytes(junk, Encoding.ASCII.GetBytes("this is not an archive at all, just some plain text data"));
            p = EmbeddedArchive.Probe(junk);
            Check("non archive no candidate", !p.Found && p.Failure == "no-candidate" && p.Candidates == 0 && EmbeddedArchive.NativeAtZero(junk) == null);
            p = EmbeddedArchive.Probe(zip, () => true);
            Check("probe cancellation", !p.Found && p.Failure == "cancelled" && p.Cancelled);
            try { Directory.Delete(Path.GetDirectoryName(junk), true); } catch { }
        }

        private static void TestEmbeddedSplitAndTail()
        {
            var fx = Path.Combine(FixtureDir, "fixtures");
            var zip = Path.Combine(fx, "sample.zip");
            var seven = Path.Combine(fx, "sample.7z");
            var rar5 = Path.Combine(fx, "sample-rar5.rar");

            Eq("split name zip-split", "zip-split", EmbeddedArchive.SplitPartNameKind("foo.z01"));
            Eq("split name rar-part", "rar-part", EmbeddedArchive.SplitPartNameKind("foo.part12.rar"));
            Eq("split name numeric", "numeric", EmbeddedArchive.SplitPartNameKind("foo.7z.001"));
            Eq("split name rar-old", "rar-old", EmbeddedArchive.SplitPartNameKind("foo.r00"));
            Eq("split name plain", "", EmbeddedArchive.SplitPartNameKind("foo.zip"));

            var tail = EmbeddedArchive.ZipTailInfoFile(zip);
            Check("zip tail info", tail != null && tail.EocdEnd == new FileInfo(zip).Length && tail.ZipStart == 0 && !tail.Zip64);
            Eq("seven zip total size", new FileInfo(seven).Length, EmbeddedArchive.SevenZipTotalSize(seven));
            Check("zip start/end record", EmbeddedArchive.IsZipStart(zip) && EmbeddedArchive.HasZipEndRecord(zip));
            Check("normal zip not split part", !EmbeddedArchive.IsSplitZipPart(zip));
            var rinfo = EmbeddedArchive.SplitVolumeInfo(rar5);
            Check("rar5 single volume info", rinfo.Format == "RAR5" && !rinfo.IsVolume && !rinfo.Detected);

            // >=8MB polyglot exercises FastTailZip path.
            var big = TempPath("large-polyglot.mp4");
            var prefix = 8388608L;
            using (var outFs = new FileStream(big, FileMode.Create, FileAccess.Write))
            {
                outFs.SetLength(prefix);
                outFs.Seek(prefix, SeekOrigin.Begin);
                var zbytes = File.ReadAllBytes(zip);
                outFs.Write(zbytes, 0, zbytes.Length);
            }
            var bp = EmbeddedArchive.Probe(big);
            Check("large zip fast tail path", bp.Found && bp.Format == "ZIP" && bp.Offset == prefix && bp.End == prefix + new FileInfo(zip).Length && bp.Candidates == 1 && bp.Failure == "none", "found=" + bp.Found + " off=" + bp.Offset + " end=" + bp.End + " fail=" + bp.Failure);
            Check("large polyglot not native", EmbeddedArchive.NativeAtZero(big) == null && EmbeddedArchive.NativeMagic(big) == "");

            // Orphan .z01 with PK data-descriptor head should be rejected fast; plain small .z01 stays normal file.
            var zdir = Path.GetDirectoryName(TempPath("x"));
            var orphan = Path.Combine(zdir, "orphan.z01");
            File.WriteAllBytes(orphan, new byte[] { 0x50, 0x4B, 0x07, 0x08, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20 });
            var rp = EmbeddedArchive.Probe(orphan);
            Check("orphan z01 rejected split-part", !rp.Found && rp.Failure == "split-part" && rp.SplitPart == "zip-split" && rp.Offset == 0 && rp.Format == "", "failure=" + rp.Failure + " part=" + rp.SplitPart);
            var part = Path.Combine(zdir, "x.part1.rar");
            File.WriteAllBytes(part, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26 });
            rp = EmbeddedArchive.Probe(part);
            Check("orphan rar-part rejected", !rp.Found && rp.Failure == "split-part" && rp.SplitPart == "rar-part");
            var textZ01 = Path.Combine(zdir, "plain.z01");
            File.WriteAllBytes(textZ01, Encoding.ASCII.GetBytes("not a zip, just a small text file"));
            rp = EmbeddedArchive.Probe(textZ01);
            Check("small non-pk z01 not rejected", !rp.Found && rp.Failure == "no-candidate");
            try { Directory.Delete(zdir, true); } catch { }
        }

        private static void TestArchiveDetectCore()
        {
            var fx = Path.Combine(FixtureDir, "fixtures");
            var zip = Path.Combine(fx, "sample.zip");
            var seven = Path.Combine(fx, "sample.7z");
            var rar5 = Path.Combine(fx, "sample-rar5.rar");
            var rar5hp = Path.Combine(fx, "sample-rar5-hp.rar");
            var rar5r32 = Path.Combine(fx, "sample-rar5.r32");
            var polyZip = Path.Combine(fx, "polyglot.zip.mp4");
            var poly7z = Path.Combine(fx, "polyglot.7z.bin");

            Eq("magic zip", "ZIP", ArchiveDetect.MagicFormat(zip));
            Eq("magic 7z", "7z", ArchiveDetect.MagicFormat(seven));
            Eq("magic rar5", "RAR5", ArchiveDetect.MagicFormat(rar5));
            Eq("magic rar5 hp", "RAR5", ArchiveDetect.MagicFormat(rar5hp));
            Eq("magic rar5 r32", "RAR5", ArchiveDetect.MagicFormat(rar5r32));
            Eq("magic polyglot zip", "ZIP", ArchiveDetect.MagicFormat(polyZip));
            Eq("magic polyglot 7z bin", "", ArchiveDetect.MagicFormat(poly7z));

            var d = Path.GetDirectoryName(TempPath("x"));
            Func<string, byte[], string> mk = (name, bytes) =>
            {
                var p = Path.Combine(d, name);
                File.WriteAllBytes(p, bytes);
                return p;
            };
            Eq("magic zstd", "zstd", ArchiveDetect.MagicFormat(mk("a.zst", new byte[] { 0x28, 0xB5, 0x2F, 0xFD })));
            Eq("magic lz4", "lz4", ArchiveDetect.MagicFormat(mk("a.lz4", new byte[] { 0x04, 0x22, 0x4D, 0x18 })));
            Eq("magic xz", "xz", ArchiveDetect.MagicFormat(mk("a.xz", new byte[] { 0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00 })));
            Eq("magic gzip", "gzip", ArchiveDetect.MagicFormat(mk("a.gz", new byte[] { 0x1F, 0x8B, 0x08 })));
            Eq("magic bzip2", "bzip2", ArchiveDetect.MagicFormat(mk("a.bz2", new byte[] { 0x42, 0x5A, 0x68, 0x39 })));
            Eq("magic cab", "CAB", ArchiveDetect.MagicFormat(mk("a.cab", new byte[] { 0x4D, 0x53, 0x43, 0x46 })));
            var tarBytes = new byte[512];
            Encoding.ASCII.GetBytes("ustar").CopyTo(tarBytes, 257);
            Eq("magic tar", "tar", ArchiveDetect.MagicFormat(mk("a.tar", tarBytes)));
            var isoBytes = new byte[32774];
            Encoding.ASCII.GetBytes("CD001").CopyTo(isoBytes, 32769);
            Eq("magic iso", "ISO", ArchiveDetect.MagicFormat(mk("a.iso", isoBytes)));
            Eq("magic brotli ext", "brotli", ArchiveDetect.MagicFormat(mk("a.br", new byte[] { 1, 2, 3 })));

            Eq("expected ext zip", "ZIP", ArchiveDetect.ExpectedFormatForExt("apk"));
            Eq("expected ext rar", "RAR", ArchiveDetect.ExpectedFormatForExt("rar"));
            Eq("expected ext tgz", "gzip", ArchiveDetect.ExpectedFormatForExt("tgz"));
            Eq("expected ext tbz2", "bzip2", ArchiveDetect.ExpectedFormatForExt("tbz2"));
            Eq("expected ext zst", "zstd", ArchiveDetect.ExpectedFormatForExt("zst"));
            Eq("expected ext br", "brotli", ArchiveDetect.ExpectedFormatForExt("br"));
            Eq("expected ext unknown", "", ArchiveDetect.ExpectedFormatForExt("xyz"));
            Check("format matches rar family", ArchiveDetect.FormatMatches("RAR", "RAR5") && ArchiveDetect.FormatMatches("RAR", "RAR4"));
            Check("format matches zip", ArchiveDetect.FormatMatches("ZIP", "ZIP") && !ArchiveDetect.FormatMatches("ZIP", "7z"));
            Check("format matches empty", ArchiveDetect.FormatMatches("", "7z") && ArchiveDetect.FormatMatches("ZIP", ""));

            var ie = ArchiveDetect.ProbeEmbeddedInfo(zip);
            Check("embedded info native", !ie.Found && ie.Native && ie.Format == "ZIP" && ie.Offset == 0 && ie.End == new FileInfo(zip).Length && ie.EndKnown && ie.Failure == "none" && ie.Reason == "文件本身是完整压缩包（偏移 0），未单独扫描内嵌包");
            ie = ArchiveDetect.ProbeEmbeddedInfo(polyZip);
            Check("embedded info polyglot zip", ie.Found && !ie.Native && ie.Format == "ZIP" && ie.Offset == 4096 && ie.End == new FileInfo(polyZip).Length && ie.Failure == "none" && ie.Reason == "发现内嵌/隐藏压缩包 ZIP（偏移 4096，结束 " + new FileInfo(polyZip).Length + "）");
            ie = ArchiveDetect.ProbeEmbeddedInfo(poly7z);
            Check("embedded info polyglot 7z", ie.Found && ie.Format == "7z" && ie.Offset == 100 && ie.End == new FileInfo(poly7z).Length && ie.Candidates == 1);
            var junk = mk("junk.bin", Encoding.ASCII.GetBytes("plain text, no archive here at all"));
            ie = ArchiveDetect.ProbeEmbeddedInfo(junk);
            Check("embedded info no candidate", !ie.Found && ie.Failure == "no-candidate" && ie.Reason == "未发现内嵌压缩包");

            // Synthetic PE with ZIP overlay + 7-Zip SFX marker.
            var zipBytes = File.ReadAllBytes(zip);
            const int overlay = 1024;
            var peBytes = new byte[overlay + zipBytes.Length];
            peBytes[0] = (byte)'M'; peBytes[1] = (byte)'Z';
            BitConverter.GetBytes((uint)64).CopyTo(peBytes, 0x3C);
            peBytes[64] = (byte)'P'; peBytes[65] = (byte)'E';
            BitConverter.GetBytes((ushort)1).CopyTo(peBytes, 64 + 6);
            BitConverter.GetBytes((ushort)224).CopyTo(peBytes, 64 + 20);
            BitConverter.GetBytes((ushort)0x10B).CopyTo(peBytes, 64 + 24);
            BitConverter.GetBytes((uint)0x200).CopyTo(peBytes, 64 + 24 + 224 + 16);
            BitConverter.GetBytes((uint)0x200).CopyTo(peBytes, 64 + 24 + 224 + 20);
            Encoding.ASCII.GetBytes("7-Zip SFX").CopyTo(peBytes, 0x100);
            Array.Copy(zipBytes, 0, peBytes, overlay, zipBytes.Length);
            var sfxPath = mk("sample-sfx.exe", peBytes);
            Check("pe detection", ArchiveDetect.IsPeFile(sfxPath) && !ArchiveDetect.IsPeFile(zip));
            var layout = ArchiveDetect.PeLayout(sfxPath);
            Check("pe layout overlay", layout != null && layout.Size == peBytes.Length && layout.Overlay == overlay && layout.EndLimit == peBytes.Length);
            Check("sfx candidate", ArchiveDetect.SfxCandidate(sfxPath) != null);
            var sfx = ArchiveDetect.SfxInfo(sfxPath);
            Check("sfx info", sfx != null && sfx.Found && sfx.Format == "ZIP" && sfx.Offset == overlay && sfx.End == peBytes.Length && sfx.EndKnown && !sfx.Encrypted && sfx.Sfx && sfx.SfxStub == "7-Zip SFX");
            Check("sfx archive file", ArchiveDetect.IsArchiveFile(sfxPath) && !ArchiveDetect.IsArchiveFile(junk));
            try { Directory.Delete(d, true); } catch { }
        }

        private static void TestArchiveDetectSplit()
        {
            var fx = Path.Combine(FixtureDir, "fixtures", "split");
            var numFirst = Path.Combine(fx, "num.7z.001");
            var rar1 = Path.Combine(fx, "part.part1.rar");
            var rar2 = Path.Combine(fx, "part.part2.rar");

            var vol = ArchiveDetect.Volumes(numFirst);
            Check("numeric volume set", vol.Kind == "numeric" && vol.First == numFirst && vol.FirstExists && vol.IsFirst && vol.Complete && vol.Volumes.Count == 6 && vol.Missing.Count == 0 && vol.Zero.Count == 0, "kind=" + vol.Kind + " n=" + vol.Volumes.Count + " complete=" + vol.Complete);
            var meta = ArchiveDetect.VolumeMetaOf(numFirst);
            Check("numeric 7z meta", meta.Kind == "7z-split" && meta.Format == "7Z" && meta.IsVolume && meta.Index == 1 && meta.NeedsMore && meta.TotalBytes > new FileInfo(numFirst).Length);
            var split = ArchiveDetect.InspectSplit(numFirst);
            Check("numeric inspect split", split.IsVolume && split.Complete && split.Kind == "numeric" && split.First == numFirst && split.FirstExists && split.Format == "7Z" && split.Members.Count == 6 && split.Missing.Count == 0 && split.Reason == "" && split.Content.Format == "ZIP", "complete=" + split.Complete + " reason=" + split.Reason + " format=" + split.Format + " contentFormat=" + split.Content.Format);

            vol = ArchiveDetect.Volumes(rar1);
            Check("rar5 volume set first", vol.Kind == "rar-part" && vol.First == rar1 && vol.IsFirst && vol.Complete && vol.Volumes.Count == 8 && vol.Missing.Count == 0, "kind=" + vol.Kind + " n=" + vol.Volumes.Count + " complete=" + vol.Complete);
            split = ArchiveDetect.InspectSplit(rar1);
            Check("rar5 inspect split first", split.IsVolume && split.Complete && split.Kind == "rar5" && split.First == rar1 && split.FirstExists && split.Format == "RAR5" && split.Members.Count == 8 && split.Missing.Count == 0 && split.Reason == "" && split.Content.Format == "RAR5" && split.Content.IsVolume && split.Content.NeedsMoreVolumes, "complete=" + split.Complete + " reason=" + split.Reason + " content=" + split.Content.Format + " needsMore=" + split.Content.NeedsMoreVolumes);
            split = ArchiveDetect.InspectSplit(rar2);
            Check("rar5 inspect split second", split.IsVolume && split.Complete && split.Kind == "rar5" && split.First == rar1 && !split.Vol.IsFirst && split.Members.Count == 8, "first=" + split.First + " complete=" + split.Complete);

            // Missing middle volume.
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            File.Copy(rar1, Path.Combine(tmpDir, "part.part1.rar"));
            File.Copy(rar2, Path.Combine(tmpDir, "part.part2.rar"));
            File.Copy(Path.Combine(fx, "part.part4.rar"), Path.Combine(tmpDir, "part.part4.rar"));
            var missingSplit = ArchiveDetect.InspectSplit(Path.Combine(tmpDir, "part.part1.rar"));
            Check("rar5 missing part detected", missingSplit.IsVolume && !missingSplit.Complete && missingSplit.Missing.Contains("part.part3.rar") && missingSplit.Reason.Contains("之后缺少后续分卷"), "missing=" + string.Join(",", missingSplit.Missing.ToArray()) + " reason=" + missingSplit.Reason);
            try { Directory.Delete(tmpDir, true); } catch { }

            var normal = ArchiveDetect.InspectSplit(Path.Combine(FixtureDir, "fixtures", "sample.zip"));
            Check("single inspect split", !normal.IsVolume && normal.Kind == "single" && normal.FirstExists && normal.Format == "ZIP" && normal.First == Path.Combine(FixtureDir, "fixtures", "sample.zip"));
        }

        private static void TestArchiveDetectDetect()
        {
            var fx = Path.Combine(FixtureDir, "fixtures");
            var splitFx = Path.Combine(fx, "split");
            var zip = Path.Combine(fx, "sample.zip");
            var seven = Path.Combine(fx, "sample.7z");
            var rar5 = Path.Combine(fx, "sample-rar5.rar");
            var rar5hp = Path.Combine(fx, "sample-rar5-hp.rar");
            var rar5r32 = Path.Combine(fx, "sample-rar5.r32");
            var polyZip = Path.Combine(fx, "polyglot.zip.mp4");
            var poly7z = Path.Combine(fx, "polyglot.7z.bin");

            var it = ArchiveDetect.Detect(zip);
            Check("detect sample.zip", it.Status == "ok" && it.IsArchive && it.Format == "ZIP" && it.ExtensionLooksArchive && !it.ExtensionMismatch && !it.Renamed && !it.FakeExtension && !it.Sfx && it.SfxStub == "" && !it.Split.IsVolume && it.Split.Kind == "single" && it.Split.PresentVolumes == 1 && it.Split.ContentFormat == "ZIP" && it.Split.ExpectedVolumes == -1 && !it.Split.ExpectedKnown && it.Split.CompleteKnown == false && it.Embedded.Format == "ZIP" && it.Embedded.Native && !it.Embedded.Found && it.Embedded.Offset == 0 && it.Embedded.End == new FileInfo(zip).Length && it.Reason == "压缩包（格式 ZIP）" && it.Errors.Count == 0, "status=" + it.Status + " reason=" + it.Reason);

            it = ArchiveDetect.Detect(seven);
            Check("detect sample.7z", it.IsArchive && it.Format == "7z" && it.Reason == "压缩包（格式 7z）" && it.Embedded.Format == "7z" && it.Split.ContentFormat == "ZIP");

            it = ArchiveDetect.Detect(rar5);
            Check("detect sample-rar5.rar", it.IsArchive && it.Format == "RAR5" && it.Split.ContentFormat == "RAR5" && !it.Split.HeaderEncrypted && it.Embedded.EndKnown && it.Embedded.End == new FileInfo(rar5).Length && it.Reason == "压缩包（格式 RAR5）");

            it = ArchiveDetect.Detect(rar5hp);
            Check("detect sample-rar5-hp.rar", it.IsArchive && it.Format == "RAR5" && it.Split.ContentFormat == "RAR5" && it.Split.HeaderEncrypted && !it.Embedded.EndKnown && it.Embedded.End == new FileInfo(rar5hp).Length && it.Embedded.Encrypted && it.Reason == "压缩包（格式 RAR5）");

            it = ArchiveDetect.Detect(rar5r32);
            Check("detect sample-rar5.r32", it.IsArchive && it.Format == "RAR5" && !it.ExtensionLooksArchive && it.ExtensionMismatch && it.Renamed && !it.FakeExtension && it.Reason == "压缩包（格式 RAR5）；后缀 .r32 与真实格式不一致", "reason=" + it.Reason);

            it = ArchiveDetect.Detect(polyZip);
            Check("detect polyglot.zip.mp4", it.Status == "ok" && it.IsArchive && it.Format == "ZIP" && !it.ExtensionLooksArchive && it.ExtensionMismatch && it.Renamed && it.Embedded.Found && it.Embedded.Format == "ZIP" && it.Embedded.Offset == 4096 && it.Embedded.End == new FileInfo(polyZip).Length && it.Embedded.Candidates == 1 && it.Embedded.Failure == "none" && it.Reason == "压缩包（格式 ZIP）；发现内嵌/隐藏压缩包 ZIP（偏移 4096，结束 " + new FileInfo(polyZip).Length + "）；后缀 .mp4 与内容不符" && it.Embedded.Reason == "发现内嵌/隐藏压缩包 ZIP（偏移 4096，结束 " + new FileInfo(polyZip).Length + "）", "reason=" + it.Reason);

            it = ArchiveDetect.Detect(poly7z);
            Check("detect polyglot.7z.bin", it.Status == "ok" && !it.IsArchive && it.Format == "" && !it.ExtensionLooksArchive && !it.ExtensionMismatch && !it.Renamed && it.Embedded.Found && it.Embedded.Format == "7z" && it.Embedded.Offset == 100 && it.Embedded.End == new FileInfo(poly7z).Length && it.Reason == "未直接识别为压缩包；发现内嵌/隐藏压缩包 7z（偏移 100，结束 " + new FileInfo(poly7z).Length + "）", "reason=" + it.Reason);

            it = ArchiveDetect.Detect(Path.Combine(splitFx, "num.7z.001"));
            Check("detect numeric split", it.Status == "ok" && it.IsArchive && it.Format == "7z" && it.Split.IsVolume && it.Split.Complete && it.Split.Kind == "numeric" && it.Split.PresentVolumes == 6 && it.Split.ExpectedVolumes == 6 && it.Split.ExpectedKnown && it.Split.ContentFormat == "ZIP" && !it.Split.NeedsMoreVolumes && it.Embedded.Failure == "skipped-volume" && it.Reason == "分卷齐全（6 卷，格式 7z）", "reason=" + it.Reason + " kind=" + it.Split.Kind);

            it = ArchiveDetect.Detect(Path.Combine(splitFx, "part.part1.rar"));
            Check("detect rar5 split first", it.Status == "ok" && it.IsArchive && it.Format == "RAR5" && it.Split.IsVolume && it.Split.Complete && it.Split.Kind == "rar5" && it.Split.PresentVolumes == 8 && it.Split.ExpectedVolumes == 8 && it.Split.ContentFormat == "RAR5" && it.Split.NeedsMoreVolumes && !it.Split.HeaderEncrypted && it.Embedded.Failure == "skipped-volume" && it.Reason == "分卷齐全（8 卷，格式 RAR5）", "reason=" + it.Reason + " kind=" + it.Split.Kind);

            it = ArchiveDetect.Detect(Path.Combine(splitFx, "part.part2.rar"));
            Check("detect rar5 split second", it.IsArchive && it.Format == "RAR5" && it.Split.IsVolume && it.Split.Complete && it.Split.Kind == "rar5" && Path.GetFileName(it.Split.First) == "part.part1.rar" && it.Split.PresentVolumes == 8 && it.Split.ExpectedVolumes == 8 && it.Reason == "分卷齐全（8 卷，格式 RAR5）", "reason=" + it.Reason);

            var json = ArchiveDetect.ToDetectItemJson(ArchiveDetect.Detect(polyZip));
            Check("detect json serialization", json.StartsWith("{\"status\":\"ok\",\"path\":") && json.Contains("\"embedded\":{\"found\":true,\"format\":\"ZIP\",\"offset\":4096,\"end\":4254,\"endKnown\":true") && json.Contains("\"reason\":\"压缩包（格式 ZIP）；发现内嵌/隐藏压缩包 ZIP（偏移 4096，结束 4254）；后缀 .mp4 与内容不符\"") && json.Contains("\"errors\":[]"));

            // Nonexistent file and directory early returns.
            it = ArchiveDetect.Detect(Path.Combine(TempPath("x"), "no-such-file.zip"));
            Check("detect missing file", it.Status == "failed" && !it.Exists && it.Reason == "文件不存在" && it.Errors.Count == 1 && it.Errors[0].Message == "文件不存在");
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            it = ArchiveDetect.Detect(tmpDir);
            Check("detect directory rejected", it.Status == "failed" && it.IsDirectory && it.Reason == "仅支持检测文件路径（输入是文件夹）" && it.Errors.Count == 1);
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestCliPlan()
        {
            var fx = Path.Combine(FixtureDir, "fixtures");
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var missDir = Path.Combine(tmpDir, "miss-plan");
            Directory.CreateDirectory(missDir);
            File.Copy(Path.Combine(fx, "split", "part.part1.rar"), Path.Combine(missDir, "part.part1.rar"));
            File.Copy(Path.Combine(fx, "split", "part.part2.rar"), Path.Combine(missDir, "part.part2.rar"));
            File.Copy(Path.Combine(fx, "split", "part.part4.rar"), Path.Combine(missDir, "part.part4.rar"));
            var resultPath = Path.Combine(tmpDir, "plan.json");
            var first = Path.Combine(fx, "split", "part.part2.rar");
            var sample = Path.Combine(fx, "sample.zip");
            var missing = Path.Combine(missDir, "part.part1.rar");
            var r = RunCli("plan", "--result=" + resultPath, first, sample, missing);
            Check("cli plan exit", r.Exit == 0 && r.Err == "", "exit=" + r.Exit + " err=" + r.Err);
            Check("cli plan counts", r.Out.StartsWith("{\"selected\":3,\"groups\":3,\"expectedTasks\":2,\"blockedGroups\":1,\"items\":[") && r.Out.EndsWith("]}\n", StringComparison.Ordinal), r.Out);
            Check("cli plan split group", r.Out.Contains("\"first\":\"" + Path.Combine(fx, "split", "part.part1.rar").Replace("\\", "\\\\") + "\",\"firstExists\":true,\"kind\":\"rar-part\",\"selectedCount\":1,\"volumeCount\":8,\"isFirstSelected\":false,\"missing\":[],\"zero\":[],\"setBytes\":7412,\"expectedTasks\":1"), r.Out);
            Check("cli plan single group", r.Out.Contains("\"first\":\"" + sample.Replace("\\", "\\\\") + "\",\"firstExists\":true,\"kind\":\"single\",\"selectedCount\":1,\"volumeCount\":1,\"isFirstSelected\":true,\"missing\":[],\"zero\":[],\"setBytes\":158,\"expectedTasks\":1"));
            Check("cli plan blocked group", r.Out.Contains("\"first\":\"" + missing.Replace("\\", "\\\\") + "\",\"firstExists\":true,\"kind\":\"rar-part\",\"selectedCount\":1,\"volumeCount\":3,\"isFirstSelected\":true,\"missing\":[\"part.part3.rar\"],\"zero\":[],\"setBytes\":3072,\"expectedTasks\":0"));
            Check("cli plan result file", File.Exists(resultPath) && File.ReadAllText(resultPath, Encoding.UTF8).TrimEnd('\n') == r.Out.TrimEnd('\n'));
            r = RunCli("plan", "--bad=x", sample);
            Check("cli plan invalid option", r.Exit == 2 && r.Err.Contains("ArcFlow: 无效的命令参数：--bad=x"));
            r = RunCli("plan", Path.Combine(tmpDir, "missing.zip"));
            Check("cli plan missing input", r.Exit == 2 && r.Err.Contains("ArcFlow: 输入路径不存在："));
            r = RunCli("plan");
            Check("cli plan no input", r.Exit == 2 && r.Err.Contains("ArcFlow: 缺少输入路径或输入路径不存在。"));
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestCliExtract()
        {
            var z7 = selectedEngine;
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var appDir = Path.Combine(tmpDir, "app");
            Directory.CreateDirectory(appDir);
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.exe"), Path.Combine(appDir, "ArcFlow.exe"));
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.Core.dll"), Path.Combine(appDir, "ArcFlow.Core.dll"));
            File.WriteAllText(Path.Combine(appDir, "ArcFlow.ini"), TestSettings + Path.GetDirectoryName(z7) + "\r\nnesting=1\r\n", new UTF8Encoding(false));
            var exe = Path.Combine(appDir, "ArcFlow.exe");
            var fx = Path.Combine(FixtureDir, "fixtures");

            var out1 = Path.Combine(tmpDir, "out1");
            Directory.CreateDirectory(out1);
            var res1 = Path.Combine(tmpDir, "r1.json");
            var r = RunProcess(exe, appDir, "x", "--output=" + out1, "--notify=off", "--open-folder=off", "--mojibake=off", "--result=" + res1, Path.Combine(fx, "sample.zip"));
            Check("x sample exit/json", r.Exit == 0 && r.Err == "" && r.Out.StartsWith("{\"version\":1,\"command\":\"x\",\"status\":\"ok\",\"tasks\":[{\"status\":\"ok\",\"sources\":[") && r.Out.EndsWith("]}]}\n", StringComparison.Ordinal), "exit=" + r.Exit + " err=" + r.Err + " out=" + r.Out);
            Check("x sample output", File.Exists(Path.Combine(out1, "a.txt")) && File.ReadAllText(Path.Combine(out1, "a.txt")).StartsWith("arcflow-test") && File.ReadAllText(res1, Encoding.UTF8).TrimEnd('\n') == r.Out.TrimEnd('\n'));
            Check("x sample json fields", r.Out.Contains("\"outputs\":[\"" + Path.Combine(out1, "a.txt").Replace("\\", "\\\\") + "\"]") && r.Out.Contains("\"localOutputs\":[\"" + Path.Combine(out1, "a.txt").Replace("\\", "\\\\") + "\"]") && r.Out.Contains("\"errors\":[],\"skips\":[]"));

            // Folder inputs are kept as structured failures and mixed drops still extract the archives.
            var folderInput = Directory.CreateDirectory(Path.Combine(tmpDir, "folder-input")).FullName;
            File.WriteAllText(Path.Combine(folderInput, "inside.txt"), "inside");
            var outFolderInput = Directory.CreateDirectory(Path.Combine(tmpDir, "out-folder-input")).FullName;
            var resFolderInput = Path.Combine(tmpDir, "rfolder.json");
            r = RunProcess(exe, appDir, "x", "--output=" + outFolderInput, "--notify=off", "--open-folder=off",
                "--result=" + resFolderInput, folderInput, Path.Combine(fx, "sample.zip"));
            Check("x folder input structured failure and mixed drop continues",
                r.Exit == 1 && r.Out.Contains("\"status\":\"partial\"")
                && r.Out.Contains("\"message\":\"输入是文件夹，不支持直接解压；请选择压缩包文件\"")
                && File.Exists(Path.Combine(outFolderInput, "a.txt")),
                "exit=" + r.Exit + " out=" + r.Out);
            r = RunProcess(exe, appDir, "x", "--output=" + outFolderInput, "--notify=off", "--open-folder=off", folderInput);
            Check("x folder only returns structured failure",
                r.Exit == 1 && r.Out.Contains("\"status\":\"failed\"")
                && r.Out.Contains("输入是文件夹，不支持直接解压；请选择压缩包文件"),
                "exit=" + r.Exit + " out=" + r.Out);

            // Conflict numbering on second extraction.
            var res1b = Path.Combine(tmpDir, "r1b.json");
            r = RunProcess(exe, appDir, "x", "--output=" + out1, "--notify=off", "--open-folder=off", "--result=" + res1b, Path.Combine(fx, "sample.zip"));
            Check("x conflict numbering", r.Exit == 0 && File.Exists(Path.Combine(out1, "a_1.txt")) && File.ReadAllText(res1b, Encoding.UTF8).Contains("a_1.txt"));

            // Multi-file smart layout.
            var out2 = Path.Combine(tmpDir, "out2");
            Directory.CreateDirectory(out2);
            var res2 = Path.Combine(tmpDir, "r2.json");
            r = RunProcess(exe, appDir, "x", "--output=" + out2, "--notify=off", "--open-folder=off", "--result=" + res2, Path.Combine(fx, "multi.zip"));
            Check("x multi smart", r.Exit == 0 && File.Exists(Path.Combine(out2, "a.txt")) && File.Exists(Path.Combine(out2, "b.txt")) && !Directory.Exists(Path.Combine(out2, "multi")) && r.Out.Contains("a.txt") && r.Out.Contains("b.txt"));

            // Single top-level directory containing one file -> flattened to that file (SmartZip behavior).
            var out3 = Path.Combine(tmpDir, "out3");
            Directory.CreateDirectory(out3);
            var res3 = Path.Combine(tmpDir, "r3.json");
            r = RunProcess(exe, appDir, "x", "--output=" + out3, "--notify=off", "--open-folder=off", "--result=" + res3, Path.Combine(fx, "onedir.zip"));
            Check("x onedir smart flatten", r.Exit == 0 && File.Exists(Path.Combine(out3, "c.txt")) && !Directory.Exists(Path.Combine(out3, "dir")) && File.ReadAllText(res3, Encoding.UTF8).Contains("c.txt"));

            // Folder layouts.
            var out4 = Path.Combine(tmpDir, "out4");
            Directory.CreateDirectory(out4);
            var res4 = Path.Combine(tmpDir, "r4.json");
            r = RunProcess(exe, appDir, "x", "--output=" + out4, "--notify=off", "--open-folder=off", "--layout=archive-name", "--result=" + res4, Path.Combine(fx, "multi.zip"));
            Check("x archive-name layout", r.Exit == 0 && Directory.Exists(Path.Combine(out4, "multi")) && File.Exists(Path.Combine(out4, "multi", "a.txt")) && File.Exists(Path.Combine(out4, "multi", "b.txt")) && r.Out.Contains("multi"));
            r = RunProcess(exe, appDir, "x", "--output=" + out4, "--notify=off", "--open-folder=off", "--layout=archive-name", "--result=" + Path.Combine(tmpDir, "r4b.json"), Path.Combine(fx, "multi.zip"));
            Check("x archive-name conflict", r.Exit == 0 && Directory.Exists(Path.Combine(out4, "multi_1")) && File.Exists(Path.Combine(out4, "multi_1", "a.txt")));

            var out5 = Path.Combine(tmpDir, "out5");
            Directory.CreateDirectory(out5);
            r = RunProcess(exe, appDir, "x", "--output=" + out5, "--notify=off", "--open-folder=off", "--layout=archive-file-name", "--result=" + Path.Combine(tmpDir, "r5.json"), Path.Combine(fx, "multi.zip"));
            Check("x archive-file-name layout", r.Exit == 0 && Directory.Exists(Path.Combine(out5, "multi.zip")) && File.Exists(Path.Combine(out5, "multi.zip", "a.txt")));

            // Encrypted zip with --password.
            var out6 = Path.Combine(tmpDir, "out6");
            Directory.CreateDirectory(out6);
            var res6 = Path.Combine(tmpDir, "r6.json");
            r = RunProcess(exe, appDir, "x", "--output=" + out6, "--notify=off", "--open-folder=off", "--password=ArcFlowPass!", "--result=" + res6, Path.Combine(fx, "secret-aes.zip"));
            Check("x encrypted aes with password", r.Exit == 0 && File.Exists(Path.Combine(out6, "secret.txt")) && File.ReadAllText(Path.Combine(out6, "secret.txt")).Contains("ArcFlow secret content"), "exit=" + r.Exit + " out=" + r.Out + " err=" + r.Err);
            var out6b = Path.Combine(tmpDir, "out6b");
            Directory.CreateDirectory(out6b);
            var cliIni = Path.Combine(appDir, "ArcFlow.ini");
            var cliDoc = IniDocument.Load(cliIni);
            cliDoc.Delete("temp", "lastPass");
            cliDoc.Save();
            r = RunProcess(exe, appDir, "x", "--output=" + out6b, "--notify=off", "--open-folder=off", "--password=wrong", "--result=" + Path.Combine(tmpDir, "r6b.json"), Path.Combine(fx, "secret-aes.zip"));
            Check("x encrypted wrong password fails", r.Exit == 1 && r.Out.Contains("\"status\":\"failed\"") && r.Out.Contains("\"message\":\"密码错误或压缩包已加密\""), "exit=" + r.Exit + " out=" + r.Out);

            // Automatic password library lookup (ini [password]) for AES and ZipCrypto.
            var appDir2 = Path.Combine(tmpDir, "app2");
            Directory.CreateDirectory(appDir2);
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.exe"), Path.Combine(appDir2, "ArcFlow.exe"));
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.Core.dll"), Path.Combine(appDir2, "ArcFlow.Core.dll"));
            var ini2Path = Path.Combine(appDir2, "ArcFlow.ini");
            File.WriteAllText(ini2Path, TestSettings + Path.GetDirectoryName(z7) + "\r\n\r\n[password]\r\n1=ArcFlowPass!\r\n2=another\r\n", new UTF8Encoding(false));
            var exe2 = Path.Combine(appDir2, "ArcFlow.exe");
            var out7 = Path.Combine(tmpDir, "out7");
            Directory.CreateDirectory(out7);
            r = RunProcess(exe2, appDir2, "x", "--output=" + out7, "--notify=off", "--open-folder=off", "--result=" + Path.Combine(tmpDir, "r7.json"), Path.Combine(fx, "secret-aes.zip"));
            Check("x reads password from ini library", r.Exit == 0 && File.Exists(Path.Combine(out7, "secret.txt")) && File.ReadAllText(Path.Combine(out7, "secret.txt")).Contains("ArcFlow secret content"), "exit=" + r.Exit + " out=" + r.Out + " err=" + r.Err);
            var out8 = Path.Combine(tmpDir, "out8");
            Directory.CreateDirectory(out8);
            r = RunProcess(exe2, appDir2, "x", "--output=" + out8, "--notify=off", "--open-folder=off", "--result=" + Path.Combine(tmpDir, "r8.json"), Path.Combine(fx, "secret-zipcrypto.zip"));
            Check("x reads zipcrypto password from ini library", r.Exit == 0 && File.Exists(Path.Combine(out8, "secret.txt")), "exit=" + r.Exit + " out=" + r.Out + " err=" + r.Err);

            // Nested extraction: default flattened final product, off keeps inner archive, folder layout keeps wrapper folder.
            var out9 = Path.Combine(tmpDir, "out9");
            Directory.CreateDirectory(out9);
            var res9 = Path.Combine(tmpDir, "r9.json");
            r = RunProcess(exe, appDir, "x", "--output=" + out9, "--notify=off", "--open-folder=off", "--result=" + res9, Path.Combine(fx, "nested.zip"));
            Check("x nested retains intermediate", r.Exit == 0 && File.Exists(Path.Combine(out9, "deep.txt")) && File.Exists(Path.Combine(out9, "inner.zip")), "exit=" + r.Exit + " out=" + r.Out + " files=" + string.Join(",", Directory.GetFileSystemEntries(out9)));
            var out10 = Path.Combine(tmpDir, "out10");
            Directory.CreateDirectory(out10);
            r = RunProcess(exe, appDir, "x", "--output=" + out10, "--notify=off", "--open-folder=off", "--nested=off", "--result=" + Path.Combine(tmpDir, "r10.json"), Path.Combine(fx, "nested.zip"));
            Check("x nested off", r.Exit == 0 && File.Exists(Path.Combine(out10, "inner.zip")) && !File.Exists(Path.Combine(out10, "deep.txt")), "exit=" + r.Exit + " files=" + string.Join(",", Directory.GetFileSystemEntries(out10)));
            var out11 = Path.Combine(tmpDir, "out11");
            Directory.CreateDirectory(out11);
            r = RunProcess(exe, appDir, "x", "--output=" + out11, "--notify=off", "--open-folder=off", "--layout=archive-name", "--result=" + Path.Combine(tmpDir, "r11.json"), Path.Combine(fx, "nested.zip"));
            Check("x nested folder layout", r.Exit == 0 && File.Exists(Path.Combine(out11, "nested", "deep.txt")) && File.Exists(Path.Combine(out11, "nested", "inner.zip")) && r.Out.Contains(Path.Combine(out11, "nested").Replace("\\", "\\\\")) && !r.Out.Contains("deep.txt"), "exit=" + r.Exit + " out=" + r.Out + " files=" + string.Join(",", Directory.GetFiles(out11, "*", SearchOption.AllDirectories)));

            // Split volume extraction and missing-volume failure.
            var splitFx = Path.Combine(fx, "split");
            var out12 = Path.Combine(tmpDir, "out12");
            Directory.CreateDirectory(out12);
            var res12 = Path.Combine(tmpDir, "r12.json");
            r = RunProcess(exe, appDir, "x", "--output=" + out12, "--notify=off", "--open-folder=off", "--result=" + res12, Path.Combine(splitFx, "num.7z.001"));
            Check("x split numeric 7z", r.Exit == 0 && File.Exists(Path.Combine(out12, "data.bin")) && new FileInfo(Path.Combine(out12, "data.bin")).Length == 5000 && r.Out.Contains("num.7z.001"), "exit=" + r.Exit + " out=" + r.Out + " err=" + r.Err);
            var out13 = Path.Combine(tmpDir, "out13");
            Directory.CreateDirectory(out13);
            var res13 = Path.Combine(tmpDir, "r13.json");
            r = RunProcess(exe, appDir, "x", "--output=" + out13, "--notify=off", "--open-folder=off", "--result=" + res13, Path.Combine(splitFx, "part.part2.rar"));
            Check("x split rar5 from second part", r.Exit == 0 && File.Exists(Path.Combine(out13, "data.bin")) && new FileInfo(Path.Combine(out13, "data.bin")).Length == 5000 && r.Out.Contains("part.part1.rar") && r.Out.Contains("\"first\":\"" + Path.Combine(splitFx, "part.part1.rar").Replace("\\", "\\\\") + "\"") && r.Out.Contains("\"sources\":[\"" + Path.Combine(splitFx, "part.part2.rar").Replace("\\", "\\\\") + "\"]"), "exit=" + r.Exit + " out=" + r.Out);
            var missDir = Path.Combine(tmpDir, "miss-split");
            Directory.CreateDirectory(missDir);
            File.Copy(Path.Combine(splitFx, "part.part1.rar"), Path.Combine(missDir, "part.part1.rar"));
            File.Copy(Path.Combine(splitFx, "part.part2.rar"), Path.Combine(missDir, "part.part2.rar"));
            File.Copy(Path.Combine(splitFx, "part.part4.rar"), Path.Combine(missDir, "part.part4.rar"));
            var out14 = Path.Combine(tmpDir, "out14");
            Directory.CreateDirectory(out14);
            r = RunProcess(exe, appDir, "x", "--output=" + out14, "--notify=off", "--open-folder=off", "--result=" + Path.Combine(tmpDir, "r14.json"), Path.Combine(missDir, "part.part1.rar"));
            Check("x split missing volume fails", r.Exit == 1 && r.Out.Contains("\"status\":\"failed\"") && r.Out.Contains("分卷不齐全"), "exit=" + r.Exit + " out=" + r.Out);

            // Final-output rename rules (renameExt/renameName/renameExp) and wrapper folder preservation.
            var appDir3 = Path.Combine(tmpDir, "app3");
            Directory.CreateDirectory(appDir3);
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.exe"), Path.Combine(appDir3, "ArcFlow.exe"));
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.Core.dll"), Path.Combine(appDir3, "ArcFlow.Core.dll"));
            var ini3Path = Path.Combine(appDir3, "ArcFlow.ini");
            File.WriteAllText(ini3Path,
                TestSettings + Path.GetDirectoryName(z7) + "\r\nnesting=1\r\n\r\n"
                + "[renameExt]\r\n1=txt<--->md\r\n[renameName]\r\n1=a<--->renamed\r\n2=multi<--->X\r\n[renameExp]\r\n1=^renamed<--->R\r\n",
                new UTF8Encoding(false));
            var exe3 = Path.Combine(appDir3, "ArcFlow.exe");
            var out15 = Path.Combine(tmpDir, "out15");
            Directory.CreateDirectory(out15);
            r = RunProcess(exe3, appDir3, "x", "--output=" + out15, "--notify=off", "--open-folder=off", "--result=" + Path.Combine(tmpDir, "r15.json"), Path.Combine(fx, "sample.zip"));
            Check("x rename rules", r.Exit == 0 && File.Exists(Path.Combine(out15, "R.md")) && !File.Exists(Path.Combine(out15, "a.txt")) && r.Out.Contains("R.md") && !r.Out.Contains("a.txt"), "exit=" + r.Exit + " out=" + r.Out + " files=" + string.Join(",", Directory.GetFileSystemEntries(out15)));
            var out16 = Path.Combine(tmpDir, "out16");
            Directory.CreateDirectory(out16);
            r = RunProcess(exe3, appDir3, "x", "--output=" + out16, "--notify=off", "--open-folder=off", "--layout=archive-name", "--result=" + Path.Combine(tmpDir, "r16.json"), Path.Combine(fx, "multi.zip"));
            Check("x rename keeps wrapper folder", r.Exit == 0 && Directory.Exists(Path.Combine(out16, "multi")) && File.Exists(Path.Combine(out16, "multi", "R.md")) && !Directory.Exists(Path.Combine(out16, "X")), "exit=" + r.Exit + " out=" + r.Out + " files=" + string.Join(",", Directory.GetFileSystemEntries(out16, "*", SearchOption.AllDirectories)));

            // Copy to folder with local copies retained, and silent archive-like skip.
            var out17 = Path.Combine(tmpDir, "out17");
            var copy17 = Path.Combine(tmpDir, "copy17");
            Directory.CreateDirectory(out17);
            Directory.CreateDirectory(copy17);
            r = RunProcess(exe, appDir, "x", "--output=" + out17, "--notify=off", "--open-folder=off", "--copy-to=" + copy17, "--result=" + Path.Combine(tmpDir, "r17.json"), Path.Combine(fx, "multi.zip"));
            Check("x copy to folder", r.Exit == 0 && File.Exists(Path.Combine(copy17, "a.txt")) && File.Exists(Path.Combine(copy17, "b.txt")) && File.Exists(Path.Combine(out17, "a.txt")) && r.Out.Contains("\"copies\":[{\"source\":") && r.Out.Contains("\"path\":\"" + Path.Combine(copy17, "a.txt").Replace("\\", "\\\\") + "\"}") && r.Out.Contains("\"outputs\":[\"" + Path.Combine(copy17, "a.txt").Replace("\\", "\\\\") + "\"") && r.Out.Contains("\"localOutputs\":[\"" + Path.Combine(out17, "a.txt").Replace("\\", "\\\\") + "\""), "exit=" + r.Exit + " out=" + r.Out);
            var out19 = Path.Combine(tmpDir, "out19");
            var copy19 = Path.Combine(tmpDir, "copy19");
            Directory.CreateDirectory(out19);
            Directory.CreateDirectory(copy19);
            r = RunProcess(exe, appDir, "x", "--output=" + out19, "--notify=off", "--open-folder=off", "--nested=off", "--copy-to=" + copy19, "--result=" + Path.Combine(tmpDir, "r19.json"), Path.Combine(fx, "nested.zip"));
            Check("x copy skips archive-like", r.Exit == 1 && r.Out.Contains("\"status\":\"partial\"") && r.Out.Contains("\"skips\":[{") && File.Exists(Path.Combine(out19, "inner.zip")) && !File.Exists(Path.Combine(copy19, "inner.zip")) && r.Out.Contains("\"copies\":[]") && r.Out.Contains("\"localOutputs\":[\"" + Path.Combine(out19, "inner.zip").Replace("\\", "\\\\") + "\"]"), "exit=" + r.Exit + " out=" + r.Out);

            // Recycle behavior is tested by ExtractionTests with an injected recorder.

            var src23Dir = Path.Combine(tmpDir, "src23");
            Directory.CreateDirectory(src23Dir);
            var src23 = Path.Combine(src23Dir, "sample.zip");
            File.Copy(Path.Combine(fx, "sample.zip"), src23);
            var out23 = Path.Combine(tmpDir, "out23");
            Directory.CreateDirectory(out23);
            r = RunProcess(exe, appDir, "x", "--output=" + out23, "--notify=off", "--open-folder=off", "--source=keep", "--result=" + Path.Combine(tmpDir, "r23.json"), src23);
            Check("x source keep", r.Exit == 0 && File.Exists(src23) && File.Exists(Path.Combine(out23, "a.txt")));

            // deleteExp cleanup before layout.
            var appDir6 = Path.Combine(tmpDir, "app6");
            Directory.CreateDirectory(appDir6);
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.exe"), Path.Combine(appDir6, "ArcFlow.exe"));
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.Core.dll"), Path.Combine(appDir6, "ArcFlow.Core.dll"));
            File.WriteAllText(Path.Combine(appDir6, "ArcFlow.ini"), TestSettings + Path.GetDirectoryName(z7) + "\r\n\r\n[deleteExp]\r\n1=^junk\r\n2=\\.log$\r\n", new UTF8Encoding(false));
            var exe6 = Path.Combine(appDir6, "ArcFlow.exe");
            var out26 = Path.Combine(tmpDir, "out26");
            Directory.CreateDirectory(out26);
            r = RunProcess(exe6, appDir6, "x", "--output=" + out26, "--notify=off", "--open-folder=off", "--result=" + Path.Combine(tmpDir, "r26.json"), Path.Combine(fx, "cleanup.zip"));
            var left26 = Directory.GetFileSystemEntries(out26).Select(Path.GetFileName).OrderBy(x => x).ToArray();
            Check("x deleteExp cleanup", r.Exit == 0 && left26.Length == 1 && left26[0] == "keep.txt" && File.Exists(Path.Combine(out26, "keep.txt")), "exit=" + r.Exit + " files=" + string.Join(",", left26) + " out=" + r.Out);

            // CLI exclude/rename/rules options.
            var appDir7 = Path.Combine(tmpDir, "app7");
            Directory.CreateDirectory(appDir7);
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.exe"), Path.Combine(appDir7, "ArcFlow.exe"));
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.Core.dll"), Path.Combine(appDir7, "ArcFlow.Core.dll"));
            File.WriteAllText(Path.Combine(appDir7, "ArcFlow.ini"), TestSettings + Path.GetDirectoryName(z7) + "\r\n", new UTF8Encoding(false));
            var exe7 = Path.Combine(appDir7, "ArcFlow.exe");
            var out27 = Path.Combine(tmpDir, "out27");
            Directory.CreateDirectory(out27);
            r = RunProcess(exe7, appDir7, "x", "--output=" + out27, "--notify=off", "--open-folder=off", "--exclude-name=junk", "--rename-ext=txt:md", Path.Combine(fx, "cleanup.zip"));
            var files27 = Directory.GetFiles(out27, "*", SearchOption.AllDirectories).Select(x => x.Substring(out27.Length).TrimStart('\\')).OrderBy(x => x).ToArray();
            Check("x exclude-name and rename-ext", r.Exit == 0 && files27.SequenceEqual(new[] { "keep.md", @"sub\drop.log" }), "exit=" + r.Exit + " files=" + string.Join(",", files27) + " out=" + r.Out);
            var out28 = Path.Combine(tmpDir, "out28");
            Directory.CreateDirectory(out28);
            r = RunProcess(exe7, appDir7, "x", "--output=" + out28, "--notify=off", "--open-folder=off", "--exclude-ext=tmp", Path.Combine(fx, "cleanup.zip"));
            var files28 = Directory.GetFiles(out28, "*", SearchOption.AllDirectories).Select(x => x.Substring(out28.Length).TrimStart('\\')).OrderBy(x => x).ToArray();
            Check("x exclude-ext", r.Exit == 0 && files28.SequenceEqual(new[] { "keep.txt", @"sub\drop.log" }), "exit=" + r.Exit + " files=" + string.Join(",", files28));
            var out29 = Path.Combine(tmpDir, "out29");
            Directory.CreateDirectory(out29);
            r = RunProcess(exe6, appDir6, "x", "--output=" + out29, "--notify=off", "--open-folder=off", "--rules=off", "--rename-ext=txt:md", Path.Combine(fx, "cleanup.zip"));
            var files29 = Directory.GetFiles(out29, "*", SearchOption.AllDirectories).Select(x => x.Substring(out29.Length).TrimStart('\\')).OrderBy(x => x).ToArray();
            Check("x rules off skips config deleteExp but keeps cli rename", r.Exit == 0 && files29.SequenceEqual(new[] { "junk.tmp", "keep.md", @"sub\drop.log" }), "exit=" + r.Exit + " files=" + string.Join(",", files29));

            // Auto mojibake repair at finalize frame.
            var out30 = Path.Combine(tmpDir, "out30");
            Directory.CreateDirectory(out30);
            r = RunProcess(exe7, appDir7, "x", "--output=" + out30, "--notify=off", "--open-folder=off", Path.Combine(fx, "mojibake.zip"));
            var files30 = Directory.GetFiles(out30).Select(Path.GetFileName).ToArray();
            Check("x mojibake auto repair", r.Exit == 0 && files30.Length == 1 && files30[0] == "中文.txt" && r.Out.Contains("中文.txt"), "exit=" + r.Exit + " files=" + string.Join(",", files30) + " out=" + r.Out);
            var log30 = File.ReadAllText(Path.Combine(appDir7, "ArcFlow.log"), Encoding.UTF8).Split(new[] { "\n===== ArcFlow log =====\n" }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            var log30Entry = TaskLog.Parse(log30 ?? "");
            Check("x mojibake auto repair log", log30Entry != null && log30Entry.Steps.Any(s => s.Contains("自动还原乱码文件名: 1 项")), "steps=" + (log30Entry == null ? "" : string.Join("|", log30Entry.Steps.ToArray())));
            var out31 = Path.Combine(tmpDir, "out31");
            Directory.CreateDirectory(out31);
            r = RunProcess(exe7, appDir7, "x", "--output=" + out31, "--notify=off", "--open-folder=off", "--mojibake=off", Path.Combine(fx, "mojibake.zip"));
            var files31 = Directory.GetFiles(out31).Select(Path.GetFileName).ToArray();
            Check("x mojibake off keeps garbled", r.Exit == 0 && files31.Length == 1 && files31[0] != "中文.txt" && MojibakeService.IsGarbledName(files31[0]), "exit=" + r.Exit + " files=" + string.Join(",", files31));

            r = RunProcess(exe7, appDir7, "x", "--as-ext=.bad.ext.extra", Path.Combine(fx, "cleanup.zip"));
            Check("x invalid as-ext", r.Exit == 2 && r.Err.Contains("ArcFlow: 无效的扩展名：bad.ext.extra"));
            r = RunProcess(exe7, appDir7, "x", "--exclude-ext=a/b", Path.Combine(fx, "cleanup.zip"));
            Check("x invalid exclude-ext", r.Exit == 2 && r.Err.Contains("ArcFlow: 无效的扩展名：a/b"));
            r = RunProcess(exe7, appDir7, "x", "--rename-ext=bad", Path.Combine(fx, "cleanup.zip"));
            Check("x invalid rename-ext", r.Exit == 2 && r.Err.Contains("ArcFlow: --rename-ext 用法：旧后缀:新后缀。"));
            r = RunProcess(exe7, appDir7, "x", "--exclude-name=a*b", Path.Combine(fx, "cleanup.zip"));
            Check("x invalid exclude-name", r.Exit == 2 && r.Err.Contains("ArcFlow: --exclude-name 需要文件名中的普通文字。"));

            // Task log writing and logMax trimming.
            var appDir5 = Path.Combine(tmpDir, "app5");
            Directory.CreateDirectory(appDir5);
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.exe"), Path.Combine(appDir5, "ArcFlow.exe"));
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.Core.dll"), Path.Combine(appDir5, "ArcFlow.Core.dll"));
            File.WriteAllText(Path.Combine(appDir5, "ArcFlow.ini"), TestSettings + Path.GetDirectoryName(z7) + "\r\nnesting=1\r\nlogMax=2\r\n", new UTF8Encoding(false));
            var exe5 = Path.Combine(appDir5, "ArcFlow.exe");
            var out24 = Path.Combine(tmpDir, "out24");
            var out25 = Path.Combine(tmpDir, "out25");
            Directory.CreateDirectory(out24);
            Directory.CreateDirectory(out25);
            r = RunProcess(exe5, appDir5, "x", "--output=" + out24, "--notify=off", "--open-folder=off", "--mojibake=off", "--result=" + Path.Combine(tmpDir, "r24.json"), Path.Combine(fx, "sample.zip"));
            Check("x log first run", r.Exit == 0);
            r = RunProcess(exe5, appDir5, "x", "--output=" + out25, "--notify=off", "--open-folder=off", "--mojibake=off", "--result=" + Path.Combine(tmpDir, "r25.json"), Path.Combine(fx, "multi.zip"));
            Check("x log second run", r.Exit == 0);
            var logPath = Path.Combine(appDir5, "ArcFlow.log");
            Check("x log exists", File.Exists(logPath));
            var logText = File.ReadAllText(logPath, Encoding.UTF8);
            var div = "\n===== ArcFlow log =====\n";
            var blocks = logText.Split(new[] { div }, StringSplitOptions.RemoveEmptyEntries);
            Check("x log trim by logMax", blocks.Length == 2 && logText.EndsWith(div, StringComparison.Ordinal), "count=" + blocks.Length);
            var logEntry = TaskLog.Parse(blocks[1]);
            Check("x log newest entry parsed", logEntry != null && logEntry.File.EndsWith("multi.zip") && logEntry.Result == "成功" && logEntry.Action == "x" && logEntry.Id.Length == 36 && logEntry.Timing && logEntry.TotalMs >= 0 && logEntry.Sources.Count == 1 && logEntry.Sources[0].EndsWith("multi.zip") && logEntry.Outputs.Count == 2 && logEntry.Steps.Count > 0 && logEntry.Options.Contains("--output=" + out25) && logEntry.Options.Contains("--notify=off") && !logEntry.Options.Any(o => o.StartsWith("--result=")), "file=" + (logEntry == null ? "null" : logEntry.File) + " opts=" + (logEntry == null ? "" : string.Join("|", logEntry.Options.ToArray())));
            var logEntryOld = TaskLog.Parse(blocks[0]);
            Check("x log older entry parsed", logEntryOld != null && logEntryOld.File.EndsWith("sample.zip") && logEntryOld.Result == "成功" && logEntryOld.Outputs.Count == 1);

            // CLI validation errors.
            // Multiple inputs in one CLI task list.
            var out32 = Path.Combine(tmpDir, "out32");
            Directory.CreateDirectory(out32);
            r = RunProcess(exe, appDir, "x", "--output=" + out32, "--notify=off", "--open-folder=off", "--result=" + Path.Combine(tmpDir, "r32.json"), Path.Combine(fx, "sample.zip"), Path.Combine(fx, "multi.zip"));
            Check("x multiple inputs tasks", r.Exit == 0 && r.Out.Contains("\"sources\":[\"" + Path.Combine(fx, "sample.zip").Replace("\\", "\\\\") + "\"]") && r.Out.Contains("\"sources\":[\"" + Path.Combine(fx, "multi.zip").Replace("\\", "\\\\") + "\"]") && File.Exists(Path.Combine(out32, "a.txt")), "exit=" + r.Exit + " out=" + r.Out);
            var out33 = Path.Combine(tmpDir, "out33");
            Directory.CreateDirectory(out33);
            r = RunProcess(exe, appDir, "x", "--output=" + out33, "--folder-name=Custom", "--notify=off", "--open-folder=off", Path.Combine(fx, "sample.zip"));
            Check("x folder-name layout", r.Exit == 0 && File.Exists(Path.Combine(out33, "Custom", "a.txt")), "exit=" + r.Exit + " files=" + string.Join(",", Directory.GetFileSystemEntries(out33, "*", SearchOption.AllDirectories)));
            var out34 = Path.Combine(tmpDir, "out34");
            Directory.CreateDirectory(out34);
            r = RunProcess(exe, appDir, "x", "--output=" + out34, "--layout=direct", "--notify=off", "--open-folder=off", Path.Combine(fx, "multi.zip"));
            var directFiles = Directory.GetFiles(out34, "*", SearchOption.AllDirectories).Select(f => f.Substring(out34.Length).TrimStart('\\')).OrderBy(x => x).ToArray();
            Check("x layout direct", r.Exit == 0 && directFiles.SequenceEqual(new[] { "a.txt", "b.txt" }), "exit=" + r.Exit + " files=" + string.Join(",", directFiles));

            var hereDir = Path.Combine(tmpDir, "here");
            Directory.CreateDirectory(hereDir);
            var hereZip = Path.Combine(hereDir, "sample.zip");
            File.Copy(Path.Combine(fx, "sample.zip"), hereZip);
            r = RunProcess(exe, appDir, "xhere", "--notify=off", "--open-folder=off", hereZip);
            Check("xhere direct to source", r.Exit == 0 && File.Exists(Path.Combine(hereDir, "a.txt")) && r.Out.Contains("\"status\":\"ok\""), "exit=" + r.Exit + " out=" + r.Out + " files=" + string.Join(",", Directory.GetFiles(hereDir).Select(Path.GetFileName)));

            r = RunProcess(exe, appDir, "x", "--output=" + Path.Combine(tmpDir, "no-such-out"), "--result=" + Path.Combine(tmpDir, "rx.json"), Path.Combine(fx, "sample.zip"));
            Check("x missing output dir", r.Exit == 2 && r.Err.Contains("ArcFlow: 输出文件夹不存在："));
            r = RunProcess(exe, appDir, "x", "--layout=bad", "--output=" + out1, Path.Combine(fx, "sample.zip"));
            Check("x invalid layout choice", r.Exit == 2 && r.Err.Contains("ArcFlow: --layout 可选值：smart|archive-name|archive-file-name|direct"), "exit=" + r.Exit + " err=" + r.Err);
            r = RunProcess(exe, appDir, "x", "--output=" + out1, Path.Combine(tmpDir, "missing.zip"));
            Check("x missing input", r.Exit == 2 && r.Err.Contains("ArcFlow: 输入路径不存在："));
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private sealed class CliResult
        {
            public int Exit;
            public string Out = "";
            public string Err = "";
        }

        private static CliResult RunProcess(string exe, string workingDir, params string[] args)
        {
            var root = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\') + "\\";
            var app = Path.GetDirectoryName(Path.GetFullPath(exe));
            if (!app.StartsWith(root, StringComparison.OrdinalIgnoreCase) && app != cliSandbox)
                throw new InvalidOperationException("CLI must run from the test sandbox");
            var ini = Path.Combine(app, "ArcFlow.ini");
            if (!File.Exists(ini))
                File.WriteAllText(ini, TestSettings + app + "\r\n", new UTF8Encoding(false));
            var doc = IniDocument.Load(ini);
            var changed = false;
            foreach (var key in new[] { "delIntermediate", "delSource", "delWhenHasPass", "delAfterCopy", "compressDeleteSource",
                "winrarFallback", "bsdtarFallback", "openFolderAfter", "resultNotify", "autoUpdate" })
            {
                if (!doc.Has("set", key)) { doc.Set("set", key, "0"); changed = true; }
                if (doc.Get("set", key) != "0") throw new InvalidOperationException("Unsafe CLI fixture setting: " + key);
            }
            if (changed) doc.Save();
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = string.Join(" ", Array.ConvertAll(args, a => PathUtil.QuoteArg(a))),
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            using (var p = Process.Start(psi))
            {
                var stdout = p.StandardOutput.ReadToEndAsync();
                var stderr = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(90000))
                {
                    p.Kill(); // Only the child started above.
                    throw new TimeoutException("CLI timed out");
                }
                if (!System.Threading.Tasks.Task.WaitAll(new System.Threading.Tasks.Task[] { stdout, stderr }, 10000))
                    throw new TimeoutException("CLI output pipes did not close");
                return new CliResult { Exit = p.ExitCode, Out = stdout.Result, Err = stderr.Result };
            }
        }

        private static CliResult RunCli(params string[] args)
        {
            var exe = Path.Combine(cliSandbox, "ArcFlow.exe");
            return RunProcess(exe, cliSandbox, args);
        }

        private static void TestCliDetect()
        {
            var fx = Path.Combine(FixtureDir, "fixtures");
            var zip = Path.Combine(fx, "sample.zip");
            var polyZip = Path.Combine(fx, "polyglot.zip.mp4");
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var resultPath = Path.Combine(tmpDir, "detect-result.json");
            var r = RunCli("detect", "--result=" + resultPath, zip, polyZip);
            Check("cli detect exit ok", r.Exit == 0 && r.Err == "", "exit=" + r.Exit + " err=" + r.Err);
            Check("cli detect stdout json", r.Out.StartsWith("{\"version\":1,\"command\":\"detect\",\"status\":\"ok\",\"items\":[") && r.Out.EndsWith("]}\n", StringComparison.Ordinal));
            Check("cli detect result file", File.Exists(resultPath) && File.ReadAllText(resultPath, Encoding.UTF8).TrimEnd('\n') == r.Out.TrimEnd('\n'));
            var json = File.ReadAllText(resultPath, Encoding.UTF8);
            Check("cli detect result content", json.Contains("\"name\":\"sample.zip\"") && json.Contains("\"name\":\"polyglot.zip.mp4\"") && json.Contains("\"offset\":4096") && json.Contains("\"status\":\"ok\"") && json.Contains("\"errors\":[]"));

            r = RunCli("detect", "--result=" + resultPath, zip);
            Check("cli detect existing result rejected", r.Exit == 2 && r.Err.Contains("--result 需要尚不存在的 .json 绝对路径，且父目录须已存在。") && r.Out == "", "exit=" + r.Exit + " err=" + r.Err);

            r = RunCli("detect", Path.Combine(tmpDir, "missing.zip"));
            Check("cli detect missing input", r.Exit == 2 && r.Err.Contains("ArcFlow: 输入路径不存在：") && r.Out == "", "exit=" + r.Exit + " err=" + r.Err);

            r = RunCli("detect", "--bad=x", zip);
            Check("cli detect invalid option", r.Exit == 2 && r.Err.Contains("ArcFlow: 无效的命令参数：--bad=x"), "exit=" + r.Exit + " err=" + r.Err);

            r = RunCli("detect");
            Check("cli detect no input", r.Exit == 2 && r.Err.Contains("ArcFlow: 缺少输入路径或输入路径不存在。"), "exit=" + r.Exit + " err=" + r.Err);

            // Partial split group => exit 1 + status partial.
            var splitDir = Path.Combine(tmpDir, "split");
            Directory.CreateDirectory(splitDir);
            File.Copy(Path.Combine(fx, "split", "part.part1.rar"), Path.Combine(splitDir, "part.part1.rar"));
            File.Copy(Path.Combine(fx, "split", "part.part2.rar"), Path.Combine(splitDir, "part.part2.rar"));
            File.Copy(Path.Combine(fx, "split", "part.part4.rar"), Path.Combine(splitDir, "part.part4.rar"));
            var partialResult = Path.Combine(tmpDir, "detect-partial.json");
            r = RunCli("detect", "--result=" + partialResult, Path.Combine(splitDir, "part.part1.rar"));
            Check("cli detect partial exit", r.Exit == 1 && r.Out.Contains("\"status\":\"partial\"") && r.Out.Contains("\"complete\":false") && r.Out.Contains("\"missing\":[\"part.part3.rar\"]"), "exit=" + r.Exit + " out=" + r.Out);

            // Advanced detect options: verify / encoding / precheck / deep.
            var z7 = selectedEngine;
            {
                var appDir = Path.Combine(tmpDir, "appdetect");
                Directory.CreateDirectory(appDir);
                File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.exe"), Path.Combine(appDir, "ArcFlow.exe"));
                File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.Core.dll"), Path.Combine(appDir, "ArcFlow.Core.dll"));
                File.WriteAllText(Path.Combine(appDir, "ArcFlow.ini"), TestSettings + Path.GetDirectoryName(z7) + "\r\n", new UTF8Encoding(false));
                var exe = Path.Combine(appDir, "ArcFlow.exe");
                var preDir = Path.Combine(tmpDir, "pd");
                Directory.CreateDirectory(preDir);
                r = RunProcess(exe, appDir, "detect", "--verify=on", "--encoding=on", "--precheck=on", "--precheck-dir=" + preDir, Path.Combine(fx, "sample.zip"), Path.Combine(fx, "nested.zip"));
                Check("detect advanced exit", r.Exit == 0 && r.Err == "", "exit=" + r.Exit + " err=" + r.Err);
                Check("detect advanced verify", r.Out.Contains("\"verify\":{\"checked\":true,\"ok\":true,\"reason\":\"\",\"warning\":\"\",\"encrypted\":false,\"corrupt\":false,\"invalid\":false,\"incomplete\":false,\"missing\":[],\"volumes\":1,\"size\":158,\"code\":0}"));
                Check("detect advanced encoding", r.Out.Contains("\"encoding\":{\"checked\":true,\"readable\":true,\"locked\":false,\"encrypted\":false,\"incomplete\":false,\"garbled\":false,\"codePage\":\"\",\"detectedCodePage\":\"\",\"recommendedCodePage\":\"\",\"entries\":1,\"reason\":\"未发现疑似乱码文件名\"}"));
                Check("detect advanced precheck", r.Out.Contains("\"precheck\":{\"checked\":true,\"enough\":true,\"needBytes\":14,\"conflicts\":0,\"targetDir\":\"" + preDir.Replace("\\", "\\\\") + "\"") && r.Out.Contains("\"needBytes\":164,\"conflicts\":0,\"targetDir\":\"" + preDir.Replace("\\", "\\\\") + "\""));
                Check("detect advanced order", r.Out.IndexOf("\"verify\":", StringComparison.Ordinal) < r.Out.IndexOf("\"encoding\":", StringComparison.Ordinal) && r.Out.IndexOf("\"encoding\":", StringComparison.Ordinal) < r.Out.IndexOf("\"precheck\":", StringComparison.Ordinal));

                r = RunProcess(exe, appDir, "detect", "--deep=on", Path.Combine(fx, "nested.zip"), Path.Combine(fx, "sample.zip"));
                Check("detect deep nested", r.Exit == 0 && r.Out.Contains("\"nested\":{\"checked\":true,\"readable\":true,\"count\":1,\"truncated\":false,\"entries\":[{\"path\":\"inner.zip\",\"name\":\"inner.zip\",\"extension\":\"zip\",\"size\":164,\"encrypted\":false,\"formatHint\":\"ZIP\"}],\"reason\":\"发现 1 个名称像压缩包的嵌套条目（仅按扩展名识别，未解包）\"}") && r.Out.Contains("\"nested\":{\"checked\":true,\"readable\":true,\"count\":0,\"truncated\":false,\"entries\":[],\"reason\":\"未发现名称像压缩包的嵌套条目\"}"), "exit=" + r.Exit + " out=" + r.Out);

                r = RunProcess(exe, appDir, "detect", "--verify=on", "--encoding=on", "--password=ArcFlowPass!", Path.Combine(fx, "secret-aes.zip"));
                Check("detect advanced encrypted", r.Exit == 0 && r.Out.Contains("\"verify\":{\"checked\":true,\"ok\":true") && r.Out.Contains("\"encoding\":{\"checked\":true,\"readable\":true,\"locked\":false,\"encrypted\":true,\"incomplete\":false,\"garbled\":false,\"codePage\":\"\",\"detectedCodePage\":\"\",\"recommendedCodePage\":\"\",\"entries\":1"), "exit=" + r.Exit + " out=" + r.Out);
            }
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestCliCompress()
        {
            var z7 = selectedEngine;
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var appDir = Path.Combine(tmpDir, "appcompress");
            Directory.CreateDirectory(appDir);
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.exe"), Path.Combine(appDir, "ArcFlow.exe"));
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.Core.dll"), Path.Combine(appDir, "ArcFlow.Core.dll"));
            File.WriteAllText(Path.Combine(appDir, "ArcFlow.ini"), TestSettings + Path.GetDirectoryName(z7) + "\r\n", new UTF8Encoding(false));
            var exe = Path.Combine(appDir, "ArcFlow.exe");
            var srcDir = Path.Combine(tmpDir, "src");
            Directory.CreateDirectory(Path.Combine(srcDir, "dir"));
            File.WriteAllText(Path.Combine(srcDir, "a.txt"), "aaa");
            File.WriteAllText(Path.Combine(srcDir, "b.txt"), "bbb");
            File.WriteAllText(Path.Combine(srcDir, "dir", "c.txt"), "ccc");
            var outDir = Path.Combine(tmpDir, "out");
            Directory.CreateDirectory(outDir);

            var res1 = Path.Combine(tmpDir, "a1.json");
            var r = RunProcess(exe, srcDir, "a", "--format=zip", "--output=" + outDir, "--result=" + res1, Path.Combine(srcDir, "a.txt"));
            var zipPath = Path.Combine(outDir, "a.zip");
            Check("a single file", r.Exit == 0 && r.Err == "" && File.Exists(zipPath) && r.Out.Contains("\"status\":\"ok\"") && r.Out.Contains("\"outputs\":[\"" + zipPath.Replace("\\", "\\\\") + "\"]") && r.Out.Contains("\"localOutputs\":[\"" + zipPath.Replace("\\", "\\\\") + "\"]") && r.Out.Contains("\"copies\":[],\"errors\":[],\"skips\":[]"), "exit=" + r.Exit + " out=" + r.Out + " err=" + r.Err);
            var verify1 = Path.Combine(tmpDir, "verify1");
            Directory.CreateDirectory(verify1);
            r = RunProcess(exe, appDir, "x", "--output=" + verify1, "--notify=off", "--open-folder=off", zipPath);
            Check("a single archive entries", r.Exit == 0 && File.Exists(Path.Combine(verify1, "a.txt")) && File.ReadAllText(Path.Combine(verify1, "a.txt")) == "aaa");

            var res2 = Path.Combine(tmpDir, "a2.json");
            r = RunProcess(exe, srcDir, "a", "--format=zip", "--name=custom", "--output=" + outDir, "--result=" + res2, Path.Combine(srcDir, "dir"));
            var customPath = Path.Combine(outDir, "custom.zip");
            Check("a folder with custom name", r.Exit == 0 && File.Exists(customPath) && r.Out.Contains("custom.zip"), "exit=" + r.Exit + " out=" + r.Out);
            var verify2 = Path.Combine(tmpDir, "verify2");
            Directory.CreateDirectory(verify2);
            r = RunProcess(exe, appDir, "x", "--output=" + verify2, "--notify=off", "--open-folder=off", customPath);
            Check("a folder archive flattened contents", r.Exit == 0 && File.Exists(Path.Combine(verify2, "c.txt")) && !Directory.Exists(Path.Combine(verify2, "dir")), "files=" + string.Join(",", Directory.GetFileSystemEntries(verify2, "*", SearchOption.AllDirectories)));

            var res3 = Path.Combine(tmpDir, "a3.json");
            r = RunProcess(exe, srcDir, "a", "--format=7z", "--output=" + outDir, "--result=" + res3, Path.Combine(srcDir, "a.txt"), Path.Combine(srcDir, "b.txt"));
            var mixedPath = Path.Combine(outDir, "src.7z");
            Check("a mixed files uses cwd name", r.Exit == 0 && File.Exists(mixedPath) && r.Out.Contains("src.7z"), "exit=" + r.Exit + " out=" + r.Out + " files=" + string.Join(",", Directory.GetFileSystemEntries(outDir)));
            var verify3 = Path.Combine(tmpDir, "verify3");
            Directory.CreateDirectory(verify3);
            r = RunProcess(exe, appDir, "x", "--output=" + verify3, "--notify=off", "--open-folder=off", mixedPath);
            Check("a mixed archive entries", r.Exit == 0 && File.Exists(Path.Combine(verify3, "a.txt")) && File.Exists(Path.Combine(verify3, "b.txt")));

            var res4 = Path.Combine(tmpDir, "a4.json");
            r = RunProcess(exe, srcDir, "a", "--format=zip", "--name=secret", "--password=ArcFlowPass!", "--output=" + outDir, "--result=" + res4, Path.Combine(srcDir, "a.txt"));
            var secretPath = Path.Combine(outDir, "secret.zip");
            Check("a encrypted zip created", r.Exit == 0 && File.Exists(secretPath), "exit=" + r.Exit + " out=" + r.Out);
            var verify4 = Path.Combine(tmpDir, "verify4");
            Directory.CreateDirectory(verify4);
            r = RunProcess(exe, appDir, "x", "--output=" + verify4, "--notify=off", "--open-folder=off", "--password=ArcFlowPass!", secretPath);
            Check("a encrypted zip roundtrip", r.Exit == 0 && File.Exists(Path.Combine(verify4, "a.txt")) && File.ReadAllText(Path.Combine(verify4, "a.txt")) == "aaa", "exit=" + r.Exit + " out=" + r.Out + " err=" + r.Err);

            var logPath = Path.Combine(appDir, "ArcFlow.log");
            var logBlocks = File.ReadAllText(logPath, Encoding.UTF8).Split(new[] { "\n===== ArcFlow log =====\n" }, StringSplitOptions.RemoveEmptyEntries);
            var aEntries = logBlocks.Select(TaskLog.Parse).Where(e => e != null && e.Action == "a").ToList();
            Check("a task log action", aEntries.Count >= 4 && aEntries[0].File.EndsWith("a.txt") && aEntries[0].Options.Contains("--format=zip") && aEntries[aEntries.Count - 1].Options.Contains("--name=secret") && !aEntries[aEntries.Count - 1].Options.Any(o => o.StartsWith("--password=")), "count=" + aEntries.Count);

            File.WriteAllText(Path.Combine(srcDir, "c.log"), "log");
            File.WriteAllText(Path.Combine(srcDir, "skipme.txt"), "skip");
            var res5 = Path.Combine(tmpDir, "a5.json");
            r = RunProcess(exe, srcDir, "a", "--format=zip", "--name=excl", "--exclude-ext=log", "--exclude-name=skipme", "--output=" + outDir, "--result=" + res5, Path.Combine(srcDir, "a.txt"), Path.Combine(srcDir, "b.txt"), Path.Combine(srcDir, "c.log"), Path.Combine(srcDir, "skipme.txt"));
            var exclPath = Path.Combine(outDir, "excl.zip");
            Check("a exclude options accepted", r.Exit == 0 && File.Exists(exclPath), "exit=" + r.Exit + " out=" + r.Out);
            var verify5 = Path.Combine(tmpDir, "verify5");
            Directory.CreateDirectory(verify5);
            r = RunProcess(exe, appDir, "x", "--output=" + verify5, "--notify=off", "--open-folder=off", exclPath);
            var verify5Files = Directory.GetFiles(verify5, "*", SearchOption.AllDirectories).Select(Path.GetFileName).OrderBy(x => x).ToArray();
            Check("a exclude options entries", r.Exit == 0 && verify5Files.SequenceEqual(new[] { "a.txt", "b.txt" }), "exit=" + r.Exit + " files=" + string.Join(",", verify5Files));

            var delSrc = Path.Combine(tmpDir, "delete-me.txt");
            File.WriteAllText(delSrc, "delete");
            r = RunProcess(exe, srcDir, "a", "--format=zip", "--name=del", "--delete-source=off", "--output=" + outDir, delSrc);
            Check("a delete-source off retains source", r.Exit == 0 && File.Exists(Path.Combine(outDir, "del.zip")) && File.Exists(delSrc), "exit=" + r.Exit + " out=" + r.Out);

            var encSrc = Path.Combine(tmpDir, "enc-src.txt");
            File.WriteAllText(encSrc, "encrypted-body");
            var res6 = Path.Combine(tmpDir, "a6.json");
            r = RunProcess(exe, srcDir, "a", "--format=7z", "--name=enc7", "--password=ArcFlowPass!", "--encrypt-header=on", "--output=" + outDir, "--result=" + res6, encSrc);
            var encPath = Path.Combine(outDir, "enc7.7z");
            Check("a encrypted 7z header created", r.Exit == 0 && File.Exists(encPath), "exit=" + r.Exit + " out=" + r.Out);
            Directory.CreateDirectory(Path.Combine(tmpDir, "verify6bad"));
            var compressIni = Path.Combine(appDir, "ArcFlow.ini");
            var compressDoc = IniDocument.Load(compressIni);
            compressDoc.Delete("temp", "lastPass");
            compressDoc.Save();
            r = RunProcess(exe, appDir, "x", "--output=" + Path.Combine(tmpDir, "verify6bad"), "--notify=off", "--open-folder=off", encPath);
            Check("a encrypted 7z needs password", r.Exit == 1, "exit=" + r.Exit + " out=" + r.Out);
            var verify6 = Path.Combine(tmpDir, "verify6");
            Directory.CreateDirectory(verify6);
            r = RunProcess(exe, appDir, "x", "--output=" + verify6, "--notify=off", "--open-folder=off", "--password=ArcFlowPass!", encPath);
            Check("a encrypted 7z roundtrip", r.Exit == 0 && File.Exists(Path.Combine(verify6, "enc-src.txt")) && File.ReadAllText(Path.Combine(verify6, "enc-src.txt")) == "encrypted-body", "exit=" + r.Exit + " out=" + r.Out);

            var bigSrc = Path.Combine(tmpDir, "big.bin");
            var bigBytes = new byte[4096];
            new Random(12345).NextBytes(bigBytes);
            File.WriteAllBytes(bigSrc, bigBytes);
            r = RunProcess(exe, srcDir, "a", "--format=7z", "--name=vol", "--volume=1k", "--output=" + outDir, bigSrc);
            var volumeFiles = Directory.GetFiles(outDir, "vol.7z.*").Select(Path.GetFileName).OrderBy(x => x).ToArray();
            Check("a volume split", r.Exit == 0 && File.Exists(Path.Combine(outDir, "vol.7z.001")) && volumeFiles.Length >= 2 && r.Out.Contains("vol.7z.001"), "exit=" + r.Exit + " files=" + string.Join(",", volumeFiles) + " out=" + r.Out);

            r = RunProcess(exe, srcDir, "a", "--format=rar", "--output=" + outDir, Path.Combine(srcDir, "a.txt"));
            Check("a invalid format", r.Exit == 2 && r.Err.Contains("ArcFlow: --format 可选值：zip|7z|tar"));
            r = RunProcess(exe, srcDir, "a", "--level=10", "--output=" + outDir, Path.Combine(srcDir, "a.txt"));
            Check("a invalid level", r.Exit == 2 && r.Err.Contains("ArcFlow: --level 需要 0 到 9 的整数。"));
            r = RunProcess(exe, srcDir, "a", "--threads=65", "--output=" + outDir, Path.Combine(srcDir, "a.txt"));
            Check("a invalid threads", r.Exit == 2 && r.Err.Contains("ArcFlow: --threads 需要 0 到 64 的整数。"));
            r = RunProcess(exe, srcDir, "a", "--volume=bad", "--output=" + outDir, Path.Combine(srcDir, "a.txt"));
            Check("a invalid volume", r.Exit == 2 && r.Err.Contains("ArcFlow: --volume 需要类似 100m、1g 的大小"));
            r = RunProcess(exe, srcDir, "a", "--output=" + Path.Combine(tmpDir, "no-out"), Path.Combine(srcDir, "a.txt"));
            Check("a missing output dir", r.Exit == 2 && r.Err.Contains("ArcFlow: 输出文件夹不存在："));
            r = RunProcess(exe, srcDir, "a", "--output=" + outDir, Path.Combine(tmpDir, "missing.txt"));
            Check("a missing input", r.Exit == 2 && r.Err.Contains("ArcFlow: 输入路径不存在："));

            // o 的 openAdd 快速打包只采用格式与 -mx，不套用常规压缩的密码/排除/删除源/分卷设置。
            var openRoot = Path.Combine(tmpDir, "open-leak");
            var openSrc = Path.Combine(openRoot, "pack");
            Directory.CreateDirectory(Path.Combine(openSrc, "sub"));
            File.WriteAllText(Path.Combine(openSrc, "keep.md"), "keep");
            File.WriteAllText(Path.Combine(openSrc, "skip.txt"), "skip");
            File.WriteAllText(Path.Combine(openSrc, "sub", "x.txt"), "x");
            var leakConfigText = "[set]\r\nzipDir=" + Path.GetDirectoryName(z7) + "\r\nresultNotify=0\r\nopenFolderAfter=0\r\n"
                + "compressFormat=7z\r\ncompressLevel=9\r\ncompressPassword=LeakPass!\r\ncompressDeleteSource=1\r\n"
                + "compressVolume=1m\r\n[compressExclude]\r\n1=*.txt\r\n"
                + "[7z]\r\nopenAdd=.zip\" -tzip -mx=0 -aou -ad\r\n";
            var leakConfig = new ConfigSnapshot(Path.Combine(openRoot, "ArcFlow.ini"), openRoot, leakConfigText);
            var leakReq = ArcFlow.Cli.CliArguments.Parse(new[] { "o", openSrc }).Compression(leakConfig);
            leakReq.SevenZipExe = z7;
            var leakResult = CompressionService.Compress(leakReq);
            var leakZip = Path.Combine(openRoot, "pack.zip");
            var leakCheck = RunTool(z7, "t \"" + leakZip + "\"", openRoot);
            var leakList = RunTool(z7, "l \"" + leakZip + "\"", openRoot);
            Check("o openAdd ignores regular compression settings",
                leakResult.Status == "ok" && leakResult.Outputs.Count == 1 && File.Exists(leakZip)
                && !File.Exists(leakZip + ".001") && File.Exists(Path.Combine(openSrc, "keep.md"))
                && File.Exists(Path.Combine(openSrc, "skip.txt")) && File.Exists(Path.Combine(openSrc, "sub", "x.txt"))
                && leakCheck.ExitCode == 0 && leakList.Output.Contains("skip.txt") && leakList.Output.Contains("x.txt"),
                "status=" + leakResult.Status + " out=" + string.Join("|", leakResult.Outputs.ToArray())
                + " test=" + leakCheck.ExitCode + " files=" + string.Join(",", Directory.GetFileSystemEntries(openSrc, "*", SearchOption.AllDirectories)));

            // o 多选目录沿用旧版行为：合并为一个以父文件夹命名的压缩包，而不是逐目录各建一个包。
            var multiParent = Path.Combine(tmpDir, "openmulti");
            var multiA = Path.Combine(multiParent, "dirA");
            var multiB = Path.Combine(multiParent, "dirB");
            Directory.CreateDirectory(multiA);
            Directory.CreateDirectory(multiB);
            File.WriteAllText(Path.Combine(multiA, "a.txt"), "a");
            File.WriteAllText(Path.Combine(multiB, "b.txt"), "b");
            var multiConfig = new ConfigSnapshot(Path.Combine(multiParent, "ArcFlow.ini"), multiParent,
                "[set]\r\nzipDir=" + Path.GetDirectoryName(z7) + "\r\nresultNotify=0\r\nopenFolderAfter=0\r\n"
                + "[7z]\r\nopenAdd=.zip\" -tzip -mx=0 -aou -ad\r\n");
            var multiReq = ArcFlow.Cli.CliArguments.Parse(new[] { "o", multiA, multiB }).Compression(multiConfig);
            multiReq.SevenZipExe = z7;
            var multiResult = CompressionService.Compress(multiReq);
            var multiZip = Path.Combine(multiParent, "openmulti.zip");
            var multiList = RunTool(z7, "l \"" + multiZip + "\"", multiParent);
            Check("o multi folders creates one combined archive",
                multiResult.Status == "ok" && multiResult.Outputs.Count == 1 && File.Exists(multiZip)
                && !File.Exists(Path.Combine(multiParent, "dirA.zip")) && !File.Exists(Path.Combine(multiParent, "dirB.zip"))
                && multiList.Output.Contains("dirA") && multiList.Output.Contains("dirB"),
                "status=" + multiResult.Status + " out=" + string.Join("|", multiResult.Outputs.ToArray()));

            // 受保护密码库：交互模式压缩时按需解锁并把任务密码封存到任务记录。
            var vaultSalt = new byte[16];
            for (var i = 0; i < vaultSalt.Length; i++) vaultSalt[i] = (byte)(i * 7 + 3);
            var vaultCred = PasswordVault.Derive("VaultPass123", vaultSalt);
            var vaultSealed = PasswordVault.Seal("[password]\r\n1=ArcFlowPass!\r\n[temp]\r\nlastPass=\r\n", vaultCred, "ask");
            var vaultConfigText = "[set]\r\nzipDir=" + Path.GetDirectoryName(z7) + "\r\nresultNotify=0\r\nopenFolderAfter=0\r\n"
                + vaultSealed + "\r\n";
            var vaultConfig = new ConfigSnapshot(Path.Combine(tmpDir, "vault-compress.ini"), tmpDir, vaultConfigText);
            PasswordVaultRemember.Clear();
            var vaultSrc = Path.Combine(tmpDir, "vault-src.txt");
            File.WriteAllText(vaultSrc, "vault-body");
            var vaultOut = Path.Combine(tmpDir, "vault-out");
            Directory.CreateDirectory(vaultOut);
            var vaultAsks = 0;
            var vaultRequest = new CompressionRequest
            {
                Config = vaultConfig, Format = "zip", Password = "TaskSecret!", OutputDir = vaultOut,
                Sources = new List<string> { vaultSrc }, SevenZipExe = z7,
                VaultUnlock = request => { vaultAsks++; return PasswordVault.Unlock(request.Vault, "VaultPass123"); },
                LogOptions = new List<string>()
            };
            var vaultResult = CompressionService.Compress(vaultRequest);
            var vaultEntry = TaskLogWriter.BuildExtractionEntry(vaultResult, vaultSrc, "a", vaultConfig);
            Check("a protected vault prompts and seals task password",
                vaultResult.Status == "ok" && vaultAsks == 1 && vaultEntry.PasswordUsed && vaultEntry.PasswordMode == "ask"
                && vaultEntry.Passwords.Count == 1 && TaskLogWriter.RevealPassword(vaultEntry, "VaultPass123") == "TaskSecret!",
                "status=" + vaultResult.Status + " asks=" + vaultAsks + " mode=" + vaultEntry.PasswordMode + " count=" + vaultEntry.Passwords.Count);
            PasswordVaultRemember.Clear();
            var silentOut = Path.Combine(tmpDir, "vault-silent-out");
            Directory.CreateDirectory(silentOut);
            var silentResult = CompressionService.Compress(new CompressionRequest
            {
                Config = vaultConfig, Format = "zip", Password = "TaskSecret!", OutputDir = silentOut,
                Sources = new List<string> { vaultSrc }, SevenZipExe = z7, LogOptions = new List<string>()
            });
            var silentEntry = TaskLogWriter.BuildExtractionEntry(silentResult, vaultSrc, "a", vaultConfig);
            Check("a silent protected vault reuses only remembered credential",
                silentResult.Status == "ok" && silentEntry.PasswordUsed
                && silentEntry.PasswordMode == "" && silentEntry.Passwords.Count == 0,
                "status=" + silentResult.Status + " mode=" + silentEntry.PasswordMode + " count=" + silentEntry.Passwords.Count);

            // a 多目录中单个失败继续其余并汇总。
            var partialGood = Path.Combine(tmpDir, "partial-good");
            var partialBad = Path.Combine(tmpDir, "partial-bad");
            Directory.CreateDirectory(partialGood);
            Directory.CreateDirectory(partialBad);
            File.WriteAllText(Path.Combine(partialGood, "ok.txt"), "ok");
            File.WriteAllText(Path.Combine(partialBad, "locked.bin"), "locked");
            var partialOut = Path.Combine(tmpDir, "partial-out");
            Directory.CreateDirectory(partialOut);
            var partialResultPath = Path.Combine(tmpDir, "partial.json");
            CliResult partialRun;
            using (var hold = new FileStream(Path.Combine(partialBad, "locked.bin"), FileMode.Open, FileAccess.Read, FileShare.None))
                partialRun = RunProcess(exe, tmpDir, "a", "--format=zip", "--output=" + partialOut,
                    "--result=" + partialResultPath, partialGood, partialBad);
            Check("a multi folder failure continues and aggregates",
                partialRun.Exit == 1 && partialRun.Out.Contains("\"status\":\"partial\"")
                && File.Exists(Path.Combine(partialOut, "partial-good.zip"))
                && File.Exists(Path.Combine(partialOut, "partial-bad.zip"))
                && partialRun.Out.Contains("\"errors\":[{\"path\":"),
                "exit=" + partialRun.Exit + " out=" + partialRun.Out + " files=" + string.Join(",", Directory.GetFileSystemEntries(partialOut)));
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestCliList()
        {
            var z7 = selectedEngine;
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var appDir = Path.Combine(tmpDir, "applist");
            Directory.CreateDirectory(appDir);
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.exe"), Path.Combine(appDir, "ArcFlow.exe"));
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.Core.dll"), Path.Combine(appDir, "ArcFlow.Core.dll"));
            File.WriteAllText(Path.Combine(appDir, "ArcFlow.ini"), TestSettings + Path.GetDirectoryName(z7) + "\r\n", new UTF8Encoding(false));
            var exe = Path.Combine(appDir, "ArcFlow.exe");
            var fx = Path.Combine(FixtureDir, "fixtures");
            var sample = Path.Combine(fx, "sample.zip");
            var sampleEsc = sample.Replace("\\", "\\\\");
            var r = RunProcess(exe, appDir, "list", sample);
            var expected = "{\"version\":1,\"command\":\"list\",\"status\":\"ok\",\"tasks\":[{\"status\":\"ok\",\"sources\":[\"" + sampleEsc + "\"],\"outputs\":[],\"localOutputs\":[],\"copies\":[],\"errors\":[],\"skips\":[],\"listing\":{\"archive\":\"" + sampleEsc + "\",\"readable\":true,\"encrypted\":false,\"locked\":false,\"incomplete\":false,\"files\":1,\"folders\":0,\"bytes\":14,\"totalEntries\":1,\"returnedEntries\":1,\"truncated\":false,\"entries\":[{\"path\":\"a.txt\",\"folder\":false,\"size\":14,\"time\":\"2026-12-28 01:03:11\",\"encrypted\":false}]}}]}\n";
            Check("cli list sample exact", r.Exit == 0 && r.Out == expected && r.Err == "", "exit=" + r.Exit + " out=" + r.Out + " err=" + r.Err);
            r = RunProcess(exe, appDir, "list", Path.Combine(fx, "secret-aes.zip"));
            Check("cli list encrypted", r.Exit == 0 && r.Out.Contains("\"encrypted\":true,\"locked\":false") && r.Out.Contains("\"path\":\"secret.txt\"") && r.Out.Contains("\"encrypted\":true}]"), "out=" + r.Out);
            r = RunProcess(exe, appDir, "list", Path.Combine(fx, "nested.zip"));
            Check("cli list nested", r.Exit == 0 && r.Out.Contains("\"bytes\":164") && r.Out.Contains("\"path\":\"inner.zip\""));
            r = RunProcess(exe, appDir, "list", "--limit=1", Path.Combine(fx, "multi.zip"));
            Check("cli list limit truncates", r.Exit == 0 && r.Out.Contains("\"totalEntries\":2,\"returnedEntries\":1,\"truncated\":true") && r.Out.Contains("\"entries\":[{\"path\":\"a.txt\""), "out=" + r.Out);
            var missDir = Path.Combine(tmpDir, "miss-list");
            Directory.CreateDirectory(missDir);
            File.Copy(Path.Combine(fx, "split", "part.part1.rar"), Path.Combine(missDir, "part.part1.rar"));
            File.Copy(Path.Combine(fx, "split", "part.part2.rar"), Path.Combine(missDir, "part.part2.rar"));
            File.Copy(Path.Combine(fx, "split", "part.part4.rar"), Path.Combine(missDir, "part.part4.rar"));
            var missFirst = Path.Combine(missDir, "part.part1.rar");
            r = RunProcess(exe, appDir, "list", missFirst);
            Check("cli list missing split", r.Exit == 1 && r.Out.Contains("\"status\":\"failed\"") && r.Out.Contains("\"errors\":[{\"path\":\"" + missFirst.Replace("\\", "\\\\") + "\",\"message\":\"缺少分卷：part.part3.rar\"}]") && !r.Out.Contains("\"listing\""), "exit=" + r.Exit + " out=" + r.Out);
            r = RunProcess(exe, appDir, "list", "--limit=1000001", sample);
            Check("cli list invalid limit", r.Exit == 2 && r.Err.Contains("ArcFlow: --limit 需要 0 到 1000000 的整数（0 表示不限制）。"));
            r = RunProcess(exe, appDir, "list", "--bad=x", sample);
            Check("cli list invalid option", r.Exit == 2 && r.Err.Contains("ArcFlow: 无效的命令参数：--bad=x"));
            r = RunProcess(exe, appDir, "list", Path.Combine(tmpDir, "missing.zip"));
            Check("cli list missing input", r.Exit == 2 && r.Err.Contains("ArcFlow: 输入路径不存在："));
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestCliCopy()
        {
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var appDir = Path.Combine(tmpDir, "appcopy");
            Directory.CreateDirectory(appDir);
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.exe"), Path.Combine(appDir, "ArcFlow.exe"));
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.Core.dll"), Path.Combine(appDir, "ArcFlow.Core.dll"));
            var exe = Path.Combine(appDir, "ArcFlow.exe");
            var src = Path.Combine(tmpDir, "src");
            var dst = Path.Combine(tmpDir, "dst");
            Directory.CreateDirectory(Path.Combine(src, "dir"));
            Directory.CreateDirectory(dst);
            File.WriteAllText(Path.Combine(src, "a.txt"), "aaa");
            File.WriteAllText(Path.Combine(src, "dir", "d.txt"), "ddd");
            var srcA = Path.Combine(src, "a.txt");
            var dstA = Path.Combine(dst, "a.txt");
            var res = Path.Combine(tmpDir, "c1.json");
            var r = RunProcess(exe, tmpDir, "copy", "--to=" + dst, "--result=" + res, srcA);
            Check("cli copy file", r.Exit == 0 && File.Exists(dstA) && r.Out == "{\"version\":1,\"command\":\"copy\",\"status\":\"ok\",\"tasks\":[{\"status\":\"ok\",\"sources\":[\"" + srcA.Replace("\\", "\\\\") + "\"],\"outputs\":[\"" + dstA.Replace("\\", "\\\\") + "\"],\"localOutputs\":[],\"copies\":[{\"source\":\"" + srcA.Replace("\\", "\\\\") + "\",\"path\":\"" + dstA.Replace("\\", "\\\\") + "\"}],\"errors\":[],\"skips\":[]}]}\n" && File.ReadAllText(res, Encoding.UTF8) == r.Out, "exit=" + r.Exit + " out=" + r.Out + " err=" + r.Err);
            r = RunProcess(exe, tmpDir, "copy", "--to=" + dst, srcA);
            Check("cli copy file conflict", r.Exit == 0 && File.Exists(Path.Combine(dst, "a_1.txt")) && r.Out.Contains("a_1.txt"));
            r = RunProcess(exe, tmpDir, "copy", "--to=" + dst, Path.Combine(src, "dir"));
            Check("cli copy folder", r.Exit == 0 && File.Exists(Path.Combine(dst, "dir", "d.txt")) && r.Out.Contains("\"outputs\":[\"" + Path.Combine(dst, "dir").Replace("\\", "\\\\") + "\"]"));
            r = RunProcess(exe, tmpDir, "copy", "--to=" + dst, Path.Combine(src, "dir"));
            Check("cli copy folder conflict", r.Exit == 0 && File.Exists(Path.Combine(dst, "dir_1", "d.txt")));
            r = RunProcess(exe, tmpDir, "copy", srcA);
            Check("cli copy missing to", r.Exit == 2 && r.Err.Contains("ArcFlow: copy 需要 --to=目标文件夹。"));
            r = RunProcess(exe, tmpDir, "copy", "--to=relative", srcA);
            Check("cli copy invalid to", r.Exit == 2 && r.Err.Contains("ArcFlow: --to 需要绝对文件夹路径。"));
            r = RunProcess(exe, tmpDir, "copy", "--to=" + dst, Path.Combine(tmpDir, "missing.txt"));
            Check("cli copy missing input", r.Exit == 2 && r.Err.Contains("ArcFlow: 输入路径不存在："));
            r = RunProcess(exe, tmpDir, "copy", "--to=" + dst);
            Check("cli copy no input", r.Exit == 2 && r.Err.Contains("ArcFlow: 缺少输入路径或输入路径不存在。"));
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestCliInfo()
        {
            var r = RunCli("info");
            Check("cli info exit", r.Exit == 0 && r.Err == "", "exit=" + r.Exit + " err=" + r.Err);
            Check("cli info fields", r.Out.Contains("\"app\":\"ArcFlow\"") && r.Out.Contains("\"executable\":") && r.Out.Contains("\"iniPath\":") && r.Out.Contains("\"resultVersion\":1"), r.Out);
            Check("cli info commands", new[] { "x", "a", "copy", "t", "plan", "list", "detect", "info", "watch" }
                .All(command => r.Out.Contains("\"" + command + "\"")));
            var exe = Path.Combine(cliSandbox, "ArcFlow.exe");
            var dir = Path.GetDirectoryName(exe);
            var expectedIni = PathUtil.ConfigPath(dir);
            Check("cli info ini path", r.Out.Contains("\"iniPath\":\"" + expectedIni.Replace("\\", "\\\\") + "\""));
        }

        private static void TestCliCheck()
        {
            var z7 = selectedEngine;
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var appDir = Path.Combine(tmpDir, "appcheck");
            Directory.CreateDirectory(appDir);
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.exe"), Path.Combine(appDir, "ArcFlow.exe"));
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.Core.dll"), Path.Combine(appDir, "ArcFlow.Core.dll"));
            File.WriteAllText(Path.Combine(appDir, "ArcFlow.ini"), TestSettings + Path.GetDirectoryName(z7) + "\r\n", new UTF8Encoding(false));
            var exe = Path.Combine(appDir, "ArcFlow.exe");
            var fx = Path.Combine(FixtureDir, "fixtures");

            var res = Path.Combine(tmpDir, "t1.json");
            var r = RunProcess(exe, appDir, "t", "--notify=off", "--result=" + res, Path.Combine(fx, "sample.zip"));
            var sampleEsc = Path.Combine(fx, "sample.zip").Replace("\\", "\\\\");
            Check("cli t ok", r.Exit == 0 && r.Out == "{\"version\":1,\"command\":\"t\",\"status\":\"ok\",\"tasks\":[{\"status\":\"ok\",\"sources\":[\"" + sampleEsc + "\"],\"outputs\":[],\"localOutputs\":[],\"copies\":[],\"errors\":[],\"skips\":[],\"checks\":[{\"path\":\"" + sampleEsc + "\",\"name\":\"sample.zip\",\"ok\":true,\"reason\":\"\",\"warning\":\"\",\"volumes\":1,\"size\":158}]}]}\n" && File.ReadAllText(res, Encoding.UTF8) == r.Out, "exit=" + r.Exit + " out=" + r.Out + " err=" + r.Err);
            var tlogPath = Path.Combine(appDir, "ArcFlow.log");
            var tlogEntry = File.Exists(tlogPath)
                ? TaskLog.Parse(TaskLogWriter.SplitBlocks(File.ReadAllText(tlogPath, Encoding.UTF8)).LastOrDefault() ?? "")
                : null;
            Check("cli t task log", tlogEntry != null && tlogEntry.Action == "t" && tlogEntry.Result == "成功" && tlogEntry.File.EndsWith("sample.zip") && tlogEntry.Options.Contains("--notify=off") && tlogEntry.Steps.Any(s => s.StartsWith("检查: ") && s.EndsWith("sample.zip")) && tlogEntry.Steps.Contains("7-Zip 测试: 无密码") && tlogEntry.Steps.Contains("检查通过"), tlogEntry == null ? "no log" : string.Join("|", tlogEntry.Steps.ToArray()));

            var aes = Path.Combine(fx, "secret-aes.zip");
            r = RunProcess(exe, appDir, "t", "--notify=off", Path.Combine(fx, "secret-aes.zip"));
            Check("cli t encrypted no password", r.Exit == 1 && r.Out.Contains("\"ok\":false,\"reason\":\"压缩包已加密，密码库中没有可用密码\"") && r.Out.Contains("\"errors\":[{\"path\":\"" + aes.Replace("\\", "\\\\") + "\",\"message\":\"压缩包已加密，密码库中没有可用密码\"}]"), "exit=" + r.Exit + " out=" + r.Out);
            r = RunProcess(exe, appDir, "t", "--notify=off", "--password=ArcFlowPass!", Path.Combine(fx, "secret-aes.zip"));
            Check("cli t encrypted correct password", r.Exit == 0 && r.Out.Contains("\"ok\":true") && r.Out.Contains("\"errors\":[]"), "exit=" + r.Exit + " out=" + r.Out);
            r = RunProcess(exe, appDir, "t", "--notify=off", "--password=wrong", Path.Combine(fx, "secret-aes.zip"));
            Check("cli t encrypted wrong password", r.Exit == 1 && r.Out.Contains("\"ok\":false,\"reason\":\"压缩包已加密，密码库中没有可用密码\""), "exit=" + r.Exit + " out=" + r.Out);

            var missDir = Path.Combine(tmpDir, "miss-check");
            Directory.CreateDirectory(missDir);
            File.Copy(Path.Combine(fx, "split", "part.part1.rar"), Path.Combine(missDir, "part.part1.rar"));
            File.Copy(Path.Combine(fx, "split", "part.part2.rar"), Path.Combine(missDir, "part.part2.rar"));
            File.Copy(Path.Combine(fx, "split", "part.part4.rar"), Path.Combine(missDir, "part.part4.rar"));
            r = RunProcess(exe, appDir, "t", "--notify=off", Path.Combine(missDir, "part.part1.rar"));
            Check("cli t missing split", r.Exit == 1 && r.Out.Contains("\"ok\":false,\"reason\":\"缺少分卷：part.part3.rar\"") && r.Out.Contains("\"volumes\":3"), "exit=" + r.Exit + " out=" + r.Out);
            r = RunProcess(exe, appDir, "t", "--notify=off", Path.Combine(fx, "sample.zip"), Path.Combine(missDir, "part.part1.rar"));
            var checkLogPath = Path.Combine(appDir, "ArcFlow.log");
            var checkLog = TaskLog.Parse(TaskLogWriter.SplitBlocks(File.ReadAllText(checkLogPath, Encoding.UTF8)).LastOrDefault() ?? "");
            Check("cli t multi aggregate counts missing volumes",
                r.Exit == 1 && r.Out.Contains("\"status\":\"partial\"") && checkLog != null
                && checkLog.Steps.Count > 0 && checkLog.Steps[0] == "检查完成：1 正常，0 失败，1 缺卷",
                checkLog == null ? "no log" : string.Join("|", checkLog.Steps.Take(3).ToArray()));
            var incompleteDir = Path.Combine(tmpDir, "incomplete-check");
            Directory.CreateDirectory(incompleteDir);
            File.Copy(Path.Combine(fx, "split", "part.part1.rar"), Path.Combine(incompleteDir, "pack.part1.rar"));
            File.Copy(Path.Combine(fx, "split", "part.part2.rar"), Path.Combine(incompleteDir, "pack.part2.rar"));
            r = RunProcess(exe, appDir, "t", "--notify=off", "--result=" + Path.Combine(tmpDir, "tincomplete.json"), Path.Combine(incompleteDir, "pack.part1.rar"));
            checkLog = TaskLog.Parse(TaskLogWriter.SplitBlocks(File.ReadAllText(checkLogPath, Encoding.UTF8)).LastOrDefault() ?? "");
            Check("cli t incomplete split counts missing volume",
                r.Exit == 1 && checkLog != null && checkLog.Steps.Count > 0
                && checkLog.Steps[0] == "检查完成：0 正常，0 失败，1 缺卷",
                checkLog == null ? "no log" : string.Join("|", checkLog.Steps.Take(3).ToArray()));

            r = RunProcess(exe, appDir, "t", "--mojibake=off", Path.Combine(fx, "sample.zip"));
            Check("cli t invalid option", r.Exit == 2 && r.Err.Contains("ArcFlow: 无效的命令参数：--mojibake=off"));
            r = RunProcess(exe, appDir, "t", Path.Combine(tmpDir, "missing.zip"));
            Check("cli t missing input", r.Exit == 2 && r.Err.Contains("ArcFlow: 输入路径不存在："));
            r = RunProcess(exe, appDir, "t", "--result=" + Path.Combine(tmpDir, "tmiss.json"), Path.Combine(tmpDir, "missing.zip"));
            Check("cli t missing input with result", r.Exit == 2 && r.Err.Contains("ArcFlow: 输入路径不存在："));
            r = RunProcess(exe, appDir, "t");
            Check("cli t no input", r.Exit == 2 && r.Err.Contains("ArcFlow: 缺少输入路径或输入路径不存在。"));
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestCliPreview()
        {
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var r = RunCli("preview", "--bad=x", Path.Combine(FixtureDir, "fixtures", "sample.zip"));
            Check("cli preview invalid option", r.Exit == 2 && r.Err.Contains("ArcFlow: 无效的命令参数：--bad=x"), "exit=" + r.Exit + " err=" + r.Err);
            r = RunCli("preview", Path.Combine(tmpDir, "missing.zip"));
            Check("cli preview missing input", r.Exit == 2 && r.Err.Contains("ArcFlow: 输入路径不存在："));
            r = RunCli("preview");
            Check("cli preview no input", r.Exit == 2 && r.Err.Contains("ArcFlow: 缺少输入路径或输入路径不存在。"));
            r = RunCli("xto");
            Check("cli xto no input", r.Exit == 2 && r.Err.Contains("ArcFlow: 缺少输入路径或输入路径不存在。"));
            r = RunCli("xto", Path.Combine(tmpDir, "missing.zip"));
            Check("cli xto missing input", r.Exit == 2 && r.Err.Contains("ArcFlow: 输入路径不存在："));
            r = RunCli("xto", "--bad");
            Check("cli xto invalid option", r.Exit == 2 && r.Err.Contains("ArcFlow: 无效的命令参数：--bad"));
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestCliOpen()
        {
            var z7 = selectedEngine;
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var appDir = Path.Combine(tmpDir, "appopen");
            var work = Path.Combine(tmpDir, "work");
            Directory.CreateDirectory(appDir);
            Directory.CreateDirectory(work);
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.exe"), Path.Combine(appDir, "ArcFlow.exe"));
            File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ArcFlow.Core.dll"), Path.Combine(appDir, "ArcFlow.Core.dll"));
            File.WriteAllText(Path.Combine(appDir, "ArcFlow.ini"), TestSettings + Path.GetDirectoryName(z7) + "\r\n", new UTF8Encoding(false));
            var exe = Path.Combine(appDir, "ArcFlow.exe");
            var plain = Path.Combine(work, "plain.txt");
            File.WriteAllText(plain, "hello");
            var res = Path.Combine(tmpDir, "open.json");
            var r = RunProcess(exe, work, "o", "--result=" + res, plain);
            var zip = Path.Combine(work, "plain.zip");
            Check("cli o compresses nonarchive", r.Exit == 0 && File.Exists(zip) && r.Out.Contains("\"command\":\"o\"") && r.Out.Contains("\"status\":\"ok\"") && r.Out.Contains("plain.zip"), "exit=" + r.Exit + " out=" + r.Out + " err=" + r.Err);
            Check("cli o result file", File.Exists(res) && File.ReadAllText(res, Encoding.UTF8) == r.Out);
            r = RunProcess(exe, work, "o", "--bad=x", plain);
            Check("cli o invalid option", r.Exit == 2 && r.Err.Contains("ArcFlow: 无效的命令参数：--bad=x"));
            r = RunProcess(exe, work, "o", Path.Combine(work, "missing.txt"));
            Check("cli o missing input", r.Exit == 2 && r.Err.Contains("ArcFlow: 输入路径不存在："));
            r = RunProcess(exe, work, "o");
            Check("cli o no input", r.Exit == 2 && r.Err.Contains("ArcFlow: 缺少输入路径或输入路径不存在。"));
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestZipProbe()
        {
            var fx = Path.Combine(FixtureDir, "fixtures");
            var zip = Path.Combine(fx, "sample.zip");
            var aesZip = Path.Combine(fx, "secret-aes.zip");
            var cryptoZip = Path.Combine(fx, "secret-zipcrypto.zip");
            const string pass = "ArcFlowPass!";

            var info = ZipProbe.ParseZipEncryption(aesZip);
            Check("zip probe aes parse", info != null && info.Kind == "aes" && info.KeyLen == 32 && info.SaltLen == 16 && info.Salt != null && info.Salt.Length == 16, info == null ? "null" : info.Kind + "/" + info.KeyLen + "/" + info.SaltLen);
            Check("zip probe aes password", info != null && ZipProbe.CheckZipAesPassword(info, pass) && !ZipProbe.CheckZipAesPassword(info, "wrong-pass") && !ZipProbe.CheckZipAesPassword(info, ""));
            Check("zip probe aes not zipcrypto", info != null && !ZipProbe.CheckZipCryptoPassword(info, pass));

            info = ZipProbe.ParseZipEncryption(cryptoZip);
            Check("zip probe zipcrypto parse", info != null && info.Kind == "zipcrypto" && info.Header != null && info.Header.Length == 12, info == null ? "null" : info.Kind);
            Check("zip probe zipcrypto password", info != null && ZipProbe.CheckZipCryptoPassword(info, pass) && !ZipProbe.CheckZipCryptoPassword(info, "wrong-pass") && !ZipProbe.CheckZipCryptoPassword(info, ""));
            Check("zip probe zipcrypto not aes", info != null && !ZipProbe.CheckZipAesPassword(info, pass));

            Check("zip probe plain zip not encrypted", ZipProbe.ParseZipEncryption(zip) == null);

            var tail = ZipProbe.ParseZipTail(zip);
            Check("zip probe tail sample", tail != null && tail.Entries.Count == 1 && !tail.Encrypted && tail.Entries[0].Path == "a.txt" && !tail.Entries[0].Folder && !tail.Entries[0].Encrypted && tail.Entries[0].Size > 0 && tail.Entries[0].ZipStart == 0);
            tail = ZipProbe.ParseZipTail(aesZip);
            Check("zip probe tail aes encrypted", tail != null && tail.Entries.Count == 1 && tail.Encrypted && tail.Entries[0].Path == "secret.txt" && tail.Entries[0].Encrypted);

            var utf8Name = Encoding.UTF8.GetBytes("中文.txt");
            Eq("zip probe decode utf8", "中文.txt", ZipProbe.DecodeZipEntryName(utf8Name, 0x800));
            var cp936 = Encoding.GetEncoding(936).GetBytes("中文.txt");
            Eq("zip probe decode cp936", "中文.txt", ZipProbe.DecodeZipEntryName(cp936, 0));

            Check("zip probe wildcard match", ZipProbe.WildcardMatch("foo.txt", "*.txt") && ZipProbe.WildcardMatch("FOO.TXT", "*.txt") && ZipProbe.WildcardMatch("foo1txt", "foo?txt") && ZipProbe.WildcardMatch("a+b", "a+b") && !ZipProbe.WildcardMatch("foo.bin", "*.txt"));
            Check("zip probe archive head", ZipProbe.HasArchiveHead(zip) && ZipProbe.HasArchiveHead(Path.Combine(fx, "sample.7z")) && ZipProbe.HasArchiveHead(Path.Combine(fx, "sample-rar5.rar")) && !ZipProbe.HasArchiveHead(Path.Combine(fx, "polyglot.zip.mp4")));
        }

        private static void TestPasswordLibrary()
        {
            var ini = "[temp]\r\nlastPass=beta\r\n[password]\r\n1=alpha\r\n2=alpha\r\n3=bad\uFFFD\r\n4= beta \r\n5=gamma\r\n[passwordSort]\r\n1=5\r\n2=9\r\n5=3\r\n[passwordCategories]\r\nlastId=2\r\n1=Work\r\n2=Personal\r\n[passwordCategory]\r\n1=2\r\n5=1\r\n";
            var data = PasswordLibrary.ParsePasswordLibrary(ini);
            Check("pwd library parse values", data.Values.Count == 3 && data.Values[0] == "alpha" && data.Values[1] == " beta " && data.Values[2] == "gamma", string.Join("|", data.Values.ToArray()));
            Check("pwd library parse counts", data.Counts.Count == 3 && data.Counts[0] == 5 && data.Counts[1] == 0 && data.Counts[2] == 3);
            Check("pwd library categories", data.LastCategoryId == 2 && data.Categories.Count == 2 && data.Categories[1] == "Work" && data.Categories[2] == "Personal" && data.Memberships["alpha"] == 2 && data.Memberships["gamma"] == 1 && !data.Memberships.ContainsKey(" beta "));
            Check("pwd library lastPass/changed/total", data.LastPass == "beta" && data.Changed && data.Total == 5, "changed=" + data.Changed + " total=" + data.Total);

            var lines = "\uFEFFalpha\r\n\r\nalpha\r\nbad\uFFFD\r\n gamma \r\n锟斤拷\r\n";
            data = PasswordLibrary.ParsePasswordLines(lines);
            Check("pwd lines parse", data.Values.Count == 2 && data.Values[0] == "alpha" && data.Values[1] == " gamma " && data.Changed && data.Total > 2, string.Join("|", data.Values.ToArray()));

            Check("pwd mojibake detect", PasswordLibrary.IsLikelyMojibake("锟斤拷") && PasswordLibrary.IsLikelyMojibake("Ã©Â¤") && !PasswordLibrary.IsLikelyMojibake("正常密码"));
            Check("pwd sane check", PasswordLibrary.PasswordIsSane("secret") && !PasswordLibrary.PasswordIsSane("") && !PasswordLibrary.PasswordIsSane("   ") && !PasswordLibrary.PasswordIsSane("bad\uFFFD") && !PasswordLibrary.PasswordIsSane("锟斤拷") && !PasswordLibrary.PasswordIsSane("???") && !PasswordLibrary.PasswordIsSane("line\nbreak"));
            Check("pwd library looks ini", PasswordLibrary.PasswordLibraryLooksLikeIni(ini) && !PasswordLibrary.PasswordLibraryLooksLikeIni("alpha\r\nbeta\r\n") && PasswordLibrary.PasswordLibraryLooksLikeIni("[passwordVault]\r\nversion=1\r\n"));
            Eq("pwd ini section", "lastPass=beta", PasswordLibrary.PasswordIniSection(ini, "temp").Trim('\r', '\n'));
            var vals = PasswordLibrary.ParseIniPasswordValues("[password]\r\n1=a\r\n2=b\r\n[other]\r\n3=c\r\n");
            Check("pwd ini values", vals.Count == 2 && vals[0] == "a" && vals[1] == "b");
            var k1 = PasswordLibrary.PasswordMetaKey("alpha");
            var k2 = PasswordLibrary.PasswordMetaKey("alpha");
            var k3 = PasswordLibrary.PasswordMetaKey("beta");
            Check("pwd meta key stable", k1 == k2 && k1 != k3 && System.Text.RegularExpressions.Regex.IsMatch(k1, "^[0-9A-F]{16}$"), k1);
            Eq("pwd meta key empty", "0000000000000000", PasswordLibrary.PasswordMetaKey(""));
            Check("pwd vault section rejected", Throws(() => PasswordLibrary.ParsePasswordLibrary("[passwordVault]\r\nversion=1\r\nmode=ask\r\ndata1=AAAA\r\n")));
        }

        private static bool Throws(Action action)
        {
            try { action(); return false; }
            catch { return true; }
        }

        private static void TestPasswordFilesAndMetadata()
        {
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var appDir = Path.Combine(tmpDir, "app");
            Directory.CreateDirectory(appDir);
            var externalPath = Path.Combine(tmpDir, "vault.txt");
            var dictPath = Path.Combine(tmpDir, "dict.txt");
            File.WriteAllText(externalPath, "alpha\r\nbeta\r\n", new UTF8Encoding(false));
            File.WriteAllText(dictPath, "gamma\r\n", new UTF8Encoding(false));
            var keyAlpha = PasswordLibrary.PasswordMetaKey("alpha");
            var keyBeta = PasswordLibrary.PasswordMetaKey("beta");
            var iniPath = Path.Combine(tmpDir, "ArcFlow.ini");
            var iniText = "[set]\r\nvaultPath=" + externalPath + "\r\npassDictFile=" + dictPath + "\r\n"
                + "[passFiles]\r\n1=" + externalPath + "\r\n2=" + dictPath + "\r\n"
                + "[passwordCategories]\r\nlastId=3\r\n1=Work\r\n2=Home\r\n"
                + "[passwordMeta]\r\n" + keyAlpha + "=5|1\r\n" + keyBeta + "=2|2\r\n"
                + "[temp]\r\nlastPass=beta\r\n";
            File.WriteAllText(iniPath, iniText, new UTF8Encoding(false));
            var ini = IniDocument.Load(iniPath);
            var list = PasswordLibrary.PassFileList(ini);
            Check("pass file list section", list.Count == 2 && list[0] == externalPath && list[1] == dictPath);
            var extras = PasswordLibrary.PassExtraFiles(ini, appDir);
            Check("pass extra files exclude primary", extras.Count == 1 && extras[0] == Path.GetFullPath(dictPath), string.Join("|", extras.ToArray()));
            var meta = PasswordLibrary.ReadExternalPasswordMetadata(ini.ToText());
            Check("pass external metadata", meta.LastCategoryId == 3 && meta.Categories[1] == "Work" && meta.Categories[2] == "Home" && meta.CategoryIds[keyAlpha] == 1 && meta.CategoryIds[keyBeta] == 2 && meta.Counts[keyAlpha] == 5 && meta.Counts[keyBeta] == 2 && meta.LastPass == "beta");
            var ext = PasswordLibrary.ReadExternalPasswordLibrary(ini, appDir);
            Check("pass external library read", ext.Status == "ok" && ext.Values.Count == 2 && ext.Values[0] == "alpha" && ext.Values[1] == "beta" && ext.Counts[0] == 5 && ext.Counts[1] == 2 && ext.Memberships["alpha"] == 1 && ext.Memberships["beta"] == 2 && ext.LastPass == "beta" && ext.Categories[2] == "Home", ext.Status + "/" + string.Join("|", ext.Values.ToArray()));
            var plainIni = IniDocument.Load(Path.Combine(tmpDir, "missing.ini"));
            plainIni.Set("set", "vaultPath", "");
            var noExt = PasswordLibrary.ReadExternalPasswordLibrary(plainIni, appDir);
            Check("pass external not configured", noExt.Status == "not-configured" && noExt.Values.Count == 0);
            var missingIni = IniDocument.Empty(Path.Combine(tmpDir, "none.ini"));
            missingIni.Set("set", "vaultPath", Path.Combine(tmpDir, "missing-vault.txt"));
            var missing = PasswordLibrary.ReadExternalPasswordLibrary(missingIni, appDir);
            Check("pass external missing file", missing.Status == "missing" && missing.Values.Count == 0 && missing.LastPass == "");

            var fileLib = PasswordLibrary.ReadPasswordFile(externalPath);
            Check("pass read external password file", fileLib.Values.Count == 2 && fileLib.Values[0] == "alpha" && fileLib.Values[1] == "beta");

            // Strip password sections, preserve other config and temp lastPass rules.
            var original = "[set]\r\nx=1\r\n[password]\r\n1=alpha\r\n[passwordSort]\r\n1=2\r\n[passwordVault]\r\nversion=1\r\n[temp]\r\nlastPass=old\r\n[other]\r\ny=2\r\n";
            var stripped = PasswordLibrary.StripPasswordSections(original, "newpass", true);
            Check("pass strip sections", !stripped.Contains("[password") && stripped.Contains("[set]\r\nx=1\r\n") && stripped.Contains("[temp]\r\nlastPass=newpass\r\n") && !stripped.Contains("lastPass=old") && stripped.Contains("[other]\r\ny=2\r\n") && !stripped.Contains("1=alpha") && !stripped.Contains("1=2"), stripped);
            var strippedNo = PasswordLibrary.StripPasswordSections(original, "newpass", false);
            Check("pass strip no lastPass", !strippedNo.Contains("lastPass=") && strippedNo.Contains("[temp]"));
            var noTemp = PasswordLibrary.StripPasswordSections("[set]\r\nx=1\r\n", "lp", true);
            Check("pass strip append temp", noTemp.EndsWith("[temp]\r\nlastPass=lp\r\n", StringComparison.Ordinal));

            var outFile = Path.Combine(tmpDir, "written-vault.txt");
            var lib = new PasswordLibraryData();
            lib.Values.Add("one"); lib.Values.Add("two");
            PasswordLibrary.WriteExternalPasswordFile(outFile, lib);
            Eq("pass write external file", "one\r\ntwo\r\n", File.ReadAllText(outFile, Encoding.UTF8));
            Check("pass write external no bom", !(File.ReadAllBytes(outFile)[0] == 0xEF));

            // TextFile.ReadAuto encoding detection.
            var bomUtf8 = Path.Combine(tmpDir, "u8bom.txt");
            File.WriteAllBytes(bomUtf8, new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("中文")).ToArray());
            Encoding enc;
            Eq("textfile utf8 bom", "中文", TextFile.ReadAuto(bomUtf8, out enc));
            var u16 = Path.Combine(tmpDir, "u16.txt");
            File.WriteAllBytes(u16, Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("中文")).ToArray());
            Eq("textfile utf16", "中文", TextFile.ReadAuto(u16, out enc));
            var u8 = Path.Combine(tmpDir, "u8.txt");
            File.WriteAllBytes(u8, Encoding.UTF8.GetBytes("中文"));
            Eq("textfile utf8 raw", "中文", TextFile.ReadAuto(u8, out enc));
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static bool ThrowsMessage(Action action, string expectedMessage)
        {
            try { action(); return false; }
            catch (Exception ex) { return ex.Message == expectedMessage; }
        }

        private static void TestPasswordVault()
        {
            var salt = new byte[16];
            for (var i = 0; i < 16; i++) salt[i] = (byte)(i + 1);
            var cred = PasswordVault.Derive("VaultPass123", salt);
            Check("vault derive", cred != null && cred.Salt.Length == 16 && cred.Key.Length == 32 && cred.Id == PasswordVault.Id(salt) && System.Text.RegularExpressions.Regex.IsMatch(cred.Id, "^[0-9A-F]{32}$"), cred == null ? "null" : cred.Id);

            const string libraryText = "[password]\r\n1=alpha\r\n2=beta\r\n\r\n[passwordSort]\r\n1=3\r\n2=1\r\n\r\n[passwordCategories]\r\nlastId=1\r\n1=Work\r\n\r\n[passwordCategory]\r\n1=1\r\n\r\n[temp]\r\nlastPass=beta\r\n";
            var sealedAsk = PasswordVault.Seal(libraryText, cred, "ask");
            Check("vault seal format", sealedAsk.StartsWith("[passwordVault]\r\nversion=1\r\nmode=ask\r\ndata1=") && sealedAsk.Contains("\r\n") && sealedAsk.EndsWith("\r\n"));
            var vault = PasswordVault.Parse(sealedAsk);
            Check("vault parse", vault != null && vault.Mode == "ask" && vault.Id == cred.Id && vault.Data.Length > 44);
            var plain = PasswordVault.Open(vault, cred);
            Eq("vault seal/open roundtrip", libraryText, plain);

            var data = PasswordLibrary.ParsePasswordLibrary(sealedAsk, cred);
            Check("vault library parse via credential", data.Values.Count == 2 && data.Values[0] == "alpha" && data.Values[1] == "beta" && data.Counts[0] == 3 && data.Counts[1] == 1 && data.Categories[1] == "Work" && data.Memberships["alpha"] == 1 && data.LastPass == "beta");
            Check("vault library requires credential", ThrowsMessage(() => PasswordLibrary.ParsePasswordLibrary(sealedAsk), "请先解锁密码库。"));

            var wrongCred = PasswordVault.Derive("WrongPass456", salt);
            Check("vault wrong credential id rejected", wrongCred.Id == cred.Id && ThrowsMessage(() => PasswordVault.Open(vault, wrongCred), "解锁密码不正确，或加密文件已损坏。"));
            var wrongSaltCred = PasswordVault.Derive("VaultPass123", new byte[16]);
            Check("vault credential mismatch", wrongSaltCred.Id != cred.Id && ThrowsMessage(() => PasswordVault.Open(vault, wrongSaltCred), "请先解锁密码库。"));

            var unlocked = PasswordVault.Unlock(vault, "VaultPass123");
            Eq("vault unlock", libraryText, PasswordVault.Open(vault, unlocked));

            // Fixture sealed by the real SmartZip 4.16 PasswordVault.ahk (bcrypt AES-GCM/PBKDF2).
            var parityPath = Path.Combine(FixtureDir, "fixtures", "vault-smartzip416-ask.txt");
            var parityText = File.ReadAllText(parityPath, Encoding.UTF8);
            var parityVault = PasswordVault.Parse(parityText);
            Check("vault SmartZip 4.16 fixture parse", parityVault != null && parityVault.Mode == "ask" && parityVault.Data.Length > 44);
            var parityCred = PasswordVault.Unlock(parityVault, "ParityPass!");
            Eq("vault SmartZip 4.16 fixture open", "[password]\r\n1=alpha\r\n2=beta\r\n\r\n[temp]\r\nlastPass=beta\r\n", PasswordVault.Open(parityVault, parityCred));
            var parityLib = PasswordLibrary.ParsePasswordLibrary(parityText, parityCred);
            Check("vault SmartZip 4.16 library parse", parityLib.Values.Count == 2 && parityLib.Values[0] == "alpha" && parityLib.Values[1] == "beta" && parityLib.LastPass == "beta");
            Check("vault SmartZip 4.16 wrong password", ThrowsMessage(() => PasswordVault.Unlock(parityVault, "not-this-one"), "解锁密码不正确，或加密文件已损坏。"));

            var sealedRestart = PasswordVault.Seal("secret text", cred, "restart");
            var vaultRestart = PasswordVault.Parse(sealedRestart);
            Check("vault restart mode", vaultRestart.Mode == "restart" && PasswordVault.Open(vaultRestart, cred) == "secret text");
            var vaultData = PasswordVault.Parse("no vault here");
            Check("vault no section", vaultData == null);
            Check("vault malformed version", ThrowsMessage(() => PasswordVault.Parse("[passwordVault]\r\nmode=ask\r\ndata1=AAAA\r\n"), "密码库加密格式无法读取。"));
            Check("vault malformed mode", ThrowsMessage(() => PasswordVault.Parse("[passwordVault]\r\nversion=1\r\ndata1=AAAA\r\n"), "密码库加密格式无法读取。"));
            Check("vault malformed data", ThrowsMessage(() => PasswordVault.Parse("[passwordVault]\r\nversion=1\r\nmode=ask\r\ndata1=AAAA\r\n"), "加密的密码库数据不完整。"));
            Check("vault short data", ThrowsMessage(() => PasswordVault.Parse("[passwordVault]\r\nversion=1\r\nmode=ask\r\ndata1=" + Convert.ToBase64String(new byte[44]) + "\r\n"), "加密的密码库数据不完整。"));
            Check("vault bad derive length", ThrowsMessage(() => PasswordVault.Derive(""), "请输入 1 到 256 个字符的解锁密码。") && ThrowsMessage(() => PasswordVault.Derive(new string('x', 257)), "请输入 1 到 256 个字符的解锁密码。"));

            // Tampered ciphertext/tag should fail authentication.
            var tampered = vault.Data.Clone() as byte[];
            tampered[tampered.Length - 1] ^= 0xFF;
            var tamperedVault = new VaultData { Mode = vault.Mode, Salt = vault.Salt, Id = vault.Id, Data = tampered };
            Check("vault tampered rejected", ThrowsMessage(() => PasswordVault.Open(tamperedVault, cred), "解锁密码不正确，或加密文件已损坏。"));
        }

        private sealed class TestFrame : PipelineFrame
        {
            public string Name = "";
            public TestFrame(string name) { Name = name; }
        }

        private sealed class TestCtx
        {
            public List<string> Log = new List<string>();
        }

        private sealed class TestObserver : IPipelineObserver
        {
            public List<string> Events = new List<string>();
            public Dictionary<string, List<string>> StepsByFrame = new Dictionary<string, List<string>>();
            public void Event(string eventName, PipelineFrame frame, PipelineStepMarker step)
            {
                var f = frame as TestFrame;
                Events.Add(eventName + (f != null ? ":" + f.Name : "") + (step != null ? ":" + step.Id : ""));
            }
            public void Steps(PipelineFrame frame, IList<string> stepIds)
            {
                var f = frame as TestFrame;
                if (f != null) StepsByFrame[f.Name] = new List<string>(stepIds);
            }
        }

        private static void TestPipelineEngine()
        {
            var pipe = new Pipeline<TestCtx, TestFrame>("test");
            pipe.Add("late", 20, (c, f) => c.Log.Add(f.Name + ":late-down"), (c, f) => c.Log.Add(f.Name + ":late-up"));
            pipe.Add("early1", 10, (c, f) => c.Log.Add(f.Name + ":early1-down"), (c, f) => c.Log.Add(f.Name + ":early1-up"));
            pipe.Add("early2", 10, (c, f) => c.Log.Add(f.Name + ":early2-down"), (c, f) => c.Log.Add(f.Name + ":early2-up"));
            pipe.Add("guard", 1, null, (c, f) => c.Log.Add(f.Name + ":guard-up"));
            pipe.Add("gated", 5, (c, f) => c.Log.Add(f.Name + ":gated-down"), (c, f) => c.Log.Add(f.Name + ":gated-up"),
                (c, f) => f.Name != "child2");

            var root = new TestFrame("root");
            var child1 = new TestFrame("child1");
            var child2 = new TestFrame("child2");
            root.Children.Add(child1);
            root.Children.Add(child2);
            var ctx = new TestCtx();
            var obs = new TestObserver();
            pipe.Run(ctx, root, obs);
            var expected = new List<string>
            {
                "root:guard-up? no", // placeholder removed below
            };
            expected.Clear();
            expected.AddRange(new[]
            {
                "root:guard-noop", // guard down is null; only up logged later
            });
            expected.Clear();
            expected.Add("root:gated-down");
            expected.Add("root:early1-down");
            expected.Add("root:early2-down");
            expected.Add("root:late-down");
            expected.Add("child1:gated-down");
            expected.Add("child1:early1-down");
            expected.Add("child1:early2-down");
            expected.Add("child1:late-down");
            expected.Add("child1:late-up");
            expected.Add("child1:early2-up");
            expected.Add("child1:early1-up");
            expected.Add("child1:gated-up");
            expected.Add("child1:guard-up");
            expected.Add("child2:early1-down");
            expected.Add("child2:early2-down");
            expected.Add("child2:late-down");
            expected.Add("child2:late-up");
            expected.Add("child2:early2-up");
            expected.Add("child2:early1-up");
            expected.Add("child2:guard-up");
            expected.Add("root:late-up");
            expected.Add("root:early2-up");
            expected.Add("root:early1-up");
            expected.Add("root:gated-up");
            expected.Add("root:guard-up");
            Check("pipeline order/onion/stop-free", string.Join("|", ctx.Log.ToArray()) == string.Join("|", expected.ToArray()), string.Join("|", ctx.Log.ToArray()));
            Check("pipeline observer steps", obs.StepsByFrame["root"].Count == 5 && obs.StepsByFrame["child2"].Count == 4 && obs.StepsByFrame["child2"][0] == "guard" && obs.StepsByFrame["root"][0] == "guard");
            Check("pipeline observer events", obs.Events[0] == "run-start" && obs.Events[obs.Events.Count - 1] == "run-done" && obs.Events.Contains("frame-done:child1") && obs.Events.Contains("frame-done:root") && obs.Events.Contains("step-down-start:root:gated") && obs.Events.Contains("step-up-done:root:guard"));

            // Stop after step2: remaining down skipped, entered ups run, children still processed.
            var stopPipe = new Pipeline<TestCtx, TestFrame>("stop");
            stopPipe.Add("s1", 1, (c, f) => c.Log.Add(f.Name + ":s1-down"), (c, f) => c.Log.Add(f.Name + ":s1-up"));
            stopPipe.Add("s2", 2, (c, f) => { c.Log.Add(f.Name + ":s2-down"); f.Stop = true; }, (c, f) => c.Log.Add(f.Name + ":s2-up"));
            stopPipe.Add("s3", 3, (c, f) => c.Log.Add(f.Name + ":s3-down"), (c, f) => c.Log.Add(f.Name + ":s3-up"));
            var stopRoot = new TestFrame("stop-root");
            var stopChild = new TestFrame("stop-child");
            stopRoot.Children.Add(stopChild);
            var stopCtx = new TestCtx();
            stopPipe.Run(stopCtx, stopRoot);
            var stopExpected = new[]
            {
                "stop-root:s1-down", "stop-root:s2-down",
                "stop-child:s1-down", "stop-child:s2-down",
                "stop-child:s2-up", "stop-child:s1-up",
                "stop-root:s2-up", "stop-root:s1-up"
            };
            Check("pipeline stop semantics", string.Join("|", stopCtx.Log.ToArray()) == string.Join("|", stopExpected), string.Join("|", stopCtx.Log.ToArray()));
            Check("pipeline active steps stable", string.Join(",", pipe.ActiveSteps(ctx, root).Select(s => s.Id).ToArray()) == "guard,gated,early1,early2,late");
            var skippedFrame = new TestFrame("child2");
            Check("pipeline when filter", string.Join(",", pipe.ActiveSteps(ctx, skippedFrame).Select(s => s.Id).ToArray()) == "guard,early1,early2,late");
        }

        private static void TestConfigServiceAndSnapshot()
        {
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var iniPath = Path.Combine(tmpDir, "SmartZip.ini");
            var opts = new ConfigOptions(tmpDir, true, 174, false);
            var svc = ConfigService.Open(iniPath, opts);
            Eq("config service redirects legacy name", Path.Combine(tmpDir, "ArcFlow.ini"), svc.ConfigPath);
            Check("config service creates file", File.Exists(svc.ConfigPath) && !File.Exists(iniPath));
            iniPath = svc.ConfigPath;
            var snap = svc.Snapshot();
            Eq("config snapshot zipDir", "%ArcFlowDir%\\7-zip", snap.Get("zipDir"));
            Check("config snapshot typed", snap.GetBool("nesting") && snap.GetInt("delIntermediate") == 1 && snap.GetInt("delSource") == 0 && !snap.GetBool("watchEnabled") && !snap.IsVaultProtected());
            var ext = snap.GetList("ext");
            Check("config snapshot list", ext.Count == 9 && ext[0] == "zip" && ext[8] == "tar", "count=" + ext.Count);
            Eq("config snapshot resolve", Path.Combine(tmpDir, "tar.exe"), snap.ResolvePath("bsdtarExe"));
            Eq("config snapshot missing key", "", snap.Get("notARealKey"));

            svc.Set("delSource", "1");
            Eq("config snapshot immutability old", "0", snap.Get("delSource"));
            var snap2 = svc.Snapshot();
            Eq("config service set persists", "1", snap2.Get("delSource"));
            svc.Set("set", "customKey", "customValue");
            var reopened = ConfigService.Open(iniPath, opts).Snapshot();
            Eq("config service reopen custom", "customValue", reopened.Get("set", "customKey", ""));
            Eq("config service reopen set", "1", reopened.Get("delSource"));

            // Legacy migration through ConfigService.
            var legacyPath = Path.Combine(tmpDir, "legacy.ini");
            File.Copy(Path.Combine(FixtureDir, "SmartZip416-legacy-input.ini"), legacyPath, true);
            var legacy = ConfigService.Open(legacyPath, opts).Snapshot();
            Eq("config service legacy language", "zh-CN", legacy.Get("language"));
            var passFiles = legacy.GetList("passFiles");
            Check("config service legacy passFiles", passFiles.Count == 2 && passFiles[0] == @"C:\Vaults\pass.txt" && passFiles[1] == @"C:\Dict\dict.txt");
            Eq("config service legacy custom preserved", "keepme", legacy.Get("set", "customKey", ""));
            Check("config lock reentrant", ConfigFileLock.WithLock(iniPath, () => svc.Snapshot().Get("delSource") == "1"));
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestProbeCache()
        {
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var cacheDir = Path.Combine(tmpDir, "Probe");
            Directory.CreateDirectory(cacheDir);
            var key = ProbeCacheStore.Hash64("test-key");
            var h = ProbeCacheStore.Hash64("abc");
            Check("probe cache hash format", Regex.IsMatch(h, "^[0-9a-f]{16}$") && h == ProbeCacheStore.Hash64("abc") && h != ProbeCacheStore.Hash64("abd"), h);
            var target = Path.Combine(tmpDir, "sample.bin");
            File.WriteAllBytes(target, new byte[] { 1, 2, 3 });
            var ak1 = ProbeCacheStore.ArchiveKey(target);
            File.SetLastWriteTime(target, DateTime.Now.AddMinutes(-5));
            Check("probe cache archive key", Regex.IsMatch(ak1, "^[0-9a-f]{16}$"));

            var store = new ProbeCacheStore(cacheDir, 0);
            var cache = store.Open(key, 5);
            Check("probe cache exact open", cache.Mode == "exact" && cache.Capacity == 5 && cache.Count == 0 && cache.Dirty);
            ProbeCacheStore.Add(cache, h);
            ProbeCacheStore.Add(cache, h);
            Check("probe cache exact add/has", cache.Count == 1 && ProbeCacheStore.Has(cache, h));
            Check("probe cache flush", ProbeCacheStore.Flush(cache) && File.Exists(store.FileFor(key)));
            var reopened = new ProbeCacheStore(cacheDir, 0).Open(key, 5);
            Check("probe cache exact read", reopened.Mode == "exact" && reopened.Count == 1 && ProbeCacheStore.Has(reopened, h));

            var bloom = store.Open(key, 20000);
            Check("probe cache exact->bloom", bloom.Mode == "bloom" && bloom.Capacity == 30000 && bloom.BitCount % 8 == 0 && bloom.BitCount >= 1024 && ProbeCacheStore.Has(bloom, h) && bloom.Count == 1, bloom.Mode + "/" + bloom.Capacity + "/" + bloom.Count);
            var h2 = ProbeCacheStore.Hash64("new-password");
            ProbeCacheStore.Add(bloom, h2);
            ProbeCacheStore.Add(bloom, h2);
            Check("probe cache bloom add", bloom.Count == 2 && ProbeCacheStore.Has(bloom, h2) && ProbeCacheStore.Has(bloom, h));
            Check("probe cache bloom flush", ProbeCacheStore.Flush(bloom));
            var bloomText = File.ReadAllText(store.FileFor(key), Encoding.UTF8);
            Check("probe cache bloom header", bloomText.StartsWith("v1\nkey=" + key + "\nmode=bloom\ncapacity=30000\ncount=2\nm=") && bloomText.Contains("\ndata\n"));
            var bloomRead = new ProbeCacheStore(cacheDir, 0).Open(key, 20000);
            Check("probe cache bloom read", bloomRead.Mode == "bloom" && bloomRead.Count == 2 && bloomRead.BitCount == bloom.BitCount && ProbeCacheStore.Has(bloomRead, h) && ProbeCacheStore.Has(bloomRead, h2));

            var reset = store.Open(key, 50000);
            Check("probe cache bloom capacity reset", reset.Mode == "bloom" && reset.Count == 0 && reset.Capacity == 75000 && !ProbeCacheStore.Has(reset, h));
            var thresholdExact = store.Open(ProbeCacheStore.Hash64("threshold-exact"), 10000);
            var thresholdBloom = store.Open(ProbeCacheStore.Hash64("threshold-bloom"), 10001);
            Check("probe cache threshold", thresholdExact.Mode == "exact" && thresholdBloom.Mode == "bloom");

            var badKey = ProbeCacheStore.Hash64("bad");
            File.WriteAllText(store.FileFor(badKey), "garbage");
            var bad = store.Open(badKey, 3);
            Check("probe cache bad resets", bad.Mode == "exact" && bad.Capacity == 3 && bad.Dirty && bad.Count == 0);

            var corruptBloomKey = ProbeCacheStore.Hash64("bad-bloom");
            File.WriteAllText(store.FileFor(corruptBloomKey), "v1\nkey=" + corruptBloomKey + "\nmode=bloom\ncapacity=20000\ncount=1\nm=7\ndata\nAAAA\n");
            var corruptBloom = store.Open(corruptBloomKey, 20000);
            Check("probe cache corrupt bloom resets", corruptBloom.Mode == "bloom" && corruptBloom.Count == 0 && corruptBloom.Capacity == 30000);

            var del = store.Open(ProbeCacheStore.Hash64("delete"), 2);
            ProbeCacheStore.Add(del, h); ProbeCacheStore.Flush(del);
            ProbeCacheStore.Delete(del);
            Check("probe cache delete", !File.Exists(store.FileFor(del.Key)));

            // Cleanup old cache files.
            var oldFile = Path.Combine(cacheDir, "old.txt");
            File.WriteAllText(oldFile, "v1");
            File.SetLastWriteTime(oldFile, DateTime.Now.AddDays(-40));
            var freshFile = Path.Combine(cacheDir, "fresh.txt");
            File.WriteAllText(freshFile, "v1");
            store.Cleanup();
            Check("probe cache cleanup", !File.Exists(oldFile) && File.Exists(freshFile));
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestPreviewCache()
        {
            Eq("preview sha256 abc", "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD", PreviewCacheService.Sha256Hex(Encoding.ASCII.GetBytes("abc")));
            Eq("preview sha256 empty", "E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855", PreviewCacheService.TextSha256(""));
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var cacheDir = Path.Combine(tmpDir, "PreviewCache");
            Directory.CreateDirectory(cacheDir);
            var store = new PreviewCacheService(cacheDir);
            var f1 = Path.Combine(tmpDir, "a.bin");
            File.WriteAllBytes(f1, new byte[] { 1, 2, 3 });
            File.SetLastWriteTime(f1, new DateTime(2026, 1, 2, 3, 4, 5));
            var h1 = PreviewCacheService.FileSampleHash(f1);
            Check("preview sample hash", Regex.IsMatch(h1, "^[0-9A-F]{64}$"), h1);
            Eq("preview sample hash deterministic", h1, PreviewCacheService.FileSampleHash(f1));
            File.WriteAllBytes(f1, new byte[] { 1, 2, 4 });
            File.SetLastWriteTime(f1, new DateTime(2026, 1, 2, 3, 4, 5));
            Check("preview sample hash changes content", PreviewCacheService.FileSampleHash(f1) != h1);
            File.WriteAllBytes(f1, new byte[] { 1, 2, 3 });
            File.SetLastWriteTime(f1, new DateTime(2026, 1, 2, 3, 4, 6));
            Check("preview sample hash changes mtime", PreviewCacheService.FileSampleHash(f1) != h1);
            var empty = Path.Combine(tmpDir, "empty.bin");
            File.WriteAllBytes(empty, new byte[0]);
            Eq("preview sample hash empty file", "", PreviewCacheService.FileSampleHash(empty));
            var missing = Path.Combine(tmpDir, "no-such.bin");
            Eq("preview sample hash missing", "", PreviewCacheService.FileSampleHash(missing));

            var splitDir = Path.Combine(tmpDir, "split");
            Directory.CreateDirectory(splitDir);
            var fxSplit = Path.Combine(FixtureDir, "fixtures", "split");
            foreach (var file in Directory.GetFiles(fxSplit))
                File.Copy(file, Path.Combine(splitDir, Path.GetFileName(file)));
            var part1 = Path.Combine(splitDir, "part.part1.rar");
            var gh1 = PreviewCacheService.FileHash(part1);
            Check("preview split group hash", Regex.IsMatch(gh1, "^[0-9A-F]{64}$"), gh1);
            Eq("preview split group hash deterministic", gh1, PreviewCacheService.FileHash(part1));
            var part4 = Path.Combine(splitDir, "part.part4.rar");
            File.SetLastWriteTime(part4, DateTime.Now.AddMinutes(5));
            var gh2 = PreviewCacheService.FileHash(part1);
            Check("preview split group hash changes side volume", gh2 != gh1);
            File.Delete(Path.Combine(splitDir, "part.part3.rar"));
            var gh3 = PreviewCacheService.FileHash(part1);
            Check("preview split group hash changes missing volume", gh3 != gh2 && gh3 != gh1);

            var cacheFile = store.CacheFile(f1);
            Check("preview cache file path", Regex.IsMatch(Path.GetFileName(cacheFile), "^preview_[0-9A-F]{8}\\.cache$") && cacheFile.StartsWith(cacheDir + "\\", StringComparison.OrdinalIgnoreCase));
            Eq("preview cache file deterministic", cacheFile, store.CacheFile(f1));
            Check("preview cache file keyExtra changes", store.CacheFile(f1, "extra") != cacheFile);
            Eq("preview cache file missing", "", store.CacheFile(missing));

            var curPid = Process.GetCurrentProcess().Id;
            Check("preview temp residual", PreviewCacheService.TempResidual("preview_1.cache.tmp.999999") && !PreviewCacheService.TempResidual("preview_1.cache.tmp." + curPid) && !PreviewCacheService.TempResidual("preview_1.cache"));
            var tmpCurrent = Path.Combine(cacheDir, "preview_1.cache.tmp." + curPid);
            var tmpOther = Path.Combine(cacheDir, "preview_2.cache.tmp.0");
            File.WriteAllText(tmpCurrent, "x");
            File.WriteAllText(tmpOther, "x");
            Check("preview cleanup temp skip current", store.CleanupTemp(false) == 1 && File.Exists(tmpCurrent) && !File.Exists(tmpOther));
            File.WriteAllText(tmpOther, "x");
            Check("preview cleanup temp include current", store.CleanupTemp(true) == 2 && !File.Exists(tmpCurrent) && !File.Exists(tmpOther));

            // Trim by maxFiles and clear.
            var c1 = Path.Combine(cacheDir, "preview_11111111.cache");
            var c2 = Path.Combine(cacheDir, "preview_22222222.cache");
            var c3 = Path.Combine(cacheDir, "preview_33333333.cache");
            File.WriteAllText(c1, "1"); File.SetLastWriteTime(c1, DateTime.Now.AddDays(-3));
            File.WriteAllText(c2, "22"); File.SetLastWriteTime(c2, DateTime.Now.AddDays(-2));
            File.WriteAllText(c3, "333"); File.SetLastWriteTime(c3, DateTime.Now.AddDays(-1));
            store.Trim(0, 0, 2);
            Check("preview cache trim maxFiles", !File.Exists(c1) && File.Exists(c2) && File.Exists(c3));
            store.Trim(0, 0, 0);
            Check("preview cache trim disabled limits keep", File.Exists(c2) && File.Exists(c3));
            var cleared = store.Clear();
            Check("preview cache clear", cleared >= 2 && !File.Exists(c2) && !File.Exists(c3));
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestWatchStateStore()
        {
            Eq("watch normalize slash", @"C:\a\b.txt", WatchStateStore.NormalizePath("C:/a//b.txt"));
            Eq("watch normalize trailing", @"C:\a\b", WatchStateStore.NormalizePath("C:\\a\\b\\"));
            Eq("watch normalize drive root", @"C:\", WatchStateStore.NormalizePath("C:"));
            Eq("watch normalize unc", @"\\nas\share\a.txt", WatchStateStore.NormalizePath(@"\\nas\\share///a.txt"));
            Eq("watch normalize trim", @"D:\x\y", WatchStateStore.NormalizePath("\u3000 D:/x/y \u00A0"));
            Eq("watch normalize empty", "", WatchStateStore.NormalizePath(" \u3000 "));
            Eq("watch path key", @"c:\a\b.txt", WatchStateStore.PathKey(@"C:\A\B.TXT\"));
            Check("watch path under", WatchStateStore.PathIsUnder(@"c:\a\b", @"c:\a") && WatchStateStore.PathIsUnder(@"c:\a", @"c:\a") && !WatchStateStore.PathIsUnder(@"c:\ab", @"c:\a") && WatchStateStore.PathIsUnder(@"c:\a\b", @"c:\a\"));
            Check("watch inprogress suffix", WatchStateStore.IsInProgressPath("a.zip.解压中") && !WatchStateStore.IsInProgressPath(".解压中") && WatchStateStore.StripInProgressSuffix("a.zip.解压中") == "a.zip" && WatchStateStore.StripInProgressSuffix("a.zip") == "a.zip");
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var recSrc = Path.Combine(tmpDir, "recover");
            Directory.CreateDirectory(recSrc);
            var baseFile = Path.Combine(recSrc, "a.zip.解压中");
            File.WriteAllText(baseFile, "x");
            Eq("watch unique recover path", Path.Combine(recSrc, "a_1.zip"), WatchStateStore.UniqueRecoverPath(Path.Combine(recSrc, "a.zip")));
            var store = new WatchStateStore(Path.Combine(tmpDir, "watchdata"), new[] { Path.Combine(tmpDir, "dl"), Path.Combine(tmpDir, "dl", "sub") });
            Directory.CreateDirectory(Path.Combine(tmpDir, "dl", "sub"));
            Eq("watch source dir longest", Path.Combine(tmpDir, "dl", "sub"), store.SourceDir(Path.Combine(tmpDir, "dl", "sub", "a.zip")));
            Eq("watch source dir parent", Path.Combine(tmpDir, "other"), store.SourceDir(Path.Combine(tmpDir, "other", "b.zip")));
            Check("watch network path", WatchStateStore.IsNetworkPath(@"\\server\share") && WatchStateStore.IsNetworkPath("//server/share"));

            var line = WatchStateStore.RecordLine("2026-01-02 03:04:05", @"C:\dl\a.zip", "a.zip", @"C:\dl", "已解压", "", @"C:\out\a.txt", "静默后台", "outer|inner");
            var rec = WatchStateStore.ParseRecordLine(line);
            Check("watch record line", rec != null && rec.Time == "2026-01-02 03:04:05" && rec.Path == @"C:\dl\a.zip" && rec.Name == "a.zip" && rec.SourceDir == @"C:\dl" && rec.Result == "已解压" && rec.Output == @"C:\out\a.txt" && rec.Mode == "静默后台" && rec.Chain == "outer|inner");
            var lineNoOptional = WatchStateStore.RecordLine("t", "p", "n", "d", "跳过", "reason");
            var recNo = WatchStateStore.ParseRecordLine(lineNoOptional);
            Check("watch record optional columns", recNo != null && recNo.Mode == "" && recNo.Chain == "" && recNo.Reason == "reason" && lineNoOptional.Split('\t').Length == 8);
            Check("watch record percent decode", WatchStateStore.ParseRecordLine(WatchStateStore.RecordLine("t", @"C:\a%0D", "n", "d", "r", "a\tb\nc", "o")).Path == @"C:\a%0D" && WatchStateStore.ParseRecordLine(WatchStateStore.RecordLine("t", "p", "n", "d", "r", "a\tb\nc", "o")).Reason == "a\tb\nc");

            store.AppendRecord("2026-01-01 00:00:01", @"C:\dl\a.zip", "a.zip", @"C:\dl", "已解压", "", @"C:\out\a.txt", "静默后台");
            store.AppendRecord("2026-01-01 00:00:02", @"C:\dl\b.zip", "b.zip", @"C:\dl", "跳过", "已有解压任务");
            var recText = File.ReadAllText(store.RecordsPath, Encoding.UTF8);
            Check("watch records append", recText.StartsWith("version\t1\n") && recText.Contains("record\t2026-01-01 00:00:01\t") && recText.Contains("已有解压任务"), recText);
            store.Log("watch hello");
            Check("watch log line", File.Exists(store.LogPath) && File.ReadAllText(store.LogPath, Encoding.UTF8).Contains("] watch hello"));
            store.WritePid();
            Eq("watch pid", Process.GetCurrentProcess().Id, store.ReadPid());
            File.WriteAllText(store.ModePath, "mode=realtime\nrealtime=1\npolling=0\ndegraded=dir1%25|dir2\n", Encoding.UTF8);
            var mode = store.ModeInfo();
            Check("watch mode info", mode.Mode == "realtime" && mode.Realtime == 1 && mode.Polling == 0 && mode.Degraded.Count == 2 && mode.Degraded[0] == "dir1%" && mode.Degraded[1] == "dir2");

            // Trim keeps the newest 1000 records and preserves header.
            var trimStore = new WatchStateStore(Path.Combine(tmpDir, "trimwatch"));
            var sb = new StringBuilder();
            sb.Append("version\t1\n");
            for (var i = 1; i <= 1005; i++)
                sb.Append(WatchStateStore.RecordLine("t" + i, "p" + i, "n" + i, "d", "已解压")).Append("\n");
            Directory.CreateDirectory(trimStore.DataDir);
            File.WriteAllText(trimStore.RecordsPath, sb.ToString(), Encoding.UTF8);
            trimStore.TrimRecords();
            var trimLines = File.ReadAllLines(trimStore.RecordsPath, Encoding.UTF8).Where(l => l.Length > 0).ToArray();
            Check("watch trim records", trimLines.Length == 1001 && trimLines[0] == "version\t1" && trimLines[1].Contains("\tt6\t") && trimLines[trimLines.Length - 1].Contains("n1005"), "len=" + trimLines.Length + " first=" + trimLines[1]);

            // Legacy watch.log migration.
            var legacyStore = new WatchStateStore(Path.Combine(tmpDir, "legacywatch"), new[] { Path.Combine(tmpDir, "dl") });
            Directory.CreateDirectory(legacyStore.DataDir);
            File.WriteAllText(legacyStore.LogPath,
                "[2026-01-01 00:00:01] 开始自动解压: C:\\dl\\a.zip\n"
                + "[2026-01-01 00:00:02] 自动解压完成: C:\\dl\\a.zip\n"
                + "[2026-01-01 00:00:03] 跳过加密压缩包: C:\\dl\\b.zip\n"
                + "[2026-01-01 00:00:04] 自动解压失败: C:\\dl\\c.zip / 密码错误\n"
                + "[2026-01-01 00:00:05] 分卷还没到齐: C:\\dl\\d.zip\n"
                + "[2026-01-01 00:00:06] 开始自动解压: C:\\dl\\e.zip\n",
                new UTF8Encoding(false));
            legacyStore.EnsureRecordsMigrated();
            var migrated = File.ReadAllLines(legacyStore.RecordsPath, Encoding.UTF8).Where(l => l.StartsWith("record\t")).Select(WatchStateStore.ParseRecordLine).ToList();
            Check("watch legacy migration", migrated.Count == 5 && migrated[0].Result == "已解压" && migrated[0].Path == @"C:\dl\a.zip" && migrated[1].Result == "跳过" && migrated[2].Reason == "密码错误" && migrated[3].Result == "等待" && migrated[4].Result == "处理中" && migrated[4].Path == @"C:\dl\e.zip", "count=" + migrated.Count);
            WatchStateStore.ShellNotifyCreated(Path.Combine(tmpDir, "dl"), false);
            WatchStateStore.ShellNotifyDeleted(Path.Combine(tmpDir, "dl"));
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestWatchVolumes()
        {
            Eq("watch volume pending path", @"C:\dl\a.7z.001", WatchVolumes.PendingPath(@"C:\dl\a.7z.001.解压中"));
            Eq("watch volume pending path normalized", @"C:\dl\a.7z.001", WatchVolumes.PendingPath("C:/dl//a.7z.001"));
            var joined = WatchVolumes.JoinList(new[] { @"C:\dl\b.zip", @"C:\dl\a.zip", @"C:\dl\a.zip", "", @"C:\dl\c.zip.解压中" });
            var split = WatchVolumes.SplitList(joined);
            Check("watch volume join/split", joined == "%43%3A%5Cdl%5Cb.zip|%43%3A%5Cdl%5Ca.zip|%43%3A%5Cdl%5Cc.zip" || split.Count == 3, joined + " / " + string.Join("|", split.ToArray()));
            var joined2 = WatchVolumes.JoinList(new[] { @"C:\dl\b.zip", @"C:\dl\a.zip", @"C:\dl\a.zip", "", @"C:\dl\c.zip" });
            var split2 = WatchVolumes.SplitList(joined2);
            Check("watch volume split decode/dedupe", split2.Count == 3 && split2[0] == @"C:\dl\b.zip" && split2[1] == @"C:\dl\a.zip" && split2[2] == @"C:\dl\c.zip", string.Join("|", split2.ToArray()));

            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var state = new WatchStateStore(Path.Combine(tmpDir, "watchvol"));
            var store = new PendingVolumesStore();
            store.Entries.Add(new PendingVolumeEntry
            {
                Id = "id-1", Dir = @"C:\dl", BaseName = "a", Format = "RAR5", Kind = "rar5",
                First = @"C:\dl\a.part1.rar", Members = new List<string> { @"C:\dl\a.part1.rar", @"C:\dl\a.part2.rar" },
                Sources = new List<string> { @"C:\dl\a.part1.rar" }, Created = "2026-01-01 00:00:00", Updated = "2026-01-01 00:00:02", Reason = "缺卷\t/\n下一行"
            });
            WatchVolumes.MarkDone(store, "fp-1");
            WatchVolumes.Save(state, store);
            var loaded = WatchVolumes.Load(state);
            Check("watch volume save/load", loaded.Entries.Count == 1 && loaded.Entries[0].Id == "id-1" && loaded.Entries[0].Dir == @"C:\dl" && loaded.Entries[0].BaseName == "a" && loaded.Entries[0].Format == "RAR5" && loaded.Entries[0].Kind == "rar5" && loaded.Entries[0].First == @"C:\dl\a.part1.rar" && loaded.Entries[0].Members.Count == 2 && loaded.Entries[0].Members[1] == @"C:\dl\a.part2.rar" && loaded.Entries[0].Reason == "缺卷\t/\n下一行" && loaded.Entries[0].Seed == @"C:\dl\a.part1.rar" && WatchVolumes.DoneHas(loaded, "fp-1"), "entries=" + loaded.Entries.Count);
            for (var i = 0; i < 520; i++) WatchVolumes.MarkDone(store, "fp-" + i);
            Check("watch volume done cap", store.Done.Count == 500);
            var paths = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            WatchVolumes.PathListAdd(paths, seen, @"C:\dl\a.part1.rar");
            WatchVolumes.PathListAdd(paths, seen, @"C:/dl//a.part1.rar");
            WatchVolumes.PathListAdd(paths, seen, @"C:\dl\a.part2.rar.解压中");
            Check("watch volume path list add", paths.Count == 2 && paths[0] == @"C:\dl\a.part1.rar" && paths[1] == @"C:\dl\a.part2.rar", string.Join("|", paths.ToArray()));

            var f = Path.Combine(tmpDir, "crc.bin");
            File.WriteAllText(f, "123456789");
            Eq("watch volume file crc", "CBF43926", WatchVolumes.VolumeFileCrc(f));
            var empty = Path.Combine(tmpDir, "crc-empty.bin");
            File.WriteAllBytes(empty, new byte[0]);
            Eq("watch volume file crc empty", "0", WatchVolumes.VolumeFileCrc(empty));
            var fp1 = WatchVolumes.VolumeGroupFingerprint(f, "RAR5");
            Check("watch volume fingerprint", fp1 == "rar5|9|CBF43926", fp1);
            File.WriteAllText(f, "123456780");
            Check("watch volume fingerprint changes", WatchVolumes.VolumeGroupFingerprint(f, "RAR5") != fp1);
            Check("watch volume fingerprint fallback member", WatchVolumes.VolumeGroupFingerprint(Path.Combine(tmpDir, "missing.rar"), "RAR5", new[] { f }) == "rar5|9|" + WatchVolumes.VolumeFileCrc(f));
            Check("watch volume fingerprint missing", WatchVolumes.VolumeGroupFingerprint(Path.Combine(tmpDir, "missing.rar"), "RAR5") == "");
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestWatchOwnership()
        {
            var parts = WatchOwnership.VersionParts("4.16.0");
            Check("watch version parts", parts.Count == 4 && parts[0] == 4 && parts[1] == 16 && parts[2] == 0 && parts[3] == 0);
            var parts2 = WatchOwnership.VersionParts(" 5.2b ");
            Check("watch version parts partial", parts2[0] == 5 && parts2[1] == 2 && parts2[2] == 0);
            Check("watch compare version", WatchOwnership.CompareVersion("4.16.0", 100, "4.15.9", 999) > 0 && WatchOwnership.CompareVersion("4.16.0", 100, "4.16.0", 174) < 0 && WatchOwnership.CompareVersion("4.16.0", 174, "4.16", 0) == 0 && WatchOwnership.CompareVersion("4.16.0", 174, "4.16.1", 0) < 0);
            Eq("watch owner text null", "未知", WatchOwnership.OwnerText(null));
            var owner = new WatchOwnerInfo { Version = "4.16.0", Build = 174, Pid = 1234 };
            Eq("watch owner text full", "4.16.0 (build 174) PID 1234", WatchOwnership.OwnerText(owner));
            Eq("watch owner text version", "4.16.0 PID 1234", WatchOwnership.OwnerText(new WatchOwnerInfo { Version = "4.16.0", Pid = 1234 }));
            Eq("watch mutex name", "Local\\ArcFlow.Watch", WatchOwnership.MutexName);
            Eq("watch arbiter mutex name", "Local\\ArcFlow.Watch.Arbiter", WatchOwnership.ArbiterMutexName);
        }

        private static void TestPasswordLibraryStore()
        {
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var ini = Path.Combine(tmpDir, "pwlib.ini");
            File.WriteAllText(ini, "[set]\r\nfoo=bar\r\n\r\n[other]\r\nkeep=1\r\n", new UTF8Encoding(false));
            var info = new PasswordLibraryData { LastCategoryId = 1, LastPass = "last-pass" };
            info.Values.Add("secret-one");
            info.Values.Add("secret-two");
            info.Counts.Add(3);
            info.Counts.Add(0);
            info.Categories[1] = "Work";
            info.Memberships["secret-two"] = 1;
            PasswordLibraryStore.WriteToIni(ini, info, null);
            var text = File.ReadAllText(ini, Encoding.UTF8);
            Check("pwlib store plain format", text.Contains("foo=bar") && text.Contains("keep=1") && text.Contains("[password]\r\n1=secret-one\r\n2=secret-two") && text.Contains("[passwordSort]\r\n1=3\r\n2=0") && text.Contains("[passwordCategories]\r\nlastId=1\r\n1=Work") && text.Contains("[passwordCategory]\r\n2=1") && !text.Contains("[passwordVault]"), text);
            var loaded = PasswordLibraryStore.ReadFromIni(ini, null);
            Check("pwlib store plain roundtrip", loaded.Values.Count == 2 && loaded.Values[0] == "secret-one" && loaded.Values[1] == "secret-two" && loaded.Counts[0] == 3 && loaded.Categories[1] == "Work" && loaded.Memberships["secret-two"] == 1 && loaded.LastCategoryId == 1 && loaded.LastPass == "last-pass", loaded.Values.Count + " vals");

            var credential = PasswordVault.Derive("ArcFlowPass!");
            PasswordLibraryStore.WriteToIni(ini, loaded, credential, "ask", true);
            var sealedText = File.ReadAllText(ini, Encoding.UTF8);
            Check("pwlib store sealed", sealedText.Contains("[passwordVault]") && sealedText.Contains("mode=ask") && !sealedText.Contains("[password]\r\n1=secret-one") && sealedText.Contains("foo=bar"));
            var locked = false;
            try { PasswordLibraryStore.ReadFromIni(ini, null); }
            catch { locked = true; }
            Check("pwlib store locked rejects without credential", locked);
            var unlocked = PasswordLibraryStore.ReadFromIni(ini, credential);
            Check("pwlib store sealed roundtrip", unlocked.Values.Count == 2 && unlocked.Values[1] == "secret-two" && unlocked.Categories[1] == "Work" && unlocked.Memberships["secret-two"] == 1 && unlocked.LastPass == "last-pass");
            var wrong = PasswordVault.Derive("wrong-pass!");
            var changedRejected = false;
            try { PasswordLibraryStore.WriteToIni(ini, unlocked, wrong); }
            catch (Exception ex) { changedRejected = ex.Message.Contains("密码库保护已更改"); }
            Check("pwlib store rejects credential mismatch", changedRejected);
            PasswordLibraryStore.WriteToIni(ini, unlocked, credential, "", true);
            var plainText = File.ReadAllText(ini, Encoding.UTF8);
            Check("pwlib store unprotect", !plainText.Contains("[passwordVault]") && plainText.Contains("[password]\r\n1=secret-one"));
            var plainAgain = PasswordLibraryStore.ReadFromIni(ini, null);
            Check("pwlib store unprotect roundtrip", plainAgain.Values.Count == 2 && plainAgain.Categories[1] == "Work");
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestWatchStatePersistence()
        {
            Eq("watch clamp seconds default", 15, WatchStateStore.ClampWatchSeconds(""));
            Eq("watch clamp seconds zero", 15, WatchStateStore.ClampWatchSeconds("0"));
            Eq("watch clamp seconds low", 3, WatchStateStore.ClampWatchSeconds("2"));
            Eq("watch clamp seconds ok", 60, WatchStateStore.ClampWatchSeconds("60"));
            Eq("watch clamp seconds high", 3600, WatchStateStore.ClampWatchSeconds("3601"));

            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var appDir = Path.Combine(tmpDir, "app");
            Directory.CreateDirectory(appDir);
            var cfgPath = Path.Combine(tmpDir, "dirtest.ini");
            File.WriteAllText(cfgPath, "[set]\r\nwatchDir=C:\\legacy\r\n[watchDirs]\r\n2=C:\\b\r\n1=C:\\a\r\n3=\r\n4=C:\\a\r\n", new UTF8Encoding(false));
            var cfg = ConfigService.Open(cfgPath, new ConfigOptions(appDir, false, 174, false)).Snapshot();
            var dirs = WatchStateStore.WatchDirsFromConfig(cfg);
            Check("watch dirs numbered sorted dedupe", dirs.Count == 2 && dirs[0] == @"C:\a" && dirs[1] == @"C:\b", string.Join("|", dirs.ToArray()));
            var cfg2Path = Path.Combine(tmpDir, "dirtest2.ini");
            File.WriteAllText(cfg2Path, "[set]\r\nwatchDir=watched\r\n", new UTF8Encoding(false));
            var cfg2 = ConfigService.Open(cfg2Path, new ConfigOptions(appDir, false, 174, false)).Snapshot();
            var dirs2 = WatchStateStore.WatchDirsFromConfig(cfg2);
            Check("watch dirs legacy relative", dirs2.Count == 1 && dirs2[0] == Path.Combine(appDir, "watched"), string.Join("|", dirs2.ToArray()));

            var store = new WatchStateStore(Path.Combine(tmpDir, "watchpersist"), dirs2);
            var state = new WatchStateFile();
            var srcPath = Path.Combine(tmpDir, "src.zip");
            File.WriteAllText(srcPath, "x");
            var itemPath = Path.Combine(tmpDir, "a%0D.zip");
            File.WriteAllText(itemPath, "x");
            state.Items[WatchStateStore.PathKey(itemPath)] = new WatchStateItem
            {
                Path = itemPath, Sig = "123|456", Status = "done", Time = "2026-01-01 00:00:00", Output = "C:\\out\\a\tb"
            };
            var item2Path = Path.Combine(tmpDir, "keep.zip");
            File.WriteAllText(item2Path, "x");
            state.Items[WatchStateStore.PathKey(item2Path)] = new WatchStateItem
            {
                Path = item2Path, Sig = "1|2", Status = "done", Time = "t", Output = ""
            };
            state.Items[WatchStateStore.PathKey(Path.Combine(tmpDir, "skip.zip"))] = new WatchStateItem
            {
                Path = Path.Combine(tmpDir, "skip.zip"), Sig = "", Status = "skipped", Time = "t", Output = ""
            };
            state.Items[WatchStateStore.PathKey(Path.Combine(tmpDir, "gone.zip"))] = new WatchStateItem
            {
                Path = Path.Combine(tmpDir, "gone.zip"), Sig = "", Status = "done", Time = "t", Output = ""
            };
            var outPath = Path.Combine(tmpDir, "out.txt");
            File.WriteAllText(outPath, "x");
            state.Outputs[WatchStateStore.PathKey(outPath)] = new WatchStateOutput { Path = outPath, Time = "t2" };
            state.Outputs[WatchStateStore.PathKey(Path.Combine(tmpDir, "gone-out.txt"))] = new WatchStateOutput { Path = Path.Combine(tmpDir, "gone-out.txt"), Time = "t3" };
            store.SaveWatchState(state);
            var savedText = File.ReadAllText(store.StatePath, Encoding.UTF8);
            Check("watch state save format", savedText.StartsWith("version\t1\n") && savedText.Contains("item\t") && savedText.Contains("\tdone\t") && savedText.Contains("\toutput\t") == false && savedText.Contains("output\t"), savedText);
            var loaded = store.LoadWatchState();
            Check("watch state load roundtrip", loaded.Items.Count == 4 && loaded.Outputs.Count == 2 && loaded.Items[WatchStateStore.PathKey(itemPath)].Path == itemPath && loaded.Items[WatchStateStore.PathKey(itemPath)].Sig == "123|456" && loaded.Items[WatchStateStore.PathKey(itemPath)].Output == "C:\\out\\a\tb" && loaded.Items[WatchStateStore.PathKey(itemPath)].Status == "done" && loaded.Outputs[WatchStateStore.PathKey(outPath)].Time == "t2", "items=" + loaded.Items.Count);

            var removed = store.PruneWatchState(loaded);
            Check("watch prune state", removed == 3 && loaded.Items.Count == 2 && loaded.Outputs.Count == 1 && loaded.Items.ContainsKey(WatchStateStore.PathKey(item2Path)) && loaded.Outputs.ContainsKey(WatchStateStore.PathKey(outPath)), "removed=" + removed + " items=" + loaded.Items.Count + " outputs=" + loaded.Outputs.Count);
            Check("watch path unavailable root", store.PathUnavailable(Path.Combine(tmpDir, "x"), new List<KeyValuePair<string, bool>> { new KeyValuePair<string, bool>(WatchStateStore.PathKey(tmpDir), false) }) && !store.PathUnavailable(Path.Combine(tmpDir, "x"), new List<KeyValuePair<string, bool>> { new KeyValuePair<string, bool>(WatchStateStore.PathKey(tmpDir), true) }));

            Check("watch mode name text", WatchStateStore.ModeName(true, false) == "静默后台" && WatchStateStore.ModeName(false, false) == "展示解压流程" && WatchStateStore.ModeName(true, true) == "Silent background" && WatchStateStore.ModeStatusText(true, false) == "静默解压（不显示进度/结果窗口）" && WatchStateStore.ModeStatusText(false, true) == "Show extraction flow normally");
            var existA = Path.Combine(tmpDir, "existing");
            Directory.CreateDirectory(existA);
            var missingB = Path.Combine(tmpDir, "missing-dir");
            Eq("watch status disabled", "未启用。开启并保存后，登录 Windows 时会自动在后台监视。", WatchStateStore.StatusText(false, false, true, 15, true, false, null, null, "4.16.0", 174, new string[0]));
            Eq("watch status disabled en", "Disabled. Enable and save to watch in the background on Windows sign-in.", WatchStateStore.StatusText(true, false, true, 15, true, false, null, null, "4.16.0", 174, new string[0]));
            Eq("watch status no dirs", "已启用，但还没有添加要监视的文件夹。", WatchStateStore.StatusText(false, true, true, 15, true, false, null, null, "4.16.0", 174, new string[0]));
            Eq("watch status missing dirs", "已启用，但监视文件夹不存在：" + missingB, WatchStateStore.StatusText(false, true, true, 15, true, false, null, null, "4.16.0", 174, new[] { missingB }));
            Eq("watch status not running", "已启用，但监视进程未运行。保存设置或重新登录后会启动。", WatchStateStore.StatusText(false, true, true, 15, true, false, null, null, "4.16.0", 174, new[] { existA }));
            Eq("watch status newer owner", "运行中：由较新的 ArcFlow 9.0.0 提供下载监视；本版本不重复启动。", WatchStateStore.StatusText(false, true, true, 15, true, false, new WatchOwnerInfo { Version = "9.0.0", Build = 1 }, null, "4.16.0", 174, new[] { existA }));
            var modeReal = new WatchModeData { Mode = "realtime" };
            Eq("watch status running realtime zh", "运行中：实时监视：" + existA + "（目录变更立即触发，每 15 秒兜底扫描；自动解压：静默解压（不显示进度/结果窗口））", WatchStateStore.StatusText(false, true, true, 15, true, true, null, modeReal, "4.16.0", 174, new[] { existA }));
            var modeMixed = new WatchModeData { Mode = "mixed", Degraded = new List<string> { @"\\nas\share" } };
            Eq("watch status running mixed en", "Running: Real-time watch + fallback polling (fallback: \\\\nas\\share): " + existA + " (check every 15 s; Prompt when found; after confirmation: Show extraction flow normally); ignoring missing folders: " + missingB + "; Extracting x.zip (layer 1; chain a → b)", WatchStateStore.StatusText(true, true, false, 15, false, true, null, modeMixed, "4.16.0", 174, new[] { existA, missingB }, new WatchProgressInfo { Active = true, Current = "x.zip", Layer = 1, Chain = new List<string> { "a", "b" } }));
            var modePoll = new WatchModeData { Mode = "polling" };
            Eq("watch status running polling zh", "运行中：降级轮询（网络路径或事件通知不可用）：" + existA + "（每 15 秒检查；自动解压：按正常流程展示解压流程）", WatchStateStore.StatusText(false, true, true, 15, false, true, null, modePoll, "4.16.0", 174, new[] { existA }));

            store.WriteProgress(true, "", "源.zip", "嵌套.zip", 2, new[] { "a", "b|c" });
            var prog = store.ProgressInfo();
            Check("watch progress roundtrip", prog.Active && prog.Current == "嵌套.zip" && prog.Source == "源.zip" && prog.Layer == 2 && prog.Chain.Count == 2 && prog.Chain[1] == "b|c" && prog.Updated != "", prog.Current + "|" + string.Join(",", prog.Chain.ToArray()));
            Eq("watch progress text zh", "正在解压 嵌套.zip（第 2 层，来自 源.zip；链路 a → b|c）", WatchStateStore.ProgressText(prog, false));
            Eq("watch progress text en", "Extracting 嵌套.zip (layer 2, from 源.zip; chain a → b|c)", WatchStateStore.ProgressText(prog, true));
            store.WriteProgress(true, "copying", "s.zip", "c.zip", 1, new[] { "x" });
            Eq("watch progress copying", "正在复制结果（链路 x）", WatchStateStore.ProgressText(store.ProgressInfo(), false));
            store.ClearProgress();
            Check("watch progress clear", !File.Exists(store.ProgressPath) && !store.ProgressInfo().Active);
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestWatchServiceCore()
        {
            var z7 = selectedEngine;
            var fx = Path.Combine(FixtureDir, "fixtures");
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var appDir = Path.Combine(tmpDir, "app");
            var wd = Path.Combine(tmpDir, "watch");
            var outDir = Path.Combine(tmpDir, "out");
            var dataDir = Path.Combine(tmpDir, "data");
            Directory.CreateDirectory(appDir);
            Directory.CreateDirectory(wd);
            Directory.CreateDirectory(outDir);
            var iniPath = Path.Combine(appDir, "ArcFlow.ini");
            File.WriteAllText(iniPath,
                TestSettings + Path.GetDirectoryName(z7) + "\r\nwatchEnabled=1\r\nwatchAuto=1\r\nwatchRecursive=1\r\nwatchSilent=1\r\nwatchStable=3\r\ntargetDir=" + outDir + "\r\n"
                + "[watchDirs]\r\n1=" + wd + "\r\n",
                new UTF8Encoding(false));
            var config = ConfigService.Open(iniPath, new ConfigOptions(appDir, false, 174, false)).Snapshot();
            var service = IsolatedWatchEngine(config, dataDir, z7);
            var notices = new List<WatchNotification>();
            service.Notification += notices.Add;
            var sample = Path.Combine(wd, "sample.zip");
            File.Copy(Path.Combine(fx, "sample.zip"), sample);
            var t0 = new DateTime(2026, 1, 1, 0, 0, 0);
            var r = service.ScanOnce(t0);
            Check("watch scan stable wait initial", r.Processed.Count == 0 && !File.Exists(Path.Combine(outDir, "a.txt")));
            Check("watch detected file emits no start before extraction", !notices.Any(n => n.Kind == "start"));
            r = service.ScanOnce(t0.AddSeconds(2));
            Check("watch scan stable wait before threshold", r.Processed.Count == 0);
            Check("watch unstable file still emits no start", !notices.Any(n => n.Kind == "start"));
            r = service.ScanOnce(t0.AddSeconds(4));
            Check("watch scan extracts stable archive", r.Processed.Count == 1 && r.Processed[0] == sample && File.Exists(Path.Combine(outDir, "a.txt")) && new FileInfo(Path.Combine(outDir, "a.txt")).Length > 0, "processed=" + string.Join(",", r.Processed.ToArray()));
            var sampleStarts = notices.Where(n => n.Kind == "start" && n.Source == sample).ToList();
            var sampleDone = notices.FirstOrDefault(n => n.Kind == "done" && n.Source == sample);
            Check("watch real extraction start/done notifications",
                sampleStarts.Count == 1 && sampleDone != null && sampleDone.Success &&
                sampleDone.OutputPath == Path.Combine(outDir, "a.txt") &&
                notices.IndexOf(sampleStarts[0]) < notices.IndexOf(sampleDone),
                "starts=" + sampleStarts.Count + " output=" + (sampleDone == null ? "null" : sampleDone.OutputPath));
            var state = service.LoadState();
            WatchStateItem item;
            Check("watch scan state done", state.Items.TryGetValue(WatchStateStore.PathKey(sample), out item) && item.Status == "done" && item.Output == Path.Combine(outDir, "a.txt") && state.Outputs.ContainsKey(WatchStateStore.PathKey(Path.Combine(outDir, "a.txt"))), state.Items.Count + " items");
            var records = File.Exists(service.Store.RecordsPath) ? File.ReadAllText(service.Store.RecordsPath, Encoding.UTF8) : "";
            Check("watch scan records and log", records.Contains("record\t") && records.Contains("\t已解压\t") && records.Contains("a.txt") && File.ReadAllText(service.Store.LogPath, Encoding.UTF8).Contains("自动解压完成: " + sample));
            r = service.ScanOnce(t0.AddSeconds(20));
            Check("watch scan skips already done", r.Processed.Count == 0 && r.Failed.Count == 0);

            var secret = Path.Combine(wd, "secret-aes.zip");
            File.Copy(Path.Combine(fx, "secret-aes.zip"), secret);
            service.ScanOnce(t0.AddSeconds(21));
            r = service.ScanOnce(t0.AddSeconds(25));
            Check("watch scan failure recorded", r.Processed.Count == 0 && r.Failed.Count == 1 && r.Failed[0] == secret && !File.Exists(Path.Combine(outDir, "secret.txt")), "processed=" + string.Join(",", r.Processed.ToArray()) + " failed=" + string.Join(",", r.Failed.ToArray()) + " state=" + (File.Exists(service.Store.StatePath) ? File.ReadAllText(service.Store.StatePath, Encoding.UTF8) : ""));
            Check("watch failed preflight emits no start",
                !notices.Any(n => n.Kind == "start" && n.Source == secret) &&
                notices.Any(n => n.Kind == "done" && n.Source == secret && !n.Success && n.OutputPath == ""));
            var state2 = service.LoadState();
            Check("watch failure state and record", state2.Items.ContainsKey(WatchStateStore.PathKey(secret)) && state2.Items[WatchStateStore.PathKey(secret)].Status == "failed" && File.ReadAllText(service.Store.RecordsPath, Encoding.UTF8).Contains("\t失败\t"));

            // Pending split volumes and completion.
            var splitDir = Path.Combine(wd, "split");
            Directory.CreateDirectory(splitDir);
            File.Copy(Path.Combine(fx, "split", "part.part1.rar"), Path.Combine(splitDir, "part.part1.rar"));
            File.Copy(Path.Combine(fx, "split", "part.part2.rar"), Path.Combine(splitDir, "part.part2.rar"));
            File.Copy(Path.Combine(fx, "split", "part.part4.rar"), Path.Combine(splitDir, "part.part4.rar"));
            r = service.ScanOnce(t0.AddSeconds(30));
            Check("watch pending split recorded", r.Pending.Count == 1, "pending=" + string.Join(",", r.Pending.ToArray()));
            var pendingStore = WatchVolumes.Load(service.Store);
            Check("watch pending volumes persisted", pendingStore.Entries.Any(e => e.First == Path.Combine(splitDir, "part.part1.rar") && e.Reason.Contains("part.part3.rar")), "entries=" + pendingStore.Entries.Count);
            File.Copy(Path.Combine(fx, "split", "part.part3.rar"), Path.Combine(splitDir, "part.part3.rar"));
            File.Copy(Path.Combine(fx, "split", "part.part5.rar"), Path.Combine(splitDir, "part.part5.rar"));
            File.Copy(Path.Combine(fx, "split", "part.part6.rar"), Path.Combine(splitDir, "part.part6.rar"));
            File.Copy(Path.Combine(fx, "split", "part.part7.rar"), Path.Combine(splitDir, "part.part7.rar"));
            File.Copy(Path.Combine(fx, "split", "part.part8.rar"), Path.Combine(splitDir, "part.part8.rar"));
            service.ScanOnce(t0.AddSeconds(31));
            r = service.ScanOnce(t0.AddSeconds(36));
            var splitFirst = Path.Combine(splitDir, "part.part1.rar");
            Check("watch split completes when volumes arrive", r.Pending.Count == 0 && r.Processed.Contains(splitFirst), "processed=" + string.Join(",", r.Processed.ToArray()) + " pending=" + string.Join(",", r.Pending.ToArray()));
            var pendingAfter = WatchVolumes.Load(service.Store);
            Check("watch pending cleared after completion", !pendingAfter.Entries.Any(e => e.First == splitFirst));

            // Leftover .解压中 from an interrupted run (including legacy files without state records) is recovered.
            var residue = Path.Combine(wd, "recover.zip.解压中");
            File.Copy(Path.Combine(fx, "sample.zip"), residue);
            r = service.ScanOnce(t0.AddSeconds(40));
            Check("watch recovers unregistered residue", r.Recovered.Contains(Path.Combine(wd, "recover.zip"))
                && File.Exists(Path.Combine(wd, "recover.zip")) && !File.Exists(residue));
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestFallbackExtraction()
        {
            var z7 = selectedEngine;
            var rar = Path.Combine(FixtureDir, "fixtures", "sample-rar5.rar");
            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var appDir = Path.Combine(tmpDir, "app");
            Directory.CreateDirectory(appDir);
            var iniPath = Path.Combine(appDir, "ArcFlow.ini");
            File.WriteAllText(iniPath, TestSettings + Path.GetDirectoryName(z7) + "\r\n", new UTF8Encoding(false));
            var config = ConfigService.Open(iniPath, new ConfigOptions(appDir, false, 174, false)).Snapshot();
            var tmpNone = Path.Combine(tmpDir, "fb-none");
            string noneErr;
            Check("fallback mode none", !FallbackExtraction.TryExtract(config, rar, tmpNone, "", "none", out noneErr) && noneErr == "");
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestPreviewProbePolicy()
        {
            Check("probe carrier allows", PreviewProbePolicy.CarrierExt("mp4") && PreviewProbePolicy.CarrierExt("png") && PreviewProbePolicy.CarrierExt("pdf") && PreviewProbePolicy.CarrierExt("jpg") && PreviewProbePolicy.CarrierExt("") && PreviewProbePolicy.CarrierExt("zzz") && !PreviewProbePolicy.CarrierExt("zip", true) && !PreviewProbePolicy.CarrierExt("rar", true));
            var bad = new[] { "dat", "bin", "msi", "exe", "dll", "sys", "img", "assets", "pak", "so", "pdb", "ress", "resource", "db", "docx", "xlsx", "pptx", "epub", "txt", "ini", "json" };
            var leaked = bad.Where(e => PreviewProbePolicy.CarrierExt(e)).ToArray();
            Check("probe carrier excludes", leaked.Length == 0, string.Join(",", leaked));
            Check("probe sfx ext", PreviewProbePolicy.IsSfxExt("exe") && PreviewProbePolicy.IsSfxExt("com") && PreviewProbePolicy.IsSfxExt("scr") && !PreviewProbePolicy.IsSfxExt("dll"));

            var c1 = PreviewProbePolicy.ClassifyExtract(-1, "", true, false);
            var c2 = PreviewProbePolicy.ClassifyExtract(-1, "", false, true);
            var c3 = PreviewProbePolicy.ClassifyExtract(2, "ERROR: Wrong password", false, false);
            var c4 = PreviewProbePolicy.ClassifyExtract(2, "ERROR: Can not open the file as archive", false, false);
            var c5 = PreviewProbePolicy.ClassifyExtract(0, "", false, false);
            Check("probe classify extract", c1.Kind == "timeout" && c2.Kind == "cancelled" && c3.Kind == "auth" && c4.Kind == "extract" && c4.Detail == "7-Zip 退出码 2" && c5.Kind == "");

            var details = new List<ProbeSkipDetail>
            {
                new ProbeSkipDetail { Kind = "timeout", Name = "globalgamemanagers.assets", Size = 123648 },
                new ProbeSkipDetail { Kind = "timeout", Name = "resources.assets", Size = 60188262 },
                new ProbeSkipDetail { Kind = "extract", Name = "sharedassets0.assets", Size = 17511137 },
                new ProbeSkipDetail { Kind = "unreadable", Name = "UnityPlayer.dll", Size = 1048576 }
            };
            var counts = new Dictionary<string, int> { { "timeout", 2 }, { "extract", 1 }, { "unreadable", 1 } };
            var opts = new ProbeSkipOptions { Truncated = false, MaxCandidates = 60, FoundPending = 0 };
            Func<long, string> sizeText = b => b + " B";
            var text = PreviewProbePolicy.SkipStatusSuffix(details, counts, opts, sizeText, false);
            Check("probe skip status zh", text.Contains("4 个候选未检查：解出超时 2、无法解出 1、无法读取 1") && text.Contains("未检查对象示例（共 4 个，仅列前 3 个）：") && text.Contains("globalgamemanagers.assets 123648 B（解出超时）") && text.Contains("resources.assets 60188262 B（解出超时）") && text.Contains("sharedassets0.assets 17511137 B（无法解出）") && !text.Contains("UnityPlayer.dll"), text);

            var counts2 = new Dictionary<string, int> { { "budget", 3 } };
            var details2 = new List<ProbeSkipDetail>
            {
                new ProbeSkipDetail { Kind = "budget", Name = "a.mp4", Size = 1000 },
                new ProbeSkipDetail { Kind = "budget", Name = "b.mp4", Size = 2000 },
                new ProbeSkipDetail { Kind = "budget", Name = "c.mp4", Size = 3000 }
            };
            var text2 = PreviewProbePolicy.SkipStatusSuffix(details2, counts2, opts, sizeText, false);
            Check("probe skip status budget", text2.Contains("3 个候选未检查：受单次检查上限限制 3") && text2.Contains("未检查对象：a.mp4 1000 B（受单次检查上限限制）、b.mp4 2000 B（受单次检查上限限制）、c.mp4 3000 B（受单次检查上限限制）"), text2);

            var text3 = PreviewProbePolicy.SkipStatusSuffix(new List<ProbeSkipDetail>(), new Dictionary<string, int>(),
                new ProbeSkipOptions { Truncated = true, MaxCandidates = 60, FoundPending = 0 }, sizeText, false);
            Eq("probe skip status truncated", "；候选总数超过 60 个", text3);

            var countsEn = new Dictionary<string, int> { { "timeout", 2 }, { "extract", 1 } };
            var detailsEn = new List<ProbeSkipDetail>
            {
                new ProbeSkipDetail { Kind = "timeout", Name = "a.mp4", Size = 1000 },
                new ProbeSkipDetail { Kind = "extract", Name = "b.pdf", Size = 2000 },
                new ProbeSkipDetail { Kind = "extract", Name = "c.png", Size = 3000 }
            };
            var textEn = PreviewProbePolicy.SkipStatusSuffix(detailsEn, countsEn, opts, sizeText, true);
            Check("probe skip status en", textEn.Contains("3 candidate(s) not checked: Extraction timed out 2, Extraction failed 1") && textEn.Contains("Unchecked candidates: a.mp4 1000 B (Extraction timed out), b.pdf 2000 B (Extraction failed), c.png 3000 B (Extraction failed)") && !textEn.Contains("候选未检查"), textEn);

            var textPending = PreviewProbePolicy.SkipStatusSuffix(new List<ProbeSkipDetail>(), new Dictionary<string, int>(),
                new ProbeSkipOptions { FoundPending = 2 }, sizeText, false);
            Eq("probe skip status found pending", "；已发现 2 个内藏压缩包待解锁或无法展开", textPending);
            Check("probe reason long", PreviewProbePolicy.ReasonLong("locked", "", false) == "内藏包需要密码" && PreviewProbePolicy.ReasonLong("disk", "custom", false) == "custom" && PreviewProbePolicy.ReasonLong("unknown", "detail", false) == "detail" && PreviewProbePolicy.ReasonLong("unknown", "", false) == "未检查");
        }

        private static void TestMojibake()
        {
            var garbledJp = Encoding.GetEncoding(936).GetString(Encoding.UTF8.GetBytes("中文.txt"));
            Check("mojibake detect jp", MojibakeService.IsGarbledName(garbledJp), garbledJp);
            Eq("mojibake repair jp", "中文.txt", MojibakeService.RepairMojibakeName(garbledJp));
            Check("mojibake normal untouched", !MojibakeService.IsGarbledName("normal file.txt") && MojibakeService.RepairMojibakeName("normal file.txt") == "");
            Check("mojibake marker", MojibakeService.IsGarbledName("abc縺def"));
            Check("mojibake pua unrepairable", !MojibakeService.IsGarbledName("\uE000\uE001.txt"));
            Check("mojibake plausibility", MojibakeService.IsPlausibleFileName("a日本語.txt") && !MojibakeService.IsPlausibleFileName("a\uE000b") && !MojibakeService.IsPlausibleFileName("") && !MojibakeService.IsPlausibleFileName(new string('a', 201)));
            Check("mojibake weights", MojibakeService.FileNameCharWeight('a') == 1 && MojibakeService.FileNameCharWeight('あ') == 3 && MojibakeService.FileNameCharWeight('中') == 2 && MojibakeService.FileNameCharWeight(1) == -1);
            Eq("mojibake score", 1 + 3 + 2, MojibakeService.FileNameScore("aあ中"));

            var tmpDir = Path.GetDirectoryName(TempPath("x"));
            var garbledDirName = Encoding.GetEncoding(936).GetString(Encoding.UTF8.GetBytes("中文"));
            var garbledFileName = Encoding.GetEncoding(936).GetString(Encoding.UTF8.GetBytes("中文.txt"));
            var root = Path.Combine(tmpDir, garbledDirName);
            Directory.CreateDirectory(root);
            var child = Path.Combine(root, garbledFileName);
            File.WriteAllText(child, "x");
            var plan = MojibakeService.BuildMojibakePlan(new[] { root });
            Check("mojibake plan order", plan.Count == 2 && plan[0].Old == child && plan[0].New == Path.Combine(root, "中文.txt") && plan[1].Old == root && plan[1].New == Path.Combine(tmpDir, "中文") && plan[0].Depth > plan[1].Depth, "count=" + plan.Count + " p0=" + (plan.Count > 0 ? plan[0].Old : "") + " p1=" + (plan.Count > 1 ? plan[1].Old : ""));
            var applied = MojibakeService.ApplyPlan(plan);
            Check("mojibake apply plan", applied.Applied == 2 && File.Exists(Path.Combine(tmpDir, "中文", "中文.txt")) && !Directory.Exists(root) && applied.Steps.Count == 2 && applied.Steps[0].StartsWith("重命名: ") && applied.Renamed.ContainsKey(root));

            var targetRoot = Path.Combine(tmpDir, "conflict");
            Directory.CreateDirectory(targetRoot);
            var oldFile = Path.Combine(targetRoot, garbledJp);
            File.WriteAllText(oldFile, "x");
            File.WriteAllText(Path.Combine(targetRoot, "中文.txt"), "existing");
            var conflictPlan = new List<MojibakePlanItem> { new MojibakePlanItem { Old = oldFile, New = Path.Combine(targetRoot, "中文.txt"), Depth = 3 } };
            var conflictResult = MojibakeService.ApplyPlan(conflictPlan);
            Check("mojibake apply skip existing", conflictResult.Applied == 0 && File.Exists(oldFile) && conflictResult.Steps.Count == 1 && conflictResult.Steps[0] == "跳过重命名（目标已存在）: " + Path.Combine(targetRoot, "中文.txt"));
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        private static void TestShellMenu()
        {
            Eq("shell label compatibility", "ArcFlow", ShellMenuService.NormalizeLabel("SmartZip", 0));
            Eq("shell label fallback", ShellMenuService.DefaultLabels[0], ShellMenuService.NormalizeLabel(" ", 0));
            Eq("shell menu commands aligned", ShellMenuService.Keys.Length, ShellMenuService.Commands.Length);
            Eq("shell menu verbs aligned", ShellMenuService.Keys.Length, ShellMenuService.Verbs.Length);
        }

        private static void TestTaskPipeline()
        {
            var entry = TaskLog.Parse(@"[2027-01-01 00:00:00] C:\a.zip
  结果: 失败
  任务: 3F3BA47D-7F9A-4CA7-989B-7B94F00E0332 x
  批次: 3F3BA47D-7F9A-4CA7-989B-7B94F00E0333
  输入: C:\a.zip
  输入: C:\b.zip
  密码: secret-value
  输出: 42 个文件 / 1073741824 字节
  阶段: 1 0 0 300 ok group 嵌套解压
  阶段: 2 1 1 80 fail step 读取压缩包
  阶段: 3 0 320 0 skipped step 复制结果
  阶段: 4 0 321 2 cancel step 提交产物
  - 密码候选: 3 个
  - 密码匹配: 7-Zip
  - 复制到: C:\copy
  - 复制: C:\copy
  - 改名: old -> new
  - 失败: bad archive");
            for (int i = 0; i < 42; i++)
            {
                entry.Outputs.Add(@"C:\out\" + i);
                entry.Steps.Add("移动: " + entry.Outputs[i]);
            }
            var raw = TaskLog.ToText(null, entry, null, true);
            var flow = new Settings.TaskPipeline(TaskLog.Parse(raw), 2);
            Check("pipeline count, size, source and first output",
                flow.Input.Contains("另有 1 项") && flow.Output == @"C:\out\0（另有 41 项）"
                && flow.Summary.Contains("批次共 2 个任务") && flow.Summary.Contains("产物：42 项")
                && flow.Summary.Contains("1.00 GB") && flow.Summary.Contains("移动 42 项")
                && flow.Summary.Contains("复制 1 项") && flow.Summary.Contains("重命名 1 项"));
            Check("pipeline hierarchy, notes, failure, skip and cancel",
                flow.Stations.Count == 4 && flow.Stations[1].Depth == 1 && flow.Stations[1].Notes.Count == 2
                && flow.Stations[1].Stage.Status == "fail" && flow.Reason.Contains("bad archive")
                && TaskLog.StageStatusText(flow.Stations[2].Stage) == "跳过" && flow.Stations[3].Stage.Status == "cancel");
            Check("pipeline expandable details deduplicated",
                flow.HasDetails && flow.Outputs.Count == 42 && flow.Moved.Count == 42
                && flow.Copies.Count == 1 && flow.Copies[0] == @"C:\copy"
                && flow.Renames.Count == 1 && flow.Renames[0] == "old -> new"
                && flow.Outputs[41] == @"C:\out\41" && flow.Moved[41] == @"C:\out\41");
            Check("pipeline password masked", flow.Summary.Contains("***") && !raw.Contains("secret-value"));
            var old = TaskLog.Parse("[2020-02-02 00:00:00] C:\\old.zip\n  结果: 跳过\n  - 跳过: unavailable\n  - 密码: secret-value");
            var masked = TaskLog.ToText(null, old, null, true);
            var legacy = new Settings.TaskPipeline(TaskLog.Parse(masked), 1);
            Check("pipeline untimed legacy notes", legacy.Stations.All(s => s.Stage == null)
                && legacy.Reason.Contains("unavailable") && !masked.Contains("secret-value")
                && !legacy.HasDetails);
        }

        private static void TestTaskLog()
        {
            var fixture = Path.Combine(FixtureDir, "fixtures", "tasklog-smartzip416.log");
            var raw = File.ReadAllText(fixture, Encoding.UTF8)
                .Replace(@"E:\localRepo\ArcFlow\tests\fixtures", Path.Combine(FixtureDir, "fixtures"));
            var block = raw.Split(new[] { "===== SmartZip log =====" }, StringSplitOptions.None)[0].Trim('\r', '\n');
            var entry = TaskLog.Parse(block);
            Check("tasklog parse header", entry != null && entry.Time == "2026-12-28 01:24:15" && entry.File == Path.Combine(FixtureDir, "fixtures", "sample.zip") && entry.Result == "成功" && entry.Action == "x" && entry.Id == "3F3BA47D-7F9A-4CA7-989B-7B94F00E0332" && entry.Key == entry.Id);
            Check("tasklog parse timing", entry.Timing && entry.Submitted == 2214587261895L && entry.Started == 2214587271104L && entry.Finished == 2214590630804L && entry.TotalMs == 337 && entry.Start == entry.Submitted && !entry.EndUnknown && !entry.PauseNote);
            Check("tasklog parse stages", entry.Stages.Count == 5 && entry.Stages[0].Id == 1 && entry.Stages[0].Parent == 0 && entry.Stages[0].StartMs == 3 && entry.Stages[0].DurMs == 11 && entry.Stages[0].Status == "ok" && entry.Stages[0].Kind == "normal" && entry.Stages[0].Name == "读取配置" && entry.Stages[3].Kind == "group" && entry.Stages[3].Name == "实际解压");
            Check("tasklog parse options/paths", entry.Options.Count == 4 && entry.Options[0].StartsWith("--output=") && entry.Sources.Count == 1 && entry.Outputs.Count == 1 && entry.Outputs[0].EndsWith("out\\a.txt"));
            Check("tasklog parse steps", entry.Steps.Count == 7 && entry.Steps[0] == "压缩包: .zip 偏移 0（从 0 起算）" && entry.Steps[1] == "7-Zip 探测: …\\sample.zip" && entry.Steps[2] == "[0] 解压 <--> …\\sample.zip" && entry.Steps[3] == "输出: 1 个文件 / 14 字节", "steps=" + string.Join("|", entry.Steps.ToArray()));
            Eq("tasklog toText roundtrip", block.Replace("\r\n", "\n"), TaskLog.ToText(null, entry).Replace("\r\n", "\n"));
            var originalFlow = new Settings.TaskPipeline(entry, 1);
            Check("pipeline legacy move pair counted once and extracted size retained",
                originalFlow.Summary.Contains("移动 1 项") && originalFlow.Summary.Contains("解压大小 14 字节")
                && originalFlow.Stations[3].Stage.DurMs == 58);
            TestTaskPipeline();

            Eq("tasklog action name", "解压", TaskLog.ActionName(entry));
            Eq("tasklog timing status", "ok", TaskLog.EntryTimingStatus(entry));
            Check("tasklog can retry", !TaskLog.CanRetryTask(entry));
            Eq("tasklog format size bytes", "1023 字节", TaskLog.FormatSize(1023));
            Eq("tasklog format size kb", "1.00 KB", TaskLog.FormatSize(1024));
            Eq("tasklog format size kb2", "1.50 KB", TaskLog.FormatSize(1536));
            Eq("tasklog format size mb", "1.00 MB", TaskLog.FormatSize(1048576));
            Eq("tasklog format size tb", "1.00 TB", TaskLog.FormatSize(1024L * 1024 * 1024 * 1024));
            Eq("tasklog format duration ms", "999 毫秒", TaskLog.FormatDuration(999));
            Eq("tasklog format duration sec", "1.50 秒", TaskLog.FormatDuration(1500));
            Eq("tasklog format duration min", "1 分 1.0 秒", TaskLog.FormatDuration(61000));
            Eq("tasklog format duration neg", "0 毫秒", TaskLog.FormatDuration(-5));
            Eq("tasklog stage queue run", "排队中", TaskLog.StageStatusText(new TaskStage { Kind = "queue", Status = "run" }));
            Eq("tasklog stage queue wait", "排队等待", TaskLog.StageStatusText(new TaskStage { Kind = "queue", Status = "ok" }));
            Eq("tasklog stage wait input", "等待输入", TaskLog.StageStatusText(new TaskStage { Kind = "wait", Status = "run" }));
            Eq("tasklog stage unknown", "未测量", TaskLog.StageStatusText(new TaskStage { Kind = "normal", Status = "unknown" }));
            Check("tasklog path predicates", TaskLog.IsTaskPath(@"C:\a\b.txt") && TaskLog.IsTaskPath(@"\\nas\share\a") && !TaskLog.IsTaskPath("rel\\a") && TaskLog.IsShortenedPath("<tmp>") && TaskLog.IsShortenedPath("…\\a") && TaskLog.IsShortenedPath(@"C:\a") && !TaskLog.IsShortenedPath("foo"));

            var fsteps = TaskLog.FormatTaskSteps(null, entry, Path.Combine(FixtureDir, "fixtures"));
            Check("tasklog friendly steps", fsteps.Count == 6 && fsteps[0] == "压缩包: .zip 偏移 0（从 0 起算）" && fsteps[1] == "检查压缩包: 压缩包所在目录\\sample.zip" && fsteps[2] == "解压完成: 压缩包所在目录\\sample.zip" && fsteps[3] == "解压出 1 个文件（14 字节）" && fsteps[5].StartsWith("删除: "), string.Join("|", fsteps.ToArray()));

            // Password record parsing/encoding roundtrip and legacy block handling.
            var pblock = "[2026-01-02 03:04:05] C:\\work\\a.zip\n  结果: 失败\n  任务: 3F3BA47D-7F9A-4CA7-989B-7B94F00E0332 x\n  计时: 1\n  密码使用: 1\n  密码: ***\n  密码模式: restart\n  密码条目: 1\touter%09name\t0\t1\tp%25w%0Ad\t-\n  参数: --output=C:\\out\n  参数: --password=secret\n  输入: C:\\work\\a.zip\n";
            var pe = TaskLog.Parse(pblock);
            Check("tasklog password parse", pe.PasswordUsed && pe.Password == "***" && pe.PasswordMode == "restart" && pe.Passwords.Count == 1 && pe.Passwords[0].Name == "outer\tname" && pe.Passwords[0].Depth == 0 && pe.Passwords[0].Nested && pe.Passwords[0].Password == "p%w\nd" && pe.Passwords[0].Mode == "" && pe.Options.Count == 1 && pe.Options[0] == "--output=C:\\out");
            var ptext = TaskLog.ToText(null, pe);
            Check("tasklog password toText", ptext.Contains("  密码使用: 1\n") && ptext.Contains("  密码: ***\n") && ptext.Contains("  密码模式: restart\n") && ptext.Contains("  密码条目: 1\touter%09name\t0\t1\tp%25w%0Ad\t-\n") && !ptext.Contains("--password="));

            // Password display policy: unprotected vault matches show plaintext; protected or
            // ask/restart (sealed/legacy) records stay masked; English result notifications align.
            var clearBlock = "[2026-03-04 05:06:07] C:\\work\\clear.zip\n  结果: 成功\n  任务: 3F3BA47D-7F9A-4CA7-989B-7B94F00E0333 x\n  计时: 1\n  密码使用: 1\n  密码: BAKJ553\n  输入: C:\\work\\clear.zip\n";
            var clearEntry = TaskLog.Parse(clearBlock);
            var clearDisplay = TaskLog.ToText(null, clearEntry, null, true, false);
            var clearPipeline = new Settings.TaskPipeline(TaskLog.Parse(clearDisplay), 1);
            Check("password display unprotected plaintext",
                clearEntry.PasswordUsed && clearEntry.Password == "BAKJ553" && clearEntry.PasswordMode == ""
                && clearDisplay.Contains("  密码: BAKJ553\n") && clearPipeline.Summary.Contains("密码 BAKJ553"),
                clearDisplay + " | " + clearPipeline.Summary);
            var protectedDisplay = TaskLog.ToText(null, clearEntry, null, true, true);
            var protectedPipeline = new Settings.TaskPipeline(TaskLog.Parse(protectedDisplay), 1);
            Check("password display protected masks plaintext record",
                protectedDisplay.Contains("  密码: ***\n") && !protectedDisplay.Contains("BAKJ553")
                && protectedPipeline.Summary.Contains("密码 ***") && !protectedPipeline.Summary.Contains("BAKJ553"),
                protectedDisplay + " | " + protectedPipeline.Summary);
            var modeEntry = TaskLog.Parse(clearBlock.Replace("  密码: BAKJ553\n", "  密码: BAKJ553\n  密码模式: ask\n"));
            var modeDisplay = TaskLog.ToText(null, modeEntry, null, true, false);
            var modePipeline = new Settings.TaskPipeline(TaskLog.Parse(modeDisplay), 1);
            Check("password display ask/restart mode masks when unprotected",
                modeEntry.PasswordMode == "ask" && modeDisplay.Contains("  密码: ***\n")
                && !modeDisplay.Contains("BAKJ553") && modePipeline.Summary.Contains("密码 ***")
                && !modePipeline.Summary.Contains("BAKJ553"), modeDisplay + " | " + modePipeline.Summary);
            var usedOnly = TaskLog.Parse("[2026-03-04 05:06:07] C:\\work\\used.zip\n  结果: 成功\n  任务: 3F3BA47D-7F9A-4CA7-989B-7B94F00E0334 x\n  密码使用: 1\n  输入: C:\\work\\used.zip\n");
            Check("password display used-only masks",
                TaskLog.ToText(null, usedOnly, null, true, false).Contains("  密码: ***\n"));

            var plainRecord = new TaskLogEntry
            {
                Time = "2026-03-04 05:06:08", File = @"C:\work\plain553.zip", Action = "x", Result = "成功",
                Id = Guid.NewGuid().ToString().ToUpperInvariant()
            };
            plainRecord.Key = plainRecord.Id;
            TaskLogWriter.RecordPassword(plainRecord, "BAKJ553", false, null, null);
            var plainRaw = TaskLog.ToText(null, plainRecord);
            Check("tasklogwriter unprotected records plaintext like legacy",
                plainRecord.PasswordUsed && plainRecord.Password == "BAKJ553" && plainRecord.PasswordMode == ""
                && plainRecord.Passwords.Count == 0 && plainRaw.Contains("  密码: BAKJ553")
                && TaskLog.ToText(null, TaskLog.Parse(plainRaw), null, true, false).Contains("  密码: BAKJ553"),
                plainRaw);
            var legacyApiRecord = new TaskLogEntry
            {
                Time = "2026-03-04 05:06:08", File = @"C:\work\legacyapi553.zip", Action = "x", Result = "成功",
                Id = Guid.NewGuid().ToString().ToUpperInvariant()
            };
            TaskLogWriter.RecordPassword(legacyApiRecord, "BAKJ553", null, null);
            Check("tasklogwriter null-vault call records plaintext",
                legacyApiRecord.PasswordUsed && legacyApiRecord.Password == "BAKJ553"
                && legacyApiRecord.PasswordMode == "" && legacyApiRecord.Passwords.Count == 0);
            var newlineRecord = new TaskLogEntry
            {
                Time = "2026-03-04 05:06:09", File = @"C:\work\newline553.zip", Action = "x", Result = "成功",
                Id = Guid.NewGuid().ToString().ToUpperInvariant()
            };
            TaskLogWriter.RecordPassword(newlineRecord, "line1\nline2", false, null, null);
            Check("tasklogwriter unprotected multiline password masks",
                newlineRecord.PasswordUsed && newlineRecord.Password == "***"
                && TaskLog.ToText(null, newlineRecord, null, true, false).Contains("  密码: ***"));

            var policySalt = new byte[16];
            for (var i = 0; i < policySalt.Length; i++) policySalt[i] = (byte)(i * 11 + 5);
            var policyCred = PasswordVault.Derive("VaultPass123", policySalt);
            var policyVault = PasswordVault.Parse(PasswordVault.Seal("[password]\r\n1=BAKJ553\r\n", policyCred, "ask"));
            var protectedRecord = new TaskLogEntry
            {
                Time = "2026-03-04 05:06:10", File = @"C:\work\protected553.zip", Action = "x", Result = "成功",
                Id = Guid.NewGuid().ToString().ToUpperInvariant()
            };
            protectedRecord.Key = protectedRecord.Id;
            TaskLogWriter.RecordPassword(protectedRecord, "BAKJ553", true, policyVault, policyCred);
            var protectedRaw = TaskLog.ToText(null, protectedRecord);
            var protectedParsed = TaskLog.Parse(protectedRaw);
            var protectedRecordDisplay = TaskLog.ToText(null, protectedParsed, null, true, true);
            Check("tasklogwriter protected seals and display masks",
                !protectedRaw.Contains("BAKJ553") && protectedRecord.PasswordMode == "ask"
                && protectedRecord.Passwords.Count == 1
                && TaskLogWriter.RevealPassword(protectedParsed, "VaultPass123") == "BAKJ553"
                && Throws(() => TaskLogWriter.RevealPassword(protectedParsed, "wrong-password"))
                && protectedRecordDisplay.Contains("  密码: ***\n") && !protectedRecordDisplay.Contains("BAKJ553")
                && !protectedRecordDisplay.Contains("密码条目"), protectedRaw + " | " + protectedRecordDisplay);
            var plainParsed = TaskLog.Parse(plainRaw);
            Check("tasklogwriter plaintext record reveals only after current vault unlock",
                TaskLogWriter.RevealPassword(plainParsed, "VaultPass123", policyVault) == "BAKJ553"
                && Throws(() => TaskLogWriter.RevealPassword(plainParsed, "wrong-password", policyVault))
                && Throws(() => TaskLogWriter.RevealPassword(plainParsed, "VaultPass123", null)));
            var legacySealedBlock = PasswordVault.Seal("Legacy553", policyCred, "ask");
            var legacySealedData = string.Concat(Regex.Matches(legacySealedBlock, "^data\\d+=(.*)$", RegexOptions.Multiline)
                .Cast<Match>().Select(m => m.Groups[1].Value));
            var legacySealedEntry = new TaskLogEntry
            {
                Time = "2026-03-04 05:06:11", File = @"C:\work\legacy553.zip", Action = "x", Result = "成功",
                Id = Guid.NewGuid().ToString().ToUpperInvariant(), PasswordUsed = true,
                Password = legacySealedData, PasswordMode = "ask"
            };
            legacySealedEntry.Key = legacySealedEntry.Id;
            var legacySealedRaw = TaskLog.ToText(null, legacySealedEntry);
            Check("tasklogwriter legacy sealed record reveal and unprotected mask",
                TaskLogWriter.RevealPassword(TaskLog.Parse(legacySealedRaw), "VaultPass123") == "Legacy553"
                && TaskLog.ToText(null, legacySealedEntry, null, true, false).Contains("  密码: ***\n")
                && !TaskLog.ToText(null, legacySealedEntry, null, true, false).Contains("Legacy553"));

            var summaryLogs = new List<TaskLogEntry> { clearEntry };
            var summaryUnprotected = ArcFlow.Cli.Program.BuildSummaryText("ok", summaryLogs, false);
            var summaryProtected = ArcFlow.Cli.Program.BuildSummaryText("ok", summaryLogs, true);
            Check("result summary unprotected shows actual password",
                summaryUnprotected.Contains(ArcFlow.Core.UiText.T("密码：") + "BAKJ553")
                && !summaryUnprotected.Contains("密码：***"), summaryUnprotected);
            Check("result summary protected masks password",
                summaryProtected.Contains(ArcFlow.Core.UiText.T("密码：") + "***")
                && !summaryProtected.Contains("BAKJ553"), summaryProtected);
            ArcFlow.Core.UiText.SetCurrent("en");
            try
            {
                var enUnprotected = ArcFlow.Cli.Program.BuildSummaryText("ok", summaryLogs, false);
                var enProtected = ArcFlow.Cli.Program.BuildSummaryText("ok", summaryLogs, true);
                Check("result summary english password alignment",
                    enUnprotected.Contains("Password: BAKJ553") && enProtected.Contains("Password: ***")
                    && !enProtected.Contains("BAKJ553"), enUnprotected + " | " + enProtected);
                var enPipeline = new Settings.TaskPipeline(TaskLog.Parse(TaskLog.ToText(null, clearEntry, null, true, false)), 1);
                var enProtectedPipeline = new Settings.TaskPipeline(TaskLog.Parse(TaskLog.ToText(null, clearEntry, null, true, true)), 1);
                Check("pipeline english password alignment",
                    enPipeline.Summary.Contains("Password BAKJ553") && !enPipeline.Summary.Contains("密码")
                    && enProtectedPipeline.Summary.Contains("Password ***") && !enProtectedPipeline.Summary.Contains("BAKJ553"),
                    enPipeline.Summary + " | " + enProtectedPipeline.Summary);
            }
            finally { ArcFlow.Core.UiText.SetCurrent("zh-CN"); }

            var legacy = TaskLog.Parse("[2025-01-01 00:00:00] C:\\work\\old.zip\n  移动: C:\\work\\old\\a.txt\n  复制: …\\copy\\b.txt");
            Check("tasklog legacy parse", legacy.Id == "" && legacy.Action == "x" && legacy.Sources.Count == 1 && legacy.Sources[0] == "C:\\work\\old.zip" && legacy.Outputs.Count == 1 && legacy.Outputs[0] == "C:\\work\\copy\\b.txt" && legacy.Steps.Count == 2);

            // TaskLogWriter primary ArcFlow.log and legacy SmartZip.log compatibility.
            var tmpBase = Path.GetDirectoryName(TempPath("x"));
            var primaryDir = Path.Combine(tmpBase, "log-primary-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(primaryDir);
            var entryNew = TaskLog.Parse(block);
            TaskLogWriter.AppendEntry(primaryDir, 100, null, entryNew);
            Check("tasklog writer primary arcflow log", File.Exists(Path.Combine(primaryDir, "ArcFlow.log")) && !File.Exists(Path.Combine(primaryDir, "SmartZip.log")) && File.ReadAllText(Path.Combine(primaryDir, "ArcFlow.log"), Encoding.UTF8).Contains("===== ArcFlow log ====="));
            var legDir = Path.Combine(tmpBase, "log-legacy-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(legDir);
            File.WriteAllText(Path.Combine(legDir, "SmartZip.log"), block + "\n===== SmartZip log =====\n", new UTF8Encoding(false));
            TaskLogWriter.AppendEntry(legDir, 100, null, entryNew);
            var legText = File.ReadAllText(Path.Combine(legDir, "SmartZip.log"), Encoding.UTF8);
            Check("tasklog writer legacy log compatible", File.Exists(Path.Combine(legDir, "SmartZip.log")) && !File.Exists(Path.Combine(legDir, "ArcFlow.log")) && TaskLogWriter.SplitBlocks(legText).Length == 2 && legText.Contains("===== ArcFlow log ====="));
            var legacyBlock = File.ReadAllText(Path.Combine(FixtureDir, "fixtures", "tasklog-smartzip416.log"), Encoding.UTF8);
            Check("tasklog split legacy divider", TaskLogWriter.SplitBlocks(legacyBlock).Length == 1);
            try { Directory.Delete(primaryDir, true); } catch { }
            try { Directory.Delete(legDir, true); } catch { }
        }

        private static void TestConfigFreshParity()
        {
            var path = TempPath("fresh.ini");
            File.Delete(path);
            ConfigBootstrapper.LoadOrCreate(path, new ConfigOptions(Path.GetDirectoryName(path), true, 174, false));
            CompareFiles("config fresh parity with SmartZip 4.16", Path.Combine(FixtureDir, "SmartZip416-fresh.ini"), path, true);
            try { Directory.Delete(Path.GetDirectoryName(path), true); } catch { }
        }

        private static void TestConfigSmartZipAutoMigration()
        {
            var baseDir = Path.GetDirectoryName(TempPath("x"));
            var dir = Path.Combine(baseDir, "migrate-seed-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllText(Path.Combine(dir, "ArcFlow.ini"), "[set]\r\nzipDir=%ArcFlowDir%\\7-zip\r\nicon=\r\n", new UTF8Encoding(false));
                var legacyText = "[set]\r\nzipDir=%SmartZipDir%\\7-zip\r\nicon=%SmartZipDir%\\SmartZip.exe\r\nnesting=1\r\ncustomKey=oldValue\r\n\r\n[password]\r\n1=oldpass\r\n";
                File.WriteAllText(Path.Combine(dir, "SmartZip.ini"), legacyText, new UTF8Encoding(false));
                ConfigMigration.EnsureMigrated(dir, false);
                var path = PathUtil.ConfigPath(dir);
                Eq("config auto migrate seed path", Path.Combine(dir, "ArcFlow.ini"), path);
                var doc = IniDocument.Load(path);
                Eq("config auto migrate placeholder", "%ArcFlowDir%\\7-zip", doc.Get("set", "zipDir"));
                Eq("config auto migrate icon", "%ArcFlowDir%\\ArcFlow.exe", doc.Get("set", "icon"));
                Eq("config auto migrate custom key", "oldValue", doc.Get("set", "customKey"));
                Eq("config auto migrate password", "oldpass", doc.Get("password", "1"));
                Check("config auto migrate keeps legacy file", File.ReadAllText(Path.Combine(dir, "SmartZip.ini"), Encoding.UTF8) == legacyText);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }

            var dir2 = Path.Combine(baseDir, "migrate-default-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir2);
            try
            {
                var primary = Path.Combine(dir2, "ArcFlow.ini");
                ConfigBootstrapper.CreateDefaultDocument(primary, new ConfigOptions(dir2, true, 174, false)).Save();
                File.WriteAllText(Path.Combine(dir2, "SmartZip.ini"), "[set]\r\nzipDir=%SmartZipDir%\\7-zip\r\ncustomKey=legacyFull\r\n", new UTF8Encoding(false));
                ConfigMigration.EnsureMigrated(dir2, false);
                var path = PathUtil.ConfigPath(dir2);
                Eq("config auto migrate full default path", primary, path);
                Eq("config auto migrate full default key", "legacyFull", IniDocument.Load(path).Get("set", "customKey"));
            }
            finally { try { Directory.Delete(dir2, true); } catch { } }

            var dir3 = Path.Combine(baseDir, "migrate-custom-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir3);
            try
            {
                var primary = Path.Combine(dir3, "ArcFlow.ini");
                var doc = ConfigBootstrapper.CreateDefaultDocument(primary, new ConfigOptions(dir3, true, 174, false));
                doc.Set("set", "customKey", "keepMe");
                doc.Save();
                File.WriteAllText(Path.Combine(dir3, "SmartZip.ini"), "[set]\r\nzipDir=%SmartZipDir%\\7-zip\r\ncustomKey=legacyShouldNotWin\r\n", new UTF8Encoding(false));
                ConfigMigration.EnsureMigrated(dir3, false);
                var path = PathUtil.ConfigPath(dir3);
                Eq("config auto migrate keeps custom ArcFlow", "keepMe", IniDocument.Load(path).Get("set", "customKey"));
            }
            finally { try { Directory.Delete(dir3, true); } catch { } }
        }

        private static void TestConfigLegacyMigrationParity()
        {
            var path = TempPath("legacy.ini");
            File.Copy(Path.Combine(FixtureDir, "SmartZip416-legacy-input.ini"), path, true);
            ConfigBootstrapper.LoadOrCreate(path, new ConfigOptions(Path.GetDirectoryName(path), true, 174, false));
            CompareFiles("config legacy migration parity with SmartZip 4.16", Path.Combine(FixtureDir, "SmartZip416-legacy-expected.ini"), path, true);
            var doc = IniDocument.Load(path);
            Eq("legacy custom key preserved", "keepme", doc.Get("set", "customKey"));
            Eq("legacy renameExt cleared", "", doc.Get("renameExt", "1"));
            Eq("legacy passFiles migrated", @"C:\Vaults\pass.txt", doc.Get("passFiles", "1"));
            Eq("legacy watchDirs migrated", @"C:\WatchDir", doc.Get("watchDirs", "1"));
            Eq("legacy version updated", "174", doc.Get("temp", "version"));
            try { Directory.Delete(Path.GetDirectoryName(path), true); } catch { }
        }
    }
}
