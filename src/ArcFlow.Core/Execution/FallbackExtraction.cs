using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Cache;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Execution
{
    internal sealed class FallbackProgress
    {
        public string Stage = "";
        public string Engine = "";
        public int Index;
        public int Total;
        public long ElapsedMs;
        public string Detail = "";
    }

    internal sealed class FallbackRequest
    {
        public ConfigSnapshot Config;
        public string Archive = "";
        public string Root = "";
        // 旧版 knownPassword（命令行/7z 已命中/手动输入）+ 密码库候选 this.password。
        public string KnownPassword = "";
        public List<string> Candidates = new List<string>();
        public string Mode = "";
        public string DetectedFormat = "";
        public bool HeaderEncrypted;
        public bool RulesOn = true;
        public Dictionary<string, string> RenameExtMap;
        public string SevenZipExe = "";
        public EngineRun Run = SevenZipRunner.RunEngine;
        public Func<bool> Cancel;
        public Action<string> AddStep;
        public Action<string, string> PasswordAccepted;
        public Action<FallbackProgress> Progress;
        public int ListTimeoutMs = 15000;
        public int ExtractTimeoutMs = 0;
        public int VerifyTimeoutMs = 0;
        public bool UseProbeCache = false;
        public ProbeCacheStore ProbeCache;
    }

    internal sealed class FallbackResult
    {
        public AttemptKind Kind = AttemptKind.Unsupported;
        public string Output = "";
        public string Error = "";
        public string ExtractedPassword = "";
        public FailureKind Failure = FailureKind.None;
        public string Engine = "";
    }

    /// <summary>
    /// 7-Zip 失败后的回退引擎（旧版 FallbackEngines.ahk TryWinRAR/TryUnRAR/TryBsdtar 的迁移）：
    /// - RAR 按内容识别后只走 WinRAR/UnRAR，绝不交给 bsdtar；
    /// - 多候选密码按顺序尝试（密码库候选去重，字典候选由 PasswordProbe 并发探测/续跑缓存）；
    /// - UnRAR lb/lt 非交互列目录 + 加密头（-hp/RAR5）按候选密码验证，WinRAR/bsdtar 密码循环与目标扩展名别名；
    /// - 解压前列表检查与解压后属性/硬链接扫描双重拒绝链接条目，清理暂存时绝不跟随重解析点；
    /// - 失败原因归类、超时/取消、Job Object 子进程清理与进度事件。
    /// 任何步骤文本、异常或缓存都不包含明文密码。
    /// </summary>
    public static class FallbackExtraction
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateHardLinkW(string linkFileName, string existingFileName, IntPtr securityAttributes);

        private sealed class WinRarTools
        {
            public string WinRar = "";
            public string UnRar = "";
            public string Bsdtar = "";
        }

        private sealed class BoundedOutcome
        {
            public SevenZipRunResult Run;
            public bool TimedOut;
            public bool Cancelled;
        }

        private sealed class RunState
        {
            public FallbackRequest Request;
            public WinRarTools Tools;
            public string DetectedRar = "";
            public bool HeaderEncrypted;
            public List<string> Passwords = new List<string>();
            public bool UnsafeArchive;
            public bool Attempted;
            public string Error = "";
            public FailureKind Failure = FailureKind.None;
            public List<string> AttemptErrors = new List<string>();
            public Dictionary<string, string> RenameExtMap;

            public void AddStep(string step)
            {
                if (Request.AddStep != null && !string.IsNullOrEmpty(step)) Request.AddStep(step);
            }

            public void AddError(string error)
            {
                if (!string.IsNullOrEmpty(error)) AttemptErrors.Add(error);
            }

            public void SetFailure(FailureKind kind, string error)
            {
                if (kind != FailureKind.None)
                {
                    Failure = kind;
                    if (!string.IsNullOrEmpty(error)) Error = error;
                }
                else if (string.IsNullOrEmpty(Error) && !string.IsNullOrEmpty(error))
                {
                    Error = error;
                }
            }

            public void Report(string stage, string engine, int index, int total, long elapsedMs, string detail = "")
            {
                if (Request.Progress == null) return;
                try
                {
                    Request.Progress(new FallbackProgress
                    {
                        Stage = stage, Engine = engine, Index = index, Total = total,
                        ElapsedMs = elapsedMs, Detail = detail ?? ""
                    });
                }
                catch { }
            }

            public void AcceptPassword(string password, string source)
            {
                if (string.IsNullOrEmpty(password)) return;
                if (string.Equals(password, Request.KnownPassword ?? "", StringComparison.Ordinal)) return;
                if (Request.PasswordAccepted != null)
                {
                    try { Request.PasswordAccepted(password, source ?? ""); }
                    catch { }
                }
            }
        }

        public static bool TryExtract(ConfigSnapshot config, string archive, string tmpDir, string password, string mode, out string error)
        {
            error = "";
            if (config == null || String.Equals(mode, "none", StringComparison.OrdinalIgnoreCase)) return false;
            string root = null;
            try
            {
                root = OutputCommit.Temporary(Path.GetTempPath());
                var session = PasswordSession.Create(config, password);
                var result = TryRun(new FallbackRequest
                {
                    Config = config, Archive = archive, Root = root, KnownPassword = password ?? "",
                    Candidates = new List<string>(session.PrimaryCandidates), Mode = mode,
                    SevenZipExe = ResolveSevenZipPath(config),
                    Run = SevenZipRunner.RunEngine
                });
                if (result.Kind != AttemptKind.Succeeded) { error = result.Error; return false; }
                // Preserve the legacy destination contract without overwriting prior files.
                OutputCommit.CheckPath(tmpDir);
                Directory.CreateDirectory(tmpDir);
                foreach (var path in Directory.GetFileSystemEntries(result.Output))
                {
                    var move = OutputCommit.Move(path, Path.Combine(tmpDir, Path.GetFileName(path)), null);
                    if (move.Kind == MoveKind.Failed) { error = move.Reason; return false; }
                }
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
            finally
            {
                try { OutputCommit.Clean(root); }
                catch (Exception ex) { error = "清理回退暂存区失败：" + ex.Message; }
            }
        }

        internal static AttemptKind TryEngines(ConfigSnapshot config, string archive, string root, string password,
            string mode, EngineRun run, Func<bool> cancel, out string output, out string error)
        {
            output = error = "";
            var session = PasswordSession.Create(config, password);
            var result = TryRun(new FallbackRequest
            {
                Config = config, Archive = archive, Root = root, KnownPassword = password ?? "",
                Candidates = new List<string>(session.PrimaryCandidates), Mode = mode,
                SevenZipExe = ResolveSevenZipPath(config),
                Run = run, Cancel = cancel
            });
            output = result.Output;
            error = result.Error;
            return result.Kind;
        }

        internal static string ResolveSevenZipPath(ConfigSnapshot config)
        {
            if (config == null) return "";
            try
            {
                var dir = config.ResolvePath("zipDir");
                if (!string.IsNullOrEmpty(dir))
                {
                    var candidate = Path.Combine(dir, "7z.exe");
                    if (File.Exists(candidate)) return candidate;
                }
            }
            catch { }
            return "";
        }

        internal static FallbackResult TryRun(FallbackRequest request)
        {
            var result = new FallbackResult();
            if (request == null || request.Config == null || string.IsNullOrEmpty(request.Archive))
                return result;
            if (request.Cancel != null && request.Cancel())
            {
                result.Kind = AttemptKind.Cancelled;
                return result;
            }
            var policy = (request.Mode ?? "").Trim().ToLowerInvariant();
            bool winrarEnabled;
            bool bsdtarEnabled;
            if (policy == "none" || policy == "off")
            {
                winrarEnabled = false;
                bsdtarEnabled = false;
            }
            else if (policy == "")
            {
                winrarEnabled = request.Config.GetBool("winrarFallback", true);
                bsdtarEnabled = request.Config.GetBool("bsdtarFallback", true);
            }
            else if (policy == "both") { winrarEnabled = true; bsdtarEnabled = true; }
            else if (policy == "winrar") { winrarEnabled = true; bsdtarEnabled = false; }
            else if (policy == "bsdtar") { winrarEnabled = false; bsdtarEnabled = true; }
            else { winrarEnabled = false; bsdtarEnabled = false; }

            var ctx = new RunState { Request = request };
            ctx.DetectedRar = DetectRarFormat(request);
            if (!winrarEnabled && !bsdtarEnabled)
            {
                // 旧版 --fallback=none 明确关闭时不附加原因；配置关闭但识别为 RAR 时给出明确提示。
                if (policy != "none" && policy != "off" && ctx.DetectedRar != "")
                {
                    result.Kind = AttemptKind.Unsupported;
                    result.Failure = FailureKind.MissingEngine;
                    result.Error = "已识别为 " + ctx.DetectedRar + "，但「WinRAR / UnRAR 备用解压」未启用";
                }
                return result;
            }
            if (!File.Exists(request.Archive))
            {
                result.Kind = AttemptKind.Failed;
                result.Failure = FailureKind.UnsupportedFormat;
                result.Error = "回退源文件不存在：" + request.Archive;
                return result;
            }

            ctx.Tools = FindTools(request.Config);
            ctx.HeaderEncrypted = request.HeaderEncrypted
                || (ctx.DetectedRar == "RAR5" && EmbeddedArchive.Rar5HeaderEncrypted(request.Archive));
            ctx.RenameExtMap = request.RenameExtMap ?? BuildRenameMap(request);
            ctx.Passwords = BuildPasswords(request);

            // 非 RAR：旧版先 bsdtar，再 WinRAR/UnRAR；RAR 绝不交给 bsdtar。
            if (ctx.DetectedRar == "")
            {
                if (bsdtarEnabled)
                {
                    var bsdtar = TryBsdtar(ctx);
                    if (bsdtar.Kind == AttemptKind.Succeeded || bsdtar.Kind == AttemptKind.Cancelled)
                        return bsdtar;
                    if (ctx.UnsafeArchive)
                    {
                        result.Kind = AttemptKind.Failed;
                        result.Failure = FailureKind.LinkRejected;
                        result.Error = ctx.Error;
                        return result;
                    }
                    if (bsdtar.Error != "") ctx.AddError(bsdtar.Error);
                }
                if (winrarEnabled)
                {
                    var rar = TryRarEngines(ctx, winrarOnly: true);
                    if (rar.Kind == AttemptKind.Succeeded || rar.Kind == AttemptKind.Cancelled)
                        return rar;
                }
            }
            else
            {
                if (request.AddStep != null)
                    request.AddStep("已识别为 " + ctx.DetectedRar + "，切换到 WinRAR/UnRAR 解压");
                if (!winrarEnabled)
                {
                    result.Kind = AttemptKind.Unsupported;
                    result.Failure = FailureKind.MissingEngine;
                    result.Error = "已识别为 " + ctx.DetectedRar + "，但「WinRAR / UnRAR 备用解压」未启用";
                    return result;
                }
                var rar = TryRarEngines(ctx, winrarOnly: false);
                if (rar.Kind == AttemptKind.Succeeded || rar.Kind == AttemptKind.Cancelled)
                    return rar;
            }

            if (IsCancelled(ctx))
            {
                result.Kind = AttemptKind.Cancelled;
                return result;
            }
            if (ctx.UnsafeArchive)
            {
                result.Kind = AttemptKind.Failed;
                result.Failure = FailureKind.LinkRejected;
                result.Error = ctx.Error;
                return result;
            }
            result.Kind = ctx.Attempted ? AttemptKind.Failed : AttemptKind.Unsupported;
            result.Failure = ctx.Failure;
            result.Error = SelectError(ctx);
            return result;
        }

        private static bool IsCancelled(RunState ctx)
        {
            if (ctx.Request.Cancel == null) return false;
            try { return ctx.Request.Cancel(); }
            catch { return false; }
        }

        private static string SelectError(RunState ctx)
        {
            var chosen = "";
            if (ctx.Failure == FailureKind.LinkRejected || ctx.Failure == FailureKind.Timeout
                || ctx.Failure == FailureKind.Permission || ctx.DetectedRar != "")
                chosen = ctx.Error;
            if (string.IsNullOrEmpty(chosen) && ctx.AttemptErrors.Count > 0)
                chosen = ctx.AttemptErrors[ctx.AttemptErrors.Count - 1];
            if (string.IsNullOrEmpty(chosen)) chosen = ctx.Error;
            if (string.IsNullOrEmpty(chosen) && ctx.AttemptErrors.Count > 0)
                chosen = string.Join("；", ctx.AttemptErrors.ToArray());
            return chosen;
        }

        private static List<string> BuildPasswords(FallbackRequest request)
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(request.KnownPassword) && seen.Add(request.KnownPassword))
                list.Add(request.KnownPassword);
            if (request.Candidates != null)
                foreach (var candidate in request.Candidates)
                    if (!string.IsNullOrEmpty(candidate) && seen.Add(candidate)) list.Add(candidate);
            return list;
        }

        private static Dictionary<string, string> BuildRenameMap(FallbackRequest request)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (request.Config == null || !request.RulesOn) return map;
            foreach (var item in request.Config.GetList("renameExt"))
            {
                var key = Regex.Replace(item ?? "", "<--->.*", "");
                var value = Regex.Replace(item ?? "", ".+<--->", "");
                if (string.IsNullOrEmpty(key)) continue;
                map[key.ToLowerInvariant()] = (value ?? "").ToLowerInvariant();
            }
            return map;
        }

        private static string DetectRarFormat(FallbackRequest request)
        {
            var fmt = (request.DetectedFormat ?? "").Trim().ToUpperInvariant();
            if (fmt.StartsWith("RAR", StringComparison.Ordinal))
                return fmt == "RAR5" ? "RAR5" : "RAR4";
            string magic = "";
            try { magic = EmbeddedArchive.NativeMagic(request.Archive); }
            catch { magic = ""; }
            if (magic == "RAR5" || magic == "RAR4") return magic;
            try
            {
                var detected = ArchiveDetect.MagicFormat(request.Archive);
                if (detected == "RAR5") return "RAR5";
                if (detected == "RAR4" || detected == "RAR") return "RAR4";
            }
            catch { }
            return "";
        }

        private static WinRarTools FindTools(ConfigSnapshot config)
        {
            var tools = new WinRarTools();
            FindWinRar(config, tools);
            tools.Bsdtar = FindBsdtar(config);
            return tools;
        }

        private static void FindWinRar(ConfigSnapshot config, WinRarTools tools)
        {
            var dirs = new List<string>();
            var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string> addDir = dir =>
            {
                if (string.IsNullOrEmpty(dir)) return;
                try
                {
                    var full = Path.GetFullPath(dir);
                    if (seenDirs.Add(full)) dirs.Add(full);
                }
                catch { }
            };
            var configured = config.ResolvePath("winrarDir");
            if (!string.IsNullOrEmpty(configured))
            {
                if (Directory.Exists(configured)) addDir(configured);
                else if (File.Exists(configured))
                {
                    ApplyConfiguredWinRarFile(configured, tools);
                    if (tools.WinRar != "" || tools.UnRar != "") return;
                }
            }
            if (!string.IsNullOrEmpty(config.AppDir)) addDir(Path.Combine(config.AppDir, "WinRAR"));
            foreach (var key in new[]
            {
                @"SOFTWARE\WinRAR", @"SOFTWARE\WOW6432Node\WinRAR"
            })
            {
                try
                {
                    var value = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + key, "exe64", null)
                        ?? Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + key, "exe32", null);
                    var path = value as string;
                    if (!string.IsNullOrEmpty(path)) addDir(Path.GetDirectoryName(path));
                }
                catch { }
            }
            try
            {
                var value = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\SOFTWARE\WinRAR", "exe64", null)
                    ?? Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\SOFTWARE\WinRAR", "exe32", null);
                var path = value as string;
                if (!string.IsNullOrEmpty(path)) addDir(Path.GetDirectoryName(path));
            }
            catch { }
            foreach (var root in new[]
            {
                Environment.GetEnvironmentVariable("ProgramFiles"),
                Environment.GetEnvironmentVariable("ProgramFiles(x86)")
            })
                if (!string.IsNullOrEmpty(root)) addDir(Path.Combine(root, "WinRAR"));
            foreach (var dir in dirs)
            {
                var winrar = Path.Combine(dir, "WinRAR.exe");
                var unrar = Path.Combine(dir, "UnRAR.exe");
                if (File.Exists(winrar)) tools.WinRar = winrar;
                if (File.Exists(unrar)) tools.UnRar = unrar;
                if (tools.WinRar != "" || tools.UnRar != "") return;
            }
        }

        private static void ApplyConfiguredWinRarFile(string path, WinRarTools tools)
        {
            var name = Path.GetFileName(path);
            var dir = Path.GetDirectoryName(path) ?? "";
            if (string.Equals(name, "UnRAR.exe", StringComparison.OrdinalIgnoreCase))
            {
                tools.UnRar = path;
                var winrar = Path.Combine(dir, "WinRAR.exe");
                if (File.Exists(winrar)) tools.WinRar = winrar;
            }
            else if (string.Equals(name, "WinRAR.exe", StringComparison.OrdinalIgnoreCase))
            {
                tools.WinRar = path;
                var unrar = Path.Combine(dir, "UnRAR.exe");
                if (File.Exists(unrar)) tools.UnRar = unrar;
            }
        }

        private static string FindBsdtar(ConfigSnapshot config)
        {
            var configured = config.ResolvePath("bsdtarExe");
            if (!string.IsNullOrEmpty(configured) && Directory.Exists(configured))
                configured = Path.Combine(configured, "tar.exe");
            if (!string.IsNullOrEmpty(configured) && File.Exists(configured)) return configured;
            if (!string.IsNullOrEmpty(config.AppDir))
            {
                var local = Path.Combine(config.AppDir, "tar.exe");
                if (File.Exists(local)) return local;
            }
            var windows = Environment.GetEnvironmentVariable("SystemRoot");
            if (string.IsNullOrEmpty(windows)) windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrEmpty(windows))
            {
                var system = Path.Combine(windows, "System32", "tar.exe");
                if (File.Exists(system)) return system;
            }
            return null;
        }

        private static BoundedOutcome RunBounded(RunState ctx, string exe, string args, int timeoutMs, string stage, string engine)
        {
            var sw = Stopwatch.StartNew();
            var timedOut = false;
            var externalCancelled = false;
            var lastProgress = 0L;
            SevenZipRunResult run = null;
            try
            {
                run = ctx.Request.Run(exe, args, () =>
                {
                    if (ctx.Request.Cancel != null && ctx.Request.Cancel())
                    {
                        externalCancelled = true;
                        return true;
                    }
                    if (timeoutMs > 0 && sw.ElapsedMilliseconds > timeoutMs)
                    {
                        timedOut = true;
                        return true;
                    }
                    if (sw.ElapsedMilliseconds - lastProgress >= 500)
                    {
                        lastProgress = sw.ElapsedMilliseconds;
                        ctx.Report(stage, engine, 0, 0, sw.ElapsedMilliseconds);
                    }
                    return false;
                });
            }
            catch (Exception ex)
            {
                run = new SevenZipRunResult { Started = false, Error = ex.Message, ExitCode = -1 };
            }
            var cancelled = externalCancelled || (ctx.Request.Cancel != null && ctx.Request.Cancel());
            if (run == null) run = new SevenZipRunResult { Started = false, Error = "引擎没有返回结果", ExitCode = -1 };
            var outcome = new BoundedOutcome { Run = run };
            if (cancelled)
            {
                outcome.Cancelled = true;
                return outcome;
            }
            if (timedOut && run.Cancelled)
            {
                outcome.TimedOut = true;
                return outcome;
            }
            if (run.Cancelled)
            {
                outcome.Cancelled = true;
                return outcome;
            }
            ctx.Report(stage + "-done", engine, 0, 0, sw.ElapsedMilliseconds);
            return outcome;
        }

        private static string OutputText(SevenZipRunResult run)
        {
            if (run == null) return "";
            return (run.Output ?? "") + "\n" + (run.Diagnostics ?? "");
        }

        private static FallbackResult Failed(FallbackResult result, string error, FailureKind kind, string engine = "")
        {
            result.Kind = AttemptKind.Failed;
            result.Error = error ?? "";
            result.Failure = kind;
            result.Engine = engine;
            return result;
        }

        private static string BoundedError(string engine, BoundedOutcome outcome)
        {
            if (outcome.TimedOut) return engine + " 超时";
            if (outcome.Cancelled) return engine + " 已取消";
            if (!outcome.Run.Started) return "无法启动 " + engine + (string.IsNullOrEmpty(outcome.Run.Error) ? "" : "：" + outcome.Run.Error);
            return "";
        }

        // ===== bsdtar 路径 =====
        private static FallbackResult TryBsdtar(RunState ctx)
        {
            var result = new FallbackResult { Engine = "bsdtar" };
            if (ctx.DetectedRar != "") return result;
            var ext = Path.GetExtension(ctx.Request.Archive ?? "").TrimStart('.').ToLowerInvariant();
            if (ext == "rar") return result;
            if (ext == "mp4" && !ArchiveDetect.IsArchiveFile(ctx.Request.Archive)) return result;
            var tool = ctx.Tools.Bsdtar;
            if (string.IsNullOrEmpty(tool))
            {
                result.Kind = AttemptKind.Unsupported;
                result.Failure = FailureKind.MissingEngine;
                result.Error = "未找到 bsdtar";
                ctx.SetFailure(FailureKind.MissingEngine, result.Error);
                return result;
            }
            if (Directory.Exists(ctx.Request.Archive)) return result;

            ctx.Report("list", "bsdtar", 0, 0, 0);
            var preview = RunBounded(ctx, tool, "-tvf " + PathUtil.QuoteArg(ctx.Request.Archive), ctx.Request.ListTimeoutMs, "list", "bsdtar");
            if (preview.Cancelled) return new FallbackResult { Kind = AttemptKind.Cancelled, Engine = "bsdtar" };
            ctx.Attempted = true;
            if (preview.TimedOut)
            {
                ctx.SetFailure(FailureKind.Timeout, "bsdtar 列目录超时");
                return Failed(result, "bsdtar 列目录超时", FailureKind.Timeout, "bsdtar");
            }
            if (!preview.Run.Started)
            {
                ctx.SetFailure(FailureKind.MissingEngine, BoundedError("bsdtar", preview));
                return Failed(result, BoundedError("bsdtar", preview), FailureKind.MissingEngine, "bsdtar");
            }
            var previewText = OutputText(preview.Run);
            if (preview.Run.ExitCode != 0)
            {
                string reason;
                var kind = FailureClassifier.ClassifyBsdtar(previewText, preview.Run.ExitCode, out reason);
                if (reason == "") reason = "bsdtar 无法读取压缩包（退出码 " + preview.Run.ExitCode + "）";
                ctx.SetFailure(kind, reason);
                return Failed(result, reason, kind, "bsdtar");
            }
            var listing = preview.Run.Output ?? "";
            if (ArchiveLinkGuard.ContainsBsdtarLinks(listing))
            {
                ctx.UnsafeArchive = true;
                ctx.SetFailure(FailureKind.LinkRejected, "bsdtar 压缩包含链接条目，已跳过（防止写出临时目录）");
                return Failed(result, "bsdtar 压缩包含链接条目，已跳过（防止写出临时目录）", FailureKind.LinkRejected, "bsdtar");
            }

            string first = null;
            long total = 0;
            foreach (var raw in listing.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw;
                var m = Regex.Match(line, @"^\S+\s+\S+\s+\S+\s+\S+\s+(\d+)\s+.*?\s+\d{2}:\d{2}\s+(.*)$");
                if (!m.Success) continue;
                var name = m.Groups[2].Value;
                if (name.EndsWith("/", StringComparison.Ordinal)) continue;
                long size;
                long.TryParse(m.Groups[1].Value, out size);
                total += size;
                if (first == null) first = name;
            }

            var pwds = new List<string>(ctx.Passwords);
            var found = "";
            var foundIdx = 0;
            if (pwds.Count > 0)
            {
                // 先不带密码试读第一个条目：未加密包不需要密码，避免把库里的第一个候选误当成命中。
                var unencrypted = false;
                if (first != null && !first.StartsWith("-", StringComparison.Ordinal))
                {
                    var probe = RunBounded(ctx, tool,
                        "-xOf " + PathUtil.QuoteArg(ctx.Request.Archive) + " " + PathUtil.QuoteArg(first),
                        0, "verify", "bsdtar");
                    if (probe.Cancelled) return new FallbackResult { Kind = AttemptKind.Cancelled, Engine = "bsdtar" };
                    if (probe.Run.Started && probe.Run.ExitCode == 0) unencrypted = true;
                }
                if (unencrypted)
                {
                    pwds.Clear();
                }
                else if (first == null || first.StartsWith("-", StringComparison.Ordinal))
                {
                    ctx.SetFailure(FailureKind.WrongPassword, "bsdtar 无法识别密码");
                    return Failed(result, "bsdtar 无法识别密码", FailureKind.WrongPassword, "bsdtar");
                }
                else
                {
                    ctx.AddStep("bsdtar: 尝试 " + pwds.Count + " 个候选密码");
                    for (var i = 0; i < pwds.Count; i++)
                    {
                        if (ctx.Request.Cancel != null && ctx.Request.Cancel())
                            return new FallbackResult { Kind = AttemptKind.Cancelled, Engine = "bsdtar" };
                        var pwd = pwds[i];
                        ctx.Report("password", "bsdtar", i + 1, pwds.Count, 0);
                        var verify = RunBounded(ctx, tool,
                            "--passphrase " + PathUtil.QuoteArg(pwd) + " -xOf " + PathUtil.QuoteArg(ctx.Request.Archive)
                            + " " + PathUtil.QuoteArg(first),
                            ctx.Request.VerifyTimeoutMs, "verify", "bsdtar");
                        if (verify.Cancelled) return new FallbackResult { Kind = AttemptKind.Cancelled, Engine = "bsdtar" };
                        ctx.Attempted = true;
                        if (verify.TimedOut)
                        {
                            ctx.SetFailure(FailureKind.Timeout, "bsdtar 密码验证超时");
                            return Failed(result, "bsdtar 密码验证超时", FailureKind.Timeout, "bsdtar");
                        }
                        if (verify.Run.Started && verify.Run.ExitCode == 0)
                        {
                            found = pwd;
                            foundIdx = i + 1;
                            break;
                        }
                        string reason;
                        var kind = FailureClassifier.ClassifyBsdtar(OutputText(verify.Run), verify.Run.ExitCode, out reason);
                        if (kind == FailureKind.UnsupportedFormat || kind == FailureKind.Crc || kind == FailureKind.Permission)
                            ctx.SetFailure(kind, reason);
                    }
                    if (found == "")
                    {
                        if (ctx.Failure == FailureKind.None)
                            ctx.SetFailure(FailureKind.WrongPassword, "bsdtar 无法识别密码");
                        var reason = ctx.Failure == FailureKind.WrongPassword ? "bsdtar 无法识别密码" : ctx.Error;
                        return Failed(result, reason, ctx.Failure, "bsdtar");
                    }
                    ctx.AddStep("密码匹配: 第 " + foundIdx + " / " + pwds.Count + " 个（bsdtar）");
                    ctx.AcceptPassword(found, "bsdtar");
                }
            }

            var staging = OutputCommit.Temporary(ctx.Request.Root);
            try
            {
                var args = (found == "" ? "" : "--passphrase " + PathUtil.QuoteArg(found) + " ")
                    + "-xf " + PathUtil.QuoteArg(ctx.Request.Archive) + " -C " + PathUtil.QuoteArg(staging);
                ctx.AddStep("bsdtar: 解压 -> " + staging);
                ctx.Report("extract", "bsdtar", 0, 0, 0);
                var extract = RunBounded(ctx, tool, args, ctx.Request.ExtractTimeoutMs, "extract", "bsdtar");
                if (extract.Cancelled)
                {
                    OutputCommit.Clean(staging);
                    return new FallbackResult { Kind = AttemptKind.Cancelled, Engine = "bsdtar" };
                }
                ctx.Attempted = true;
                if (extract.TimedOut)
                {
                    OutputCommit.Clean(staging);
                    ctx.SetFailure(FailureKind.Timeout, "bsdtar 解压超时");
                    return Failed(result, "bsdtar 解压超时", FailureKind.Timeout, "bsdtar");
                }
                if (!extract.Run.Started)
                {
                    OutputCommit.Clean(staging);
                    var msg = BoundedError("bsdtar", extract);
                    ctx.SetFailure(FailureKind.MissingEngine, msg);
                    return Failed(result, msg, FailureKind.MissingEngine, "bsdtar");
                }
                var text = OutputText(extract.Run);
                if (extract.Run.ExitCode != 0)
                {
                    string reason;
                    var kind = FailureClassifier.ClassifyBsdtar(text, extract.Run.ExitCode, out reason);
                    if (reason == "") reason = "bsdtar 解压失败";
                    OutputCommit.Clean(staging);
                    ctx.SetFailure(kind, reason);
                    return Failed(result, reason, kind, "bsdtar");
                }
                var link = ArchiveLinkGuard.FindExtractedLink(staging);
                if (link != null)
                {
                    OutputCommit.Clean(staging);
                    ctx.UnsafeArchive = true;
                    ctx.SetFailure(FailureKind.LinkRejected, "bsdtar 解压出链接条目，已拒绝");
                    return Failed(result, "bsdtar 解压出链接条目，已拒绝", FailureKind.LinkRejected, "bsdtar");
                }
                if (Directory.GetFileSystemEntries(staging).Length == 0)
                {
                    OutputCommit.Clean(staging);
                    ctx.SetFailure(FailureKind.NoOutput, "bsdtar 解压失败");
                    return Failed(result, "bsdtar 解压失败", FailureKind.NoOutput, "bsdtar");
                }
                result.Kind = AttemptKind.Succeeded;
                result.Output = staging;
                result.ExtractedPassword = found;
                result.Error = "";
                result.Failure = FailureKind.None;
                return result;
            }
            catch
            {
                try { OutputCommit.Clean(staging); } catch { }
                throw;
            }
        }

        // ===== WinRAR / UnRAR 路径 =====
        private static string FindRenameRule(RunState ctx, string name, out string target, out int length)
        {
            target = "";
            length = 0;
            if (ctx.RenameExtMap == null) return null;
            foreach (var kv in ctx.RenameExtMap)
            {
                var suffix = "." + kv.Key;
                if (suffix.Length <= length) continue;
                if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
                length = suffix.Length;
                target = kv.Value;
            }
            return target == "" ? null : target;
        }

        private static bool IsArchiveExt(RunState ctx, string ext)
        {
            return ArchiveExtensions.IsArchiveExt(ext, ctx.Request.Config.GetList("ext"));
        }

        private static FallbackResult TryRarEngines(RunState ctx, bool winrarOnly)
        {
            var result = new FallbackResult();
            var tools = ctx.Tools;
            if (Directory.Exists(ctx.Request.Archive)) return result;
            var ext = Path.GetExtension(ctx.Request.Archive ?? "").TrimStart('.').ToLowerInvariant();
            if (ext == "mp4" && !ArchiveDetect.IsArchiveFile(ctx.Request.Archive)) return result;
            if (string.IsNullOrEmpty(tools.WinRar) && string.IsNullOrEmpty(tools.UnRar))
            {
                var prefix = ctx.DetectedRar != "" ? "已识别为 " + ctx.DetectedRar + "，但" : "";
                var msg = prefix + "未找到 WinRAR/UnRAR，无法尝试 fallback（可在「备用工具」页指定 WinRAR 安装位置）";
                ctx.SetFailure(FailureKind.MissingEngine, msg);
                return Failed(result, msg, FailureKind.MissingEngine, "WinRAR/UnRAR");
            }

            var name = Path.GetFileName(ctx.Request.Archive);
            var nameNoExt = Path.GetFileNameWithoutExtension(name);
            string targetExt = "";
            string renameTarget;
            int renameLength;
            if (ctx.DetectedRar != "")
            {
                targetExt = "rar";
            }
            else if (FindRenameRule(ctx, name, out renameTarget, out renameLength) != null)
            {
                targetExt = (renameTarget ?? "").ToLowerInvariant();
                nameNoExt = name.Substring(0, name.Length - renameLength);
            }
            if (targetExt == "")
            {
                if (IsArchiveExt(ctx, ext)) targetExt = ext;
                else return result;
            }
            if (!IsArchiveExt(ctx, targetExt)) return result;

            var candidates = new List<string> { targetExt };
            if (ctx.DetectedRar == "")
            {
                foreach (var value in new[] { "zip", "rar" })
                    if (IsArchiveExt(ctx, value) && !string.Equals(value, ext, StringComparison.OrdinalIgnoreCase)
                        && !candidates.Contains(value))
                        candidates.Add(value);
            }

            if (ctx.Passwords.Count == 0)
            {
                if (ctx.HeaderEncrypted)
                {
                    var msg = "已识别为 " + ctx.DetectedRar + " 加密头，但没有可用密码";
                    ctx.SetFailure(FailureKind.NoPassword, msg);
                    return Failed(result, msg, FailureKind.NoPassword, "WinRAR/UnRAR");
                }
                // 未加密/未知：给 WinRAR/UnRAR 一次空密码尝试；加密包会明确失败，不会挂起等待 stdin。
                ctx.Passwords.Add("");
            }

            var pwds = ctx.Passwords;
            var tried = "";
            var lastPasswordFailure = FailureKind.None;
            var lastPasswordReason = "";
            foreach (var candidate in candidates)
            {
                if (ctx.UnsafeArchive) break;
                if (candidate == "zip" && string.IsNullOrEmpty(tools.WinRar)) continue;
                if (candidate == "rar" && string.IsNullOrEmpty(tools.WinRar) && string.IsNullOrEmpty(tools.UnRar)) continue;

                if (candidate == "rar" && !string.IsNullOrEmpty(tools.UnRar))
                {
                    var unrar = TryUnRar(ctx, nameNoExt, pwds);
                    if (unrar.Kind == AttemptKind.Succeeded || unrar.Kind == AttemptKind.Cancelled)
                        return unrar;
                    if (ctx.UnsafeArchive)
                        return Failed(result, ctx.Error, FailureKind.LinkRejected, "UnRAR");
                    if (unrar.Error != "") { ctx.AddError(unrar.Error); lastPasswordReason = unrar.Error; lastPasswordFailure = unrar.Failure; }
                    tried += (tried == "" ? "" : "/") + "UnRAR rar(" + pwds.Count + ")";
                    if (string.IsNullOrEmpty(tools.WinRar)) continue;
                }
                if (string.IsNullOrEmpty(tools.WinRar)) continue;
                var wr = TryWinRarCandidate(ctx, nameNoExt, candidate, pwds);
                if (wr.Kind == AttemptKind.Succeeded || wr.Kind == AttemptKind.Cancelled)
                    return wr;
                if (ctx.UnsafeArchive)
                    return Failed(result, ctx.Error, FailureKind.LinkRejected, "WinRAR");
                if (wr.Error != "") { ctx.AddError(wr.Error); lastPasswordFailure = wr.Failure; lastPasswordReason = wr.Error; }
                tried += (tried == "" ? "" : "/") + "WinRAR " + candidate + "(" + pwds.Count + ")";
            }

            if (ctx.Request.Cancel != null && ctx.Request.Cancel())
                return new FallbackResult { Kind = AttemptKind.Cancelled };

            if (ctx.HeaderEncrypted)
            {
                var msg = ctx.Passwords.Count <= 1 && ctx.Passwords.Count > 0 && ctx.Passwords[0] == ""
                    ? "已识别为 " + ctx.DetectedRar + " 加密头，但没有可用密码"
                    : "已识别为 " + ctx.DetectedRar + " 加密头，密码错误或没有可用密码（已尝试 " + ctx.Passwords.Count + " 个）";
                ctx.SetFailure(ctx.Passwords.Count > 0 && ctx.Passwords[0] != "" ? FailureKind.WrongPassword : FailureKind.NoPassword, msg);
                return Failed(result, msg, ctx.Failure, "WinRAR/UnRAR");
            }
            if (ctx.Failure == FailureKind.LinkRejected || ctx.Failure == FailureKind.Timeout
                || ctx.Failure == FailureKind.Permission || ctx.Failure == FailureKind.Crc
                || ctx.Failure == FailureKind.UnsupportedFormat)
            {
                return Failed(result, ctx.Error, ctx.Failure, "WinRAR/UnRAR");
            }
            if (lastPasswordFailure != FailureKind.None && lastPasswordReason != "")
            {
                ctx.SetFailure(lastPasswordFailure, lastPasswordReason);
                return Failed(result, lastPasswordReason, lastPasswordFailure, "WinRAR/UnRAR");
            }
            var generic = "已尝试 WinRAR 解压 " + (tried == "" ? "（无可用目标后缀）" : tried) + "，仍失败";
            ctx.SetFailure(FailureKind.WrongPassword, generic);
            return Failed(result, generic, FailureKind.WrongPassword, "WinRAR/UnRAR");
        }

        private static string CreateAlias(RunState ctx, string archive, string nameNoExt, string candidateExt)
        {
            var linkDir = OutputCommit.Temporary(ctx.Request.Root);
            var alias = Path.Combine(linkDir, nameNoExt + "." + candidateExt);
            try
            {
                var source = Path.GetFullPath(archive);
                var target = Path.GetFullPath(alias);
                if (!CreateHardLinkW(target, source, IntPtr.Zero))
                {
                    try { File.Copy(source, target, false); }
                    catch
                    {
                        try { OutputCommit.Clean(linkDir); } catch { }
                        return null;
                    }
                }
                return alias;
            }
            catch
            {
                try { OutputCommit.Clean(linkDir); } catch { }
                return null;
            }
        }

        private static void CleanupAlias(string alias)
        {
            if (string.IsNullOrEmpty(alias)) return;
            try
            {
                var dir = Path.GetDirectoryName(alias);
                if (!string.IsNullOrEmpty(dir)) OutputCommit.Clean(dir);
            }
            catch { }
        }

        private static FallbackResult TryUnRar(RunState ctx, string nameNoExt, List<string> pwds)
        {
            string alias = null;
            var result = new FallbackResult { Engine = "UnRAR" };
            var unrar = ctx.Tools.UnRar;
            if (string.IsNullOrEmpty(unrar))
            {
                result.Kind = AttemptKind.Unsupported;
                result.Failure = FailureKind.MissingEngine;
                result.Error = "未找到 UnRAR";
                return result;
            }
            alias = CreateAlias(ctx, ctx.Request.Archive, nameNoExt, "rar");
            if (alias == null)
            {
                result.Kind = AttemptKind.Failed;
                result.Failure = FailureKind.Permission;
                result.Error = "UnRAR 无法创建临时别名文件";
                return result;
            }
            try
            {
                var directMode = ctx.HeaderEncrypted;
                var first = "";
                var linkPrechecked = false;
                var lastError = "";
                var lastFailure = FailureKind.None;
                if (!directMode)
                {
                    ctx.Report("list", "UnRAR", 0, 0, 0);
                    var lb = RunBounded(ctx, unrar, "lb -p- " + PathUtil.QuoteArg(alias), ctx.Request.ListTimeoutMs, "list", "UnRAR");
                    if (lb.Cancelled) return new FallbackResult { Kind = AttemptKind.Cancelled, Engine = "UnRAR" };
                    ctx.Attempted = true;
                    if (lb.TimedOut)
                    {
                        ctx.SetFailure(FailureKind.Timeout, "UnRAR 列目录超时");
                        return Failed(result, "UnRAR 列目录超时", FailureKind.Timeout, "UnRAR");
                    }
                    if (!lb.Run.Started)
                    {
                        var msg = BoundedError("UnRAR", lb);
                        ctx.SetFailure(FailureKind.MissingEngine, msg);
                        return Failed(result, msg, FailureKind.MissingEngine, "UnRAR");
                    }
                    var lbText = OutputText(lb.Run);
                    if (lb.Run.ExitCode != 0)
                    {
                        if (Regex.IsMatch(lbText, @"(?i)password|encrypted"))
                        {
                            directMode = true;
                            ctx.HeaderEncrypted = true;
                            ctx.AddStep("UnRAR: 无法非交互列目录（加密头），改为按候选密码直接解压验证");
                        }
                        else
                        {
                            string reason;
                            var kind = FailureClassifier.ClassifyUnrar(lbText, lb.Run.ExitCode, out reason);
                            if (reason == "") reason = "UnRAR 无法列目录（退出码 " + lb.Run.ExitCode + "）";
                            ctx.SetFailure(kind, reason);
                            return Failed(result, reason, kind, "UnRAR");
                        }
                    }
                    else
                    {
                        foreach (var raw in lb.Run.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            var line = raw.Trim();
                            if (line == "") continue;
                            first = line;
                            break;
                        }
                        if (first == "" || first.StartsWith("-", StringComparison.Ordinal))
                        {
                            ctx.SetFailure(FailureKind.UnsupportedFormat, "UnRAR 无法读取压缩包条目");
                            return Failed(result, "UnRAR 无法读取压缩包条目", FailureKind.UnsupportedFormat, "UnRAR");
                        }
                    }
                }

                if (!directMode)
                {
                    var lt = RunBounded(ctx, unrar, "lt -p- " + PathUtil.QuoteArg(alias), ctx.Request.ListTimeoutMs, "list", "UnRAR");
                    if (lt.Cancelled) return new FallbackResult { Kind = AttemptKind.Cancelled, Engine = "UnRAR" };
                    ctx.Attempted = true;
                    if (lt.TimedOut)
                    {
                        ctx.SetFailure(FailureKind.Timeout, "UnRAR 技术列表超时");
                        return Failed(result, "UnRAR 技术列表超时", FailureKind.Timeout, "UnRAR");
                    }
                    if (!lt.Run.Started)
                    {
                        var msg = BoundedError("UnRAR", lt);
                        ctx.SetFailure(FailureKind.MissingEngine, msg);
                        return Failed(result, msg, FailureKind.MissingEngine, "UnRAR");
                    }
                    if (ArchiveLinkGuard.ContainsUnrarLinks(OutputText(lt.Run)))
                    {
                        ctx.UnsafeArchive = true;
                        ctx.SetFailure(FailureKind.LinkRejected, "UnRAR 压缩包含链接条目，已跳过");
                        return Failed(result, "UnRAR 压缩包含链接条目，已跳过", FailureKind.LinkRejected, "UnRAR");
                    }
                    linkPrechecked = lt.Run.ExitCode == 0;
                }

                if (!directMode)
                {
                    // 未加密包 + 密码库候选时，先确认无需密码，避免把第一个库候选误当命中密码。
                    var noPass = RunBounded(ctx, unrar,
                        "p -inul -p- " + PathUtil.QuoteArg(alias) + " " + PathUtil.QuoteArg(first),
                        ctx.Request.VerifyTimeoutMs, "verify", "UnRAR");
                    if (noPass.Cancelled) return new FallbackResult { Kind = AttemptKind.Cancelled, Engine = "UnRAR" };
                    ctx.Attempted = true;
                    if (noPass.TimedOut)
                    {
                        ctx.SetFailure(FailureKind.Timeout, "UnRAR 密码验证超时");
                        return Failed(result, "UnRAR 密码验证超时", FailureKind.Timeout, "UnRAR");
                    }
                    if (noPass.Run.Started && noPass.Run.ExitCode == 0)
                    {
                        pwds = new List<string> { "" };
                        ctx.AddStep("UnRAR: 未加密，无需密码");
                    }
                }
                var found = "";
                var foundIdx = 0;
                var foundAny = false;
                if (directMode || pwds.Count != 1 || pwds[0] != "")
                    ctx.AddStep("UnRAR: 尝试 " + pwds.Count + " 个候选密码（rar）");
                if (directMode)
                    ctx.AddStep("UnRAR: 加密头无法列目录，按候选密码验证后再解压");
                for (var i = 0; i < pwds.Count; i++)
                {
                    if (ctx.Request.Cancel != null && ctx.Request.Cancel())
                        return new FallbackResult { Kind = AttemptKind.Cancelled, Engine = "UnRAR" };
                    var pwd = pwds[i];
                    ctx.Report("password", "UnRAR", i + 1, pwds.Count, 0);
                    var passArg = pwd == "" ? "-p-" : PathUtil.QuoteArg("-p" + pwd);
                    BoundedOutcome attempt;
                    if (directMode)
                    {
                        attempt = RunBounded(ctx, unrar, "lt " + passArg + " " + PathUtil.QuoteArg(alias),
                            ctx.Request.ListTimeoutMs, "verify", "UnRAR");
                    }
                    else
                    {
                        attempt = RunBounded(ctx, unrar,
                            "p -inul " + passArg + " " + PathUtil.QuoteArg(alias) + " " + PathUtil.QuoteArg(first),
                            ctx.Request.VerifyTimeoutMs, "verify", "UnRAR");
                    }
                    if (attempt.Cancelled) return new FallbackResult { Kind = AttemptKind.Cancelled, Engine = "UnRAR" };
                    ctx.Attempted = true;
                    if (attempt.TimedOut)
                    {
                        ctx.SetFailure(FailureKind.Timeout, directMode ? "UnRAR 加密头验证超时" : "UnRAR 密码验证超时");
                        return Failed(result, ctx.Error, FailureKind.Timeout, "UnRAR");
                    }
                    if (!attempt.Run.Started)
                    {
                        var msg = BoundedError("UnRAR", attempt);
                        ctx.SetFailure(FailureKind.MissingEngine, msg);
                        return Failed(result, msg, FailureKind.MissingEngine, "UnRAR");
                    }
                    var attemptText = OutputText(attempt.Run);
                    if (attempt.Run.ExitCode == 0)
                    {
                        if (directMode && ArchiveLinkGuard.ContainsUnrarLinks(attemptText))
                        {
                            ctx.UnsafeArchive = true;
                            ctx.SetFailure(FailureKind.LinkRejected, "UnRAR 压缩包含链接条目，已跳过");
                            return Failed(result, "UnRAR 压缩包含链接条目，已跳过", FailureKind.LinkRejected, "UnRAR");
                        }
                        found = pwd;
                        foundIdx = i + 1;
                        foundAny = true;
                        break;
                    }
                    string reason;
                    var kind = FailureClassifier.ClassifyUnrar(attemptText, attempt.Run.ExitCode, out reason);
                    if (reason != "") { lastError = reason; lastFailure = kind; }
                    if (kind != FailureKind.WrongPassword && kind != FailureKind.None)
                    {
                        // 非密码错误（格式/权限/CRC）继续换候选通常无意义，记录后结束。
                        if (kind == FailureKind.Permission || kind == FailureKind.Crc || kind == FailureKind.UnsupportedFormat)
                        {
                            ctx.SetFailure(kind, reason);
                            return Failed(result, reason, kind, "UnRAR");
                        }
                    }
                }
                if (!foundAny)
                {
                    var msg = ctx.HeaderEncrypted
                        ? "已识别为 " + ctx.DetectedRar + " 加密头，密码错误或没有可用密码（已尝试 " + pwds.Count + " 个）"
                        : (lastError != "" ? lastError : "UnRAR 无法识别密码");
                    var kind = lastFailure != FailureKind.None ? lastFailure : FailureKind.WrongPassword;
                    ctx.SetFailure(kind, msg);
                    return Failed(result, msg, kind, "UnRAR");
                }
                ctx.AddStep("密码匹配: 第 " + foundIdx + " / " + pwds.Count + " 个（UnRAR）");
                if (found != ctx.Request.KnownPassword) ctx.AcceptPassword(found, "UnRAR");

                // 若 lt -p- 未能列出（例如加密信息不可读），拿到密码后再预检一次链接条目。
                if (!directMode && !linkPrechecked)
                {
                    var checkPassArg = found == "" ? "-p-" : PathUtil.QuoteArg("-p" + found);
                    var check = RunBounded(ctx, unrar, "lt " + checkPassArg + " " + PathUtil.QuoteArg(alias),
                        ctx.Request.ListTimeoutMs, "list", "UnRAR");
                    if (check.Cancelled) return new FallbackResult { Kind = AttemptKind.Cancelled, Engine = "UnRAR" };
                    if (check.Run.Started && check.Run.ExitCode == 0
                        && ArchiveLinkGuard.ContainsUnrarLinks(OutputText(check.Run)))
                    {
                        ctx.UnsafeArchive = true;
                        ctx.SetFailure(FailureKind.LinkRejected, "UnRAR 压缩包含链接条目，已跳过");
                        return Failed(result, "UnRAR 压缩包含链接条目，已跳过", FailureKind.LinkRejected, "UnRAR");
                    }
                }

                var staging = OutputCommit.Temporary(ctx.Request.Root);
                try
                {
                    var extractPass = found == "" ? "-p-" : PathUtil.QuoteArg("-p" + found);
                    ctx.Report("extract", "UnRAR", foundIdx, pwds.Count, 0);
                    var extract = RunBounded(ctx, unrar,
                        "x -o+ -y " + extractPass + " " + PathUtil.QuoteArg(alias) + " " + PathUtil.QuoteArg(staging + "\\"),
                        ctx.Request.ExtractTimeoutMs, "extract", "UnRAR");
                    if (extract.Cancelled)
                    {
                        OutputCommit.Clean(staging);
                        return new FallbackResult { Kind = AttemptKind.Cancelled, Engine = "UnRAR" };
                    }
                    if (extract.TimedOut)
                    {
                        OutputCommit.Clean(staging);
                        ctx.SetFailure(FailureKind.Timeout, "UnRAR 解压超时");
                        return Failed(result, "UnRAR 解压超时", FailureKind.Timeout, "UnRAR");
                    }
                    if (!extract.Run.Started)
                    {
                        OutputCommit.Clean(staging);
                        var msg = BoundedError("UnRAR", extract);
                        ctx.SetFailure(FailureKind.MissingEngine, msg);
                        return Failed(result, msg, FailureKind.MissingEngine, "UnRAR");
                    }
                    var entries = Directory.GetFileSystemEntries(staging).Length;
                    if (entries == 0 || (extract.Run.ExitCode != 0 && extract.Run.ExitCode != 1))
                    {
                        var text = OutputText(extract.Run);
                        string reason;
                        var kind = FailureClassifier.ClassifyUnrar(text, extract.Run.ExitCode, out reason);
                        if (reason == "") reason = "UnRAR 解压失败";
                        OutputCommit.Clean(staging);
                        ctx.SetFailure(kind, reason);
                        return Failed(result, reason, kind, "UnRAR");
                    }
                    var link = ArchiveLinkGuard.FindExtractedLink(staging);
                    if (link != null)
                    {
                        OutputCommit.Clean(staging);
                        ctx.UnsafeArchive = true;
                        ctx.SetFailure(FailureKind.LinkRejected, "UnRAR 解压出链接条目，已拒绝");
                        return Failed(result, "UnRAR 解压出链接条目，已拒绝", FailureKind.LinkRejected, "UnRAR");
                    }
                    result.Kind = AttemptKind.Succeeded;
                    result.Output = staging;
                    result.ExtractedPassword = found;
                    result.Error = "";
                    result.Failure = FailureKind.None;
                    return result;
                }
                catch
                {
                    try { OutputCommit.Clean(staging); } catch { }
                    throw;
                }
            }
            finally
            {
                CleanupAlias(alias);
            }
        }

        private static bool PrecheckWinRarLinks(RunState ctx, string archive, string pwd)
        {
            if (string.IsNullOrEmpty(ctx.Request.SevenZipExe) || !File.Exists(ctx.Request.SevenZipExe)) return true;
            var passArg = pwd == "" ? "-p-" : PathUtil.QuoteArg("-p" + pwd);
            var check = RunBounded(ctx, ctx.Request.SevenZipExe,
                "l -slt -y " + passArg + " " + PathUtil.QuoteArg(archive),
                ctx.Request.ListTimeoutMs, "list", "WinRAR");
            if (check.Cancelled) return false;
            if (check.TimedOut || !check.Run.Started) return true;
            // 7-Zip 列加密包时即使已给出正确密码也可能返回退出码 2，但列表文本仍包含完整条目元数据。
            if (ArchiveLinkGuard.Contains7zLinks(OutputText(check.Run)))
            {
                ctx.UnsafeArchive = true;
                ctx.SetFailure(FailureKind.LinkRejected, "WinRAR 压缩包含链接条目，已跳过（防止写出临时目录）");
                return false;
            }
            return true;
        }

        private static FallbackResult TryWinRarCandidate(RunState ctx, string nameNoExt, string candidateExt, List<string> pwds)
        {
            var result = new FallbackResult { Engine = "WinRAR" };
            var winrar = ctx.Tools.WinRar;
            if (string.IsNullOrEmpty(winrar))
            {
                result.Kind = AttemptKind.Unsupported;
                result.Failure = FailureKind.MissingEngine;
                result.Error = "未找到 WinRAR";
                return result;
            }
            var alias = CreateAlias(ctx, ctx.Request.Archive, nameNoExt, candidateExt);
            if (alias == null)
            {
                result.Kind = AttemptKind.Failed;
                result.Failure = FailureKind.Permission;
                result.Error = "WinRAR 无法创建临时别名文件";
                return result;
            }
            try
            {
                var lastError = "";
                var lastFailure = FailureKind.None;
                // 用 7-Zip 列表在解压前识别链接条目（-hp 也带密码检查）；WinRAR 自身无无头列表命令。
                var need7zPrecheck = !string.IsNullOrEmpty(ctx.Request.SevenZipExe)
                    && File.Exists(ctx.Request.SevenZipExe);
                var linkChecked = false;
                if (need7zPrecheck && !ctx.HeaderEncrypted)
                {
                    var prelist = RunBounded(ctx, ctx.Request.SevenZipExe,
                        "l -slt -y " + PathUtil.QuoteArg(ctx.Request.Archive),
                        ctx.Request.ListTimeoutMs, "list", "WinRAR");
                    if (prelist.Cancelled) return new FallbackResult { Kind = AttemptKind.Cancelled, Engine = "WinRAR" };
                    if (prelist.TimedOut)
                    {
                        ctx.SetFailure(FailureKind.Timeout, "WinRAR 列表预检超时");
                        return Failed(result, "WinRAR 列表预检超时", FailureKind.Timeout, "WinRAR");
                    }
                    if (prelist.Run.Started)
                    {
                        var preText = OutputText(prelist.Run);
                        if (ArchiveLinkGuard.Contains7zLinks(preText))
                        {
                            ctx.UnsafeArchive = true;
                            ctx.SetFailure(FailureKind.LinkRejected, "WinRAR 压缩包含链接条目，已跳过（防止写出临时目录）");
                            return Failed(result, "WinRAR 压缩包含链接条目，已跳过（防止写出临时目录）", FailureKind.LinkRejected, "WinRAR");
                        }
                        if (prelist.Run.ExitCode == 0)
                        {
                            linkChecked = true;
                            if (!Regex.IsMatch(preText, @"(?im)^[ \t]*Encrypted[ \t]*=[ \t]*\+"))
                            {
                                pwds = new List<string> { "" };
                                ctx.AddStep("WinRAR: 未加密，无需密码");
                            }
                        }
                    }
                }
                if (pwds.Count != 1 || pwds[0] != "")
                    ctx.AddStep("WinRAR: 尝试 " + pwds.Count + " 个候选密码（" + candidateExt + "）");
                for (var i = 0; i < pwds.Count; i++)
                {
                    if (ctx.Request.Cancel != null && ctx.Request.Cancel())
                        return new FallbackResult { Kind = AttemptKind.Cancelled, Engine = "WinRAR" };
                    var pwd = pwds[i];
                    if (need7zPrecheck && !linkChecked)
                    {
                        if (!PrecheckWinRarLinks(ctx, ctx.Request.Archive, pwd))
                        {
                            if (ctx.UnsafeArchive)
                                return Failed(result, ctx.Error, FailureKind.LinkRejected, "WinRAR");
                            if (ctx.Request.Cancel != null && ctx.Request.Cancel())
                                return new FallbackResult { Kind = AttemptKind.Cancelled, Engine = "WinRAR" };
                        }
                    }
                    var staging = OutputCommit.Temporary(ctx.Request.Root);
                    try
                    {
                        ctx.Report("password", "WinRAR", i + 1, pwds.Count, 0);
                        var passArg = pwd == "" ? "-p-" : PathUtil.QuoteArg("-p" + pwd);
                        var args = "x -o+ -y -ibck " + passArg + " " + PathUtil.QuoteArg(alias)
                            + " " + PathUtil.QuoteArg(staging + "\\");
                        ctx.Report("extract", "WinRAR", i + 1, pwds.Count, 0);
                        var extract = RunBounded(ctx, winrar, args, ctx.Request.ExtractTimeoutMs, "extract", "WinRAR");
                        if (extract.Cancelled)
                        {
                            OutputCommit.Clean(staging);
                            return new FallbackResult { Kind = AttemptKind.Cancelled, Engine = "WinRAR" };
                        }
                        ctx.Attempted = true;
                        if (extract.TimedOut)
                        {
                            OutputCommit.Clean(staging);
                            ctx.SetFailure(FailureKind.Timeout, "WinRAR 解压超时");
                            return Failed(result, "WinRAR 解压超时", FailureKind.Timeout, "WinRAR");
                        }
                        if (!extract.Run.Started)
                        {
                            OutputCommit.Clean(staging);
                            var msg = BoundedError("WinRAR", extract);
                            ctx.SetFailure(FailureKind.MissingEngine, msg);
                            return Failed(result, msg, FailureKind.MissingEngine, "WinRAR");
                        }
                        var text = OutputText(extract.Run);
                        var entries = Directory.GetFileSystemEntries(staging).Length;
                        if (entries > 0 && (extract.Run.ExitCode == 0 || extract.Run.ExitCode == 1)
                            && !Regex.IsMatch(text, @"(?i)incorrect password|wrong password|crc failed|checksum error"))
                        {
                            var link = ArchiveLinkGuard.FindExtractedLink(staging);
                            if (link != null)
                            {
                                OutputCommit.Clean(staging);
                                ctx.UnsafeArchive = true;
                                ctx.SetFailure(FailureKind.LinkRejected, "WinRAR 解压出链接条目，已拒绝");
                                return Failed(result, "WinRAR 解压出链接条目，已拒绝", FailureKind.LinkRejected, "WinRAR");
                            }
                            ctx.AddStep("密码匹配: 第 " + (i + 1) + " / " + pwds.Count + " 个（WinRAR）");
                            if (pwd != "" && pwd != ctx.Request.KnownPassword) ctx.AcceptPassword(pwd, "WinRAR");
                            result.Kind = AttemptKind.Succeeded;
                            result.Output = staging;
                            result.ExtractedPassword = pwd;
                            result.Error = "";
                            result.Failure = FailureKind.None;
                            return result;
                        }
                        string reason;
                        var kind = FailureClassifier.ClassifyWinRar(text, extract.Run.ExitCode, out reason);
                        if (kind == FailureKind.WrongPassword || kind == FailureKind.None)
                        {
                            if (reason == "") reason = "WinRAR 无法识别密码";
                            lastFailure = kind == FailureKind.None ? FailureKind.WrongPassword : kind;
                            lastError = reason;
                        }
                        else if (kind == FailureKind.Permission || kind == FailureKind.Crc
                            || kind == FailureKind.UnsupportedFormat)
                        {
                            ctx.SetFailure(kind, reason);
                            OutputCommit.Clean(staging);
                            return Failed(result, reason, kind, "WinRAR");
                        }
                        else if (reason != "")
                        {
                            lastError = reason;
                            lastFailure = kind;
                        }
                        OutputCommit.Clean(staging);
                    }
                    catch
                    {
                        try { OutputCommit.Clean(staging); } catch { }
                        throw;
                    }
                }
                if (lastFailure == FailureKind.None) lastFailure = FailureKind.WrongPassword;
                if (lastError == "") lastError = "WinRAR 无法识别密码";
                return Failed(result, lastError, lastFailure, "WinRAR");
            }
            finally
            {
                CleanupAlias(alias);
            }
        }
    }
}
