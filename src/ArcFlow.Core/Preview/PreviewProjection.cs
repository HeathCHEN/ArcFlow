using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;

namespace ArcFlow.Core.Preview
{
    // Options mirror the extraction request fields that affect the projected output
    // tree. PreviewStandaloneHost uses the old 4.16 desktop defaults (rules from ini,
    // layout from extractToSameNameFolder); callers/tests may override them.
    public sealed class PreviewProjectionOptions
    {
        public ConfigSnapshot Config;
        public bool RulesOn = true;
        public string Layout = "";
        public string FolderName = "";
        public string OutputDir = "";
        public List<string> Excludes = new List<string>();
        public Dictionary<string, string> RenameExt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public PreviewProjectionOptions() { }
        public PreviewProjectionOptions(ConfigSnapshot config) { Config = config; }

        internal string EffectiveLayout
        {
            get
            {
                if (!string.IsNullOrEmpty(Layout)) return Layout;
                return Config != null && Config.GetBool("extractToSameNameFolder") ? "archive-name" : "smart";
            }
        }
    }

    public sealed class PreviewRenameRecord
    {
        public string From = "";
        public string To = "";
    }

    public sealed class PreviewProjectedNode
    {
        public string Name = "";
        public bool Folder;
        public string RawPath = "";
        public long Size;
        public string Time = "";
        public bool Encrypted;
        public List<PreviewProjectedNode> Items = new List<PreviewProjectedNode>();
    }

    public sealed class PreviewListingStats
    {
        public int Files;
        public long Bytes;
        public bool Unknown;
        public int TopItems;
        public int TopFolders;
        public int TopFiles;
    }

    public sealed class PreviewProjectionResult
    {
        public string Archive = "";
        public string Destination = "";
        public string TargetPath = "";
        internal int ExistingItems;
        public string Layout = "";
        public string FolderName = "";
        public List<string> ArchiveExts = new List<string>();
        public PreviewListingStats Stats = new PreviewListingStats();
        public List<PreviewProjectedNode> Items = new List<PreviewProjectedNode>();
        public List<PreviewRenameRecord> Renames = new List<PreviewRenameRecord>();
        public bool Conditional;
    }

    // SmartZip 4.16 ArchivePreview/LoadTree.ahk PlanOutput/ProjectChildren 的 C# 迁移。
    // This is the single source of truth for the "planned extraction structure" shown
    // by preview; tree nodes keep original archive entry paths for extraction/open/inner
    // preview while their display names and hierarchy are projected.
    public sealed class PreviewProjector
    {
        private sealed class RawNode
        {
            public string Name = "";
            public bool Folder;
            public string RawPath = "";
            public long Size;
            public string Time = "";
            public bool Encrypted;
            public List<RawNode> Items = new List<RawNode>();
            public Dictionary<string, RawNode> Dirs = new Dictionary<string, RawNode>(StringComparer.Ordinal);
            public int Files;
            public long Bytes;
            public bool Unknown;
        }

        private sealed class ProjectedChildren
        {
            public readonly List<PreviewProjectedNode> Items = new List<PreviewProjectedNode>();
            public int Files;
            public PreviewProjectedNode OnlyFile;
        }

        private readonly PreviewProjectionOptions options;
        private readonly List<OutputRenameRule> renameExt, renameName, renameExp;
        private readonly List<Regex> deletePatterns;
        private readonly List<Regex> excludePatterns;
        private readonly List<string> archiveExts;

        public bool Conditional { get; private set; }
        public List<PreviewRenameRecord> Renames { get; private set; }

        public PreviewProjector(PreviewProjectionOptions options)
        {
            this.options = options ?? new PreviewProjectionOptions();
            Renames = new List<PreviewRenameRecord>();
            archiveExts = OutputRules.ArchiveExtList(this.options.Config);
            renameExt = OutputRules.ParseRenameRules(this.options.Config, "renameExt", this.options.RulesOn, this.options.RenameExt);
            renameName = OutputRules.ParseRenameRules(this.options.Config, "renameName", this.options.RulesOn);
            renameExp = OutputRules.ParseRenameRules(this.options.Config, "renameExp", this.options.RulesOn);
            deletePatterns = OutputRules.ParseDeleteRegexes(this.options.Config, this.options.RulesOn);
            excludePatterns = OutputRules.ParseExcludePatterns(this.options.Config, this.options.RulesOn, this.options.Excludes);
        }

