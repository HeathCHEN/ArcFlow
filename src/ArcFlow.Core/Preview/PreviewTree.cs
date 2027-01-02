using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;

namespace ArcFlow.Core.Preview
{
    public sealed class PreviewBudget
    {
        private readonly int nested, candidates, embedded;
        private readonly long bytes;
        public int Expanded { get; private set; }
        public int Attempts { get; private set; }
        public int EmbeddedAttempts { get; private set; }
        public TimeSpan PasswordTime { get; private set; }

        public PreviewBudget(ConfigSnapshot config)
        {
            nested = Math.Max(1, config.GetInt("previewMaxNested", 30));
            candidates = Math.Max(1, config.GetInt("previewMaxProbeCandidates", 60));
            embedded = Math.Max(0, config.GetInt("previewMaxEmbeddedProbes", 12));
            bytes = Math.Max(1, config.GetInt("previewMaxProbeMB", 10240)) * 1048576L;
            PasswordTime = TimeSpan.FromSeconds(Math.Max(1, config.GetInt("previewPasswordBudgetSec", 15)));
        }

        public bool Exhausted { get { return Expanded >= nested || Attempts >= candidates; } }
        public bool ExceedsSize(long size) { return size > bytes; }

        public bool TryBeginProbe(bool carrier, long size)
        {
            string reason;
            return TryBeginProbe(carrier, size, out reason);
        }

        public bool TryBeginProbe(bool carrier, long size, out string reason)
        {
            reason = Expanded >= nested ? "limit"
                : Attempts >= candidates || (carrier && embedded > 0 && EmbeddedAttempts >= embedded) ? "budget"
                : size <= 0 ? "unreadable" : ExceedsSize(size) ? "size" : "";
            if (reason != "") return false;
            Attempts++;
            if (carrier) EmbeddedAttempts++;
            return true;
        }

        internal void Charge(TimeSpan elapsed) { PasswordTime -= elapsed; }
        public void MarkExpanded() { Expanded++; }
    }

    public sealed class PreviewItem
    {
        public string Id { get; internal set; }
        public string ParentId { get; internal set; }
        public string Type { get; internal set; }
        public string Header { get; internal set; }
        // Original archive-relative path (never projected). Extraction/open/inner
        // preview use these raw paths; tree structure and Header come from projection.
        public string EntryPath { get; internal set; }
        public string ArchivePath { get; internal set; }
        public long Size { get; internal set; }
        public string Time { get; internal set; }
        // 已验证并解开该内层/内藏压缩包的密码（仅用于预览窗口的密码标签；不写日志/缓存）。
        public string Password { get; set; }
        public int Depth { get; internal set; }
        internal readonly List<PreviewItem> Items = new List<PreviewItem>();
        public IEnumerable<PreviewItem> Children { get { return Items.AsReadOnly(); } }
    }

    // The index and the parent's list share one stable object, even on manual expansion.
    public sealed class PreviewTree
    {
        private readonly Dictionary<string, PreviewItem> index = new Dictionary<string, PreviewItem>();
        private readonly Dictionary<string, int> offsets = new Dictionary<string, int>();
        private readonly Dictionary<string, string> pages = new Dictionary<string, string>();
        private IList<string> archiveExts;
        private int nextId;
        public readonly PreviewItem Root = new PreviewItem { Id = "0", Depth = -1 };

        public PreviewTree(ArchiveListing listing, Func<bool> cancel)
        {
            index.Add(Root.Id, Root);
            Attach(Root, listing, cancel);
        }

        // Build the read-only display tree from the projected "planned extraction
        // structure". Raw entry paths stay on every node for extraction/expansion.
        public PreviewTree(PreviewProjectionResult plan, Func<bool> cancel)
        {
            if (plan == null) throw new ArgumentNullException("plan");
            archiveExts = plan.ArchiveExts == null ? null : new List<string>(plan.ArchiveExts);
            index.Add(Root.Id, Root);
            if (cancel != null && cancel()) throw new OperationCanceledException();
            AttachProjectedChildren(Root, plan.Items, plan.Archive, cancel);
        }

        public bool AttachProjected(PreviewItem parent, IEnumerable<PreviewProjectedNode> items, string archivePath, Func<bool> cancel)
        {
            if (parent == null || Find(parent.Id) != parent || parent.Items.Count != 0 ||
                (parent != Root && parent.Type != "archive" && parent.Type != "leaf"))
                throw new InvalidOperationException();
            var list = items == null ? new List<PreviewProjectedNode>() : new List<PreviewProjectedNode>(items);
            if (list.Count == 0) return false;
            AttachProjectedChildren(parent, list, archivePath, cancel);
            if (parent != Root) parent.Type = "nested";
            return true;
        }

        private void AttachProjectedChildren(PreviewItem parent, IEnumerable<PreviewProjectedNode> items,
            string archivePath, Func<bool> cancel)
        {
            var pending = new List<PreviewItem>();
            foreach (var projected in items)
            {
                if (cancel != null && cancel()) throw new OperationCanceledException();
                if (projected == null) continue;
                AddProjected(parent, projected, archivePath, pending, cancel);
            }
            foreach (var child in pending)
                index.Add(child.Id, child);
        }

