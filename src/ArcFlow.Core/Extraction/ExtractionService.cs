using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Pipeline;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Extraction
{
    public sealed class ExtractionRequest
    {
        public ConfigSnapshot Config;
        public string SourcePath = "";
        public string OutputDir = "";
        public string Layout = "smart";
        public string FolderName = "";
        public string Password = "";
        public string SevenZipExe = "";
        public string SevenZipGExe = "";
        public VaultCredential Credential;
        public Func<bool> Cancel;
    }

    public sealed class ExtractionIssue
    {
        public string Path = "";
        public string Message = "";
    }

    public sealed class ExtractionResult
    {
        public bool Success;
        public string Status = "failed";
        public List<string> Outputs = new List<string>();
        public List<string> LocalOutputs = new List<string>();
        public List<ExtractionIssue> Errors = new List<ExtractionIssue>();
        public List<string> Steps = new List<string>();
        public List<string> Sources = new List<string>();
        public string TempRoot = "";
        public int ExitCode = -1;
        public string ExtractedPassword = "";
    }

    public sealed class ExtractionFrameContext : PipelineFrame
    {
        public string Archive = "";
        public string TmpDir = "";
        public string TmpRoot = "";
        public string DisplayPath = "";
        public bool ExtractSucceeded;
        public int ExitCode = -1;
        public string ExtractedPassword = "";
        public string FailReason = "";
        public string DetectedFormat = "";
        public string Layout = "smart";
        public string FolderName = "";
        public Func<bool> Cancel;
        public int TopLevelCount;
        public int FileCount;
        public string LastTopLevel = "";
        public string LastFile = "";
        public long TotalBytes;
    }

    public sealed class ExtractionTaskContext
    {
        public readonly ExtractionRequest Request;
        public readonly ConfigSnapshot Config;
        public readonly ExtractionResult Result;
        public readonly SevenZipRunner Runner = new SevenZipRunner();
        public PasswordSession Passwords;

        public ExtractionTaskContext(ExtractionRequest request)
        {
            Request = request;
            Config = request.Config;
            Result = new ExtractionResult();
            Result.Sources.Add(request.SourcePath);
        }

        public void AddStep(string step)
        {
            if (string.IsNullOrEmpty(step)) return;
            var value = step.Length > 2000 ? step.Substring(0, 2000) : step;
            if (Result.Steps.Count > 0 && Result.Steps[Result.Steps.Count - 1] == value) return;
            Result.Steps.Add(value);
        }

        public void AddOutput(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            foreach (var p in Result.Outputs)
                if (string.Equals(p, path, StringComparison.OrdinalIgnoreCase)) return;
            Result.Outputs.Add(path);
            Result.LocalOutputs.Add(path);
        }

        public void AddFailure(string path, string message)
        {
            Result.Errors.Add(new ExtractionIssue { Path = path ?? "", Message = message ?? "" });
        }

        public ExtractionFrameContext NewFrame(string archive, string display, string tmpRoot, Func<bool> cancel)
        {
            return new ExtractionFrameContext
            {
                Archive = archive,
                DisplayPath = display,
                TmpRoot = tmpRoot,
                TmpDir = tmpRoot,
                Cancel = cancel
            };
        }

        public void PrepareOutputPlan(ExtractionFrameContext frame)
        {
            CleanEmptyFolders(frame.TmpDir);
            var top = Directory.GetFileSystemEntries(frame.TmpDir);
            Array.Sort(top, StringComparer.OrdinalIgnoreCase);
            frame.TopLevelCount = top.Length;
            frame.LastTopLevel = top.Length > 0 ? top[top.Length - 1] : "";
            frame.FileCount = 0;
            frame.LastFile = "";
            long totalBytes = 0;
            foreach (var path in top)
            {
                if (Directory.Exists(path))
                {
                    foreach (var file in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
                    {
                        if (frame.FileCount < 2)
                        {
                            frame.FileCount++;
                            frame.LastFile = file;
                        }
                        try { totalBytes += new FileInfo(file).Length; } catch { }
                    }
                }
                else
                {
                    if (frame.FileCount < 2)
                    {
                        frame.FileCount++;
                        frame.LastFile = path;
                    }
                    try { totalBytes += new FileInfo(path).Length; } catch { }
                }
            }
            frame.TotalBytes = totalBytes;
        }

        public void CleanEmptyFolders(string dir)
        {
            try
            {
                foreach (var sub in Directory.GetDirectories(dir))
                {
                    CleanEmptyFolders(sub);
                    try
                    {
                        if (Directory.GetFileSystemEntries(sub).Length == 0) Directory.Delete(sub);
                    }
                    catch { }
                }
            }
            catch { }
        }

        public string PathDupl(string path, bool isDir)
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
            var dir = Path.GetDirectoryName(path) ?? "";
            var ext = Path.GetExtension(path);
            var nameNoExt = Path.GetFileNameWithoutExtension(path);
            if (isDir && ext != "") nameNoExt = Path.GetFileName(path);
            var useExt = (isDir || string.IsNullOrEmpty(ext)) ? "" : ext;
            var i = 1;
            var candidate = path;
            while (File.Exists(candidate) || Directory.Exists(candidate))
            {
                candidate = Path.Combine(dir, nameNoExt + "_" + i + useExt);
                i++;
            }
            return candidate;
        }

        public string CreateNumberedFolder(string basePath)
        {
            var i = 1;
            var path = basePath;
            while (true)
            {
                if (Directory.Exists(path) || File.Exists(path))
                {
                    path = basePath + "_" + i;
                    i++;
                    continue;
                }
                try
                {
                    Directory.CreateDirectory(path);
                    return path;
                }
                catch (IOException)
                {
                    path = basePath + "_" + i;
                    i++;
                }
                catch { return ""; }
            }
        }

        public string MoveDirectItem(string source, string destination)
        {
            var isDir = Directory.Exists(source);
            if (isDir)
            {
                var reserved = CreateNumberedFolder(destination);
                if (reserved == "") return source;
                var moved = MoveItem(source, reserved, true, true);
                if (moved == source)
                {
                    try { Directory.Delete(reserved, false); } catch { }
                }
                return moved;
            }
            var attempt = 0;
            while (attempt < 100)
            {
                var target = PathDupl(destination, false);
                try
                {
                    File.Move(source, target);
                    return target;
                }
                catch
                {
                    if (!File.Exists(target)) return source;
                    attempt++;
                }
            }
            return source;
        }

        public string MoveItem(string source, string dest, bool isDir, bool reservedDirectory)
        {
            try
            {
                var oPath = reservedDirectory ? dest : PathDupl(dest, isDir);
                if (isDir)
                {
                    if (string.Equals(Path.GetFullPath(source).TrimEnd('\\'), Path.GetFullPath(oPath).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                        return source;
                    if (Directory.Exists(oPath))
                    {
                        CopyDirectoryContents(source, oPath);
                        try { Directory.Delete(source, true); } catch { return source; }
                    }
                    else
                    {
                        var parent = Path.GetDirectoryName(oPath);
                        if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent)) Directory.CreateDirectory(parent);
                        try { Directory.Move(source, oPath); }
                        catch
                        {
                            CopyDirectoryContents(source, oPath);
                            try { Directory.Delete(source, true); } catch { return source; }
                        }
                    }
                }
                else
                {
                    if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(oPath), StringComparison.OrdinalIgnoreCase)) return source;
                    var parent = Path.GetDirectoryName(oPath);
                    if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent)) Directory.CreateDirectory(parent);
                    if (File.Exists(oPath)) File.Delete(oPath);
                    File.Move(source, oPath);
                }
                AddStep("移动: " + oPath);
                return oPath;
            }
            catch { return source; }
        }

        private static void CopyDirectoryContents(string source, string target)
        {
            if (!Directory.Exists(target)) Directory.CreateDirectory(target);
            foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            {
                var rel = dir.Substring(source.Length).TrimStart('\\');
                Directory.CreateDirectory(Path.Combine(target, rel));
            }
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                var rel = file.Substring(source.Length).TrimStart('\\');
                var dest = Path.Combine(target, rel);
                var parent = Path.GetDirectoryName(dest);
                if (!Directory.Exists(parent)) Directory.CreateDirectory(parent);
                File.Copy(file, dest, true);
            }
        }

        public string ArchiveOutputFolderName(string archivePath, string layout, string customName)
        {
            var archiveName = Path.GetFileName(archivePath);
            if (!string.IsNullOrEmpty(customName)) return customName;
            if (layout == "archive-file-name") return archiveName;
            var name = Regex.Replace(archiveName, "(?i)\\.(?:tar\\.(?:gz|bz2|xz|zst|lzma)|(?:zip|7z|rar)\\.\\d+|part\\d+\\.rar|[^.]+)$", "").TrimEnd(' ', '.');
            return name != "" ? name : archiveName;
        }

        public List<string> MoveDirectOutputs(string frameArchive, string tempFolder, string targetDir)
        {
            var moved = new List<string>();
            var items = Directory.GetFileSystemEntries(tempFolder);
            Array.Sort(items, StringComparer.OrdinalIgnoreCase);
            foreach (var source in items)
            {
                var name = Path.GetFileName(source);
                var destination = Path.Combine(targetDir, name);
                var result = MoveDirectItem(source, destination);
                if (string.Equals(result, source, StringComparison.OrdinalIgnoreCase))
                {
                    AddFailure(frameArchive, "无法移动解压结果：" + name);
                    continue;
                }
                AddStep("移动: " + result);
                AddOutput(result);
                moved.Add(result);
            }
            try { if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true); } catch { }
            return moved;
        }

        public void PlaceSmart(ExtractionFrameContext frame)
        {
            var single = frame.TopLevelCount == 1 || frame.FileCount == 1;
            if (!single)
            {
                MoveDirectOutputs(frame.Archive, frame.TmpDir, Request.OutputDir);
                return;
            }
            var source = frame.FileCount == frame.TopLevelCount ? frame.LastFile : frame.LastTopLevel;
            if (string.IsNullOrEmpty(source)) return;
            var isDir = Directory.Exists(source);
            var name = Path.GetFileName(source);
            var dest = Path.Combine(Request.OutputDir, name);
            var outFile = MoveItem(source, dest, isDir, false);
            if (string.Equals(outFile, source, StringComparison.OrdinalIgnoreCase))
            {
                frame.Stop = true;
                frame.FailReason = "无法把解压结果移动到目标文件夹（可能权限不足、路径过长或目标被占用）";
                Result.ExitCode = -1;
                AddFailure(frame.Archive, frame.FailReason);
                return;
            }
            AddOutput(outFile);
        }

        public void PlaceDirect(ExtractionFrameContext frame)
        {
            MoveDirectOutputs(frame.Archive, frame.TmpDir, Request.OutputDir);
        }

        public void PlaceFolder(ExtractionFrameContext frame)
        {
            var folderName = ArchiveOutputFolderName(frame.DisplayPath, Request.Layout, Request.FolderName);
            var archiveFolder = CreateNumberedFolder(Path.Combine(Request.OutputDir, folderName));
            if (archiveFolder == "")
            {
                frame.Stop = true;
                frame.FailReason = "无法创建同名文件夹：" + Request.OutputDir;
                Result.ExitCode = -1;
                AddFailure(frame.Archive, frame.FailReason);
                return;
            }
            var single = frame.TopLevelCount == 1 || frame.FileCount == 1;
            string source;
            bool isDir;
            if (single)
            {
                source = frame.FileCount == frame.TopLevelCount ? frame.LastFile : frame.LastTopLevel;
                isDir = Directory.Exists(source);
                var dest = Path.Combine(archiveFolder, Path.GetFileName(source));
                var outFile = MoveItem(source, dest, isDir, false);
                if (string.Equals(outFile, source, StringComparison.OrdinalIgnoreCase))
                {
                    try { Directory.Delete(archiveFolder, false); } catch { }
                    frame.Stop = true;
                    frame.FailReason = "无法把解压结果移动到目标文件夹（可能权限不足、路径过长或目标被占用）";
                    Result.ExitCode = -1;
                    AddFailure(frame.Archive, frame.FailReason);
                    return;
                }
            }
            else
            {
                source = frame.TmpDir;
                isDir = true;
                var outFile = MoveItem(source, archiveFolder, true, true);
                if (string.Equals(outFile, source, StringComparison.OrdinalIgnoreCase))
                {
                    try { Directory.Delete(archiveFolder, false); } catch { }
                    frame.Stop = true;
                    frame.FailReason = "无法把解压结果移动到目标文件夹（可能权限不足、路径过长或目标被占用）";
                    Result.ExitCode = -1;
                    AddFailure(frame.Archive, frame.FailReason);
                    return;
                }
            }
            AddStep("移动: " + archiveFolder);
            AddOutput(archiveFolder);
        }
    }

    public static class ExtractionService
    {
        public static ExtractionResult Extract(ExtractionRequest request)
        {
            if (request == null) throw new ArgumentNullException("request");
            var ctx = new ExtractionTaskContext(request);
            ctx.Passwords = PasswordSession.Create(request.Config, request.Password, request.Credential);
            try
            {
                if (!File.Exists(request.SourcePath))
                {
                    ctx.AddFailure(request.SourcePath, "文件不存在");
                    ctx.Result.ExitCode = 1;
                    return ctx.Result;
                }
                if (!Directory.Exists(request.OutputDir))
                {
                    ctx.AddFailure(request.SourcePath, "输出文件夹不存在：" + request.OutputDir);
                    ctx.Result.ExitCode = 1;
                    return ctx.Result;
                }
                var tmpRoot = Path.Combine(Path.GetTempPath(), "SmartZip-" + System.Diagnostics.Process.GetCurrentProcess().Id
                    + "-" + Environment.TickCount + "-" + new Random().Next(100000, 999999));
                ctx.Result.TempRoot = tmpRoot;
                var frame = ctx.NewFrame(request.SourcePath, request.SourcePath, tmpRoot, request.Cancel);
                frame.Layout = request.Layout ?? "smart";
                frame.FolderName = request.FolderName ?? "";
                var pipeline = BuildPipeline();
                pipeline.Run(ctx, frame, null);
                var ok = ctx.Result.Errors.Count == 0 && frame.ExtractSucceeded;
                ctx.Result.Success = ok;
                ctx.Result.Status = ok ? "ok" : "failed";
                ctx.Result.ExitCode = frame.ExitCode;
                ctx.Result.ExtractedPassword = frame.ExtractedPassword;
                return ctx.Result;
            }
            catch (Exception ex)
            {
                ctx.AddFailure(request.SourcePath, ex.Message);
                ctx.Result.Success = false;
                ctx.Result.Status = "failed";
                ctx.Result.ExitCode = 1;
                return ctx.Result;
            }
            finally
            {
                try { if (Directory.Exists(ctx.Result.TempRoot)) Directory.Delete(ctx.Result.TempRoot, true); } catch { }
            }
        }

        private static Pipeline<ExtractionTaskContext, ExtractionFrameContext> BuildPipeline()
        {
            var p = new Pipeline<ExtractionTaskContext, ExtractionFrameContext>("extract");
            p.Add("frame-setup", 10, FrameSetupDown, FrameSetupUp);
            p.Add("archive-scan", 19, ArchiveScanDown);
            p.Add("embedded-extract", 22, ExtractDown);
            p.Add("output-rules", 28, OutputRulesDown);
            p.Add("layout-direct", 30, LayoutDirectDown, null, (c, f) => f.Layout == "direct");
            p.Add("layout-folder", 30, LayoutFolderDown, null, (c, f) => f.Layout != "direct" && (f.Layout != "smart" || f.FolderName != ""));
            p.Add("layout-smart", 30, LayoutSmartDown, null, (c, f) => f.Layout != "direct" && !(f.Layout != "smart" || f.FolderName != ""));
            return p;
        }

        private static void FrameSetupDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            frame.Layout = ctx.Request.Layout ?? "smart";
            frame.FolderName = ctx.Request.FolderName ?? "";
            try
            {
                if (Directory.Exists(frame.TmpDir)) Directory.Delete(frame.TmpDir, true);
                Directory.CreateDirectory(frame.TmpDir);
            }
            catch (Exception ex)
            {
                ctx.AddFailure(frame.Archive, "无法创建临时目录：" + ex.Message);
                frame.Stop = true;
            }
        }

        private static void FrameSetupUp(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            try { if (!string.IsNullOrEmpty(frame.TmpRoot) && Directory.Exists(frame.TmpRoot)) Directory.Delete(frame.TmpRoot, true); } catch { }
        }

        private static void ArchiveScanDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            var detect = ArchiveDetect.Detect(frame.Archive, new DetectOptions { ConfiguredExts = ctx.Config.GetList("ext") });
            frame.DetectedFormat = detect.Format;
            ctx.AddStep("压缩包: ." + detect.Extension + " 偏移 0（从 0 起算）");
        }

        private static string ResolveSevenZip(ExtractionTaskContext ctx)
        {
            if (!string.IsNullOrEmpty(ctx.Request.SevenZipExe)) return ctx.Request.SevenZipExe;
            var zipDir = ctx.Config.ResolvePath("zipDir");
            return Path.Combine(zipDir, "7z.exe");
        }

        private static bool ArchiveNeedsPassword(ExtractionTaskContext ctx, ExtractionFrameContext frame, string exe)
        {
            try
            {
                if (ZipProbe.ParseZipEncryption(frame.Archive) != null) return true;
                var split = EmbeddedArchive.SplitVolumeInfo(frame.Archive);
                if (split != null && split.HeaderEncrypted) return true;
                string stdout, stderr;
                var list = ctx.Runner.RunCapture(exe, "l -slt -bsp1 " + PathUtil.QuoteArg(frame.Archive), true, out stdout, out stderr, null, ctx.Request.Cancel);
                var combined = (stdout ?? "") + "\n" + (stderr ?? "");
                if (combined.IndexOf("Encrypted = +", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (Regex.IsMatch(combined, "(?i)wrong password|enter password|cannot open encrypted|encrypted archive"))
                    return true;
            }
            catch { }
            return false;
        }

        private static void ExtractDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            if (frame.Stop) return;
            var exe = ResolveSevenZip(ctx);
            if (!File.Exists(exe))
            {
                frame.Stop = true;
                frame.FailReason = "无法启动 7-Zip：找不到 " + exe;
                ctx.AddFailure(frame.Archive, frame.FailReason);
                return;
            }
            ctx.AddStep("7-Zip 探测: " + frame.DisplayPath);
            var needsPassword = ArchiveNeedsPassword(ctx, frame, exe);
            var passwordToUse = "";
            if (needsPassword)
            {
                ctx.AddStep("密码候选: " + ctx.Passwords.CandidateCount + " 个");
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var cand in ctx.Passwords.Candidates)
                {
                    if (string.IsNullOrEmpty(cand) || !seen.Add(cand)) continue;
                    // 7z t 校验密码，不写出产物，避免错误密码污染临时目录。
                    var test = ctx.Runner.Run(exe, "t -y " + PathUtil.QuoteArg("-p" + cand) + " " + PathUtil.QuoteArg(frame.Archive), true, null, ctx.Request.Cancel);
                    if (test.Started && test.ExitCode == 0)
                    {
                        passwordToUse = cand;
                        ctx.Passwords.Used.Add(cand);
                        break;
                    }
                }
                if (passwordToUse == "")
                {
                    frame.Stop = true;
                    frame.FailReason = "密码错误或压缩包已加密";
                    ctx.AddFailure(frame.Archive, frame.FailReason);
                    ctx.AddStep("[2] 解压 <--> " + frame.DisplayPath);
                    return;
                }
                ctx.AddStep("密码匹配: 7-Zip");
            }
            var args = "-aou -o" + PathUtil.QuoteArg(frame.TmpDir);
            if (frame.DetectedFormat == "RAR5")
            {
                var ext = Path.GetExtension(frame.DisplayPath).TrimStart('.').ToLowerInvariant();
                if (ext != "rar" && ext != "exe") args += " -tRar5";
            }
            else if (frame.DetectedFormat == "RAR4" || frame.DetectedFormat == "RAR")
            {
                var ext = Path.GetExtension(frame.DisplayPath).TrimStart('.').ToLowerInvariant();
                if (ext != "rar" && ext != "exe") args += " -tRar";
            }
            if (passwordToUse != "")
                args += " " + PathUtil.QuoteArg("-p" + passwordToUse);
            var run = ctx.Runner.Run(exe, "x " + PathUtil.QuoteArg(frame.Archive) + " " + args, true, null, ctx.Request.Cancel);
            frame.ExitCode = run.ExitCode;
            ctx.Result.ExitCode = run.ExitCode;
            if (!run.Started || run.ExitCode != 0)
            {
                frame.Stop = true;
                frame.FailReason = run.Error != "" ? "无法启动 7-Zip：" + run.Error
                    : (needsPassword ? "密码错误或压缩包已加密" : "解压失败（7-Zip 返回值 " + run.ExitCode + "）");
                ctx.AddFailure(frame.Archive, frame.FailReason);
                ctx.AddStep("[" + run.ExitCode + "] 解压 <--> " + frame.DisplayPath);
                return;
            }
            frame.ExtractSucceeded = true;
            frame.ExtractedPassword = passwordToUse;
            ctx.AddStep("[0] 解压 <--> " + frame.DisplayPath);
        }

        private static void OutputRulesDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            if (frame.Stop || !frame.ExtractSucceeded) return;
            ctx.PrepareOutputPlan(frame);
            if (frame.TopLevelCount == 0)
            {
                frame.Stop = true;
                frame.FailReason = "解压完成但没有得到任何文件";
                ctx.AddFailure(frame.Archive, frame.FailReason);
                return;
            }
            var files = 0L;
            foreach (var f in Directory.GetFiles(frame.TmpDir, "*", SearchOption.AllDirectories)) files++;
            ctx.AddStep("输出: " + files + " 个文件 / " + frame.TotalBytes + " 字节");
        }

        private static void LayoutDirectDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            if (frame.Stop || !frame.ExtractSucceeded) return;
            ctx.PlaceDirect(frame);
        }

        private static void LayoutFolderDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            if (frame.Stop || !frame.ExtractSucceeded) return;
            ctx.PlaceFolder(frame);
        }

        private static void LayoutSmartDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            if (frame.Stop || !frame.ExtractSucceeded) return;
            ctx.PlaceSmart(frame);
        }
    }
}
