using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ArcFlow.Core.Cache;
using ArcFlow.Core.Config;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Execution
{
    internal sealed class PasswordProbeRequest
    {
        public string EngineLabel = "7-Zip";
        public string SevenZipExe = "";
        public string Archive = "";
        public string Options = "";
        public IList<string> Primary = new List<string>();
        public IList<string> Extra = new List<string>();
        // 目录名等非缓存候选：在密码库候选与字典候选之后按顺序尝试，不写入 ProbeCache。
        public IList<string> Tail = new List<string>();
        public EngineRun Run = SevenZipRunner.RunEngine;
        public Func<bool> Cancel;
        public Action<string> AddStep;
        public Action<PasswordProbeProgress> Progress;
        public int MaxThreads = 1;
        public ProbeCacheStore Cache;
        public bool UseProbeCache = true;
        public int MaxExtraCandidates = 2000000;
    }

    internal sealed class PasswordProbeProgress
    {
        public int Index;
        public int Total;
        public int Skipped;
        public string Engine = "";
    }

    internal sealed class PasswordProbeResult
    {
        public string Password = "";
        public bool Continue;
        public string Reason = "";
        public FailureKind Failure = FailureKind.None;
        public int Tried;
        public int Skipped;
        public bool Cancelled;
        public string Error = "";
    }

    /// <summary>
    /// 旧版 FindPasswordParallel / FindPasswordSerial 的迁移：
    /// 密码库候选优先按顺序全部试完，再按顺序并发试额外字典候选；并发数受 passProbe、
    /// passProbeThreads 限制（最多 16，默认 CPU-1 且不超过 8）。密码库候选永不被 ProbeCache 跳过，
    /// 字典候选失败写入 ProbeCache 以便续跑。日志/步骤/异常不包含明文密码。
    /// </summary>
    internal static class PasswordProbe
    {
        internal static int ProbeLimit(ConfigSnapshot config, bool serial)
        {
            if (serial) return 1;
            if (config == null) return 1;
            if (config.GetInt("passProbe", 1) == 0) return 1;
            var threads = config.GetInt("passProbeThreads", 0);
            if (threads > 0) return Math.Min(Math.Max(threads, 1), 16);
            var cores = Environment.ProcessorCount;
            cores = cores <= 2 ? cores : cores - 1;
            return Math.Min(Math.Max(1, cores), 8);
        }

        private sealed class ProbeState
        {
            public volatile bool Stop;
            public volatile bool Cancelled;
        }

        private sealed class JobSpec
        {
            public string Candidate = "";
            public string Hash = "";
            public bool IsDictionary;
            public int Ordinal;
        }

        private sealed class JobOutcome
        {
            public string Candidate = "";
            public string Hash = "";
            public bool IsDictionary;
            public int Ordinal;
            public bool Found;
            public bool Continue;
            public bool Cancelled;
            public string Reason = "";
            public FailureKind Failure = FailureKind.None;
            public string Error = "";
        }

        public static PasswordProbeResult Run(PasswordProbeRequest request)
        {
            var result = new PasswordProbeResult();
            if (request == null) return result;
            var primary = new List<string>();
            var extra = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var candidate in request.Primary ?? new List<string>())
            {
                if (string.IsNullOrEmpty(candidate) || !seen.Add(candidate)) continue;
                primary.Add(candidate);
            }
            var extraLimit = Math.Max(0, request.MaxExtraCandidates);
            var truncated = false;
            foreach (var candidate in request.Extra ?? new List<string>())
            {
                if (string.IsNullOrEmpty(candidate) || !seen.Add(candidate)) continue;
                if (extra.Count >= extraLimit) { truncated = true; break; }
                extra.Add(candidate);
            }
            if (truncated && request.AddStep != null)
                request.AddStep("密码/字典文件超过 " + extraLimit + " 条，只取前 " + extraLimit + " 条");

            var primaryJobs = new List<JobSpec>();
            for (var i = 0; i < primary.Count; i++)
                primaryJobs.Add(new JobSpec
                {
                    Candidate = primary[i], Hash = ProbeCacheStore.Hash64(primary[i]),
                    IsDictionary = false, Ordinal = i + 1
                });

            var tailJobs = new List<JobSpec>();
            var tailOrdinal = primaryJobs.Count + extra.Count;
            foreach (var candidate in request.Tail ?? new List<string>())
            {
                if (string.IsNullOrEmpty(candidate) || !seen.Add(candidate)) continue;
                tailOrdinal++;
                tailJobs.Add(new JobSpec
                {
                    Candidate = candidate, Hash = ProbeCacheStore.Hash64(candidate),
                    IsDictionary = false, Ordinal = tailOrdinal
                });
            }
            var total = primaryJobs.Count + extra.Count + tailJobs.Count;
            var skipped = 0;
            ProbeCacheData cache = null;
            if (request.UseProbeCache && extra.Count > 0)
            {
                try
                {
                    var store = request.Cache ?? new ProbeCacheStore();
                    cache = store.Open(ProbeCacheStore.ArchiveKey(request.Archive), primaryJobs.Count + extra.Count);
                }
                catch { cache = null; }
            }
            result.Skipped = skipped;
            if (total == 0)
            {
                if (cache != null) { try { ProbeCacheStore.Flush(cache); } catch { } }
                return result;
            }

            var state = new ProbeState();
            var completed = 0;
            var pendingCache = 0;
            var lastFlush = Environment.TickCount;
            var lastError = "";
            var faulted = false;
            var limit = Math.Max(1, Math.Min(request.MaxThreads, Math.Max(1, total)));
            var primaryIndex = 0;
            var extraIndex = 0;
            var extraDone = extra.Count == 0;
            var tailIndex = 0;
            Func<JobSpec> nextExtra = () =>
            {
                while (extraIndex < extra.Count)
                {
                    var candidate = extra[extraIndex++];
                    var hash = ProbeCacheStore.Hash64(candidate);
                    if (cache != null && ProbeCacheStore.Has(cache, hash))
                    {
                        skipped++;
                        continue;
                    }
                    return new JobSpec
                    {
                        Candidate = candidate, Hash = hash, IsDictionary = true,
                        Ordinal = primaryJobs.Count + extraIndex
                    };
                }
                return null;
            };
            var active = new List<ActiveJob>();
            try
            {
                while (true)
                {
                    if (state.Cancelled || (request.Cancel != null && request.Cancel()))
                    {
                        state.Cancelled = true;
                        state.Stop = true;
                        break;
                    }
                    if (state.Stop) break;

                    if (primaryIndex < primaryJobs.Count)
                    {
                        while (active.Count < limit && primaryIndex < primaryJobs.Count)
                            StartJob(request, state, primaryJobs[primaryIndex++], active);
                    }
                    else if (active.Count == 0 && !extraDone)
                    {
                        while (active.Count < limit)
                        {
                            var job = nextExtra();
                            if (job == null) { extraDone = true; break; }
                            StartJob(request, state, job, active);
                        }
                    }
                    else if (active.Count == 0 && extraDone && tailIndex < tailJobs.Count)
                    {
                        while (active.Count < limit && tailIndex < tailJobs.Count)
                            StartJob(request, state, tailJobs[tailIndex++], active);
                    }

                    if (active.Count == 0)
                    {
                        if (primaryIndex >= primaryJobs.Count && extraDone && tailIndex >= tailJobs.Count) break;
                        continue;
                    }

                    var tasks = active.Select(a => a.Task).ToArray();
                    Task.WaitAny(tasks, 50);
                    for (var i = 0; i < active.Count;)
                    {
                        if (!active[i].Task.IsCompleted) { i++; continue; }
                        var item = active[i];
                        active.RemoveAt(i);
                        var outcome = CompleteJob(request, item, cache, ref pendingCache, ref lastFlush);
                        if (outcome == null) { faulted = true; continue; }
                        if (outcome.Cancelled) { state.Cancelled = true; state.Stop = true; continue; }
                        completed++;
                        ReportProgress(request, completed + skipped, total, skipped);
                        if (outcome.Found)
                        {
                            result.Password = outcome.Candidate;
                            result.Failure = FailureKind.None;
                            result.Reason = "";
                            state.Stop = true;
                        }
                        else if (outcome.Continue)
                        {
                            result.Continue = true;
                            result.Reason = outcome.Reason;
                            result.Failure = outcome.Failure;
                            state.Stop = true;
                        }
                        else if (outcome.Error != "" && lastError == "")
                            lastError = outcome.Error;
                        if (!result.Continue && result.Reason == "" && outcome.Reason != "" && result.Password == "")
                        {
                            // 保留最后/最有意义的失败归类；循环结束时统一补默认密码错误原因。
                            if (result.Failure == FailureKind.None || outcome.Failure == FailureKind.Crc
                                || outcome.Failure == FailureKind.Truncated || outcome.Failure == FailureKind.Permission)
                            {
                                result.Reason = outcome.Reason;
                                result.Failure = outcome.Failure;
                            }
                        }
                        if (state.Stop) break;
                    }
                }
            }
            catch (Exception ex)
            {
                faulted = true;
                if (!string.IsNullOrEmpty(ex.Message) && request.AddStep != null)
                    request.AddStep("并发解密失败，改为逐个测试：" + ex.Message);
            }
            finally
            {
                state.Stop = true;
                try
                {
                    var remaining = active.Select(a => a.Task).ToArray();
                    if (remaining.Length > 0) Task.WaitAll(remaining);
                }
                catch { }
                try
                {
                    if (cache != null)
                    {
                        if (result.Password != "" || result.Continue || state.Cancelled)
                            ProbeCacheStore.Delete(cache);
                        else
                            ProbeCacheStore.Flush(cache);
                    }
                }
                catch { }
            }

            result.Tried = completed;
            result.Skipped = skipped;
            if (skipped > 0 && request.AddStep != null)
                request.AddStep("密码续跑: 跳过 " + skipped + " 个试过的密码");
            if (state.Cancelled || (request.Cancel != null && request.Cancel()))
            {
                result.Cancelled = true;
                result.Password = "";
                return result;
            }
            if (faulted && result.Password == "" && !result.Continue)
            {
                var serialJobs = new List<JobSpec>(primaryJobs);
                serialJobs.AddRange(tailJobs);
                var serial = RunSerial(request, serialJobs, state);
                serial.Skipped = skipped;
                return serial;
            }
            if (result.Password == "")
            {
                if (!result.Continue)
                {
                    if (result.Reason == "")
                    {
                        if (lastError != "")
                        {
                            result.Error = lastError;
                            result.Reason = lastError;
                            result.Failure = FailureKind.Other;
                        }
                        else
                        {
                            result.Reason = FailureClassifier.WrongPasswordReason;
                            result.Failure = FailureKind.WrongPassword;
                        }
                    }
                }
            }
            return result;
        }

        private sealed class ActiveJob
        {
            public JobSpec Spec;
            public Task<JobOutcome> Task;
        }

        private static void StartJob(PasswordProbeRequest request, ProbeState state, JobSpec spec, List<ActiveJob> active)
        {
            var args = "t -y" + (request.Options ?? "") + " "
                + PathUtil.QuoteArg("-p" + spec.Candidate) + " " + PathUtil.QuoteArg(request.Archive);
            var task = new Task<JobOutcome>(() =>
            {
                SevenZipRunResult run;
                try
                {
                    using (Tasks.TaskPause.Participants(1))
                    {
                        run = request.Run(request.SevenZipExe, args, () =>
                        {
                            if (request.Cancel != null && request.Cancel()) { state.Cancelled = true; return true; }
                            return state.Stop;
                        });
                    }
                }
                catch (Exception ex)
                {
                    return new JobOutcome
                    {
                        Candidate = spec.Candidate, Hash = spec.Hash, IsDictionary = spec.IsDictionary,
                        Ordinal = spec.Ordinal, Error = "无法启动密码测试引擎：" + ex.Message
                    };
                }
                return Evaluate(spec, run, state);
            }, TaskCreationOptions.LongRunning);
            task.Start();
            active.Add(new ActiveJob { Spec = spec, Task = task });
        }

        private static JobOutcome CompleteJob(PasswordProbeRequest request, ActiveJob item,
            ProbeCacheData cache, ref int pendingCache, ref int lastFlush)
        {
            JobOutcome outcome;
            if (item.Task.IsFaulted || item.Task.IsCanceled)
            {
                outcome = new JobOutcome
                {
                    Candidate = item.Spec.Candidate, Hash = item.Spec.Hash, IsDictionary = item.Spec.IsDictionary,
                    Ordinal = item.Spec.Ordinal, Error = "密码测试任务异常"
                };
            }
            else outcome = item.Task.Result;
            if (outcome.Cancelled) return outcome;
            if (!outcome.Found && !outcome.Continue && outcome.IsDictionary && cache != null)
            {
                ProbeCacheStore.Add(cache, outcome.Hash);
                pendingCache++;
                if (pendingCache >= 200 || (Environment.TickCount - lastFlush) > 3000)
                {
                    ProbeCacheStore.Flush(cache);
                    pendingCache = 0;
                    lastFlush = Environment.TickCount;
                }
            }
            return outcome;
        }

        private static JobOutcome Evaluate(JobSpec spec, SevenZipRunResult run, ProbeState state)
        {
            var outcome = new JobOutcome
            {
                Candidate = spec.Candidate, Hash = spec.Hash, IsDictionary = spec.IsDictionary, Ordinal = spec.Ordinal
            };
            if (run == null)
            {
                outcome.Error = "密码测试引擎没有返回结果";
                return outcome;
            }
            if (run.Cancelled)
            {
                outcome.Cancelled = state.Cancelled;
                return outcome;
            }
            var text = (run.Output ?? "") + "\n" + (run.Diagnostics ?? "");
            if (!run.Started)
            {
                outcome.Error = "无法启动密码测试引擎" + (string.IsNullOrEmpty(run.Error) ? "" : "：" + run.Error);
                return outcome;
            }
            if (run.Error != "" && run.ExitCode < 0)
            {
                outcome.Error = "密码测试引擎失败：" + run.Error;
                return outcome;
            }
            if (run.ExitCode == 0 || (run.ExitCode == 1 && Regex.IsMatch(text, "(?i)Everything is Ok")))
            {
                outcome.Found = true;
                return outcome;
            }
            string reason;
            var kind = FailureClassifier.ClassifyText(text, out reason);
            if (kind == FailureKind.None && Regex.IsMatch(text, "(?i)cannot open|cannot open encrypted|unsupported"))
            {
                kind = FailureKind.UnsupportedFormat;
                reason = FailureClassifier.UnsupportedReason;
            }
            if (kind == FailureKind.WrongPassword || kind == FailureKind.Truncated
                || kind == FailureKind.UnsupportedFormat || kind == FailureKind.Crc || kind == FailureKind.Permission)
            {
                outcome.Reason = reason;
                outcome.Failure = kind;
                outcome.Continue = kind == FailureKind.Truncated || (kind == FailureKind.UnsupportedFormat
                    && Regex.IsMatch(text, "(?i)cannot open the file as archive|can not open the file as archive|cannot open encrypted archive"));
            }
            return outcome;
        }

        private static void ReportProgress(PasswordProbeRequest request, int index, int total, int skipped)
        {
            if (request.Progress == null) return;
            try
            {
                request.Progress(new PasswordProbeProgress
                {
                    Index = Math.Min(index, total), Total = total, Skipped = skipped, Engine = request.EngineLabel
                });
            }
            catch { }
        }

        private static PasswordProbeResult RunSerial(PasswordProbeRequest request, List<JobSpec> primary, ProbeState prior)
        {
            var result = new PasswordProbeResult();
            var state = new ProbeState();
            var completed = 0;
            var lastError = "";
            foreach (var spec in primary)
            {
                if (state.Cancelled || (request.Cancel != null && request.Cancel()))
                {
                    result.Cancelled = true;
                    return result;
                }
                var args = "t -y" + (request.Options ?? "") + " "
                    + PathUtil.QuoteArg("-p" + spec.Candidate) + " " + PathUtil.QuoteArg(request.Archive);
                SevenZipRunResult run;
                try
                {
                    run = request.Run(request.SevenZipExe, args, () =>
                    {
                        if (request.Cancel != null && request.Cancel()) { state.Cancelled = true; return true; }
                        return state.Stop;
                    });
                }
                catch (Exception ex)
                {
                    lastError = "无法启动密码测试引擎：" + ex.Message;
                    break;
                }
                var outcome = Evaluate(spec, run, state);
                if (outcome.Cancelled)
                {
                    result.Cancelled = true;
                    return result;
                }
                completed++;
                ReportProgress(request, completed, Math.Max(completed, primary.Count), 0);
                if (outcome.Found) { result.Password = outcome.Candidate; return result; }
                if (outcome.Continue)
                {
                    result.Continue = true;
                    result.Reason = outcome.Reason;
                    result.Failure = outcome.Failure;
                    return result;
                }
                if (outcome.Reason != "" && (result.Reason == "" || outcome.Failure == FailureKind.Crc))
                {
                    result.Reason = outcome.Reason;
                    result.Failure = outcome.Failure;
                }
                if (outcome.Error != "" && lastError == "") lastError = outcome.Error;
            }
            result.Tried = completed;
            if (result.Password == "" && !result.Continue)
            {
                if (result.Reason == "")
                {
                    if (lastError != "") { result.Error = lastError; result.Reason = lastError; result.Failure = FailureKind.Other; }
                    else { result.Reason = FailureClassifier.WrongPasswordReason; result.Failure = FailureKind.WrongPassword; }
                }
            }
            return result;
        }
    }
}
