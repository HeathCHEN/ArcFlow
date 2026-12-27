using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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
    }

    public static partial class ArchiveDetect
    {
        private static string PadNumber(int number, int width)
        {
            var text = number.ToString();
            while (text.Length < width) text = "0" + text;
            return text;
        }

        private static void SortNumbers(List<int> items)
        {
            items.Sort();
        }

        private static string DirOf(string path)
        {
            var dir = Path.GetDirectoryName(path);
            return string.IsNullOrEmpty(dir) ? Environment.CurrentDirectory : dir;
        }

        private static string Lower(string s) { return (s ?? "").ToLowerInvariant(); }

        public static string VolumeSetSignature(List<string> volumes, List<string> missing)
        {
            var text = "";
            foreach (var path in volumes)
            {
                long size = 0;
                string mtime = "";
                try
                {
                    if (File.Exists(path))
                    {
                        size = new FileInfo(path).Length;
                        mtime = File.GetLastWriteTime(path).ToString("yyyyMMddHHmmss");
                    }
                }
                catch { }
                text += Lower(path) + "|" + size + "|" + mtime + "\n";
            }
            foreach (var name in missing)
                text += "missing|" + Lower(name) + "\n";
            var bytes = Encoding.Unicode.GetBytes(text);
            var crc = EmbeddedArchive.ComputeCrc32(bytes, 0, bytes.Length);
            return crc.ToString("X8");
        }

        public static VolumeSet MakeVolumeSet(string first, List<string> volumes, List<string> missing, List<string> zero, string kind)
        {
            var exists = File.Exists(first);
            return new VolumeSet
            {
                First = first, FirstExists = exists, IsFirst = false,
                Volumes = volumes, Missing = missing, Zero = zero, Kind = kind,
                Complete = exists && missing.Count == 0 && zero.Count == 0,
                Signature = VolumeSetSignature(volumes, missing)
            };
        }

        public static VolumeSet VolumeSetFinish(string path, string first, List<string> volumes, List<string> missing, string kind)
        {
            var zero = new List<string>();
            foreach (var volumePath in volumes)
            {
                try { if (new FileInfo(volumePath).Length == 0) zero.Add(volumePath); } catch { }
            }
            var info = MakeVolumeSet(first, volumes, missing, zero, kind);
            info.IsFirst = string.Equals(Lower(path), Lower(first));
            return info;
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

        private static SortedDictionary<int, string> CollectZipParts(string dir, string baseName)
        {
            var found = new SortedDictionary<int, string>();
            foreach (var full in Directory.GetFiles(dir))
            {
                var name = Path.GetFileName(full);
                var m = Regex.Match(name, "^(.*)\\.z(\\d\\d)$", RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                if (Lower(m.Groups[1].Value) != Lower(baseName)) continue;
                var part = int.Parse(m.Groups[2].Value);
                if (part == 1)
                {
                    if (!EmbeddedArchive.IsSplitZipPart(full)) continue;
                }
                else if (EmbeddedArchive.ZipTailInfoFile(full) != null) continue;
                found[part] = full;
            }
            return found;
        }

        private static List<string> FindBrowserZipMain(string dir, string baseName)
        {
            var list = new List<string>();
            foreach (var full in Directory.GetFiles(dir))
            {
                var name = Path.GetFileName(full);
                var m = Regex.Match(name, "^(.*)\\.zip$", RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                var stripped = SplitBrowserBase(m.Groups[1].Value);
                if (stripped != "" && Lower(stripped) == Lower(baseName))
                    list.Add(full);
            }
            return list;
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
            m = Regex.Match(name, "^(.*)\\.(?:0\\d{2,})$", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value;
            m = Regex.Match(name, "^(.*)\\.(?:zip|z\\d\\d)$", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value;
            m = Regex.Match(name, "^(.*)\\.(?:rar|r\\d\\d)$", RegexOptions.IgnoreCase);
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

        public static VolumeSet Volumes(string path)
        {
            var name = Path.GetFileName(path);
            var dir = DirOf(path);
            var low = Lower(name);
            var m = Regex.Match(name, "^(.*)\\.part(\\d+)\\.rar$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var prefix = m.Groups[1].Value;
                var selected = int.Parse(m.Groups[2].Value);
                var found = new Dictionary<int, string>();
                var widths = new Dictionary<int, int>();
                foreach (var full in Directory.GetFiles(dir))
                {
                    var fn = Path.GetFileName(full);
                    var f = Regex.Match(fn, "^(.*)\\.part(\\d+)\\.rar$", RegexOptions.IgnoreCase);
                    if (f.Success && Lower(f.Groups[1].Value) == Lower(prefix))
                    {
                        var index = int.Parse(f.Groups[2].Value);
                        found[index] = full;
                        widths[index] = f.Groups[2].Value.Length;
                    }
                }
                found[selected] = path;
                widths[selected] = m.Groups[2].Value.Length;
                var numbers = found.Keys.ToList();
                SortNumbers(numbers);
                var lowIndex = numbers[0];
                var width = widths.ContainsKey(lowIndex) ? widths[lowIndex] : m.Groups[2].Value.Length;
                var maxIndex = numbers[numbers.Count - 1];
                var missing = new List<string>();
                for (var i = 1; i <= maxIndex; i++)
                    if (!found.ContainsKey(i)) missing.Add(prefix + ".part" + PadNumber(i, width) + ".rar");
                var first = found.ContainsKey(1) ? found[1] : Path.Combine(dir, prefix + ".part" + PadNumber(1, width) + ".rar");
                var volumes = numbers.Select(n => found[n]).ToList();
                return VolumeSetFinish(path, first, volumes, missing, "rar-part");
            }
            m = Regex.Match(name, "^(.*)\\.(0\\d{2,})$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var prefix = m.Groups[1].Value;
                var width = m.Groups[2].Value.Length;
                var selected = int.Parse(m.Groups[2].Value);
                var found = new Dictionary<int, string>();
                foreach (var full in Directory.GetFiles(dir))
                {
                    var fn = Path.GetFileName(full);
                    var f = Regex.Match(fn, "^(.*)\\.(0\\d{2,})$", RegexOptions.IgnoreCase);
                    if (f.Success && Lower(f.Groups[1].Value) == Lower(prefix) && f.Groups[2].Value.Length == width)
                        found[int.Parse(f.Groups[2].Value)] = full;
                }
                found[selected] = path;
                var numbers = found.Keys.ToList();
                SortNumbers(numbers);
                var maxIndex = numbers[numbers.Count - 1];
                var missing = new List<string>();
                for (var i = 1; i <= maxIndex; i++)
                    if (!found.ContainsKey(i)) missing.Add(prefix + "." + PadNumber(i, width));
                var first = found.ContainsKey(1) ? found[1] : Path.Combine(dir, prefix + "." + PadNumber(1, width));
                var volumes = numbers.Select(n => found[n]).ToList();
                return VolumeSetFinish(path, first, volumes, missing, "numeric");
            }
            var isZipMain = Regex.IsMatch(low, "\\.zip$");
            var zm = Regex.Match(name, "^(.*)\\.z(\\d\\d)$", RegexOptions.IgnoreCase);
            var hasZipPartName = zm.Success;
            if (isZipMain || (hasZipPartName && EmbeddedArchive.IsSplitZipPart(path)))
            {
                var baseName = isZipMain ? name.Substring(0, name.Length - 4) : zm.Groups[1].Value;
                var canonical = baseName;
                var found = CollectZipParts(dir, baseName);
                var first = "";
                var canGroup = true;
                if (isZipMain)
                {
                    first = path;
                    if (found.Count > 0 && !ZipMainLooksSplit(path)) found.Clear();
                    if (found.Count == 0)
                    {
                        var stripped = SplitBrowserBase(baseName);
                        if (stripped != "" && stripped != baseName && !File.Exists(Path.Combine(dir, stripped + ".zip")))
                        {
                            var altFound = CollectZipParts(dir, stripped);
                            if (altFound.Count > 0 && ZipMainLooksSplit(path))
                            {
                                canonical = stripped;
                                found = altFound;
                            }
                        }
                    }
                    canGroup = found.Count > 0;
                }
                else
                {
                    first = Path.Combine(dir, baseName + ".zip");
                    if (!File.Exists(first))
                    {
                        var mains = FindBrowserZipMain(dir, baseName);
                        if (mains.Count == 1) first = mains[0];
                    }
                    if (File.Exists(first) && !ZipMainLooksSplit(first)) canGroup = false;
                }
                if (canGroup)
                {
                    if (!isZipMain)
                    {
                        var zmSelf = Regex.Match(name, "\\.z(\\d\\d)$", RegexOptions.IgnoreCase);
                        if (zmSelf.Success) found[int.Parse(zmSelf.Groups[1].Value)] = path;
                    }
                    if (canonical == "") canonical = baseName;
                    var numbers = found.Keys.ToList();
                    SortNumbers(numbers);
                    var missing = new List<string>();
                    if (!File.Exists(first)) missing.Add(canonical + ".zip");
                    if (numbers.Count > 0)
                    {
                        var maxIndex = numbers[numbers.Count - 1];
                        for (var i = 1; i <= maxIndex; i++)
                            if (!found.ContainsKey(i)) missing.Add(canonical + ".z" + PadNumber(i, 2));
                    }
                    var volumes = new List<string>();
                    if (File.Exists(first)) volumes.Add(first);
                    foreach (var index in numbers) volumes.Add(found[index]);
                    var info = VolumeSetFinish(path, first, volumes, missing, "zip-split");
                    info.ZipBase = canonical;
                    return info;
                }
            }
            var rm = Regex.Match(name, "^(.*)\\.([r-z])\\d\\d$", RegexOptions.IgnoreCase);
            var isRarOldPart = rm.Success;
            if (Regex.IsMatch(low, "\\.rar$"))
                isRarOldPart = true;
            else if (isRarOldPart && Lower(rm.Groups[2].Value) == "z" && !File.Exists(Path.Combine(dir, rm.Groups[1].Value + ".rar")))
                isRarOldPart = false;
            if (isRarOldPart && !HasFileMagic(path, "rar5"))
            {
                var baseName = Regex.IsMatch(low, "\\.rar$") ? name.Substring(0, name.Length - 4) : rm.Groups[1].Value;
                var found = new SortedDictionary<int, string>();
                foreach (var full in Directory.GetFiles(dir))
                {
                    var fn = Path.GetFileName(full);
                    var f = Regex.Match(fn, "^(.*)\\.([r-z])(\\d\\d)$", RegexOptions.IgnoreCase);
                    if (f.Success && Lower(f.Groups[1].Value) == Lower(baseName))
                    {
                        var letter = (int)Lower(f.Groups[2].Value)[0];
                        var key = 1 + (letter - 114) * 100 + int.Parse(f.Groups[3].Value);
                        found[key] = full;
                    }
                }
                if (found.Count > 0)
                {
                    var first = Path.Combine(dir, baseName + ".rar");
                    var numbers = found.Keys.ToList();
                    var missing = new List<string>();
                    if (!File.Exists(first)) missing.Add(baseName + ".rar");
                    var maxKey = numbers[numbers.Count - 1];
                    for (var key = 1; key <= maxKey; key++)
                    {
                        if (found.ContainsKey(key)) continue;
                        var index = key - 1;
                        var letter = ((char)(114 + index / 100)).ToString();
                        missing.Add(baseName + "." + letter + PadNumber(index % 100, 2));
                    }
                    var volumes = new List<string>();
                    if (File.Exists(first)) volumes.Add(first);
                    foreach (var key in numbers) volumes.Add(found[key]);
                    return VolumeSetFinish(path, first, volumes, missing, "rar-old");
                }
            }
            var singleVolumes = new List<string> { path };
            var singleZero = new List<string>();
            try { if (new FileInfo(path).Length == 0) singleZero.Add(path); } catch { }
            var single = MakeVolumeSet(path, singleVolumes, new List<string>(), singleZero, "single");
            single.IsFirst = true;
            return single;
        }

        public static long SetSize(VolumeSet vol)
        {
            long total = 0;
            foreach (var p in vol.Volumes)
            {
                try { total += new FileInfo(p).Length; } catch { }
            }
            return total;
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

        private static SplitInspectResult InspectRar5Set(string path, VolumeMeta seedMeta, VolumeSet vol, SplitVolumeInfoResult content)
        {
            var name = Path.GetFileName(path);
            var dir = DirOf(path);
            var seedBase = GroupBaseName(path);
            var found = new Dictionary<long, VolumeMember>();
            var foundScore = new Dictionary<long, int>();
            var foundMeta = new Dictionary<long, VolumeMeta>();
            if (vol != null && vol.Volumes != null)
            {
                foreach (var vp in vol.Volumes)
                {
                    if (string.IsNullOrEmpty(vp) || !File.Exists(vp)) continue;
                    var m = VolumeMetaOf(vp);
                    if (m.Kind == "rar5" && m.IsVolume && m.Index >= 1)
                    {
                        var score = Lower(GroupBaseName(vp)) == Lower(seedBase) ? 2 : 1;
                        if (!found.ContainsKey(m.Index) || score > foundScore[m.Index])
                        {
                            found[m.Index] = new VolumeMember { Index = m.Index, Path = vp, Size = new FileInfo(vp).Length, NeedsMore = m.NeedsMore };
                            foundScore[m.Index] = score;
                            foundMeta[m.Index] = m;
                        }
                    }
                }
            }
            foreach (var p in Directory.GetFiles(dir))
            {
                if (Lower(p) == Lower(path))
                {
                    if (seedMeta.Index >= 1)
                    {
                        found[seedMeta.Index] = new VolumeMember { Index = seedMeta.Index, Path = p, Size = new FileInfo(p).Length, NeedsMore = seedMeta.NeedsMore };
                        foundScore[seedMeta.Index] = 3;
                        foundMeta[seedMeta.Index] = seedMeta;
                    }
                    continue;
                }
                if (!HasFileMagic(p, "rar5")) continue;
                var m = VolumeMetaOf(p);
                if (m.Kind != "rar5" || !m.IsVolume || m.Index < 1) continue;
                var score = Lower(GroupBaseName(p)) == Lower(seedBase) ? 2 : 1;
                if (!found.ContainsKey(m.Index) || score > foundScore[m.Index])
                {
                    found[m.Index] = new VolumeMember { Index = m.Index, Path = p, Size = new FileInfo(p).Length, NeedsMore = m.NeedsMore };
                    foundScore[m.Index] = score;
                    foundMeta[m.Index] = m;
                }
            }
            if (seedMeta.Index >= 1 && File.Exists(path))
            {
                found[seedMeta.Index] = new VolumeMember { Index = seedMeta.Index, Path = path, Size = new FileInfo(path).Length, NeedsMore = seedMeta.NeedsMore };
                foundScore[seedMeta.Index] = 3;
                foundMeta[seedMeta.Index] = seedMeta;
            }
            var numbers = found.Keys.ToList();
            numbers.Sort();
            var members = new List<VolumeMember>();
            var zero = new List<string>();
            foreach (var idx in numbers)
            {
                var item = found[idx];
                if (item.Size == 0) zero.Add(item.Path);
                members.Add(item);
            }
            long maxIdx = numbers.Count > 0 ? numbers[numbers.Count - 1] : (seedMeta.Index >= 1 ? seedMeta.Index : 1);
            var missing = new List<string>();
            if (vol != null)
                foreach (var mname in vol.Missing)
                    if (!HasName(missing, mname)) missing.Add(mname);
            for (long idx = 1; idx <= maxIdx; idx++)
            {
                if (found.ContainsKey(idx)) continue;
                var label = "";
                var pm = Regex.Match(name, "^(.*)\\.part(\\d+)\\.rar$", RegexOptions.IgnoreCase);
                var rm = Regex.Match(name, "^(.*)\\.rar$", RegexOptions.IgnoreCase);
                if (pm.Success)
                    label = pm.Groups[1].Value + ".part" + PadNumber((int)idx, pm.Groups[2].Value.Length) + ".rar";
                else if (rm.Success)
                    label = rm.Groups[1].Value + (idx == 1 ? ".rar" : ".part" + idx + ".rar");
                else
                    label = "第 " + idx + " 卷";
                if (!HasName(missing, label)) missing.Add(label);
            }
            var first = "";
            var firstExists = false;
            if (found.ContainsKey(1))
            {
                first = found[1].Path;
                firstExists = true;
            }
            else if (vol != null && !string.IsNullOrEmpty(vol.First))
                first = vol.First;
            else
            {
                var fm = Regex.Match(name, "^(.*)\\.rar$", RegexOptions.IgnoreCase);
                first = fm.Success ? Path.Combine(dir, fm.Groups[1].Value + ".rar") : Path.Combine(dir, seedBase + ".rar");
            }
            var last = members.Count > 0 ? members[members.Count - 1] : new VolumeMember { Path = path, NeedsMore = seedMeta.NeedsMore };
            var extraReason = "";
            if (last.NeedsMore)
                extraReason = "分卷不齐全，停止解压：" + Path.GetFileName(last.Path) + " 之后缺少后续分卷";
            var complete = firstExists && missing.Count == 0 && zero.Count == 0 && extraReason == "";
            var reason = "";
            if (!complete)
            {
                if (extraReason != "") reason = extraReason;
                else if (!firstExists) reason = "分卷不齐全，停止解压：找不到第一卷（" + Path.GetFileName(first) + "）";
                else if (zero.Count > 0) reason = "分卷不齐全，停止解压：分卷为空（" + JoinNames(FileNames(zero), 8) + "）";
                else if (missing.Count > 0) reason = "分卷不齐全，停止解压：缺少 " + JoinNames(missing, 8);
                else reason = "分卷不齐全，停止解压：" + Path.GetFileName(path);
            }
            var volPaths = members.Select(m => m.Path).ToList();
            var volSet = new VolumeSet
            {
                First = first, FirstExists = firstExists,
                IsFirst = firstExists && Lower(first) == Lower(path),
                Volumes = volPaths, Missing = missing, Zero = zero, Kind = "rar5",
                Complete = complete, Signature = VolumeSetSignature(volPaths, missing)
            };
            return new SplitInspectResult
            {
                IsVolume = true, Complete = complete, First = first, FirstExists = firstExists,
                Kind = "rar5", Missing = missing, Zero = zero, Reason = reason,
                Content = content, Vol = volSet, Meta = seedMeta, Members = members,
                Dir = dir, BaseName = seedBase, Format = "RAR5"
            };
        }

        public static SplitInspectResult InspectSplit(string path)
        {
            var vol = Volumes(path);
            var content = EmbeddedArchive.SplitVolumeInfo(path);
            var meta = VolumeMetaOf(path, content);
            if (meta.Kind == "rar5" && meta.IsVolume)
                return InspectRar5Set(path, meta, vol, content);
            var isVol = vol.Kind != "single";
            var missing = new List<string>(vol.Missing);
            var zero = new List<string>(vol.Zero);
            var first = vol.First;
            var firstExists = vol.FirstExists;
            var extraReason = "";
            long expectedBytes = 0;
            var name = Path.GetFileName(path);
            var dir = DirOf(path);
            var baseName = name;
            var m = Regex.Match(name, "^(.*)\\.zip$", RegexOptions.IgnoreCase);
            if (m.Success) baseName = m.Groups[1].Value;
            else
            {
                m = Regex.Match(name, "^(.*)\\.z\\d\\d$", RegexOptions.IgnoreCase);
                if (m.Success) baseName = m.Groups[1].Value;
            }
            if (!isVol && content.Detected && content.Kind == "zip-split")
            {
                isVol = true;
                vol.Kind = "zip-split";
                var zmMain = Regex.Match(name, "^(.*)\\.zip$", RegexOptions.IgnoreCase);
                if (zmMain.Success)
                {
                    var stripped = SplitBrowserBase(baseName);
                    if (stripped != "" && stripped != baseName && !File.Exists(Path.Combine(dir, stripped + ".zip")))
                        baseName = stripped;
                    first = path;
                }
                else first = Path.Combine(dir, baseName + ".zip");
                vol.ZipBase = baseName;
                var expected = content.VolumeIndex;
                if (expected < 1) expected = 1;
                for (var i = 1; i <= expected; i++)
                {
                    var zname = baseName + ".z" + PadNumber(i, 2);
                    if (!File.Exists(Path.Combine(dir, zname)) && !HasName(missing, zname))
                        missing.Add(zname);
                }
                firstExists = File.Exists(first);
                if (!firstExists && !HasName(missing, baseName + ".zip"))
                    missing.Add(baseName + ".zip");
            }
            if (isVol && vol.Kind == "zip-split")
            {
                var zipVol = vol.FirstExists ? vol.First : path;
                var zinfo = content;
                if ((!zinfo.Detected || zinfo.Kind != "zip-split") && Lower(zipVol) != Lower(path))
                    zinfo = EmbeddedArchive.SplitVolumeInfo(zipVol);
                var zname = Path.GetFileName(zipVol);
                var zdir = DirOf(zipVol);
                var zbase = vol.ZipBase != "" ? vol.ZipBase : Regex.Replace(zname, "\\.zip$", "", RegexOptions.IgnoreCase);
                if (zinfo.Detected && zinfo.Kind == "zip-split" && zinfo.VolumeIndex > 0)
                {
                    for (var i = 1; i <= zinfo.VolumeIndex; i++)
                    {
                        var wn = zbase + ".z" + PadNumber(i, 2);
                        if (!File.Exists(Path.Combine(zdir, wn)) && !HasName(missing, wn))
                            missing.Add(wn);
                    }
                }
            }
            if (!isVol && content.Detected && content.IsVolume && Regex.IsMatch(content.Kind, "^rar"))
            {
                isVol = true;
                first = path;
                firstExists = true;
                if (!HasName(missing, "其余分卷")) missing.Add("其余分卷");
            }
            if (!isVol && meta.Kind == "7z-split" && meta.IsVolume)
            {
                isVol = true;
                vol.Kind = "7z-split";
                first = path;
                firstExists = true;
                expectedBytes = meta.TotalBytes;
                extraReason = "分卷不齐全，停止解压：" + Path.GetFileName(path) + " 之后缺少后续分卷（现有 1 卷总大小不足）";
            }
            if (!isVol)
            {
                return new SplitInspectResult
                {
                    IsVolume = false, Complete = false, First = path, FirstExists = true,
                    Kind = "single", Missing = new List<string>(), Zero = new List<string>(),
                    Reason = "", Content = content, Vol = vol, Meta = meta,
                    Members = new List<VolumeMember>(), Dir = dir, BaseName = baseName, Format = meta.Format
                };
            }
            if (firstExists && missing.Count == 0 && zero.Count == 0 && extraReason == "")
            {
                if (vol.Kind == "numeric" && vol.Volumes.Count > 0)
                {
                    var firstVol = vol.FirstExists ? vol.First : vol.Volumes[0];
                    var expected = EmbeddedArchive.SevenZipTotalSize(firstVol);
                    expectedBytes = expected;
                    if (expected > 0)
                    {
                        long total = 0;
                        foreach (var vp in vol.Volumes)
                        {
                            try { total += new FileInfo(vp).Length; } catch { }
                        }
                        if (total < expected)
                            extraReason = "分卷不齐全，停止解压：" + Path.GetFileName(firstVol) + " 之后缺少后续分卷（现有 " + vol.Volumes.Count + " 卷总大小不足）";
                    }
                    else if (EmbeddedArchive.IsZipStart(firstVol))
                    {
                        var lastVol = vol.Volumes[vol.Volumes.Count - 1];
                        if (!EmbeddedArchive.HasZipEndRecord(lastVol))
                            extraReason = "分卷不齐全，停止解压：" + Path.GetFileName(lastVol) + " 之后缺少后续分卷";
                    }
                }
                else if (vol.Kind == "rar-part" || vol.Kind == "rar-old")
                {
                    var lastVol = vol.Volumes[vol.Volumes.Count - 1];
                    var rarInfo = EmbeddedArchive.SplitVolumeInfo(lastVol);
                    if (Regex.IsMatch(rarInfo.Format ?? "", "^RAR"))
                    {
                        if (rarInfo.HeaderEncrypted)
                        {
                            if (vol.Kind == "rar-part" && vol.Volumes.Count == 1)
                                extraReason = "分卷不齐全，停止解压：" + Path.GetFileName(lastVol) + " 之后缺少后续分卷";
                        }
                        else if (rarInfo.IsVolume && rarInfo.NeedsMoreVolumes)
                            extraReason = "分卷不齐全，停止解压：" + Path.GetFileName(lastVol) + " 之后缺少后续分卷";
                    }
                }
            }
            var complete = firstExists && missing.Count == 0 && zero.Count == 0 && extraReason == "";
            var reason = "";
            if (!complete)
            {
                if (extraReason != "") reason = extraReason;
                else if (!firstExists) reason = "分卷不齐全，停止解压：找不到第一卷（" + Path.GetFileName(first) + "）";
                else if (zero.Count > 0) reason = "分卷不齐全，停止解压：分卷为空（" + JoinNames(FileNames(zero), 8) + "）";
                else if (missing.Count > 0) reason = "分卷不齐全，停止解压：缺少 " + JoinNames(missing, 8);
                else reason = "分卷不齐全，停止解压：" + Path.GetFileName(path);
            }
            var members = new List<VolumeMember>();
            var seenMember = new HashSet<string>();
            foreach (var vp in vol.Volumes)
            {
                if (string.IsNullOrEmpty(vp) || !File.Exists(vp)) continue;
                var key = Lower(vp);
                if (!seenMember.Add(key)) continue;
                var size = 0L;
                try { size = new FileInfo(vp).Length; } catch { }
                members.Add(new VolumeMember { Index = members.Count + 1, Path = vp, Size = size, NeedsMore = false });
            }
            if (File.Exists(path))
            {
                var key = Lower(path);
                if (!seenMember.Contains(key))
                {
                    var size = 0L;
                    try { size = new FileInfo(path).Length; } catch { }
                    members.Add(new VolumeMember { Index = members.Count + 1, Path = path, Size = size, NeedsMore = false });
                }
            }
            var groupBase = GroupBaseName(first != "" && File.Exists(first) ? first : path, vol.Kind);
            var formatLabel = meta.Format;
            if (formatLabel == "")
                formatLabel = (vol.Kind == "numeric" || vol.Kind == "7z-split") ? "7Z" : (vol.Kind == "zip-split" ? "ZIP" : "RAR");
            return new SplitInspectResult
            {
                IsVolume = true, Complete = complete, First = first, FirstExists = firstExists,
                Kind = vol.Kind, Missing = missing, Zero = zero, Reason = reason,
                Content = content, Vol = vol, Meta = meta, Members = members,
                Dir = dir, BaseName = groupBase, Format = formatLabel, ExpectedBytes = expectedBytes
            };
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
        }

        public static List<VolumeGroup> BuildVolumeGroups(IEnumerable<string> arr)
        {
            var groups = new List<VolumeGroup>();
            var byFirst = new Dictionary<string, VolumeGroup>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in arr)
            {
                var vol = GroupInfo(path);
                var first = vol.First;
                var key = Lower(first);
                VolumeGroup group;
                if (byFirst.TryGetValue(key, out group))
                {
                    group.Selected.Add(path);
                    continue;
                }
                group = new VolumeGroup
                {
                    First = first, FirstExists = vol.FirstExists, Selected = new List<string> { path },
                    Volumes = vol.Volumes, Missing = vol.Missing, Zero = vol.Zero, Kind = vol.Kind,
                    IsFirstSelected = false
                };
                byFirst[key] = group;
                groups.Add(group);
            }
            foreach (var group in groups)
            {
                foreach (var selected in group.Selected)
                    if (Lower(selected) == Lower(group.First))
                        group.IsFirstSelected = true;
                group.SetBytes = SetSize(new VolumeSet { Volumes = group.Volumes });
            }
            return groups;
        }

        public static VolumeSet GroupInfo(string path)
        {
            var vol = Volumes(path);
            if (vol.Kind == "single")
            {
                var content = EmbeddedArchive.SplitVolumeInfo(path);
                if (content.Detected && content.Kind == "zip-split")
                {
                    var split = InspectSplit(path);
                    var volumes = split.Vol != null && split.Vol.Volumes != null ? split.Vol.Volumes : new List<string> { path };
                    return new VolumeSet
                    {
                        First = split.First, FirstExists = split.FirstExists, Volumes = volumes,
                        Missing = split.Missing, Zero = split.Zero, Kind = split.Kind,
                        ZipBase = split.Vol != null ? split.Vol.ZipBase : "", IsFirst = true
                    };
                }
            }
            return vol;
        }
    }
}

