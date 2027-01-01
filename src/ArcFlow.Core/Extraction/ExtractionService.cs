using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Text.RegularExpressions;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Flow;
using ArcFlow.Core.Mojibake;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Pipeline;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Extraction
{
    public sealed class PasswordPromptRequest
    {
        public string Archive = "";
        public int Attempt;
        public string LastError = "";
        public int CandidateCount;
        public bool VaultLocked;
    }

    public sealed class VaultUnlockRequest
    {
        public ConfigSnapshot Config;
        public VaultData Vault;
        public string Archive = "";
    }

    public sealed class ExtractionRequest
    {
        public ConfigSnapshot Config;
        public string SourcePath = "";
        // The actual user selection, before reducing a set to the first volume.
        public List<string> SelectedSources = new List<string>();
        public string OutputDir = "";
        public string Layout = "smart";
        public string FolderName = "";
        public string Password = "";
        public string SevenZipExe = "";
        // Compatibility only. Headless extraction never launches the GUI executable.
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
        public CancellationToken Cancellation;
        public string CodePage = "";
        public string AsExt = "";
        public bool? Precheck;
        public bool? EmbeddedAuto;
        public bool NonBlocking;
        public Func<bool> CanRecycle;
        public Action<PipelineProgress> Progress;
        // Interactive hooks. Null in headless/silent mode; callers only wire them when UI is allowed.
        public Func<PasswordPromptRequest, string> PasswordPrompt;
        public Func<VaultUnlockRequest, VaultCredential> VaultUnlock;

        internal ExtractionRequest Snapshot()
        {
            var copy = (ExtractionRequest)MemberwiseClone();
            copy.SelectedSources = new List<string>(SelectedSources ?? new List<string>());
            copy.Excludes = new List<string>(Excludes ?? new List<string>());
            copy.RenameExt = new Dictionary<string, string>(RenameExt ?? new Dictionary<string, string>(), StringComparer.Ordinal);
            copy.LogOptions = new List<string>(LogOptions ?? new List<string>());
            return copy;
        }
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
        public bool Busy;
        public bool Cancelled;
        public int EngineExitCode = -1;
        public List<ExtractionIssue> Skips = new List<ExtractionIssue>();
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
        internal bool Placed;
        internal SourceGroup Group;
        internal string Input;
        internal string EngineOptions = "";
        internal bool IsVolume { get { return Group != null && Group.IsVolume; } }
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
        // Compatibility mirrors for callers inspecting legacy frame state.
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
        // Legacy context fields retained for existing DLL consumers. New runs use
        // the injected execution delegate and the batch-owned recycle plan.
        public readonly SevenZipRunner Runner = new SevenZipRunner();
        public PasswordSession Passwords;
        public readonly HashSet<string> KeepOutputNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> PendingDeleteSources = new List<string>();
        internal EngineRun Run = SevenZipRunner.RunEngine;
        internal Action<string> Recycle = ExtractionService.Recycle;
        internal readonly List<FileStamp> Intermediate = new List<FileStamp>();
        internal readonly List<FileStamp> Copied = new List<FileStamp>();
        internal readonly List<FileStamp> Products = new List<FileStamp>();
        internal readonly List<string> Rules = new List<string>();
        internal readonly NestingMode Nesting;
        internal readonly SourcePolicy Policy;
        internal SourceGroup Root;
        internal bool Committed;
        internal bool AutoDetect { get { return Request.EmbeddedAuto ?? Config.GetBool("embeddedAuto", true); } }
        public bool CopyFailed;
        public bool CopySkipped;
        public bool Cancelled;

        public ExtractionTaskContext(ExtractionRequest request)
        {
            Request = request;
            Config = request.Config;
            Result = new ExtractionResult();
            Result.Sources.Add(request.SourcePath);
            Nesting = (request.Nesting ? NestingMode.Single : NestingMode.Off)
                | (request.NestingMuilt ? NestingMode.Top : NestingMode.Off);
            Policy = request.DelSource ? SourcePolicy.Recycle :
                request.DelWhenHasPass ? SourcePolicy.IfPassword : SourcePolicy.Keep;
        }

        internal bool IsCancelled()
        {
            if (!Cancelled)
                Cancelled = Request.Cancellation.IsCancellationRequested || (Request.Cancel != null && Request.Cancel());
            return Cancelled;
        }

        internal void Check() { OutputCommit.Check(IsCancelled); }

        internal void NotifyExtractStart(ExtractionFrameContext frame)
        {
            var publish = Request.Progress;
            if (publish == null) return;
            try { publish(PipelineProgress.Mark("extract-start", frame)); }
            catch { /* 进度观察者不能中断真实解压。 */ }
        }

        internal void NotifyPasswordTry(ExtractionFrameContext frame, int index, int total)
        {
            var publish = Request.Progress;
            if (publish == null) return;
            try { publish(PipelineProgress.Mark("password-try", frame, index + "/" + total)); }
            catch { }
        }

        internal void NotifyPasswordPrompt(ExtractionFrameContext frame)
        {
            var publish = Request.Progress;
            if (publish == null) return;
            try { publish(PipelineProgress.Mark("password-prompt", frame)); }
            catch { }
        }

        internal void FailFrame(ExtractionFrameContext frame, string reason)
        {
            frame.Stop = true;
            frame.FailReason = reason;
            Result.ExitCode = 1;
            AddFailure(frame.Archive, reason);
        }

        internal void Skip(string path, string message)
        {
            Result.Skips.Add(new ExtractionIssue { Path = path, Message = message });
            AddStep(message + "：" + path);
        }

        internal void Finish()
        {
            Result.LocalOutputs.RemoveAll(p => !OutputCommit.Exists(p));
            Result.Outputs.RemoveAll(p => !OutputCommit.Exists(p));
            Result.Copies.RemoveAll(r => !OutputCommit.Exists(r.Path));
            foreach (var local in Result.LocalOutputs)
                if (!Result.Copies.Any(c => OutputCommit.Same(c.Source, local)) && !Result.Outputs.Contains(local)) Result.Outputs.Add(local);
            Result.Cancelled = Cancelled;
            Result.Success = Committed && !Cancelled && Result.Errors.Count == 0 && Result.Skips.Count == 0;
            Result.Status = Cancelled ? "cancelled" : Result.Success ? "ok" :
                Result.Outputs.Count > 0 ? "partial" : Result.Errors.Count > 0 ? "failed" : "skipped";
            Result.ExitCode = Result.Success ? 0 : 1;
            Result.EndQpc = System.Diagnostics.Stopwatch.GetTimestamp();
            Result.DurationMs = (long)((Result.EndQpc - Result.StartQpc) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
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

        internal void PrepareRules()
        {
            var rules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Request.RulesOn)
            {
                foreach (var ext in Config.GetList("excludeExt"))
                    if (!String.IsNullOrWhiteSpace(ext)) rules.Add("*." + ext.Trim().TrimStart('.'));
                foreach (var name in Config.GetList("excludeName"))
                    if (!String.IsNullOrEmpty(name)) rules.Add("*" + name + "*");
            }
            foreach (var option in Request.Excludes)
            {
                if (String.IsNullOrEmpty(option)) continue;
                var prefix = option.StartsWith("-xr!", StringComparison.OrdinalIgnoreCase) ? 4 :
                    option.StartsWith("-x!", StringComparison.OrdinalIgnoreCase) ? 3 : 0;
                if (prefix == 0 || option.Length == prefix) throw new ArgumentException("不支持的排除规则：" + option);
                rules.Add(option.Substring(prefix));
            }
            foreach (var pattern in rules)
            {
                if (pattern.IndexOfAny(new[] { '\\', '/', ':', '\0', '\r', '\n', '"' }) >= 0)
                    throw new ArgumentException("无效的排除规则：" + pattern);
                Rules.Add(pattern);
            }
        }

        private void Filter(string dir, List<Regex> filters, ExtractionFrameContext frame)
        {
            foreach (var item in Directory.GetFileSystemEntries(dir))
            {
                Check();
                var name = Path.GetFileName(item);
                if (filters.Any(rule => rule.IsMatch(name)))
                {
                    if (Directory.Exists(item)) Directory.Delete(item, true);
                    else File.Delete(item);
                    AddStep("按规则排除: " + item);
                }
                else if (Directory.Exists(item))
                {
                    Filter(item, filters, frame);
                    if (Directory.GetFileSystemEntries(item).Length == 0) Directory.Delete(item);
                }
                else
                {
                    frame.FileCount++;
                    frame.LastFile = item;
                    frame.TotalBytes = checked(frame.TotalBytes + new FileInfo(item).Length);
                }
            }
        }

        public void PrepareOutputPlan(ExtractionFrameContext frame)
        {
            OutputCommit.CheckTree(frame.TmpDir, IsCancelled);
            var filters = Rules.Select(p => new Regex("^" + Regex.Escape(p).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))).ToList();
            if (Request.RulesOn)
                foreach (var pattern in Config.GetList("deleteExp"))
                    if (pattern != "") filters.Add(new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(1)));
            frame.FileCount = 0;
            frame.LastFile = "";
            frame.TotalBytes = 0;
            Filter(frame.TmpDir, filters, frame);
            var top = Directory.GetFileSystemEntries(frame.TmpDir);
            Array.Sort(top, StringComparer.OrdinalIgnoreCase);
            frame.TopLevelCount = top.Length;
            frame.LastTopLevel = top.Length > 0 ? top[top.Length - 1] : "";
        }

        public void CleanEmptyFolders(string dir)
        {
            OutputCommit.CheckTree(dir, IsCancelled);
            Filter(dir, new List<Regex>(), new ExtractionFrameContext());
        }

        // Compatibility adapters. Layout and preview use the typed commit result directly.
        public string PathDupl(string path, bool isDir)
        {
            for (var i = 0; i < OutputCommit.Limit; i++)
            {
                var candidate = OutputCommit.Name(path, isDir, i);
                if (!OutputCommit.Exists(candidate)) return candidate;
            }
            throw OutputCommit.Exhausted(path);
        }

        public string CreateNumberedFolder(string basePath)
        {
            return OutputCommit.Reserve(basePath, true);
        }

        public string MoveDirectItem(string source, string destination)
        {
            return MoveItem(source, destination, Directory.Exists(source), false);
        }

        public string MoveItem(string source, string dest, bool isDir, bool reservedDirectory)
        {
            var outcome = OutputCommit.Move(source, dest, IsCancelled);
            if (outcome.Kind != MoveKind.Failed) return outcome.Destination;
            AddFailure(source, dest + " / " + outcome.Reason);
            return source;
        }

        public string ArchiveOutputFolderName(string archivePath, string layout, string customName)
        {
            var archiveName = Path.GetFileName(archivePath);
            if (!string.IsNullOrEmpty(customName)) return customName;
            if (layout == "archive-file-name") return archiveName;
            var name = Regex.Replace(archiveName, "(?i)\\.(?:tar\\.(?:gz|bz2|xz|zst|lzma)|(?:zip|7z|rar)\\.\\d+|part\\d+\\.rar|[^.]+)$", "").TrimEnd(' ', '.');
            return name != "" ? name : archiveName;
        }

        internal string Publish(ExtractionFrameContext frame, string source, string destination)
        {
            MoveOutcome result;
            try { result = OutputCommit.Move(source, destination, IsCancelled); }
            catch (PublishedCopyException ex)
            {
                AddOutput(ex.Published);
                FailFrame(frame, ex.Message);
                return null;
            }
            if (result.Kind == MoveKind.Failed || result.Kind == MoveKind.SamePath)
            {
                FailFrame(frame, "无法提交解压结果：" + destination + " / " + result.Reason);
                return null;
            }
            AddOutput(result.Destination);
            AddStep("移动: " + result.Destination);
            return result.Destination;
        }

        public List<string> MoveDirectOutputs(string frameArchive, string tempFolder, string targetDir)
        {
            var frame = new ExtractionFrameContext { Archive = frameArchive, TmpDir = tempFolder, OutputDir = targetDir };
            PlaceDirect(frame);
            return frame.OutputsPlanItems;
        }

        public void PlaceDirect(ExtractionFrameContext frame)
        {
            var items = Directory.GetFileSystemEntries(frame.TmpDir);
            Array.Sort(items, StringComparer.OrdinalIgnoreCase);
            frame.OutputsPlanMode = "direct";
            foreach (var item in items)
            {
                var placed = Publish(frame, item, Path.Combine(frame.OutputDir, Path.GetFileName(item)));
                if (placed == null) return;
                frame.OutputsPlanItems.Add(placed);
            }
            frame.Placed = items.Length > 0;
        }

        private void PlacePrimary(ExtractionFrameContext frame, string source, string destination)
        {
            var placed = Publish(frame, source, destination);
            if (placed == null) return;
            frame.Placed = true;
            frame.PrimaryOutput = placed;
            frame.PrimaryOutputIsDir = Directory.Exists(placed);
            frame.PrimarySingle = frame.TopLevelCount == 1;
            frame.OutputsPlanMode = "primary";
            frame.OutputsPlanItems = new List<string> { placed };
        }

        public void PlaceSmart(ExtractionFrameContext frame)
        {
            if (frame.TopLevelCount != 1) { PlaceDirect(frame); return; }
            var source = frame.FileCount == 1 ? frame.LastFile : frame.LastTopLevel;
            PlacePrimary(frame, source, Path.Combine(frame.OutputDir, Path.GetFileName(source)));
        }

        public void PlaceFolder(ExtractionFrameContext frame)
        {
            var name = ArchiveOutputFolderName(frame.DisplayPath, Request.Layout, Request.FolderName);
            if (String.IsNullOrEmpty(name) || !ValidOutputName(name)) { FailFrame(frame, "无效的目标目录名：" + name); return; }
            var folder = Path.Combine(frame.OutputDir, name);
            if (frame.TopLevelCount == 1)
            {
                folder = CreateNumberedFolder(folder);
                AddOutput(folder);
                var source = frame.FileCount == 1 ? frame.LastFile : frame.LastTopLevel;
                PlacePrimary(frame, source, Path.Combine(folder, Path.GetFileName(source)));
            }
            else
            {
                PlacePrimary(frame, frame.TmpDir, folder);
                if (!frame.Placed) return;
                folder = frame.PrimaryOutput;
            }
            KeepOutputNames.Add(Path.GetFullPath(folder).TrimEnd('\\'));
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
                name = Regex.Replace(name, kv.Key, kv.Value, RegexOptions.None, TimeSpan.FromSeconds(1));
            return name;
        }

        private string RenameFinalOutputItem(string path, Dictionary<string, string> renameExt, Dictionary<string, string> renameName, Dictionary<string, string> renameExp)
        {
            Check();
            if (!OutputCommit.Exists(path)) throw new FileNotFoundException("产物已不存在", path);
            if (OmitIntermediate(path)) return path;
            var name = Path.GetFileName(path);
            var dir = Path.GetDirectoryName(path) ?? "";
            var isDir = Directory.Exists(path);
            var newName = RenameOutputName(name, isDir, ArchiveDetect.IsArchiveFile(path), renameExt, renameName, renameExp);
            if (newName == name) return path;
            if (newName == "" || !ValidOutputName(newName))
            {
                Skip(path, "改名目标无效，保留原名");
                return path;
            }
            var dest = Path.Combine(dir, newName);
            if (string.Equals(Path.GetFullPath(dest), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) return path;
            return Rename(path, dest);
        }

        private string RenameFinalOutputTree(string path, Dictionary<string, string> renameExt, Dictionary<string, string> renameName, Dictionary<string, string> renameExp, bool skipSelf)
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
            if (Directory.Exists(path))
            {
                if (IsReparsePoint(path)) throw new IOException("不支持重解析点：" + path);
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
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }

        private bool IsArchiveLikeOutput(string path)
        {
            if (Directory.Exists(path)) return false;
            var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            if (ArchiveExtensions.IsArchiveExt(ext, Config.GetList("ext"))) return true;
            return ArchiveDetect.IsArchiveFile(path);
        }

        internal bool OmitIntermediate(string path)
        {
            return Intermediate.Any(stamp => OutputCommit.Same(stamp.Path, path));
        }

        internal string Rename(string path, string destination)
        {
            Check();
            if (!OutputCommit.Same(Path.GetDirectoryName(path), Path.GetDirectoryName(destination))
                || !ValidOutputName(Path.GetFileName(destination))) throw new IOException("无效的改名目标：" + destination);
            var move = OutputCommit.Move(path, destination, IsCancelled);
            if (move.Kind == MoveKind.SamePath) return path;
            if (move.Kind != MoveKind.Moved) throw new IOException("改名失败：" + destination + " / " + move.Reason);
            foreach (var paths in new[] { Result.Outputs, Result.LocalOutputs })
                for (var i = 0; i < paths.Count; i++)
                    if (OutputCommit.Same(paths[i], path)) paths[i] = move.Destination;
            foreach (var stamp in Intermediate)
                if (OutputCommit.Within(stamp.Path, path)) stamp.Path = move.Destination + stamp.Path.Substring(path.Length);
            AddStep("改名: " + path + " -> " + move.Destination);
            return move.Destination;
        }

        public void FinalizeOutputRenames()
        {
            var ext = GetRenameMap("renameExt");
            var name = GetRenameMap("renameName");
            var exp = GetRenameMap("renameExp");
            if (ext.Count == 0 && name.Count == 0 && exp.Count == 0) return;
            foreach (var source in Result.LocalOutputs.ToArray())
                RenameFinalOutputTree(source, ext, name, exp, KeepOutputNames.Contains(Path.GetFullPath(source).TrimEnd('\\')));
        }

        public void CopyOutputsToTarget()
        {
            if (!Request.CopyTo || Result.Errors.Count > 0 || Result.Skips.Count > 0) return;
            var pending = Result.LocalOutputs.Where(p => !OmitIntermediate(p)).ToList();
            if (pending.Count > 0 && pending.All(IsArchiveLikeOutput))
            {
                CopySkipped = true;
                foreach (var src in pending) Skip(src, "解压结果仍为压缩包，已跳过复制");
                return;
            }
            CopyItems(pending, Request.CopyToDir, false);
        }

        internal void CopyItems(List<string> pending, string target, bool standalone)
        {
            Check();
            if (String.IsNullOrWhiteSpace(target) || pending.Count == 0)
            {
                AddFailure(target, "复制目标或来源为空");
                CopyFailed = true;
                return;
            }
            target = Path.GetFullPath(target);
            OutputCommit.CheckPath(target);
            // Validate the whole plan before creating even the destination root.
            foreach (var src in pending)
            {
                Check();
                if (!OutputCommit.Exists(src)) AddFailure(src, "复制源不存在");
                else if (Directory.Exists(src) && OutputCommit.Within(target, src))
                    Skip(src, "复制目标文件夹位于源文件夹内部，已跳过复制");
                else if (IsReparsePoint(src)) Skip(src, "复制源包含重解析点，已跳过复制");
            }
            if (Result.Errors.Count > 0 || Result.Skips.Count > 0)
            {
                CopyFailed = Result.Errors.Count > 0;
                CopySkipped = Result.Skips.Count > 0;
                return;
            }
            Directory.CreateDirectory(target);
            var staged = new List<CopyRecord>();
            string root = null;
            try
            {
                if (Request.CopyCancelCleanup) root = OutputCommit.Temporary(target);
                foreach (var src in pending)
                {
                    Check();
                    var stamp = new FileStamp(src);
                    var destination = Path.Combine(root ?? target, Path.GetFileName(src));
                    string copied;
                    try { copied = OutputCommit.Copy(src, destination, IsCancelled, OmitIntermediate); }
                    catch (PublishedCopyException ex)
                    {
                        if (root == null) RegisterCopy(new CopyRecord { Source = src, Path = ex.Published }, standalone);
                        throw;
                    }
                    var rec = new CopyRecord { Source = src, Path = copied };
                    if (root == null) RegisterCopy(rec, standalone);
                    else staged.Add(rec);
                    if (!stamp.Matches()) throw new IOException("复制过程中源已变化：" + src);
                    Copied.Add(stamp);
                }
                Check();
                foreach (var rec in staged)
                {
                    var move = OutputCommit.Move(rec.Path, Path.Combine(target, Path.GetFileName(rec.Source)), IsCancelled);
                    if (move.Kind != MoveKind.Moved) throw new IOException("提交副本失败：" + move.Destination + " / " + move.Reason);
                    rec.Path = move.Destination;
                    RegisterCopy(rec, standalone);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                CopyFailed = true;
                AddFailure(target, "复制失败：" + ex.Message);
            }
            finally
            {
                try { OutputCommit.Clean(root); }
                catch (Exception ex)
                {
                    AddFailure(root, "复制暂存区清理失败：" + ex.Message);
                    if (OutputCommit.Exists(root)) Result.Outputs.Add(root);
                }
            }
        }

        private void RegisterCopy(CopyRecord record, bool standalone)
        {
            Result.Copies.Add(record);
            if (!standalone) Result.Outputs.Remove(record.Source);
            Result.Outputs.Add(record.Path);
            AddStep("复制: " + record.Path);
        }
    }

    public static partial class ExtractionService
    {
        private enum LayoutStep { None, Direct, Folder, Smart }

        private static LayoutStep SelectLayout(ExtractionFrameContext frame)
        {
            if (frame.IsFinalize) return LayoutStep.None;
            if (frame.Layout == "direct") return LayoutStep.Direct;
            if (frame.IsNested || (frame.Layout == "smart" && String.IsNullOrEmpty(frame.FolderName))) return LayoutStep.Smart;
            return LayoutStep.Folder;
        }

        internal static Pipeline<ExtractionTaskContext, ExtractionFrameContext> BuildPipeline()
        {
            var p = new Pipeline<ExtractionTaskContext, ExtractionFrameContext>("extract");
            p.Add("nested-mark", 1, (c, f) => c.AddStep("嵌套: " + f.Archive), NestedMarkUp, (c, f) => f.IsNested);
            p.Add("frame-setup", 10, FrameSetupDown, null, (c, f) => !f.IsFinalize);
            p.Add("archive-scan", 19, ArchiveScanDown, null, (c, f) => !f.IsFinalize);
            p.Add("embedded-extract", 22, ExtractDown, null, (c, f) => !f.IsFinalize);
            p.Add("output-rules", 28, OutputRulesDown, null, (c, f) => !f.IsFinalize);
            p.Add("layout-direct", 30, (c, f) => c.PlaceDirect(f), null, (c, f) => SelectLayout(f) == LayoutStep.Direct);
            p.Add("layout-folder", 30, (c, f) => c.PlaceFolder(f), null, (c, f) => SelectLayout(f) == LayoutStep.Folder);
            p.Add("layout-smart", 30, (c, f) => c.PlaceSmart(f), null, (c, f) => SelectLayout(f) == LayoutStep.Smart);
            p.Add("nested-expand", 32, NestedExpandDown, null, (c, f) => !f.IsFinalize && c.Nesting != NestingMode.Off);
            // Business actions run explicitly after all children, never in the unwind path.
            p.Add("output-final-rename", 44, (c, f) => c.FinalizeOutputRenames(), null, (c, f) => f.IsFinalize);
            p.Add("mojibake-auto", 104, MojibakeAutoDown, null, (c, f) => f.IsFinalize && c.Request.MojibakeFix);
            p.Add("copy-outputs", 110, (c, f) => c.CopyOutputsToTarget(), null, (c, f) => f.IsFinalize && c.Request.CopyTo);
            return p;
        }

        private static void MojibakeAutoDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            ctx.Check();
            var renamed = 0;
            foreach (var item in MojibakeService.BuildMojibakePlan(ctx.Result.LocalOutputs))
                if (!ctx.OmitIntermediate(item.Old) && ctx.Rename(item.Old, item.New) != item.Old) renamed++;
            if (renamed > 0) ctx.AddStep("自动还原乱码文件名: " + renamed + " 项");
        }

        private static void FrameSetupDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            ctx.Check();
            if (!frame.Group.Members.All(m => m.Matches())) { ctx.FailFrame(frame, "解压前分卷成员发生变化"); return; }
            // The task root is already reserved. Keep per-frame paths short for MAX_PATH.
            frame.TmpRoot = OutputCommit.Reserve(Path.Combine(ctx.Result.TempRoot, Path.GetRandomFileName()), false);
            frame.TmpDir = OutputCommit.Reserve(Path.Combine(frame.TmpRoot, "x"), false);
        }

        private static void ArchiveScanDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            ctx.Check();
            var ext = Path.GetExtension(frame.Archive).TrimStart('.');
            var alias = frame.IsNested ? "" : (ctx.Request.AsExt ?? "").TrimStart('.');
            if (alias != "" && (!Regex.IsMatch(alias, @"^[a-zA-Z0-9_+-]{1,24}(\.[a-zA-Z0-9_+-]{1,24})?$") || frame.IsVolume))
            {
                ctx.FailFrame(frame, "分卷或无效后缀不能使用 --as-ext");
                return;
            }
            var cp = ctx.Request.CodePage ?? "";
            if (cp != "")
            {
                int number;
                if (!Regex.IsMatch(cp, @"^[1-9][0-9]{0,4}$") || !Int32.TryParse(cp, out number) || number > 65535)
                    throw new ArgumentException("无效的代码页：" + cp);
                frame.EngineOptions += " -mcp=" + cp;
            }
            long offset = 0;
            if (!ctx.AutoDetect)
            {
                if (!frame.IsVolume && alias == "" && !ArchiveExtensions.IsArchiveExt(ext, ctx.Config.GetList("ext")))
                {
                    ctx.FailFrame(frame, "已关闭自动识别，无法识别扩展名：" + ext);
                    return;
                }
            }
            else if (!frame.IsVolume)
            {
                frame.DetectedFormat = ArchiveDetect.MagicFormat(frame.Archive);
                if (EmbeddedArchive.NativeMagic(frame.Archive) == "" &&
                    (frame.DetectedFormat == "" || frame.DetectedFormat == "ZIP"))
                {
                    var probe = EmbeddedArchive.Probe(frame.Archive, ctx.IsCancelled);
                    if (probe.Cancelled) throw new OperationCanceledException();
                    if (probe.Found && probe.Offset > 0 && probe.EndKnown)
                    {
                        var sliced = Path.Combine(frame.TmpRoot, "embedded." + probe.Ext.TrimStart('.'));
                        if (!EmbeddedArchive.Slice(frame.Archive, probe.Offset, probe.End, sliced, ctx.IsCancelled))
                        {
                            ctx.Check();
                            ctx.FailFrame(frame, "内嵌包切片失败");
                            return;
                        }
                        frame.Input = sliced;
                        frame.DetectedFormat = probe.Format;
                        offset = probe.Offset;
                    }
                }
            }
            if (offset == 0 && alias != "")
                frame.Input = OutputCommit.Copy(frame.Archive, Path.Combine(frame.TmpRoot, "alias." + alias), ctx.IsCancelled, null);
            var inputExt = Path.GetExtension(frame.Input).ToLowerInvariant();
            if (inputExt != ".rar" && inputExt != ".exe" && frame.DetectedFormat.StartsWith("RAR", StringComparison.Ordinal))
                frame.EngineOptions += frame.DetectedFormat == "RAR5" ? " -tRar5" : " -tRar";
            ctx.AddStep("压缩包: ." + ext + " 偏移 " + offset + "（从 0 起算）");
        }

        private static SevenZipRunResult Invoke(ExtractionTaskContext ctx, string exe, string args)
        {
            ctx.Check();
            var run = ctx.Run(exe, args, ctx.IsCancelled);
            // 7-Zip also returns 255 on EOF at the password prompt when reading
            // encrypted headers. Only the read-only probe may report this as input required.
            ctx.Check();
            if (run.Started && !run.Cancelled && run.ExitCode == 255 && args.StartsWith("l ", StringComparison.Ordinal)
                && Regex.IsMatch(run.Output + "\n" + run.Diagnostics, @"(?im)^\s*Enter password\b")) return run;
            if (SevenZipRunner.Classify(run) == AttemptKind.Cancelled)
            {
                ctx.Cancelled = true;
                throw new OperationCanceledException();
            }
            ctx.Check();
            return run;
        }

        private static void UnlockVaultForFrame(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            var config = ctx.Request.Config;
            if (config == null) return;
            try
            {
                var vault = PasswordVault.Parse(config.ToText());
                if (vault == null) return;
                VaultCredential credential = null;
                try
                {
                    credential = ctx.Request.VaultUnlock(new VaultUnlockRequest
                    {
                        Config = config, Vault = vault, Archive = frame.DisplayPath
                    });
                }
                catch { credential = null; }
                if (credential == null || !PasswordVault.Matches(vault, credential))
                {
                    ctx.AddStep("已取消解锁密码库");
                    return;
                }
                var session = PasswordSession.Create(config, ctx.Request.Password, credential);
                ctx.Request.Credential = credential;
                ctx.Passwords = session;
                if (vault.Mode == "restart")
                {
                    try { PasswordVaultRemember.Remember(config, vault, credential); }
                    catch { }
                }
                ctx.AddStep("密码库已解锁");
            }
            catch (Exception ex) { ctx.AddStep("密码库解锁失败: " + ex.Message); }
        }

        internal static long ListedBytes(string listing)
        {
            long bytes = 0;
            foreach (Match match in Regex.Matches(listing ?? "", @"(?m)^Size = ([0-9]+)\r?$"))
                bytes = checked(bytes + Int64.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
            return bytes;
        }

        private static bool SpaceAvailable(ExtractionTaskContext ctx, ExtractionFrameContext frame, SevenZipRunResult list)
        {
            var bytes = ListedBytes(list.Output);
            if (list.ExitCode != 0 || bytes == 0)
            {
                ctx.AddStep("无法估算解压后大小，未执行空间检查");
                return true;
            }
            foreach (var path in new[] { frame.TmpDir, frame.OutputDir })
            {
                var root = Path.GetPathRoot(path);
                if (root.StartsWith(@"\\", StringComparison.Ordinal)) { ctx.AddStep("UNC 无法检查可用空间：" + path); continue; }
                if (new DriveInfo(root).AvailableFreeSpace < bytes * 1.02)
                {
                    ctx.FailFrame(frame, "磁盘空间不足：" + path + "，预计解压 " + bytes + " 字节");
                    return false;
                }
            }
            ctx.AddStep("空间预检通过：" + bytes + " 字节");
            return true;
        }

        private static void ExtractDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            ctx.Check();
            var exe = ctx.Request.SevenZipExe;
            if (String.IsNullOrEmpty(exe)) exe = Path.Combine(ctx.Config.ResolvePath("zipDir"), "7z.exe");
            if (!File.Exists(exe)) { ctx.FailFrame(frame, "无法启动 7-Zip：找不到 " + exe); return; }
            var input = " " + PathUtil.QuoteArg(frame.Input);
            var options = frame.EngineOptions;
            ctx.AddStep("7-Zip 探测: " + frame.DisplayPath);
            var listing = Invoke(ctx, exe, "l -slt" + options + input);
            if (!listing.Started) { ctx.FailFrame(frame, "无法启动 7-Zip：" + listing.Error); return; }
            var content = EmbeddedArchive.SplitVolumeInfo(frame.Input);
            var encrypted = ZipProbe.ParseZipEncryption(frame.Input) != null || (content != null && content.HeaderEncrypted) ||
                Regex.IsMatch(listing.Output + "\n" + listing.Diagnostics, "(?i)Encrypted = \\+|wrong password|enter password|cannot open encrypted|encrypted archive");
            var password = "";
            if (encrypted)
            {
                if (ctx.Passwords.Issue == "密码库已锁定，无可用密码" && ctx.Request.VaultUnlock != null)
                    UnlockVaultForFrame(ctx, frame);
                ctx.AddStep("密码候选: " + ctx.Passwords.CandidateCount + " 个");
                var candidates = ctx.Passwords.Candidates;
                for (var ci = 0; ci < candidates.Count; ci++)
                {
                    ctx.NotifyPasswordTry(frame, ci + 1, candidates.Count);
                    var candidate = candidates[ci];
                    var pass = " " + PathUtil.QuoteArg("-p" + candidate);
                    var test = Invoke(ctx, exe, "t -y" + options + pass + input);
                    if (SevenZipRunner.Classify(test) != AttemptKind.Succeeded) continue;
                    password = candidate;
                    options += pass;
                    ctx.Passwords.RecordSuccess(candidate);
                    break;
                }
                if (password != "")
                    ctx.AddStep("密码匹配: 7-Zip");
                else if (ctx.Request.PasswordPrompt != null)
                {
                    var attempts = 0;
                    var lastError = "";
                    while (!ctx.IsCancelled())
                    {
                        ctx.NotifyPasswordPrompt(frame);
                        string typedPassword = null;
                        try
                        {
                            typedPassword = ctx.Request.PasswordPrompt(new PasswordPromptRequest
                            {
                                Archive = frame.DisplayPath,
                                Attempt = attempts,
                                LastError = lastError,
                                CandidateCount = ctx.Passwords.CandidateCount,
                                VaultLocked = ctx.Passwords.Issue == "密码库已锁定，无可用密码"
                            });
                        }
                        catch { typedPassword = null; }
                        if (string.IsNullOrEmpty(typedPassword)) break;
                        var pass = " " + PathUtil.QuoteArg("-p" + typedPassword);
                        var test = Invoke(ctx, exe, "t -y" + options + pass + input);
                        attempts++;
                        if (SevenZipRunner.Classify(test) == AttemptKind.Succeeded)
                        {
                            password = typedPassword;
                            options += pass;
                            ctx.Passwords.RecordSuccess(typedPassword);
                            ctx.AddStep("密码匹配: 手动输入");
                            break;
                        }
                        lastError = "密码不正确，请重试";
                    }
                    if (password == "")
                    {
                        ctx.FailFrame(frame, attempts > 0
                            ? "密码错误或压缩包已加密（已取消输入密码）" : "已取消输入密码");
                        return;
                    }
                }
                else
                {
                    var reason = ctx.Passwords.Issue == "密码库已锁定，无可用密码"
                        ? (candidates.Count == 0 ? "密码库已锁定，无可用密码"
                            : "密码错误或压缩包已加密（密码库已锁定，无可用密码）")
                        : "密码错误或压缩包已加密";
                    ctx.FailFrame(frame, reason);
                    return;
                }
            }
            if (!frame.IsNested && (ctx.Request.Precheck ?? ctx.Config.GetBool("extractPrecheck", true))
                && frame.Group.Members.Sum(m => m.Size) >= 20L * 1024 * 1024)
            {
                if (encrypted) listing = Invoke(ctx, exe, "l -slt" + options + input);
                if (!SpaceAvailable(ctx, frame, listing)) return;
            }
            var args = "x" + input + " -aou -o" + PathUtil.QuoteArg(frame.TmpDir) + options;
            foreach (var pattern in ctx.Rules) args += " " + PathUtil.QuoteArg("-xr!" + pattern);
            ctx.Check();
            ctx.NotifyExtractStart(frame);
            var result = Invoke(ctx, exe, args);
            frame.ExitCode = result.ExitCode;
            if (!frame.IsNested) ctx.Result.EngineExitCode = result.ExitCode;
            var kind = SevenZipRunner.Classify(result);
            if (kind == AttemptKind.RetryableFailure)
            {
                if (!String.IsNullOrEmpty(ctx.Request.CodePage))
                    ctx.AddStep("回退引擎不支持指定代码页，未尝试回退");
                else
                {
                    string output, error;
                    kind = FallbackExtraction.TryEngines(ctx.Config, frame.Input, frame.TmpRoot, password, ctx.Request.FallbackMode,
                        ctx.Run, ctx.IsCancelled, out output, out error);
                    if (kind == AttemptKind.Cancelled) throw new OperationCanceledException();
                    if (kind == AttemptKind.Succeeded)
                    {
                        frame.TmpDir = output;
                        ctx.AddStep("回退引擎解压: " + frame.DisplayPath);
                    }
                    else if (error != "") ctx.AddStep("回退引擎失败: " + error);
                }
            }
            if (kind != AttemptKind.Succeeded)
            {
                ctx.FailFrame(frame, result.Error != "" ? "无法启动 7-Zip：" + result.Error :
                    "解压失败（7-Zip 返回值 " + result.ExitCode + "）");
                return;
            }
            frame.ExtractSucceeded = true;
            frame.ExtractedPassword = password;
            ctx.AddStep("[0] 解压 <--> " + frame.DisplayPath);
        }

        private static void OutputRulesDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            ctx.Check();
            ctx.PrepareOutputPlan(frame);
            if (frame.TopLevelCount == 0) { ctx.FailFrame(frame, "解压完成但没有得到任何文件"); return; }
            ctx.AddStep("输出: " + frame.FileCount + " 个文件 / " + frame.TotalBytes + " 字节");
        }

        private static void NestedMarkUp(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            ctx.AddStep("解压嵌套 <--> " + frame.Archive);
            if (!ctx.Request.DeleteIntermediate || !frame.Placed || frame.Stop || ctx.Result.Errors.Count != 0) return;
            if (!frame.Group.SafeToRecycle) { ctx.Skip(frame.Archive, "无法确认分卷完整性，保留中间包"); return; }
            ctx.Intermediate.AddRange(frame.Group.Members);
        }

        private static void NestedExpandDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            ctx.Check();
            var candidates = new List<string>();
            var top = (ctx.Nesting & NestingMode.Top) != 0;
            var single = (ctx.Nesting & NestingMode.Single) != 0;
            foreach (var path in frame.OutputsPlanItems)
            {
                if (Directory.Exists(path))
                {
                    if (top && frame.OutputsPlanItems.Count == 1) candidates.AddRange(Directory.GetFiles(path));
                }
                else if (frame.OutputsPlanItems.Count == 1 ? single : top) candidates.Add(path);
            }
            var owned = new HashSet<string>(candidates.Select(p => Path.GetFullPath(p)), StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var extensions = ctx.Config.GetList("ext");
            foreach (var candidate in candidates)
            {
                ctx.Check();
                if (seen.Contains(Path.GetFullPath(candidate))) continue;
                var known = ArchiveExtensions.IsArchiveExt(Path.GetExtension(candidate).TrimStart('.'), extensions);
                var group = new SourceGroup(candidate);
                if (!known && !group.IsVolume && !(ctx.AutoDetect && ArchiveDetect.IsArchiveFile(candidate))) continue;
                if (!seen.Add(group.First)) continue;
                foreach (var member in group.Members) seen.Add(member.Path);
                if (group.Failure != null) { ctx.AddFailure(candidate, group.Failure); continue; }
                if (group.Members.Any(m => !owned.Contains(m.Path)))
                {
                    ctx.AddFailure(candidate, "嵌套分卷含非本次产物，保留整组");
                    continue;
                }
                if (frame.NestingDepth >= 8) { ctx.AddFailure(candidate, "嵌套层数超过上限（8 层）"); continue; }
                frame.Children.Add(CreateFrame(ctx, group, frame.NestingDepth + 1));
            }
        }
    }
}
