using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ArcFlow.Core.Config;
using ArcFlow.Core.Util;

namespace ArcFlow.Tests
{
    internal static class Program
    {
        private static int failures;

        private static void Check(string name, bool ok, string detail = "")
        {
            Console.WriteLine((ok ? "PASS " : "FAIL ") + name + (detail.Length > 0 ? " | " + detail : ""));
            if (!ok) failures++;
        }

        private static void Eq<T>(string name, T expected, T actual)
        {
            Check(name, EqualityComparer<T>.Default.Equals(expected, actual), "expected=[" + expected + "] actual=[" + actual + "]");
        }

        private static string FixtureDir
        {
            get { return Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "tests")); }
        }

        private static string TempPath(string name)
        {
            var dir = Path.Combine(Path.GetTempPath(), "arcflow-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, name);
        }

        private static int Main()
        {
            TestPathUtil();
            TestIniDocument();
            TestConfigFreshParity();
            TestConfigLegacyMigrationParity();
            Console.WriteLine(failures == 0 ? "ALL PASS" : ("FAILURES=" + failures));
            return failures == 0 ? 0 : 1;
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
            Eq("relative smartzipdir", @"C:\Apps\ArcFlow\7-zip", PathUtil.RelativePath("%SmartZipDir%\\7-zip", appDir));
            Eq("relative unc", @"\\nas\share\p.txt", PathUtil.RelativePath("\\\\nas\\share\\p.txt", appDir));
            Eq("relative abs", @"D:\x\a.txt", PathUtil.RelativePath("D:\\x\\a.txt", appDir));
            Eq("relative empty", "", PathUtil.RelativePath(" \t\u3000", appDir));
            Environment.SetEnvironmentVariable("ARCFLOW_TEST_ENV", null);
        }

        private static void TestIniDocument()
        {
            var path = TempPath("SmartZip.ini");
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

        private static void TestConfigFreshParity()
        {
            var path = TempPath("fresh.ini");
            File.Delete(path);
            ConfigBootstrapper.LoadOrCreate(path, new ConfigOptions(@"C:\Apps\ArcFlow", true, 174));
            CompareFiles("config fresh parity with SmartZip 4.16", Path.Combine(FixtureDir, "SmartZip416-fresh.ini"), path, true);
            try { Directory.Delete(Path.GetDirectoryName(path), true); } catch { }
        }

        private static void TestConfigLegacyMigrationParity()
        {
            var path = TempPath("legacy.ini");
            File.Copy(Path.Combine(FixtureDir, "SmartZip416-legacy-input.ini"), path, true);
            ConfigBootstrapper.LoadOrCreate(path, new ConfigOptions(@"C:\Apps\ArcFlow", true, 174));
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

