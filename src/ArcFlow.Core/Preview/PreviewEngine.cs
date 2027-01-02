using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Cache;
using ArcFlow.Core.Config;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Preview
{
    public sealed class PreviewPasswordReport
    {
        public string Scope = "outer";
        public string Target = "";
        // matched / missed / cancelled / timeout / none / unknown / not-needed
        public string Outcome = "";
        // disabled / locked / unreadable / empty
        public string Issue = "";
        public int Tried;
        public int Total;
        public string Source = "";
    }

    public sealed class PreviewPasswordEvent
    {
        // trying / unlocking / matched
        public string Kind = "";
        public string Scope = "outer";
        public string Target = "";
        public int Index;
        public int Total;
        public string Password = "";
        public string Source = "";
    }

    public sealed class PreviewEngine : IDisposable
    {
        private sealed class PasswordCandidate
        {
            public string Value = "";
            public string Source = "";
        }

        private readonly ConfigSnapshot config;
        private readonly string exe;
        private readonly int codePage;
        private readonly Func<bool> cancel;
        public int ExtractionCodePage { get; private set; }
        private readonly string commandPassword;
        private PasswordSession passwords;
        private VaultCredential vaultCredential;
        private bool vaultUnlockAttempted;
        private volatile bool passwordCancelRequested;
        private readonly PreviewListingCache cache;
        private readonly PreviewProjectionOptions projection;
        private readonly Dictionary<string, ArchiveListing> listings = new Dictionary<string, ArchiveListing>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> verified = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> verifiedSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<PasswordCandidate> manualCandidates = new List<PasswordCandidate>();
        private readonly Dictionary<string, List<string>> volumeCache = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        private string lastFoundPassword = "", lastFoundSource = "", lastFoundScope = "";
        private SourceGroup root;
        public readonly PreviewBudget Budget;
        public readonly PreviewWorkspace Workspace;
        public string Archive { get { return root.First; } }
        public Func<VaultUnlockRequest, VaultCredential> VaultUnlock;
        public Action<PreviewPasswordEvent> PasswordEvent;
        public readonly Tasks.TaskPause PasswordPause = new Tasks.TaskPause();
        public Action<bool> PasswordPauseChanged;
        public PreviewPasswordReport LastPassword { get; private set; }

        public PreviewEngine(ConfigSnapshot config, string password, int codePage, Func<bool> cancel,
            string tempDir, string cacheDir = null, PreviewProjectionOptions projection = null)
        {
            this.config = config;
            this.codePage = codePage;
            this.cancel = cancel;
            this.projection = projection ?? new PreviewProjectionOptions(config);
            commandPassword = password ?? "";
            // 统一凭据入口：restart 模式自动复用本登录会话记住的解锁凭据。
            passwords = PasswordSession.Create(config, commandPassword, null);
            vaultCredential = passwords.Credential;
            exe = Path.Combine(config.ResolvePath("zipDir"), "7z.exe");
            Workspace = new PreviewWorkspace(tempDir);
            Budget = new PreviewBudget(config);
            cache = new PreviewListingCache(config, codePage, cacheDir);
            LastPassword = new PreviewPasswordReport();
        }

        public void Dispose()
        {
            passwords = null;
            verified.Clear();
            listings.Clear();
            Workspace.Dispose();
        }

        public void CheckSource()
        {
            OutputCommit.Check(cancel);
            if (root == null || !root.Unchanged()) throw new IOException("源包已发生变化，请重新预览。");
        }

        internal IEnumerable<string> Candidates(string path)
        {
            foreach (var candidate in CandidateList(path))
                yield return candidate.Value;
        }

        internal void Record(string path, string password)
        {
            verified[path] = password;
            if (!verifiedSources.ContainsKey(path))
                verifiedSources[path] = "library";
            if (passwords != null) passwords.RecordSuccess(password);
        }

        private List<PasswordCandidate> CandidateList(string path)
        {
            var list = new List<PasswordCandidate>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            Action<string, string> add = (value, source) =>
            {
                if (string.IsNullOrEmpty(value) || !seen.Add(value)) return;
                list.Add(new PasswordCandidate { Value = value, Source = source ?? "" });
            };
            string first;
            if (verified.TryGetValue(path ?? "", out first))
            {
                string source;
                verifiedSources.TryGetValue(path ?? "", out source);
                add(first, string.IsNullOrEmpty(source) ? "library" : source);
            }
            foreach (var manual in manualCandidates)
                add(manual.Value, manual.Source);
            if (passwords != null)
            {
                // 刚在本次预览验证过的密码优先（对齐旧版 recentPasswords 的 previous 来源）。
                for (var i = passwords.Used.Count - 1; i >= 0; i--)
                    add(passwords.Used[i], "previous");
                foreach (var value in passwords.Candidates)
                {
                    var source = passwords.SourceOf(value);
                    add(value, string.IsNullOrEmpty(source) ? "library" : source);
                }
            }
            return list;
        }

        // 手动输入的密码（外层解锁或内层/内藏重试）只保存在本次预览会话内，
        // 不上报日志/配置，并优先于密码库候选尝试。
        public void AddManualPassword(string password)
        {
            if (string.IsNullOrEmpty(password)) return;
            manualCandidates.RemoveAll(c => c.Value == password);
            manualCandidates.Insert(0, new PasswordCandidate { Value = password, Source = "user" });
        }

        // 供预览宿主在展开内层/内藏后显示节点密码标签；明文只留在内存中。
        public string VerifiedPassword(string path)
        {
            string value;
            return path != null && verified.TryGetValue(path, out value) ? value ?? "" : "";
        }

        public void CancelPasswords()
        {
            passwordCancelRequested = true;
            PasswordPause.Requested = false;
        }

        private void RaisePassword(PreviewPasswordEvent value)
        {
            var handler = PasswordEvent;
            if (handler == null || value == null) return;
            try { handler(value); }
            catch { }
        }

        private bool EnsureVaultCredential(string path, string scope)
        {
            if (passwords == null || passwords.Issue != "密码库已锁定，无可用密码" || VaultUnlock == null || vaultUnlockAttempted)
                return false;
            vaultUnlockAttempted = true;
            RaisePassword(new PreviewPasswordEvent { Kind = "unlocking", Scope = scope, Target = path });
            VaultCredential credential;
            try { credential = PasswordVaultAccess.Resolve(config, VaultUnlock, path, true); }
            catch { credential = null; }
            if (credential == null) return false;
            var rebuilt = PasswordSession.Create(config, commandPassword, credential);
            if (!rebuilt.VaultProtected || rebuilt.Credential == null || rebuilt.Issue == "密码库已锁定，无可用密码")
                return false;
            vaultCredential = credential;
            passwords = rebuilt;
            return true;
        }

        private void RecordFound(string path, string password, string source, string scope, PreviewPasswordReport report)
        {
            Record(path, password);
            if (!string.IsNullOrEmpty(source)) verifiedSources[path] = source;
            if (source == "previous" && password == lastFoundPassword && lastFoundSource != "")
                source = lastFoundSource;
            var changed = lastFoundPassword != password || lastFoundSource != (source ?? "")
                || lastFoundScope != (scope ?? "");
            lastFoundPassword = password;
            lastFoundSource = source ?? "";
            lastFoundScope = scope ?? "";
            if (!changed) return;
            RaisePassword(new PreviewPasswordEvent
            {
                Kind = "matched", Scope = scope ?? "", Target = path ?? "", Password = password,
                Source = source ?? "", Index = report == null ? 0 : report.Tried,
                Total = report == null ? 0 : report.Total
            });
        }

        private bool Authorize(string path, bool automatic, string scope, Func<string, Func<bool>, bool> attempt,
            string onlyPassword = null)
        {
            var report = new PreviewPasswordReport { Scope = scope ?? "", Target = path ?? "" };
            LastPassword = report;
            var tried = new HashSet<string>(StringComparer.Ordinal);
            var prompted = false;
            var probeEnabled = config == null || config.GetBool("passProbeEnabled", true);
            while (true)
            {
                var list = onlyPassword != null
                    ? new List<PasswordCandidate> { new PasswordCandidate { Value = onlyPassword, Source = "user" } }
                    : CandidateList(path);
                report.Total = Math.Max(report.Total, list.Count);
                foreach (var candidate in list)
                {
                    if (string.IsNullOrEmpty(candidate.Value) || !tried.Add(candidate.Value)) continue;
                    OutputCommit.Check(cancel);
                    if (passwordCancelRequested)
                    {
                        report.Outcome = "cancelled";
                        report.Tried = tried.Count - 1;
                        return false;
                    }
                    if (automatic && Budget.PasswordTime <= TimeSpan.Zero)
                    {
                        report.Outcome = "timeout";
                        report.Tried = tried.Count - 1;
                        return false;
                    }
                    report.Tried = tried.Count;
                    report.Total = Math.Max(report.Total, report.Tried);
                    var watch = Stopwatch.StartNew();
                    Func<bool> interrupted = () => (cancel != null && cancel()) || passwordCancelRequested;
                    Func<bool> stop = () => PasswordPause.Check(interrupted, watch, PasswordPauseChanged)
                        || (automatic && watch.Elapsed >= Budget.PasswordTime);
                    if (stop())
                    {
                        report.Outcome = passwordCancelRequested ? "cancelled" : "timeout";
                        return false;
                    }
                    RaisePassword(new PreviewPasswordEvent
                    {
                        Kind = "trying", Scope = scope ?? "", Target = path ?? "",
                        Index = report.Tried, Total = report.Total, Source = candidate.Source
                    });
                    try
                    {
                        var matched = attempt(candidate.Value, stop);
                        if (PasswordPause.Check(interrupted, watch, PasswordPauseChanged))
                            throw new OperationCanceledException();
                        if (matched)
                        {
                            report.Outcome = "matched";
                            report.Source = candidate.Source;
                            RecordFound(path, candidate.Value, candidate.Source, scope, report);
                            return true;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        if (cancel != null && cancel()) throw;
                        report.Outcome = passwordCancelRequested ? "cancelled" : "missed";
                        return false;
                    }
                    finally
                    {
                        if (automatic) Budget.Charge(watch.Elapsed);
                    }
                    if (cancel != null && cancel()) throw new OperationCanceledException();
                    if (passwordCancelRequested)
                    {
                        report.Outcome = "cancelled";
                        return false;
                    }
                    if (automatic && Budget.PasswordTime <= TimeSpan.Zero)
                    {
                        report.Outcome = "timeout";
                        return false;
                    }
                }
                if (passwordCancelRequested)
                {
                    report.Outcome = "cancelled";
                    return false;
                }
                if (automatic && Budget.PasswordTime <= TimeSpan.Zero)
                {
                    report.Outcome = "timeout";
                    return false;
                }
                if (onlyPassword == null && !prompted && passwords != null
                    && passwords.Issue == "密码库已锁定，无可用密码")
                {
                    prompted = true;
                    if (EnsureVaultCredential(path, scope)) continue;
                }
                if (report.Tried == 0)
                {
                    if (!probeEnabled) report.Issue = "disabled";
                    else if (passwords != null && passwords.Issue == "密码库已锁定，无可用密码") report.Issue = "locked";
                    else if (passwords != null && passwords.LibraryStatus == "unreadable") report.Issue = "unreadable";
                    else report.Issue = "empty";
                    report.Outcome = "none";
                }
                else
                {
                    report.Outcome = "missed";
                }
                return false;
            }
        }

        private ArchiveListing RunNative(string path, string password, Func<bool> stop,
            string destination = null, ICollection<string> selected = null, bool test = false, int nativeCodePage = -1)
        {
            List<string> volumes;
            if (!volumeCache.TryGetValue(path ?? "", out volumes))
            {
                volumes = PreviewNativeArchive.VolumeFiles(path ?? "");
                volumeCache[path ?? ""] = volumes;
            }
            return PreviewNativeArchive.Run(exe, path, password, nativeCodePage >= 0 ? nativeCodePage : codePage,
                stop, destination, selected, test,
                volumes != null && volumes.Count > 1 ? volumes : null);
        }

        private static ArchiveListEntry ContentVerifyTarget(ArchiveListing listing)
        {
            if (listing == null || listing.Entries == null) return null;
            var files = listing.Entries.Where(e => !e.Folder && !string.IsNullOrEmpty(e.Path)
                && PreviewTree.SafeEntry(e.Path) && e.Size >= 0).ToList();
            if (files.Count == 0) return null;
            var encrypted = files.Where(e => e.Encrypted).ToList();
            if (encrypted.Count == 0) return null;
            return encrypted.OrderBy(e => e.Size).First();
        }

        public ArchiveListing Load(string path, bool nested, bool automatic, string scope = null, string onlyPassword = null)
        {
            passwordCancelRequested = false;
            OutputCommit.Check(cancel);
            if (!nested)
            {
                root = new SourceGroup(path);
                if (root.Failure != null) throw new IOException(root.Failure);
                path = root.First;
            }
            if (scope == null) scope = nested ? "inner" : "outer";
            LastPassword = new PreviewPasswordReport { Scope = scope, Outcome = "not-needed" };
            var listing = cache.Read(path, nested, delegate
            {
                // Only an anonymous probe can reach V's command-line reader.
                var result = ArchiveListService.List(path, null, exe, 0, codePage);
                OutputCommit.Check(cancel);
                if (result.Listing != null && result.Listing.Readable && !result.Listing.Locked)
                {
                    var readable = result.Listing;
                    if (readable.Encrypted)
                    {
                        // 加密内容但目录可读：自动用统一候选验证密码，命中后显示密码标签/来源。
                        var target = ContentVerifyTarget(readable);
                        if (target != null)
                        {
                            Authorize(path, automatic, scope, (password, stop) =>
                            {
                                return RunNative(path, password, stop, null, new[] { target.Path }, true) != null;
                            }, onlyPassword);
                        }
                        else
                        {
                            LastPassword = new PreviewPasswordReport { Scope = scope, Outcome = "unknown" };
                        }
                    }
                    return readable;
                }
                if (!result.Issues.Any(i => (i.Message ?? "").Contains("密码") || (i.Message ?? "").Contains("加密")))
                {
                    if (nested || !root.IsVolume)
                    {
                        var tail = ReadZipTail(path);
                        if (tail != null) return tail;
                    }
                    throw new IOException("无法读取压缩包目录，请检查引擎及分卷。");
                }
                ArchiveListing unlocked = null;
                Authorize(path, automatic, scope, (password, stop) =>
                {
                    unlocked = RunNative(path, password, stop);
                    return unlocked != null;
                }, onlyPassword);
                return unlocked;
            }, cancel);
            if (!nested) CheckSource();
            if (!nested) ExtractionCodePage = ListingCodePage(listing);
            if (listing != null) listings[path] = listing;
            return listing;
        }

        private ArchiveListing ReadZipTail(string path)
        {
            var info = EmbeddedArchive.ZipTailInfoFile(path);
            if (info == null || info.ZipStart <= 0 || info.Disk != 0 || info.CdDisk != 0 ||
                info.EntDisk != info.EntTotal || info.EocdEnd != new FileInfo(path).Length) return null;
            var tail = ZipProbe.ParseZipTail(path, codePage, cancel);
            if (tail == null) return null;
            var result = new ArchiveListing { Archive = path, Readable = true, ZipPrefix = info.ZipStart,
                Encrypted = tail.Encrypted, TotalEntries = tail.Entries.Count, ReturnedEntries = tail.Entries.Count };
            foreach (var item in tail.Entries)
            {
                OutputCommit.Check(cancel);
                if (item.Folder) result.Folders++;
                else { result.Files++; result.Bytes = checked(result.Bytes + item.Size); }
                result.Entries.Add(new ArchiveListEntry { Path = item.Path.Replace('/', '\\'), Folder = item.Folder,
                    Size = item.Size, Encrypted = item.Encrypted });
            }
            return result;
        }

        private int ListingCodePage(ArchiveListing listing)
        {
            int detected;
            return codePage == 0 && listing != null && Int32.TryParse(listing.DetectedCodePage, out detected)
                && detected > 0 && detected <= 65535 ? detected : codePage;
        }

        // A fresh reservation for every attempt prevents failed output or an old
        // password attempt from being published by a later successful attempt.
        public string Stage(string archive, ICollection<string> entries, bool automatic, string scope = null)
        {
            passwordCancelRequested = false;
            OutputCommit.Check(cancel);
            ArchiveListing listing;
            if (!listings.TryGetValue(archive, out listing) || entries.Count == 0 ||
                entries.Any(e => !PreviewTree.SafeEntry(e))) throw new InvalidOperationException("无效的预览选择。");
            var selected = new HashSet<string>(entries, StringComparer.Ordinal);
            var matches = listing.Entries.Where(e => !e.Folder && selected.Contains(e.Path.Replace('/', '\\'))).ToList();
            if (matches.Count != entries.Count || matches.Select(e => e.Path.Replace('/', '\\')).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Count)
                throw new InvalidOperationException("条目缺失或名称重复，无法安全提取。");
            bool encrypted = listing.Encrypted || matches.Any(e => e.Encrypted);
            var entryCodePage = ListingCodePage(listing);
            string stage = null;
            try
            {
                if (encrypted)
                {
                    var known = VerifiedPassword(archive);
                    var extracted = false;
                    if (!string.IsNullOrEmpty(known))
                    {
                        Workspace.Release(stage);
                        stage = Workspace.Create();
                        extracted = RunNative(archive, known, cancel, stage, selected, false, entryCodePage) != null;
                        if (!extracted)
                        {
                            OutputCommit.Check(cancel);
                            Workspace.Release(stage);
                            stage = null;
                            verified.Remove(archive);
                            verifiedSources.Remove(archive);
                        }
                    }
                    if (!extracted)
                    {
                        if (scope == null)
                            scope = root != null && String.Equals(archive, root.First, StringComparison.OrdinalIgnoreCase)
                                ? "outer" : "inner";
                        if (!Authorize(archive, automatic, scope, (password, stop) =>
                        {
                            Workspace.Release(stage);
                            stage = Workspace.Create();
                            return RunNative(archive, password, stop, stage, selected, false, entryCodePage) != null;
                        })) throw new InvalidOperationException("无法解密所选条目，请重新输入密码。");
                    }
                }
                else
                {
                    stage = Workspace.Create();
                    // Large carrier prefixes exceed 7-Zip's default signature search range.
                    var zip = listing.ZipPrefix > 0 ? " -tzip:s" + listing.ZipPrefix.ToString(CultureInfo.InvariantCulture) : "";
                    var args = "x -y -aou -spd" + zip + (entryCodePage > 0 ? " -mcp=" + entryCodePage : "") +
                        " -o" + PathUtil.QuoteArg(stage) + " -- " + PathUtil.QuoteArg(archive);
                    foreach (var entry in entries) args += " " + PathUtil.QuoteArg(entry);
                    if (args.Length > 32000) throw new InvalidOperationException("选择的条目过多，请分批提取。");
                    var run = new SevenZipRunner().Run(exe, args, true, null, cancel);
                    OutputCommit.Check(cancel);
                    if (SevenZipRunner.Classify(run) != AttemptKind.Succeeded)
                        throw new IOException("7-Zip 无法提取所选条目。");
                }
                OutputCommit.CheckTree(stage, cancel);
                var files = Directory.GetFiles(stage, "*", SearchOption.AllDirectories);
                if (files.Length != entries.Count || entries.Any(e => !File.Exists(Path.Combine(stage, e))))
                    throw new IOException("暂存内容与选择的条目不符。");
                return stage;
            }
            catch { Workspace.Release(stage); throw; }
        }

        public ExtractionResult Commit(string archive, ICollection<string> entries, string output, bool flatten, string outputName = null)
        {
            CheckSource();
            string stage = Stage(archive, entries, false);
            try
            {
                var publish = stage;
                if (flatten)
                {
                    string source = Path.Combine(stage, entries.Single());
                    if (!string.IsNullOrEmpty(outputName) && PreviewTree.SafeEntry(outputName)
                        && outputName == Path.GetFileName(outputName))
                    {
                        CheckSource();
                        return ExtractionService.CommitPreviewFile(source, output, outputName, cancel);
                    }
                    publish = Path.GetDirectoryName(source);
                }
                CheckSource();
                return ExtractionService.CommitPreview(publish, output, cancel);
            }
            finally { Workspace.Release(stage); }
        }

        internal ExtractionRequest Request(string output)
        {
            return new ExtractionRequest {
                Config = config, SourcePath = Archive, OutputDir = output, SevenZipExe = exe,
                Layout = projection.EffectiveLayout, FolderName = projection.FolderName ?? "",
                Nesting = config.GetBool("nesting"), NestingMuilt = config.GetBool("nestingMuilt"),
                DeleteIntermediate = false, DelSource = false, DelWhenHasPass = false, DelAfterCopy = false,
                CopyTo = config.GetBool("copyTo"), CopyToDir = config.ResolvePath("copyToDir"),
                CopyCancelCleanup = config.GetBool("copyCancelCleanup", true),
                MojibakeFix = config.GetBool("mojibakeFix", true), FallbackMode = "off",
                RulesOn = projection.RulesOn, Excludes = new List<string>(projection.Excludes ?? new List<string>()),
                RenameExt = new Dictionary<string, string>(projection.RenameExt ?? new Dictionary<string, string>(), StringComparer.Ordinal),
                MojibakeExe = config.ResolvePath("mojibakeExe"),
                SuccessPercent = config.GetInt("successPercent", 90),
                ResultNotify = config.GetBool("resultNotify", true),
                OpenFolderAfter = config.GetBool("openFolderAfter", false),
                Password = Candidates(Archive).FirstOrDefault() ?? "",
                Credential = vaultCredential ?? (passwords == null ? null : passwords.Credential),
                CodePage = ExtractionCodePage == 0 ? "" : ExtractionCodePage.ToString(CultureInfo.InvariantCulture), Cancel = cancel
            };
        }

        public ExtractionResult Smart(string output)
        {
            CheckSource();
            var result = ExtractionService.ExtractBatch(new[] { Request(output) }, false,
                delegate { throw new InvalidOperationException(); }, RunSmart, ExtractionService.LockName)[0];
            result.ExtractedPassword = "";
            return result;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CommandLineToArgvW(string args, out int count);
        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr value);

        // X's EngineRun is an in-memory command contract. Intercept authenticated
        // attempts before process creation, including nested frames and precheck.
        // Reject unknown verbs, fallback engines and unsupported credential forms.
        private SevenZipRunResult RunSmart(string tool, string args, Func<bool> stop)
        {
            OutputCommit.Check(stop);
            var failure = new SevenZipRunResult { Started = true, ExitCode = 2 };
            if (tool != exe || args.IndexOf('\0') >= 0) return failure;
            int count;
            var argv = CommandLineToArgvW(args, out count);
            if (argv == IntPtr.Zero) return failure;
            try
            {
                var parts = new List<string>();
                for (int i = 0; i < count; i++)
                    parts.Add(Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)));
                if (count < 2 || (parts[0] != "l" && parts[0] != "x" && parts[0] != "t")) return failure;
                var path = parts[0] == "x" ? parts[1] : parts[count - 1];
                var password = parts.FirstOrDefault(p => p.StartsWith("-p", StringComparison.OrdinalIgnoreCase));
                if (password == null)
                {
                    if (parts[0] == "l" && listings.ContainsKey(path) && listings[path].Encrypted)
                        return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Encrypted = +" };
                    if (parts[0] == "t" || args.IndexOf("-p", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        args.IndexOf("\"-p", StringComparison.OrdinalIgnoreCase) >= 0) return failure;
                    return SevenZipRunner.RunEngine(tool, args, stop);
                }
                var destination = parts.FirstOrDefault(p => p.StartsWith("-o", StringComparison.Ordinal));
                if (parts[0] == "x" && String.IsNullOrEmpty(destination)) return failure;
                var listing = RunNative(path, password.Substring(2), stop,
                    destination == null ? null : destination.Substring(2), null, parts[0] == "t");
                if (listing == null) return failure;
                return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Size = " + listing.Bytes };
            }
            finally { LocalFree(argv); }
        }
    }
}
