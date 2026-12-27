using System;
using System.Collections.Generic;
using System.IO;
using ArcFlow.Core.Config;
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
            if (config == null) return false;
            bool winrar = config.GetBool("winrarFallback", true);
            bool bsdtar = config.GetBool("bsdtarFallback", true);
            if (!string.IsNullOrEmpty(mode))
            {
                switch (mode.ToLowerInvariant())
                {
                    case "none": winrar = false; bsdtar = false; break;
                    case "winrar": winrar = true; bsdtar = false; break;
                    case "bsdtar": winrar = false; bsdtar = true; break;
                    case "both": winrar = true; bsdtar = true; break;
                }
            }
            try { Directory.CreateDirectory(tmpDir); } catch { }
            var errors = new List<string>();
            if (winrar)
            {
                bool isUnrar;
                var tool = FindWinRar(config, out isUnrar);
                if (tool != null)
                {
                    var passwordArg = string.IsNullOrEmpty(password) ? "-p-" : "-p" + password;
                    var args = "x -y -o+ " + PathUtil.QuoteArg(passwordArg) + " "
                        + PathUtil.QuoteArg(archive) + " " + PathUtil.QuoteArg(tmpDir.TrimEnd('\\') + "\\");
                    if (!isUnrar) args = "x -y -o+ -ibck " + PathUtil.QuoteArg(passwordArg) + " "
                        + PathUtil.QuoteArg(archive) + " " + PathUtil.QuoteArg(tmpDir.TrimEnd('\\') + "\\");
                    var run = new SevenZipRunner().Run(tool, args, true, null, null);
                    if (run.Started && run.ExitCode == 0 && HasEntries(tmpDir))
                        return true;
                    errors.Add("WinRAR 退出码 " + run.ExitCode);
                }
                else errors.Add("未找到 WinRAR/UnRAR");
            }
            if (bsdtar)
            {
                var tool = FindBsdtar(config);
                if (tool != null)
                {
                    var args = "";
                    if (!string.IsNullOrEmpty(password))
                        args += "--passphrase " + PathUtil.QuoteArg(password) + " ";
                    args += "-xf " + PathUtil.QuoteArg(archive) + " -C " + PathUtil.QuoteArg(tmpDir);
                    var run = new SevenZipRunner().Run(tool, args, true, null, null);
                    if (run.Started && run.ExitCode == 0 && HasEntries(tmpDir))
                        return true;
                    errors.Add("bsdtar 退出码 " + run.ExitCode);
                }
                else errors.Add("未找到 tar.exe");
            }
            error = string.Join("；", errors.ToArray());
            return false;
        }

        private static bool HasEntries(string dir)
        {
            try
            {
                return Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length > 0;
            }
            catch { return false; }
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
