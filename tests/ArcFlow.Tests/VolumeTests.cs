using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Verification;

namespace ArcFlow.Tests
{
    internal static partial class Program
    {
        // 只合成解析器要读的卷头和尾记录，不依赖安装目录、密码库或外部引擎。
        private static uint VolumeCrc(byte[] bytes, int start)
        {
            uint crc = 0xffffffffU;
            for (var i = start; i < bytes.Length; i++)
            {
                crc ^= bytes[i];
                for (var bit = 0; bit < 8; bit++)
                    crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0U : 0xedb88320U);
            }
            return ~crc;
        }

        private static byte[] SevenVolumeHeader(long bytes)
        {
            var header = new byte[32];
            new byte[] { 0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c, 0, 4 }.CopyTo(header, 0);
            BitConverter.GetBytes(bytes - 33).CopyTo(header, 12);
            header[20] = 1;
            BitConverter.GetBytes(VolumeCrc(header, 12)).CopyTo(header, 8);
            return header;
        }

        private static byte[] RarVolumeHeader(byte number, bool more)
        {
            var bytes = new List<byte> { 0x52, 0x61, 0x72, 0x21, 0x1a, 7, 1, 0 };
            foreach (var block in new[] { new byte[] { 4, 1, 0, 3, number }, new byte[] { 3, 5, 0, (byte)(more ? 1 : 0) } })
            {
                bytes.AddRange(BitConverter.GetBytes(VolumeCrc(block, 0)));
                bytes.AddRange(block);
            }
            return bytes.ToArray();
        }