        public void MarkConditional() { Conditional = true; }

        public PreviewListingStats Summarize(ArchiveListing listing)
        {
            var raw = BuildRawTree(listing);
            return new PreviewListingStats
            {
                Files = raw.Files,
                Bytes = raw.Bytes,
                Unknown = raw.Unknown,
                TopItems = raw.Items.Count,
                TopFolders = raw.Dirs.Count,
                TopFiles = raw.Items.Count - raw.Dirs.Count
            };
        }

        public PreviewProjectionResult BuildRoot(string archive, ArchiveListing listing)
        {
            Conditional = false;
            Renames.Clear();
            var raw = BuildRawTree(listing);
            var result = new PreviewProjectionResult
            {
                Archive = archive ?? "",
                Destination = ResolveDestination(archive ?? ""),
                Layout = options.EffectiveLayout,
                FolderName = options.FolderName ?? "",
                ArchiveExts = new List<string>(archiveExts),
                Stats = Summarize(raw)
            };
            var projected = ProjectChildren(raw);
            var items = projected.Items;
            var targetPath = result.Destination;
            if (items.Count > 0)
            {
                var layout = result.Layout;
                var direct = layout == "direct";
                // 4.16 smart/same-name-folder: collapse a single top-level item OR a
                // single file anywhere in the archive before placing it.
                if (!direct && (items.Count == 1 || projected.Files == 1))
                {
                    var only = projected.Files == 1 ? projected.OnlyFile : items[0];
                    if (only != null) items = new List<PreviewProjectedNode> { only };
                }
                var wrap = !direct && !(layout == "smart" && string.IsNullOrEmpty(result.FolderName));
                if (wrap)
                {
                    var folderName = OutputRules.ArchiveOutputFolderName(archive ?? "", layout, result.FolderName);
                    var prefix = result.Destination.TrimEnd('\\') + "\\";
                    var folderPath = OutputRules.PathDupl(prefix + folderName, true);
                    var wrappedName = Path.GetFileName(folderPath);
                    if (wrappedName != folderName) result.ExistingItems++;
                    items = new List<PreviewProjectedNode>
                    {
                        new PreviewProjectedNode { Name = wrappedName, Folder = true, Items = items, RawPath = "" }
                    };
                    targetPath = folderPath;
                }
                else
                {
                    for (var i = 0; i < items.Count; i++)
                    {
                        var item = items[i];
                        var dupped = OutputRules.PathDupl(Path.Combine(result.Destination, item.Name), item.Folder);
                        if (Path.GetFileName(dupped) != item.Name) result.ExistingItems++;
                        item.Name = Path.GetFileName(dupped);
                    }
                    targetPath = result.Destination;
                }
            }
            result.Items = items;
            result.TargetPath = targetPath;
            result.Renames.AddRange(Renames);
            result.Conditional = Conditional;
            return result;
        }

        // Nested archives in 4.16 BuildExpandedNode only project their children
        // (exclude/delete/rename/empty-folder) and do not apply outer layout again.
        public List<PreviewProjectedNode> ProjectInner(ArchiveListing listing)
        {
            var raw = BuildRawTree(listing);
            return ProjectChildren(raw).Items;
        }

        private PreviewListingStats Summarize(RawNode raw)
        {
            return new PreviewListingStats
            {
                Files = raw.Files,
                Bytes = raw.Bytes,
                Unknown = raw.Unknown,
                TopItems = raw.Items.Count,
                TopFolders = raw.Dirs.Count,
                TopFiles = raw.Items.Count - raw.Dirs.Count
            };
        }

        private string ResolveDestination(string archive)
        {
            var fallback = Path.GetDirectoryName(archive) ?? "";
            string configured = "";
            if (!string.IsNullOrEmpty(options.OutputDir))
                configured = options.Config != null ? options.Config.ResolvePathValue(options.OutputDir) : options.OutputDir;
            else if (options.Config != null)
                configured = options.Config.ResolvePath("targetDir");
            if (string.IsNullOrEmpty(configured)) return fallback;
            var candidate = Regex.IsMatch(configured, @"^[a-zA-Z]:\\$") ? configured : configured.TrimEnd('\\');
            return Directory.Exists(candidate) ? candidate : fallback;
        }

