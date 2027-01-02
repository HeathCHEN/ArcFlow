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

        private static ArchiveListEntry PEntry(string path, bool folder = false, long size = 1, bool encrypted = false)
        {
            return new ArchiveListEntry {
                Path = path, Folder = folder, Size = folder ? 0 : size,
                Time = folder ? "" : "2026-01-01 00:00:00", Encrypted = encrypted
            };
        }

        private static ArchiveListing MakeListing(string archive, params ArchiveListEntry[] entries)
        {
            var listing = new ArchiveListing { Archive = archive, Readable = true };
            foreach (var entry in entries)
            {
                listing.Entries.Add(entry);
                if (entry.Folder) listing.Folders++;
                else { listing.Files++; listing.Bytes += Math.Max(0, entry.Size); }
            }
            listing.TotalEntries = listing.ReturnedEntries = listing.Entries.Count;
            return listing;
        }

        private static PreviewProjectedNode FindProjected(IEnumerable<PreviewProjectedNode> items, string name)
        {
            foreach (var item in items)
            {
                if (item.Name == name) return item;
                if (item.Folder)
                {
                    var child = FindProjected(item.Items, name);
                    if (child != null) return child;
                }
            }
            return null;
        }

        private static void TestPreviewProjection()
        {
            Check("preview confirms raw executable and shortcut names only",
                PreviewTree.RequiresOpenConfirmation(@"dir\report.Ps1")
                && PreviewTree.RequiresOpenConfirmation("link.library-ms")
                && PreviewTree.RequiresOpenConfirmation("a.txt.EXE")
                && !PreviewTree.RequiresOpenConfirmation(@"dir.exe\safe.txt"));
            var root = Path.GetDirectoryName(TempPath("preview-projection"));
            try
            {
                var out1 = Directory.CreateDirectory(Path.Combine(root, "out1")).FullName;
                var archive = Path.Combine(root, "pkg.zip");
                var listing = MakeListing(archive,
                    PEntry("empty\\", true),
                    PEntry("dir\\", true),
                    PEntry("dir\\a.txt", false, 10),
                    PEntry("dir\\sub\\", true),
                    PEntry("dir\\sub\\b.bin", false, 20),
                    PEntry("zdir\\", true),
                    PEntry("zdir\\zero.txt", false, 0),
                    PEntry("c.txt", false, 5));
                var cfg = new ConfigSnapshot("", root,
                    "[set]\r\ntargetDir=" + out1 + "\r\nextractToSameNameFolder=0\r\n");
                var projector = new PreviewProjector(new PreviewProjectionOptions(cfg));
                var plan = projector.BuildRoot(archive, listing);
                Check("projection stats and empty folder filter",
                    plan.Stats.Files == 4 && plan.Stats.Bytes == 35 && plan.Stats.TopItems == 4
                    && plan.Stats.TopFolders == 3 && plan.Stats.TopFiles == 1
                    && plan.Destination == out1 && plan.TargetPath == out1 && plan.Layout == "smart"
                    && !plan.Conditional && plan.Renames.Count == 0,
                    "stats=" + plan.Stats.TopItems + "/" + plan.Stats.TopFolders + "/" + plan.Stats.TopFiles
                    + " dest=" + plan.Destination + " target=" + plan.TargetPath);
                var dir = FindProjected(plan.Items, "dir");
                Check("projection filters empty and zero-byte-only folders per 4.16",
                    plan.Items.Count == 2 && plan.Items[0].Name == "dir" && plan.Items[0].Folder
                    && plan.Items[1].Name == "c.txt" && !plan.Items[1].Folder
                    && plan.Items[1].RawPath == "c.txt"
                    && FindProjected(plan.Items, "empty") == null
                    && FindProjected(plan.Items, "zdir") == null
                    && dir != null && dir.Items.Count == 2 && dir.Items[0].Name == "a.txt"
                    && dir.Items[0].RawPath == "dir\\a.txt"
                    && dir.Items[1].Name == "sub" && dir.Items[1].Items[0].RawPath == "dir\\sub\\b.bin",
                    "items=" + String.Join("|", plan.Items.Select(i => i.Name)));

                // Same-name folder and compound suffix naming.
                var out2 = Directory.CreateDirectory(Path.Combine(root, "out2")).FullName;
                var cfgSame = new ConfigSnapshot("", root,
                    "[set]\r\ntargetDir=" + out2 + "\r\nextractToSameNameFolder=1\r\n");
                var tarListing = MakeListing(Path.Combine(root, "pkg.tar.gz"),
                    PEntry("a.txt", false, 3), PEntry("b.txt", false, 4));
                var same = new PreviewProjector(new PreviewProjectionOptions(cfgSame))
                    .BuildRoot(Path.Combine(root, "pkg.tar.gz"), tarListing);
                Check("projection same-name folder uses archive output folder name",
                    same.Layout == "archive-name" && same.Items.Count == 1 && same.Items[0].Folder
                    && same.Items[0].Name == "pkg" && same.Items[0].Items.Count == 2
                    && same.TargetPath == Path.Combine(out2, "pkg")
                    && same.Destination == out2,
                    "name=" + (same.Items.Count > 0 ? same.Items[0].Name : "") + " target=" + same.TargetPath);
                Directory.CreateDirectory(Path.Combine(out2, "pkg"));
                var conflict = new PreviewProjector(new PreviewProjectionOptions(cfgSame))
                    .BuildRoot(Path.Combine(root, "pkg.tar.gz"), tarListing);
                Check("projection same-name folder conflict numbers existing folder",
                    conflict.Items.Count == 1 && conflict.Items[0].Name == "pkg_1"
                    && conflict.TargetPath == Path.Combine(out2, "pkg_1"));

                var fileLayout = new PreviewProjector(new PreviewProjectionOptions(cfgSame) { Layout = "archive-file-name" })
                    .BuildRoot(Path.Combine(root, "pkg.tar.gz"), tarListing);
                Check("projection archive-file-name layout keeps full archive name",
                    fileLayout.Items.Count == 1 && fileLayout.Items[0].Name == "pkg.tar.gz"
                    && fileLayout.TargetPath == Path.Combine(out2, "pkg.tar.gz"));
                Directory.CreateDirectory(Path.Combine(out2, "pkg.tar.gz"));
                var dottedConflict = new PreviewProjector(new PreviewProjectionOptions(cfgSame) { Layout = "archive-file-name" })
                    .BuildRoot(Path.Combine(root, "pkg.tar.gz"), tarListing);
                Check("projection folder conflict with dot keeps whole folder name",
                    dottedConflict.Items[0].Name == "pkg.tar.gz_1"
                    && dottedConflict.TargetPath == Path.Combine(out2, "pkg.tar.gz_1"));

                var custom = new PreviewProjector(new PreviewProjectionOptions(cfg) { FolderName = "CustomOut" })
                    .BuildRoot(archive, listing);
                Check("projection custom folder-name wraps smart layout",
                    custom.Items.Count == 1 && custom.Items[0].Name == "CustomOut"
                    && custom.Items[0].Folder && custom.Items[0].Items.Count == 2
                    && custom.TargetPath == Path.Combine(out1, "CustomOut"));
                Directory.CreateDirectory(Path.Combine(out1, "CustomOut"));
                var customConflict = new PreviewProjector(new PreviewProjectionOptions(cfg) { FolderName = "CustomOut" })
                    .BuildRoot(archive, listing);
                Check("projection custom folder-name conflict numbers folder",
                    customConflict.Items[0].Name == "CustomOut_1"
                    && customConflict.TargetPath == Path.Combine(out1, "CustomOut_1"));

                // smart collapses a single nested file, direct keeps its folder.
                var nestedFile = MakeListing(Path.Combine(root, "one.zip"), PEntry("dir\\a.txt", false, 7));
                var smartOne = new PreviewProjector(new PreviewProjectionOptions(cfg))
                    .BuildRoot(Path.Combine(root, "one.zip"), nestedFile);
                var directOne = new PreviewProjector(new PreviewProjectionOptions(cfg) { Layout = "direct" })
                    .BuildRoot(Path.Combine(root, "one.zip"), nestedFile);
                Check("projection smart flattens single nested file and direct keeps folder",
                    smartOne.Items.Count == 1 && !smartOne.Items[0].Folder
                    && smartOne.Items[0].Name == "a.txt" && smartOne.Items[0].RawPath == "dir\\a.txt"
                    && directOne.Items.Count == 1 && directOne.Items[0].Folder
                    && directOne.Items[0].Name == "dir" && directOne.Items[0].Items[0].Name == "a.txt",
                    "smart=" + (smartOne.Items.Count > 0 ? smartOne.Items[0].Name : "")
                    + " direct=" + (directOne.Items.Count > 0 ? directOne.Items[0].Name : ""));
                var sameNested = new PreviewProjector(new PreviewProjectionOptions(cfgSame))
                    .BuildRoot(Path.Combine(root, "one.zip"), nestedFile);
                Check("projection same-name folder wraps single flattened file",
                    sameNested.Items.Count == 1 && sameNested.Items[0].Name == "one"
                    && sameNested.Items[0].Items.Count == 1 && !sameNested.Items[0].Items[0].Folder
                    && sameNested.Items[0].Items[0].Name == "a.txt"
                    && sameNested.Items[0].Items[0].RawPath == "dir\\a.txt");

                // Rules: deleteExp, excludeExt/excludeName, renameName/Exp/Ext, conditional.
                var out3 = Directory.CreateDirectory(Path.Combine(root, "out3")).FullName;
                var ruleIni = "[set]\r\ntargetDir=" + out3 + "\r\nextractToSameNameFolder=0\r\n"
                    + "[deleteExp]\r\n1=^deleted\r\n[excludeExt]\r\n1=tmp\r\n"
                    + "[excludeName]\r\n1=广告\r\n[renameName]\r\n1=old<--->new\r\n"
                    + "[renameExp]\r\n1=^pre-<--->post-\r\n[renameExt]\r\n1=mp4<--->zip\r\n2=TXT<--->md\r\n";
                var ruleCfg = new ConfigSnapshot("", root, ruleIni);
                var ruleListing = MakeListing(Path.Combine(root, "rules.zip"),
                    PEntry("deleted_dir\\", true), PEntry("deleted_dir\\x.txt", false, 1),
                    PEntry("sub\\", true), PEntry("sub\\A.TMP", false, 1), PEntry("sub\\y.txt", false, 1),
                    PEntry("drop.tmp", false, 1), PEntry("广告 文件.txt", false, 1),
                    PEntry("old_file.txt", false, 10), PEntry("pre-old.txt", false, 10),
                    PEntry("clip.mp4", false, 10));
                var ruleProj = new PreviewProjector(new PreviewProjectionOptions(ruleCfg));
                var ruled = ruleProj.BuildRoot(Path.Combine(root, "rules.zip"), ruleListing);
                Check("projection applies delete/exclude/rename rules",
                    ruled.Conditional && ruled.Items.Count == 4
                    && FindProjected(ruled.Items, "deleted_dir") == null
                    && FindProjected(ruled.Items, "drop.tmp") == null
                    && FindProjected(ruled.Items, "广告 文件.txt") == null
                    && FindProjected(ruled.Items, "A.TMP") == null
                    && FindProjected(ruled.Items, "sub") != null
                    && FindProjected(ruled.Items, "sub").Items.Count == 1
                    && FindProjected(ruled.Items, "sub").Items[0].Name == "y.md"
                    && FindProjected(ruled.Items, "new_file.md") != null
                    && FindProjected(ruled.Items, "new_file.md").RawPath == "old_file.txt"
                    && FindProjected(ruled.Items, "post-new.md") != null
                    && FindProjected(ruled.Items, "post-new.md").RawPath == "pre-old.txt"
                    && FindProjected(ruled.Items, "clip.mp4") != null
                    && ruled.Renames.Count == 3
                    && ruled.Renames.Any(r => r.From == "old_file.txt" && r.To == "new_file.md")
                    && ruled.Renames.Any(r => r.From == "pre-old.txt" && r.To == "post-new.md")
                    && ruled.Renames.Any(r => r.From == "y.txt" && r.To == "y.md"),
                    "items=" + String.Join("|", ruled.Items.Select(i => i.Name))
                    + " renames=" + String.Join("|", ruled.Renames.Select(r => r.From + "->" + r.To)));

                var offOptions = new PreviewProjectionOptions(ruleCfg) { RulesOn = false };
                offOptions.Excludes.Add("-x!*.tmp");
                offOptions.RenameExt["txt"] = "log";
                var off = new PreviewProjector(offOptions).BuildRoot(Path.Combine(root, "rules.zip"), ruleListing);
                Check("projection rules off keeps config rules off but honors CLI overrides",
                    !off.Conditional && FindProjected(off.Items, "deleted_dir") != null
                    && FindProjected(off.Items, "广告 文件.log") != null
                    && FindProjected(off.Items, "drop.tmp") == null
                    && FindProjected(off.Items, "A.TMP") == null
                    && FindProjected(off.Items, "old_file.log") != null
                    && FindProjected(off.Items, "old_file.log").RawPath == "old_file.txt"
                    && FindProjected(off.Items, "pre-old.log") != null
                    && FindProjected(off.Items, "clip.mp4") != null
                    && FindProjected(off.Items, "new_file.md") == null,
                    "items=" + String.Join("|", off.Items.Select(i => i.Name)));

                var dupListing = MakeListing(Path.Combine(root, "dup.zip"),
                    PEntry("dup.txt", false, 1), PEntry("dup.txt", false, 2));
                var dupCfg = new ConfigSnapshot("", root,
                    "[set]\r\ntargetDir=" + out3 + "\r\nextractToSameNameFolder=0\r\n");
                var dupPlan = new PreviewProjector(new PreviewProjectionOptions(dupCfg))
                    .BuildRoot(Path.Combine(root, "dup.zip"), dupListing);
                Check("projection duplicate sibling names are marked conditional",
                    dupPlan.Conditional && dupPlan.Items.Count == 2
                    && dupPlan.Items.All(i => i.Name == "dup.txt"));
                var emptyRenameCfg = new ConfigSnapshot("", root,
                    "[set]\r\ntargetDir=" + out3 + "\r\nextractToSameNameFolder=0\r\n[renameName]\r\n1=a.txt<--->\r\n");
                var emptyRename = new PreviewProjector(new PreviewProjectionOptions(emptyRenameCfg))
                    .BuildRoot(Path.Combine(root, "empty.zip"), MakeListing(Path.Combine(root, "empty.zip"), PEntry("a.txt")));
                Check("projection empty rename falls back to raw name and conditional",
                    emptyRename.Conditional && emptyRename.Items.Count == 1 && emptyRename.Items[0].Name == "a.txt");

                // PathDupl conflict prediction against the real target directory.
                var out4 = Directory.CreateDirectory(Path.Combine(root, "out4")).FullName;
                File.WriteAllText(Path.Combine(out4, "a.txt"), "old");
                var conflictCfg = new ConfigSnapshot("", root,
                    "[set]\r\ntargetDir=" + out4 + "\r\nextractToSameNameFolder=0\r\n");
                var single = MakeListing(Path.Combine(root, "a.zip"), PEntry("a.txt", false, 3));
                var c1 = new PreviewProjector(new PreviewProjectionOptions(conflictCfg))
                    .BuildRoot(Path.Combine(root, "a.zip"), single);
                File.WriteAllText(Path.Combine(out4, "a_1.txt"), "old1");
                var c2 = new PreviewProjector(new PreviewProjectionOptions(conflictCfg))
                    .BuildRoot(Path.Combine(root, "a.zip"), single);
                Check("projection predicts conflict suffixes against target files",
                    c1.Items.Count == 1 && c1.Items[0].Name == "a_1.txt" && c1.Items[0].RawPath == "a.txt"
                    && c2.Items.Count == 1 && c2.Items[0].Name == "a_2.txt"
                    && c1.TargetPath == out4 && c2.TargetPath == out4);
                Directory.CreateDirectory(Path.Combine(out4, "multi"));
                var sameConflict = new PreviewProjector(new PreviewProjectionOptions(
                    new ConfigSnapshot("", root, "[set]\r\ntargetDir=" + out4 + "\r\nextractToSameNameFolder=1\r\n")))
                    .BuildRoot(Path.Combine(root, "multi.zip"), MakeListing(Path.Combine(root, "multi.zip"),
                        PEntry("a.txt", false, 3), PEntry("b.txt", false, 4)));
                Directory.CreateDirectory(Path.Combine(out4, "x.y"));
                var dottedFolder = new PreviewProjector(new PreviewProjectionOptions(
                    new ConfigSnapshot("", root, "[set]\r\ntargetDir=" + out4 + "\r\nextractToSameNameFolder=1\r\n")))
                    .BuildRoot(Path.Combine(root, "x.y.zip"), MakeListing(Path.Combine(root, "x.y.zip"),
                        PEntry("a.txt", false, 3), PEntry("b.txt", false, 4)));
                Check("projection numbers conflicting wrapper folder names",
                    sameConflict.Items[0].Name == "multi_1"
                    && sameConflict.TargetPath == Path.Combine(out4, "multi_1")
                    && dottedFolder.Items[0].Name == "x.y_1"
                    && dottedFolder.TargetPath == Path.Combine(out4, "x.y_1"));

                // Nested inner projection shares rules and raw paths; projected display tree.
                var innerArchive = Path.Combine(root, "inner-staged.zip");
                var innerListing = MakeListing(innerArchive,
                    PEntry("deleted\\", true), PEntry("deleted\\x.txt", false, 1),
                    PEntry("old.txt", false, 2), PEntry("empty\\", true),
                    PEntry("sub\\", true), PEntry("sub\\new.txt", false, 3));
                var innerProj = new PreviewProjector(new PreviewProjectionOptions(ruleCfg));
                var innerItems = innerProj.ProjectInner(innerListing);
                Check("projection inner listing applies rules without outer layout",
                    innerItems.Count == 2 && FindProjected(innerItems, "sub") != null
                    && FindProjected(innerItems, "new.md") != null
                    && FindProjected(innerItems, "new.md").RawPath == "old.txt"
                    && FindProjected(innerItems, "deleted") == null
                    && FindProjected(innerItems, "empty") == null);
                var innerRoot = MakeListing(Path.Combine(root, "outer.zip"), PEntry("inner.zip", false, 8));
                var displayProj = new PreviewProjector(new PreviewProjectionOptions(dupCfg));
                var displayPlan = displayProj.BuildRoot(Path.Combine(root, "outer.zip"), innerRoot);
                var displayTree = new PreviewTree(displayPlan, null);
                var archiveNode = displayTree.Root.Children.Single();
                var innerProj2 = new PreviewProjector(new PreviewProjectionOptions(ruleCfg));
                var innerItems2 = innerProj2.ProjectInner(innerListing);
                Check("projected tree attaches inner projection and keeps raw paths",
                    displayTree.AttachProjected(archiveNode, innerItems2, innerListing.Archive, null)
                    && archiveNode.Type == "nested" && archiveNode.Header == "inner.zip"
                    && archiveNode.Children.Count() == 2
                    && archiveNode.Children.Single(c => c.Header == "sub\\")
                        .Children.Single().Header == "new.md"
                    && archiveNode.Children.Single(c => c.Header == "sub\\")
                        .Children.Single().EntryPath == "sub\\new.txt"
                    && archiveNode.Children.Single(c => c.Header == "new.md").EntryPath == "old.txt"
                    && archiveNode.Children.Single(c => c.Header == "new.md").ArchivePath == innerArchive,
                    "type=" + archiveNode.Type + " children=" + archiveNode.Children.Count());
                var emptyPlan = new PreviewProjector(new PreviewProjectionOptions(dupCfg))
                    .BuildRoot(Path.Combine(root, "nothing.zip"), MakeListing(Path.Combine(root, "nothing.zip")));
                var emptyTree = new PreviewTree(emptyPlan, null);
                Check("projected tree rejects empty inner attach",
                    !emptyTree.AttachProjected(emptyTree.Root, new List<PreviewProjectedNode>(), innerArchive, null));

                Check("shared output folder name strips compound archive suffixes",
                    OutputRules.ArchiveOutputFolderName("C:\\x\\pkg.tar.gz", "archive-name") == "pkg"
                    && OutputRules.ArchiveOutputFolderName("C:\\x\\pkg.tar.bz2", "archive-name") == "pkg"
                    && OutputRules.ArchiveOutputFolderName("C:\\x\\pkg.tar.xz", "archive-name") == "pkg"
                    && OutputRules.ArchiveOutputFolderName("C:\\x\\pkg.tar.zst", "archive-name") == "pkg"
                    && OutputRules.ArchiveOutputFolderName("C:\\x\\pkg.zip.001", "archive-name") == "pkg"
                    && OutputRules.ArchiveOutputFolderName("C:\\x\\pkg.7z.002", "archive-name") == "pkg"
                    && OutputRules.ArchiveOutputFolderName("C:\\x\\pkg.part1.rar", "archive-name") == "pkg"
                    && OutputRules.ArchiveOutputFolderName("C:\\x\\pkg.tar.gz", "archive-file-name") == "pkg.tar.gz"
                    && OutputRules.ArchiveOutputFolderName("C:\\x\\pkg.tar.gz", "archive-file-name", "custom") == "custom");
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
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
                string skipReason;
                Check("preview reports carrier budget separately from entry size",
                    !budget.TryBeginProbe(true, 100, out skipReason) && skipReason == "budget"
                    && !budget.TryBeginProbe(false, 1048577, out skipReason) && skipReason == "size");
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

                var carrier = Path.Combine(root, "carrier.mp4");
                using (var output = File.Create(carrier))
                using (var input = File.OpenRead(sample))
                {
                    output.Position = 12 * 1024 * 1024;
                    input.CopyTo(output);
                }
                using (var engine = new PreviewEngine(config, "", 0, () => false, tempDir, cacheDir))
                {
                    var listing = engine.Load(carrier, false, false);
                    Check("preview reads ZIP directory beyond normal signature search",
                        listing != null && listing.Files == 1 && listing.Entries.Single().Path == "a.txt");
                    var staged = engine.Stage(carrier, new[] { "a.txt" }, false);
                    Check("preview stages entry beyond normal signature search",
                        File.ReadAllText(Path.Combine(staged, "a.txt")).StartsWith("arcflow-test"));
                }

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
                    var firstLoaded = SpinWait.SpinUntil(() => PreviewHasMessage(hostMessages, m => m[0] == "state"
                            && m[1].StartsWith("1 个文件") && m[1].Contains("解压后")), 8000);
                    string hostDump;
                    lock (hostMessages) hostDump = String.Join(" || ", hostMessages.Select(m => String.Join("|", m)).ToArray());
                    Check("preview host loads first archive off the caller thread", firstLoaded, hostDump);
                    host.SelectArchive(2);
                    Check("preview host switches to second archive",
                        SpinWait.SpinUntil(() => PreviewHasMessage(hostMessages, m => m[0] == "state"
                            && m[1].StartsWith("2 个文件") && m[1].Contains("解压后")), 8000));
                    Check("preview second archive page arrived",
                        SpinWait.SpinUntil(() => PreviewHasMessage(hostMessages,
                            m => m[0] == "items" && m[1] == "0" && m.Contains(secondZip)), 8000));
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
                            m => m[0] == "items" && m[1] == "0" && m.Contains(firstZip)), 8000)
                        && PreviewHasMessageAfter(hostMessages, before,
                            m => m[0] == "state" && m[1].StartsWith("1 个文件") && m[1].Contains("解压后")));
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

        private static void TestPreviewProjectionHost()
        {
            var root = Path.GetDirectoryName(TempPath("preview-projection-host"));
            try
            {
                var fx = Path.Combine(FixtureDir, "fixtures");
                var engineDir = Path.GetDirectoryName(selectedEngine);
                var outDir = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
                var archive = Path.Combine(root, "multi.zip");
                File.Copy(Path.Combine(fx, "multi.zip"), archive);
                var ini = "[set]\r\nzipDir=" + engineDir + "\r\ntargetDir=" + outDir
                    + "\r\nextractToSameNameFolder=0\r\npreviewCache=0\r\npreviewAutoProbe=0\r\n"
                    + "passProbeEnabled=0\r\n[renameName]\r\n1=a<--->x\r\n[renameExt]\r\n1=txt<--->md\r\n"
                    + "[excludeExt]\r\n1=tmp\r\n";
                var config = new ConfigSnapshot("", root, ini);
                var delta = Directory.CreateDirectory(Path.Combine(root, "delta")).FullName;
                File.WriteAllText(Path.Combine(delta, "removed.txt"), "removed");
                Eq("create anti base", 0, RunTool(selectedEngine, "a base.7z removed.txt", delta).ExitCode);
                File.Move(Path.Combine(delta, "removed.txt"), Path.Combine(delta, "kept.txt"));
                Eq("create anti update", 0, RunTool(selectedEngine, "u base.7z -u- -up0q3r2x2y2z2!delta.7z *.txt", delta).ExitCode);
                var diff = Path.Combine(delta, "delta.7z");
                var deltaListing = ArchiveListService.List(diff, null, selectedEngine, 0).Listing;
                Check("preview excludes deletion markers from counts and entries",
                    deltaListing != null && deltaListing.Files == 1 && deltaListing.Entries.Single().Path == "kept.txt");
                var native = PreviewNativeArchive.Run(selectedEngine, diff, "", 0, () => false, outDir, new[] { "kept.txt" });
                Check("native preview preserves item indices across deletion markers",
                    native != null && native.TotalEntries == 1 && File.Exists(Path.Combine(outDir, "kept.txt")));
                var messages = new List<string[]>();
                PreviewStandaloneHost host = null;
                try
                {
                    host = new PreviewStandaloneHost(new[] { archive }, config, 0,
                        action => action(), fields => { lock (messages) messages.Add(fields); });
                    host.SelectArchive(1);
                    Check("preview host projection load state",
                        SpinWait.SpinUntil(() => PreviewHasMessage(messages,
                            m => m[0] == "state" && m[1].StartsWith("2 个文件")), 8000));
                    SpinWait.SpinUntil(() => PreviewHasMessage(messages, m => m[0] == "tree")
                        && PreviewHasMessage(messages, m => m[0] == "items" && m[1] == "0"), 8000);
                    lock (messages)
                    {
                        var state = messages.Last(m => m[0] == "state" && m[1].StartsWith("2 个文件"));
                        Check("preview host restores 4.16 summary/detail/hint",
                            state.Length >= 7 && state[1].Contains("解压后 10 字节")
                            && state[1].Contains("未加密")
                            && state[2] == "包内顶层 2 项（0 个文件夹、2 个文件）"
                            && state[3].Contains("预计结构按当前解压设置计算")
                            && state[3].Contains("已应用改名：a.txt → x.md；b.txt → b.md")
                            && state[5] == "0" && state[6] == "1",
                            "state=" + String.Join("|", state));
                        var tree = messages.Last(m => m[0] == "tree");
                        Check("preview host smart tree destination is target dir",
                            tree[1] == outDir && tree[2] == "", "dest=" + tree[1]);
                        var items = messages.Last(m => m[0] == "items" && m[1] == "0");
                        bool hasX = false, hasB = false, rawA = false, rawB = false;
                        for (var i = 3; i + 7 < items.Length; i += 8)
                        {
                            if (items[i + 2] == "x.md" && items[i + 3] == "a.txt") hasX = true;
                            if (items[i + 2] == "b.md" && items[i + 3] == "b.txt") hasB = true;
                            if (items[i + 3] == "a.txt") rawA = true;
                            if (items[i + 3] == "b.txt") rawB = true;
                        }
                        Check("preview host shows projected names with raw entry paths",
                            hasX && hasB && rawA && rawB,
                            "fields=" + String.Join("|", items));
                    }
                    host.HandleUiMessage(new[] { "extract-file", "a.txt", "x.md", archive });
                    Check("preview extract-file writes projected display name",
                        SpinWait.SpinUntil(() => PreviewHasMessage(messages,
                            m => m[0] == "status" && m[1].StartsWith("已解压此文件：")), 8000)
                        && File.Exists(Path.Combine(outDir, "x.md"))
                        && File.ReadAllText(Path.Combine(outDir, "x.md")).Length > 0
                        && !File.Exists(Path.Combine(outDir, "a.txt")),
                        "out=" + String.Join(",", Directory.GetFiles(outDir).Select(Path.GetFileName).ToArray()));
                    host.HandleUiMessage(new[] { "extract-many", "2", "a.txt", archive, "b.txt", archive });
                    Check("preview extract-many keeps raw entry paths",
                        SpinWait.SpinUntil(() => PreviewHasMessage(messages,
                            m => m[0] == "status" && m[1].StartsWith("已解压 2 个文件到")), 8000)
                        && File.Exists(Path.Combine(outDir, "a.txt"))
                        && File.Exists(Path.Combine(outDir, "b.txt")));
                }
                finally
                {
                    if (host != null) host.Dispose();
                }

                // Same-name folder target path for compound archive suffix (.tar.gz).
                var outSame = Directory.CreateDirectory(Path.Combine(root, "out-same")).FullName;
                var tarGz = Path.Combine(root, "pkg.tar.gz");
                File.Copy(Path.Combine(fx, "multi.zip"), tarGz);
                var sameIni = "[set]\r\nzipDir=" + engineDir + "\r\ntargetDir=" + outSame
                    + "\r\nextractToSameNameFolder=1\r\npreviewCache=0\r\npreviewAutoProbe=0\r\npassProbeEnabled=0\r\n";
                var sameMessages = new List<string[]>();
                PreviewStandaloneHost sameHost = null;
                try
                {
                    sameHost = new PreviewStandaloneHost(new[] { tarGz }, new ConfigSnapshot("", root, sameIni), 0,
                        action => action(), fields => { lock (sameMessages) sameMessages.Add(fields); });
                    sameHost.SelectArchive(1);
                    Check("preview host same-name folder load",
                        SpinWait.SpinUntil(() => PreviewHasMessage(sameMessages,
                            m => m[0] == "state" && m[1].StartsWith("2 个文件")), 8000));
                    SpinWait.SpinUntil(() => PreviewHasMessage(sameMessages, m => m[0] == "tree")
                        && PreviewHasMessage(sameMessages, m => m[0] == "items" && m[1] == "0"), 8000);
                    lock (sameMessages)
                    {
                        var tree = sameMessages.Last(m => m[0] == "tree");
                        var items = sameMessages.Last(m => m[0] == "items" && m[1] == "0");
                        Check("preview host same-name folder uses archive output folder name",
                            tree[1] == Path.Combine(outSame, "pkg")
                            && items.Length >= 11 && items[4] == "folder" && items[5] == "pkg\\",
                            "dest=" + tree[1] + " items=" + String.Join("|", items));
                    }
                }
                finally
                {
                    if (sameHost != null) sameHost.Dispose();
                }

                // Conditional hint when a rename target is an archive extension.
                var condIni = "[set]\r\nzipDir=" + engineDir + "\r\ntargetDir=" + outDir
                    + "\r\nextractToSameNameFolder=0\r\npreviewCache=0\r\npreviewAutoProbe=0\r\n"
                    + "passProbeEnabled=0\r\n[renameExt]\r\n1=txt<--->zip\r\n";
                var condMessages = new List<string[]>();
                PreviewStandaloneHost condHost = null;
                try
                {
                    condHost = new PreviewStandaloneHost(new[] { archive }, new ConfigSnapshot("", root, condIni), 0,
                        action => action(), fields => { lock (condMessages) condMessages.Add(fields); });
                    condHost.SelectArchive(1);
                    Check("preview host conditional load",
                        SpinWait.SpinUntil(() => PreviewHasMessage(condMessages,
                            m => m[0] == "state" && m[1].StartsWith("2 个文件")), 8000));
                    SpinWait.SpinUntil(() => PreviewHasMessage(condMessages,
                        m => m[0] == "items" && m[1] == "0"), 8000);
                    lock (condMessages)
                    {
                        var state = condMessages.Last(m => m[0] == "state" && m[1].StartsWith("2 个文件"));
                        var items = condMessages.Last(m => m[0] == "items" && m[1] == "0");
                        Check("preview host conditional hint and blocked archive-extension rename",
                            state[3] == "目录为预计结果。需读取文件内容的改名、嵌套解压及同名冲突以实际结果为准。"
                            && !state[3].Contains("已应用改名")
                            && items.Contains("a.txt") && items.Contains("b.txt")
                            && !items.Contains("a.zip"),
                            "hint=" + state[3] + " items=" + String.Join("|", items));
                    }
                }
                finally
                {
                    if (condHost != null) condHost.Dispose();
                }

                // Encrypted archive locked summary/hint plus manual password unlock.
                var hpZip = Path.Combine(fx, "secret-header.7z");
                var lockedIni = "[set]\r\nzipDir=" + engineDir + "\r\ntargetDir=" + outDir
                    + "\r\nextractToSameNameFolder=0\r\npreviewCache=0\r\npreviewAutoProbe=0\r\n"
                    + "passProbeEnabled=0\r\n";
                var lockedMessages = new List<string[]>();
                PreviewStandaloneHost lockedHost = null;
                try
                {
                    lockedHost = new PreviewStandaloneHost(new[] { hpZip }, new ConfigSnapshot("", root, lockedIni), 0,
                        action => action(), fields => { lock (lockedMessages) lockedMessages.Add(fields); });
                    lockedHost.SelectArchive(1);
                    Check("preview host locked state load",
                        SpinWait.SpinUntil(() => PreviewHasMessage(lockedMessages,
                            m => m[0] == "state" && m[1] == "已加密 · 目录需要密码"), 8000));
                    SpinWait.SpinUntil(() => PreviewHasMessage(lockedMessages, m => m[0] == "tree"), 8000);
                    lock (lockedMessages)
                    {
                        var state = lockedMessages.Last(m => m[0] == "state" && m[1] == "已加密 · 目录需要密码");
                        var tree = lockedMessages.Last(m => m[0] == "tree");
                        Check("preview host locked summary/detail/hint old texts",
                            state[2] == "将自动尝试密码库，命中后查看文件数、大小和结构。"
                            && state[3] == "此处输入的密码仅用于预览。"
                            && state[4] == "0" && state[5] == "1" && state[6] == "0"
                            && tree[2] == "需要密码才能查看目录",
                            "state=" + String.Join("|", state) + " tree=" + String.Join("|", tree));
                    }
                    lockedHost.HandleUiMessage(new[] { "unlock", "ArcFlowPass!" });
                    Check("preview host manual unlock loads projected tree",
                        SpinWait.SpinUntil(() => PreviewHasMessage(lockedMessages,
                            m => m[0] == "state" && m[1].StartsWith("1 个文件")), 12000)
                        && SpinWait.SpinUntil(() => PreviewHasMessage(lockedMessages,
                            m => m[0] == "items" && m[1] == "0" && m.Contains("a.txt")), 8000));
                }
                finally
                {
                    if (lockedHost != null) lockedHost.Dispose();
                }

                // Background nested expansion projects inner rules and keeps raw paths.
                var nestedZip = Path.Combine(fx, "nested.zip");
                var nestedIni = "[set]\r\nzipDir=" + engineDir + "\r\ntargetDir=" + outDir
                    + "\r\nextractToSameNameFolder=0\r\npreviewCache=0\r\npreviewAutoProbe=1\r\n"
                    + "nesting=1\r\nembeddedAuto=0\r\npassProbeEnabled=0\r\n"
                    + "[renameName]\r\n1=deep<--->renamed\r\n";
                var nestedMessages = new List<string[]>();
                PreviewStandaloneHost nestedHost = null;
                try
                {
                    nestedHost = new PreviewStandaloneHost(new[] { nestedZip }, new ConfigSnapshot("", root, nestedIni), 0,
                        action => action(), fields => { lock (nestedMessages) nestedMessages.Add(fields); });
                    nestedHost.SelectArchive(1);
                    Check("preview host nested projection load",
                        SpinWait.SpinUntil(() => PreviewHasMessage(nestedMessages,
                            m => m[0] == "state" && m[1].StartsWith("1 个文件")), 12000)
                        && SpinWait.SpinUntil(() => PreviewHasMessage(nestedMessages,
                            m => m[0] == "items" && m[1] == "0"), 8000));
                    string nodeId = null;
                    lock (nestedMessages)
                    {
                        var items = nestedMessages.Last(m => m[0] == "items" && m[1] == "0");
                        for (var i = 3; i + 7 < items.Length; i += 8)
                            if (items[i + 1] == "nested" && items[i + 2] == "inner.zip")
                                nodeId = items[i];
                    }
                    Check("preview host nested node projected after auto expand",
                        nodeId != null && PreviewHasMessage(nestedMessages, m => m[0] == "progress"
                            && m[1].Contains("inner.zip") && m[5] == "activity"), "id=" + nodeId);
                    if (nodeId != null)
                    {
                        var beforeNested = 0;
                        lock (nestedMessages) beforeNested = nestedMessages.Count;
                        nestedHost.HandleUiMessage(new[] { "expand", nodeId });
                        Check("preview host nested children page applies inner rename rules",
                            SpinWait.SpinUntil(() => PreviewHasMessageAfter(nestedMessages, beforeNested,
                                m => m[0] == "items" && m[1] == nodeId), 8000));
                        lock (nestedMessages)
                        {
                            var page = nestedMessages.Skip(beforeNested)
                                .Last(m => m[0] == "items" && m[1] == nodeId);
                            bool renamed = false, rawKept = false;
                            for (var i = 3; i + 7 < page.Length; i += 8)
                            {
                                if (page[i + 2] == "renamed.txt") renamed = true;
                                if (page[i + 2] == "renamed.txt" && page[i + 3] == "deep.txt"
                                    && page[i + 4] != nestedZip && page[i + 4].Length > 0) rawKept = true;
                            }
                            Check("preview nested child keeps raw entry and archive path",
                                renamed && rawKept, "page=" + String.Join("|", page));
                        }
                    }
                }
                finally
                {
                    if (nestedHost != null) nestedHost.Dispose();
                }

                var manualMessages = new List<string[]>();
                var manualConfig = new ConfigSnapshot("", root, nestedIni.Replace("nesting=1", "nesting=0"));
                System.Diagnostics.ProcessStartInfo started = null;
                using (var manual = new PreviewStandaloneHost(new[] { nestedZip }, manualConfig, 936,
                    action => action(), fields => { lock (manualMessages) manualMessages.Add(fields); },
                    start => { started = start; }))
                {
                    manual.SelectArchive(1);
                    Check("preview respects disabled nesting without disabling manual expansion",
                        SpinWait.SpinUntil(() => PreviewHasMessage(manualMessages,
                            m => m[0] == "items" && m[4] == "archive" && m[5] == "inner.zip"), 8000)
                        && PreviewHasMessage(manualMessages, m => m[0] == "embedded" && m[2].Contains("嵌套设置")));
                    manual.HandleUiMessage(new[] { "extract" });
                    Check("preview launches interactive x with original source and code page then closes",
                        SpinWait.SpinUntil(() => PreviewHasMessage(manualMessages, m => m[0] == "close"), 8000)
                        && started != null && Path.GetFileName(started.FileName) == "ArcFlow.exe"
                        && started.Arguments == "x --code-page=936 -- \"" + nestedZip + "\"");
                }

                // English preview strings come from the shared TSV resources.
                var enMessages = new List<string[]>();
                var previousLanguage = Localization.Current;
                PreviewStandaloneHost enHost = null;
                try
                {
                    Localization.SetCurrent("en");
                    enHost = new PreviewStandaloneHost(new[] { archive }, config, 0,
                        action => action(), fields => { lock (enMessages) enMessages.Add(fields); });
                    enHost.SelectArchive(1);
                    Check("preview host english load",
                        SpinWait.SpinUntil(() => PreviewHasMessage(enMessages,
                            m => m[0] == "state" && m[1].StartsWith("2 file(s)")), 8000));
                    lock (enMessages)
                    {
                        var state = enMessages.Last(m => m[0] == "state" && m[1].StartsWith("2 file(s)"));
                        Check("preview host english summary/detail/hint localized",
                            state[1].Contains("Extracted size 10 B") && state[1].Contains("Not encrypted")
                            && state[2] == "2 item(s) at archive root (0 folder(s), 2 file(s))"
                            && state[3].Contains("Planned structure is calculated from current extraction settings")
                            && state[3].Contains("Rename applied: a.txt → x.md; b.txt → b.md"),
                            "state=" + String.Join("|", state));
                    }
                }
                finally
                {
                    if (enHost != null) enHost.Dispose();
                    Localization.SetCurrent(previousLanguage);
                }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        }
    }
}
