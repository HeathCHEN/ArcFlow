using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Text.RegularExpressions;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Cache;
using ArcFlow.Core.Config;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Flow;
using ArcFlow.Core.Mojibake;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Pipeline;
using ArcFlow.Core.Preview;
using ArcFlow.Core.Util;
using ArcFlow.Core.Watch;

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
        public int SuccessPercent = 90;
        public string MojibakeExe = "";
        public bool ResultNotify = true;
        public bool OpenFolderAfter;
        // 交互确认（null = 静默/无头，按旧版直接自动还原）；测试可注入。
        public Func<MojibakeConfirmRequest, bool> MojibakeConfirm;
        // 外部乱码处理工具运行器（null = 真实启动并等待后自动关闭）；测试可注入。
        public Func<MojibakeToolRequest, MojibakeToolResult> MojibakeTool;
        // SHChangeNotify 通知接收器（null = WatchStateStore.ShellNotifyChange）；测试可注入。
        public Action<int, string, string> ShellNotify;
        public bool NonBlocking;
        public Func<bool> CanRecycle;
        public Action<PipelineProgress> Progress;
        public bool ReportTransfers;
        public Func<string, int, bool> ConfirmExisting;
        // Download-watch integration: only watch auto-extraction sets these, so right-click/CLI
        // behavior (no .解压中 rename, no watch volume notes, no staged notification) stays intact.
        public bool WatchMode;
        public bool WatchInProgressMark;
        public Action<ExtractionResult> BeforeCopy;
        // Interactive hooks. Null in headless/silent mode; callers only wire them when UI is allowed.
        public Func<PasswordPromptRequest, string> PasswordPrompt;
        public Func<VaultUnlockRequest, VaultCredential> VaultUnlock;
        public Func<string, bool> ConfirmArchiveCopy;
        // P1-4 密码库运行期维护（autoAddPass/次数/排序/裁剪）统一接入点：
        // 任何引擎确认可用密码后都会回调 (password, source)，这里不落盘/不写明文日志。
        public Action<string, string> PasswordSuccess;
        // 密码运行期维护写回配置文件（lastPass/密码库区）后的回调；
        // 下载监视用它刷新自身配置快照基线，避免把内部回写误判为外部配置变更而取消正在解压的任务。
        public Action InternalConfigSaved;
        // 多选/worker 等场景可强制串行试密码（旧版 PasswordProbeLimit 的 worker/queued 规则）。
        public bool SerialPasswordProbe;
        internal ProbeCacheStore ProbeCacheStore;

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

    public sealed class CompletedVolumeNote
    {
        public SplitInspectResult Report;
        public string Path = "";
        public bool Nested;
        public string Output = "";
    }

    internal sealed class WatchLayerMark
    {
        public string Original = "";
        public string Marked = "";
        public ExtractionFrameContext Frame;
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
        // Watch integration: paths left in watched folders that belong to this task but
        // are not user-facing products (for example a restored .解压中 collision sibling).
        // They must be remembered as output roots so the next scan never treats them as
        // a new download, even when the task failed or only partially committed.
        public List<string> WatchOwnedPaths = new List<string>();
        public List<ExtractionIssue> Errors = new List<ExtractionIssue>();
        public List<CopyRecord> Copies = new List<CopyRecord>();
        public List<string> Steps = new List<string>();
        public List<string> Sources = new List<string>();
        public string TempRoot = "";
        public int ExitCode = -1;
        public string ExtractedPassword = "";
        internal VaultCredential TaskCredential;
        public bool EmptyExtraction;
        public bool MojibakeSkippedCopy;
        public bool CopySkipped;
        public bool SuccessPercentApplied;
        public int ToleratedExitCode;
        public string TaskId = "";
        public DateTime StartTime;
        public long StartQpc;
        public long EndQpc;
        public long DurationMs;
        public List<string> LogOptions = new List<string>();
        public List<SplitInspectResult> PendingVolumes = new List<SplitInspectResult>();
        public List<CompletedVolumeNote> CompletedVolumes = new List<CompletedVolumeNote>();
    }

    public sealed class ExtractionFrameContext : PipelineFrame
    {
        internal override int ProgressDepth { get { return NestingDepth; } }
        internal override bool ProgressFinal { get { return IsFinalize; } }
        internal override bool ProgressEmpty { get { return EmptySuccess; } }

        public string Archive = "";
        internal string WatchOriginalPath = "";
        internal string WatchRestoredPath = "";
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
        internal Action<string, int> Written;
        internal bool ExistingConfirmed;
        public bool EmptySuccess;
        public int RawFileCount;
        // True when this frame's archive is a polyglot carrier whose embedded archive was
        // sliced from a non-zero offset (for example an MP4+ZIP download). Such a carrier
        // placed as the outer task product must stay in the result instead of being
        // recycled as a nested intermediate.
        internal bool EmbeddedCarrier;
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
        internal PasswordMaintenance Maintenance;
        public readonly HashSet<string> KeepOutputNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> PendingDeleteSources = new List<string>();
        internal EngineRun Run = SevenZipRunner.RunEngine;
        internal Action<string> Recycle = ExtractionService.Recycle;
        internal bool AllowRecycle = true;
        internal readonly List<FileStamp> Intermediate = new List<FileStamp>();
        internal readonly List<string> WatchNestedPaths = new List<string>();
        internal readonly HashSet<string> WatchSourceOrigins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
        internal readonly DebugLog DebugLog;
        internal string MojibakeState = "";
        internal bool MojibakeSkippedCopy;
        internal bool EmptyExtractionSeen;
        internal readonly Stopwatch Clock = Stopwatch.StartNew();
        internal WatchLayerMark ActiveWatchMark;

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
            DebugLog = new DebugLog(Config);
        }

        internal void NotifyShell(int eventId, string item1, string item2 = null)
        {
            if (string.IsNullOrEmpty(item1)) return;
            try
            {
                if (Request.ShellNotify != null) Request.ShellNotify(eventId, item1, item2 ?? "");
                else WatchStateStore.ShellNotifyChange(eventId, item1, item2);
            }
            catch { }
        }

        internal void RefreshDirectory(string dir)
        {
            try
            {
                if (Request.ShellNotify != null) ExplorerRefresh.RefreshDirectory(dir, Request.ShellNotify);
                else ExplorerRefresh.RefreshDirectory(dir);
            }
            catch { }
        }

        internal bool IsCancelled()
        {
            if (!Cancelled)
                Cancelled = Request.Cancellation.IsCancellationRequested || (Request.Cancel != null && Request.Cancel());
            return Cancelled;
        }

        internal void Check() { OutputCommit.Check(IsCancelled); }

        internal void NotifyStage(ExtractionFrameContext frame, string stage)
        {
            var publish = Request.Progress;
            if (publish == null) return;
            try { publish(PipelineProgress.Mark(stage, frame)); }
            catch { /* 进度观察者不能中断真实解压。 */ }
        }

        internal void NotifyTransfer(PipelineProgress progress)
        {
            try { Request.Progress(progress); }
            catch { /* A UI observer must never block pipe drainage or file publication. */ }
        }

        internal Action<string, int> TrackWrites(ExtractionFrameContext frame, long total)
        {
            if (!Request.ReportTransfers || Request.Progress == null) return null;
            var clock = Stopwatch.StartNew();
            long bytes = 0, last = -150;
            return (file, count) =>
            {
                bytes += count;
                var elapsed = clock.ElapsedMilliseconds;
                if (elapsed - last < 150 && bytes != total) return;
                last = elapsed;
                var percent = total > 0 ? (int)Math.Min(100, bytes * 100.0 / total) : -1;
                NotifyTransfer(PipelineProgress.Transfer(frame, percent, bytes, total, Path.GetFileName(file), elapsed));
            };
        }

        internal void ConfirmExisting(ExtractionFrameContext frame, int count)
        {
            if (count == 0 || frame.ExistingConfirmed || frame.IsNested || Request.WatchMode || Request.ConfirmExisting == null) return;
            if (!Request.ConfirmExisting(frame.DisplayPath, count)) throw new OperationCanceledException();
            frame.ExistingConfirmed = true;
            AddStep("已确认继续解压，同名产物自动编号：" + count);
        }

        internal void NotifyPasswordTry(ExtractionFrameContext frame, int index, int total)
        {
            var publish = Request.Progress;
            if (publish == null) return;
            try { publish(PipelineProgress.Mark("password-try", frame, index + "/" + total)); }
            catch { }
        }

        internal void NotifyFallbackProgress(ExtractionFrameContext frame, FallbackProgress progress)
        {
            if (progress == null) return;
            if (progress.Stage == "password" && progress.Total > 0)
                NotifyPasswordTry(frame, progress.Index, progress.Total);
            var publish = Request.Progress;
            if (publish == null) return;
            try
            {
                switch (progress.Stage)
                {
                    case "list":
                    case "list-done":
                    case "verify":
                    case "extract":
                    case "extract-done":
                        publish(PipelineProgress.Mark("fallback-" + progress.Stage, frame, progress.Engine ?? ""));
                        break;
                }
            }
            catch { }
        }

        internal string AcceptPassword(string password, string source)
        {
            if (string.IsNullOrEmpty(password)) return password;
            try
            {
                if (Passwords != null) Passwords.RecordSuccess(password);
                if (Request.PasswordSuccess != null) Request.PasswordSuccess(password, source ?? "");
            }
            catch (Exception ex)
            {
                AddStep("密码回写回调失败：" + ex.Message);
            }
            try
            {
                if (Maintenance != null)
                {
                    Maintenance.RecordSuccess(password, source ?? "");
                    if (!string.IsNullOrEmpty(Maintenance.LastWarning)) AddStep(Maintenance.LastWarning);
                }
            }
            catch { }
            return password;
        }

        internal Dictionary<string, string> FallbackRenameExtMap()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!Request.RulesOn) return map;
            foreach (var item in Config.GetList("renameExt"))
            {
                var key = Regex.Replace(item ?? "", "<--->.*", "");
                var value = Regex.Replace(item ?? "", ".+<--->", "");
                if (string.IsNullOrEmpty(key)) continue;
                map[key.ToLowerInvariant()] = (value ?? "").ToLowerInvariant();
            }
            if (Request.RenameExt != null)
                foreach (var kv in Request.RenameExt)
                    if (!string.IsNullOrEmpty(kv.Key))
                        map[kv.Key.ToLowerInvariant()] = (kv.Value ?? "").ToLowerInvariant();
            return map;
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
            Result.WatchOwnedPaths = Result.WatchOwnedPaths
                .Where(p => !string.IsNullOrEmpty(p) && OutputCommit.Exists(p))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            Result.Copies.RemoveAll(r => !OutputCommit.Exists(r.Path));
            foreach (var local in Result.LocalOutputs)
                if (!Result.Copies.Any(c => OutputCommit.Same(c.Source, local)) && !Result.Outputs.Contains(local)) Result.Outputs.Add(local);
            Result.Cancelled = Cancelled;
            Result.Success = Committed && !Cancelled && Result.Errors.Count == 0 && Result.Skips.Count == 0;
            Result.Status = Cancelled ? "cancelled"
                : Result.Success ? (Result.MojibakeSkippedCopy ? "partial" : "ok") :
                Result.Outputs.Count > 0 ? "partial" : Result.Errors.Count > 0 ? "failed" : "skipped";
            Result.ExitCode = Result.Success && Result.Status == "ok" ? 0 : 1;
            if (Result.EndQpc == 0) Result.EndQpc = System.Diagnostics.Stopwatch.GetTimestamp();
            Result.DurationMs = (long)((Result.EndQpc - Result.StartQpc) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
        }

        public void AddStep(string step)
        {
            if (string.IsNullOrEmpty(step)) return;
            var value = step.Length > 2000 ? step.Substring(0, 2000) : step;
            if (Result.Steps.Count > 0 && Result.Steps[Result.Steps.Count - 1] == value) return;
            Result.Steps.Add(value);
            try { DebugLog.Log(value, 5, 0, Clock.ElapsedMilliseconds); } catch { }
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
            foreach (var pattern in OutputRules.ParseExcludeWildcards(Config, Request.RulesOn, Request.Excludes))
                rules.Add(pattern);
            foreach (var pattern in rules) Rules.Add(pattern);
        }

        private void Filter(string dir, List<Regex> filters, ExtractionFrameContext frame)
        {
            var items = Directory.GetFileSystemEntries(dir);
            Array.Sort(items, StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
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

        private static int CountFilesSafe(string dir)
        {
            var count = 0;
            string[] items;
            try { items = Directory.GetFileSystemEntries(dir); }
            catch { return 0; }
            foreach (var item in items)
            {
                var attributes = File.GetAttributes(item);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                if ((attributes & FileAttributes.Directory) != 0) count += CountFilesSafe(item);
                else if (File.Exists(item)) count++;
            }
            return count;
        }

        private void DeleteMatchedPath(ExtractionFrameContext frame, string item)
        {
            Check();
            if (AllowRecycle)
            {
                try
                {
                    Recycle(item);
                }
                catch (Exception ex)
                {
                    AddFailure(item, "删除匹配 deleteExp 的文件失败：" + ex.Message);
                    return;
                }
                // 测试/兼容回收回调可能只记录不真正删除；这里清理暂存目录中的残留，
                // 真实回收站删除成功时该路径已不存在。
                if (OutputCommit.Exists(item))
                {
                    try
                    {
                        if (Directory.Exists(item)) Directory.Delete(item, true);
                        else File.Delete(item);
                    }
                    catch (Exception ex) { AddFailure(item, "删除匹配 deleteExp 的文件失败：" + ex.Message); }
                }
            }
            else
            {
                try
                {
                    if (Directory.Exists(item)) Directory.Delete(item, true);
                    else File.Delete(item);
                }
                catch (Exception ex) { AddFailure(item, "删除匹配 deleteExp 的文件失败：" + ex.Message); }
            }
            try { DebugLog.Log("删除: " + item + "（匹配 deleteExp）", 1, 0, Clock.ElapsedMilliseconds); } catch { }
        }

        private void ApplyDeleteExp(ExtractionFrameContext frame, List<Regex> expressions)
        {
            if (expressions == null || expressions.Count == 0) return;
            ApplyDeleteExpDir(frame, frame.TmpDir, expressions);
        }

        private void ApplyDeleteExpDir(ExtractionFrameContext frame, string dir, List<Regex> expressions)
        {
            if (!Directory.Exists(dir)) return;
            var items = Directory.GetFileSystemEntries(dir);
            Array.Sort(items, StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                Check();
                var name = Path.GetFileName(item);
                if (expressions.Any(rule => rule.IsMatch(name)))
                {
                    AddStep("删除: " + item + "（匹配 deleteExp）");
                    DeleteMatchedPath(frame, item);
                    continue;
                }
                var attributes = File.GetAttributes(item);
                if ((attributes & FileAttributes.Directory) != 0 && (attributes & FileAttributes.ReparsePoint) == 0)
                    ApplyDeleteExpDir(frame, item, expressions);
            }
        }

        public void PrepareOutputPlan(ExtractionFrameContext frame)
        {
            OutputCommit.CheckTree(frame.TmpDir, IsCancelled);
            var filters = Rules.Select(p => new Regex("^" + Regex.Escape(p).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))).ToList();
            frame.RawFileCount = CountFilesSafe(frame.TmpDir);
            if (Request.RulesOn)
            {
                // 旧版 OutputRules 阶段把 deleteExp 匹配项移入回收站；排除规则则通过 7z -x 参数
                // 在解压阶段跳过（回退引擎产物再由 Filter 兜底清理，且不落最终产物）。
                ApplyDeleteExp(frame, OutputRules.ParseDeleteRegexes(Config, true));
            }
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
            if (Request.WatchMode && Request.WatchInProgressMark && WatchSourceOrigins.Count > 0)
            {
                var full = Path.GetFullPath(basePath).TrimEnd('\\');
                if (WatchSourceOrigins.Contains(full))
                {
                    for (var i = 1; i <= OutputCommit.Limit; i++)
                    {
                        var candidate = OutputCommit.Name(basePath, true, i);
                        if (!OutputCommit.Exists(candidate) && !WatchSourceOrigins.Contains(Path.GetFullPath(candidate).TrimEnd('\\')))
                            return OutputCommit.Reserve(candidate, false);
                    }
                }
            }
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
            return OutputRules.ArchiveOutputFolderName(archivePath, layout, customName);
        }

        internal string Publish(ExtractionFrameContext frame, string source, string destination)
        {
            if (Request.WatchMode && Request.WatchInProgressMark && WatchSourceOrigins.Count > 0)
                destination = AvoidWatchSourceCollision(destination, Directory.Exists(source));
            MoveOutcome result;
            try { result = OutputCommit.Move(source, destination, IsCancelled, frame.Written); }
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

        private string AvoidWatchSourceCollision(string destination, bool directory)
        {
            var full = Path.GetFullPath(destination).TrimEnd('\\');
            if (!WatchSourceOrigins.Contains(full)) return destination;
            for (var i = 1; i <= OutputCommit.Limit; i++)
            {
                var candidate = OutputCommit.Name(destination, directory, i);
                if (!OutputCommit.Exists(candidate)
                    && !WatchSourceOrigins.Contains(Path.GetFullPath(candidate).TrimEnd('\\')))
                    return candidate;
            }
            return destination;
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
            return OutputRules.ValidOutputName(name);
        }

        private List<OutputRenameRule> GetRenameMap(string section)
        {
            return OutputRules.ParseRenameRules(Config, section, Request.RulesOn,
                section == "renameExt" ? Request.RenameExt : null);
        }

        private string RenameOutputName(string name, bool isDir, bool isArchive, List<OutputRenameRule> renameExt, List<OutputRenameRule> renameName, List<OutputRenameRule> renameExp)
        {
            return OutputRules.RenameOutputName(name, isDir, () => isArchive, renameExt, renameName, renameExp,
                Config.GetList("ext"));
        }

        private string RenameFinalOutputItem(string path, List<OutputRenameRule> renameExt, List<OutputRenameRule> renameName, List<OutputRenameRule> renameExp)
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

        private string RenameFinalOutputTree(string path, List<OutputRenameRule> renameExt, List<OutputRenameRule> renameName, List<OutputRenameRule> renameExp, bool skipSelf)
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
            try { DebugLog.Log("改名: " + path + " -> " + move.Destination, 2, 0, Clock.ElapsedMilliseconds); } catch { }
            if (Request.ShellNotify != null) ExplorerRefresh.NotifyRenamed(path, move.Destination, Request.ShellNotify);
            else ExplorerRefresh.NotifyRenamed(path, move.Destination);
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

        public void CopyOutputsToTarget(ExtractionFrameContext frame = null)
        {
            if (!Request.CopyTo || Result.Errors.Count > 0 || Result.Skips.Count > 0) return;
            if (Request.BeforeCopy != null)
            {
                try { Request.BeforeCopy(Result); }
                catch { }
            }
            if (MojibakeSkippedCopy || MojibakeState == "tool" || MojibakeState == "handled")
            {
                CopySkipped = true;
                Result.CopySkipped = true;
                Result.MojibakeSkippedCopy = true;
                return;
            }
            var pending = Result.LocalOutputs.Where(p => !OmitIntermediate(p)).ToList();
            if (pending.Count == 0) return;
            if (pending.All(IsArchiveLikeOutput) && (Request.ConfirmArchiveCopy == null || !Request.ConfirmArchiveCopy(Request.CopyToDir)))
            {
                CopySkipped = true;
                Result.CopySkipped = true;
                foreach (var src in pending) Skip(src, "解压结果仍为压缩包，已跳过复制");
                return;
            }
            CopyItems(pending, Request.CopyToDir, false, frame);
        }

        internal void CopyItems(List<string> pending, string target, bool standalone, ExtractionFrameContext frame = null)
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
                else if (Directory.Exists(PathUtil.IoPath(src)) && OutputCommit.Within(target, src))
                    Skip(src, "复制目标文件夹位于源文件夹内部，已跳过复制");
                else if (IsReparsePoint(PathUtil.IoPath(src))) Skip(src, "复制源包含重解析点，已跳过复制");
            }
            if (Result.Errors.Count > 0 || Result.Skips.Count > 0)
            {
                CopyFailed = Result.Errors.Count > 0;
                CopySkipped = Result.Skips.Count > 0;
                return;
            }
            Directory.CreateDirectory(PathUtil.IoPath(target));
            var staged = new List<CopyRecord>();
            var stamps = new List<FileStamp>();
            if (Request.ReportTransfers)
                foreach (var source in pending) { Check(); stamps.Add(new FileStamp(source)); }
            var written = TrackWrites(frame, stamps.Sum(s => s.CopyBytes(OmitIntermediate)));
            string root = null;
            try
            {
                if (Request.CopyCancelCleanup) root = OutputCommit.Temporary(target);
                for (var index = 0; index < pending.Count; index++)
                {
                    Check();
                    var src = pending[index];
                    var stamp = stamps.Count == 0 ? new FileStamp(src) : stamps[index];
                    var destination = Path.Combine(root ?? target, Path.GetFileName(src));
                    string copied;
                    try { copied = OutputCommit.Copy(src, destination, IsCancelled, OmitIntermediate, written); }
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
            if (!CopyFailed && !Cancelled)
                RefreshDirectory(target);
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
            p.Add("watch-layer", 11, WatchLayerDown, WatchLayerUp, (c, f) => !f.IsFinalize && c.Request.WatchInProgressMark);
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
            p.Add("mojibake-tool", 106, MojibakeToolDown, null, (c, f) => f.IsFinalize && c.Request.MojibakeFix);
            p.Add("copy-outputs", 110, CopyOutputsDown, null, (c, f) => f.IsFinalize && c.Request.CopyTo);
            return p;
        }

        private static void CopyOutputsDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            var errors = ctx.Result.Errors.Count;
            ctx.CopyOutputsToTarget(frame);
            if (ctx.Result.Errors.Count > errors) ctx.NotifyStage(frame, "step-failed");
            else if (ctx.CopySkipped || ctx.Result.Copies.Count == 0) ctx.NotifyStage(frame, "step-skipped");
        }

        private static void MojibakeAutoDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            ctx.Check();
            ctx.MojibakeState = "clean";
            if (!ctx.Request.MojibakeFix) return;
            var outputs = ctx.Result.LocalOutputs.Where(p => !ctx.OmitIntermediate(p)).ToList();
            if (outputs.Count == 0) outputs = ctx.Result.LocalOutputs.ToList();
            if (!MojibakeService.HasMojibake(outputs)) return;
            var plan = MojibakeService.BuildMojibakePlan(outputs);
            var confirmed = true;
            if (plan.Count > 0 && ctx.Request.MojibakeConfirm != null)
            {
                try
                {
                    confirmed = ctx.Request.MojibakeConfirm(new MojibakeConfirmRequest
                    {
                        Archive = ctx.Request.SourcePath,
                        Plan = plan,
                        Message = MojibakeService.BuildConfirmMessage(plan)
                    });
                }
                catch { confirmed = true; }
            }
            if (plan.Count > 0 && confirmed)
            {
                var renamed = 0;
                foreach (var item in plan)
                {
                    ctx.Check();
                    if (!OutputCommit.Exists(item.Old)) continue;
                    if (OutputCommit.Exists(item.New))
                    {
                        ctx.AddStep("跳过重命名（目标已存在）: " + item.New);
                        continue;
                    }
                    try
                    {
                        if (ctx.Rename(item.Old, item.New) != item.Old) renamed++;
                    }
                    catch (Exception ex)
                    {
                        ctx.AddStep("重命名失败: " + item.Old + " -> " + item.New + " / " + ex.Message);
                    }
                }
                if (renamed > 0)
                {
                    ctx.AddStep("自动还原乱码文件名: " + renamed + " 项");
                    if (!MojibakeService.HasMojibake(ctx.Result.LocalOutputs))
                    {
                        ctx.MojibakeState = "fixed";
                        return;
                    }
                }
            }
            // 无法自动判断、用户拒绝自动重命名或自动还原后仍有残留：改为调用外部乱码处理软件。
            ctx.MojibakeState = "tool";
        }

        private static void MojibakeToolDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            ctx.Check();
            if (ctx.MojibakeState != "tool")
            {
                ctx.NotifyStage(frame, "step-skipped");
                return;
            }
            if (ctx.Request.CopyTo)
            {
                ctx.MojibakeSkippedCopy = true;
                ctx.CopySkipped = true;
                ctx.Result.MojibakeSkippedCopy = true;
                ctx.Result.CopySkipped = true;
            }
            var exe = ctx.Request.MojibakeExe ?? "";
            if (exe == "" && ctx.Config != null) exe = ctx.Config.ResolvePath("mojibakeExe");
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            {
                ctx.AddFailure("", "检测到解压结果疑似乱码，但未找到日文乱码处理软件：" + (string.IsNullOrEmpty(exe) ? "(未设置)" : exe));
                ctx.NotifyStage(frame, "step-failed");
                ctx.MojibakeState = "handled";
                return;
            }
            var target = ctx.Result.LocalOutputs.FirstOrDefault(p => OutputCommit.Exists(p))
                ?? ctx.Result.Outputs.FirstOrDefault(p => OutputCommit.Exists(p))
                ?? ctx.Request.OutputDir;
            if (string.IsNullOrEmpty(target) || !OutputCommit.Exists(target))
                target = Path.GetDirectoryName(ctx.Request.SourcePath) ?? "";
            var request = new MojibakeToolRequest
            {
                Exe = exe, Target = target,
                Silent = ctx.Request.MojibakeConfirm == null,
                Cancel = ctx.IsCancelled
            };
            MojibakeToolResult toolResult;
            try
            {
                toolResult = ctx.Request.MojibakeTool != null
                    ? ctx.Request.MojibakeTool(request)
                    : MojibakeService.RunTool(request);
                if (toolResult == null) toolResult = new MojibakeToolResult { Error = "调用日文乱码处理软件失败：未返回结果" };
            }
            catch (Exception ex)
            {
                toolResult = new MojibakeToolResult { Error = "调用日文乱码处理软件失败：" + ex.Message };
            }
            if (!string.IsNullOrEmpty(toolResult.Error))
            {
                ctx.AddFailure("", toolResult.Error);
                ctx.NotifyStage(frame, "step-failed");
            }
            else if (toolResult.Started)
            {
                ctx.AddStep("调用日文乱码处理软件: " + Path.GetFileName((target ?? "").TrimEnd('\\')));
                if (toolResult.Closed) ctx.AddStep("已自动关闭日文乱码处理软件");
            }
            if (ctx.Request.CopyTo) ctx.AddStep("检测到乱码，已跳过自动复制");
            ctx.MojibakeState = "handled";
        }

        private static void FrameSetupDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            ctx.Check();
            if (!frame.Group.Members.All(m => m.Matches())) { ctx.FailFrame(frame, "解压前分卷成员发生变化"); return; }
            // The task root is already reserved. Keep per-frame paths short for MAX_PATH.
            frame.TmpRoot = OutputCommit.Reserve(Path.Combine(ctx.Result.TempRoot, Path.GetRandomFileName()), false);
            frame.TmpDir = OutputCommit.Reserve(Path.Combine(frame.TmpRoot, "x"), false);
        }

        // 下载监视专用：当前解压层源文件临时改名“原名.解压中”（分卷成员不改名）。
        // 同一时刻只保留一个活跃标记：进入内层前先恢复外层；结束/失败/取消/异常由 WatchLayerUp 与
        // ExecuteGroup finally 恢复，right-click/CLI 请求不设置 WatchInProgressMark，不受影响。
        private static void WatchLayerDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            if (!ctx.Request.WatchInProgressMark || frame.IsFinalize) return;
            RestoreWatchActiveMark(ctx);
            if (frame.IsVolume || (frame.Group != null && frame.Group.IsVolume)) return;
            var original = frame.Archive ?? "";
            if (original == "" || WatchStateStore.IsInProgressPath(original)) return;
            if (!File.Exists(original) || Directory.Exists(original)) return;
            if (frame.IsNested)
            {
                try { ctx.WatchNestedPaths.Add(Path.GetFullPath(original)); } catch { }
            }
            var marked = original + WatchStateStore.InProgressSuffix();
            if (File.Exists(marked) || Directory.Exists(marked))
            {
                ctx.AddStep("跳过 .解压中 改名（目标已存在）：" + marked);
                return;
            }
            try { File.Move(original, marked); }
            catch (Exception ex)
            {
                ctx.AddStep("源文件改名 .解压中 失败：" + original + " / " + ex.Message);
                return;
            }
            if (!File.Exists(marked) || File.Exists(original)) return;
            WatchStateStore.ShellNotifyRenamed(original, marked);
            ctx.AddStep("改名 .解压中: " + original + " -> " + marked);
            ctx.ActiveWatchMark = new WatchLayerMark { Original = original, Marked = marked, Frame = frame };
            frame.Archive = marked;
            frame.Input = marked;
            frame.WatchOriginalPath = original;
            frame.WatchRestoredPath = "";
            ctx.WatchSourceOrigins.Add(Path.GetFullPath(original).TrimEnd('\\'));
            if (frame.IsNested)
            {
                try { ctx.WatchNestedPaths.Add(Path.GetFullPath(marked)); } catch { }
            }
        }

        private static void WatchLayerUp(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            if (ctx.ActiveWatchMark != null && ctx.ActiveWatchMark.Frame == frame)
                RestoreWatchActiveMark(ctx);
        }

        internal static void RestoreWatchActiveMark(ExtractionTaskContext ctx)
        {
            var active = ctx.ActiveWatchMark;
            if (active == null) return;
            ctx.ActiveWatchMark = null;
            var marked = active.Marked;
            var original = active.Original;
            if (string.IsNullOrEmpty(marked) || !File.Exists(marked) || Directory.Exists(marked)) return;
            var target = original;
            if (File.Exists(original) || Directory.Exists(original))
            {
                target = WatchStateStore.UniqueRecoverPath(original);
                ctx.AddStep("恢复 .解压中 文件名时原名已存在，已另存为：" + marked + " -> " + target);
            }
            try { File.Move(marked, target); }
            catch (Exception ex)
            {
                ctx.AddStep("恢复 .解压中 文件名失败：" + marked + " -> " + target + " / " + ex.Message);
                return;
            }
            if (!File.Exists(target)) return;
            WatchStateStore.ShellNotifyRenamed(marked, target);
            ctx.AddStep("恢复 .解压中 文件名: " + marked + " -> " + target);
            var frame = active.Frame;
            if (frame != null)
            {
                frame.WatchRestoredPath = target;
                if (frame.Archive == marked) frame.Archive = target;
                if (frame.Input == marked) frame.Input = target;
                if (frame.Group != null)
                {
                    foreach (var member in frame.Group.Members)
                        if (string.Equals(member.Path, original, StringComparison.OrdinalIgnoreCase))
                            member.Path = target;
                }
                if (frame.IsNested)
                {
                    ctx.WatchNestedPaths.Add(Path.GetFullPath(target));
                }
                else if (!OutputCommit.Same(target, original))
                {
                    // Top-level source bytes were preserved at a collision sibling. Keep
                    // the user's file, but mark it task-owned so it cannot enter a retry loop.
                    if (!ctx.Result.WatchOwnedPaths.Any(p => OutputCommit.Same(p, target)))
                        ctx.Result.WatchOwnedPaths.Add(Path.GetFullPath(target));
                }
            }
            foreach (var stamp in ctx.Intermediate)
                if (string.Equals(stamp.Path, original, StringComparison.OrdinalIgnoreCase))
                    stamp.Path = target;
        }

        // Watch-layer marking changes the on-disk archive name to "<name>.解压中". 7-Zip
        // derives single-stream output names from the archive file name, so a marked
        // sample.bz2 would decompress to "sample.bz2" instead of the unmarked "sample".
        // Restore the unmarked single-stream output name inside the temp folder before
        // layout runs; container archives keep their entry names untouched.
        private static void NormalizeMarkedSingleStreamOutput(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            if (!ctx.Request.WatchMode || frame == null || string.IsNullOrEmpty(frame.WatchOriginalPath)) return;
            var originalName = Path.GetFileName(frame.WatchOriginalPath);
            if (string.IsNullOrEmpty(originalName)) return;
            var expected = SingleStreamOutputName(originalName, frame.DetectedFormat);
            if (string.IsNullOrEmpty(expected)
                || string.Equals(expected, originalName, StringComparison.OrdinalIgnoreCase)) return;
            string[] entries;
            try
            {
                if (!Directory.Exists(frame.TmpDir)) return;
                entries = Directory.GetFileSystemEntries(frame.TmpDir);
            }
            catch { return; }
            if (entries.Length != 1 || Directory.Exists(entries[0])) return;
            if (!string.Equals(Path.GetFileName(entries[0]), originalName, StringComparison.OrdinalIgnoreCase)) return;
            var destination = Path.Combine(frame.TmpDir, expected);
            if (OutputCommit.Exists(destination)) return;
            try
            {
                File.Move(entries[0], destination);
                ctx.AddStep("单流输出按原文件名命名: " + originalName + " -> " + expected);
            }
            catch (Exception ex)
            {
                ctx.AddStep("单流输出改名失败: " + originalName + " -> " + expected + " / " + ex.Message);
            }
        }

        private static bool IsSingleStreamFormat(string format)
        {
            switch ((format ?? "").ToLowerInvariant())
            {
                case "bzip2": case "gzip": case "xz": case "zstd":
                case "lz4": case "lz5": case "brotli":
                    return true;
            }
            return false;
        }

        private static bool IsSingleStreamExtension(string ext)
        {
            switch ((ext ?? "").ToLowerInvariant())
            {
                case "bz2": case "bzip2": case "gz": case "gzip": case "xz": case "zst": case "zstd":
                case "lzma": case "lz4": case "lz5": case "br": case "brotli":
                    return true;
            }
            return false;
        }

        private static string SingleStreamOutputName(string originalName, string format)
        {
            var ext = Path.GetExtension(originalName).TrimStart('.').ToLowerInvariant();
            var single = IsSingleStreamFormat(format);
            if (!single && !string.IsNullOrEmpty(format) && format != "") return "";
            if (!single && !IsSingleStreamExtension(ext)) return "";
            var m = Regex.Match(originalName, @"(?i)^(.*)\.tar\.(gz|bz2|xz|zst|lzma|lz4|lz5|br|brotli)$");
            if (m.Success) return m.Groups[1].Value + ".tar";
            m = Regex.Match(originalName, @"(?i)^(.*)\.(tgz|tbz2?|tb2|txz|tzst|tz2|tlz4?|tlz5?)$");
            if (m.Success) return m.Groups[1].Value + ".tar";
            if (IsSingleStreamExtension(ext)) return Path.GetFileNameWithoutExtension(originalName);
            return "";
        }

        internal static void CleanupWatchNestedPaths(ExtractionTaskContext ctx)
        {
            if (ctx == null || ctx.Request == null || !ctx.Request.WatchMode || !ctx.Request.WatchInProgressMark) return;
            if (ctx.WatchNestedPaths.Count == 0) return;
            var keep = new List<string>();
            Action<string> addKeep = p =>
            {
                if (string.IsNullOrEmpty(p)) return;
                try { keep.Add(Path.GetFullPath(p).TrimEnd('\\')); } catch { }
            };
            if (ctx.Root != null) foreach (var m in ctx.Root.Members) addKeep(m.Path);
            addKeep(ctx.Request.SourcePath);
            foreach (var p in ctx.Result.Outputs) addKeep(p);
            foreach (var p in ctx.Result.LocalOutputs) addKeep(p);
            foreach (var copy in ctx.Result.Copies) { addKeep(copy.Source); addKeep(copy.Path); }
            foreach (var pending in ctx.Result.PendingVolumes)
                if (pending != null && !string.IsNullOrEmpty(pending.First)) addKeep(pending.First);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in ctx.WatchNestedPaths)
            {
                if (string.IsNullOrEmpty(raw)) continue;
                string path;
                try { path = Path.GetFullPath(raw).TrimEnd('\\'); } catch { continue; }
                if (!seen.Add(path)) continue;
                if (keep.Any(k => string.Equals(k, path, StringComparison.OrdinalIgnoreCase)
                    || k.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(k + "\\", StringComparison.OrdinalIgnoreCase))) continue;
                if (!File.Exists(path) && !Directory.Exists(path)) continue;
                try
                {
                    if (ctx.AllowRecycle) ctx.Recycle(path);
                    else if (Directory.Exists(path)) Directory.Delete(path, true);
                    else File.Delete(path);
                    ctx.AddStep("清理嵌套中间产物: " + path);
                }
                catch (Exception ex)
                {
                    ctx.AddStep("清理嵌套中间产物失败: " + path + " / " + ex.Message);
                }
                if (File.Exists(path) || Directory.Exists(path))
                {
                    if (!ctx.Result.WatchOwnedPaths.Any(p => OutputCommit.Same(p, path)))
                        ctx.Result.WatchOwnedPaths.Add(path);
                }
            }
        }

        private static void ArchiveScanDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            ctx.Check();
            var logicalPath = string.IsNullOrEmpty(frame.DisplayPath) ? frame.Archive : frame.DisplayPath;
            if (WatchStateStore.IsInProgressPath(logicalPath)) logicalPath = WatchStateStore.StripInProgressSuffix(logicalPath);
            var ext = Path.GetExtension(logicalPath).TrimStart('.');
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
                        frame.EmbeddedCarrier = true;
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

        private static SevenZipRunResult Invoke(ExtractionTaskContext ctx, string exe, string args, Action<int, string> progress = null)
        {
            ctx.Check();
            var run = progress != null && ctx.Run == (EngineRun)SevenZipRunner.RunEngine
                ? SevenZipRunner.Extract(exe, args, ctx.IsCancelled, progress)
                : ctx.Run(exe, args, ctx.IsCancelled);
            try { ctx.DebugLog.LogEngine(args, (run.Output ?? "") + "\n" + (run.Diagnostics ?? ""), run.ExitCode); }
            catch { }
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
                    ctx.NotifyStage(frame, "vault-prompt");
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

        private static bool IsRarFrame(ExtractionFrameContext frame)
        {
            var fmt = (frame.DetectedFormat ?? "").ToUpperInvariant();
            if (fmt.StartsWith("RAR", StringComparison.Ordinal)) return true;
            try
            {
                var magic = EmbeddedArchive.NativeMagic(frame.Input);
                if (magic == "RAR4" || magic == "RAR5") return true;
                var detected = ArchiveDetect.MagicFormat(frame.Input);
                return detected.StartsWith("RAR", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static FallbackResult RunFallbackDown(ExtractionTaskContext ctx, ExtractionFrameContext frame, string exe, string knownPassword)
        {
            var request = new FallbackRequest
            {
                Config = ctx.Config,
                Archive = frame.Input,
                Root = frame.TmpRoot,
                KnownPassword = knownPassword ?? "",
                Candidates = ctx.Passwords != null ? new List<string>(ctx.Passwords.PrimaryCandidates) : new List<string>(),
                Mode = ctx.Request.FallbackMode ?? "",
                DetectedFormat = frame.DetectedFormat ?? "",
                RulesOn = ctx.Request.RulesOn,
                RenameExtMap = ctx.FallbackRenameExtMap(),
                SevenZipExe = exe ?? "",
                Run = (tool, args, cancel) =>
                {
                    var run = ctx.Run(tool, args, cancel);
                    try { ctx.DebugLog.LogEngine(args, (run.Output ?? "") + "\n" + (run.Diagnostics ?? ""), run.ExitCode); }
                    catch { }
                    return run;
                },
                Cancel = ctx.IsCancelled,
                AddStep = step => ctx.AddStep(step),
                PasswordAccepted = (pw, source) => ctx.AcceptPassword(pw, string.IsNullOrEmpty(source) ? "fallback" : source),
                Progress = progress => ctx.NotifyFallbackProgress(frame, progress),
                UseProbeCache = false
            };
            return FallbackExtraction.TryRun(request);
        }

        private static bool ShouldFallbackAfterSevenZip(SevenZipRunResult result, FailureKind xKind)
        {
            if (!result.Started || result.Cancelled || result.ExitCode == 0 || result.ExitCode == 255) return false;
            // 旧版在 7-Zip 解压未成功（含退出码 1 警告/退出码 2 致命）时都会尝试备用引擎；
            // 命令行参数错误（7）/内存不足（8）等不静默换策略。
            if (result.ExitCode == 1 || result.ExitCode == 2) return true;
            return xKind == FailureKind.WrongPassword || xKind == FailureKind.Truncated
                || xKind == FailureKind.UnsupportedFormat || xKind == FailureKind.Crc
                || xKind == FailureKind.Permission || xKind == FailureKind.NoOutput;
        }

        internal static long DirectoryBytes(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return 0;
            long total = 0;
            try
            {
                foreach (var item in Directory.GetFileSystemEntries(dir))
                {
                    var attributes = File.GetAttributes(item);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attributes & FileAttributes.Directory) != 0) total = checked(total + DirectoryBytes(item));
                    else total = checked(total + new FileInfo(item).Length);
                }
            }
            catch { }
            return total;
        }

        internal static bool CanTolerateBySuccessPercent(ExtractionTaskContext ctx, ExtractionFrameContext frame,
            SevenZipRunResult result, FailureKind kind, out string reason)
        {
            reason = "";
            if (!result.Started || result.Cancelled) return false;
            if (result.ExitCode <= 0 || result.ExitCode == 255) return false;
            // 明确失败/安全拒绝不能被 successPercent 掩盖。
            if (kind == FailureKind.WrongPassword || kind == FailureKind.NoPassword
                || kind == FailureKind.Truncated || kind == FailureKind.LinkRejected
                || kind == FailureKind.UnsupportedFormat || kind == FailureKind.MissingEngine
                || kind == FailureKind.Cancelled || kind == FailureKind.DiskFull
                || kind == FailureKind.Permission) return false;
            if (!Directory.Exists(frame.TmpDir)) return false;
            var extracted = DirectoryBytes(frame.TmpDir);
            if (extracted <= 0) return false;
            long sourceSize = frame.Group != null
                ? frame.Group.Members.Sum(m => m.Size)
                : (File.Exists(frame.Archive) ? new FileInfo(frame.Archive).Length : 0);
            if (sourceSize <= 0) return false;
            var threshold = ctx.Request.SuccessPercent;
            if (threshold < 0) threshold = 0;
            if (threshold > 100) threshold = 100;
            var percent = extracted * 100.0 / sourceSize;
            if (extracted < sourceSize && percent <= threshold) return false;
            reason = "7-Zip 返回值 " + result.ExitCode + "，已解出 " + extracted + " / " + sourceSize
                + " 字节（" + percent.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
                + "%），达到 successPercent=" + threshold + "%，按成功处理";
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
            ctx.NotifyStage(frame, "list-start");
            var listing = Invoke(ctx, exe, "l -slt" + options + input);
            if (!listing.Started) { ctx.FailFrame(frame, "无法启动 7-Zip：" + listing.Error); return; }
            var listingText = (listing.Output ?? "") + "\n" + (listing.Diagnostics ?? "");
            string listingReason;
            var listingKind = FailureClassifier.ClassifySevenZip(listingText, listing.ExitCode, out listingReason);
            var content = EmbeddedArchive.SplitVolumeInfo(frame.Input);
            var encrypted = ZipProbe.ParseZipEncryption(frame.Input) != null || (content != null && content.HeaderEncrypted)
                || listingKind == FailureKind.WrongPassword
                || Regex.IsMatch(listingText, "(?i)Encrypted = \\+|wrong password|enter password|cannot open encrypted|encrypted archive");
            // 解压前先按列表拒绝链接/硬链接包（旧版只在回退分支检查，且 7z 主路径完全缺失）。
            if (ArchiveLinkGuard.Contains7zLinks(listing.Output ?? ""))
            {
                ctx.FailFrame(frame, "压缩包包含链接或硬链接条目，已拒绝（防止写出暂存区外）");
                return;
            }
            var password = "";
            var failureReason = "";
            var failureKind = FailureKind.None;
            var listingUnreadable = !encrypted && listing.ExitCode != 0;
            if (listingUnreadable)
            {
                if (listingKind == FailureKind.Cancelled)
                {
                    ctx.Cancelled = true;
                    throw new OperationCanceledException();
                }
                failureKind = listingKind != FailureKind.None ? listingKind : FailureKind.UnsupportedFormat;
                if (listingReason != "") failureReason = listingReason;
                else failureReason = listingKind == FailureKind.None
                    ? (listing.ExitCode == 2 ? FailureClassifier.UnsupportedReason
                        : "无法读取压缩包（7-Zip 退出码 " + listing.ExitCode + "）")
                    : FailureClassifier.UnsupportedReason;
            }

            PasswordProbeResult probe = null;
            if (encrypted)
            {
                if (ctx.Passwords.Issue == "密码库已锁定，无可用密码" && ctx.Request.VaultUnlock != null)
                    UnlockVaultForFrame(ctx, frame);
                ctx.AddStep("密码候选: " + ctx.Passwords.CandidateCount + " 个");
                var probeRequest = new PasswordProbeRequest
                {
                    EngineLabel = "7-Zip",
                    SevenZipExe = exe,
                    Archive = frame.Input,
                    Options = options,
                    Primary = ctx.Passwords.PrimaryCandidates,
                    Extra = ctx.Passwords.ExtraCandidates,
                    Tail = DirectoryPasswordCandidates(ctx.Config, frame.Archive),
                    Run = ctx.Run,
                    Cancel = ctx.IsCancelled,
                    AddStep = step => ctx.AddStep(step),
                    Progress = progress => ctx.NotifyPasswordTry(frame, progress.Index, progress.Total),
                    MaxThreads = PasswordProbe.ProbeLimit(ctx.Config, ctx.Request.SerialPasswordProbe),
                    Cache = ctx.Request.ProbeCacheStore,
                    UseProbeCache = true
                };
                probe = PasswordProbe.Run(probeRequest);
                if (probe.Cancelled)
                {
                    ctx.Cancelled = true;
                    throw new OperationCanceledException();
                }
                if (probe.Password != "")
                {
                    password = probe.Password;
                    options += " " + PathUtil.QuoteArg("-p" + password);
                    ctx.AcceptPassword(password, "7-Zip");
                    ctx.AddStep("密码匹配: 7-Zip");
                }
                else
                {
                    failureKind = probe.Failure;
                    failureReason = probe.Reason;
                }
            }

            // 旧版条件：列目录不可读（needPass=3）或密码探测未命中时，先把候选密码/文件交给回退引擎，
            // 而不是在 7-Zip 失败处直接返回（加密 RAR/退出码非 2 的场景由此恢复）。
            if (listingUnreadable || (encrypted && password == ""))
            {
                FallbackResult fallback = null;
                if (String.IsNullOrEmpty(ctx.Request.CodePage))
                {
                    fallback = RunFallbackDown(ctx, frame, exe, password);
                    if (fallback.Kind == AttemptKind.Cancelled)
                    {
                        ctx.Cancelled = true;
                        throw new OperationCanceledException();
                    }
                    if (fallback.Kind == AttemptKind.Succeeded)
                    {
                        frame.TmpDir = fallback.Output;
                        if (!string.IsNullOrEmpty(fallback.ExtractedPassword)) password = fallback.ExtractedPassword;
                        frame.ExtractedPassword = password;
                        ctx.AddStep("回退引擎解压: " + frame.DisplayPath);
                        if (!string.IsNullOrEmpty(fallback.Engine)) ctx.AddStep("回退引擎: " + fallback.Engine);
                        frame.ExtractSucceeded = true;
                        ctx.AddStep("[0] 解压 <--> " + frame.DisplayPath);
                        return;
                    }
                    if (fallback.Error != "") ctx.AddStep("回退引擎失败: " + fallback.Error);
                }
                else
                {
                    ctx.AddStep("回退引擎不支持指定代码页，未尝试回退");
                }
                var rarFrame = IsRarFrame(frame);
                if (listingUnreadable)
                {
                    var ext = Path.GetExtension(frame.Input ?? "").TrimStart('.').ToLowerInvariant();
                    if (ext == "mp4" && !ArchiveDetect.IsArchiveFile(frame.Input))
                    {
                        ctx.FailFrame(frame, "这是 MP4 视频，不是压缩包（文件后缀可能被改错）");
                        return;
                    }
                    var primary = failureReason != "" ? failureReason : FailureClassifier.UnsupportedReason;
                    var final = FailureClassifier.Combine(primary,
                        fallback != null ? fallback.Error : "",
                        fallback != null ? fallback.Failure : FailureKind.None, rarFrame);
                    ctx.FailFrame(frame, final != "" ? final : primary);
                    return;
                }

                if (ctx.Request.PasswordPrompt != null && (probe == null || !probe.Continue))
                {
                    var attempts = 0;
                    var lastError = "";
                    while (!ctx.IsCancelled())
                    {
                        ctx.NotifyStage(frame, "password-prompt");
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
                            ctx.AcceptPassword(typedPassword, "手动输入");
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
                    if (ctx.Passwords.Issue == "密码库已锁定，无可用密码")
                    {
                        var reason = ctx.Passwords.CandidateCount == 0
                            ? "密码库已锁定，无可用密码"
                            : "密码错误或压缩包已加密（密码库已锁定，无可用密码）";
                        ctx.FailFrame(frame, reason);
                        return;
                    }
                    var primary = failureReason != "" ? failureReason : "密码错误或压缩包已加密";
                    var final = FailureClassifier.Combine(primary,
                        fallback != null ? fallback.Error : "",
                        fallback != null ? fallback.Failure : FailureKind.None, rarFrame);
                    ctx.FailFrame(frame, final != "" ? final : primary);
                    return;
                }
            }

            var precheck = !frame.IsNested && (ctx.Request.Precheck ?? ctx.Config.GetBool("extractPrecheck", true))
                && frame.Group.Members.Sum(m => m.Size) >= 20L * 1024 * 1024;
            var confirm = !frame.IsNested && !ctx.Request.WatchMode && ctx.Request.ConfirmExisting != null;
            var transfers = ctx.Request.ReportTransfers && ctx.Request.Progress != null;
            if (precheck || (encrypted && listing.ExitCode != 0 && (confirm || transfers)))
            {
                ctx.NotifyStage(frame, "precheck-start");
                if (encrypted) listing = Invoke(ctx, exe, "l -slt" + options + input);
                if (precheck && !SpaceAvailable(ctx, frame, listing)) return;
            }
            if (confirm && listing.ExitCode == 0)
            {
                var data = new DetectListingData();
                ArchiveDetect.ParseDetectListing(listing.Output, data);
                var entries = new ArchiveListing();
                foreach (var entry in data.Entries)
                    entries.Entries.Add(new ArchiveListEntry { Path = entry.Path, Folder = entry.Folder, Size = entry.Size });
                var projector = new PreviewProjector(new PreviewProjectionOptions(ctx.Config) {
                    Layout = frame.Layout, FolderName = frame.FolderName, OutputDir = frame.OutputDir,
                    RulesOn = ctx.Request.RulesOn, Excludes = ctx.Request.Excludes, RenameExt = ctx.Request.RenameExt
                });
                ctx.ConfirmExisting(frame, projector.BuildRoot(frame.DisplayPath, entries).ExistingItems);
            }
            var args = "x" + input + " -aou -o" + PathUtil.QuoteArg(frame.TmpDir) + options;
            foreach (var pattern in ctx.Rules) args += " " + PathUtil.QuoteArg("-xr!" + pattern);
            ctx.Check();
            Action<int, string> report = null;
            if (transfers)
            {
                long total = 0;
                if (listing.ExitCode == 0)
                {
                    try { total = ListedBytes(listing.Output); }
                    catch (OverflowException) { ctx.AddStep("无法估算解压后大小"); }
                }
                var clock = Stopwatch.StartNew();
                report = (percent, file) => ctx.NotifyTransfer(PipelineProgress.Transfer(frame, percent,
                    (long)((decimal)total * percent / 100), total, file, clock.ElapsedMilliseconds));
            }
            ctx.NotifyStage(frame, "extract-start");
            var result = Invoke(ctx, exe, args, report);
            frame.ExitCode = result.ExitCode;
            if (!frame.IsNested) ctx.Result.EngineExitCode = result.ExitCode;
            var kind = SevenZipRunner.Classify(result);
            if (kind == AttemptKind.Cancelled)
            {
                ctx.Cancelled = true;
                throw new OperationCanceledException();
            }
            var xText = (result.Output ?? "") + "\n" + (result.Diagnostics ?? "");
            var xReason = "";
            var xKind = FailureKind.None;
            if (kind != AttemptKind.Succeeded)
            {
                xKind = FailureClassifier.ClassifySevenZip(xText, result.ExitCode, out xReason);
                if (xKind == FailureKind.Cancelled)
                {
                    ctx.Cancelled = true;
                    throw new OperationCanceledException();
                }
                string toleranceReason;
                if (CanTolerateBySuccessPercent(ctx, frame, result, xKind, out toleranceReason))
                {
                    ctx.AddStep("successPercent 容忍: " + toleranceReason);
                    ctx.Result.SuccessPercentApplied = true;
                    ctx.Result.ToleratedExitCode = result.ExitCode;
                    kind = AttemptKind.Succeeded;
                }
            }
            var extractedLink = kind == AttemptKind.Succeeded ? ArchiveLinkGuard.FindExtractedLink(frame.TmpDir) : null;
            if (extractedLink != null)
            {
                ctx.FailFrame(frame, "压缩包包含链接或硬链接条目，已拒绝（防止写出暂存区外）");
                return;
            }
            FallbackResult fallbackAfter = null;
            if (kind != AttemptKind.Succeeded && ShouldFallbackAfterSevenZip(result, xKind))
            {
                if (!String.IsNullOrEmpty(ctx.Request.CodePage))
                    ctx.AddStep("回退引擎不支持指定代码页，未尝试回退");
                else
                {
                    fallbackAfter = RunFallbackDown(ctx, frame, exe, password);
                    if (fallbackAfter.Kind == AttemptKind.Cancelled)
                    {
                        ctx.Cancelled = true;
                        throw new OperationCanceledException();
                    }
                    if (fallbackAfter.Kind == AttemptKind.Succeeded)
                    {
                        frame.TmpDir = fallbackAfter.Output;
                        if (!string.IsNullOrEmpty(fallbackAfter.ExtractedPassword)) password = fallbackAfter.ExtractedPassword;
                        kind = AttemptKind.Succeeded;
                        ctx.AddStep("回退引擎解压: " + frame.DisplayPath);
                        if (!string.IsNullOrEmpty(fallbackAfter.Engine)) ctx.AddStep("回退引擎: " + fallbackAfter.Engine);
                    }
                    else if (fallbackAfter.Error != "") ctx.AddStep("回退引擎失败: " + fallbackAfter.Error);
                }
            }
            if (kind != AttemptKind.Succeeded)
            {
                if (!result.Started)
                {
                    ctx.FailFrame(frame, result.Error != "" ? "无法启动 7-Zip：" + result.Error : "无法启动 7-Zip");
                    return;
                }
                var primary = xReason != "" && xKind != FailureKind.Other
                    ? xReason : "解压失败（7-Zip 返回值 " + result.ExitCode + "）";
                var final = FailureClassifier.Combine(primary,
                    fallbackAfter != null ? fallbackAfter.Error : "",
                    fallbackAfter != null ? fallbackAfter.Failure : FailureKind.None, IsRarFrame(frame));
                ctx.FailFrame(frame, final != "" ? final : primary);
                return;
            }
            extractedLink = ArchiveLinkGuard.FindExtractedLink(frame.TmpDir);
            if (extractedLink != null)
            {
                ctx.FailFrame(frame, "压缩包包含链接或硬链接条目，已拒绝（防止写出暂存区外）");
                return;
            }
            NormalizeMarkedSingleStreamOutput(ctx, frame);
            frame.ExtractSucceeded = true;
            frame.ExtractedPassword = password;
            ctx.AddStep("[0] 解压 <--> " + frame.DisplayPath);
        }

        internal static IList<string> DirectoryPasswordCandidates(ConfigSnapshot config, string archive)
        {
            var result = new List<string>();
            if (config == null || string.IsNullOrEmpty(archive)) return result;
            var raw = (config.Get("set", "addDir2Pass", "") ?? "").Trim().ToLowerInvariant();
            if (raw != "1" && raw != "true" && raw != "on") return result;
            try
            {
                var full = Path.GetFullPath(archive);
                var dir = Path.GetDirectoryName(full);
                if (string.IsNullOrEmpty(dir)) return result;
                dir = dir.TrimEnd('\\', '/');
                if (dir.Length == 0 || dir.EndsWith(":", StringComparison.Ordinal)) return result;
                var name = Path.GetFileName(dir);
                if (!string.IsNullOrEmpty(name)) result.Add(name);
            }
            catch { }
            return result;
        }

        private static void OutputRulesDown(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            ctx.Check();
            ctx.PrepareOutputPlan(frame);
            if (frame.TopLevelCount == 0)
            {
                // 引擎成功且确实没有任何文件（空压缩包/只包含空文件夹）按旧版记为成功；
                // 若解出了文件却被规则删除/过滤，仍按“未得到任何文件”失败，避免掩盖规则误删。
                if (frame.ExtractSucceeded && frame.RawFileCount == 0)
                {
                    frame.EmptySuccess = true;
                    frame.Placed = true;
                    frame.Stop = true;
                    ctx.EmptyExtractionSeen = true;
                    if (!frame.IsNested) ctx.Result.EmptyExtraction = true;
                    ctx.AddStep("解压完成: 压缩包为空或只包含空文件夹（没有文件）");
                    return;
                }
                ctx.FailFrame(frame, "解压完成但没有得到任何文件");
                return;
            }
            frame.Written = ctx.TrackWrites(frame, frame.TotalBytes);
            // Fallback engines and unreadable headers may not have supplied a usable listing.
            if (!frame.IsNested && !frame.ExistingConfirmed && !ctx.Request.WatchMode && ctx.Request.ConfirmExisting != null)
            {
                var layout = SelectLayout(frame);
                var names = layout == LayoutStep.Folder
                    ? new[] { OutputRules.ArchiveOutputFolderName(frame.DisplayPath, frame.Layout, frame.FolderName) }
                    : layout == LayoutStep.Smart && frame.TopLevelCount == 1 && frame.FileCount == 1
                        ? new[] { Path.GetFileName(frame.LastFile) }
                        : Directory.GetFileSystemEntries(frame.TmpDir).Select(Path.GetFileName);
                ctx.ConfirmExisting(frame, names.Count(name => OutputRules.ValidOutputName(name)
                    && OutputCommit.Exists(Path.Combine(frame.OutputDir, name))));
            }
            ctx.AddStep("输出: " + frame.FileCount + " 个文件 / " + frame.TotalBytes + " 字节");
        }

        private static void NestedMarkUp(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            ctx.AddStep("解压嵌套 <--> " + frame.Archive);
            if (ctx.Request.WatchMode && frame.Group != null && frame.Group.IsVolume && frame.Placed &&
                !frame.Stop && ctx.Result.Errors.Count == 0 && ctx.Result.Skips.Count == 0)
            {
                var report = ArchiveDetect.InspectSplit(frame.Group.First);
                if (report != null && report.IsVolume && report.Complete)
                {
                    ctx.Result.CompletedVolumes.Add(new CompletedVolumeNote
                    {
                        Report = report,
                        Path = frame.Group.First,
                        Nested = frame.IsNested,
                        Output = frame.PrimaryOutput != "" ? frame.PrimaryOutput
                            : (frame.OutputsPlanItems.Count > 0 ? frame.OutputsPlanItems[0] : "")
                    });
                }
            }
            var watchNested = ctx.Request.WatchMode && ctx.Request.WatchInProgressMark;
            if ((!ctx.Request.DeleteIntermediate && !watchNested) || !frame.Placed || frame.Stop || ctx.Result.Errors.Count != 0) return;
            if (!frame.Group.SafeToRecycle) { ctx.Skip(frame.Archive, "无法确认分卷完整性，保留中间包"); return; }
            if (IsRootEmbeddedCarrierProduct(ctx, frame))
            {
                ctx.AddStep("保留内嵌压缩包载体产物: " + frame.Archive);
                return;
            }
            ctx.Intermediate.AddRange(frame.Group.Members);
        }

        // A polyglot file placed directly as the outer task's single-file product (for example
        // a downloaded "video.mp4" carrying an embedded ZIP) is a user-facing result, not a
        // nested intermediate. Keep it in the output set; only archives produced inside
        // nested expansion are recycled by delIntermediate.
        private static bool IsRootEmbeddedCarrierProduct(ExtractionTaskContext ctx, ExtractionFrameContext frame)
        {
            if (frame == null || !frame.EmbeddedCarrier || frame.NestingDepth != 1) return false;
            var group = frame.Group;
            if (group == null || group.IsVolume || string.IsNullOrEmpty(group.First)) return false;
            return ctx.Result.Outputs.Any(p => !string.IsNullOrEmpty(p) && OutputCommit.Same(p, group.First));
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
                if (ctx.Request.WatchMode && group.IsVolume)
                {
                    // 嵌套解出的分卷组不齐全：旧版停止该层嵌套、记录等待分卷，外层照常完成并保留该组，
                    // 后续卷补齐时由下载监视的 pending 状态机继续解压。
                    var partial = ArchiveDetect.InspectSplit(candidate);
                    if (partial != null && partial.IsVolume && !partial.Complete)
                    {
                        ctx.Result.PendingVolumes.Add(partial);
                        ctx.Skip(candidate, "分卷不齐全，停止解压");
                        continue;
                    }
                }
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
