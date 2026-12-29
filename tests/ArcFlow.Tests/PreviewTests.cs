using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Cache;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Preview;
using ArcFlow.Settings;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        private static ArchiveListing PreviewListing(string archive, params string[] paths)
        {
            var listing = new ArchiveListing { Archive = archive, Readable = true, TotalEntries = paths.Length, ReturnedEntries = paths.Length };
            foreach (var path in paths)
            {
                var folder = path.EndsWith("\\", StringComparison.Ordinal);
                var entry = new ArchiveListEntry { Path = path, Folder = folder, Size = folder ? 0 : 5, Time = folder ? "" : "2026-01-01 00:00:00" };
                listing.Entries.Add(entry);
                if (folder) listing.Folders++;
                else { listing.Files++; listing.Bytes += entry.Size; }
            }
            return listing;
        }

        private static void TestPreviewRepairs()
        {
            var root = Path.GetDirectoryName(TempPath("preview"));
            try
            {
                Check("preview safe entry rejects traversal and reserved names",
                    PreviewTree.SafeEntry("dir\\file.txt") && PreviewTree.SafeEntry("dir/file.txt")
                    && !PreviewTree.SafeEntry("..\\evil.txt")
                    && !PreviewTree.SafeEntry("dir\\con.txt") && !PreviewTree.SafeEntry("dir\\bad.")
                    && !PreviewTree.SafeEntry("a//b") && !PreviewTree.SafeEntry("a<b.txt") && !PreviewTree.SafeEntry(""));

                var listing = PreviewListing(@"C:\tmp\sample.zip",
                    "dir\\", "dir\\a.txt", "dir\\sub\\b.zip", "c.txt", "..\\evil.txt", "dir\\con.txt");
                var tree = new PreviewTree(listing, null);
                Eq("preview tree root children", 2, tree.Root.Children.Count());
                var dir = tree.Root.Children.First();
                var file = tree.Root.Children.Last();
                Check("preview tree folder and leaf shapes", dir.Type == "folder" && dir.Header == "dir\\"
                    && file.Type == "leaf" && file.EntryPath == "c.txt" && file.Size == 5
                    && dir.Children.Count() == 2 && tree.Find(dir.Id) == dir && tree.Find(file.Id) == file);
                var sub = dir.Children.Last();
                var inner = sub.Children.Single();
                Check("preview tree nested archive node", sub.Type == "folder" && sub.Header == "sub\\"
                    && inner.Type == "archive" && inner.EntryPath == "dir\\sub\\b.zip");

                string parent;
                var page = tree.Page("0", false, 1, out parent);
                Check("preview first page has more token", page != null && parent == "0" && page.Count == 2
                    && page[0] == dir && page[1].Type == "more");
                var token = page[1].Id;
                var page2 = tree.Page(token, true, 1, out parent);
                Check("preview more token continues parent", page2 != null && parent == "0" && page2.Count == 1
                    && page2[0] == file && tree.Page("0", false, 1, out parent) == null);
                var dirPage = tree.Page(dir.Id, false, 10, out parent);
                Check("preview folder page and index agree", dirPage != null && parent == dir.Id
                    && dirPage.Count == 2 && dirPage[0].EntryPath == "dir\\a.txt"
                    && dir.Children.Contains(dirPage[0]));

                var nestedListing = PreviewListing(@"C:\tmp\nested.zip", "inside.txt");
                tree.Attach(inner, nestedListing, null);
                Check("preview attach keeps parent list and index identity", inner.Type == "nested"
                    && inner.Children.Count() == 1 && inner.Children.First().EntryPath == "inside.txt"
                    && tree.Find(inner.Children.First().Id) == inner.Children.First());
                var invalidAttach = false;
                try { tree.Attach(inner, nestedListing, null); }
                catch (InvalidOperationException) { invalidAttach = true; }
                Check("preview attach rejects duplicate expansion", invalidAttach);
                var cancelled = false;
                try { new PreviewTree(listing, () => true); }
                catch (OperationCanceledException) { cancelled = true; }
                Check("preview tree honors cancellation", cancelled);

                var config = new ConfigSnapshot("", root,
                    "[set]\r\npreviewMaxNested=2\r\npreviewMaxProbeCandidates=3\r\npreviewMaxEmbeddedProbes=1\r\npreviewMaxProbeMB=1\r\npreviewPasswordBudgetSec=2\r\n");
                var budget = new PreviewBudget(config);
                Check("preview budget separates attempts and expansions",
                    budget.TryBeginProbe(false, 100) && budget.TryBeginProbe(true, 100)
                    && !budget.TryBeginProbe(true, 100) && !budget.TryBeginProbe(false, 2L * 1048576)
                    && !budget.TryBeginProbe(false, 0) && budget.Attempts == 2 && budget.EmbeddedAttempts == 1);
                budget.Charge(TimeSpan.FromSeconds(1));
                Check("preview password budget charges elapsed", budget.PasswordTime == TimeSpan.FromSeconds(1));
                budget.MarkExpanded();
                budget.MarkExpanded();
                Check("preview expansion budget exhausted", budget.Expanded == 2 && budget.Exhausted
                    && !budget.TryBeginProbe(false, 100));

                var workspaceParent = Path.Combine(root, "workspace");
                Directory.CreateDirectory(workspaceParent);
                using (var workspace = new PreviewWorkspace(workspaceParent))
                {
                    var stage = workspace.Create();
                    Check("preview workspace creates private stage", Directory.Exists(stage)
                        && OutputCommit.Within(stage, workspaceParent));
                    var outside = Path.Combine(workspaceParent, "outside.txt");
                    File.WriteAllText(outside, "keep");
                    workspace.Release(outside);
                    Check("preview workspace ignores unowned release", File.Exists(outside));
                    var foreignHandOff = false;
                    try { workspace.HandOff(outside, path => { }); }
                    catch (InvalidOperationException) { foreignHandOff = true; }
                    Check("preview handoff requires owned file", foreignHandOff);

                    var handedFile = Path.Combine(stage, "note.txt");
                    File.WriteAllText(handedFile, "handoff");
                    var opened = "";
                    var handed = workspace.HandOff(handedFile, path => { opened = path; });
                    var openDir = Path.GetDirectoryName(handed);
                    var lease = Path.Combine(openDir, ".arcflow-open");
                    Check("preview handoff moves file and records lease", !File.Exists(handedFile) && opened == handed
                        && File.Exists(handed) && File.ReadAllText(handed) == "handoff" && File.Exists(lease));
                    workspace.Release(stage);
                    Check("preview workspace release removes owned stage", !Directory.Exists(stage) && File.Exists(outside));
                    File.SetLastWriteTimeUtc(lease, DateTime.UtcNow.AddDays(-2));
                    workspace.Reap(DateTime.UtcNow);
                    Check("preview reaps old owned handoff", !File.Exists(handed) && !Directory.Exists(openDir));

                    var stage2 = workspace.Create();
                    var handed2Src = Path.Combine(stage2, "changed.txt");
                    File.WriteAllText(handed2Src, "original");
                    var handed2 = workspace.HandOff(handed2Src, path => { });
                    var openDir2 = Path.GetDirectoryName(handed2);
                    File.AppendAllText(handed2, "changed");
                    File.SetLastWriteTimeUtc(Path.Combine(openDir2, ".arcflow-open"), DateTime.UtcNow.AddDays(-2));
                    workspace.Reap(DateTime.UtcNow);
                    Check("preview reap preserves changed handoff", File.Exists(handed2) && Directory.Exists(openDir2));
                    workspace.Release(stage2);
                }

                var cacheSource = Path.Combine(root, "cache-source.zip");
                File.WriteAllBytes(cacheSource, new byte[] { 1, 2, 3, 4, 5 });
                var cacheDir = Path.Combine(root, "listing-cache");
                var cacheConfig = new ConfigSnapshot("", root, "[set]\r\npreviewCache=1\r\npreviewMaxTreeCacheNodes=100\r\npreviewMaxNested=4\r\n");
                var loads = 0;
                var cache = new PreviewListingCache(cacheConfig, 936, cacheDir);
                Func<ArchiveListing> loader = () =>
                {
                    loads++;
                    return PreviewListing(cacheSource, "a.txt", "b.txt");
                };
                var first = cache.Read(cacheSource, false, loader, null);
                var second = cache.Read(cacheSource, false, loader, null);
                Check("preview listing cache hits and preserves summary", first != null && second != null
                    && loads == 1 && second.Archive == cacheSource && second.Files == 2 && second.Bytes == 10
                    && second.Entries.Count == 2 && Directory.GetFiles(cacheDir, "preview_*.cache").Length >= 1);
                File.AppendAllText(cacheSource, "changed");
                File.SetLastWriteTimeUtc(cacheSource, File.GetLastWriteTimeUtc(cacheSource).AddSeconds(5));
                cache.Read(cacheSource, false, loader, null);
                Eq("preview listing cache invalidates changed source", 2, loads);
                var changedSettings = new PreviewListingCache(new ConfigSnapshot("", root,
                    "[set]\r\npreviewCache=1\r\npreviewMaxTreeCacheNodes=100\r\npreviewMaxNested=9\r\n"), 936, cacheDir);
                changedSettings.Read(cacheSource, false, loader, null);
                Eq("preview listing cache invalidates changed settings", 3, loads);
                var encryptedSource = Path.Combine(root, "encrypted-source.zip");
                File.WriteAllBytes(encryptedSource, new byte[] { 9, 8, 7 });
                var encryptedLoads = 0;
                var encryptedCache = new PreviewListingCache(cacheConfig, 936, cacheDir);
                Func<ArchiveListing> encryptedLoader = () =>
                {
                    encryptedLoads++;
                    var listed = PreviewListing(encryptedSource, "secret.txt");
                    listed.Encrypted = true;
                    return listed;
                };
                encryptedCache.Read(encryptedSource, false, encryptedLoader, null);
                encryptedCache.Read(encryptedSource, false, encryptedLoader, null);
                Check("preview listing cache never stores encrypted listings", encryptedLoads == 2);
                var cacheCancelled = false;
                try { cache.Read(cacheSource, false, loader, () => true); }
                catch (OperationCanceledException) { cacheCancelled = true; }
                Check("preview listing cache honors cancellation", cacheCancelled);

                var engineConfig = new ConfigSnapshot("", root, "[set]\r\npassProbeEnabled=1\r\n[password]\r\n1=library\r\n");
                using (var engine = new PreviewEngine(engineConfig, "manual", 936, () => false, Path.Combine(root, "engine-temp"), cacheDir))
                {
                    var candidates = engine.Candidates(@"C:\tmp\a.zip").ToList();
                    Check("preview engine reuses verified password first",
                        candidates.Count == 2 && candidates[0] == "manual" && candidates[1] == "library");
                    engine.Record(@"C:\tmp\a.zip", "library");
                    candidates = engine.Candidates(@"C:\tmp\a.zip").ToList();
                    Check("preview engine records verified password", candidates[0] == "library"
                        && candidates.Count == 2);
                }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        }

        private static bool PreviewHasMessage(List<string[]> messages, Func<string[], bool> predicate)
        {
            lock (messages)
                return messages.Any(predicate);
        }

        private static bool PreviewHasMessageAfter(List<string[]> messages, int start, Func<string[], bool> predicate)
        {
            lock (messages)
                return messages.Skip(start).Any(predicate);
        }

        private static void TestPreviewEngineRepairs()
        {
            var root = Path.GetDirectoryName(TempPath("preview-engine"));
            try
            {
                var fx = Path.Combine(FixtureDir, "fixtures");
                var engineDir = Path.GetDirectoryName(selectedEngine);
                var outDir = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
                var outEnc = Directory.CreateDirectory(Path.Combine(root, "out-enc")).FullName;
                var tempDir = Directory.CreateDirectory(Path.Combine(root, "temp")).FullName;
                var tempEnc = Directory.CreateDirectory(Path.Combine(root, "temp-enc")).FullName;
                var cacheDir = Path.Combine(root, "cache");
                var cacheEnc = Path.Combine(root, "cache-enc");
                var ini = "[set]\r\nzipDir=" + engineDir + "\r\ntargetDir=" + outDir
                    + "\r\nextractToSameNameFolder=0\r\npreviewCache=1\r\npreviewAutoProbe=0\r\n"
                    + "previewMaxNested=4\r\npreviewPageSize=50\r\nwinrarFallback=0\r\nbsdtarFallback=0\r\n"
                    + "copyTo=0\r\ndelSource=0\r\ndelWhenHasPass=0\r\ndelAfterCopy=0\r\npassProbeEnabled=1\r\n";
                var config = new ConfigSnapshot("", root, ini);
                var sample = Path.Combine(root, "sample.zip");
                var multi = Path.Combine(root, "multi.zip");
                var secret = Path.Combine(root, "secret-aes.zip");
                File.Copy(Path.Combine(fx, "sample.zip"), sample);
                File.Copy(Path.Combine(fx, "multi.zip"), multi);
                File.Copy(Path.Combine(fx, "secret-aes.zip"), secret);

                using (var engine = new PreviewEngine(config, "", 0, () => false, tempDir, cacheDir))
                {
                    var listing = engine.Load(sample, false, false);
                    Check("preview engine loads listing if required", listing != null && listing.Files == 1
                        && listing.Entries.Count == 1 && listing.Entries[0].Path == "a.txt");
                    var tree = new PreviewTree(listing, null);
                    var node = tree.Root.Children.Single();
                    File.WriteAllText(Path.Combine(outDir, "a.txt"), "old");
                    var committed = engine.Commit(sample, new[] { node.EntryPath }, outDir, true);
                    const string expectedNew = "a_1.txt";
                    Check("preview extraction numbers conflicts without overwriting", committed.Success
                        && committed.Outputs.Count == 1 && committed.Outputs[0].EndsWith(expectedNew)
                        && File.ReadAllText(Path.Combine(outDir, "a.txt")) == "old"
                        && File.ReadAllText(committed.Outputs[0]).StartsWith("arcflow-test"),
                        "out=" + string.Join("|", committed.Outputs.ToArray()) + " err="
                        + string.Join("|", committed.Errors.Select(e => e.Message).ToArray()));
                    Check("preview commit cleans its staged files", Directory.GetFileSystemEntries(tempDir).Length == 0);
                    var invalid = false;
                    try { engine.Stage(sample, new[] { "missing.txt" }, false); }
                    catch (InvalidOperationException) { invalid = true; }
                    Check("preview stage rejects missing entries and cleans up", invalid
                        && Directory.GetFileSystemEntries(tempDir).Length == 0);
                    Check("preview listing cache file written", Directory.Exists(cacheDir)
                        && Directory.GetFiles(cacheDir, "preview_*.cache").Length >= 1);
                    var smartOut = Directory.CreateDirectory(Path.Combine(root, "smart")).FullName;
                    File.WriteAllText(Path.Combine(smartOut, "a.txt"), "smart-old");
                    var smart = engine.Smart(smartOut);
                    Check("preview smart extraction reuses conflict-safe commit", smart.Success
                        && File.Exists(Path.Combine(smartOut, "a.txt")) && File.Exists(Path.Combine(smartOut, "a_1.txt"))
                        && File.ReadAllText(Path.Combine(smartOut, "a.txt")) == "smart-old",
                        "status=" + smart.Status + " out=" + string.Join("|", smart.Outputs.ToArray())
                        + " err=" + string.Join("|", smart.Errors.Select(e => e.Message).ToArray()));
                }

                using (var cached = new PreviewEngine(config, "", 0, () => false, Directory.CreateDirectory(Path.Combine(root, "temp2")).FullName, cacheDir))
                {
                    var listing = cached.Load(sample, false, false);
                    Check("preview second load uses cache key", listing != null && listing.Files == 1
                        && listing.Entries[0].Path == "a.txt");
                }

                using (var encrypted = new PreviewEngine(config, "ArcFlowPass!", 0, () => false, tempEnc, cacheEnc))
                {
                    var listing = encrypted.Load(secret, false, false);
                    Check("preview encrypted listing readable after unlock", listing != null && listing.Encrypted
                        && listing.Entries.Any(e => e.Path == "secret.txt"));
                    var request = encrypted.Request(outEnc);
                    Check("preview smart request disables source recycle and fallback",
                        !request.DelSource && !request.DelWhenHasPass && !request.DelAfterCopy
                        && request.FallbackMode == "off" && request.CopyTo == false
                        && request.Password == "ArcFlowPass!");
                    var committed = encrypted.Commit(secret, new[] { "secret.txt" }, outEnc, true);
                    Check("preview reuses unlocked password for extraction", committed.Success
                        && committed.Outputs.Count == 1 && File.ReadAllText(committed.Outputs[0]).Contains("ArcFlow secret content"),
                        "status=" + committed.Status + " err=" + string.Join("|", committed.Errors.Select(e => e.Message).ToArray()));
                    Check("preview encrypted commit leaves no stage files", Directory.GetFileSystemEntries(tempEnc).Length == 0);
                    Check("preview encrypted listing is not cached", !Directory.Exists(cacheEnc)
                        || Directory.GetFiles(cacheEnc, "preview_*.cache").Length == 0);
                    var smartOut = Directory.CreateDirectory(Path.Combine(root, "smart-enc")).FullName;
                    var smart = encrypted.Smart(smartOut);
                    Check("preview smart extraction reuses unlocked password", smart.Success
                        && File.Exists(Path.Combine(smartOut, "secret.txt"))
                        && File.ReadAllText(Path.Combine(smartOut, "secret.txt")).Contains("ArcFlow secret content"),
                        "status=" + smart.Status + " out=" + string.Join("|", smart.Outputs.ToArray())
                        + " err=" + string.Join("|", smart.Errors.Select(e => e.Message).ToArray()));
                }

                var header = Path.Combine(root, "secret-header.7z");
                File.Copy(Path.Combine(fx, "secret-header.7z"), header);
                using (var wrong = new PreviewEngine(config, "wrong-password", 0, () => false,
                    Directory.CreateDirectory(Path.Combine(root, "temp-wrong")).FullName, Path.Combine(root, "cache-wrong")))
                {
                    var listing = wrong.Load(header, false, false);
                    Check("preview header-encrypted archive rejects wrong password", listing == null);
                }
                using (var right = new PreviewEngine(config, "ArcFlowPass!", 0, () => false,
                    Directory.CreateDirectory(Path.Combine(root, "temp-right")).FullName, Path.Combine(root, "cache-right")))
                {
                    var listing = right.Load(header, false, false);
                    Check("preview header-encrypted archive accepts manual password", listing != null && listing.Files >= 1,
                        listing == null ? "null" : listing.Archive);
                }

                var hostConfig = new ConfigSnapshot("", root, ini);
                var hostMessages = new List<string[]>();
                var firstZip = Path.Combine(root, "switch1.zip");
                var secondZip = Path.Combine(root, "switch2.zip");
                File.Copy(sample, firstZip);
                File.Copy(multi, secondZip);
                PreviewStandaloneHost host = null;
                try
                {
                    host = new PreviewStandaloneHost(new[] { firstZip, secondZip }, hostConfig, 0,
                        action => action(), fields => { lock (hostMessages) hostMessages.Add(fields); });
                    host.SelectArchive(1);
                    Check("preview host loads first archive off the caller thread",
                        SpinWait.SpinUntil(() => PreviewHasMessage(hostMessages, m => m[0] == "state" && m[1].Contains("共 1 个文件")), 8000));
                    host.SelectArchive(2);
                    Check("preview host switches to second archive",
                        SpinWait.SpinUntil(() => PreviewHasMessage(hostMessages, m => m[0] == "state" && m[1].Contains("共 2 个文件")), 8000));
                    int before;
                    lock (hostMessages)
                    {
                        Check("preview host tree matches switched archive",
                            hostMessages.Any(m => m[0] == "items" && m[1] == "0" && m.Contains("b.txt")));
                        before = hostMessages.Count;
                    }
                    host.SelectArchive(1);
                    Check("preview host switching back replaces tree",
                        SpinWait.SpinUntil(() => PreviewHasMessageAfter(hostMessages, before,
                            m => m[0] == "state" && m[1].Contains("共 1 个文件")), 8000));
                    lock (hostMessages)
                    {
                        var afterSwitch = hostMessages.Skip(before).Where(m => m[0] == "items" && m[1] == "0").ToList();
                        Check("preview switched tree does not retain previous archive items",
                            afterSwitch.Count > 0 && afterSwitch.All(m => !m.Contains("b.txt")));
                    }
                }
                finally
                {
                    if (host != null) host.Dispose();
                }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        }
    }
}
