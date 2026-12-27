using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ArcFlow.Core.Config;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Compression
{
    public sealed class CompressionRequest
    {
        public ConfigSnapshot Config;
        public string Format = "";
        public string Level = "";
        public string Password = "";
        public string EncryptHeader = "";
        public string Method = "";
        public string Solid = "";
        public string Threads = "";
        public string Volume = "";
        public string DeleteSource = "";
        public string CustomName = "";
        public string OutputDir = "";
        public string CurrentDir = "";
        public List<string> Sources = new List<string>();
        public string SevenZipExe = "";
        public List<string> LogOptions = new List<string>();
        public List<string> ExtraExcludes = new List<string>();
        public Func<bool> Cancel;
    }

    /// <summary>SmartZip 4.16 CompressOpen.ahk 的 CLI 压缩核心迁移。</summary>
    public sealed class CompressionService
    {
        public static ExtractionResult Compress(CompressionRequest request)
        {
            var result = new ExtractionResult
            {
                TaskId = Guid.NewGuid().ToString().ToUpperInvariant(),
                StartTime = DateTime.Now,
                StartQpc = System.Diagnostics.Stopwatch.GetTimestamp(),
                LogOptions = new List<string>(request.LogOptions ?? new List<string>())
            };
            foreach (var s in request.Sources) result.Sources.Add(s);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var exe = request.SevenZipExe;
                if (string.IsNullOrEmpty(exe))
                {
                    var zipDir = request.Config.ResolvePath("zipDir");
                    exe = Path.Combine(zipDir, "7z.exe");
                }
                if (!File.Exists(exe))
                {
                    result.Errors.Add(new ExtractionIssue { Path = "", Message = "无法启动 7-Zip：找不到 " + exe });
                    result.ExitCode = 1;
                    return result;
                }
                var configFormat = request.Config.Get("compressFormat");
                var format = string.IsNullOrEmpty(request.Format)
                    ? (configFormat != "" ? configFormat : "zip").ToLowerInvariant()
                    : request.Format.ToLowerInvariant();
                var password = !string.IsNullOrEmpty(request.Password) ? request.Password : request.Config.Get("compressPassword");
                if (format == "tar" && !string.IsNullOrEmpty(password))
                {
                    result.Errors.Add(new ExtractionIssue { Path = request.Sources.Count > 0 ? request.Sources[0] : "", Message = "tar 格式不支持密码，请改用 zip 或 7z。" });
                    result.ExitCode = 1;
                    return result;
                }
                var args = BuildArguments(request, format, password, result);
                if (result.Errors.Count > 0)
                {
                    result.ExitCode = 1;
                    return result;
                }
                var ext = "." + format;
                var outputDir = string.IsNullOrEmpty(request.OutputDir) ? request.CurrentDir : request.OutputDir;
                if (string.IsNullOrEmpty(outputDir)) outputDir = Directory.GetCurrentDirectory();
                if (!Directory.Exists(outputDir))
                {
                    result.Errors.Add(new ExtractionIssue { Path = request.Sources.Count > 0 ? request.Sources[0] : "", Message = "输出文件夹不存在：" + outputDir });
                    result.ExitCode = 1;
                    return result;
                }
                var allDirs = request.Sources.Count > 0 && request.Sources.All(s => Directory.Exists(s));
                var runner = new SevenZipRunner();
                if (allDirs)
                {
                    if (!string.IsNullOrEmpty(request.CustomName) && request.Sources.Count > 1)
                    {
                        result.Errors.Add(new ExtractionIssue { Path = request.Sources[0], Message = "指定压缩包名称时，请单独压缩每个文件夹。" });
                        result.ExitCode = 1;
                        return result;
                    }
                    var folderIndex = 0;
                    foreach (var dir in request.Sources)
                    {
                        folderIndex++;
                        var baseName = !string.IsNullOrEmpty(request.CustomName) ? request.CustomName
                            : Path.GetFileName(dir.TrimEnd('\\', '/'));
                        var archive = UniqueArchivePath(Path.Combine(outputDir, baseName + ext));
                        var input = dir.TrimEnd('\\', '/') + "\\*";
                        var runArgs = "a " + PathUtil.QuoteArg(archive) + " " + args + " " + PathUtil.QuoteArg(input);
                        var run = runner.Run(exe, runArgs, true, null, request.Cancel);
                        ApplyRunResult(result, archive, ext, run);
                        if (!result.Success && result.FailureStop()) return result;
                    }
                }
                else
                {
                    string baseName;
                    if (request.Sources.Count == 1)
                    {
                        var src = request.Sources[0];
                        baseName = !string.IsNullOrEmpty(request.CustomName) ? request.CustomName
                            : (Directory.Exists(src) ? Path.GetFileName(src.TrimEnd('\\', '/')) : Path.GetFileNameWithoutExtension(src));
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(request.CustomName)) baseName = request.CustomName;
                        else
                        {
                            var cwd = string.IsNullOrEmpty(request.CurrentDir) ? Directory.GetCurrentDirectory() : request.CurrentDir.TrimEnd('\\', '/');
                            baseName = Path.GetFileName(cwd);
                            if (string.IsNullOrEmpty(baseName)) baseName = "archive";
                        }
                    }
                    var archive = UniqueArchivePath(Path.Combine(outputDir, baseName + ext));
                    var inputs = "";
                    foreach (var src in request.Sources) inputs += " " + PathUtil.QuoteArg(src.TrimEnd('\\', '/'));
                    var runArgs = "a " + PathUtil.QuoteArg(archive) + " " + args + inputs;
                    var run = runner.Run(exe, runArgs, true, null, request.Cancel);
                    ApplyRunResult(result, archive, ext, run);
                }
                result.Success = result.Errors.Count == 0;
                result.Status = result.Success ? "ok" : "failed";
                if (result.Success) result.ExitCode = 0;
                return result;
            }
            catch (Exception ex)
            {
                result.Errors.Add(new ExtractionIssue { Path = request.Sources.Count > 0 ? request.Sources[0] : "", Message = ex.Message });
                result.Success = false;
                result.Status = "failed";
                result.ExitCode = 1;
                return result;
            }
            finally
            {
                sw.Stop();
                result.EndQpc = System.Diagnostics.Stopwatch.GetTimestamp();
                result.DurationMs = sw.ElapsedMilliseconds;
            }
        }

        private static string BuildArguments(CompressionRequest request, string format, string password, ExtractionResult result)
        {
            var args = " -t" + format;
            var level = !string.IsNullOrEmpty(request.Level) ? request.Level : request.Config.Get("compressLevel");
            if (!string.IsNullOrEmpty(level))
            {
                if (!Regex.IsMatch(level, "^[0-9]$"))
                {
                    result.Errors.Add(new ExtractionIssue { Path = request.Sources.Count > 0 ? request.Sources[0] : "", Message = "压缩级别需要 0 到 9 的整数。" });
                    return args;
                }
                args += " -mx=" + level;
            }
            if (!string.IsNullOrEmpty(password))
            {
                args += " " + PathUtil.QuoteArg("-p" + password);
                if (format == "zip") args += " -mem=AES256";
            }
            if (format == "7z")
            {
                var encryptHeader = !string.IsNullOrEmpty(request.EncryptHeader) ? request.EncryptHeader
                    : (request.Config.GetBool("compressHeader", true) ? "on" : "off");
                if (!string.IsNullOrEmpty(password) && encryptHeader == "on") args += " -mhe=on";
                var method = !string.IsNullOrEmpty(request.Method) ? request.Method : request.Config.Get("compressMethod");
                if (string.IsNullOrEmpty(method)) method = "lzma2";
                method = method.ToLowerInvariant();
                if (!Regex.IsMatch(method, "^[a-z0-9]+$"))
                {
                    result.Errors.Add(new ExtractionIssue { Path = request.Sources.Count > 0 ? request.Sources[0] : "", Message = "压缩方法只能包含字母和数字。" });
                    return args;
                }
                if (method != "lzma2") args += " -m0=" + method;
                var solid = !string.IsNullOrEmpty(request.Solid) ? request.Solid
                    : (request.Config.GetBool("compressSolid", false) ? "on" : "off");
                args += solid == "on" ? " -ms=on" : " -ms=off";
            }
            var threadsText = !string.IsNullOrEmpty(request.Threads) ? request.Threads : request.Config.Get("compressThreads");
            int threads;
            int.TryParse(threadsText, out threads);
            if (threads > 0) args += " -mmt=" + threads;
            var volume = !string.IsNullOrEmpty(request.Volume) ? request.Volume : request.Config.Get("compressVolume");
            if (!string.IsNullOrEmpty(volume))
            {
                volume = volume.ToLowerInvariant();
                if (!Regex.IsMatch(volume, "^\\d{1,6}[bkmg]?$"))
                {
                    result.Errors.Add(new ExtractionIssue { Path = request.Sources.Count > 0 ? request.Sources[0] : "", Message = "分卷大小需要类似 100m、1g 的格式。" });
                    return args;
                }
                args += " -v" + volume;
            }
            foreach (var pattern in request.Config.GetList("compressExclude"))
                if (!string.IsNullOrEmpty(pattern))
                    args += " " + PathUtil.QuoteArg("-x!" + pattern);
            if (request.ExtraExcludes != null)
                foreach (var exclude in request.ExtraExcludes)
                    if (!string.IsNullOrEmpty(exclude)) args += " " + exclude;
            var del = !string.IsNullOrEmpty(request.DeleteSource) ? request.DeleteSource
                : (request.Config.GetBool("compressDeleteSource", false) ? "on" : "off");
            if (del == "on") args += " -sdel";
            return args;
        }

        private static string UniqueArchivePath(string path)
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
            var dir = Path.GetDirectoryName(path) ?? "";
            var ext = Path.GetExtension(path);
            var name = Path.GetFileNameWithoutExtension(path);
            for (var i = 1; ; i++)
            {
                var candidate = Path.Combine(dir, name + "_" + i + ext);
                if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
            }
        }

        private static void ApplyRunResult(ExtractionResult result, string archive, string ext, SevenZipRunResult run)
        {
            result.ExitCode = run.ExitCode;
            result.Steps.Add("[" + run.ExitCode + "] 压缩 <--> " + archive);
            if (!run.Started)
            {
                result.Errors.Add(new ExtractionIssue { Path = archive, Message = "无法启动 7-Zip：" + run.Error });
                return;
            }
            if (run.ExitCode <= 1 && (File.Exists(archive) || File.Exists(archive + ".001")))
            {
                var output = File.Exists(archive) ? archive : archive + ".001";
                result.Outputs.Add(output);
                result.LocalOutputs.Add(output);
                if (run.ExitCode != 0)
                    result.Errors.Add(new ExtractionIssue { Path = archive, Message = "压缩完成，但 7-Zip 报告有文件未能完整添加" });
                return;
            }
            result.Errors.Add(new ExtractionIssue { Path = archive, Message = "未能创建压缩包（7-Zip 退出码 " + run.ExitCode + "）" });
            result.ExitCode = -1;
        }
    }

    internal static class ExtractionResultExtensions
    {
        public static bool FailureStop(this ExtractionResult result)
        {
            return result.Errors.Count > 0;
        }
    }
}