        private void AddProjected(PreviewItem parent, PreviewProjectedNode projected, string archivePath,
            List<PreviewItem> pending, Func<bool> cancel)
        {
            var rawPath = (projected.RawPath ?? "").Replace('/', '\\').TrimEnd('\\');
            var expandable = projected.Folder && projected.Items != null && projected.Items.Count > 0;
            string type;
            if (expandable) type = "folder";
            else if (!projected.Folder && IsArchivePath(rawPath)) type = "archive";
            else type = "leaf";
            var node = new PreviewItem
            {
                Id = (++nextId).ToString(),
                ParentId = parent.Id,
                Type = type,
                Header = projected.Folder ? projected.Name + "\\" : projected.Name,
                EntryPath = rawPath,
                ArchivePath = archivePath ?? "",
                Size = projected.Folder ? 0 : projected.Size,
                Time = projected.Folder ? "" : projected.Time ?? "",
                Depth = parent.Depth + 1
            };
            parent.Items.Add(node);
            pending.Add(node);
            if (projected.Folder && projected.Items != null && projected.Items.Count > 0)
            {
                foreach (var child in projected.Items)
                {
                    if (cancel != null && cancel()) throw new OperationCanceledException();
                    if (child != null) AddProjected(node, child, archivePath, pending, cancel);
                }
            }
        }

        private bool IsArchivePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            return ArchiveExtensions.IsArchiveExt(ext, archiveExts);
        }

        public PreviewItem Find(string id)
        {
            PreviewItem item;
            return index.TryGetValue(id, out item) ? item : null;
        }

        public static bool RequiresOpenConfirmation(string entryPath)
        {
            return Regex.IsMatch(entryPath, @"\.(exe|com|bat|cmd|ps1|psm1|vbs|vbe|js|jse|wsf|wsh|msi|msp|scr|lnk|reg|hta|pif|url|scf|cpl|msc|jar|xll|diagcab|application|appref-ms|settingcontent-ms|search-ms|website|contact|library-ms)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        public static bool SafeEntry(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) return false;
            foreach (var component in path.Replace('/', '\\').Split('\\'))
                if (component.Length == 0 || component.EndsWith(".") || component.EndsWith(" ") ||
                    component.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    Regex.IsMatch(component, @"(?i)^(con|prn|aux|nul|conin\$|conout\$|com[0-9¹²³]|lpt[0-9¹²³])\s*(\.|$)"))
                    return false;
            return true;
        }

        public void Attach(PreviewItem parent, ArchiveListing listing, Func<bool> cancel)
        {
            if (parent == null || Find(parent.Id) != parent || parent.Items.Count != 0 ||
                (parent != Root && parent.Type != "archive" && parent.Type != "leaf"))
                throw new InvalidOperationException();
            var folders = new Dictionary<string, PreviewItem>(StringComparer.Ordinal);
            var pending = new List<PreviewItem>();
            var top = new List<PreviewItem>();
            foreach (var entry in listing.Entries)
            {
                if (cancel != null && cancel()) throw new OperationCanceledException();
                var raw = (entry.Path ?? "").Replace('/', '\\').TrimEnd('\\');
                if (!SafeEntry(raw)) continue;
                var parts = raw.Split('\\');
                if (parts.Length > 128) continue;
                var ancestor = parent;
                var prefix = "";
                for (int i = 0; i < parts.Length; i++)
                {
                    var part = parts[i];
                    prefix = prefix == "" ? part : prefix + "\\" + part;
                    bool folder = i < parts.Length - 1 || entry.Folder;
                    PreviewItem existing;
                    if (folder && folders.TryGetValue(prefix, out existing)) { ancestor = existing; continue; }
                    var node = new PreviewItem {
                        Id = (++nextId).ToString(), ParentId = ancestor.Id, EntryPath = prefix,
                        Type = folder ? "folder" : ArchiveExtensions.IsArchiveExt(Path.GetExtension(part).TrimStart('.').ToLowerInvariant()) ? "archive" : "leaf",
                        ArchivePath = listing.Archive, Header = folder ? part + "\\" : part,
                        Size = folder ? 0 : entry.Size, Time = folder ? "" : entry.Time ?? "", Depth = parent.Depth + 1
                    };
                    pending.Add(node);
                    (ancestor == parent ? top : ancestor.Items).Add(node);
                    if (folder) folders.Add(prefix, node);
                    ancestor = node;
                }
            }
            parent.Items.AddRange(top);
            foreach (var child in pending) index.Add(child.Id, child);
            if (parent != Root) parent.Type = "nested";
        }

        public List<PreviewItem> Page(string id, bool more, int size, out string parentId)
        {
            parentId = id;
            if (more)
            {
                if (!pages.TryGetValue(id, out parentId)) return null;
                pages.Remove(id);
            }
            else if (offsets.ContainsKey(id)) return null;
            var parent = Find(parentId);
            if (parent == null) return null;
            int offset;
            offsets.TryGetValue(parentId, out offset);
            int count = Math.Min(parent.Items.Count - offset, Math.Max(1, size));
            var page = parent.Items.GetRange(offset, count);
            offsets[parentId] = offset += count;
            if (offset < parent.Items.Count)
            {
                var token = "more-" + (++nextId);
                pages.Add(token, parentId);
                page.Add(new PreviewItem { Id = token, ParentId = parentId, Type = "more", Header = "加载更多…",
                    ArchivePath = "", EntryPath = "", Time = "" });
            }
            return page;
        }
    }
}
