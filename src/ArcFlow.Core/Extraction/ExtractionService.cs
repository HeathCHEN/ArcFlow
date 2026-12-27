using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Mojibake;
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
        public bool Nesting;
        public bool NestingMuilt;
        public bool DeleteIntermediate = true;
        public bool CopyTo;
        public string CopyToDir = "";
        public bool DelAfterCopy;
        public bool CopyCancelCleanup = true;
        public bool DelSource;
        public bool DelWhenHasPass;
        public string FallbackMode = "";
        public bool RulesOn = true;
        public bool MojibakeFix = true;
        public List<string> Excludes = new List<string>();
        public Dictionary<string, string> RenameExt = new Dictionary<string, string>(StringComparer.Ordinal);
        public List<string> LogOptions = new List<string>();
        public Func<bool> Cancel;
    }

    public sealed class CopyRecord
    {
        public string Source = "";
        public string Path = "";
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
        public List<CopyRecord> Copies = new List<CopyRecord>();
        public List<string> Steps = new List<string>();
        public List<string> Sources = new List<string>();
        public string TempRoot = "";
        public int ExitCode = -1;
        public string ExtractedPassword = "";
        public string TaskId = "";
        public DateTime StartTime;
        public long StartQpc;
        public long EndQpc;
        public long DurationMs;
        public List<string> LogOptions = new List<string>();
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
        public string OutputDir = "";
        public bool IsNested;
        public bool IsFinalize;
        public int NestingDepth;
        public string OutputsPlanMode = "";
        public List<string> OutputsPlanItems = new List<string>();
        public string PrimaryOutput = "";
        public bool PrimaryOutputIsDir;
        public bool PrimarySingle;
        public long OriginalSize;
        public DateTime OriginalTime;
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
        public readonly HashSet<string> KeepOutputNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> PendingDeleteSources = new List<string>();
        public bool CopyFailed;
        public bool CopySkipped;
        public bool Cancelled;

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
            if (string.IsNullOrEmpty(path) || (!File.Exists(path) && !Directory.Exists(path))) return;
            var full = Path.GetFullPath(path).TrimEnd('\\');
            for (var i = 0; i < Result.Outputs.Count; i++)
            {
                var outPath = Result.Outputs[i];
                var outFull = Path.GetFullPath(outPath).TrimEnd('\\');
                if (string.Equals(outFull, full, StringComparison.OrdinalIgnoreCase)) return;
                if (Directory.Exists(outPath) && full.StartsWith(outFull + "\\", StringComparison.OrdinalIgnoreCase))
                    return;
            }
            if (Directory.Exists(path))
            {
                Result.Outputs.RemoveAll(p =>
                {
                    var pFull = Path.GetFullPath(p).TrimEnd('\\');
                    return pFull.StartsWith(full + "\\", StringComparison.OrdinalIgnoreCase);
                });
            }
            Result.Outputs.Add(path);
            Result.LocalOutputs = new List<string>(Result.Outputs);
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

        private void ApplyDeleteExp(string dir, List<string> patterns)
        {
            if (patterns == null || patterns.Count == 0) return;
            try
            {
                foreach (var item in Directory.GetFileSystemEntries(dir))
                {
                    var name = Path.GetFileName(item);
                    var matched = false;
                    foreach (var pattern in patterns)
                    {
                        if (string.IsNullOrEmpty(pattern)) continue;
                        try { if (Regex.IsMatch(name, pattern)) { matched = true; break; } }
                        catch { }
                    }
                    if (matched)
                    {
                        try
                        {
                            if (Directory.Exists(item)) Directory.Delete(item, true);
                            else File.Delete(item);
                            AddStep("删除: " + item + "（匹配 deleteExp）");
                        }
                        catch { }
                    }
                    else if (Directory.Exists(item)) ApplyDeleteExp(item, patterns);
                }
            }
            catch { }
        }

        public void PrepareOutputPlan(ExtractionFrameContext frame)
        {
            if (Request.RulesOn)
                ApplyDeleteExp(frame.TmpDir, Config.GetList("deleteExp"));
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
                var moved = MoveDirectOutputs(frame.Archive, frame.TmpDir, frame.OutputDir);
                frame.OutputsPlanMode = "direct";
                frame.OutputsPlanItems = moved;
                return;
            }
            var source = frame.FileCount == frame.TopLevelCount ? frame.LastFile : frame.LastTopLevel;
            if (string.IsNullOrEmpty(source)) return;
            var isDir = Directory.Exists(source);
            var name = Path.GetFileName(source);
            var dest = Path.Combine(frame.OutputDir, name);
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
            frame.PrimaryOutput = outFile;
            frame.PrimaryOutputIsDir = isDir;
            frame.PrimarySingle = true;
            frame.OutputsPlanMode = "primary";
            frame.OutputsPlanItems = new List<string> { outFile };
        }

        public void PlaceDirect(ExtractionFrameContext frame)
        {
            var moved = MoveDirectOutputs(frame.Archive, frame.TmpDir, frame.OutputDir);
            frame.OutputsPlanMode = "direct";
            frame.OutputsPlanItems = moved;
        }

        public void PlaceFolder(ExtractionFrameContext frame)
        {
            var folderName = ArchiveOutputFolderName(frame.DisplayPath, Request.Layout, Request.FolderName);
            var archiveFolder = CreateNumberedFolder(Path.Combine(frame.OutputDir, folderName));
            if (archiveFolder == "")
            {
                frame.Stop = true;
                frame.FailReason = "无法创建同名文件夹：" + frame.OutputDir;
                Result.ExitCode = -1;
                AddFailure(frame.Archive, frame.FailReason);
                return;
            }
            var single = frame.TopLevelCount == 1 || frame.FileCount == 1;
            string source;
            bool isDir;
            string outFile;
            if (single)
            {
                source = frame.FileCount == frame.TopLevelCount ? frame.LastFile : frame.LastTopLevel;
                isDir = Directory.Exists(source);
                var dest = Path.Combine(archiveFolder, Path.GetFileName(source));
                outFile = MoveItem(source, dest, isDir, false);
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
                outFile = MoveItem(source, archiveFolder, true, true);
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
            KeepOutputNames.Add(Path.GetFullPath(archiveFolder).TrimEnd('\\'));
            frame.PrimaryOutput = outFile;
            frame.PrimaryOutputIsDir = isDir;
            frame.PrimarySingle = single;
            frame.OutputsPlanMode = "primary";
            frame.OutputsPlanItems = new List<string> { outFile };
        }

        private static bool ValidOutputName(string name)
        {
            return !Regex.IsMatch(name ?? "", "(?i)[<>:\"/\\\\|?*]|[ .]$|^(?:con|prn|aux|nul|conin\\$|conout\\$|com[0-9¹²³]|lpt[0-9¹²³])\\s*(?:\\.|$)");
        }

        private Dictionary<string, string> GetRenameMap(string section)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (Request.RulesOn)
            {
                foreach (var item in Config.GetList(section))
                {
                    var key = Regex.Replace(item, "<--->.*", "");
                    var value = Regex.Replace(item, ".+<--->", "");
                    if (map.ContainsKey(key)) continue;
                    map[key] = value;
                }
            }
            if (section == "renameExt" && Request.RenameExt != null)
            {
                foreach (var kv in Request.RenameExt)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    map[kv.Key.ToLowerInvariant()] = (kv.Value ?? "").ToLowerInvariant();
                }
            }
            return map;
        }

        private string RenameOutputName(string name, bool isDir, bool isArchive, Dictionary<string, string> renameExt, Dictionary<string, string> renameName, Dictionary<string, string> renameExp)
        {
            if (!isDir && renameExt.Count > 0)
            {
                string bestTarget = null;
                var bestLength = 0;
                foreach (var kv in renameExt)
                {
                    var suffix = "." + kv.Key;
                    if (suffix.Length <= bestLength) continue;
                    if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
                    var target = kv.Value;
                    if (ArchiveExtensions.IsArchiveExt(target, Config.GetList("ext")) && !isArchive) continue;
                    bestLength = suffix.Length;
                    bestTarget = target;
                }
                if (bestTarget != null)
                    name = name.Substring(0, name.Length - bestLength) + "." + bestTarget;
            }
            foreach (var kv in renameName)
                if (kv.Key != "" && name.IndexOf(kv.Key, StringComparison.Ordinal) >= 0)
                    name = name.Replace(kv.Key, kv.Value);
            foreach (var kv in renameExp)
            {
                try
                {
                    if (Regex.IsMatch(name, kv.Key))
                        name = Regex.Replace(name, kv.Key, kv.Value);
                }
                catch { }
            }
            return name;
        }

        private string RenameFinalOutputItem(string path, Dictionary<string, string> renameExt, Dictionary<string, string> renameName, Dictionary<string, string> renameExp)
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
            var name = Path.GetFileName(path);
            var dir = Path.GetDirectoryName(path) ?? "";
            var isDir = Directory.Exists(path);
            var newName = RenameOutputName(name, isDir, ArchiveDetect.IsArchiveFile(path), renameExt, renameName, renameExp);
            if (newName == "" || newName == name || !ValidOutputName(newName)) return path;
            var dest = Path.Combine(dir, newName);
            if (string.Equals(Path.GetFullPath(dest), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) return path;
            if (File.Exists(dest) || Directory.Exists(dest)) dest = PathDupl(dest, isDir);
            if (string.Equals(Path.GetFullPath(dest), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) return path;
            try
            {
                if (isDir) Directory.Move(path, dest);
                else File.Move(path, dest);
            }
            catch { return path; }
            AddStep("按规则改名: " + path + " -> " + dest);
            return dest;
        }

        private string RenameFinalOutputTree(string path, Dictionary<string, string> renameExt, Dictionary<string, string> renameName, Dictionary<string, string> renameExp, bool skipSelf)
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
            if (Directory.Exists(path))
            {
                try
                {
                    var attrs = File.GetAttributes(path);
                    if ((attrs & FileAttributes.ReparsePoint) != 0) return path;
                }
                catch { }
                var items = Directory.GetFileSystemEntries(path);
                Array.Sort(items, StringComparer.OrdinalIgnoreCase);
                foreach (var item in items)
                    RenameFinalOutputTree(item, renameExt, renameName, renameExp, false);
            }
            if (skipSelf) return path;
            return RenameFinalOutputItem(path, renameExt, renameName, renameExp);
        }

        private static bool IsReparsePoint(string path)
        {
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch { return false; }
        }

        private bool IsArchiveLikeOutput(string path)
        {
            if (Directory.Exists(path)) return false;
            var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            if (ArchiveExtensions.IsArchiveExt(ext, Config.GetList("ext"))) return true;
            return ArchiveDetect.IsArchiveFile(path);
        }

        public void CopyOutputsToTarget()
        {
            if (!Request.CopyTo) return;
            if (string.IsNullOrEmpty(Request.CopyToDir))
            {
                if (Result.Outputs.Count > 0) AddFailure("", "已启用复制到文件夹，但目标文件夹为空");
                return;
            }
            var destRoot = Request.CopyToDir;
            if (!Regex.IsMatch(destRoot, "(?i)^[a-z]:\\\\$")) destRoot = destRoot.TrimEnd('\\');
            var localOutputs = new List<string>(Result.Outputs);
            var pending = new List<string>();
            foreach (var src in Result.Outputs)
            {
                if (!File.Exists(src) && !Directory.Exists(src)) continue;
                if (Directory.Exists(src) && (destRoot.TrimEnd('\\') + "\\").StartsWith(src.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    AddFailure(src, "复制目标文件夹位于源文件夹内部，已跳过复制");
                    continue;
                }
                pending.Add(src);
            }
            if (pending.Count == 0) return;
            var filtered = new List<string>();
            foreach (var src in pending)
            {
                if (IsReparsePoint(src)) AddFailure(src, "复制源包含重解析点，已跳过");
                else filtered.Add(src);
            }
            pending = filtered;
            if (pending.Count == 0) return;
            var allArchiveLike = true;
            foreach (var src in pending) if (!IsArchiveLikeOutput(src)) { allArchiveLike = false; break; }
            if (allArchiveLike && pending.Count > 0)
            {
                CopySkipped = true;
                AddStep("复制确认: 静默模式，结果仍以压缩包为主，已跳过复制");
                return;
            }
            if (!Directory.Exists(destRoot))
            {
                try { Directory.CreateDirectory(destRoot); }
                catch (Exception ex)
                {
                    AddStep("复制失败: 无法创建 " + destRoot);
                    AddFailure(destRoot, "无法创建复制目标文件夹：" + ex.Message);
                    return;
                }
            }
            var copyFailed = false;
            var copiedMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var src in pending)
            {
                var name = Path.GetFileName(src);
                if (name == "") continue;
                var isDir = Directory.Exists(src);
                var dest = Path.Combine(destRoot, name);
                if (File.Exists(dest) || Directory.Exists(dest)) dest = PathDupl(dest, isDir);
                try
                {
                    if (isDir)
                    {
                        Directory.CreateDirectory(dest);
                        foreach (var dir in Directory.GetDirectories(src, "*", SearchOption.AllDirectories))
                        {
                            if (IsReparsePoint(dir)) continue;
                            var rel = dir.Substring(src.Length).TrimStart('\\');
                            Directory.CreateDirectory(Path.Combine(dest, rel));
                        }
                        foreach (var file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
                        {
                            if (IsReparsePoint(file)) continue;
                            var rel = file.Substring(src.Length).TrimStart('\\');
                            var target = Path.Combine(dest, rel);
                            var parent = Path.GetDirectoryName(target);
                            if (!Directory.Exists(parent)) Directory.CreateDirectory(parent);
                            File.Copy(file, target, true);
                        }
                    }
                    else
                    {
                        var parent = Path.GetDirectoryName(dest);
                        if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent)) Directory.CreateDirectory(parent);
                        File.Copy(src, dest, false);
                    }
                    AddStep("复制: " + dest);
                    Result.Copies.Add(new CopyRecord { Source = src, Path = dest });
                    copiedMap[src] = dest;
                }
                catch (Exception ex)
                {
                    copyFailed = true;
                    CopyFailed = true;
                    AddStep("复制失败: " + dest + "（" + ex.Message + "）");
                    AddFailure(src, "复制到指定文件夹失败：" + ex.Message);
                }
            }
            var newOutputs = new List<string>();
            foreach (var local in localOutputs)
            {
                string target;
                if (copiedMap.TryGetValue(local, out target) && (File.Exists(target) || Directory.Exists(target)))
                {
                    if (!newOutputs.Contains(target)) newOutputs.Add(target);
                }
                else if (File.Exists(local) || Directory.Exists(local))
                    newOutputs.Add(local);
            }
            Result.Outputs = newOutputs;
            Result.LocalOutputs = localOutputs;
            if (Request.DelAfterCopy && !copyFailed)
            {
                foreach (var rec in Result.Copies)
                {
                    try
                    {
                        if (File.Exists(rec.Source))
                        {
                            AddStep("复制后删除: " + rec.Source);
                            File.Delete(rec.Source);
                        }
                        else if (Directory.Exists(rec.Source))
                        {
                            AddStep("复制后删除: " + rec.Source);
                            Directory.Delete(rec.Source, true);
                        }
                    }
                    catch (Exception ex)
                    {
                        AddFailure(rec.Source, "复制后删除解压产物失败：" + ex.Message);
                    }
                }
            }
        }

        public void FinalizeOutputRenames()
        {
            var renameExt = GetRenameMap("renameExt");
            var renameName = GetRenameMap("renameName");
            var renameExp = GetRenameMap("renameExp");
            if (renameExt.Count == 0 && renameName.Count == 0 && renameExp.Count == 0) return;
            var targets = new List<string>(Result.Outputs);
            foreach (var src in targets)
            {
                if (!File.Exists(src) && !Directory.Exists(src)) continue;
                var oldPath = src;
                var skipSelf = KeepOutputNames.Contains(Path.GetFullPath(src).TrimEnd('\\'));
                var newPath = RenameFinalOutputTree(src, renameExt, renameName, renameExp, skipSelf);
                if (string.Equals(Path.GetFullPath(oldPath), Path.GetFullPath(newPath), StringComparison.OrdinalIgnoreCase)) continue;
                for (var i = 0; i < Result.Outputs.Count; i++)
                    if (string.Equals(Path.GetFullPath(Result.Outputs[i]), Path.GetFullPath(oldPath), StringComparison.OrdinalIgnoreCase))
                        Result.Outputs[i] = newPath;
                for (var i = 0; i < Result.LocalOutputs.Count; i++)
                    if (string.Equals(Path.GetFullPath(Result.LocalOutputs[i]), Path.GetFullPath(oldPath), StringComparison.OrdinalIgnoreCase))
                        Result.LocalOutputs[i] = newPath;
            }
        }
    }

    public static class ExtractionService
    {
        public static ExtractionResult Extract(ExtractionRequest request)
        {
            if (request == null) throw new ArgumentNullException("request");
            var ctx = new ExtractionTaskContext(request);
            ctx.Passwords = PasswordSession.Create(request.Config, request.Password, request.Credential);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            ctx.Result.TaskId = Guid.NewGuid().ToString().ToUpperInvariant();
            ctx.Result.StartTime = DateTime.Now;
            ctx.Result.StartQpc = System.Diagnostics.Stopwatch.GetTimestamp();
            ctx.Result.LogOptions = new List<string>(request.LogOptions ?? new List<string>());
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
                var effectiveArchive = request.SourcePath;
                var split = ArchiveDetect.InspectSplit(request.SourcePath);
                if (split.IsVolume)
                {
                    if (!split.Complete)
                    {
                        var failPath = split.FirstExists && !string.IsNullOrEmpty(split.First) ? split.First : request.SourcePath;
                        ctx.AddFailure(failPath, split.Reason != "" ? split.Reason : "分卷不齐全，停止解压");
                        ctx.Result.ExitCode = 1;
                        return ctx.Result;
                    }
                    effectiveArchive = split.FirstExists && !string.IsNullOrEmpty(split.First) ? split.First : request.SourcePath;
                    ctx.Result.Sources.Clear();
                    ctx.Result.Sources.Add(effectiveArchive);
                }
                var tmpRoot = Path.Combine(Path.GetTempPath(), "SmartZip-" + System.Diagnostics.Process.GetCurrentProcess().Id
                    + "-" + Environment.TickCount + "-" + new Random().Next(100000, 999999));
                ctx.Result.TempRoot = tmpRoot;
                var frame = ctx.NewFrame(effectiveArchive, effectiveArchive, tmpRoot, request.Cancel);
                frame.Layout = request.Layout ?? "smart";
                frame.FolderName = request.FolderName ?? "";
                frame.OutputDir = request.OutputDir;
                var pipeline = BuildPipeline();
                pipeline.Run(ctx, frame, null);
                var finalizeFrame = new ExtractionFrameContext { IsFinalize = true, IsNested = false, Cancel = request.Cancel };
                pipeline.Run(ctx, finalizeFrame, null);
                ctx.Result.Outputs.RemoveAll(p => !File.Exists(p) && !Directory.Exists(p));
                ctx.Result.LocalOutputs.RemoveAll(p => !File.Exists(p) && !Directory.Exists(p));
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
                ctx.Result.EndQpc = System.Diagnostics.Stopwatch.GetTimestamp();
                ctx.Result.DurationMs = sw.ElapsedMilliseconds;
                try { if (Directory.Exists(ctx.Result.TempRoot)) Directory.Delete(ctx.Result.TempRoot, true); } catch { }
            }
        }

        private static Pipeline<ExtractionTaskContext, ExtractionFrameContext> BuildPipeline()
        {
            var p = new Pipeline<ExtractionTaskContext, ExtractionFrameContext>("extract");
            p.Add("nested-mark", 1, NestedMarkDown, NestedMarkUp, (c, f) => f.IsNested && !f.IsFinalize);
            p.Add("frame-setup", 10, FrameSetupDown, FrameSetupUp, (c, f) => !f.IsFinalize);
            p.Add("archive-scan", 19, ArchiveScanDown, null, (c, f) => !f.IsFinalize);
            p.Add("embedded-extract", 22, ExtractDown, null, (c, f) => !f.IsFinalize);
            p.Add("output-rules", 28, OutputRulesDown, null, (c, f) => !f.IsFinalize);
            p.Add("layout-direct", 30, LayoutDirectDown, null, (c, f) => !f.IsFinalize && f.Layout == "direct");
            p.Add("layout-folder", 30, LayoutFolderDown, null, (c, f) => !f.IsFinalize && !f.IsNested && f.Layout != "direct" && (f.Layout != "smart" || f.FolderName != ""));
            p.Add("layout-smart", 30, LayoutSmartDown, null, (c, f) => !f.IsFinalize && f.Layout != "direct" && (f.IsNested || !(f.Layout != "smart" || f.FolderName != "")));
            p.Add("nested-expand", 32, NestedExpandDown, null, (c, f) => !f.IsFinalize && (c.Request.Nesting || c.Request.NestingMuilt));
            p.Add("output-final-rename", 44, null, OutputFinalRenameUp, (c, f) => !f.IsFinalize && !f.IsNested);
            p.Add("copy-outputs", 40, null, CopyOutputsUp, (c, f) => !f.IsFinalize && !f.IsNested && c.Request.CopyTo);
            p.Add("mojibake-auto", 104, MojibakeAutoDown, null, (c, f) => f.IsFinalize && c.Request.MojibakeFix);
            p.Add("finalize-delete-sources", 120, FinalizeDeleteSourcesDown, null, (c, f) => f.IsFinalize && (c.Request.DelSource || c.Request.DelWhenHasPass));
            return p;
        }

        private static bool HasMojibakeOutputs(List<string> outputs)
        {
            foreach (var output in outputs)
            {
                if (!File.Exists(output) && !Directory.Exists(output)) continue;
                if (MojibakeService.IsGarbledName(Path.GetFileName(output))) return true;
                if (Directory.Exists(output))
                {
                    try
                    {
                        foreach (var child in Directory.GetFileSystemEntries(output))
                            if (MojibakeService.IsGarbledName(Path.GetFileName(child))) return true;
                    }
                    catch { }
                }
            }
            return false;
        }

        private static void MojibakeAutoDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            if (!HasMojibakeOutputs(ctx.Result.Outputs)) return;
            var plan = MojibakeService.BuildMojibakePlan(ctx.Result.Outputs);
            if (plan.Count == 0) return;
            var applied = MojibakeService.ApplyPlan(plan);
            foreach (var step in applied.Steps) ctx.AddStep(step);
            if (applied.Applied > 0)
            {
                for (var i = 0; i < ctx.Result.Outputs.Count; i++)
                {
                    string renamed;
                    if (applied.Renamed.TryGetValue(ctx.Result.Outputs[i], out renamed))
                        ctx.Result.Outputs[i] = renamed;
                }
                if (!HasMojibakeOutputs(ctx.Result.Outputs))
                    ctx.AddStep("自动还原乱码文件名: " + applied.Applied + " 项");
            }
        }

        private static void FrameSetupDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            try
            {
                frame.TmpDir = Path.Combine(frame.TmpRoot, "x");
                if (Directory.Exists(frame.TmpRoot)) Directory.Delete(frame.TmpRoot, true);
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
            if (ctx.Request.Excludes != null)
                foreach (var exclude in ctx.Request.Excludes)
                    if (!string.IsNullOrEmpty(exclude)) args += " " + exclude;
            var run = ctx.Runner.Run(exe, "x " + PathUtil.QuoteArg(frame.Archive) + " " + args, true, null, ctx.Request.Cancel);
            frame.ExitCode = run.ExitCode;
            ctx.Result.ExitCode = run.ExitCode;
            var fallbackUsed = false;
            if (run.Started && run.ExitCode != 0)
            {
                try
                {
                    if (Directory.Exists(frame.TmpDir))
                    {
                        Directory.Delete(frame.TmpDir, true);
                        Directory.CreateDirectory(frame.TmpDir);
                    }
                }
                catch { }
                string fallbackError;
                if (FallbackExtraction.TryExtract(ctx.Config, frame.Archive, frame.TmpDir, passwordToUse, ctx.Request.FallbackMode, out fallbackError))
                {
                    fallbackUsed = true;
                    frame.ExitCode = 0;
                    ctx.Result.ExitCode = 0;
                    ctx.AddStep("回退引擎解压: " + frame.DisplayPath);
                }
                else if (fallbackError != "")
                {
                    ctx.AddStep("回退引擎失败: " + fallbackError);
                }
            }
            if (!run.Started || (!fallbackUsed && run.ExitCode != 0))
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
            if (!frame.IsNested && (ctx.Request.DelSource || (passwordToUse != "" && ctx.Request.DelWhenHasPass))
                && !string.IsNullOrEmpty(ctx.Request.SourcePath))
            {
                var key = ctx.Request.SourcePath.ToLowerInvariant();
                var exists = false;
                foreach (var old in ctx.PendingDeleteSources) if (old.ToLowerInvariant() == key) { exists = true; break; }
                if (!exists) ctx.PendingDeleteSources.Add(ctx.Request.SourcePath);
            }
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

        private static void OutputFinalRenameUp(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            ctx.FinalizeOutputRenames();
        }

        private static void CopyOutputsUp(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            ctx.CopyOutputsToTarget();
        }

        private static void FinalizeDeleteSourcesDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            if (ctx.PendingDeleteSources.Count == 0) return;
            var clean = ctx.Result.Errors.Count == 0 && !ctx.CopyFailed && !ctx.CopySkipped && !ctx.Cancelled;
            if (clean)
            {
                foreach (var src in ctx.PendingDeleteSources)
                {
                    if (!File.Exists(src) && !Directory.Exists(src)) continue;
                    var reason = "";
                    try
                    {
                        var permanent = Environment.GetEnvironmentVariable("ARCFLOW_TEST_PERMANENT_DELETE") == "1"
                    || Environment.GetEnvironmentVariable("SMARTZIP_TEST_PERMANENT_DELETE") == "1";
                        if (permanent)
                        {
                            if (Directory.Exists(src)) Directory.Delete(src, true);
                            else File.Delete(src);
                        }
                        else
                        {
                            if (Directory.Exists(src))
                                Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(src, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                            else
                                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(src, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                        }
                    }
                    catch (Exception ex) { reason = ex.Message; }
                    if (File.Exists(src) || Directory.Exists(src))
                    {
                        if (string.IsNullOrEmpty(reason)) reason = "未知错误";
                        var msg = (Environment.GetEnvironmentVariable("ARCFLOW_TEST_PERMANENT_DELETE") == "1"
                    || Environment.GetEnvironmentVariable("SMARTZIP_TEST_PERMANENT_DELETE") == "1"
                            ? "永久删除失败（测试删除模式；文件被占用或权限不足）："
                            : "回收站操作失败（文件被占用、权限不足或回收站不可用）：") + reason;
                        ctx.AddStep("删除源文件失败: " + src + " / " + msg);
                        ctx.AddFailure(src, "解压完成但删除源文件失败：" + msg);
                    }
                    else ctx.AddStep(src);
                }
            }
            else
            {
                foreach (var src in ctx.PendingDeleteSources)
                    ctx.AddStep("未删除源文件（本次任务存在失败/跳过/复制问题）: " + Path.GetFileName(src));
            }
            ctx.PendingDeleteSources.Clear();
        }

        private static void NestedMarkDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            ctx.AddStep("嵌套: " + frame.Archive);
            try
            {
                var fi = new FileInfo(frame.Archive);
                if (fi.Exists)
                {
                    frame.OriginalSize = fi.Length;
                    frame.OriginalTime = fi.LastWriteTime;
                }
            }
            catch { }
        }

        private static void NestedMarkUp(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            ctx.AddStep("解压嵌套 <--> " + frame.Archive);
            if (!ctx.Request.DeleteIntermediate || !frame.ExtractSucceeded) return;
            try
            {
                if (!File.Exists(frame.Archive)) return;
                var fi = new FileInfo(frame.Archive);
                if (fi.Length == frame.OriginalSize && fi.LastWriteTime == frame.OriginalTime)
                    File.Delete(frame.Archive);
            }
            catch { }
        }

        private static void NestedExpandDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            if (frame.OutputsPlanMode == "" || frame.Stop) return;
            var depth = frame.NestingDepth + 1;
            var candidates = new List<string>();
            if (frame.OutputsPlanMode == "direct")
            {
                var count = frame.OutputsPlanItems.Count;
                foreach (var path in frame.OutputsPlanItems)
                {
                    if (Directory.Exists(path))
                    {
                        if (count == 1 && ctx.Request.NestingMuilt)
                        {
                            try
                            {
                                foreach (var file in Directory.GetFiles(path))
                                    candidates.Add(file);
                            }
                            catch { }
                        }
                    }
                    else if (File.Exists(path))
                    {
                        if (count == 1 ? ctx.Request.Nesting : ctx.Request.NestingMuilt)
                            candidates.Add(path);
                    }
                }
            }
            else if (frame.OutputsPlanItems.Count > 0)
            {
                var outFile = frame.OutputsPlanItems[0];
                if (!frame.PrimaryOutputIsDir)
                {
                    if (ctx.Request.Nesting) candidates.Add(outFile);
                }
                else if (ctx.Request.NestingMuilt && Directory.Exists(outFile))
                {
                    try
                    {
                        foreach (var file in Directory.GetFiles(outFile))
                            candidates.Add(file);
                    }
                    catch { }
                }
            }
            foreach (var cand in candidates)
            {
                if (!File.Exists(cand)) continue;
                if (depth > 8)
                {
                    ctx.AddStep("嵌套超过上限: " + cand);
                    ctx.AddFailure(cand, "嵌套层数超过上限（8 层），未继续解压：" + Path.GetFileName(cand));
                    continue;
                }
                var ext = Path.GetExtension(cand).TrimStart('.').ToLowerInvariant();
                var isArchiveExt = ArchiveExtensions.IsArchiveExt(ext, ctx.Config.GetList("ext"));
                if (!isArchiveExt && !ArchiveDetect.IsArchiveFile(cand) && ArchiveDetect.Volumes(cand).Kind == "single")
                    continue;
                var childTmp = Path.Combine(Path.GetTempPath(), "SmartZip-" + System.Diagnostics.Process.GetCurrentProcess().Id
                    + "-" + Environment.TickCount + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                var child = new ExtractionFrameContext
                {
                    Archive = cand,
                    DisplayPath = cand,
                    TmpRoot = childTmp,
                    IsNested = true,
                    NestingDepth = depth,
                    Layout = ctx.Request.Layout == "direct" ? "direct" : "smart",
                    FolderName = "",
                    OutputDir = Path.GetDirectoryName(cand) ?? "",
                    Cancel = ctx.Request.Cancel
                };
                frame.Children.Add(child);
            }
        }
    }
}
