using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Watch;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        private static void TestCliCoverageRepairs()
        {
            var root = Path.GetDirectoryName(TempPath("cli-coverage"));
            try
            {
                var fx = Path.Combine(FixtureDir, "fixtures");
                var iniPath = Path.Combine(cliSandbox, "ArcFlow.ini");
                var savedIni = File.ReadAllText(iniPath, Encoding.UTF8);
                try
                {
                    // 1. embeddedAuto=0 vs --as-ext=zip on polyglot.zip.mp4
                    var embDir = Directory.CreateDirectory(Path.Combine(root, "emb")).FullName;
                    var embOut = Directory.CreateDirectory(Path.Combine(root, "emb-out")).FullName;
                    var poly = Path.Combine(embDir, "polyglot.zip.mp4");
                    var sample = Path.Combine(embDir, "sample.zip");
                    File.Copy(Path.Combine(fx, "polyglot.zip.mp4"), poly);
                    File.Copy(Path.Combine(fx, "sample.zip"), sample);
                    var embIni = IniDocument.FromText(iniPath, savedIni);
                    embIni.Set("set", "embeddedAuto", "0");
                    File.WriteAllText(iniPath, embIni.ToText(), new UTF8Encoding(false));

                    var rReject = RunCli("x", "--output=" + embOut, "--notify=off", "--open-folder=off", poly);
                    Check("cli embeddedAuto=0 rejects polyglot without output",
                        rReject.Exit != 0 && Directory.GetFileSystemEntries(embOut).Length == 0, "exit=" + rReject.Exit + " err=" + rReject.Err);

                    var renamed = Path.Combine(embDir, "renamed.mp4");
                    File.Copy(Path.Combine(fx, "sample.zip"), renamed);
                    var rKnownReject = RunCli("x", "--output=" + embOut, "--notify=off", "--open-folder=off", renamed);
                    Check("cli embeddedAuto=0 rejects renamed archive without as-ext",
                        rKnownReject.Exit != 0 && Directory.GetFileSystemEntries(embOut).Length == 0,
                        "exit=" + rKnownReject.Exit + " err=" + rKnownReject.Err);

                    var rAsExt = RunCli("x", "--as-ext=zip", "--output=" + embOut, "--notify=off", "--open-folder=off", renamed);
                    Check("cli --as-ext=zip extracts renamed archive even when embeddedAuto=0",
                        rAsExt.Exit == 0 && File.Exists(Path.Combine(embOut, "a.txt")), "exit=" + rAsExt.Exit + " err=" + rAsExt.Err);

                    var knownOut = Directory.CreateDirectory(Path.Combine(root, "emb-known-out")).FullName;
                    var rKnown = RunCli("x", "--output=" + knownOut, "--notify=off", "--open-folder=off", sample);
                    Check("cli embeddedAuto=0 still extracts normal zip",
                        rKnown.Exit == 0 && File.Exists(Path.Combine(knownOut, "a.txt")));

                    File.WriteAllText(iniPath, savedIni, new UTF8Encoding(false));

                    // 2. Mixed batch: valid zip + incomplete split -> exit 1, partial, valid extracted, split blocked.
                    var mixDir = Directory.CreateDirectory(Path.Combine(root, "mix")).FullName;
                    var mixOut = Directory.CreateDirectory(Path.Combine(root, "mix-out")).FullName;
                    var mixZip = Path.Combine(mixDir, "good.zip");
                    var mixSplit = Path.Combine(mixDir, "num.7z.001");
                    var mixRes = Path.Combine(root, "mix-result.json");
                    File.Copy(Path.Combine(fx, "sample.zip"), mixZip);
                    File.Copy(Path.Combine(fx, "split", "num.7z.001"), mixSplit);
                    var rMix = RunCli("x", "--output=" + mixOut, "--result=" + mixRes, mixZip, mixSplit);
                    Check("cli mixed batch returns partial and extracts valid archive",
                        rMix.Exit == 1 && rMix.Out.Contains("\"status\":\"partial\"")
                        && File.Exists(Path.Combine(mixOut, "a.txt")) && File.Exists(mixZip) && File.Exists(mixSplit),
                        "exit=" + rMix.Exit + " out=" + rMix.Out);

                    // 3. 10-layer nested ZIP hits 8-layer cap and preserves deepest unextracted archive.
                    var chainDir = Directory.CreateDirectory(Path.Combine(root, "chain")).FullName;
                    var chainOut = Directory.CreateDirectory(Path.Combine(root, "chain-out")).FullName;
                    var current = Path.Combine(chainDir, "leaf.txt");
                    File.WriteAllText(current, "deep-end");
                    for (var i = 10; i >= 1; i--)
                    {
                        var next = Path.Combine(chainDir, "l" + i + ".zip");
                        using (var z = ZipFile.Open(next, ZipArchiveMode.Create))
                            z.CreateEntryFromFile(current, Path.GetFileName(current));
                        current = next;
                    }
                    var rChain = RunCli("x", "--nested=single", "--output=" + chainOut, "--notify=off", "--open-folder=off", current);
                    Check("cli 10-layer nested zip stops at 8-layer cap",
                        rChain.Exit != 0 && File.Exists(current),
                        "exit=" + rChain.Exit + " err=" + rChain.Err);

                    // 4. --fallback=none fails cleanly on corrupt archive.
                    var corrupt = Path.Combine(root, "bad.zip");
                    File.WriteAllBytes(corrupt, Encoding.ASCII.GetBytes("not really a zip archive payload"));
                    var badOut = Directory.CreateDirectory(Path.Combine(root, "bad-out")).FullName;
                    var rBad = RunCli("x", "--fallback=none", "--output=" + badOut, "--notify=off", "--open-folder=off", corrupt);
                    Check("cli fallback=none fails cleanly on corrupt archive",
                        rBad.Exit != 0 && Directory.GetFileSystemEntries(badOut).Length == 0);

                    // 5. Implicit x command & -- separator.
                    var impOut = Directory.CreateDirectory(Path.Combine(root, "imp-out")).FullName;
                    var rImp = RunCli("--output=" + impOut, "--notify=off", "--open-folder=off", sample);
                    Check("cli implicit x command extracts",
                        rImp.Exit == 0 && File.Exists(Path.Combine(impOut, "a.txt")));

                    var dashDir = Directory.CreateDirectory(Path.Combine(root, "dash")).FullName;
                    var dashOut = Directory.CreateDirectory(Path.Combine(root, "dash-out")).FullName;
                    var dashFile = Path.Combine(dashDir, "--weird.zip");
                    File.Copy(Path.Combine(fx, "sample.zip"), dashFile);
                    var rDash = RunCli("x", "--output=" + dashOut, "--notify=off", "--open-folder=off", "--", dashFile);
                    Check("cli double-dash extracts dash-prefixed filename",
                        rDash.Exit == 0 && File.Exists(Path.Combine(dashOut, "a.txt")));

                    // 6. Password redaction in stderr on bad invocation.
                    var rRedact = RunCli("x", sample, "--password=DoNotEchoMe999");
                    Check("cli stderr redacts password value",
                        rRedact.Exit == 2 && !rRedact.Err.Contains("DoNotEchoMe999") && !rRedact.Out.Contains("DoNotEchoMe999"),
                        "err=" + rRedact.Err);

                    // 7. Compression CLI matrix.
                    var compSrc = Directory.CreateDirectory(Path.Combine(root, "comp-src")).FullName;
                    var compSrc2 = Directory.CreateDirectory(Path.Combine(root, "comp-src2")).FullName;
                    var compOut = Directory.CreateDirectory(Path.Combine(root, "comp-out")).FullName;
                    var tarOut = Directory.CreateDirectory(Path.Combine(root, "tar-out")).FullName;
                    File.WriteAllText(Path.Combine(compSrc, "hello.txt"), "hello-tar");
                    File.WriteAllText(Path.Combine(compSrc, "skip.tmp"), "skip-me");
                    File.WriteAllText(Path.Combine(compSrc2, "two.txt"), "two");

                    var rTar = RunCli("a", "--format=tar", "--name=pkg", "--output=" + compOut, "--notify=off", compSrc);
                    var tarFile = Path.Combine(compOut, "pkg.tar");
                    var rTarX = RunCli("x", "--output=" + tarOut, "--notify=off", "--open-folder=off", tarFile);
                    Check("cli tar compress and extract round-trip",
                        rTar.Exit == 0 && File.Exists(tarFile) && rTarX.Exit == 0 && File.Exists(Path.Combine(tarOut, "hello.txt")));

                    Check("cli tar rejects level", RunCli("a", "--format=tar", "--level=5", "--output=" + compOut, compSrc).Exit == 2);
                    Check("cli tar rejects password", RunCli("a", "--format=tar", "--password=pw", "--output=" + compOut, compSrc).Exit == 2);
                    Check("cli tar rejects threads", RunCli("a", "--format=tar", "--threads=2", "--output=" + compOut, compSrc).Exit == 2);
                    Check("cli multi-folder rejects --name", RunCli("a", "--name=dup", "--output=" + compOut, compSrc, compSrc2).Exit == 2);

                    var existingRes = Path.Combine(root, "existing.json");
                    File.WriteAllText(existingRes, "{}");
                    Check("cli a rejects existing result json", RunCli("a", "--result=" + existingRes, "--output=" + compOut, compSrc).Exit == 2);
                    Check("cli a rejects missing result parent", RunCli("a", "--result=" + Path.Combine(root, "no-dir", "r.json"), "--output=" + compOut, compSrc).Exit == 2);

                    var rSolid = RunCli("a", "--format=7z", "--solid=on", "--method=lzma2", "--threads=1", "--name=s7", "--output=" + compOut, "--notify=off", compSrc);
                    Check("cli 7z solid lzma2 threads=1 succeeds", rSolid.Exit == 0 && File.Exists(Path.Combine(compOut, "s7.7z")));

                    var rDup1 = RunCli("a", "--format=zip", "--name=dup", "--output=" + compOut, "--notify=off", compSrc);
                    var rDup2 = RunCli("a", "--format=zip", "--name=dup", "--output=" + compOut, "--notify=off", compSrc);
                    Check("cli duplicate archive output numbers _1",
                        rDup1.Exit == 0 && rDup2.Exit == 0
                        && File.Exists(Path.Combine(compOut, "dup.zip"))
                        && File.Exists(Path.Combine(compOut, "dup_1.zip")));

                    // compressExclude INI section composes with --exclude-ext.
                    var exIni = IniDocument.FromText(iniPath, savedIni);
                    exIni.Set("compressExclude", "1", "*.tmp");
                    File.WriteAllText(iniPath, exIni.ToText(), new UTF8Encoding(false));
                    File.WriteAllText(Path.Combine(compSrc, "skip.log"), "skip-log");
                    var rEx = RunCli("a", "--format=zip", "--name=excl", "--exclude-ext=log", "--output=" + compOut, "--notify=off", compSrc);
                    var rExList = RunCli("list", Path.Combine(compOut, "excl.zip"));
                    Check("cli compressExclude ini composes with --exclude-ext",
                        rEx.Exit == 0 && rExList.Exit == 0 && rExList.Out.Contains("hello.txt")
                        && !rExList.Out.Contains("skip.tmp") && !rExList.Out.Contains("skip.log"),
                        "list=" + rExList.Out);
                    File.WriteAllText(iniPath, savedIni, new UTF8Encoding(false));

                    // 8. detect advanced cases: directory, orphan .z01, rar5 renamed .r32, precheck conflicts, encoding.
                    var rDetDir = RunCli("detect", compSrc);
                    Check("cli detect directory returns exit 1 and isDirectory",
                        rDetDir.Exit == 1 && rDetDir.Out.Contains("\"isDirectory\":true") && rDetDir.Out.Contains("仅支持检测文件路径"));

                    var orphanZ01 = Path.Combine(root, "orphan.z01");
                    File.WriteAllBytes(orphanZ01, new byte[] { 0x50, 0x4B, 0x07, 0x08, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20 });
                    var rDetZ01 = RunCli("detect", orphanZ01);
                    Check("cli detect orphan z01 reports missing main volume",
                        rDetZ01.Exit == 1 && rDetZ01.Out.Contains("\"status\":\"partial\"")
                        && rDetZ01.Out.Contains("\"kind\":\"zip-split\"") && rDetZ01.Out.Contains("\"firstExists\":false"),
                        "exit=" + rDetZ01.Exit + " out=" + rDetZ01.Out);

                    var rDetR32 = RunCli("detect", Path.Combine(fx, "sample-rar5.r32"));
                    Check("cli detect rar5 renamed .r32 flags extensionMismatch",
                        rDetR32.Exit == 0 && rDetR32.Out.Contains("\"renamed\":true") && rDetR32.Out.Contains("\"extensionMismatch\":true"));

                    var preDir = Directory.CreateDirectory(Path.Combine(root, "det-pre")).FullName;
                    File.WriteAllText(Path.Combine(preDir, "a.txt"), "existing");
                    var rDetPre = RunCli("detect", "--precheck=on", "--precheck-dir=" + preDir, sample);
                    Check("cli detect precheck counts existing conflict",
                        rDetPre.Exit == 0 && System.Text.RegularExpressions.Regex.IsMatch(rDetPre.Out, "\"conflicts\":[1-9]"),
                        "out=" + rDetPre.Out);

                    var rDetEnc = RunCli("detect", "--encoding=on", Path.Combine(fx, "mojibake.zip"));
                    Check("cli detect encoding=on inspects mojibake zip",
                        rDetEnc.Exit == 0 && rDetEnc.Out.Contains("\"checked\":true"));

                    // 9. list edge cases: secret-header.7z locked/wrong/right, 0-byte split volume, incomplete split.
                    var secHeader = Path.Combine(fx, "secret-header.7z");
                    Check("cli list header-encrypted without password fails", RunCli("list", secHeader).Exit == 1);
                    Check("cli list header-encrypted wrong password fails", RunCli("list", "--password=wrong", secHeader).Exit == 1);
                    var rListOk = RunCli("list", "--password=ArcFlowPass!", secHeader);
                    Check("cli list header-encrypted right password succeeds", rListOk.Exit == 0 && rListOk.Out.Contains("a.txt"));

                    var zeroSplitDir = Directory.CreateDirectory(Path.Combine(root, "zero-split")).FullName;
                    File.Copy(Path.Combine(fx, "split", "num.7z.001"), Path.Combine(zeroSplitDir, "num.7z.001"));
                    File.WriteAllBytes(Path.Combine(zeroSplitDir, "num.7z.002"), new byte[0]);
                    var rZeroList = RunCli("list", Path.Combine(zeroSplitDir, "num.7z.001"));
                    Check("cli list zero-byte split volume reports error",
                        rZeroList.Exit == 1 && rZeroList.Out.Contains("分卷为空"));

                    var rIncList = RunCli("list", mixSplit);
                    Check("cli list incomplete split volume fails", rIncList.Exit == 1);

                    // 10. o command rejects --result/--notify/--open-folder on archive file.
                    var oRes = Path.Combine(root, "o-res.json");
                    Check("cli o rejects --result on archive", RunCli("o", "--result=" + oRes, sample).Exit == 2);
                    Check("cli o rejects --notify on archive", RunCli("o", "--notify=off", sample).Exit == 2);
                    Check("cli o rejects --open-folder on archive", RunCli("o", "--open-folder=off", sample).Exit == 2);

                    // 11. WatchServiceCore engine integration: copyTo=1 + embeddedAuto=1, and watchAuto=0 prompt-only.
                    var wRoot = Directory.CreateDirectory(Path.Combine(root, "w-eng")).FullName;
                    var wCopy = Directory.CreateDirectory(Path.Combine(root, "w-copy")).FullName;
                    var wData = Directory.CreateDirectory(Path.Combine(root, "w-data")).FullName;
                    var wPoly = Path.Combine(wRoot, "hidden.zip");
                    File.Copy(Path.Combine(fx, "polyglot.zip.mp4"), wPoly);
                    var wCfg = new ConfigSnapshot("", wData,
                        "[set]\r\nzipDir=" + Path.GetDirectoryName(selectedEngine)
                        + "\r\nwatchEnabled=1\r\nwatchAuto=1\r\nwatchSilent=1\r\nwatchNotifyEnabled=0\r\n"
                        + "embeddedAuto=1\r\ncopyTo=1\r\ncopyToDir=" + wCopy
                        + "\r\ndelSource=0\r\ndelWhenHasPass=0\r\ndelAfterCopy=0\r\ndelIntermediate=1\r\n"
                        + "winrarFallback=0\r\nbsdtarFallback=0\r\nwatchStable=3\r\n[watchDirs]\r\n1=" + wRoot + "\r\n");
                    var wCore = new WatchServiceCore(wCfg, wData, null);
                    var now = DateTime.Now;
                    var wScan1 = wCore.ScanOnce(now);
                    var wScan2 = wCore.ScanOnce(now.AddSeconds(5));
                    var processed = wScan1.Processed.Concat(wScan2.Processed).ToList();
                    Check("watch engine extracts embedded polyglot and copies output",
                        processed.Contains(wPoly) && File.Exists(Path.Combine(wCopy, "a.txt")),
                        "processed=" + string.Join("|", processed.ToArray()) + " failed=" + string.Join("|", wScan1.Failed.Concat(wScan2.Failed).ToArray()) + " pending=" + string.Join("|", wScan1.Pending.Concat(wScan2.Pending).ToArray()));

                    var pRoot = Directory.CreateDirectory(Path.Combine(root, "w-prompt")).FullName;
                    var pData = Directory.CreateDirectory(Path.Combine(root, "w-prompt-data")).FullName;
                    var pZip = Path.Combine(pRoot, "prompt.zip");
                    File.Copy(Path.Combine(fx, "sample.zip"), pZip);
                    var pCfg = new ConfigSnapshot("", pData,
                        "[set]\r\nzipDir=" + Path.GetDirectoryName(selectedEngine)
                        + "\r\nwatchEnabled=1\r\nwatchAuto=0\r\nwatchNotifyEnabled=0\r\n"
                        + "delSource=0\r\ndelWhenHasPass=0\r\ndelAfterCopy=0\r\nwatchStable=3\r\n[watchDirs]\r\n1=" + pRoot + "\r\n");
                    var pCore = new WatchServiceCore(pCfg, pData, null);
                    var pScan1 = pCore.ScanOnce(now);
                    var pScan2 = pCore.ScanOnce(now.AddSeconds(5));
                    var prompted = pScan1.Prompted.Concat(pScan2.Prompted).ToList();
                    Check("watch engine prompt-only mode notifies without extracting",
                        prompted.Contains(pZip) && !File.Exists(Path.Combine(pRoot, "a.txt")),
                        "prompted=" + string.Join("|", prompted.ToArray()) + " dirs=" + string.Join("|", pCore.WatchDirs.ToArray()) + " extracted=" + File.Exists(Path.Combine(pRoot, "a.txt")));
                }
                finally
                {
                    File.WriteAllText(iniPath, savedIni, new UTF8Encoding(false));
                }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        }
    }
}
