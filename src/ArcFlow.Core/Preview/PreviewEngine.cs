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
    public sealed class PreviewEngine : IDisposable
    {
        private readonly ConfigSnapshot config;
        private readonly string exe;
        private readonly int codePage;
        private readonly Func<bool> cancel;
        public int ExtractionCodePage { get; private set; }
        private readonly string commandPassword;
        private PasswordSession passwords;
        private VaultCredential vaultCredential;
        private bool vaultUnlockAttempted;
        private readonly PreviewListingCache cache;
        private readonly PreviewProjectionOptions projection;
        private readonly Dictionary<string, ArchiveListing> listings = new Dictionary<string, ArchiveListing>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> verified = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private SourceGroup root;
        public readonly PreviewBudget Budget;
        public readonly PreviewWorkspace Workspace;
        public string Archive { get { return root.First; } }
        public Func<VaultUnlockRequest, VaultCredential> VaultUnlock;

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
            string first;
            verified.TryGetValue(path, out first);
            if (!String.IsNullOrEmpty(first)) yield return first;
            foreach (var value in passwords.Candidates)
                if (value != first) yield return value;
        }

        internal void Record(string path, string password)
        {
            verified[path] = password;
            passwords.RecordSuccess(password);
        }

        private bool EnsureVaultCredential(string path)
        {
            if (passwords == null || passwords.Issue != "密码库已锁定，无可用密码" || VaultUnlock == null || vaultUnlockAttempted)
                return false;
            vaultUnlockAttempted = true;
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

        private bool Authorize(string path, bool automatic, Func<string, Func<bool>, bool> attempt)
        {
            var tried = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                var any = false;
                foreach (var candidate in Candidates(path))
                {
                    if (!tried.Add(candidate)) continue;
                    any = true;
                    OutputCommit.Check(cancel);
                    var watch = Stopwatch.StartNew();
                    Func<bool> stop = () => cancel() || (automatic && watch.Elapsed >= Budget.PasswordTime);
                    if (stop()) return false;
                    try
                    {
                        if (!attempt(candidate, stop)) continue;
                        Record(path, candidate);
                        return true;
                    }
                    catch (OperationCanceledException) { if (cancel()) throw; return false; }
                    finally { if (automatic) Budget.Charge(watch.Elapsed); }
                }
                if (!any && passwords != null && passwords.Issue != "密码库已锁定，无可用密码") return false;
                if (!EnsureVaultCredential(path)) return false;
            }
        }

        public ArchiveListing Load(string path, bool nested, bool automatic)
        {
            OutputCommit.Check(cancel);
            if (!nested)
            {
                root = new SourceGroup(path);
                if (root.Failure != null) throw new IOException(root.Failure);
                path = root.First;
            }
            var listing = cache.Read(path, nested, delegate
            {
                // Only an anonymous probe can reach V's command-line reader.
                var result = ArchiveListService.List(path, null, exe, 0, codePage);
                OutputCommit.Check(cancel);
                if (result.Listing != null && result.Listing.Readable && !result.Listing.Locked) return result.Listing;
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
                Authorize(path, automatic, (password, stop) =>
                {
                    unlocked = PreviewNativeArchive.Run(exe, path, password, codePage, stop);
                    return unlocked != null;
                });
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
        public string Stage(string archive, ICollection<string> entries, bool automatic)
        {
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
                    if (!Authorize(archive, automatic, (password, stop) =>
                    {
                        Workspace.Release(stage);
                        stage = Workspace.Create();
                        return PreviewNativeArchive.Run(exe, archive, password, entryCodePage, stop, stage, selected) != null;
                    })) throw new InvalidOperationException("无法解密所选条目，请重新输入密码。");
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
                var listing = PreviewNativeArchive.Run(exe, path, password.Substring(2), codePage, stop,
                    destination == null ? null : destination.Substring(2), null, parts[0] == "t");
                if (listing == null) return failure;
                return new SevenZipRunResult { Started = true, ExitCode = 0, Output = "Size = " + listing.Bytes };
            }
            finally { LocalFree(argv); }
        }
    }
}
