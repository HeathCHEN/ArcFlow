using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ArcFlow.Core.Archives;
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
            TestEmbeddedArchive();
            TestEmbeddedSplitAndTail();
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

