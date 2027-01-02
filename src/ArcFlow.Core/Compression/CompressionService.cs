using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ArcFlow.Core.Config;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Passwords;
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
        public string CurrentDir = ""; // Compatibility only. Output follows the first input.
        public List<string> Sources = new List<string>();
        public string SevenZipExe = "";
        public List<string> LogOptions = new List<string>();
        public List<string> ExtraExcludes = new List<string>();
        public Func<bool> Cancel;
        // "o" 的 [7z] openAdd 快速打包：只采用配置里的格式与 -mx 等级，不套用常规压缩设置。
        public bool OpenAddProfile;
        public Func<VaultUnlockRequest, VaultCredential> VaultUnlock;
        public VaultCredential Credential;
    }

    /// <summary>SmartZip 4.16 CompressOpen.ahk 的 CLI 压缩核心迁移。</summary>
    public sealed class CompressionService
    {
        public static string OutputDirectory(CompressionRequest request)
        {
            if (!string.IsNullOrEmpty(request.OutputDir)) return Path.GetFullPath(request.OutputDir);
            return Path.GetDirectoryName(Path.GetFullPath(request.Sources[0]).TrimEnd('\\', '/'));
        }

        public static string ValidateOptions(CompressionRequest request)
        {
            var format = Format(request);
            if (format != "7z" && format != "zip" && format != "tar") return "不支持的压缩格式。";
            if (request.OpenAddProfile) return "";
            if (format != "7z" && (!String.IsNullOrEmpty(request.Method) ||
                !String.IsNullOrEmpty(request.Solid) || !String.IsNullOrEmpty(request.EncryptHeader)))
                return "--method、--solid 和 --encrypt-header 仅适用于 7z。";
            var password = !String.IsNullOrEmpty(request.Password) ? request.Password : request.Config.Get("compressPassword");
            if (String.IsNullOrEmpty(password) && !String.IsNullOrEmpty(request.EncryptHeader))
                return "--encrypt-header 需要压缩密码。";
            if (format == "tar" && !String.IsNullOrEmpty(password)) return "tar 格式不支持密码，请改用 zip 或 7z。";
            if (format == "tar" && (!String.IsNullOrEmpty(request.Level) || !String.IsNullOrEmpty(request.Threads)))
                return "tar 仅打包，不支持 --level 和 --threads。";
            if (!String.IsNullOrEmpty(request.CustomName) && request.Sources.Count > 1 && request.Sources.All(Directory.Exists))
                return "指定压缩包名称时，请单独压缩每个文件夹。";
            return "";
        }

        private static string Format(CompressionRequest request)
        {
            var value = String.IsNullOrEmpty(request.Format) ? request.Config.Get("compressFormat") : request.Format;
            return String.IsNullOrEmpty(value) ? "zip" : value.ToLowerInvariant();
        }

        public static ExtractionResult Compress(CompressionRequest request)
        {
            var result = new ExtractionResult
            {
                TaskId = Guid.NewGuid().ToString().ToUpperInvariant(),
                StartTime = DateTime.Now,
                StartQpc = System.Diagnostics.Stopwatch.GetTimestamp(),
                LogOptions = new List<string>(request.LogOptions ?? new List<string>())
            };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var debugLog = new DebugLog(request.Config);
            try
            {
                // Validate the complete selection before any invocation can use -sdel.
                if (request.Sources == null || request.Sources.Count == 0)
                    result.Errors.Add(new ExtractionIssue { Message = "缺少输入路径。" });
                else result.Sources.AddRange(request.Sources);
                foreach (var path in result.Sources)
                    if (!File.Exists(path) && !Directory.Exists(path))
                        result.Errors.Add(new ExtractionIssue { Path = path, Message = "输入路径不存在：" + path });
                if (result.Errors.Count != 0) return result;
                var invalid = ValidateOptions(request);
                if (invalid != "")
                {
                    result.Errors.Add(new ExtractionIssue { Path = request.Sources[0], Message = invalid });
                    return result;
                }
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
                var format = Format(request);
                var password = request.OpenAddProfile ? ""
                    : (!string.IsNullOrEmpty(request.Password) ? request.Password : request.Config.Get("compressPassword"));
                if (!request.OpenAddProfile && !string.IsNullOrEmpty(password) && request.Config != null
                    && request.Config.IsVaultProtected() && request.Credential == null)
                {
                    // 与旧版一致：交互模式按需解锁密码库，以便把本次压缩密码封存进任务记录；
                    // 无头/静默模式只复用当前登录会话已记住的凭据，不弹解锁框。
                    try
                    {
                        request.Credential = PasswordVaultAccess.Resolve(request.Config, request.VaultUnlock,
                            request.Sources.Count > 0 ? request.Sources[0] : "", true);
                    }
                    catch { request.Credential = null; }
                }
                var args = BuildArguments(request, format, password, result);
                if (result.Errors.Count > 0)
                {
                    result.ExitCode = 1;
                    return result;
                }
                var ext = "." + format;
                var outputDir = OutputDirectory(request);
                if (!Directory.Exists(outputDir))
                {
                    result.Errors.Add(new ExtractionIssue { Path = request.Sources.Count > 0 ? request.Sources[0] : "", Message = "输出文件夹不存在：" + outputDir });
                    result.ExitCode = 1;
                    return result;
                }
                var allDirs = request.Sources.Count > 0 && request.Sources.All(s => Directory.Exists(s));
                var runner = new SevenZipRunner();
                if (allDirs && !request.OpenAddProfile)
                {
                    foreach (var dir in request.Sources)
                    {
                        try
                        {
                            var baseName = !string.IsNullOrEmpty(request.CustomName) ? request.CustomName
                                : Path.GetFileName(dir.TrimEnd('\\', '/'));
                            var archive = UniqueArchivePath(Path.Combine(outputDir, baseName + ext));
                            var input = dir.TrimEnd('\\', '/') + "\\*";
                            var runArgs = "a " + PathUtil.QuoteArg(archive) + " " + args + " " + PathUtil.QuoteArg(input);
                            var run = runner.Run(exe, runArgs, true, null, request.Cancel);
                            debugLog.LogEngine(runArgs, "", run.ExitCode);
                            ApplyRunResult(result, archive, run);
                            if (result.Cancelled) break;
                        }
                        catch (IOException ex) { result.Errors.Add(new ExtractionIssue { Path = dir, Message = ex.Message }); }
                        catch (UnauthorizedAccessException ex) { result.Errors.Add(new ExtractionIssue { Path = dir, Message = ex.Message }); }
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
                            var cwd = Path.GetDirectoryName(Path.GetFullPath(request.Sources[0]).TrimEnd('\\', '/'));
                            baseName = Path.GetFileName(cwd);
                            if (string.IsNullOrEmpty(baseName)) baseName = "archive";
                        }
                    }
                    var archive = UniqueArchivePath(Path.Combine(outputDir, baseName + ext));
                    var inputs = "";
                    foreach (var src in request.Sources) inputs += " " + PathUtil.QuoteArg(src.TrimEnd('\\', '/'));
                    var runArgs = "a " + PathUtil.QuoteArg(archive) + " " + args + inputs;
                    var run = runner.Run(exe, runArgs, true, null, request.Cancel);
                    debugLog.LogEngine(runArgs, "", run.ExitCode);
                    ApplyRunResult(result, archive, run);
                }
                if (result.Outputs.Count > 0 && !string.IsNullOrEmpty(password)) result.ExtractedPassword = password;
                result.TaskCredential = request.Credential;
                return result;
            }
            catch (Exception ex)
            {
                result.Errors.Add(new ExtractionIssue { Path = request.Sources.Count > 0 ? request.Sources[0] : "", Message = ex.Message });
                return result;
            }
            finally
            {
                sw.Stop();
                result.Success = !result.Cancelled && result.Errors.Count == 0 && result.Outputs.Count > 0;
                result.Status = result.Cancelled ? "cancelled" : result.Success ? "ok" :
                    result.Outputs.Count > 0 ? "partial" : "failed";
                result.ExitCode = result.Success ? 0 : 1;
                result.EndQpc = System.Diagnostics.Stopwatch.GetTimestamp();
                result.DurationMs = sw.ElapsedMilliseconds;
            }
        }

        private static string BuildArguments(CompressionRequest request, string format, string password, ExtractionResult result)
        {
            var args = " -t" + format;
            var level = !string.IsNullOrEmpty(request.Level) ? request.Level
                : (request.OpenAddProfile ? "" : request.Config.Get("compressLevel"));
            if (request.OpenAddProfile)
            {
                if (level != "")
                {
                    if (!Regex.IsMatch(level, "^[0-9]$"))
                    {
                        result.Errors.Add(new ExtractionIssue { Path = request.Sources.Count > 0 ? request.Sources[0] : "", Message = "压缩级别需要 0 到 9 的整数。" });
                        return args;
                    }
                    args += " -mx=" + level;
                }
                return args;
            }
            if (format != "tar" && !string.IsNullOrEmpty(level))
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
            if (format != "tar" && threads > 0) args += " -mmt=" + threads;
            var volume = !string.IsNullOrEmpty(request.Volume) ? request.Volume : request.Config.Get("compressVolume");
            if (!string.IsNullOrEmpty(volume))
            {
                volume = volume.ToLowerInvariant();
                if (!Regex.IsMatch(volume, "^[1-9][0-9]{0,5}[bkmg]?$"))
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
            if (Available(path)) return path;
            var dir = Path.GetDirectoryName(path) ?? "";
            var ext = Path.GetExtension(path);
            var name = Path.GetFileNameWithoutExtension(path);
            for (var i = 1; i <= 10000; i++)
            {
                var candidate = Path.Combine(dir, name + "_" + i + ext);
                if (Available(candidate)) return candidate;
            }
            throw new IOException("压缩包重名过多，无法分配输出路径。");
        }

        private static bool Available(string path)
        {
            return !File.Exists(path) && !Directory.Exists(path) && !File.Exists(path + ".001") && !Directory.Exists(path + ".001");
        }

        private static void ApplyRunResult(ExtractionResult result, string archive, SevenZipRunResult run)
        {
            result.EngineExitCode = run.ExitCode;
            result.Steps.Add("[" + run.ExitCode + "] 压缩 <--> " + archive);
            if (run.Cancelled || run.ExitCode == 255)
            {
                result.Cancelled = true;
                result.Skips.Add(new ExtractionIssue { Path = archive, Message = "压缩已取消。" });
                return;
            }
            if (!run.Started)
            {
                result.Errors.Add(new ExtractionIssue { Path = archive, Message = "无法启动 7-Zip：" + run.Error });
                return;
            }
            if ((run.ExitCode == 0 || run.ExitCode == 1) && (File.Exists(archive) || File.Exists(archive + ".001")))
            {
                var output = File.Exists(archive) ? archive : archive + ".001";
                result.Outputs.Add(output);
                result.LocalOutputs.Add(output);
                if (run.ExitCode != 0)
                    result.Errors.Add(new ExtractionIssue { Path = archive, Message = "压缩完成，但 7-Zip 报告有文件未能完整添加" });
                return;
            }
            result.Errors.Add(new ExtractionIssue { Path = archive, Message = "未能创建压缩包（7-Zip 退出码 " + run.ExitCode + "）" });
        }
    }
}
