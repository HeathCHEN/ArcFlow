using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using ArcFlow.Core.Cache;
using ArcFlow.Core.Config;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Util;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateHardLinkW(string linkFileName, string existingFileName, IntPtr securityAttributes);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateSymbolicLinkW(string symlinkFileName, string targetFileName, uint flags);

        private sealed class ToolRunResult
        {
            public int ExitCode;
            public string Output = "";
            public string Error = "";
        }

        private static ToolRunResult RunTool(string exe, string args, string cwd)
        {
            var result = new ToolRunResult();
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) { result.ExitCode = -1; result.Error = "missing tool"; return result; }
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exe, Arguments = args, WorkingDirectory = cwd ?? "",
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                };
                using (var process = new Process { StartInfo = psi })
                {
                    process.Start();
                    process.StandardInput.Close();
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(60000))
                    {
                        try { process.Kill(); } catch { }
                        process.WaitForExit(5000);
                    }
                    result.ExitCode = process.HasExited ? process.ExitCode : -1;
                    try { result.Output = stdout.Result; } catch { }
                    try { result.Error = stderr.Result; } catch { }
                }
            }
            catch (Exception ex) { result.ExitCode = -1; result.Error = ex.Message; }
            return result;
        }

        private static string FindProgramTool(string name)
        {
            foreach (var root in new[]
            {
                Environment.GetEnvironmentVariable("ProgramFiles"),
                Environment.GetEnvironmentVariable("ProgramFiles(x86)")
            })
            {
                if (string.IsNullOrEmpty(root)) continue;
                var path = Path.Combine(root, "WinRAR", name);
                if (File.Exists(path)) return path;
            }
            return "";
        }

        private static string FindSystemTar()
        {
            var root = Environment.GetEnvironmentVariable("SystemRoot");
            if (string.IsNullOrEmpty(root)) return "";
            var path = Path.Combine(root, "System32", "tar.exe");
            return File.Exists(path) ? path : "";
        }

        private static string CopyToolToDir(string source, string dir)
        {
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, Path.GetFileName(source));
            if (!File.Exists(target)) File.Copy(source, target);
            return target;
        }

        private static string TempRootDir()
        {
            var dir = Path.GetDirectoryName(TempPath("probe"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void RemoveTempRoot(string root)
        {
            try { OutputCommit.Clean(root); } catch { }
        }

        private static string FindFileRecursive(string dir, string name)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return "";
            try
            {
                foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                    if (string.Equals(Path.GetFileName(file), name, StringComparison.OrdinalIgnoreCase)) return file;
            }
            catch { }
            return "";
        }

        private static ConfigSnapshot FallbackConfig(string dir, string extra)
        {
            var ini = "[set]\r\npassProbeEnabled=1\r\npassProbe=1\r\npassProbeThreads=0\r\n"
                + "winrarFallback=1\r\nbsdtarFallback=1\r\nextractPrecheck=0\r\n" + (extra ?? "");
            return new ConfigSnapshot(Path.Combine(dir, "ArcFlow.ini"), dir, ini);
        }

        private static FallbackResult TryFallback(FallbackRequest request)
        {
            if (request.Run == null) request.Run = SevenZipRunner.RunEngine;
            return FallbackExtraction.TryRun(request);
        }

        private static FallbackRequest MakeFallbackRequest(ConfigSnapshot config, string archive, string root, string mode)
        {
            return new FallbackRequest
            {
                Config = config, Archive = archive, Root = root, Mode = mode,
                Run = SevenZipRunner.RunEngine, UseProbeCache = false
            };
        }

        private static string PasswordArg(string args)
        {
            var m = System.Text.RegularExpressions.Regex.Match(args ?? "", "\"-p([^\"]*)\"");
            return m.Success ? m.Groups[1].Value : "";
        }

        // ===== 纯逻辑与桩测试（不需要外部工具） =====
        private static void TestFallbackUnit()
        {
            // 失败原因归类（旧版顺序：密码错误优先于缺卷/损坏）。
            string reason;
            Eq("fb classify wrong password zs", FailureKind.WrongPassword, FailureClassifier.ClassifyText("ERROR: Wrong password : secret.txt", out reason));
            Check("fb classify wrong password text", reason == "密码错误或压缩包已加密");
            Eq("fb classify truncated", FailureKind.Truncated, FailureClassifier.ClassifyText("ERROR: Unexpected end of archive", out reason));
            Check("fb classify truncated text", reason.Contains("缺少后续分卷"));
            Eq("fb classify unsupported", FailureKind.UnsupportedFormat, FailureClassifier.ClassifyText("ERROR: Cannot open the file as archive", out reason));
            Check("fb classify unsupported text", reason.Contains("无法读取压缩包"));
            Eq("fb classify crc", FailureKind.Crc, FailureClassifier.ClassifyText("ERROR: CRC Failed : a.txt", out reason));
            Check("fb classify crc text", reason.Contains("CRC 校验失败"));
            Eq("fb classify permission", FailureKind.Permission, FailureClassifier.ClassifyText("Access is denied", out reason));
            Eq("fb unrar wrong code", FailureKind.WrongPassword, FailureClassifier.ClassifyUnrar("Incorrect password for a.rar", 11, out reason));
            Eq("fb winrar wrong code", FailureKind.WrongPassword, FailureClassifier.ClassifyWinRar("", 11, out reason));
            Eq("fb winrar crc code", FailureKind.Crc, FailureClassifier.ClassifyWinRar("", 3, out reason));
            Eq("fb winrar permission code", FailureKind.Permission, FailureClassifier.ClassifyWinRar("", 5, out reason));
            Eq("fb bsdtar wrong phrase", FailureKind.WrongPassword, FailureClassifier.ClassifyBsdtar("Incorrect passphrase", 1, out reason));
            Eq("fb bsdtar format", FailureKind.UnsupportedFormat, FailureClassifier.ClassifyBsdtar("Unrecognized archive format", 1, out reason));
            Eq("fb combine keeps primary non-rar", "密码错误或压缩包已加密",
                FailureClassifier.Combine("密码错误或压缩包已加密", "未找到 bsdtar", FailureKind.MissingEngine, false));
            Eq("fb combine link wins", "链接拒绝",
                FailureClassifier.Combine("密码错误或压缩包已加密", "链接拒绝", FailureKind.LinkRejected, false));
            Eq("fb combine rar uses fallback", "已识别为 RAR5 加密头，但没有可用密码",
                FailureClassifier.Combine("密码错误或压缩包已加密", "已识别为 RAR5 加密头，但没有可用密码", FailureKind.NoPassword, true));

            // 链接列表识别与空字段回归。
            Check("fb 7z links empty fields false",
                !ArchiveLinkGuard.Contains7zLinks("Path = a.txt\nSymbolic Link = \nHard Link = \nCopy Link = \nAttributes = A\n"));
            Check("fb 7z links symbolic true", ArchiveLinkGuard.Contains7zLinks("Symbolic Link = a.txt\n"));
            Check("fb 7z links hard true", ArchiveLinkGuard.Contains7zLinks("Hard Link = src/a.txt\n"));
            Check("fb 7z links characteristic true", ArchiveLinkGuard.Contains7zLinks("Characteristics = CRC Time:M Link:WinSymLink\n"));
            Check("fb unrar links windows symlink true", ArchiveLinkGuard.ContainsUnrarLinks("        Type: Windows symbolic link\n"));
            Check("fb unrar links hard true", ArchiveLinkGuard.ContainsUnrarLinks("        Type: Hard Link\n"));
            Check("fb unrar filename not link", !ArchiveLinkGuard.ContainsUnrarLinks("        Type: File\n        Name: symbolic link.txt\n"));
            Check("fb bsdtar links mode", ArchiveLinkGuard.ContainsBsdtarLinks("lrw-rw-rw- 0 0 0 0 x link.txt -> a.txt\n")
                && ArchiveLinkGuard.ContainsBsdtarLinks("hrw-rw-rw- 0 0 0 0 x hard.txt link to a.txt\n")
                && !ArchiveLinkGuard.ContainsBsdtarLinks("-rw-rw-rw- 0 0 0 7 x a.txt\ndrwxrwxrwx 0 0 0 0 x dir/\n"));

            // 候选密码装配：primary / extra 分离，保持去重和顺序。
            var root = TempRootDir();
            try
            {
                File.WriteAllText(Path.Combine(root, "dict.txt"), "gamma\r\nalpha\r\ndelta\r\n", new UTF8Encoding(false));
                var config = new ConfigSnapshot(Path.Combine(root, "ArcFlow.ini"), root,
                    "[set]\r\npassProbeEnabled=1\r\npassDictFile=dict.txt\r\n"
                    + "[password]\r\n1=alpha\r\n2=beta\r\n[temp]\r\nlastPass=beta\r\n");
                var session = PasswordSession.Create(config, "cmd");
                Check("fb session candidate order", session.Candidates.SequenceEqual(new[] { "cmd", "beta", "alpha", "gamma", "delta" }),
                    string.Join("|", session.Candidates.ToArray()));
                Check("fb session primary split", session.PrimaryCandidates.SequenceEqual(new[] { "cmd", "beta", "alpha" }),
                    string.Join("|", session.PrimaryCandidates.ToArray()));
                Check("fb session extra split", session.ExtraCandidates.SequenceEqual(new[] { "gamma", "delta" }),
                    string.Join("|", session.ExtraCandidates.ToArray()));
                Check("fb probe limit off", PasswordProbe.ProbeLimit(new ConfigSnapshot("", root, "[set]\r\npassProbe=0\r\n"), false) == 1);
                Check("fb probe limit threads clamp", PasswordProbe.ProbeLimit(new ConfigSnapshot("", root, "[set]\r\npassProbe=1\r\npassProbeThreads=99\r\n"), false) == 16);
                Check("fb probe limit serial", PasswordProbe.ProbeLimit(new ConfigSnapshot("", root, "[set]\r\npassProbe=1\r\npassProbeThreads=8\r\n"), true) == 1);

                // 并发探测：主候选优先，命中后取消其余任务，进度/步骤不含密码。
                var archive = Path.Combine(root, "probe.zip");
                File.WriteAllBytes(archive, new byte[] { 0x50, 0x4B, 0x05, 0x06 });
                var steps = new List<string>();
                var progress = new List<PasswordProbeProgress>();
                var active = 0;
                var maxActive = 0;
                var startOrder = new List<string>();
                var gate = new object();
                EngineRun stub = (exe, args, cancel) =>
                {
                    var cand = PasswordArg(args);
                    lock (gate) startOrder.Add(cand);
                    var now = Interlocked.Increment(ref active);
                    lock (gate) { if (now > maxActive) maxActive = now; }
                    var waited = 0;
                    while (waited < (cand == "hit" ? 80 : 250))
                    {
                        if (cancel != null && cancel()) break;
                        Thread.Sleep(10);
                        waited += 10;
                    }
                    Interlocked.Decrement(ref active);
                    if (cand == "hit")
                        return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Everything is Ok" };
                    return new SevenZipRunResult { Started = true, ExitCode = 2, Output = "ERROR: Wrong password : x" };
                };
                var probe = PasswordProbe.Run(new PasswordProbeRequest
                {
                    SevenZipExe = "stub7z", Archive = archive, Primary = new List<string> { "slow1", "slow2", "hit", "slow3" },
                    Run = stub, MaxThreads = 4, UseProbeCache = false,
                    AddStep = steps.Add, Progress = progress.Add
                });
                Check("fb probe concurrent hit", probe.Password == "hit" && probe.Tried >= 1 && maxActive >= 2 && probe.Failure == FailureKind.None,
                    "password=" + probe.Password + " tried=" + probe.Tried + " max=" + maxActive);
                Check("fb probe progress and no password leak",
                    progress.Count >= 1 && progress.All(p => p.Total == 4 && p.Engine == "7-Zip")
                    && steps.All(s => !s.Contains("hit") && !s.Contains("slow1")),
                    "progress=" + progress.Count);

                // 密码库候选全部先于字典候选启动（并发下也不得提前进入字典）。
                var order = new List<string>();
                EngineRun failStub = (exe, args, cancel) =>
                {
                    lock (gate) order.Add(PasswordArg(args));
                    Thread.Sleep(15);
                    return new SevenZipRunResult { Started = true, ExitCode = 2, Output = "ERROR: Wrong password : x" };
                };
                var ordered = PasswordProbe.Run(new PasswordProbeRequest
                {
                    SevenZipExe = "stub7z", Archive = archive, Primary = new List<string> { "p1", "p2" },
                    Extra = new List<string> { "e1", "e2" }, Run = failStub, MaxThreads = 4, UseProbeCache = false
                });
                var p1 = order.IndexOf("p1");
                var p2 = order.IndexOf("p2");
                var e1 = order.IndexOf("e1");
                Check("fb probe primary before dictionary", ordered.Skipped == 0 && p1 >= 0 && p2 >= 0 && e1 > p1 && e1 > p2
                    && order.Count == 4, string.Join("|", order.ToArray()));

                // 串行模式与候选上限/去重。
                var serialActive = 0;
                var serialMax = 0;
                EngineRun serialStub = (exe, args, cancel) =>
                {
                    var now = Interlocked.Increment(ref serialActive);
                    lock (gate) { if (now > serialMax) serialMax = now; }
                    Thread.Sleep(20);
                    Interlocked.Decrement(ref serialActive);
                    return new SevenZipRunResult { Started = true, ExitCode = 2, Output = "ERROR: Wrong password : x" };
                };
                var serial = PasswordProbe.Run(new PasswordProbeRequest
                {
                    SevenZipExe = "stub7z", Archive = archive, Primary = new List<string> { "a", "b", "c" },
                    Run = serialStub, MaxThreads = 1, UseProbeCache = false
                });
                Check("fb probe serial limit one", serialMax == 1 && serial.Tried == 3 && serial.Failure == FailureKind.WrongPassword);

                var capStep = "";
                var capSeen = new List<string>();
                var capped = PasswordProbe.Run(new PasswordProbeRequest
                {
                    SevenZipExe = "stub7z", Archive = archive, Primary = new List<string> { "dup", "dup" },
                    Extra = new List<string> { "dup", "e1", "e2", "e3" }, MaxExtraCandidates = 2,
                    Run = (exe, args, cancel) =>
                    {
                        lock (gate) capSeen.Add(PasswordArg(args));
                        return new SevenZipRunResult { Started = true, ExitCode = 2, Output = "ERROR: Wrong password : x" };
                    },
                    MaxThreads = 1, UseProbeCache = false, AddStep = s => capStep += s + "|"
                });
                Check("fb probe dedupe and cap", capSeen.SequenceEqual(new[] { "dup", "e1", "e2" }) && capStep.Contains("超过 2 条"),
                    string.Join("|", capSeen.ToArray()) + " / " + capStep);

                // ProbeCache 续跑：字典失败写入缓存，二次跳过；命中后清缓存。
                var cacheDir = Path.Combine(root, "cache");
                var store = new ProbeCacheStore(cacheDir, 0);
                var cacheCalls = new List<string>();
                EngineRun cacheStub = (exe, args, cancel) =>
                {
                    var cand = PasswordArg(args);
                    lock (gate) cacheCalls.Add(cand);
                    if (cand == "good") return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Everything is Ok" };
                    return new SevenZipRunResult { Started = true, ExitCode = 2, Output = "ERROR: Wrong password : x" };
                };
                var cacheReq = new PasswordProbeRequest
                {
                    SevenZipExe = "stub7z", Archive = archive, Extra = new List<string> { "bad1", "bad2" },
                    Run = cacheStub, MaxThreads = 2, UseProbeCache = true, Cache = store
                };
                var first = PasswordProbe.Run(cacheReq);
                Check("fb probe cache first writes", first.Tried == 2 && cacheCalls.Count == 2 && File.Exists(store.FileFor(ProbeCacheStore.ArchiveKey(archive))),
                    "file=" + File.Exists(store.FileFor(ProbeCacheStore.ArchiveKey(archive))));
                // all-fail 会 Flush 缓存文件
                cacheReq.Extra = new List<string> { "bad1", "bad2" };
                var second = PasswordProbe.Run(cacheReq);
                Check("fb probe cache skip second", second.Skipped == 2 && second.Tried == 0 && cacheCalls.Count == 2,
                    "skipped=" + second.Skipped + " calls=" + cacheCalls.Count);
                cacheReq.Extra = new List<string> { "bad1", "bad2", "good" };
                var third = PasswordProbe.Run(cacheReq);
                Check("fb probe cache hit deletes cache", third.Password == "good" && third.Skipped == 2
                    && cacheCalls.Count == 3 && !File.Exists(store.FileFor(ProbeCacheStore.ArchiveKey(archive))));

                // 取消语义（候选探测与回退引擎超时/取消）。
                var cancelFlag = false;
                var cancelProbe = PasswordProbe.Run(new PasswordProbeRequest
                {
                    SevenZipExe = "stub7z", Archive = archive, Primary = new List<string> { "x1", "x2" },
                    Run = (exe, args, stop) =>
                    {
                        cancelFlag = true;
                        if (stop != null) stop();
                        return new SevenZipRunResult { Started = true, Cancelled = true, ExitCode = -1 };
                    },
                    Cancel = () => cancelFlag, MaxThreads = 2, UseProbeCache = false
                });
                Check("fb probe external cancel", cancelProbe.Cancelled && cancelProbe.Password == "");

                var fbRoot = Directory.CreateDirectory(Path.Combine(root, "fbroot")).FullName;
                var fakeTool = Path.Combine(root, "fake-tool.exe");
                File.WriteAllText(fakeTool, "");
                var zipPayload = Path.Combine(root, "payload.zip");
                File.Copy(Path.Combine(FixtureDir, "fixtures", "sample.zip"), zipPayload);
                var fbConfig = FallbackConfig(root, "bsdtarExe=" + fakeTool + "\r\nwinrarFallback=0\r\n");
                var timeoutReq = MakeFallbackRequest(fbConfig, zipPayload, fbRoot, "bsdtar");
                timeoutReq.ListTimeoutMs = 60;
                timeoutReq.Run = (exe, args, cancel) =>
                {
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 2000)
                    {
                        if (cancel != null && cancel())
                            return new SevenZipRunResult { Started = true, Cancelled = true, ExitCode = 255 };
                        Thread.Sleep(10);
                    }
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                };
                var timedOut = TryFallback(timeoutReq);
                Check("fb timeout classified", timedOut.Kind == AttemptKind.Failed && timedOut.Failure == FailureKind.Timeout
                    && timedOut.Error.Contains("超时") && Directory.GetFileSystemEntries(fbRoot).Length == 0,
                    "kind=" + timedOut.Kind + " failure=" + timedOut.Failure + " err=" + timedOut.Error);
                var cancelFallbackReq = MakeFallbackRequest(fbConfig, zipPayload, fbRoot, "bsdtar");
                var stopAt = DateTime.UtcNow.AddMilliseconds(40);
                cancelFallbackReq.Cancel = () => DateTime.UtcNow >= stopAt;
                cancelFallbackReq.Run = (exe, args, cancel) =>
                {
                    while (true)
                    {
                        if (cancel != null && cancel())
                            return new SevenZipRunResult { Started = true, Cancelled = true, ExitCode = 255 };
                        Thread.Sleep(10);
                    }
                };
                var cancelledFallback = TryFallback(cancelFallbackReq);
                Check("fb cancel terminal", cancelledFallback.Kind == AttemptKind.Cancelled && Directory.GetFileSystemEntries(fbRoot).Length == 0);

                // 解压阶段超时（预览成功、解压卡住）归类为超时并清理暂存区。
                var extractTimeoutReq = MakeFallbackRequest(fbConfig, zipPayload, fbRoot, "bsdtar");
                extractTimeoutReq.ListTimeoutMs = 1000;
                extractTimeoutReq.ExtractTimeoutMs = 60;
                extractTimeoutReq.Run = (exe, args, cancel) =>
                {
                    if (args.StartsWith("-tvf ", StringComparison.Ordinal))
                        return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "-rw-rw-rw-  0 0      0          5 12 28 01:12 a.txt\n" };
                    if (args.StartsWith("-xOf ", StringComparison.Ordinal))
                        return new SevenZipRunResult { Started = true, ExitCode = 0 };
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 2000)
                    {
                        if (cancel != null && cancel())
                            return new SevenZipRunResult { Started = true, Cancelled = true, ExitCode = 255 };
                        Thread.Sleep(10);
                    }
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                };
                var extractTimedOut = TryFallback(extractTimeoutReq);
                Check("fb extract timeout classified", extractTimedOut.Kind == AttemptKind.Failed
                    && extractTimedOut.Failure == FailureKind.Timeout && extractTimedOut.Error.Contains("解压超时")
                    && Directory.GetFileSystemEntries(fbRoot).Length == 0,
                    "kind=" + extractTimedOut.Kind + " failure=" + extractTimedOut.Failure + " err=" + extractTimedOut.Error);

                // 合成 RAR4 头 + 受控 UnRAR 协议桩：RAR4/-hp 直接验证路径、候选顺序、链接预检与别名。
                var r4root = Directory.CreateDirectory(Path.Combine(root, "r4")).FullName;
                var r4tools = Directory.CreateDirectory(Path.Combine(r4root, "tools")).FullName;
                File.WriteAllText(Path.Combine(r4tools, "UnRAR.exe"), "");
                var r4archive = Path.Combine(r4root, "r4-hp.rar");
                File.WriteAllBytes(r4archive, new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
                var r4cfg = FallbackConfig(r4root, "winrarDir=" + r4tools + "\r\nbsdtarFallback=0\r\n");
                var r4Steps = new List<string>();
                var r4Accepted = new List<string>();
                var r4X = 0;
                EngineRun r4stub = (exe, args, cancel) =>
                {
                    if (args.StartsWith("lb ")) return new SevenZipRunResult { Started = true, ExitCode = 11, Output = "Incorrect password for r4-hp.rar" };
                    if (args.StartsWith("lt "))
                    {
                        if (args.Contains("-pRarPass5!"))
                            return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "        Name: src\\hello.txt\n        Type: File\n" };
                        return new SevenZipRunResult { Started = true, ExitCode = 11, Output = "Incorrect password for r4-hp.rar" };
                    }
                    if (args.StartsWith("x "))
                    {
                        r4X++;
                        var matches = Regex.Matches(args, "\"([^\"]+)\"");
                        var dest = matches.Count > 0 ? matches[matches.Count - 1].Groups[1].Value : "";
                        Directory.CreateDirectory(Path.Combine(dest, "src"));
                        File.WriteAllText(Path.Combine(dest, "src", "hello.txt"), "r4");
                        return new SevenZipRunResult { Started = true, ExitCode = 0 };
                    }
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                };
                var r4Req = MakeFallbackRequest(r4cfg, r4archive, r4root, "winrar");
                r4Req.Run = r4stub;
                r4Req.Candidates = new List<string> { "r4-bad", "RarPass5!" };
                r4Req.AddStep = r4Steps.Add;
                r4Req.PasswordAccepted = (pw, src) => r4Accepted.Add(pw + "|" + src);
                var r4Res = TryFallback(r4Req);
                Check("fb RAR4 synthetic header+hpx path", r4Res.Kind == AttemptKind.Succeeded && r4Res.Engine == "UnRAR"
                    && r4Res.ExtractedPassword == "RarPass5!" && r4X == 1 && r4Accepted.Contains("RarPass5!|UnRAR")
                    && File.Exists(FindFileRecursive(r4Res.Output, "hello.txt"))
                    && r4Steps.Any(s => s.Contains("已识别为 RAR4"))
                    && r4Steps.All(s => !s.Contains("RarPass5!")),
                    "kind=" + r4Res.Kind + " engine=" + r4Res.Engine + " err=" + r4Res.Error);

                var r4linkRoot = Directory.CreateDirectory(Path.Combine(root, "r4link")).FullName;
                var r4LinkSteps = new List<string>();
                var r4LinkX = 0;
                EngineRun r4LinkStub = (exe, args, cancel) =>
                {
                    if (args.StartsWith("lb ")) return new SevenZipRunResult { Started = true, ExitCode = 11, Output = "Incorrect password" };
                    if (args.StartsWith("lt "))
                        return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "        Type: Hard Link\n        Name: src\\h.txt\n" };
                    if (args.StartsWith("x ")) { r4LinkX++; return new SevenZipRunResult { Started = true, ExitCode = 0 }; }
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                };
                var r4LinkReq = MakeFallbackRequest(r4cfg, r4archive, r4linkRoot, "winrar");
                r4LinkReq.Run = r4LinkStub;
                r4LinkReq.Candidates = new List<string> { "RarPass5!" };
                r4LinkReq.AddStep = r4LinkSteps.Add;
                var r4LinkRes = TryFallback(r4LinkReq);
                Check("fb RAR4 synthetic link precheck", r4LinkRes.Kind == AttemptKind.Failed
                    && r4LinkRes.Failure == FailureKind.LinkRejected && r4LinkX == 0
                    && Directory.GetFileSystemEntries(r4linkRoot).Length == 0,
                    "kind=" + r4LinkRes.Kind + " failure=" + r4LinkRes.Failure + " err=" + r4LinkRes.Error);
            }
            finally { RemoveTempRoot(root); }

            // 安全清理：重解析点本身删除，绝不跟随到外部目录；链接树扫描识别硬链接/符号链接。
            var guardRoot = TempRootDir();
            try
            {
                var normal = Directory.CreateDirectory(Path.Combine(guardRoot, "normal")).FullName;
                File.WriteAllText(Path.Combine(normal, "a.txt"), "a");
                Check("fb link guard normal tree", ArchiveLinkGuard.FindExtractedLink(normal) == null);
                var hard = Path.Combine(normal, "hard.txt");
                if (CreateHardLinkW(hard, Path.Combine(normal, "a.txt"), IntPtr.Zero))
                    Check("fb link guard hard link", !string.IsNullOrEmpty(ArchiveLinkGuard.FindExtractedLink(normal)));
                else Skip("fb link guard hard link", "CreateHardLinkW unavailable");

                var outside = Directory.CreateDirectory(Path.Combine(guardRoot, "outside")).FullName;
                var marker = Path.Combine(outside, "keep.txt");
                File.WriteAllText(marker, "keep");
                var stage = Directory.CreateDirectory(Path.Combine(guardRoot, "stage")).FullName;
                var linkDir = Path.Combine(stage, "linkdir");
                if (CreateSymbolicLinkW(linkDir, outside, 1))
                {
                    Check("fb link guard symlink tree", !string.IsNullOrEmpty(ArchiveLinkGuard.FindExtractedLink(stage)));
                    OutputCommit.Clean(stage);
                    Check("fb clean never follows symlink", File.Exists(marker) && !Directory.Exists(stage), "marker=" + File.Exists(marker));
                }
                else
                {
                    Skip("fb clean never follows symlink", "CreateSymbolicLinkW unavailable (requires privilege/developer mode)");
                }
            }
            finally { RemoveTempRoot(guardRoot); }

            // 7-Zip 退出码触发/不触发回退（隔离桩）。
            var exitRoot = TempRootDir();
            try
            {
                foreach (var code in new[] { 1, 2 })
                {
                    var f = new ExtractionFixture();
                    f.Request.FallbackMode = "bsdtar";
                    f.Code = code;
                    var calls = 0;
                    EngineRun engine = (exe, args, cancel) =>
                    {
                        if (!args.StartsWith("-xf ", StringComparison.Ordinal)) return f.Engine(exe, args, cancel);
                        calls++;
                        var m = Regex.Match(args, "-C \"([^\"]+)\"");
                        File.WriteAllText(Path.Combine(m.Groups[1].Value, "fallback.txt"), "ok");
                        return new SevenZipRunResult { Started = true, ExitCode = 0 };
                    };
                    var result = ExtractionService.ExtractBatch(new[] { f.Request }, true, f.Recycled.Add, engine, f.Lock).Single();
                    Check("fb exit " + code + " triggers fallback", calls == 1 && result.Success
                        && result.Outputs.Single().EndsWith("fallback.txt"), "calls=" + calls + " status=" + result.Status);
                }
                var zero = new ExtractionFixture();
                zero.Request.FallbackMode = "bsdtar";
                zero.Code = 0;
                var zeroCalls = 0;
                EngineRun zeroEngine = (exe, args, cancel) =>
                {
                    if (!args.StartsWith("-xf ", StringComparison.Ordinal)) return zero.Engine(exe, args, cancel);
                    zeroCalls++;
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                };
                var zeroResult = ExtractionService.ExtractBatch(new[] { zero.Request }, true, zero.Recycled.Add, zeroEngine, zero.Lock).Single();
                Check("fb exit 0 does not trigger fallback", zeroCalls == 0 && zeroResult.Success);
                var seven = new ExtractionFixture();
                seven.Request.FallbackMode = "bsdtar";
                seven.Code = 7;
                var sevenCalls = 0;
                EngineRun sevenEngine = (exe, args, cancel) =>
                {
                    if (!args.StartsWith("-xf ", StringComparison.Ordinal)) return seven.Engine(exe, args, cancel);
                    sevenCalls++;
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                };
                var sevenResult = ExtractionService.ExtractBatch(new[] { seven.Request }, true, seven.Recycled.Add, sevenEngine, seven.Lock).Single();
                Check("fb exit 7 does not trigger fallback", sevenCalls == 0 && !sevenResult.Success
                    && sevenResult.Errors.Any(e => e.Message.Contains("返回值 7")),
                    "calls=" + sevenCalls + " err=" + (sevenResult.Errors.Count > 0 ? sevenResult.Errors[0].Message : ""));
                var unreadable = new ExtractionFixture();
                unreadable.Request.FallbackMode = "bsdtar";
                var unreadableCalls = 0;
                var unreadableX = 0;
                EngineRun unreadableEngine = (exe, args, cancel) =>
                {
                    if (args.StartsWith("l ", StringComparison.Ordinal))
                        return new SevenZipRunResult { Started = true, ExitCode = 2, Output = "ERROR: Cannot open the file as archive" };
                    if (args.StartsWith("x ", StringComparison.Ordinal)) { unreadableX++; return new SevenZipRunResult { Started = true, ExitCode = 2 }; }
                    if (!args.StartsWith("-xf ", StringComparison.Ordinal)) return unreadable.Engine(exe, args, cancel);
                    unreadableCalls++;
                    var m = Regex.Match(args, "-C \"([^\"]+)\"");
                    File.WriteAllText(Path.Combine(m.Groups[1].Value, "fallback.txt"), "ok");
                    return new SevenZipRunResult { Started = true, ExitCode = 0 };
                };
                var unreadableResult = ExtractionService.ExtractBatch(new[] { unreadable.Request }, true, unreadable.Recycled.Add, unreadableEngine, unreadable.Lock).Single();
                Check("fb unreadable listing triggers fallback before x", unreadableCalls == 1 && unreadableX == 0 && unreadableResult.Success
                    && unreadableResult.Outputs.Single().EndsWith("fallback.txt"),
                    "calls=" + unreadableCalls + " x=" + unreadableX + " status=" + unreadableResult.Status);
            }
            finally { RemoveTempRoot(exitRoot); }
        }

        // ===== 真实工具：RAR5/RAR4 加密、-hp、UnRAR/WinRAR/bsdtar 路径与链接拒绝 =====
        private static void TestFallbackEnginesReal()
        {
            var z7 = selectedEngine;
            var rarExe = FindProgramTool("Rar.exe");
            var unrarExe = FindProgramTool("UnRAR.exe");
            var winrarExe = FindProgramTool("WinRAR.exe");
            var tarExe = FindSystemTar();
            var root = TempRootDir();
            try
            {
                // 准备合成负载与 RAR5 包。
                var work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
                Directory.CreateDirectory(Path.Combine(work, "src"));
                const string payloadText = "arcflow-fallback-payload";
                File.WriteAllText(Path.Combine(work, "src", "hello.txt"), payloadText, new UTF8Encoding(false));
                var rar5Plain = Path.Combine(work, "rar5-plain.rar");
                var rar5Pw = Path.Combine(work, "rar5-pw.rar");
                var rar5Hp = Path.Combine(work, "rar5-hp.rar");
                var rar5Link = Path.Combine(work, "rar5-link.rar");
                const string rarPass = "RarPass5!";
                var haveRar = !string.IsNullOrEmpty(rarExe);
                var symlinkOk = false;
                if (haveRar)
                {
                    var plain = RunTool(rarExe, "a -ma5 -idq -y rar5-plain.rar src\\hello.txt", work);
                    var pw = RunTool(rarExe, "a -ma5 -idq -y -p" + rarPass + " rar5-pw.rar src\\hello.txt", work);
                    var hp = RunTool(rarExe, "a -ma5 -idq -y -hp" + rarPass + " rar5-hp.rar src\\hello.txt", work);
                    haveRar = plain.ExitCode == 0 && pw.ExitCode == 0 && hp.ExitCode == 0
                        && File.Exists(rar5Plain) && File.Exists(rar5Pw) && File.Exists(rar5Hp);
                    if (!haveRar) Skip("fb RAR fixtures", "Rar.exe failed to create synthetic RAR5 fixtures");
                }
                else Skip("fb RAR fixtures", "requires WinRAR Rar.exe to create synthetic RAR5/RAR4 fixtures");

                if (haveRar)
                {
                    if (CreateSymbolicLinkW(Path.Combine(work, "src", "link.txt"), "hello.txt", 0))
                    {
                        var link = RunTool(rarExe, "a -ma5 -idq -y -ol rar5-link.rar src", work);
                        symlinkOk = link.ExitCode == 0 && File.Exists(rar5Link);
                    }

                    if (!string.IsNullOrEmpty(unrarExe))
                    {
                        var unrarDir = Path.Combine(root, "tools-unrar");
                        CopyToolToDir(unrarExe, unrarDir);
                        var unrarConfig = FallbackConfig(root, "winrarDir=" + unrarDir + "\r\nbsdtarFallback=0\r\n");
                        // 候选顺序命中 + 没有明文密码进入步骤/错误。
                        var fbRoot = Directory.CreateDirectory(Path.Combine(root, "fb-unrar")).FullName;
                        var steps = new List<string>();
                        var progress = new List<FallbackProgress>();
                        var accepted = new List<string>();
                        var req = MakeFallbackRequest(unrarConfig, rar5Pw, fbRoot, "winrar");
                        req.Candidates = new List<string> { "wrong-1", "wrong-2", rarPass };
                        req.AddStep = steps.Add;
                        req.Progress = progress.Add;
                        req.PasswordAccepted = (pw, source) => accepted.Add(pw + "|" + source);
                        var res = TryFallback(req);
                        var extracted = res.Kind == AttemptKind.Succeeded ? FindFileRecursive(res.Output, "hello.txt") : "";
                        Check("fb UnRAR encrypted candidate loop", res.Kind == AttemptKind.Succeeded && res.Engine == "UnRAR"
                            && res.ExtractedPassword == rarPass && extracted != "" && File.ReadAllText(extracted) == payloadText,
                            "kind=" + res.Kind + " engine=" + res.Engine + " err=" + res.Error);
                        Check("fb UnRAR password match step and callback",
                            steps.Any(s => s.Contains("第 3 / 3 个（UnRAR）")) && accepted.Contains(rarPass + "|UnRAR")
                            && steps.All(s => !s.Contains(rarPass)) && res.Error == "",
                            string.Join("|", steps.ToArray()));
                        Check("fb UnRAR progress engine", progress.Any(p => p.Stage == "password" && p.Engine == "UnRAR" && p.Total == 3)
                            && progress.Any(p => p.Stage == "extract" && p.Engine == "UnRAR"));

                        // 未加密 RAR + 密码库候选：不得把第一个候选误记成命中密码。
                        var plainRoot = Directory.CreateDirectory(Path.Combine(root, "fb-unrar-plain")).FullName;
                        var plainReq = MakeFallbackRequest(unrarConfig, rar5Plain, plainRoot, "winrar");
                        plainReq.Candidates = new List<string> { "library-password" };
                        var plainAccepted = new List<string>();
                        plainReq.PasswordAccepted = (pw, src) => plainAccepted.Add(pw);
                        var plainRes = TryFallback(plainReq);
                        Check("fb UnRAR unencrypted no false password", plainRes.Kind == AttemptKind.Succeeded
                            && plainRes.ExtractedPassword == "" && plainAccepted.Count == 0,
                            "kind=" + plainRes.Kind + " pass=" + plainRes.ExtractedPassword + " accepted=" + plainAccepted.Count);

                        // -hp 加密头：UnRAR 按候选密码验证/列出并解压。
                        var hpRoot = Directory.CreateDirectory(Path.Combine(root, "fb-unrar-hp")).FullName;
                        var hpSteps = new List<string>();
                        var hpReq = MakeFallbackRequest(unrarConfig, rar5Hp, hpRoot, "winrar");
                        hpReq.Candidates = new List<string> { "wrong-a", rarPass };
                        hpReq.AddStep = hpSteps.Add;
                        var hpRes = TryFallback(hpReq);
                        Check("fb UnRAR rar5 header encrypted", hpRes.Kind == AttemptKind.Succeeded
                            && hpRes.ExtractedPassword == rarPass && hpRes.Engine == "UnRAR"
                            && File.Exists(FindFileRecursive(hpRes.Output, "hello.txt")),
                            "kind=" + hpRes.Kind + " err=" + hpRes.Error);
                        Check("fb UnRAR hp steps", hpSteps.Any(s => s.Contains("加密头")) && hpSteps.Any(s => s.Contains("第 2 / 2 个（UnRAR）")),
                            string.Join("|", hpSteps.ToArray()));

                        // 全失败 + 取消 + 暂存区清理。
                        var failRoot = Directory.CreateDirectory(Path.Combine(root, "fb-unrar-fail")).FullName;
                        var failReq = MakeFallbackRequest(unrarConfig, rar5Pw, failRoot, "winrar");
                        failReq.Candidates = new List<string> { "bad-a", "bad-b" };
                        var failRes = TryFallback(failReq);
                        Check("fb UnRAR all passwords fail", failRes.Kind == AttemptKind.Failed
                            && failRes.Failure == FailureKind.WrongPassword
                            && Directory.GetFileSystemEntries(failRoot).Length == 0,
                            "kind=" + failRes.Kind + " failure=" + failRes.Failure + " err=" + failRes.Error);

                        var cancelRoot = Directory.CreateDirectory(Path.Combine(root, "fb-unrar-cancel")).FullName;
                        var cancelReq = MakeFallbackRequest(unrarConfig, rar5Hp, cancelRoot, "winrar");
                        cancelReq.Candidates = new List<string> { "bad-a", rarPass };
                        cancelReq.Cancel = () => false;
                        cancelReq.Progress = p => { if (p.Stage == "password") cancelReq.Cancel = () => true; };
                        var cancelRes = TryFallback(cancelReq);
                        Check("fb UnRAR cancel stops and cleans", cancelRes.Kind == AttemptKind.Cancelled
                            && Directory.GetFileSystemEntries(cancelRoot).Length == 0, "kind=" + cancelRes.Kind);

                        if (symlinkOk)
                        {
                            var linkRoot = Directory.CreateDirectory(Path.Combine(root, "fb-unrar-link")).FullName;
                            var linkReq = MakeFallbackRequest(unrarConfig, rar5Link, linkRoot, "winrar");
                            linkReq.Candidates = new List<string> { rarPass };
                            var linkRes = TryFallback(linkReq);
                            Check("fb UnRAR pre-rejects links", linkRes.Kind == AttemptKind.Failed
                                && linkRes.Failure == FailureKind.LinkRejected
                                && linkRes.Error.Contains("UnRAR 压缩包含链接条目")
                                && Directory.GetFileSystemEntries(linkRoot).Length == 0,
                                "kind=" + linkRes.Kind + " err=" + linkRes.Error);
                        }
                        else Skip("fb UnRAR pre-rejects links", "symlink archive creation unavailable");
                    }
                    else Skip("fb UnRAR path", "requires UnRAR.exe");

                    if (!string.IsNullOrEmpty(winrarExe))
                    {
                        var winrarDir = Path.Combine(root, "tools-winrar");
                        CopyToolToDir(winrarExe, winrarDir);
                        var winrarConfig = FallbackConfig(root, "winrarDir=" + winrarDir + "\r\nbsdtarFallback=0\r\n");
                        // WinRAR-only：数据加密 + 候选循环 + 7z 预检链接可用。
                        var wrRoot = Directory.CreateDirectory(Path.Combine(root, "fb-winrar")).FullName;
                        var wrSteps = new List<string>();
                        var wrProgress = new List<FallbackProgress>();
                        var wrAccepted = new List<string>();
                        var wrReq = MakeFallbackRequest(winrarConfig, rar5Pw, wrRoot, "winrar");
                        wrReq.SevenZipExe = z7;
                        wrReq.Candidates = new List<string> { "wr-bad", rarPass };
                        wrReq.AddStep = wrSteps.Add;
                        wrReq.Progress = wrProgress.Add;
                        wrReq.PasswordAccepted = (pw, source) => wrAccepted.Add(pw + "|" + source);
                        var wrRes = TryFallback(wrReq);
                        Check("fb WinRAR encrypted candidate loop", wrRes.Kind == AttemptKind.Succeeded
                            && wrRes.Engine == "WinRAR" && wrRes.ExtractedPassword == rarPass
                            && File.Exists(FindFileRecursive(wrRes.Output, "hello.txt")),
                            "kind=" + wrRes.Kind + " engine=" + wrRes.Engine + " err=" + wrRes.Error);
                        Check("fb WinRAR password match step and callback",
                            wrSteps.Any(s => s.Contains("第 2 / 2 个（WinRAR）")) && wrAccepted.Contains(rarPass + "|WinRAR")
                            && wrSteps.All(s => !s.Contains(rarPass)),
                            string.Join("|", wrSteps.ToArray()));

                        var wrPlainRoot = Directory.CreateDirectory(Path.Combine(root, "fb-winrar-plain")).FullName;
                        var wrPlainReq = MakeFallbackRequest(winrarConfig, rar5Plain, wrPlainRoot, "winrar");
                        wrPlainReq.SevenZipExe = z7;
                        wrPlainReq.Candidates = new List<string> { "library-password" };
                        var wrPlainAccepted = new List<string>();
                        wrPlainReq.PasswordAccepted = (pw, src) => wrPlainAccepted.Add(pw);
                        var wrPlainRes = TryFallback(wrPlainReq);
                        Check("fb WinRAR unencrypted no false password", wrPlainRes.Kind == AttemptKind.Succeeded
                            && wrPlainRes.ExtractedPassword == "" && wrPlainAccepted.Count == 0,
                            "kind=" + wrPlainRes.Kind + " pass=" + wrPlainRes.ExtractedPassword + " accepted=" + wrPlainAccepted.Count);

                        // WinRAR-only -hp（7z 列表预检 + WinRAR -p 密码循环）。
                        var wrHpRoot = Directory.CreateDirectory(Path.Combine(root, "fb-winrar-hp")).FullName;
                        var wrHpReq = MakeFallbackRequest(winrarConfig, rar5Hp, wrHpRoot, "winrar");
                        wrHpReq.SevenZipExe = z7;
                        wrHpReq.Candidates = new List<string> { "hp-bad", rarPass };
                        var wrHpRes = TryFallback(wrHpReq);
                        Check("fb WinRAR rar5 header encrypted", wrHpRes.Kind == AttemptKind.Succeeded
                            && wrHpRes.Engine == "WinRAR" && wrHpRes.ExtractedPassword == rarPass
                            && File.Exists(FindFileRecursive(wrHpRes.Output, "hello.txt")),
                            "kind=" + wrHpRes.Kind + " err=" + wrHpRes.Error);

                        var wrFailRoot = Directory.CreateDirectory(Path.Combine(root, "fb-winrar-fail")).FullName;
                        var wrFailReq = MakeFallbackRequest(winrarConfig, rar5Hp, wrFailRoot, "winrar");
                        wrFailReq.SevenZipExe = z7;
                        wrFailReq.Candidates = new List<string> { "bad-a", "bad-b" };
                        var wrFailRes = TryFallback(wrFailReq);
                        Check("fb WinRAR header-encrypted all fail reason", wrFailRes.Kind == AttemptKind.Failed
                            && wrFailRes.Failure == FailureKind.WrongPassword && wrFailRes.Error.Contains("加密头")
                            && Directory.GetFileSystemEntries(wrFailRoot).Length == 0,
                            "kind=" + wrFailRes.Kind + " failure=" + wrFailRes.Failure + " err=" + wrFailRes.Error);

                        if (symlinkOk)
                        {
                            var wrLinkRoot = Directory.CreateDirectory(Path.Combine(root, "fb-winrar-link")).FullName;
                            var wrLinkReq = MakeFallbackRequest(winrarConfig, rar5Link, wrLinkRoot, "winrar");
                            wrLinkReq.SevenZipExe = z7;
                            wrLinkReq.Candidates = new List<string> { rarPass };
                            var wrLinkRes = TryFallback(wrLinkReq);
                            Check("fb WinRAR pre-rejects links via 7z listing", wrLinkRes.Kind == AttemptKind.Failed
                                && wrLinkRes.Failure == FailureKind.LinkRejected
                                && wrLinkRes.Error.Contains("WinRAR 压缩包含链接条目")
                                && Directory.GetFileSystemEntries(wrLinkRoot).Length == 0,
                                "kind=" + wrLinkRes.Kind + " err=" + wrLinkRes.Error);
                        }
                        else Skip("fb WinRAR pre-rejects links", "symlink archive creation unavailable");
                    }
                    else Skip("fb WinRAR path", "requires WinRAR.exe");

                    // RAR4：WinRAR 7.10 已不支持创建 RAR4，明确 SKIP 并写明前置条件。
                    var rar4 = RunTool(rarExe, "a -ma4 -idq -y rar4-plain.rar src\\hello.txt", work);
                    if (rar4.ExitCode != 0 || !File.Exists(Path.Combine(work, "rar4-plain.rar")))
                    {
                        // 真 RAR4 夹具需要支持 -ma4 的旧版 WinRAR；RAR4 路径已由纯逻辑桩测试覆盖。
                        Console.WriteLine("NOTE fb RAR4 real fixture: current WinRAR Rar.exe does not support -ma4; synthetic RAR4 header protocol test covers the code path");
                    }
                    else if (!string.IsNullOrEmpty(unrarExe))
                    {
                        var rar4Pw = RunTool(rarExe, "a -ma4 -idq -y -p" + rarPass + " rar4-pw.rar src\\hello.txt", work);
                        var rar4Hp = RunTool(rarExe, "a -ma4 -idq -y -hp" + rarPass + " rar4-hp.rar src\\hello.txt", work);
                        if (rar4Pw.ExitCode == 0 && rar4Hp.ExitCode == 0)
                        {
                            var toolDir = Path.Combine(root, "tools-unrar-r4");
                            CopyToolToDir(unrarExe, toolDir);
                            var cfg = FallbackConfig(root, "winrarDir=" + toolDir + "\r\nbsdtarFallback=0\r\n");
                            var r4Root = Directory.CreateDirectory(Path.Combine(root, "fb-rar4")).FullName;
                            var r4Req = MakeFallbackRequest(cfg, Path.Combine(work, "rar4-hp.rar"), r4Root, "winrar");
                            r4Req.Candidates = new List<string> { "r4-bad", rarPass };
                            r4Req.DetectedFormat = "RAR4";
                            var r4Res = TryFallback(r4Req);
                            Check("fb RAR4 encrypted header", r4Res.Kind == AttemptKind.Succeeded
                                && r4Res.ExtractedPassword == rarPass
                                && File.Exists(FindFileRecursive(r4Res.Output, "hello.txt")),
                                "kind=" + r4Res.Kind + " err=" + r4Res.Error);
                        }
                        else Skip("fb RAR4 encrypted", "Rar.exe failed to create encrypted RAR4 fixtures");
                    }
                    else Skip("fb RAR4 encrypted", "requires UnRAR.exe");
                }

                if (!string.IsNullOrEmpty(tarExe))
                {
                    // bsdtar：真实加密 ZIP 密码循环（AES，合成夹具）。
                    var zipRoot = Directory.CreateDirectory(Path.Combine(root, "bsd")).FullName;
                    var encZip = Path.Combine(zipRoot, "secret.zip");
                    if (!string.IsNullOrEmpty(z7))
                    {
                        var made = RunTool(z7, "a -tzip -p" + "ArcFlowPass!" + " -mem=AES256 secret.zip src\\hello.txt", work);
                        if (made.ExitCode == 0 && File.Exists(Path.Combine(work, "secret.zip")))
                            File.Copy(Path.Combine(work, "secret.zip"), encZip);
                    }
                    if (!File.Exists(encZip))
                    {
                        // 退回仓库合成的加密 ZIP 夹具（公开测试密码）。
                        var fixture = Path.Combine(FixtureDir, "fixtures", "secret-aes.zip");
                        if (File.Exists(fixture)) File.Copy(fixture, encZip);
                    }
                    if (!File.Exists(encZip))
                        Skip("fb bsdtar encrypted zip", "requires 7-Zip or secret-aes.zip fixture");
                    else
                    {
                        var bsConfig = FallbackConfig(root, "bsdtarExe=" + tarExe + "\r\nwinrarFallback=0\r\n");
                        var bsRoot = Directory.CreateDirectory(Path.Combine(root, "fb-bsdtar")).FullName;
                        var bsSteps = new List<string>();
                        var bsProgress = new List<FallbackProgress>();
                        var bsAccepted = new List<string>();
                        var bsReq = MakeFallbackRequest(bsConfig, encZip, bsRoot, "bsdtar");
                        bsReq.Candidates = new List<string> { "bs-wrong", "ArcFlowPass!" };
                        bsReq.AddStep = bsSteps.Add;
                        bsReq.Progress = bsProgress.Add;
                        bsReq.PasswordAccepted = (pw, src) => bsAccepted.Add(pw + "|" + src);
                        var bsRes = TryFallback(bsReq);
                        Check("fb bsdtar encrypted password loop", bsRes.Kind == AttemptKind.Succeeded
                            && bsRes.Engine == "bsdtar" && bsRes.ExtractedPassword == "ArcFlowPass!"
                            && Directory.GetFileSystemEntries(bsRes.Output).Length > 0,
                            "kind=" + bsRes.Kind + " engine=" + bsRes.Engine + " err=" + bsRes.Error);
                        Check("fb bsdtar password match step and callback",
                            bsSteps.Any(s => s.Contains("第 2 / 2 个（bsdtar）")) && bsAccepted.Contains("ArcFlowPass!|bsdtar")
                            && bsSteps.All(s => !s.Contains("ArcFlowPass!") && !s.Contains("bs-wrong"))
                            && bsProgress.Any(p => p.Stage == "password" && p.Engine == "bsdtar"),
                            string.Join("|", bsSteps.ToArray()));

                        var bsFailRoot = Directory.CreateDirectory(Path.Combine(root, "fb-bsdtar-fail")).FullName;
                        var bsFailReq = MakeFallbackRequest(bsConfig, encZip, bsFailRoot, "bsdtar");
                        bsFailReq.Candidates = new List<string> { "bad-one", "bad-two" };
                        var bsFailRes = TryFallback(bsFailReq);
                        Check("fb bsdtar all wrong", bsFailRes.Kind == AttemptKind.Failed
                            && bsFailRes.Failure == FailureKind.WrongPassword
                            && Directory.GetFileSystemEntries(bsFailRoot).Length == 0,
                            "kind=" + bsFailRes.Kind + " failure=" + bsFailRes.Failure + " err=" + bsFailRes.Error);

                        // 未加密包 + 密码库候选：不得把第一个候选误记为命中密码。
                        var plainZip = Path.Combine(zipRoot, "plain.zip");
                        File.Copy(Path.Combine(FixtureDir, "fixtures", "sample.zip"), plainZip);
                        var plainRoot = Directory.CreateDirectory(Path.Combine(root, "fb-bsdtar-plain")).FullName;
                        var plainReq = MakeFallbackRequest(bsConfig, plainZip, plainRoot, "bsdtar");
                        plainReq.Candidates = new List<string> { "library-password" };
                        var plainAccepted = new List<string>();
                        plainReq.PasswordAccepted = (pw, src) => plainAccepted.Add(pw);
                        var plainRes = TryFallback(plainReq);
                        Check("fb bsdtar unencrypted no false password", plainRes.Kind == AttemptKind.Succeeded
                            && plainRes.ExtractedPassword == "" && plainAccepted.Count == 0,
                            "kind=" + plainRes.Kind + " pass=" + plainRes.ExtractedPassword);

                        // bsdtar 链接包拒绝（tar 硬链接/符号链接）。
                        var linkWork = Directory.CreateDirectory(Path.Combine(root, "tarwork")).FullName;
                        Directory.CreateDirectory(Path.Combine(linkWork, "src"));
                        File.WriteAllText(Path.Combine(linkWork, "src", "a.txt"), "tar-a");
                        var tarLink = Path.Combine(linkWork, "links.tar");
                        var hardMade = CreateHardLinkW(Path.Combine(linkWork, "src", "hard.txt"), Path.Combine(linkWork, "src", "a.txt"), IntPtr.Zero);
                        symlinkOk = symlinkOk || CreateSymbolicLinkW(Path.Combine(linkWork, "src", "link.txt"), "a.txt", 0);
                        if (hardMade || symlinkOk)
                        {
                            var tarMake = RunTool(tarExe, "-cf links.tar src", linkWork);
                            if (tarMake.ExitCode == 0 && File.Exists(tarLink))
                            {
                                var list = RunTool(tarExe, "-tvf links.tar", linkWork);
                                Check("fb bsdtar link preview detects links", ArchiveLinkGuard.ContainsBsdtarLinks(list.Output), list.Output);
                                var linkRoot = Directory.CreateDirectory(Path.Combine(root, "fb-bsdtar-link")).FullName;
                                var linkReq = MakeFallbackRequest(bsConfig, tarLink, linkRoot, "bsdtar");
                                var linkRes = TryFallback(linkReq);
                                Check("fb bsdtar pre-rejects links", linkRes.Kind == AttemptKind.Failed
                                    && linkRes.Failure == FailureKind.LinkRejected
                                    && linkRes.Error.Contains("bsdtar 压缩包含链接条目")
                                    && Directory.GetFileSystemEntries(linkRoot).Length == 0,
                                    "kind=" + linkRes.Kind + " err=" + linkRes.Error);
                                if (!string.IsNullOrEmpty(z7))
                                {
                                    var sevenList = RunTool(z7, "l -slt -y \"" + tarLink + "\"", linkWork);
                                    Check("fb 7z listing detects links", ArchiveLinkGuard.Contains7zLinks(sevenList.Output), sevenList.Output);
                                }
                            }
                            else Skip("fb bsdtar link archive", "tar.exe failed to create link archive");
                        }
                        else Skip("fb bsdtar link archive", "hardlink/symlink creation unavailable");
                    }
                }
                else Skip("fb bsdtar path", "requires System32\\tar.exe");

                // RAR 不走 bsdtar：即便两者都启用，RAR 包也只能由 WinRAR/UnRAR 处理。
                if (haveRar && !string.IsNullOrEmpty(tarExe) && !string.IsNullOrEmpty(unrarExe))
                {
                    var unrarDir = Path.Combine(root, "tools-unrar-route");
                    CopyToolToDir(unrarExe, unrarDir);
                    var routeConfig = FallbackConfig(root, "winrarDir=" + unrarDir + "\r\nbsdtarExe=" + tarExe + "\r\n");
                    var routeRoot = Directory.CreateDirectory(Path.Combine(root, "fb-route")).FullName;
                    var bsdtarCalls = 0;
                    var routeReq = MakeFallbackRequest(routeConfig, rar5Plain, routeRoot, "both");
                    routeReq.Run = (exe, args, cancel) =>
                    {
                        if (string.Equals(exe, tarExe, StringComparison.OrdinalIgnoreCase)) bsdtarCalls++;
                        return SevenZipRunner.RunEngine(exe, args, cancel);
                    };
                    var routeRes = TryFallback(routeReq);
                    Check("fb RAR never uses bsdtar", routeRes.Kind == AttemptKind.Succeeded
                        && routeRes.Engine == "UnRAR" && bsdtarCalls == 0,
                        "kind=" + routeRes.Kind + " engine=" + routeRes.Engine + " bsdtarCalls=" + bsdtarCalls
                        + " err=" + routeRes.Error);

                    var bsOnlyRoot = Directory.CreateDirectory(Path.Combine(root, "fb-route-bsdtar")).FullName;
                    var bsOnlyCalls = 0;
                    var bsOnlyReq = MakeFallbackRequest(routeConfig, rar5Plain, bsOnlyRoot, "bsdtar");
                    bsOnlyReq.Run = (exe, args, cancel) =>
                    {
                        bsOnlyCalls++;
                        return SevenZipRunner.RunEngine(exe, args, cancel);
                    };
                    var bsOnlyRes = TryFallback(bsOnlyReq);
                    Check("fb RAR rejected when only bsdtar enabled", bsOnlyRes.Kind != AttemptKind.Succeeded
                        && bsOnlyCalls == 0 && bsOnlyRes.Error.Contains("未启用"),
                        "kind=" + bsOnlyRes.Kind + " calls=" + bsOnlyCalls + " err=" + bsOnlyRes.Error);
                }

                // WinRAR/UnRAR 目标扩展名别名：renameExt 规则与非 rar 后缀的 RAR 内容。
                if (haveRar && !string.IsNullOrEmpty(winrarExe) && !string.IsNullOrEmpty(z7))
                {
                    var winrarDir = Path.Combine(root, "tools-winrar-ext");
                    CopyToolToDir(winrarExe, winrarDir);
                    var extConfig = FallbackConfig(root, "winrarDir=" + winrarDir + "\r\nbsdtarFallback=0\r\n");
                    var renamedZip = Path.Combine(work, "renamed.dat");
                    var made = RunTool(z7, "a -tzip -pArcFlowPass! -mem=AES256 renamed.dat src\\hello.txt", work);
                    if (made.ExitCode == 0 && File.Exists(renamedZip))
                    {
                        var extRoot = Directory.CreateDirectory(Path.Combine(root, "fb-ext-zip")).FullName;
                        var calls = new List<string>();
                        var extReq = MakeFallbackRequest(extConfig, renamedZip, extRoot, "winrar");
                        extReq.SevenZipExe = z7;
                        extReq.KnownPassword = "ArcFlowPass!";
                        extReq.RenameExtMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "dat", "zip" } };
                        extReq.Run = (exe, args, cancel) =>
                        {
                            calls.Add(args);
                            return SevenZipRunner.RunEngine(exe, args, cancel);
                        };
                        var extRes = TryFallback(extReq);
                        Check("fb WinRAR renameExt target alias", extRes.Kind == AttemptKind.Succeeded
                            && extRes.Engine == "WinRAR" && calls.Any(a => a.Contains("renamed.zip"))
                            && File.Exists(FindFileRecursive(extRes.Output, "hello.txt")),
                            "kind=" + extRes.Kind + " err=" + extRes.Error + " calls=" + string.Join(" || ", calls.ToArray()));
                    }
                    else Skip("fb WinRAR renameExt target alias", "7-Zip failed to create renamed zip fixture");
                }
                if (haveRar && !string.IsNullOrEmpty(unrarExe))
                {
                    var renamedRar = Path.Combine(work, "renamed.r32");
                    File.Copy(rar5Pw, renamedRar, true);
                    var unrarDir = Path.Combine(root, "tools-unrar-ext");
                    CopyToolToDir(unrarExe, unrarDir);
                    var extConfig = FallbackConfig(root, "winrarDir=" + unrarDir + "\r\nbsdtarFallback=0\r\n");
                    var extRoot = Directory.CreateDirectory(Path.Combine(root, "fb-ext-rar")).FullName;
                    var calls = new List<string>();
                    var extReq = MakeFallbackRequest(extConfig, renamedRar, extRoot, "winrar");
                    extReq.Candidates = new List<string> { rarPass };
                    extReq.Run = (exe, args, cancel) =>
                    {
                        calls.Add(args);
                        return SevenZipRunner.RunEngine(exe, args, cancel);
                    };
                    var extRes = TryFallback(extReq);
                    Check("fb UnRAR renamed RAR target alias", extRes.Kind == AttemptKind.Succeeded
                        && extRes.Engine == "UnRAR" && calls.Any(a => a.Contains("renamed.rar"))
                        && File.Exists(FindFileRecursive(extRes.Output, "hello.txt")),
                        "kind=" + extRes.Kind + " err=" + extRes.Error + " calls=" + string.Join(" || ", calls.ToArray()));
                }
            }
            finally { RemoveTempRoot(root); }
        }

        // ===== 解压集成：7z 失败后回退到真实 UnRAR/WinRAR、密码回调、链接安全 =====
        private static void TestFallbackIntegration()
        {
            var z7 = selectedEngine;
            var rarExe = FindProgramTool("Rar.exe");
            var unrarExe = FindProgramTool("UnRAR.exe");
            var tarExe = FindSystemTar();
            var root = TempRootDir();
            try
            {
                if (string.IsNullOrEmpty(rarExe) || string.IsNullOrEmpty(unrarExe))
                {
                    Skip("fb integration RAR fallback", "requires WinRAR Rar.exe and UnRAR.exe");
                }
                else
                {
                    var work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
                    Directory.CreateDirectory(Path.Combine(work, "src"));
                    File.WriteAllText(Path.Combine(work, "src", "hello.txt"), "integration-rar", new UTF8Encoding(false));
                    const string rarPass = "RarPass5!";
                    var hpRar = Path.Combine(work, "hp.rar");
                    var pwRar = Path.Combine(work, "pw.rar");
                    var mkHp = RunTool(rarExe, "a -ma5 -idq -y -hp" + rarPass + " hp.rar src\\hello.txt", work);
                    var mkPw = RunTool(rarExe, "a -ma5 -idq -y -p" + rarPass + " pw.rar src\\hello.txt", work);
                    if (mkHp.ExitCode != 0 || mkPw.ExitCode != 0)
                        Skip("fb integration RAR fallback", "failed to generate synthetic RAR5 fixtures");
                    else
                    {
                        var unrarDir = Path.Combine(root, "tools-unrar");
                        CopyToolToDir(unrarExe, unrarDir);
                        var cfgDir = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
                        var iniPath = Path.Combine(cfgDir, "ArcFlow.ini");
                        File.WriteAllText(iniPath,
                            "[set]\r\nzipDir=" + Path.GetDirectoryName(z7) + "\r\nwinrarDir=" + unrarDir
                            + "\r\nwinrarFallback=1\r\nbsdtarFallback=0\r\nextractPrecheck=0\r\npassProbe=1\r\n"
                            + "[password]\r\n1=wrong-lib\r\n2=" + rarPass + "\r\n", new UTF8Encoding(false));
                        var config = ConfigService.Open(iniPath, new ConfigOptions(cfgDir, false, 174, false)).Snapshot();

                        // 模拟 7-Zip 无法用任何候选解密（实际旧版 7z 走不到回退的回归点），回退由 UnRAR 完成。
                        EngineRun hybridFail = (exe, args, cancel) =>
                        {
                            if (string.Equals(exe, z7, StringComparison.OrdinalIgnoreCase)
                                && (args.StartsWith("t ", StringComparison.Ordinal) || args.StartsWith("x ", StringComparison.Ordinal)))
                                return new SevenZipRunResult { Started = true, ExitCode = 2, Output = "ERROR: Wrong password" };
                            return SevenZipRunner.RunEngine(exe, args, cancel);
                        };
                        foreach (var archive in new[] { hpRar, pwRar })
                        {
                            var outDir = Directory.CreateDirectory(Path.Combine(root, "out-" + Path.GetFileName(archive))).FullName;
                            var accepted = new List<string>();
                            var steps = new List<string>();
                            var events = new List<string>();
                            var request = new ExtractionRequest
                            {
                                Config = config, SourcePath = archive, OutputDir = outDir, SevenZipExe = z7,
                                Layout = "direct", FallbackMode = "winrar", EmbeddedAuto = false,
                                PasswordSuccess = (pw, src) => accepted.Add(pw + "|" + src),
                                Progress = p => events.Add(p.EventName + ":" + p.StepId)
                            };
                            var result = ExtractionService.ExtractBatch(new[] { request }, false, p => { }, hybridFail, @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N")).Single();
                            var file = FindFileRecursive(outDir, "hello.txt");
                            Check("fb integration UnRAR " + Path.GetFileName(archive), result.Success && result.Status == "ok"
                                && result.ExtractedPassword == rarPass && file != "" && File.ReadAllText(file) == "integration-rar"
                                && accepted.Contains(rarPass + "|UnRAR"),
                                "status=" + result.Status + " pass=" + result.ExtractedPassword + " errs=" + string.Join("|", result.Errors.Select(e => e.Message).ToArray()));
                            Check("fb integration no password in steps",
                                result.Steps.All(s => !s.Contains(rarPass) && !s.Contains("wrong-lib"))
                                && events.Any(e => e.StartsWith("fallback-", StringComparison.Ordinal) || e.StartsWith("password-try", StringComparison.Ordinal)),
                                string.Join("|", result.Steps.ToArray()));
                            if (result.TempRoot != "") Check("fb integration temp cleaned " + Path.GetFileName(archive), !Directory.Exists(result.TempRoot));
                        }

                        // 全部密码错误：RAR 加密头给出明确结论，不回写任何产物。
                        var badCfgDir = Directory.CreateDirectory(Path.Combine(root, "app-bad")).FullName;
                        var badIni = Path.Combine(badCfgDir, "ArcFlow.ini");
                        File.WriteAllText(badIni,
                            "[set]\r\nzipDir=" + Path.GetDirectoryName(z7) + "\r\nwinrarDir=" + unrarDir
                            + "\r\nwinrarFallback=1\r\nbsdtarFallback=0\r\nextractPrecheck=0\r\n"
                            + "[password]\r\n1=wrong-one\r\n2=wrong-two\r\n", new UTF8Encoding(false));
                        var badConfig = ConfigService.Open(badIni, new ConfigOptions(badCfgDir, false, 174, false)).Snapshot();
                        var badOut = Directory.CreateDirectory(Path.Combine(root, "out-bad")).FullName;
                        var badResult = ExtractionService.ExtractBatch(new[]
                        {
                            new ExtractionRequest { Config = badConfig, SourcePath = hpRar, OutputDir = badOut, SevenZipExe = z7,
                                Layout = "direct", FallbackMode = "winrar", EmbeddedAuto = false }
                        }, false, p => { }, hybridFail, @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N")).Single();
                        Check("fb integration encrypted RAR wrong passwords", !badResult.Success
                            && badResult.Errors.Any(e => e.Message.Contains("加密头"))
                            && Directory.GetFileSystemEntries(badOut).Length == 0,
                            "errs=" + string.Join("|", badResult.Errors.Select(e => e.Message).ToArray()));

                        // 含符号链接的 RAR：先拒绝、不写出产物/不跟随链接。
                        if (CreateSymbolicLinkW(Path.Combine(work, "src", "sneaky.txt"), "hello.txt", 0))
                        {
                            var linkRar = Path.Combine(work, "link.rar");
                            var mkLink = RunTool(rarExe, "a -ma5 -idq -y -ol -p" + rarPass + " link.rar src", work);
                            if (mkLink.ExitCode == 0 && File.Exists(linkRar))
                            {
                                var linkOut = Directory.CreateDirectory(Path.Combine(root, "out-link")).FullName;
                                var linkResult = ExtractionService.ExtractBatch(new[]
                                {
                                    new ExtractionRequest { Config = config, SourcePath = linkRar, OutputDir = linkOut, SevenZipExe = z7,
                                        Layout = "direct", FallbackMode = "winrar", EmbeddedAuto = false }
                                }, false, p => { }, hybridFail, @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N")).Single();
                                Check("fb integration RAR link rejected", !linkResult.Success
                                    && linkResult.Errors.Any(e => e.Message.Contains("链接条目"))
                                    && Directory.GetFileSystemEntries(linkOut).Length == 0
                                    && FindFileRecursive(linkOut, "sneaky.txt") == "",
                                    "errs=" + string.Join("|", linkResult.Errors.Select(e => e.Message).ToArray()));
                            }
                            else Skip("fb integration RAR link rejected", "failed to create link RAR fixture");
                        }
                        else Skip("fb integration RAR link rejected", "symlink creation unavailable");
                    }
                }

                // 主 7-Zip 路径：含硬链接/符号链接的 tar 在解压前被列表拒绝。
                if (!string.IsNullOrEmpty(tarExe) && !string.IsNullOrEmpty(z7))
                {
                    var work = Directory.CreateDirectory(Path.Combine(root, "primary-link")).FullName;
                    Directory.CreateDirectory(Path.Combine(work, "src"));
                    File.WriteAllText(Path.Combine(work, "src", "a.txt"), "primary-a");
                    CreateHardLinkW(Path.Combine(work, "src", "hard.txt"), Path.Combine(work, "src", "a.txt"), IntPtr.Zero);
                    var tarLink = Path.Combine(work, "links.tar");
                    var mkTar = RunTool(tarExe, "-cf links.tar src", work);
                    if (mkTar.ExitCode == 0 && File.Exists(tarLink))
                    {
                        var cfgDir = Directory.CreateDirectory(Path.Combine(root, "app-primary")).FullName;
                        var config = new ConfigSnapshot(Path.Combine(cfgDir, "ArcFlow.ini"), cfgDir,
                            "[set]\r\nzipDir=" + Path.GetDirectoryName(z7) + "\r\nwinrarFallback=0\r\nbsdtarFallback=0\r\nextractPrecheck=0\r\n");
                        var outDir = Directory.CreateDirectory(Path.Combine(root, "out-primary")).FullName;
                        var result = ExtractionService.ExtractBatch(new[]
                        {
                            new ExtractionRequest { Config = config, SourcePath = tarLink, OutputDir = outDir, SevenZipExe = z7,
                                Layout = "direct", FallbackMode = "none", EmbeddedAuto = false }
                        }, true, p => { throw new IOException("must not recycle"); },
                            SevenZipRunner.RunEngine, @"Local\ArcFlow.Tests." + Guid.NewGuid().ToString("N")).Single();
                        Check("fb primary 7z pre-rejects links", !result.Success
                            && result.Errors.Any(e => e.Message.Contains("链接或硬链接条目"))
                            && Directory.GetFileSystemEntries(outDir).Length == 0,
                            "errs=" + string.Join("|", result.Errors.Select(e => e.Message).ToArray()));
                    }
                    else Skip("fb primary 7z pre-rejects links", "tar.exe failed to create link archive");
                }
            }
            finally { RemoveTempRoot(root); }
        }
    }
}
