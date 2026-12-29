using System;
using System.Collections.Generic;
using System.IO;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Execution
{
    /// <summary>
    /// 7-Zip 失败后的回退引擎：WinRAR/UnRAR 与 bsdtar。
    /// 配置与工具路径每次调用读取，状态归本次调用。
    /// </summary>
    public static class FallbackExtraction
    {
        public static bool TryExtract(ConfigSnapshot config, string archive, string tmpDir, string password, string mode, out string error)
        {
            error = "";
            if (config == null || String.Equals(mode, "none", StringComparison.OrdinalIgnoreCase)) return false;
            string root = null;
            try
            {
                root = OutputCommit.Temporary(Path.GetTempPath());
                string output;
                var attempt = TryEngines(config, archive, root, password, mode, SevenZipRunner.RunEngine, null, out output, out error);
                if (attempt != AttemptKind.Succeeded) return false;
                // Preserve the legacy destination contract without overwriting prior files.
                OutputCommit.CheckPath(tmpDir);
                Directory.CreateDirectory(tmpDir);
                foreach (var path in Directory.GetFileSystemEntries(output))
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
            var policy = (mode ?? "").ToLowerInvariant();
            var winrar = policy == "" ? config.GetBool("winrarFallback", true) : policy == "both" || policy == "winrar";
            var tar = policy == "" ? config.GetBool("bsdtarFallback", true) : policy == "both" || policy == "bsdtar";
            var errors = new List<string>();
            var attempted = false;
            // --fallback=both specifies bsdtar before WinRAR/UnRAR.
            foreach (var rar in new[] { false, true })
            {
                if (!(rar ? winrar : tar)) continue;
                if (cancel != null && cancel()) return AttemptKind.Cancelled;
                var unrar = false;
                var tool = rar ? FindWinRar(config, out unrar) : FindBsdtar(config);
                var label = rar ? "WinRAR/UnRAR" : "bsdtar";
                if (tool == null) { errors.Add("未找到 " + label); continue; }
                var staging = OutputCommit.Temporary(root);
                var args = rar
                    ? "x -y -or " + (unrar ? "" : "-ibck ") + PathUtil.QuoteArg(String.IsNullOrEmpty(password) ? "-p-" : "-p" + password)
                        + " " + PathUtil.QuoteArg(archive) + " " + PathUtil.QuoteArg(staging + "\\")
                    : (String.IsNullOrEmpty(password) ? "" : "--passphrase " + PathUtil.QuoteArg(password) + " ")
                        + "-xf " + PathUtil.QuoteArg(archive) + " -C " + PathUtil.QuoteArg(staging);
                if (cancel != null && cancel()) return AttemptKind.Cancelled;
                var result = run(tool, args, cancel);
                attempted = true;
                if (result.Cancelled || (rar && result.ExitCode == 255) || (cancel != null && cancel())) return AttemptKind.Cancelled;
                if (result.Started && result.Error == "" && result.ExitCode == 0 && Directory.GetFileSystemEntries(staging).Length > 0)
                {
                    output = staging;
                    return AttemptKind.Succeeded;
                }
                errors.Add(label + " 退出码 " + result.ExitCode + " " + result.Error);
            }
            error = String.Join("；", errors);
            return attempted ? AttemptKind.Failed : AttemptKind.Unsupported;
        }

        private static string FindWinRar(ConfigSnapshot config, out bool isUnrar)
        {
            isUnrar = false;
            var configured = config.ResolvePath("winrarDir");
            var candidates = new List<string>();
            if (!string.IsNullOrEmpty(configured))
            {
                if (File.Exists(configured)) candidates.Add(configured);
                else
                {
                    candidates.Add(Path.Combine(configured, "UnRAR.exe"));
                    candidates.Add(Path.Combine(configured, "WinRAR.exe"));
                }
            }
            if (candidates.Count == 0)
            {
                foreach (var root in new[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramFiles(x86)") })
                {
                    if (string.IsNullOrEmpty(root)) continue;
                    var dir = Path.Combine(root, "WinRAR");
                    candidates.Add(Path.Combine(dir, "UnRAR.exe"));
                    candidates.Add(Path.Combine(dir, "WinRAR.exe"));
                }
            }
            foreach (var candidate in candidates)
            {
                if (!File.Exists(candidate)) continue;
                isUnrar = string.Equals(Path.GetFileName(candidate), "UnRAR.exe", StringComparison.OrdinalIgnoreCase);
                return candidate;
            }
            return null;
        }

        private static string FindBsdtar(ConfigSnapshot config)
        {
            var configured = config.ResolvePath("bsdtarExe");
            if (!string.IsNullOrEmpty(configured) && File.Exists(configured)) return configured;
            var local = Path.Combine(config.AppDir ?? "", "tar.exe");
            if (File.Exists(local)) return local;
            var windows = Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows", "System32", "tar.exe");
            if (File.Exists(windows)) return windows;
            return null;
        }
    }
}