        private static void TestVolumeRepairs()
        {
            var root = Path.GetDirectoryName(TempPath("volumes"));
            try
            {
                Func<int, string> part = n => Path.Combine(root, "压缩 包.7z." + n.ToString("D3", CultureInfo.InvariantCulture));
                File.WriteAllBytes(part(1), SevenVolumeHeader(3200));
                var tail = ArchiveDetect.InspectSplit(part(1));
                Check("7z missing tail before scheduling", tail.IsVolume && tail.CompleteKnown && !tail.Complete
                    && !tail.CanProbe && !tail.Vol.Complete && tail.ExpectedBytes == 3200 && tail.Reason.Contains("总大小不足"));
                var pending = ArchiveDetect.BuildVolumeGroups(new[] { part(1) }).Single();
                Check("one pending group for plan and watch", !pending.Complete && !pending.CanProbe
                    && pending.Signature == tail.Signature && pending.Reason == tail.Reason);
                var list = ArchiveListService.ListGroup(pending, null, "", 0, 936);
                Check("list rejects missing tail before engine", list.Status == "failed" && list.Issues.Single().Message == tail.Reason);
                var service = new ArchiveCheckService(null, null, "");
                VolumeSet vol;
                string stop;
                var verify = service.PrepareVerify(part(1), out vol, out stop);
                Check("test rejects missing tail before engine", stop == "incomplete" && verify.Incomplete && verify.Reason == tail.Reason);
                var detected = ArchiveDetect.Detect(part(1), new DetectOptions { CodePage = "936", Deep = true });
                Check("detect reuses blocked volume", detected.Status == "partial" && !detected.Split.Complete
                    && detected.Encoding.Incomplete && detected.Nested.Reason == tail.Reason);

                for (var n = 2; n <= 99; n++) File.WriteAllBytes(part(n), new byte[32]);
                var at99 = ArchiveDetect.GroupInfo(part(99));
                Check("numeric 99 still pending", !at99.Complete && at99.First == part(1) && at99.Volumes.Count == 99);
                File.WriteAllBytes(part(100), new byte[0]);
                var empty = ArchiveDetect.GroupInfo(part(100));
                Check("empty 100 joins changed group", !empty.IsFirst && !empty.Complete && empty.Zero.Single() == part(100)
                    && empty.Signature != at99.Signature && empty.First == part(1));
                File.WriteAllBytes(part(100), new byte[32]);
                var done = ArchiveDetect.InspectSplit(part(100));
                Check("100 joins by first width and header", done.Complete && done.CompleteKnown && done.Format == "7Z"
                    && done.First == part(1) && done.Members.Last().Index == 100 && done.Signature != empty.Signature
                    && done.Signature == ArchiveDetect.GroupInfo(part(1)).Signature);
                Check("supplement leaves old snapshot intact", empty.Snapshot.Zero.Count == 1 && empty.Snapshot.SetBytes == 3168
                    && !tail.Snapshot.Complete && tail.Snapshot.Members.Count == 1);

                Eq("numeric part name crosses 99", "numeric", EmbeddedArchive.SplitPartNameKind("test.7z.100"));
                var second = Path.Combine(root, "other.7z.001");
                File.WriteAllBytes(second, SevenVolumeHeader(64));
                var third = Path.Combine(root, "other.7z.003");
                File.WriteAllBytes(third, new byte[32]);
                var gap = ArchiveDetect.GroupInfo(third);
                Check("numeric gap blocks even at expected size", gap.Missing.Single() == "other.7z.002" && !gap.Complete);
                int scans;
                var selected = Enumerable.Range(1, 100).Select(part).Reverse().Concat(new[] { part(1), third }).ToList();
                var groups = ArchiveDetect.BuildVolumeGroups(selected, null, out scans);
                Check("one directory enumeration for many selections", scans == 1 && groups.Count == 2
                    && groups[0].Selected.Count == 101 && groups[0].IsFirstSelected && groups[0].Complete
                    && groups[0].SetBytes == 3200 && !groups[1].IsFirstSelected && !groups[1].Complete);
                var preindexed = ArchiveDetect.BuildVolumeGroups(new[] { part(100), second }, Directory.EnumerateFiles(root), out scans);
                Check("already enumerated directory reused", scans == 0 && preindexed[0].Signature == done.Signature
                    && !preindexed[0].IsFirstSelected && preindexed[1].Signature == gap.Signature);
                selected.Clear();
                groups[0].Volumes.Clear();
                done.Members[0].Size = -1;
                done.Vol.Volumes.Clear();
                Check("legacy DTO mutation cannot change snapshot", done.Snapshot.Volumes.Count == 100
                    && done.Snapshot.Members[0].Size == 32 && groups[0].Snapshot.Volumes.Count == 100
                    && groups[0].Selected.Count == 101 && groups[0].ToVolumeSet().Volumes.Count == 100);
                var stableFirst = File.GetLastWriteTimeUtc(part(1));
                File.SetLastWriteTimeUtc(part(75), File.GetLastWriteTimeUtc(part(75)).AddSeconds(-10));
                Check("secondary timestamp changes group signature", ArchiveDetect.GroupInfo(part(1)).Signature != done.Signature
                    && File.GetLastWriteTimeUtc(part(1)) == stableFirst);
                var source = new List<string> { part(1) };
                var missing = new List<string> { "x.002" };
                var zero = new List<string> { part(1) };
                var copy = ArchiveDetect.MakeVolumeSet(part(1), source, missing, zero, "numeric");
                source.Clear();
                missing.Clear();
                zero.Clear();
                Check("factory copies all lists", copy.Volumes.Count == 1 && copy.Missing.Count == 1 && copy.Zero.Count == 1
                    && !copy.Complete && ((IList<string>)copy.Snapshot.Volumes).IsReadOnly);
                var ext = ArchiveExtensions.BuiltinArchiveExtensions();
                Check("builtin archive extensions protected", ext.IsReadOnly && ArchiveExtensions.IsBuiltinArchiveExtension("7Z"));

                var orphan = Path.Combine(root, "orphan.7z.100");
                File.WriteAllBytes(orphan, new byte[4]);
                var noFirst = ArchiveDetect.GroupInfo(orphan);
                Check("orphan 100 cannot run", !noFirst.FirstExists && !noFirst.CanProbe && noFirst.Missing.Contains("orphan.7z.001"));
                var huge = Path.Combine(root, "sparse.7z.2147483647");
                File.WriteAllBytes(huge, new byte[4]);
                var sparse = ArchiveDetect.GroupInfo(huge);
                Check("sparse numbering bounded", !sparse.Complete && sparse.Missing.Count <= 1025);
                var unknown = Path.Combine(root, "unknown.001");
                File.WriteAllBytes(unknown, new byte[] { 0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c, 0, 4 });
                var undecided = ArchiveDetect.InspectSplit(unknown);
                Check("unknown is probe-only", !undecided.Complete && !undecided.CompleteKnown && undecided.CanProbe
                    && !ArchiveDetect.Detect(unknown).Split.CompleteKnown);

                var a = Path.Combine(root, "a.part1.rar");
                var b = Path.Combine(root, "a.part2.rar");
                var unrelated = Path.Combine(root, "b.part2.rar");
                File.WriteAllBytes(a, RarVolumeHeader(0, true));
                File.WriteAllBytes(unrelated, RarVolumeHeader(1, false));
                Check("unrelated RAR5 tail cannot complete a group", !ArchiveDetect.GroupInfo(a).Complete
                    && !ArchiveDetect.GroupInfo(unrelated).FirstExists);
                File.WriteAllBytes(b, RarVolumeHeader(1, false));
                var rar = ArchiveDetect.BuildVolumeGroups(new[] { b, a, unrelated });
                Check("RAR5 group keeps CLI kind and original selections", rar.Count == 2 && rar[0].Kind == "rar-part"
                    && rar[0].Complete && rar[0].First == a && rar[0].Selected.SequenceEqual(new[] { b, a })
                    && !rar[1].Complete && ArchiveDetect.InspectSplit(b).Kind == "rar5");
                var broken = Path.Combine(root, "broken.part1.rar");
                File.WriteAllBytes(broken, new byte[32]);
                Check("orphan part1 blocked consistently", !ArchiveDetect.GroupInfo(broken).CanProbe
                    && ArchiveDetect.Detect(broken).Status == "partial");

                var z1 = Path.Combine(root, "pack.z01");
                var z2 = Path.Combine(root, "pack.z02");
                var zip = Path.Combine(root, "pack.zip");
                File.WriteAllBytes(z1, new byte[] { 80, 75, 7, 8, 1, 2, 3, 4 });
                var zOrphan = ArchiveDetect.GroupInfo(z1);
                Check("orphan zip descriptor", !zOrphan.FirstExists && !zOrphan.Complete && zOrphan.Missing.Contains("pack.zip"));
                File.WriteAllBytes(zip, new byte[0]);
                var withZero = ArchiveDetect.BuildVolumeGroups(new[] { zip, z1 }).Single();
                Check("zero zip main stays pending", !withZero.Complete && withZero.Zero.Single() == zip);
                var eocd = new byte[68];
                new byte[] { 80, 75, 1, 2 }.CopyTo(eocd, 0);
                new byte[] { 80, 75, 5, 6, 2, 0, 2, 0, 1, 0, 1, 0, 46 }.CopyTo(eocd, 46);
                File.WriteAllBytes(zip, eocd);
                Check("zip main declares missing second part", ArchiveDetect.GroupInfo(z1).Missing.Contains("pack.z02"));
                File.WriteAllBytes(z2, new byte[16]);
                var zipGroup = ArchiveDetect.BuildVolumeGroups(new[] { z2, zip, z1 }).Single();
                Check("raw zip continuation follows main", zipGroup.Complete && zipGroup.First == zip
                    && zipGroup.Volumes.SequenceEqual(new[] { zip, z1, z2 }) && zipGroup.Signature != zOrphan.Signature);

                var args = typeof(ArchiveDetect).GetMethod("BuildListingArguments", BindingFlags.NonPublic | BindingFlags.Static);
                var cpArgs = (string)args.Invoke(null, new object[] { "中文 包.zip", "", 936 });
                var autoArgs = (string)args.Invoke(null, new object[] { "中文 包.zip", "", 0 });
                Check("listing command applies requested input code page", cpArgs.Contains(" -mcp=936 ")
                    && cpArgs.EndsWith("\"中文 包.zip\"", StringComparison.Ordinal) && !autoArgs.Contains("-mcp="));
                var invalid = ArchiveListService.List(zip, null, "", 0, 70000);
                Check("invalid list code page rejected before launch", invalid.Issues.Single().Message.Contains("代码页"));
                var invalidDetect = ArchiveDetect.Detect(zip, new DetectOptions { CodePage = "936 -x" });
                Check("detect does not pass raw options", invalidDetect.Encoding.Reason.Contains("代码页"));
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }
    }
}
