using System;
using System.Collections.Generic;
using System.IO;
using ArcFlow.Core.Passwords;

namespace ArcFlow.Core.Archives
{
    public sealed class ArchiveListIssue
    {
        public string Path = "";
        public string Message = "";
    }

    public sealed class ArchiveListEntry
    {
        public string Path = "";
        public bool Folder;
        public long Size;
        public string Time = "";
        public bool Encrypted;
    }

    public sealed class ArchiveListing
    {
        public string Archive = "";
        internal long ZipPrefix;
        public bool Readable;
        public bool Encrypted;
        public bool Locked;
        public bool Incomplete;
        public int Files;
        public int Folders;
        public long Bytes;
        public int TotalEntries;
        public int ReturnedEntries;
        public bool Truncated;
        public string DetectedCodePage = "";
        public List<ArchiveListEntry> Entries = new List<ArchiveListEntry>();
    }

    public sealed class ArchiveListResult
    {
        public string Status = "failed";
        public string DetectedCodePage = "";
        public List<ArchiveListIssue> Issues = new List<ArchiveListIssue>();
        public ArchiveListing Listing;
    }

    /// <summary>SmartZip 4.16 ListArchives / BuildListingJson 的迁移。</summary>
    public static class ArchiveListService
    {
        public static ArchiveListResult List(string path, PasswordSession passwords, string sevenZipExe, int limit)
        {
            return List(path, passwords, sevenZipExe, limit, 0);
        }

        public static ArchiveListResult List(string path, PasswordSession passwords, string sevenZipExe, int limit, int codePage = 0)
        {
            return ListCore(path, ArchiveDetect.GroupInfo(path), passwords, sevenZipExe, limit, codePage);
        }

        public static ArchiveListResult ListGroup(ArchiveDetect.VolumeGroup group, PasswordSession passwords,
            string sevenZipExe, int limit, int codePage = 0)
        {
            var path = group.Selected.Count == 0 ? group.Snapshot.First : group.Selected[0];
            return ListCore(path, group.ToVolumeSet(), passwords, sevenZipExe, limit, codePage);
        }

        private static ArchiveListResult ListCore(string path, VolumeSet vol, PasswordSession passwords,
            string sevenZipExe, int limit, int codePage)
        {
            var result = new ArchiveListResult();
            var issuePath = path;
            var target = path;
            ArchiveListing listing = null;
            string reason = "";
            if (vol != null && !string.IsNullOrEmpty(vol.First)) target = vol.First;
            if (vol == null || !vol.FirstExists)
            {
                reason = vol != null && vol.Missing != null && vol.Missing.Count > 0
                    ? "缺少分卷：" + ArchiveDetect.JoinNames(vol.Missing)
                    : "找不到第一卷或文件不存在：" + Path.GetFileName(target);
                issuePath = path;
                result.Issues.Add(new ArchiveListIssue { Path = issuePath, Message = reason });
            }
            else if (vol.Missing != null && vol.Missing.Count > 0)
            {
                reason = "缺少分卷：" + ArchiveDetect.JoinNames(vol.Missing);
                issuePath = target;
                result.Issues.Add(new ArchiveListIssue { Path = issuePath, Message = reason });
            }
            else if (vol.Zero != null && vol.Zero.Count > 0)
            {
                var names = new List<string>();
                foreach (var zp in vol.Zero) names.Add(Path.GetFileName(zp));
                reason = "分卷为空（可能还没下载完整）：" + ArchiveDetect.JoinNames(names);
                issuePath = target;
                result.Issues.Add(new ArchiveListIssue { Path = issuePath, Message = reason });
            }
            else if (!vol.CanProbe)
                result.Issues.Add(new ArchiveListIssue { Path = target, Message = vol.Reason });
            else
            {
                string detectedCodePage;
                var data = ArchiveDetect.ReadListingWithAutoCodePage(sevenZipExe, target, passwords, codePage, out detectedCodePage);
                if (data == null || !data.Readable)
                {
                    reason = data != null && data.Locked
                        ? "压缩包已加密，需要密码（可用 --password=... 或密码库）"
                        : (data != null && !string.IsNullOrEmpty(data.Error) ? data.Error : "无法读取压缩包目录");
                    issuePath = target;
                    result.Issues.Add(new ArchiveListIssue { Path = issuePath, Message = reason });
                }
                else if (data.Locked)
                {
                    reason = "压缩包已加密，需要密码（可用 --password=... 或密码库）";
                    issuePath = target;
                    result.Issues.Add(new ArchiveListIssue { Path = issuePath, Message = reason });
                }
                else
                {
                    listing = new ArchiveListing
                    {
                        Archive = target, Readable = true, Encrypted = data.Encrypted,
                        Locked = false, Incomplete = data.Incomplete, TotalEntries = data.Entries.Count,
                        DetectedCodePage = detectedCodePage ?? ""
                    };
                    result.DetectedCodePage = detectedCodePage ?? "";
                    foreach (var entry in data.Entries)
                    {
                        if (entry.Folder) listing.Folders++;
                        else
                        {
                            listing.Files++;
                            listing.Bytes += entry.Size;
                        }
                    }
                    var returned = 0;
                    foreach (var entry in data.Entries)
                    {
                        if (limit > 0 && returned >= limit)
                        {
                            listing.Truncated = true;
                            break;
                        }
                        listing.Entries.Add(new ArchiveListEntry
                        {
                            Path = entry.Path, Folder = entry.Folder, Size = entry.Size,
                            Time = entry.Time ?? "", Encrypted = entry.Encrypted
                        });
                        returned++;
                    }
                    listing.ReturnedEntries = returned;
                    result.Status = data.Incomplete ? "partial" : "ok";
                    if (data.Incomplete)
                        result.Issues.Add(new ArchiveListIssue { Path = target, Message = "压缩包不完整，以下目录可能缺项" });
                }
            }
            result.Listing = listing;
            if (listing == null) result.Status = "failed";
            return result;
        }
    }

}
