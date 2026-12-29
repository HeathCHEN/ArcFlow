using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ArcFlow.Core.Archives
{
    /// <summary>一次扫描的文件事实。旧 VolumeMember 只作兼容输出。</summary>
    public sealed class VolumeMemberSnapshot
    {
        public readonly string Path;
        public readonly long Index;
        public readonly long Size;
        public readonly long LastWriteUtcTicks;
        public readonly bool NeedsMore;
        public readonly bool Exists;

        internal VolumeMemberSnapshot(string path, long index, bool needsMore)
        {
            Path = path;
            Index = index;
            NeedsMore = needsMore;
            try
            {
                var file = new FileInfo(path);
                Size = file.Length;
                LastWriteUtcTicks = file.LastWriteTimeUtc.Ticks;
                Exists = true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>与用户选择无关的卷组事实。执行前应重新检查，不能用作删除授权。</summary>
    public sealed class VolumeSnapshot
    {
        public readonly string First;
        public readonly bool FirstExists;
        public readonly string Kind;
        public readonly string ZipBase;
        public readonly ReadOnlyCollection<VolumeMemberSnapshot> Members;
        public readonly ReadOnlyCollection<string> Volumes;
        public readonly ReadOnlyCollection<string> Missing;
        public readonly ReadOnlyCollection<string> Zero;
        public readonly long SetBytes;
        public readonly long ExpectedBytes;
        public readonly string Signature;
        public readonly string Reason;
        public readonly bool CompleteKnown;
        public readonly bool Complete;
        public bool CanProbe { get { return Complete || !CompleteKnown; } }

        internal VolumeSnapshot(string first, bool exists, string kind, IEnumerable<VolumeMemberSnapshot> members,
            IEnumerable<string> missing, IEnumerable<string> zero, long expectedBytes, string failure, string unknown, string zipBase = "")
        {
            First = first;
            FirstExists = exists;
            Kind = kind;
            ZipBase = zipBase;
            Members = members.ToList().AsReadOnly();
            Volumes = Members.Select(m => m.Path).ToList().AsReadOnly();
            Missing = missing.ToList().AsReadOnly();
            Zero = zero.Concat(Members.Where(m => m.Exists && m.Size == 0).Select(m => m.Path))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList().AsReadOnly();
            SetBytes = Members.Sum(m => m.Size);
            ExpectedBytes = expectedBytes;
            Signature = ComputeSignature(Members, Missing);

            var errors = new List<string>();
            if (!exists) errors.Add("找不到第一卷（" + Path.GetFileName(first) + "）");
            if (Missing.Count > 0) errors.Add("缺少 " + ArchiveDetect.JoinNames(Missing.ToList(), 8));
            if (Zero.Count > 0) errors.Add("分卷为空（" + ArchiveDetect.JoinNames(Zero.Select(Path.GetFileName).ToList(), 8) + "）");
            if (Members.Count == 0 || Members.Any(m => !m.Exists)) errors.Add("文件不存在或无法读取");
            if (!string.IsNullOrEmpty(failure)) errors.Add(failure);
            CompleteKnown = errors.Count != 0 || string.IsNullOrEmpty(unknown);
            Complete = CompleteKnown && errors.Count == 0;
            Reason = errors.Count > 0 ? "分卷不齐全，停止解压：" + string.Join("；", errors)
                : Complete ? "" : "分卷完整度未知：" + unknown;
        }

        internal static string ComputeSignature(IEnumerable<VolumeMemberSnapshot> members, IEnumerable<string> missing)
        {
            var text = new StringBuilder();
            foreach (var m in members)
                text.Append(Path.GetFullPath(m.Path).ToLowerInvariant()).Append('|')
                    .Append(m.Exists ? m.Size.ToString(CultureInfo.InvariantCulture) : "-").Append('|')
                    .Append(m.LastWriteUtcTicks.ToString(CultureInfo.InvariantCulture)).Append('\n');
            foreach (var name in missing) text.Append("missing|").Append(name.ToLowerInvariant()).Append('\n');
            var bytes = Encoding.Unicode.GetBytes(text.ToString());
            return EmbeddedArchive.ComputeCrc32(bytes, 0, bytes.Length).ToString("X8");
        }

        internal VolumeSet ForSelection(string selected)
        {
            return new VolumeSet
            {
                Snapshot = this, First = First, FirstExists = FirstExists, Kind = Kind,
                IsFirst = FirstExists && !string.IsNullOrEmpty(selected) &&
                    string.Equals(Path.GetFullPath(selected), Path.GetFullPath(First), StringComparison.OrdinalIgnoreCase),
                Volumes = Volumes.ToList(), Missing = Missing.ToList(), Zero = Zero.ToList(),
                Complete = Complete, Signature = Signature, ZipBase = ZipBase
            };
        }
    }
}
