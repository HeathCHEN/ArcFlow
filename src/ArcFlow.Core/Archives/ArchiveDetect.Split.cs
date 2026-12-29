using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Text.RegularExpressions;

namespace ArcFlow.Core.Archives
{
    public sealed class VolumeSet
    {
        public string First = "";
        public bool FirstExists;
        public bool IsFirst;
        public List<string> Volumes = new List<string>();
        public List<string> Missing = new List<string>();
        public List<string> Zero = new List<string>();
        public string Kind = "";
        public bool Complete;
        public string Signature = "";
        public string ZipBase = "";
        public VolumeSnapshot Snapshot { get; internal set; }
        public bool CompleteKnown { get { return Snapshot != null && Snapshot.CompleteKnown; } }
        public string Reason { get { return Snapshot == null ? "" : Snapshot.Reason; } }
        public bool CanProbe { get { return Snapshot != null && Snapshot.CanProbe; } }
    }

    public sealed class VolumeMeta
    {
        public string Kind = "";
        public string Format = "";
        public bool IsVolume;
        public long Index;
        public long Total;
        public bool NeedsMore;
        public bool HeaderEncrypted;
        public long TotalBytes;
    }

    public sealed class VolumeMember
    {
        public long Index;
        public string Path = "";
        public long Size;
        public bool NeedsMore;
    }

    public sealed class SplitInspectResult
    {
        public bool IsVolume;
        public bool Complete;
        public string First = "";
        public bool FirstExists;
        public string Kind = "";
        public List<string> Missing = new List<string>();
        public List<string> Zero = new List<string>();
        public string Reason = "";
        public SplitVolumeInfoResult Content;
        public VolumeSet Vol;
        public VolumeMeta Meta;
        public List<VolumeMember> Members = new List<VolumeMember>();
        public string Dir = "";
        public string BaseName = "";
        public string Format = "";
        public long ExpectedBytes;
        public VolumeSnapshot Snapshot { get { return Vol.Snapshot; } }
        public bool CompleteKnown { get { return Snapshot.CompleteKnown; } }
        public bool CanProbe { get { return Snapshot.CanProbe; } }
        public string Signature { get { return Snapshot.Signature; } }
    }

    public static partial class ArchiveDetect
    {
        private static string PadNumber(int number, int width)
        {
            var text = number.ToString(CultureInfo.InvariantCulture);
            while (text.Length < width) text = "0" + text;
            return text;
        }

        private static string DirOf(string path)
        {
            var dir = Path.GetDirectoryName(path);
            return string.IsNullOrEmpty(dir) ? Environment.CurrentDirectory : dir;
        }

        private static string Lower(string s) { return (s ?? "").ToLowerInvariant(); }

        private static List<VolumeMemberSnapshot> Observe(IEnumerable<string> paths)
        {
            return paths.Select((p, i) => new VolumeMemberSnapshot(p, i + 1, false)).ToList();
        }

        public static string VolumeSetSignature(List<string> volumes, List<string> missing)
        {
            return VolumeSnapshot.ComputeSignature(Observe(volumes), missing);
        }

        public static VolumeSet MakeVolumeSet(string first, List<string> volumes, List<string> missing, List<string> zero, string kind)
        {
            return new VolumeSnapshot(first, File.Exists(first), kind, Observe(volumes), missing, zero, 0, "", "")
                .ForSelection(null);
        }

        public static VolumeSet VolumeSetFinish(string path, string first, List<string> volumes, List<string> missing, string kind)
        {
            return new VolumeSnapshot(first, File.Exists(first), kind, Observe(volumes), missing, new string[0], 0, "", "")
                .ForSelection(path);
        }

        public static string SplitBrowserBase(string name)
        {
            var m = Regex.Match(name ?? "", "^(.*?)[ \\t]*[\\(\\（]\\d{1,3}[\\)\\）]$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var b = m.Groups[1].Value.TrimEnd(' ', '\t');
                if (b != "") return b;
            }
            return "";
        }