        private RawNode BuildRawTree(ArchiveListing listing)
        {
            var root = new RawNode { Folder = true, Name = "" };
            if (listing == null || listing.Entries == null) return root;
            foreach (var entry in listing.Entries)
            {
                if (entry == null) continue;
                var raw = (entry.Path ?? "").Replace('/', '\\').TrimEnd('\\');
                if (!PreviewTree.SafeEntry(raw)) continue;
                var parts = raw.Split('\\');
                if (parts.Length > 128) continue;
                var folder = root;
                var entryTime = entry.Time ?? "";
                for (var i = 0; i < parts.Length; i++)
                {
                    var part = parts[i];
                    var last = i == parts.Length - 1;
                    if (!entry.Folder)
                    {
                        folder.Files++;
                        folder.Bytes = CheckedBytes(folder.Bytes, Math.Max(0, entry.Size));
                        folder.Unknown = folder.Unknown || entry.Size < 0;
                        if (last)
                        {
                            folder.Items.Add(new RawNode
                            {
                                Name = part, Folder = false, RawPath = raw, Size = Math.Max(0, entry.Size),
                                Time = entryTime, Encrypted = entry.Encrypted
                            });
                            break;
                        }
                    }
                    if (entryTime != "" && (folder.Time == "" || string.CompareOrdinal(entryTime, folder.Time) > 0))
                        folder.Time = entryTime;
                    RawNode child;
                    if (!folder.Dirs.TryGetValue(part, out child))
                    {
                        child = new RawNode { Name = part, Folder = true };
                        folder.Dirs[part] = child;
                        folder.Items.Add(child);
                    }
                    folder = child;
                }
            }
            return root;
        }

        private static long CheckedBytes(long bytes, long add)
        {
            if (add <= 0) return bytes;
            return bytes > Int64.MaxValue - add ? Int64.MaxValue : bytes + add;
        }

        private ProjectedChildren ProjectChildren(RawNode parent)
        {
            var result = new ProjectedChildren();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in parent.Items)
            {
                // 4.16 ProjectChildren filters folders with no known bytes (empty dirs).
                if (entry.Folder && entry.Bytes == 0 && !entry.Unknown) continue;
                if (IsExcluded(entry.Name)) continue;
                if (IsDeleted(entry.Name)) continue;
                var name = OutputRules.RenameOutputName(entry.Name, entry.Folder,
                    () => false, renameExt, renameName, renameExp, archiveExts,
                    () => Conditional = true);
                if (string.IsNullOrEmpty(name) || names.Contains(name) || !OutputRules.ValidOutputName(name))
                    Conditional = true;
                if (string.IsNullOrEmpty(name)) name = entry.Name;
                if (name != entry.Name)
                    Renames.Add(new PreviewRenameRecord { From = entry.Name, To = name });
                names.Add(name);
                PreviewProjectedNode node;
                if (entry.Folder)
                {
                    var child = ProjectChildren(entry);
                    node = new PreviewProjectedNode { Name = name, Folder = true, RawPath = entry.RawPath, Items = child.Items };
                    result.Files += child.Files;
                    if (child.Files == 1) result.OnlyFile = child.OnlyFile;
                }
                else
                {
                    node = new PreviewProjectedNode
                    {
                        Name = name, Folder = false, RawPath = entry.RawPath, Size = entry.Size,
                        Time = entry.Time, Encrypted = entry.Encrypted
                    };
                    result.Files++;
                    result.OnlyFile = node;
                }
                result.Items.Add(node);
            }
            return result;
        }

        private bool IsExcluded(string name)
        {
            foreach (var pattern in excludePatterns)
                if (pattern.IsMatch(name)) return true;
            return false;
        }

        private bool IsDeleted(string name)
        {
            foreach (var pattern in deletePatterns)
                if (pattern.IsMatch(name)) return true;
            return false;
        }
    }
}
