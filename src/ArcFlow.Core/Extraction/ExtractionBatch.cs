using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Flow;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Pipeline;
using ArcFlow.Core.Util;
using ArcFlow.Core.Watch;

namespace ArcFlow.Core.Extraction
{
    [Flags]
    internal enum NestingMode { Off = 0, Single = 1, Top = 2 }
    internal enum SourcePolicy { Keep, Recycle, IfPassword }

    // Capture BEFORE engine/copy execution. Revalidate the whole plan before the first
    // recycle operation and each individual source again immediately before handing it off.
    internal sealed class FileStamp
    {
        internal string Path;
        internal readonly long Size;
        private readonly DateTime modified, created;
        private readonly List<FileStamp> children;

        internal FileStamp(string path)
        {
            Path = System.IO.Path.GetFullPath(path);
            var io = PathUtil.IoPath(Path);
            if ((File.GetAttributes(io) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("不支持重解析点：" + path);
            modified = File.GetLastWriteTimeUtc(io);
            created = File.GetCreationTimeUtc(io);
            if (Directory.Exists(io))
                children = Directory.GetFileSystemEntries(io).Select(p => new FileStamp(p)).ToList();
            else Size = new FileInfo(io).Length;
        }

        internal bool Matches()
        {
            var io = PathUtil.IoPath(Path);
            if (!OutputCommit.Exists(io) || (File.GetAttributes(io) & FileAttributes.ReparsePoint) != 0
                || File.GetLastWriteTimeUtc(io) != modified || File.GetCreationTimeUtc(io) != created) return false;
            if (children == null) return File.Exists(io) && new FileInfo(io).Length == Size;
            return Directory.Exists(io) && Directory.GetFileSystemEntries(io).Length == children.Count && children.All(c => c.Matches());
        }

        internal long CopyBytes(Predicate<string> omit)
        {
            return children == null ? Size : children.Where(c => !omit(c.Path)).Sum(c => c.CopyBytes(omit));
        }
    }

    internal sealed class SourceGroup
    {
        internal readonly string First;
        internal readonly bool IsVolume;
        internal readonly List<FileStamp> Members = new List<FileStamp>();
        internal readonly string Failure;
        internal bool SafeToRecycle = true;

        internal bool Unchanged()
        {
            if (!Members.All(m => m.Matches())) return false;
            var now = new SourceGroup(First);
            return now.Failure == null && OutputCommit.Same(now.First, First) &&
                IsVolume == now.IsVolume && SafeToRecycle == now.SafeToRecycle &&
                new HashSet<string>(Members.Select(m => m.Path), StringComparer.OrdinalIgnoreCase)
                    .SetEquals(now.Members.Select(m => m.Path));
        }

        internal SourceGroup(string path)
        {
            First = System.IO.Path.GetFullPath(path);
            if (!File.Exists(First)) { Failure = "文件不存在：" + First; return; }
            var split = ArchiveDetect.InspectSplit(First);
            IsVolume = split.IsVolume;
            if (IsVolume && !String.IsNullOrEmpty(split.First)) First = System.IO.Path.GetFullPath(split.First);
            if (IsVolume && (!split.Complete || !split.FirstExists || !File.Exists(First)))
            {
                Failure = String.IsNullOrEmpty(split.Reason) ? "分卷不齐全，停止解压" : split.Reason;
                return;
            }
            Members.Add(new FileStamp(First));
            if (!IsVolume) return;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { First };
            foreach (var member in split.Members)
                if (seen.Add(System.IO.Path.GetFullPath(member.Path))) Members.Add(new FileStamp(member.Path));
            if (split.Vol != null)
                foreach (var member in split.Vol.Volumes)
                    if (seen.Add(System.IO.Path.GetFullPath(member))) Members.Add(new FileStamp(member));
            if (!seen.Contains(System.IO.Path.GetFullPath(path)) || Members.Any(m => m.Size == 0))
                Failure = "分卷不齐全，成员无效：" + path;
            // A numeric chain without a verifiable length or ZIP trailer cannot
            // establish that the apparent last member is actually the last.
            SafeToRecycle = Members.Count > 1 && (split.Kind != "numeric" ||
                (split.ExpectedBytes > 0 && split.ExpectedBytes == Members.Sum(m => m.Size)) ||
                (EmbeddedArchive.IsZipStart(First) && EmbeddedArchive.HasZipEndRecord(Members.Last().Path)));
        }
    }

    public static partial class ExtractionService
    {
        internal const string LockName = @"Local\ArcFlow.Extraction";

        /// <summary>共享解压锁是否正被其它任务/进程持有（监听扫描据此避开正在发布产物的窗口）。</summary>
        internal static bool IsExtractionBusy(string lockName = LockName)
        {
            if (string.IsNullOrEmpty(lockName)) return false;
            try
            {
                using (var mutex = new Mutex(false, lockName))
                {
                    bool held;
                    try { held = mutex.WaitOne(0); }
                    catch (AbandonedMutexException) { held = true; }
                    if (!held) return true;
                    try { mutex.ReleaseMutex(); } catch { }
                    return false;
                }
            }
            catch { return false; }
        }

        internal static void Recycle(string path)
        {
            if (Directory.Exists(path))
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            else
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            if (File.Exists(path) || Directory.Exists(path)) throw new IOException("回收站操作未完成：" + path);
        }

        public static ExtractionResult Extract(ExtractionRequest request)
        {
            if (request == null) throw new ArgumentNullException("request");
            return ExtractBatch(new[] { request })[0];
        }

        internal static ExtractionResult Extract(ExtractionRequest request, Action<string> recycle)
        {
            return ExtractBatch(new[] { request }, true, recycle)[0];
        }

        public static List<ExtractionResult> ExtractBatch(IEnumerable<ExtractionRequest> requests, bool allowRecycle = true, int parallel = 1)
        {
            return ExtractBatch(requests, allowRecycle, Recycle, SevenZipRunner.RunEngine, LockName, parallel);
        }

        internal static List<ExtractionResult> ExtractBatch(IEnumerable<ExtractionRequest> requests, bool allowRecycle, Action<string> recycle)
        {
            return ExtractBatch(requests, allowRecycle, recycle, SevenZipRunner.RunEngine, LockName);
        }

        private static ExtractionTaskContext Start(ExtractionRequest request)
        {
            var ctx = new ExtractionTaskContext(request.Snapshot());
            ctx.Result.TaskId = Guid.NewGuid().ToString().ToUpperInvariant();
            ctx.Result.StartTime = DateTime.Now;
            ctx.Result.StartQpc = System.Diagnostics.Stopwatch.GetTimestamp();
            ctx.Result.LogOptions = ctx.Request.LogOptions;
            return ctx;
        }

        internal static List<ExtractionResult> ExtractBatch(IEnumerable<ExtractionRequest> requests, bool allowRecycle,
            Action<string> recycle, EngineRun run, string lockName, int parallel = 1)
        {
            if (requests == null || recycle == null || run == null) throw new ArgumentNullException();
            var batch = requests.Select(Start).ToList();
            if (batch.Count == 0) return new List<ExtractionResult>();
            var finalized = false;
            try
            {
                using (var gate = new ExtractionLock(lockName))
                {
                    try
                    {
                        Func<bool> cancel = () => batch.Any(c => c.IsCancelled());
                        if (!gate.Enter(batch.Any(c => c.Request.NonBlocking), cancel))
                        {
                            foreach (var ctx in batch)
                            {
                                ctx.Result.Busy = true;
                                ctx.Skip(ctx.Request.SourcePath, "其他解压任务正在运行");
                            }
                        }
                        else
                        {
                            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (var ctx in batch.ToArray())
                            {
                                OutputCommit.Check(cancel);
                                ctx.Run = run;
                                ctx.Recycle = recycle;
                                ctx.AllowRecycle = allowRecycle;
                                try
                                {
                                    var path = Path.GetFullPath(ctx.Request.SourcePath);
                                    if (seen.Contains(path)) { batch.Remove(ctx); continue; }
                                    var group = ctx.Root = new SourceGroup(path);
                                    if (!seen.Add(group.First)) { batch.Remove(ctx); continue; }
                                    foreach (var m in group.Members) seen.Add(m.Path);
                                    if (group.Failure != null) { ctx.AddFailure(path, group.Failure); continue; }
                                    ctx.Result.Sources = group.Members.Select(m => m.Path).ToList();
                                    ctx.Request.OutputDir = Path.GetFullPath(ctx.Request.OutputDir);
                                    if (!Directory.Exists(ctx.Request.OutputDir)) throw new DirectoryNotFoundException(ctx.Request.OutputDir);
                                    OutputCommit.CheckPath(ctx.Request.OutputDir);
                                    ctx.PrepareRules();
                                }
                                catch (Exception ex) { ctx.AddFailure(ctx.Request.SourcePath, ex.Message); }
                            }
                            var limit = parallel <= 0 ? Math.Min(Environment.ProcessorCount, 8) : Math.Min(parallel, 64);
                            Action<ExtractionTaskContext> execute = ctx =>
                            {
                                OutputCommit.Check(cancel);
                                if (ctx.Result.Errors.Count != 0) return;
                                ctx.Result.StartQpc = System.Diagnostics.Stopwatch.GetTimestamp();
                                try { ExecuteGroup(ctx); }
                                finally { ctx.Result.EndQpc = System.Diagnostics.Stopwatch.GetTimestamp(); }
                            };
                            if (limit == 1 || batch.Count == 1)
                            {
                                foreach (var ctx in batch) execute(ctx);
                            }
                            else
                            {
                                // Keep the cross-process lock and the all-or-nothing recycle barrier around the whole batch.
                                try
                                {
                                    using (Tasks.TaskPause.Participants(-1))
                                        System.Threading.Tasks.Parallel.ForEach(batch,
                                            new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = limit },
                                            ctx => { using (Tasks.TaskPause.Participants(1)) execute(ctx); });
                                }
                                catch (AggregateException ex)
                                {
                                    if (ex.Flatten().InnerExceptions.All(e => e is OperationCanceledException))
                                        throw new OperationCanceledException();
                                    throw;
                                }
                            }
                            OutputCommit.Check(cancel);
                            FinalizeBatch(batch, allowRecycle, cancel);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        foreach (var ctx in batch)
                        {
                            ctx.Cancelled = true;
                            ctx.Skip(ctx.Request.SourcePath, "批次已取消，停止后续操作");
                        }
                    }
                    catch (Exception ex)
                    {
                        foreach (var ctx in batch) ctx.AddFailure(ctx.Request.SourcePath, ex.Message);
                    }
                    // 输出登记必须在共享解压锁内完成：避免新产物已落盘、台账尚未登记时监听扫描到它们。
                    FinalizeResults(batch);
                    finalized = true;
                }
            }
            catch (Exception ex)
            {
                if (finalized) throw;
                foreach (var ctx in batch) ctx.AddFailure(ctx.Request.SourcePath, ex.Message);
            }
            if (!finalized) FinalizeResults(batch);
            return batch.Select(c => c.Result).ToList();
        }

        private static void FinalizeResults(List<ExtractionTaskContext> batch)
        {
            foreach (var ctx in batch)
            {
                try { ExtractionService.RestoreWatchActiveMark(ctx); } catch { }
                try { ExtractionService.CleanupWatchNestedPaths(ctx); } catch { }
            }
            foreach (var ctx in batch) ctx.Finish();
            foreach (var ctx in batch)
            {
                if (ctx.Request.WatchMode) continue;
                try { WatchOutputLedger.RecordResult(ctx.Request.Config, ctx.Result); } catch { }
            }
        }

        private static IEnumerable<FlowStepSpec> FlowStepSpecs(Pipeline<ExtractionTaskContext, ExtractionFrameContext> pipeline)
        {
            var list = new List<FlowStepSpec>();
            foreach (var step in pipeline.RegisteredSteps())
                list.Add(new FlowStepSpec(step.Id, step.Order));
            return list;
        }

        private static string FlowMeta(ExtractionTaskContext ctx)
        {
            var names = new List<string>();
            if (ctx.Root != null)
            {
                foreach (var member in ctx.Root.Members)
                {
                    var name = Path.GetFileName(member.Path);
                    if (!String.IsNullOrEmpty(name) && !names.Contains(name)) names.Add(name);
                }
            }
            if (names.Count == 0)
            {
                foreach (var source in ctx.Result.Sources)
                {
                    var name = Path.GetFileName(source ?? "");
                    if (!String.IsNullOrEmpty(name) && !names.Contains(name)) names.Add(name);
                }
            }
            if (names.Count == 0 && !String.IsNullOrEmpty(ctx.Request.SourcePath))
            {
                var name = Path.GetFileName(ctx.Request.SourcePath);
                if (!String.IsNullOrEmpty(name)) names.Add(name);
            }
            return names.Count > 0 ? "输入: " + FlowConfigBuilder.JoinNames(names, 6) : "准备解压";
        }

        private static void ExecuteGroup(ExtractionTaskContext ctx)
        {
            var request = ctx.Request;
            var root = ctx.Root;
            ExtractionFlowTrace flow = null;
            try
            {
                var pipeline = BuildPipeline();
                try { flow = new ExtractionFlowTrace(FlowMeta(ctx), FlowStepSpecs(pipeline)); }
                catch { flow = null; }
                ctx.Check();
                if (!root.Unchanged()) throw new IOException("源文件在解压前已发生变化");
                var credential = request.Credential;
                if (credential == null && request.Config != null)
                {
                    try { credential = PasswordVaultAccess.Resolve(request.Config, null); }
                    catch { credential = null; }
                    if (credential != null) request.Credential = credential;
                }
                ctx.Passwords = PasswordSession.Create(request.Config, request.Password, credential);
                ctx.Maintenance = PasswordMaintenance.For(request.Config, ctx.Passwords, request.InternalConfigSaved);
                ctx.Result.TempRoot = OutputCommit.Temporary(Path.GetTempPath());
                var frame = CreateFrame(ctx, root, 0);
                var observer = PipelineProgress.Chain(flow, PipelineProgress.Observe(request.Progress));
                pipeline.Run(ctx, frame, observer);
                ctx.Check();
                if ((!frame.Placed && !ctx.EmptyExtractionSeen) || ctx.Result.Errors.Count != 0) return;
                ctx.Result.ExtractedPassword = frame.ExtractedPassword;
                ctx.Result.TaskCredential = request.Credential;
                pipeline.Run(ctx, new ExtractionFrameContext { IsFinalize = true, ProgressLabel = frame.ProgressLabel }, observer);
                ctx.Check();
                ctx.Committed = ctx.Result.Errors.Count == 0 && ctx.Result.Skips.Count == 0;
                if (ctx.Committed)
                {
                    foreach (var path in ctx.Result.Outputs)
                    {
                        ctx.Check();
                        if (!ctx.OmitIntermediate(path)) ctx.Products.Add(new FileStamp(path));
                    }
                    if (ctx.Products.Count == 0 && !ctx.Result.EmptyExtraction && !ctx.EmptyExtractionSeen)
                        ctx.AddFailure(root.First, "没有可确认的最终产物");
                    if (ctx.Products.Count == 0 && (ctx.Result.EmptyExtraction || ctx.EmptyExtractionSeen))
                    {
                        ctx.Result.EmptyExtraction = true;
                        ctx.Result.LocalOutputs.Clear();
                        ctx.Result.Outputs.Clear();
                    }
                }
                if (ctx.Committed && ctx.Result.Errors.Count == 0 && ctx.Result.Skips.Count == 0)
                {
                    ctx.RefreshDirectory(ctx.Request.OutputDir);
                    if (ctx.Request.CopyTo && ctx.Result.Copies.Count > 0)
                        ctx.RefreshDirectory(ctx.Request.CopyToDir);
                }
                if (ctx.Maintenance != null)
                {
                    ctx.Maintenance.Finish();
                    if (!string.IsNullOrEmpty(ctx.Maintenance.LastWarning)) ctx.AddStep(ctx.Maintenance.LastWarning);
                }
            }
            catch (OperationCanceledException) { ctx.Cancelled = true; throw; }
            catch (Exception ex) { ctx.AddFailure(root.First, ex.Message); }
            finally
            {
                ExtractionService.RestoreWatchActiveMark(ctx);
                try { OutputCommit.Clean(ctx.Result.TempRoot); }
                catch (Exception ex) { ctx.AddFailure(ctx.Result.TempRoot, "暂存区清理失败：" + ex.Message); }
                if (flow != null)
                    flow.End(ctx.Cancelled || (ctx.Result != null && ctx.Result.Cancelled));
            }
        }

        private static ExtractionFrameContext CreateFrame(ExtractionTaskContext ctx, SourceGroup group, int depth)
        {
            var frame = ctx.NewFrame(group.First, group.First, ctx.Result.TempRoot, ctx.IsCancelled);
            frame.Group = group;
            frame.ProgressLabel = Path.GetFileName(group.First);
            frame.Input = group.First;
            frame.IsNested = depth > 0;
            frame.NestingDepth = depth;
            frame.Layout = ctx.Request.Layout ?? "smart";
            frame.FolderName = frame.IsNested ? "" : ctx.Request.FolderName ?? "";
            frame.OutputDir = frame.IsNested ? Path.GetDirectoryName(group.First) : ctx.Request.OutputDir;
            return frame;
        }

        private static bool DeleteRoot(ExtractionTaskContext ctx)
        {
            return ctx.Policy == SourcePolicy.Recycle || (ctx.Policy == SourcePolicy.IfPassword && ctx.Result.ExtractedPassword != "");
        }

        private static void FinalizeBatch(List<ExtractionTaskContext> batch, bool allowRecycle, Func<bool> cancel)
        {
            if (!allowRecycle || batch.Any(c => !c.Committed || c.Result.Errors.Count != 0 || c.Result.Skips.Count != 0
                || c.Result.Cancelled || c.Result.MojibakeSkippedCopy || c.Result.CopySkipped))
            {
                foreach (var ctx in batch) ctx.AddStep("批次未全部提交，保留源包、中间包和本地产物");
                return;
            }
            var plans = new List<KeyValuePair<ExtractionTaskContext, FileStamp>>();
            foreach (var ctx in batch)
            {
                var local = ctx.Request.CopyTo && ctx.Request.DelAfterCopy ? ctx.Copied : new List<FileStamp>();
                foreach (var item in ctx.Intermediate)
                    if (!local.Any(l => OutputCommit.Within(item.Path, l.Path))) plans.Add(new KeyValuePair<ExtractionTaskContext, FileStamp>(ctx, item));
                foreach (var item in local) plans.Add(new KeyValuePair<ExtractionTaskContext, FileStamp>(ctx, item));
            }
            foreach (var ctx in batch)
                if (DeleteRoot(ctx))
                {
                    if (!ctx.Root.SafeToRecycle) { ctx.Skip(ctx.Root.First, "无法确认分卷完整性，保留原件"); return; }
                    if (ctx.Root.IsVolume)
                    {
                        var selected = new HashSet<string>(ctx.Request.SelectedSources.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
                        selected.Add(Path.GetFullPath(ctx.Request.SourcePath));
                        if (ctx.Root.Members.Any(m => !selected.Contains(m.Path)))
                        {
                            ctx.Skip(ctx.Root.First, "未明确选择全部分卷，保留整组原件");
                            return;
                        }
                    }
                    foreach (var item in ctx.Root.Members) plans.Add(new KeyValuePair<ExtractionTaskContext, FileStamp>(ctx, item));
                }
            if (plans.Count == 0) return;
            foreach (var ctx in batch)
            {
                OutputCommit.Check(cancel);
                if ((ctx.Products.Count == 0 && !ctx.Result.EmptyExtraction) || !ctx.Products.All(p => p.Matches()) ||
                    !ctx.Root.Unchanged() ||
                    (ctx.Request.CopyTo && ctx.Result.Copies.Count != ctx.Copied.Count))
                {
                    ctx.AddFailure(ctx.Root.First, "产物或源文件已变化，保留原件");
                    return;
                }
                if (ctx.Request.CanRecycle != null && !ctx.Request.CanRecycle())
                {
                    ctx.Skip(ctx.Root.First, "回收授权已撤销，保留原件");
                    return;
                }
            }
            foreach (var plan in plans)
                if (!plan.Value.Matches()) { plan.Key.AddFailure(plan.Value.Path, "待回收文件已变化，保留原件"); return; }
            foreach (var plan in plans)
            {
                OutputCommit.Check(cancel);
                var ctx = plan.Key;
                var item = plan.Value;
                try
                {
                    if (ctx.Request.CanRecycle != null && !ctx.Request.CanRecycle())
                    {
                        ctx.Skip(item.Path, "回收授权已撤销，保留原件");
                        return;
                    }
                    if (!item.Matches()) throw new IOException("文件已变化");
                    OutputCommit.Check(cancel);
                    ctx.Recycle(item.Path);
                    ctx.AddStep("回收: " + item.Path);
                    if (!OutputCommit.Exists(item.Path))
                    {
                        ctx.DebugLog.Log("删除: " + item.Path, 1, 0, ctx.Clock.ElapsedMilliseconds);
                        if (ctx.Request.ShellNotify != null) ExplorerRefresh.NotifyDeleted(item.Path, ctx.Request.ShellNotify);
                        else ExplorerRefresh.NotifyDeleted(item.Path);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { ctx.AddFailure(item.Path, "回收失败：" + ex.Message); return; }
            }
        }

        public static ExtractionResult Copy(IEnumerable<string> sources, string outputDir, Func<bool> cancel = null)
        {
            return Copy(sources, outputDir, cancel, true, null);
        }

        public static ExtractionResult Copy(IEnumerable<string> sources, string outputDir, Func<bool> cancel,
            bool copyCancelCleanup, ArcFlow.Core.Config.ConfigSnapshot config = null,
            Action<int, string, string> shellNotify = null, Action<PipelineProgress> progress = null)
        {
            return TransferCore(sources, null, outputDir, cancel, LockName, null, null, copyCancelCleanup, config, shellNotify, progress);
        }

        public static ExtractionResult CommitPreview(string stagingDir, string outputDir, Func<bool> cancel = null)
        {
            if (String.IsNullOrWhiteSpace(stagingDir)) throw new ArgumentNullException("stagingDir");
            return Transfer(null, stagingDir, outputDir, cancel, LockName);
        }

        public static ExtractionResult CommitPreviewFile(string sourceFile, string outputDir, string targetName, Func<bool> cancel = null)
        {
            if (String.IsNullOrWhiteSpace(sourceFile)) throw new ArgumentNullException("sourceFile");
            if (!string.IsNullOrEmpty(targetName) && (targetName != Path.GetFileName(targetName)
                || targetName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !OutputRules.ValidOutputName(targetName)))
                throw new IOException("无效的输出文件名：" + targetName);
            return TransferCore(null, null, outputDir, cancel, LockName, sourceFile, targetName ?? "");
        }

        internal static ExtractionResult Transfer(IEnumerable<string> sources, string stagingDir, string outputDir, Func<bool> cancel, string lockName,
            bool copyCancelCleanup = true, ArcFlow.Core.Config.ConfigSnapshot config = null,
            Action<int, string, string> shellNotify = null)
        {
            return TransferCore(sources, stagingDir, outputDir, cancel, lockName, null, null,
                copyCancelCleanup, config, shellNotify);
        }

        private static ExtractionResult TransferCore(IEnumerable<string> sources, string stagingDir, string outputDir,
            Func<bool> cancel, string lockName, string singleSource, string targetName,
            bool copyCancelCleanup = true, ArcFlow.Core.Config.ConfigSnapshot config = null,
            Action<int, string, string> shellNotify = null, Action<PipelineProgress> progress = null)
        {
            var ctx = Start(new ExtractionRequest
            {
                OutputDir = outputDir, Cancel = cancel, CopyCancelCleanup = copyCancelCleanup, Config = config,
                ShellNotify = shellNotify, Progress = progress, ReportTransfers = progress != null
            });
            ctx.Result.Sources.Clear();
            try
            {
                using (var gate = new ExtractionLock(lockName))
                {
                    gate.Enter(false, ctx.IsCancelled);
                    if (stagingDir == null)
                    {
                        if (singleSource != null)
                        {
                            ctx.Check();
                            var source = Path.GetFullPath(singleSource);
                            if (!File.Exists(source)) throw new IOException("待提交文件不存在：" + source);
                            OutputCommit.CheckPath(source);
                            OutputCommit.CheckPath(outputDir);
                            Directory.CreateDirectory(outputDir);
                            var name = string.IsNullOrEmpty(targetName) ? Path.GetFileName(source) : targetName;
                            ctx.Result.Sources.Add(source);
                            var outcome = OutputCommit.Move(source, Path.Combine(outputDir, name), ctx.IsCancelled);
                            if (outcome.Kind == MoveKind.Failed || outcome.Kind == MoveKind.SamePath)
                                ctx.AddFailure(source, name + " / " + outcome.Reason);
                            else
                                ctx.AddOutput(outcome.Destination);
                        }
                        else
                        {
                            ctx.Result.Sources = sources.Select(p => Path.GetFullPath(p)).ToList();
                            ctx.CopyItems(ctx.Result.Sources, outputDir, true);
                        }
                    }
                    else
                    {
                        if (OutputCommit.Within(outputDir, stagingDir)) throw new IOException("预览目标位于暂存目录内");
                        OutputCommit.CheckPath(stagingDir);
                        OutputCommit.CheckTree(stagingDir, ctx.IsCancelled);
                        OutputCommit.CheckPath(outputDir);
                        Directory.CreateDirectory(outputDir);
                        ctx.Result.Sources.AddRange(Directory.GetFileSystemEntries(stagingDir));
                        ctx.MoveDirectOutputs(stagingDir, stagingDir, outputDir);
                    }
                    ctx.Check();
                    if (ctx.Result.Sources.Count == 0) ctx.AddFailure(outputDir, "没有可提交的项目");
                    ctx.Committed = ctx.Result.Outputs.Count == ctx.Result.Sources.Count;
                    if (ctx.Committed && stagingDir != null) ctx.RefreshDirectory(outputDir);
                }
            }
            catch (OperationCanceledException) { ctx.Cancelled = true; ctx.Skip(outputDir, "操作已取消"); }
            catch (Exception ex) { ctx.AddFailure(outputDir, ex.Message); }
            ctx.Finish();
            return ctx.Result;
        }
    }
}