        public static EmbeddedArchive.SplitRejectInfo SplitPartRejectInfo(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) return null;
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    return EmbeddedArchive.SplitPartRejectInfo(path, f, f.Length);
            }
            catch { return null; }
        }

        public static bool ZipMainLooksSplit(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            var content = EmbeddedArchive.SplitVolumeInfo(path);
            return content.Detected && content.Kind == "zip-split";
        }

        public static bool HasFileMagic(string path, string kind)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path) || new FileInfo(path).Length < 8) return false;
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var h = EmbeddedArchive.ReadAt(f, 0, 8);
                    if (h.Length < 8) return false;
                    if (kind == "rar5") return h[0] == 0x52 && h[1] == 0x61 && h[2] == 0x72 && h[3] == 0x21 && h[4] == 0x1A && h[5] == 0x07 && h[6] == 0x01 && h[7] == 0x00;
                    if (kind == "rar4") return h[0] == 0x52 && h[1] == 0x61 && h[2] == 0x72 && h[3] == 0x21 && h[4] == 0x1A && h[5] == 0x07 && h[6] == 0x00;
                    return false;
                }
            }
            catch { return false; }
        }

        public static string GroupBaseName(string path, string kind = "")
        {
            var name = Path.GetFileName(path);
            var m = Regex.Match(name, "^(.*)\\.part\\d+\\.rar$", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value;
            m = Regex.Match(name, "^(.*)\\.(?:[0-9]{3,})$", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value;
            m = Regex.Match(name, "^(.*)\\.(?:zip|z[0-9]{2,})$", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value;
            m = Regex.Match(name, "^(.*)\\.(?:rar|[r-z]\\d\\d)$", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value;
            var b = Path.GetFileNameWithoutExtension(path);
            return b != "" ? b : name;
        }

        public static List<string> FileNames(List<string> paths)
        {
            return paths.Select(p => Path.GetFileName(p)).ToList();
        }

        private static bool HasName(List<string> names, string name)
        {
            foreach (var value in names)
                if (Lower(value) == Lower(name)) return true;
            return false;
        }

        public static string JoinNames(List<string> names, int limit = 5)
        {
            var text = "";
            for (var i = 0; i < names.Count; i++)
            {
                if (i + 1 > limit)
                {
                    text += " 等 " + names.Count + " 个";
                    break;
                }
                text += (text != "" ? "、" : "") + names[i];
            }
            return text;
        }

        public static long SetSize(VolumeSet vol)
        {
            return vol.Snapshot != null ? vol.Snapshot.SetBytes : Observe(vol.Volumes).Sum(m => m.Size);
        }

        public static VolumeMeta VolumeMetaOf(string path, SplitVolumeInfoResult content = null)
        {
            if (content == null) content = EmbeddedArchive.SplitVolumeInfo(path);
            var meta = new VolumeMeta();
            if (content != null)
            {
                meta.Format = content.Format;
                meta.HeaderEncrypted = content.HeaderEncrypted;
                if (content.Detected && content.IsVolume)
                {
                    if (content.Kind == "rar5")
                    {
                        meta.Kind = "rar5";
                        meta.IsVolume = true;
                        meta.Index = content.VolumeIndex >= 0 ? content.VolumeIndex + 1 : 0;
                        meta.NeedsMore = content.NeedsMoreVolumes;
                    }
                    else if (content.Kind == "rar4")
                    {
                        meta.Kind = "rar4";
                        meta.IsVolume = true;
                        meta.NeedsMore = content.NeedsMoreVolumes;
                    }
                    else if (content.Kind == "zip-split")
                    {
                        meta.Kind = "zip-split";
                        meta.IsVolume = true;
                        meta.Index = content.VolumeIndex >= 0 ? content.VolumeIndex + 1 : 0;
                        meta.Total = content.TotalVolumes;
                        meta.NeedsMore = meta.Total > 0 && meta.Index > 0 ? meta.Index < meta.Total : content.NeedsMoreVolumes;
                    }
                }
            }
            if (meta.Kind == "" && !string.IsNullOrEmpty(path) && File.Exists(path) && !Directory.Exists(path))
            {
                var totalBytes = EmbeddedArchive.SevenZipTotalSize(path);
                if (totalBytes > 0)
                {
                    long size = 0;
                    try { size = new FileInfo(path).Length; } catch { }
                    if (size > 0 && size < totalBytes)
                    {
                        meta.Kind = "7z-split";
                        meta.Format = "7Z";
                        meta.IsVolume = true;
                        meta.Index = 1;
                        meta.NeedsMore = true;
                        meta.TotalBytes = totalBytes;
                    }
                }
            }
            return meta;
        }

        // 一个批次只索引一次目录。目录内容、头尾与分组结论均不跨批次保留。
        private sealed class DirectoryIndex
        {
            private readonly ILookup<string, string> byBase;
            private readonly ILookup<string, string> browserMains;
            private readonly Dictionary<string, SplitVolumeInfoResult> content =
                new Dictionary<string, SplitVolumeInfoResult>(StringComparer.OrdinalIgnoreCase);
            private readonly List<string> files;
            private List<string> unnamedRars;

            public DirectoryIndex(IEnumerable<string> paths)
            {
                files = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                byBase = files.ToLookup(p => GroupBaseName(p), StringComparer.OrdinalIgnoreCase);
                browserMains = files.Where(p => Lower(Path.GetExtension(p)) == ".zip")
                    .ToLookup(p => SplitBrowserBase(GroupBaseName(p)), StringComparer.OrdinalIgnoreCase);
            }

            public IEnumerable<string> Siblings(string name) { return byBase[name]; }
            public IEnumerable<string> BrowserMains(string name) { return browserMains[name]; }

            public SplitVolumeInfoResult Content(string path)
            {
                SplitVolumeInfoResult info;
                if (!content.TryGetValue(path, out info))
                    content[path] = info = EmbeddedArchive.SplitVolumeInfo(path);
                return info;
            }

            public IEnumerable<string> UnnamedRars()
            {
                if (unnamedRars == null)
                    unnamedRars = files.Where(p => Lower(Path.GetExtension(p)) == ".rar"
                        && !PartName.IsMatch(Path.GetFileName(p)) && HasFileMagic(p, "rar5")
                        && Content(p).IsVolume).ToList();
                return unnamedRars;
            }
        }

        private sealed class BatchIndex
        {
            private readonly Dictionary<string, DirectoryIndex> directories =
                new Dictionary<string, DirectoryIndex>(StringComparer.OrdinalIgnoreCase);
            public int Enumerations;

            public BatchIndex(IEnumerable<string> directoryFiles = null)
            {
                if (directoryFiles == null) return;
                foreach (var group in directoryFiles.Select(p => Path.GetFullPath(p)).GroupBy(DirOf, StringComparer.OrdinalIgnoreCase))
                    directories[group.Key] = new DirectoryIndex(group);
            }

            public DirectoryIndex Get(string dir)
            {
                DirectoryIndex index;
                if (!directories.TryGetValue(dir, out index))
                {
                    Enumerations++;
                    var files = Directory.Exists(dir) ? Directory.GetFiles(dir) : new string[0];
                    directories[dir] = index = new DirectoryIndex(files);
                }
                return index;
            }
        }

        private static readonly Regex NumericName = new Regex(@"^(.*)\.([0-9]{3,})$");
        private static readonly Regex PartName = new Regex(@"^(.*)\.part([0-9]+)\.rar$", RegexOptions.IgnoreCase);
        private static readonly Regex ZipPartName = new Regex(@"^(.*)\.z([0-9]{2,})$", RegexOptions.IgnoreCase);
        private static readonly Regex OldName = new Regex(@"^(.*)\.([r-z])([0-9]{2})$", RegexOptions.IgnoreCase);

        private sealed class Candidates
        {
            public string First;
            public string Kind;
            public string ZipBase = "";
            public readonly SortedDictionary<int, string> Paths = new SortedDictionary<int, string>();
            public readonly List<string> Missing = new List<string>();
            public string Failure = "";
            public string Unknown = "";

            public Candidates(string first, string kind)
            {
                First = first;
                Kind = kind;
            }

            public void Add(int index, string path)
            {
                if (Paths.ContainsKey(index))
                {
                    Failure = "分卷编号重复：" + Path.GetFileName(path);
                    return;
                }
                Paths.Add(index, path);
            }

            public void FindGaps(int last, Func<int, string> label)
            {
                // 只对实际存在的连续成员和有限个缺口展开，避免稀疏大编号造成无界分配。
                for (long i = 1; i <= last; i++)
                {
                    if (Paths.ContainsKey((int)i)) continue;
                    if (Missing.Count >= 1024)
                    {
                        Missing.Add("其余分卷");
                        break;
                    }
                    Missing.Add(label((int)i));
                }
            }
        }

        private static Candidates Single(string path)
        {
            var single = new Candidates(path, "single");
            single.Add(1, path);
            return single;
        }

        private static Candidates Numbered(string path, Match match, bool rar, DirectoryIndex index)
        {
            var prefix = match.Groups[1].Value;
            var digits = match.Groups[2].Value;
            var dir = DirOf(path);
            var width = digits.Length;
            var siblings = index.Siblings(prefix);
            var pattern = rar ? PartName : NumericName;
            var numbers = siblings.Select(p => new { Path = p, Match = pattern.Match(Path.GetFileName(p)) })
                .Where(n => n.Match.Success && string.Equals(n.Match.Groups[1].Value, prefix, StringComparison.OrdinalIgnoreCase)).ToList();
            if (rar)
            {
                // part1.rar → part10.rar；part01.rar → part100.rar。优先使用第一卷的位宽。
                var first = numbers.FirstOrDefault(n => Regex.IsMatch(n.Match.Groups[2].Value, "^0*1$"));
                if (first != null) width = first.Match.Groups[2].Value.Length;
                else if (numbers.Count > 0) width = numbers.Min(n => n.Match.Groups[2].Value.Length);
            }
            else if (digits[0] != '0' && !numbers.Any(n => n.Match.Groups[2].Value.Length == width
                && n.Match.Groups[2].Value[0] == '0') && !Regex.IsMatch(prefix, @"\.(7z|zip|rar)$", RegexOptions.IgnoreCase))
                return Single(path); // 无首卷或其他分卷证据时不要接管普通数字后缀。
            Func<int, string> label = n => prefix + (rar ? ".part" : ".") + PadNumber(n, width) + (rar ? ".rar" : "");
            var set = new Candidates(Path.Combine(dir, label(1)), rar ? "rar-part" : "numeric");
            foreach (var entry in numbers)
            {
                var raw = entry.Match.Groups[2].Value;
                if (!rar && raw.Length != width) continue;
                int n;
                if (!int.TryParse(raw, out n) || n < 1)
                {
                    set.Failure = "无效的分卷编号：" + Path.GetFileName(entry.Path);
                    continue;
                }
                if (rar && raw != PadNumber(n, width)) set.Failure = "分卷编号位宽不一致";
                set.Add(n, entry.Path);
            }
            if (set.Paths.ContainsKey(1)) set.First = set.Paths[1];
            set.FindGaps(set.Paths.Count == 0 ? 1 : set.Paths.Last().Key, label);
            return set;
        }

        private static bool EmptyFile(string path)
        {
            try { return new FileInfo(path).Length == 0; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static Candidates ZipParts(string path, Match part, DirectoryIndex index)
        {
            var dir = DirOf(path);
            var prefix = GroupBaseName(path);
            var main = path;
            if (part.Success)
            {
                main = Path.Combine(dir, prefix + ".zip");
                if (!File.Exists(main))
                {
                    var mains = index.BrowserMains(prefix).Where(p => index.Content(p).Detected
                        && index.Content(p).Kind == "zip-split").Take(2).ToList();
                    if (mains.Count == 1) main = mains[0];
                }
            }
            var header = index.Content(main);
            var split = header.Detected && header.Kind == "zip-split";
            var emptyMain = File.Exists(main) && EmptyFile(main) && EmbeddedArchive.IsSplitZipPart(Path.Combine(dir, prefix + ".z01"));
            if (!part.Success)
            {
                if (!split && !emptyMain) return null;
                var stripped = SplitBrowserBase(prefix);
                if (stripped != "" && !File.Exists(Path.Combine(dir, stripped + ".zip"))
                    && !index.Siblings(prefix).Any(p => ZipPartName.IsMatch(Path.GetFileName(p))))
                    prefix = stripped;
            }
            else if (!split && !EmptyFile(path) && !EmbeddedArchive.IsSplitZipPart(path) && SplitPartRejectInfo(path) == null
                && !EmbeddedArchive.IsSplitZipPart(Path.Combine(dir, prefix + ".z01")))
                return null;

            var set = new Candidates(main, "zip-split") { ZipBase = prefix };
            if (split || emptyMain) set.Add(0, main);
            else if (!File.Exists(main)) set.Missing.Add(prefix + ".zip");
            else set.Failure = "主卷与分卷不匹配";
            var count = Math.Max(1L, Math.Max(header.VolumeIndex, header.TotalVolumes - 1));
            if (count > int.MaxValue) set.Failure = "无效的 ZIP 分卷数";
            foreach (var p in index.Siblings(prefix))
            {
                var m = ZipPartName.Match(Path.GetFileName(p));
                int n;
                if (!m.Success || !int.TryParse(m.Groups[2].Value, out n) || n < 1) continue;
                if (HasFileMagic(p, "rar4") || HasFileMagic(p, "rar5") || EmbeddedArchive.ZipTailInfoFile(p) != null) continue;
                if (n == 1 && !EmbeddedArchive.IsSplitZipPart(p))
                    set.Failure = "首个 ZIP 分卷头无效";
                if (split && n > count) set.Failure = "ZIP 分卷数与主卷不符";
                set.Add(n, p);
            }
            set.FindGaps(Math.Max((int)Math.Min(count, int.MaxValue), set.Paths.Count == 0 ? 0 : set.Paths.Last().Key),
                n => prefix + ".z" + PadNumber(n, 2));
            return set;
        }

        private static Candidates OldRar(string path, string prefix, DirectoryIndex index)
        {
            var first = Path.Combine(DirOf(path), prefix + ".rar");
            var set = new Candidates(first, "rar-old");
            foreach (var p in index.Siblings(prefix))
            {
                var m = OldName.Match(Path.GetFileName(p));
                if (!m.Success || HasFileMagic(p, "rar5")) continue;
                var letter = Lower(m.Groups[2].Value)[0];
                if (letter == 'z' && !HasFileMagic(p, "rar4")) continue;
                var n = (letter - 'r') * 100 + int.Parse(m.Groups[3].Value) + 1;
                set.Add(n, p);
            }
            if (set.Paths.Count == 0) return null;
            if (File.Exists(first)) set.Add(0, first);
            else set.Missing.Add(prefix + ".rar");
            set.FindGaps(set.Paths.Last().Key, n => prefix + "." + (char)('r' + (n - 1) / 100) + PadNumber((n - 1) % 100, 2));
            return set;
        }

        private static Candidates Resolve(string path, SplitVolumeInfoResult content, VolumeMeta meta, BatchIndex batch)
        {
            var name = Path.GetFileName(path);
            var dir = DirOf(path);
            var part = PartName.Match(name);
            if (part.Success) return Numbered(path, part, true, batch.Get(dir));
            var numeric = NumericName.Match(name);
            if (numeric.Success) return Numbered(path, numeric, false, batch.Get(dir));
            var zipPart = ZipPartName.Match(name);
            if ((zipPart.Success && !HasFileMagic(path, "rar4") && !HasFileMagic(path, "rar5"))
                || (Lower(Path.GetExtension(path)) == ".zip" && (meta.Kind == "zip-split" || EmptyFile(path))))
            {
                var zip = ZipParts(path, zipPart, batch.Get(dir));
                if (zip != null) return zip;
            }
            if (meta.Kind == "rar5")
            {
                // 无 part 文件名时保留旧的乱名卷支持；多组冲突时禁止按卷号任意取一个。
                var index = batch.Get(dir);
                var set = new Candidates(path, "rar5");
                var candidates = Lower(Path.GetExtension(path)) == ".rar" ? index.UnnamedRars()
                    : index.Siblings(GroupBaseName(path)).Where(p => !PartName.IsMatch(Path.GetFileName(p))
                        && HasFileMagic(p, "rar5") && index.Content(p).IsVolume);
                foreach (var p in candidates)
                {
                    var n = index.Content(p).VolumeIndex;
                    if (n < 0 || n >= int.MaxValue || set.Paths.ContainsKey((int)n + 1))
                    {
                        set = new Candidates(path, "rar5") { Failure = "无法唯一确定 RAR5 分卷组" };
                        if (meta.Index > 0 && meta.Index <= int.MaxValue) set.Add((int)meta.Index, path);
                        break;
                    }
                    set.Add((int)n + 1, p);
                }
                if (set.Paths.ContainsKey(1)) set.First = set.Paths[1];
                set.FindGaps(set.Paths.Count == 0 ? 1 : set.Paths.Last().Key, n => "第 " + n + " 卷");
                return set;
            }
            if ((OldName.IsMatch(name) || Lower(Path.GetExtension(path)) == ".rar") && !HasFileMagic(path, "rar5"))
            {
                var old = OldRar(path, GroupBaseName(path), batch.Get(dir));
                if (old != null) return old;
            }
            var single = Single(path);
            if (meta.IsVolume)
            {
                single.Kind = meta.Kind;
                if (meta.Kind != "7z-split") single.Missing.Add("其余分卷");
            }
            else if (content.Error != "") single.Failure = "无法读取压缩包头";
            return single;
        }

        private static string MissingTail(string path)
        {
            return Path.GetFileName(path) + " 之后缺少后续分卷";
        }

        private static void CheckNumeric(Candidates set, IList<VolumeMemberSnapshot> members, out long expected, out string format)
        {
            expected = EmbeddedArchive.SevenZipTotalSize(set.First);
            format = "";
            if (expected > 0)
            {
                format = "7Z";
                var total = members.Sum(m => m.Size);
                if (total < expected) set.Failure = MissingTail(set.First) + "（现有 " + members.Count + " 卷总大小不足）";
                else if (total > expected) set.Unknown = "卷组总大小超过 7z 头声明的长度";
            }
            else if (EmbeddedArchive.IsZipStart(set.First))
            {
                format = "ZIP";
                var last = members[members.Count - 1];
                if (!EmbeddedArchive.HasZipEndRecord(last.Path)) set.Failure = MissingTail(last.Path);
            }
            else
            {
                format = MagicFormat(set.First);
                set.Unknown = "无法根据首卷确认归档总长度或尾卷";
                if (format == "" && SplitPartRejectInfo(set.First) != null)
                    set.Failure = "分卷头无效，疑似孤儿或损坏分卷";
            }
        }

        private static List<VolumeMemberSnapshot> CheckRar(Candidates set, DirectoryIndex index, out string format)
        {
            var result = new List<VolumeMemberSnapshot>();
            format = "";
            foreach (var pair in set.Paths)
            {
                var header = index.Content(pair.Value);
                var n = set.Kind == "rar-old" ? pair.Key + 1 : pair.Key;
                var member = new VolumeMemberSnapshot(pair.Value, n, header.NeedsMoreVolumes);
                result.Add(member);
                if (!member.Exists || member.Size == 0) continue;
                if (header.HeaderEncrypted)
                {
                    set.Unknown = "RAR 卷头已加密";
                    continue;
                }
                if (!header.IsVolume || (header.Kind != "rar4" && header.Kind != "rar5"))
                {
                    set.Failure = "分卷头无效，疑似孤儿或损坏分卷（" + Path.GetFileName(pair.Value) + "）";
                    continue;
                }
                if (format != "" && format != header.Format) set.Failure = "RAR 分卷格式不一致";
                format = header.Format;
                if (header.Kind == "rar5" && header.VolumeIndex != n - 1)
                    set.Failure = "RAR5 分卷序号与文件名不一致";
                if (!header.NeedsMoreVolumes && result.Count < set.Paths.Count)
                    set.Failure = "RAR 结束卷之后仍有同名分卷";
            }
            if (result.Count > 0 && result[result.Count - 1].NeedsMore)
                set.Failure = MissingTail(result[result.Count - 1].Path);
            return result;
        }

        private static Candidates UnreadableDirectory(string path)
        {
            var set = Single(path);
            set.Kind = "unknown";
            set.Failure = "无法读取分卷所在目录";
            return set;
        }

        private static SplitInspectResult Inspect(string selected, BatchIndex batch)
        {
            var path = Path.GetFullPath(selected);
            var content = EmbeddedArchive.SplitVolumeInfo(path);
            var meta = VolumeMetaOf(path, content);
            Candidates set;
            try { set = Resolve(path, content, meta, batch); }
            catch (IOException) { set = UnreadableDirectory(path); }
            catch (UnauthorizedAccessException) { set = UnreadableDirectory(path); }
            var exists = File.Exists(set.First);
            if (set.Kind == "rar5" && !set.Paths.ContainsKey(1)) exists = false;
            if (set.Kind == "zip-split" && !set.Paths.ContainsKey(0)) exists = false;
            var format = meta.Format;
            long expected = 0;
            List<VolumeMemberSnapshot> members;
            if (set.Kind == "rar5" || set.Kind == "rar-part" || set.Kind == "rar-old")
                members = CheckRar(set, batch.Get(DirOf(path)), out format);
            else
            {
                members = set.Paths.Select(p => new VolumeMemberSnapshot(p.Value,
                    set.Kind == "zip-split" ? p.Key + 1 : p.Key, false)).ToList();
                if (set.Kind == "zip-split") format = "ZIP";
                if (set.Kind == "numeric" || set.Kind == "7z-split")
                {
                    format = "";
                    if (exists && members.Count > 0) CheckNumeric(set, members, out expected, out format);
                }
            }
            if (!members.Any(m => string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase)))
                set.Failure = "所选文件不属于已确认的分卷组或已发生变化";
            var snapshot = new VolumeSnapshot(set.First, exists, set.Kind, members, set.Missing,
                new string[0], expected, set.Failure, set.Unknown, set.ZipBase);
            var vol = snapshot.ForSelection(path);
            var splitKind = set.Kind == "rar-part" && format == "RAR5" ? "rar5" : set.Kind;
            return new SplitInspectResult
            {
                IsVolume = set.Kind != "single", Complete = snapshot.Complete, First = snapshot.First,
                FirstExists = snapshot.FirstExists, Kind = splitKind, Missing = snapshot.Missing.ToList(),
                Zero = snapshot.Zero.ToList(), Reason = snapshot.Reason, Content = content, Vol = vol, Meta = meta,
                Members = members.Select(m => new VolumeMember { Index = m.Index, Path = m.Path,
                    Size = m.Size, NeedsMore = m.NeedsMore }).ToList(),
                Dir = DirOf(path), BaseName = GroupBaseName(set.First), Format = format, ExpectedBytes = expected
            };
        }

        public static SplitInspectResult InspectSplit(string path)
        {
            return Inspect(path, new BatchIndex());
        }

        public static VolumeSet Volumes(string path)
        {
            return GroupInfo(path);
        }

        public static VolumeSet GroupInfo(string path)
        {
            return InspectSplit(path).Vol;
        }

        public sealed class VolumeGroup
        {
            public string First = "";
            public bool FirstExists;
            public List<string> Selected = new List<string>();
            public List<string> Volumes = new List<string>();
            public List<string> Missing = new List<string>();
            public List<string> Zero = new List<string>();
            public string Kind = "";
            public bool IsFirstSelected;
            public long SetBytes;
            public VolumeSnapshot Snapshot { get; internal set; }
            public bool Complete { get { return Snapshot.Complete; } }
            public bool CompleteKnown { get { return Snapshot.CompleteKnown; } }
            public bool CanProbe { get { return Snapshot.CanProbe; } }
            public string Signature { get { return Snapshot.Signature; } }
            public string Reason { get { return Snapshot.Reason; } }

            public VolumeSet ToVolumeSet()
            {
                return Snapshot.ForSelection(IsFirstSelected ? Snapshot.First : null);
            }
        }

        public static List<VolumeGroup> BuildVolumeGroups(IEnumerable<string> arr)
        {
            return BuildVolumeGroups(arr, null);
        }

        /// <summary>directoryFiles 可传入同一轮扫描得到的完整目录文件列表，勿先按扩展名过滤。</summary>
        public static List<VolumeGroup> BuildVolumeGroups(IEnumerable<string> selected, IEnumerable<string> directoryFiles)
        {
            int ignored;
            return BuildVolumeGroups(selected, directoryFiles, out ignored);
        }

        public static List<VolumeGroup> BuildVolumeGroups(IEnumerable<string> selected, IEnumerable<string> directoryFiles,
            out int directoryEnumerations)
        {
            var batch = new BatchIndex(directoryFiles);
            var groups = new List<VolumeGroup>();
            var byMember = new Dictionary<string, VolumeGroup>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in selected)
            {
                var key = Path.GetFullPath(path);
                VolumeGroup group;
                if (!byMember.TryGetValue(key, out group))
                {
                    var snapshot = Inspect(path, batch).Snapshot;
                    group = new VolumeGroup
                    {
                        Snapshot = snapshot, First = snapshot.First, FirstExists = snapshot.FirstExists,
                        Volumes = snapshot.Volumes.ToList(), Missing = snapshot.Missing.ToList(),
                        Zero = snapshot.Zero.ToList(), Kind = snapshot.Kind, SetBytes = snapshot.SetBytes
                    };
                    byMember[key] = group;
                    foreach (var member in snapshot.Volumes) byMember[member] = group;
                    groups.Add(group);
                }
                group.Selected.Add(path);
                if (group.FirstExists && string.Equals(key, group.First, StringComparison.OrdinalIgnoreCase))
                    group.IsFirstSelected = true;
            }
            directoryEnumerations = batch.Enumerations;
            return groups;
        }
    }
}
