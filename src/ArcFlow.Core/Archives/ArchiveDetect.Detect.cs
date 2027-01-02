using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Mojibake;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Util;
using ArcFlow.Core.Verification;

namespace ArcFlow.Core.Archives
{
    public sealed class DetectOptions
    {
        public bool Verify;
        public bool Encoding;
        public bool Precheck;
        public bool Deep;
        public string PrecheckDir = "";
        public string CodePage = "";
        public List<string> ConfiguredExts;
        public ArcFlow.Core.Passwords.PasswordSession Passwords;
        public string SevenZipExe = "";
    }

    public sealed class DetectVerifyInfo
    {
        public bool Checked;
        public bool Ok;
        public string Reason = "";
        public string Warning = "";
        public bool Encrypted;
        public bool Corrupt;
        public bool Invalid;
        public bool Incomplete;
        public List<string> Missing = new List<string>();
        public int Volumes;
        public long Size;
        public int Code = -1;
    }

    public sealed class DetectEncodingInfo
    {
        public bool Checked;
        public bool Readable;
        public bool Locked;
        public bool Encrypted;
        public bool Incomplete;
        public bool Garbled;
        public string CodePage = "";
        public string DetectedCodePage = "";
        public string RecommendedCodePage = "";
        public int Entries;
        public string Reason = "";
    }

    public sealed class DetectPrecheckInfo
    {
        public bool Checked;
        public bool Ok;
        public bool Enough;
        public long NeedBytes;
        public int Conflicts;
        public string TargetDir = "";
        public long TargetFreeBytes;
        public string TempDir = "";
        public long TempFreeBytes;
        public string Reason = "";
    }

    public sealed class DetectNestedEntry
    {
        public string Path = "";
        public string Name = "";
        public string Extension = "";
        public long Size;
        public bool Encrypted;
        public string FormatHint = "";
    }

    public sealed class DetectNestedInfo
    {
        public bool Checked;
        public bool Readable;
        public int Count;
        public bool Truncated;
        public List<DetectNestedEntry> Entries = new List<DetectNestedEntry>();
        public string Reason = "";
    }

    internal sealed class DetectListingEntry
    {
        public string Path = "";
        public bool Anti;
        public bool Folder;
        public long Size;
        public string Time = "";
        public bool Encrypted;
    }

    internal sealed class DetectListingData
    {
        public bool Readable;
        public bool Locked;
        public bool Encrypted;
        public bool Incomplete;
        public int ExitCode = -1;
        public string Error = "";
        public List<DetectListingEntry> Entries = new List<DetectListingEntry>();
    }

    public sealed class DetectError
    {
        public string Path = "";
        public string Message = "";
    }

    public sealed class DetectSplitInfo
    {
        public bool IsVolume;
        public bool Complete;
        public bool CompleteKnown;
        public string Kind = "single";
        public string First = "";
        public bool FirstExists;
        public int PresentVolumes;
        public int ExpectedVolumes = -1;
        public bool ExpectedKnown;
        public List<string> Missing = new List<string>();
        public List<string> Zero = new List<string>();
        public string Reason = "";
        public string ContentFormat = "";
        public bool HeaderEncrypted;
        public bool NeedsMoreVolumes;
    }

    public sealed class ArchiveDetectItem
    {
        public string Status = "ok";
        public string Path = "";
        public string Name = "";
        public bool Exists;
        public bool IsDirectory;
        public long Size;
        public string Mtime = "";
        public string Extension = "";
        public bool ExtensionLooksArchive;
        public bool ExtensionMismatch;
        public bool Renamed;
        public bool FakeExtension;
        public bool IsArchive;
        public string Format = "";
        public bool Sfx;
        public string SfxStub = "";
        public DetectSplitInfo Split = new DetectSplitInfo();
        public EmbeddedInfo Embedded = new EmbeddedInfo();
        public DetectVerifyInfo Verify;
        public DetectEncodingInfo Encoding;
        public DetectPrecheckInfo Precheck;
        public DetectNestedInfo Nested;
        public string Reason = "";
        public List<DetectError> Errors = new List<DetectError>();
    }

    public static partial class ArchiveDetect
    {
        public static ArchiveDetectItem Detect(string path, DetectOptions options = null)
        {
            if (options == null) options = new DetectOptions();
            var ext = Path.GetExtension(path ?? "").TrimStart('.').ToLowerInvariant();
            var name = Path.GetFileName(path ?? "");
            var item = new ArchiveDetectItem
            {
                Status = "ok", Path = path ?? "", Name = name, Exists = false, IsDirectory = false,
                Size = 0, Mtime = "", Extension = ext,
                ExtensionLooksArchive = false, ExtensionMismatch = false, Renamed = false, FakeExtension = false,
                IsArchive = false, Format = "", Sfx = false, SfxStub = "",
                Split = new DetectSplitInfo
                {
                    IsVolume = false, Complete = false, CompleteKnown = false, Kind = "single",
                    First = path ?? "", FirstExists = false, PresentVolumes = 0, ExpectedVolumes = -1,
                    ExpectedKnown = false, Missing = new List<string>(), Zero = new List<string>(),
                    Reason = "", ContentFormat = "", HeaderEncrypted = false, NeedsMoreVolumes = false
                },
                Embedded = new EmbeddedInfo
                {
                    Found = false, Format = "", Offset = 0, End = 0, EndKnown = true, Encrypted = false,
                    Candidates = 0, Damaged = 0, Failure = "no-candidate", Reason = "未检测内嵌压缩包"
                },
                Reason = "", Errors = new List<DetectError>()
            };

            if (Directory.Exists(path))
            {
                item.Exists = true;
                item.IsDirectory = true;
                item.Status = "failed";
                item.Reason = "仅支持检测文件路径（输入是文件夹）";
                item.Errors.Add(new DetectError { Path = path, Message = item.Reason });
                return item;
            }
            if (!File.Exists(path))
            {
                item.Status = "failed";
                item.Reason = "文件不存在";
                item.Errors.Add(new DetectError { Path = path, Message = item.Reason });
                return item;
            }
            item.Exists = true;
            try { item.Size = new FileInfo(path).Length; }
            catch (Exception ex)
            {
                item.Status = "failed";
                item.Reason = "无法读取文件大小：" + ex.Message;
                item.Errors.Add(new DetectError { Path = path, Message = item.Reason });
                return item;
            }
            try { item.Mtime = File.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm:ss"); }
            catch { item.Mtime = ""; }
            var readable = false;
            try
            {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    readable = true;
            }
            catch { readable = false; }
            if (!readable)
            {
                item.Status = "failed";
                item.Reason = "无法读取文件（权限不足、被占用或 IO 错误）";
                item.Errors.Add(new DetectError { Path = path, Message = item.Reason });
                return item;
            }

            item.ExtensionLooksArchive = ArchiveExtensions.IsArchiveExt(ext, options.ConfiguredExts);
            var native = EmbeddedArchive.NativeAtZero(path);
            var magicFormat = MagicFormat(path);

            var splitRaw = InspectSplit(path);
            var splitReject = splitRaw.IsVolume ? null : SplitPartRejectInfo(path);
            var vol = splitRaw.Vol;
            var isVol = splitRaw.IsVolume;
            var expectedVolumes = -1;
            if (isVol)
            {
                // 缺号只能说明已见卷之间有空缺，不能据此断言尾卷已经到达。
                if (splitRaw.Kind == "zip-split" && splitRaw.FirstExists && splitRaw.Zero.Count == 0
                    && splitRaw.Missing.Count > 0 && !HasName(splitRaw.Missing, "其余分卷"))
                    expectedVolumes = vol.Volumes.Count + splitRaw.Missing.Count;
                else if (splitRaw.Complete)
                    expectedVolumes = vol.Volumes.Count;
            }
            var content = splitRaw.Content;
            item.Split = new DetectSplitInfo
            {
                IsVolume = isVol, Complete = isVol && splitRaw.Complete, CompleteKnown = isVol && splitRaw.CompleteKnown,
                Kind = splitRaw.Kind, First = splitRaw.First, FirstExists = splitRaw.FirstExists,
                PresentVolumes = vol.Volumes.Count,
                ExpectedVolumes = expectedVolumes, ExpectedKnown = expectedVolumes >= 0,
                Missing = splitRaw.Missing, Zero = splitRaw.Zero, Reason = splitRaw.Reason,
                ContentFormat = content != null ? content.Format : "",
                HeaderEncrypted = content != null && content.HeaderEncrypted,
                NeedsMoreVolumes = content != null && content.NeedsMoreVolumes
            };

            SfxInfoResult sfxInfo = null;
            if (isVol)
            {
                item.Embedded = new EmbeddedInfo
                {
                    Found = false, Format = "", Offset = 0, End = 0, EndKnown = true, Encrypted = false,
                    Candidates = 0, Damaged = 0, Failure = "skipped-volume",
                    Reason = "分卷成员按整组处理，未单独扫描单卷内嵌压缩包", Native = false
                };
            }
            else if (native != null)
            {
                item.Embedded = new EmbeddedInfo
                {
                    Found = false, Format = native.Format, Offset = 0, End = native.End,
                    EndKnown = native.EndKnown, Encrypted = native.Encrypted,
                    Candidates = 0, Damaged = 0, Failure = "none",
                    Reason = "文件本身是完整压缩包（偏移 0），无额外内嵌压缩包", Native = true
                };
            }
            else if (splitReject != null)
            {
                item.Embedded = new EmbeddedInfo
                {
                    Found = false, Format = "", Offset = 0, End = 0, EndKnown = true, Encrypted = false,
                    Candidates = 0, Damaged = 1, Failure = "split-part",
                    Reason = splitReject.Reason, Native = false
                };
            }
            else
            {
                sfxInfo = SfxInfo(path);
                if (sfxInfo != null)
                {
                    item.Embedded = new EmbeddedInfo
                    {
                        Found = true, Format = sfxInfo.Format, Offset = sfxInfo.Offset, End = sfxInfo.End,
                        EndKnown = sfxInfo.EndKnown, Encrypted = sfxInfo.Encrypted,
                        Candidates = sfxInfo.Candidates, Damaged = sfxInfo.Damaged, Failure = sfxInfo.Failure,
                        Reason = "发现自解压压缩包 " + sfxInfo.Format + "（偏移 " + sfxInfo.Offset
                            + (sfxInfo.EndKnown ? "，结束 " + sfxInfo.End : "，结束位置未确认") + "）",
                        Native = false
                    };
                }
                else item.Embedded = ProbeEmbeddedInfo(path);
            }

            var isSfx = sfxInfo != null;
            var splitContentDetected = content != null && content.Detected && content.Format != "";
            var isArchive = magicFormat != "" || isSfx || (isVol && splitContentDetected);
            var format = isSfx ? sfxInfo.Format
                : (native != null ? native.Format
                : (magicFormat != "" ? magicFormat
                : ((isVol && splitContentDetected) ? content.Format : "")));
            if (isVol && splitRaw.Complete && !isArchive && !string.IsNullOrEmpty(splitRaw.Format))
            {
                format = splitRaw.Format == "7Z" ? "7z" : splitRaw.Format;
                isArchive = true;
            }
            item.IsArchive = isArchive;
            item.Format = format;
            item.Sfx = isSfx;
            if (isSfx) item.SfxStub = sfxInfo.SfxStub;
            var expectedFormat = ExpectedFormatForExt(ext);
            var extLow = ext.ToLowerInvariant();
            if (isSfx && (extLow == "exe" || extLow == "com" || extLow == "scr"))
            {
                item.ExtensionMismatch = false;
                item.Renamed = false;
                item.FakeExtension = false;
            }
            else
            {
                if (isArchive)
                {
                    if (!item.ExtensionLooksArchive) item.ExtensionMismatch = true;
                    else if (expectedFormat != "" && !FormatMatches(expectedFormat, format)) item.ExtensionMismatch = true;
                }
                else if (item.ExtensionLooksArchive) item.ExtensionMismatch = true;
                item.Renamed = isArchive && !item.ExtensionLooksArchive;
                item.FakeExtension = !isArchive && item.ExtensionLooksArchive;
            }

            var status = "ok";
            var reason = "";
            if (isVol)
            {
                if (!splitRaw.Complete)
                {
                    status = "partial";
                    reason = splitRaw.Reason;
                    item.Errors.Add(new DetectError { Path = splitRaw.First != "" ? splitRaw.First : path, Message = reason });
                }
                else
                {
                    var fmt = format != "" ? format : (item.Embedded.Format != "" ? item.Embedded.Format : "未知");
                    reason = "分卷齐全（" + vol.Volumes.Count + " 卷，格式 " + fmt + "）";
                }
            }
            else if (isSfx)
            {
                reason = "自解压压缩包（" + sfxInfo.SfxStub + "，内嵌 " + format + "，偏移 " + sfxInfo.Offset
                    + (sfxInfo.EndKnown ? "，结束 " + sfxInfo.End : "，结束位置未确认") + "）";
                if (item.ExtensionMismatch) reason += "；后缀 ." + item.Extension + " 与内容不符";
            }
            else if (item.Embedded.Found)
            {
                reason = (isArchive ? "压缩包（格式 " + format + "）" : "未直接识别为压缩包")
                    + "；发现内嵌/隐藏压缩包 " + item.Embedded.Format + "（偏移 " + item.Embedded.Offset
                    + (item.Embedded.EndKnown ? "，结束 " + item.Embedded.End : "，结束位置未确认") + "）";
                if (item.ExtensionMismatch) reason += "；后缀 ." + item.Extension + " 与内容不符";
            }
            else if (item.Embedded.Failure == "damaged")
            {
                status = "partial";
                reason = item.Embedded.Reason;
                item.Errors.Add(new DetectError { Path = path, Message = reason });
            }
            else if (item.Embedded.Failure == "split-part")
            {
                status = "partial";
                reason = item.Embedded.Reason;
                item.Errors.Add(new DetectError { Path = path, Message = reason });
            }
            else if (isArchive)
            {
                reason = "压缩包（格式 " + format + "）";
                if (item.ExtensionMismatch) reason += "；后缀 ." + item.Extension + " 与真实格式不一致";
            }
            else if (item.ExtensionLooksArchive)
                reason = "后缀 ." + item.Extension + " 像压缩包，但内容不是可识别的压缩包";
            else
                reason = "未识别为压缩包，未发现内嵌压缩包";

            DetectListingData listing = null;
            var checkEncoding = options.Encoding || !string.IsNullOrEmpty(options.CodePage);
            if (checkEncoding || options.Deep || options.Precheck)
            {
                var cp = 0;
                if (!splitRaw.CanProbe)
                    listing = new DetectListingData { Incomplete = true, Error = splitRaw.Reason };
                else if (!string.IsNullOrEmpty(options.CodePage)
                    && (!int.TryParse(options.CodePage, NumberStyles.None, CultureInfo.InvariantCulture, out cp) || cp <= 0))
                    listing = new DetectListingData { Error = "无效的代码页编号" };
                else
                {
                    string autoCodePage;
                    listing = ReadListingWithAutoCodePage(options.SevenZipExe, vol.First, options.Passwords, cp, out autoCodePage);
                    if (checkEncoding && autoCodePage != "")
                    {
                        var encoding = BuildEncodingInfo(listing, options.CodePage);
                        encoding.Garbled = true;
                        encoding.DetectedCodePage = autoCodePage;
                        encoding.RecommendedCodePage = autoCodePage;
                        encoding.Reason = "检测到疑似 GBK 乱码文件名，已按 UTF-8 重试成功，建议使用 --code-page=" + autoCodePage;
                        item.Encoding = encoding;
                    }
                }
                if (checkEncoding)
                {
                    if (item.Encoding == null || !item.Encoding.Checked)
                        item.Encoding = BuildEncodingInfo(listing, options.CodePage);
                    if (!string.IsNullOrEmpty(options.CodePage) && !item.Encoding.Readable && status == "ok")
                    {
                        status = "partial";
                        reason = item.Encoding.Reason;
                        item.Errors.Add(new DetectError { Path = path, Message = reason });
                    }
                    if (cp == 0 && item.Encoding.Garbled && item.Encoding.DetectedCodePage == "")
                    {
                        var retry = ReadDetectListing(options.SevenZipExe, vol.First, options.Passwords, 65001);
                        var encoding = BuildEncodingInfo(retry, "");
                        if (encoding.Readable && !encoding.Garbled && retry.Entries.Count == listing.Entries.Count)
                        {
                            listing = retry;
                            encoding.DetectedCodePage = encoding.RecommendedCodePage = "65001";
                            encoding.Garbled = true;
                            encoding.Reason = "检测到疑似 GBK 乱码文件名，已按 UTF-8 重试成功，建议使用 --code-page=65001";
                            item.Encoding = encoding;
                        }
                    }
                }
                if (options.Deep) item.Nested = BuildNestedInfo(listing);
            }
            if (options.Verify)
            {
                item.Verify = BuildVerifyInfo(path, options, vol);
                if (!item.Verify.Ok)
                {
                    if (status == "ok") status = "partial";
                    if (reason == "" || isVol) reason = item.Verify.Reason;
                    item.Errors.Add(new DetectError { Path = path, Message = item.Verify.Reason });
                }
            }
            if (options.Precheck)
            {
                item.Precheck = BuildPrecheckInfo(listing, options);
                if (item.Precheck.Checked && !item.Precheck.Enough)
                {
                    if (status == "ok") status = "partial";
                    if (reason == "" || isVol) reason = item.Precheck.Reason;
                    item.Errors.Add(new DetectError { Path = path, Message = item.Precheck.Reason });
                }
            }

            item.Status = status;
            item.Reason = reason;
            return item;
        }

        // -mcp 指归档内文件名编码，-sccWIN 与 RunCapture 的 Encoding.Default 一致。
        internal static string BuildListingArguments(string target, string password, int codePage)
        {
            var cp = codePage == 0 ? "" : " -mcp=" + codePage.ToString(CultureInfo.InvariantCulture);
            return "l -slt -bsp1 -sccWIN" + cp + " " + PathUtil.QuoteArg("-p" + password) + " " + PathUtil.QuoteArg(target);
        }

        internal static DetectListingData ReadDetectListing(string sevenZipExe, string target, PasswordSession passwords, int codePage)
        {
            var data = new DetectListingData();
            if (codePage < 0 || codePage > 65535)
                return new DetectListingData { Error = "无效的代码页编号" };
            if (string.IsNullOrEmpty(sevenZipExe) || !File.Exists(sevenZipExe))
            {
                data.Error = "无法读取压缩包目录";
                return data;
            }
            var attempts = new List<string> { "" };
            if (passwords != null)
            {
                foreach (var p in passwords.Candidates)
                    if (!string.IsNullOrEmpty(p)) attempts.Add(p);
            }
            var runner = new SevenZipRunner();
            foreach (var pw in attempts)
            {
                string stdout, stderr;
                var run = runner.RunCapture(sevenZipExe,
                    BuildListingArguments(target, pw, codePage),
                    true, out stdout, out stderr, null, null);
                var current = new DetectListingData { ExitCode = run.ExitCode };
                var combined = (stdout ?? "") + "\n" + (stderr ?? "");
                current.Locked = Regex.IsMatch(combined, "(?i)wrong password|can not open encrypted archive|cannot open encrypted archive|enter password|encrypted archive");
                current.Incomplete = Regex.IsMatch(combined, "(?i)unexpected end of archive|missing volume");
                if (run.ExitCode == 0)
                {
                    ParseDetectListing(stdout ?? "", current);
                    current.Readable = true;
                }
                else
                {
                    current.Error = !string.IsNullOrEmpty(stderr) && stderr.Trim() != "" ? stderr.Trim()
                        : "无法读取压缩包目录";
                }
                data = current;
                if (!current.Locked) break;
            }
            return data;
        }

        internal static bool HasGarbledListingEntries(DetectListingData data)
        {
            if (data == null || !data.Readable) return false;
            foreach (var entry in data.Entries)
            {
                var name = Path.GetFileName((entry.Path ?? "").Replace('/', '\\'));
                if (MojibakeService.IsGarbledName(name)) return true;
            }
            return false;
        }

        /// <summary>
        /// 旧版 ReadPreviewListing：未显式指定 --code-page 时，若默认列目录出现疑似乱码，
        /// 自动用 UTF-8（-mcp=65001）重试；成功则返回修复后的目录并记录 detectedCodePage。
        /// list / preview / detect 共用，显式 --code-page 不触发自动重试。
        /// </summary>
        internal static DetectListingData ReadListingWithAutoCodePage(string sevenZipExe, string target,
            PasswordSession passwords, int codePage, out string detectedCodePage)
        {
            detectedCodePage = "";
            var data = ReadDetectListing(sevenZipExe, target, passwords, codePage);
            if (codePage != 0 || data == null || !data.Readable || data.Locked) return data;
            if (!HasGarbledListingEntries(data)) return data;
            var retry = ReadDetectListing(sevenZipExe, target, passwords, 65001);
            if (retry != null && retry.Readable && !retry.Locked && !HasGarbledListingEntries(retry))
            {
                detectedCodePage = "65001";
                return retry;
            }
            return data;
        }

        internal static void ParseDetectListing(string text, DetectListingData data)
        {
            var inEntries = false;
            DetectListingEntry current = null;
            foreach (var raw in (text ?? "").Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line == "----------") { inEntries = true; continue; }
                if (!inEntries) continue;
                if (line.StartsWith("Path = ", StringComparison.Ordinal))
                {
                    if (current != null && current.Path != "" && !current.Anti) data.Entries.Add(current);
                    current = new DetectListingEntry { Path = line.Substring(7) };
                }
                else if (current != null && line == "Anti = +")
                {
                    current.Anti = true;
                }
                else if (current != null && line.StartsWith("Folder = ", StringComparison.Ordinal))
                {
                    current.Folder = line.Substring(9).Trim() == "+";
                }
                else if (current != null && line.StartsWith("Size = ", StringComparison.Ordinal))
                {
                    long size;
                    long.TryParse(line.Substring(7).Trim(), out size);
                    current.Size = size;
                }
                else if (current != null && line.StartsWith("Encrypted = ", StringComparison.Ordinal))
                {
                    current.Encrypted = line.Substring(12).Trim() == "+";
                }
                else if (current != null && line.StartsWith("Modified = ", StringComparison.Ordinal))
                {
                    var time = line.Substring(11).Trim();
                    // 7-Zip 26 includes 100ns fractions; keep the legacy second precision contract.
                    var normalized = Regex.Match(time, @"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})(?:\.\d+)?$");
                    current.Time = normalized.Success ? normalized.Groups[1].Value : time;
                }
            }
            if (current != null && current.Path != "" && !current.Anti) data.Entries.Add(current);
            foreach (var entry in data.Entries)
                if (entry.Encrypted) data.Encrypted = true;
        }

        private static DetectEncodingInfo BuildEncodingInfo(DetectListingData listing, string requestedCodePage)
        {
            var info = new DetectEncodingInfo { Checked = true, CodePage = requestedCodePage ?? "" };
            if (listing == null || !listing.Readable)
            {
                info.Locked = listing != null && listing.Locked;
                info.Encrypted = listing != null && listing.Encrypted;
                info.Incomplete = listing != null && listing.Incomplete;
                if (info.Locked)
                    info.Reason = "压缩包已加密，需要密码（可用 --password=... 或密码库）";
                else
                    info.Reason = listing != null && !string.IsNullOrEmpty(listing.Error) ? listing.Error : "无法读取压缩包目录";
                return info;
            }
            info.Locked = listing.Locked;
            info.Encrypted = listing.Encrypted;
            info.Incomplete = listing.Incomplete;
            if (listing.Locked)
            {
                info.Reason = "压缩包已加密，需要密码（可用 --password=... 或密码库）";
                return info;
            }
            info.Readable = true;
            info.Entries = listing.Entries.Count;
            var garbled = false;
            foreach (var entry in listing.Entries)
                if (MojibakeService.IsGarbledName(Path.GetFileName((entry.Path ?? "").Replace('/', '\\'))))
                { garbled = true; break; }
            info.Garbled = garbled;
            if (garbled)
            {
                info.Reason = (requestedCodePage ?? "") == ""
                    ? "检测到疑似 GBK 乱码文件名；未能通过 UTF-8 重试修复，可尝试其它 --code-page"
                    : "列表仍含疑似 GBK 乱码文件名，可尝试其它 --code-page";
            }
            else info.Reason = "未发现疑似乱码文件名";
            return info;
        }

        private static DetectNestedInfo BuildNestedInfo(DetectListingData listing)
        {
            var info = new DetectNestedInfo { Checked = true };
            if (listing == null || !listing.Readable || listing.Locked)
            {
                if (listing != null && listing.Locked)
                    info.Reason = "压缩包已加密，需要密码（可用 --password=... 或密码库）";
                else if (listing != null && !string.IsNullOrEmpty(listing.Error) && !listing.Readable)
                    info.Reason = listing.Error;
                else info.Reason = "无法读取压缩包目录（不是压缩包、格式不支持或文件已损坏）";
                return info;
            }
            info.Readable = true;
            const int limit = 200;
            foreach (var entry in listing.Entries)
            {
                if (entry.Folder) continue;
                var norm = (entry.Path ?? "").Replace('/', '\\');
                var ext = Path.GetExtension(norm).TrimStart('.').ToLowerInvariant();
                if (!ArchiveExtensions.IsArchiveExt(ext)) continue;
                if (info.Entries.Count >= limit) { info.Truncated = true; break; }
                info.Entries.Add(new DetectNestedEntry
                {
                    Path = entry.Path, Name = Path.GetFileName(norm), Extension = ext,
                    Size = entry.Size, Encrypted = entry.Encrypted, FormatHint = ExpectedFormatForExt(ext)
                });
            }
            info.Count = info.Entries.Count;
            info.Reason = info.Count > 0
                ? "发现 " + info.Count + " 个名称像压缩包的嵌套条目（仅按扩展名识别，未解包）"
                : "未发现名称像压缩包的嵌套条目";
            return info;
        }

        private static DetectVerifyInfo BuildVerifyInfo(string path, DetectOptions options, VolumeSet vol)
        {
            var info = new DetectVerifyInfo { Checked = true };
            var passwords = options.Passwords ?? PasswordSession.Create(null, "");
            var service = new ArchiveCheckService(null, passwords, options.SevenZipExe, null);
            var result = service.Check(path, vol);
            info.Ok = result.Ok;
            info.Reason = result.Reason ?? "";
            info.Warning = result.Warning ?? "";
            info.Encrypted = result.Encrypted;
            info.Corrupt = result.Corrupt;
            info.Invalid = result.Invalid;
            info.Incomplete = result.Incomplete;
            info.Missing = new List<string>(result.Missing);
            info.Volumes = result.Volumes;
            info.Size = result.Size;
            info.Code = result.Code;
            return info;
        }

        private static long DetectFreeBytes(string path)
        {
            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(path));
                if (string.IsNullOrEmpty(root)) return 0;
                return new DriveInfo(root).AvailableFreeSpace;
            }
            catch { return 0; }
        }

        private static DetectPrecheckInfo BuildPrecheckInfo(DetectListingData listing, DetectOptions options)
        {
            var info = new DetectPrecheckInfo
            {
                Checked = false, Ok = false, Enough = false, NeedBytes = 0, Conflicts = 0,
                TargetDir = options.PrecheckDir != "" ? options.PrecheckDir : Directory.GetCurrentDirectory(),
                TempDir = Path.GetTempPath().TrimEnd('\\', '/')
            };
            if (listing == null || !listing.Readable || listing.Locked || listing.Incomplete)
            {
                info.Reason = listing != null && listing.Error != "" ? listing.Error : "无法估算解压大小：未能读取完整目录";
                return info;
            }
            if (info.TargetDir.StartsWith("\\\\", StringComparison.Ordinal))
            {
                info.Reason = "UNC 路径无法查询剩余空间";
                return info;
            }
            long size = 0;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in listing.Entries)
            {
                if (entry.Size < 0 || entry.Size > long.MaxValue - size)
                {
                    info.Reason = "无法估算解压大小：条目大小无效";
                    return info;
                }
                size += entry.Size;
                var p = entry.Path.Replace('/', '\\');
                var idx = p.IndexOf('\\');
                var name = idx >= 0 ? p.Substring(0, idx) : p;
                if (name != "" && name != "." && name != ".." && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
                    names.Add(name);
            }
            if (size <= 0)
            {
                info.Reason = "未获取到解压后大小（可能为空包、无法读取或需要密码）";
                return info;
            }
            var targetFree = DetectFreeBytes(info.TargetDir);
            var tempFree = DetectFreeBytes(info.TempDir);
            var conflicts = 0;
            foreach (var name in names)
                if (File.Exists(Path.Combine(info.TargetDir, name)) || Directory.Exists(Path.Combine(info.TargetDir, name)))
                    conflicts++;
            info.Checked = true;
            info.Ok = true;
            info.NeedBytes = size;
            info.Conflicts = conflicts;
            info.TargetFreeBytes = targetFree;
            info.TempFreeBytes = tempFree;
            info.Enough = targetFree >= size * 1.02 && tempFree >= size * 1.02;
            if (!info.Enough)
                info.Reason = "磁盘空间可能不足（目标盘或临时盘剩余空间小于预计解压大小的 1.02 倍）";
            return info;
        }

        public static string ToDetectItemJson(ArchiveDetectItem item)
        {
            var sb = new StringBuilder();
            sb.Append("{\"status\":").Append(JsonString(item.Status))
              .Append(",\"path\":").Append(JsonString(item.Path))
              .Append(",\"name\":").Append(JsonString(item.Name))
              .Append(",\"exists\":").Append(item.Exists ? "true" : "false")
              .Append(",\"isDirectory\":").Append(item.IsDirectory ? "true" : "false")
              .Append(",\"size\":").Append(item.Size)
              .Append(",\"mtime\":").Append(JsonString(item.Mtime))
              .Append(",\"extension\":").Append(JsonString(item.Extension))
              .Append(",\"extensionLooksArchive\":").Append(item.ExtensionLooksArchive ? "true" : "false")
              .Append(",\"extensionMismatch\":").Append(item.ExtensionMismatch ? "true" : "false")
              .Append(",\"renamed\":").Append(item.Renamed ? "true" : "false")
              .Append(",\"fakeExtension\":").Append(item.FakeExtension ? "true" : "false")
              .Append(",\"isArchive\":").Append(item.IsArchive ? "true" : "false")
              .Append(",\"format\":").Append(JsonString(item.Format))
              .Append(",\"sfx\":").Append(item.Sfx ? "true" : "false")
              .Append(",\"sfxStub\":").Append(JsonString(item.SfxStub))
              .Append(",\"split\":{\"isVolume\":").Append(item.Split.IsVolume ? "true" : "false")
              .Append(",\"complete\":").Append(!item.Split.CompleteKnown ? "null" : (item.Split.Complete ? "true" : "false"))
              .Append(",\"kind\":").Append(JsonString(item.Split.Kind))
              .Append(",\"first\":").Append(JsonString(item.Split.First))
              .Append(",\"firstExists\":").Append(item.Split.FirstExists ? "true" : "false")
              .Append(",\"presentVolumes\":").Append(item.Split.PresentVolumes)
              .Append(",\"expectedVolumes\":").Append(!item.Split.ExpectedKnown ? "null" : item.Split.ExpectedVolumes.ToString())
              .Append(",\"missing\":").Append(JsonArray(item.Split.Missing))
              .Append(",\"zero\":").Append(JsonArray(item.Split.Zero))
              .Append(",\"reason\":").Append(JsonString(item.Split.Reason))
              .Append(",\"contentFormat\":").Append(JsonString(item.Split.ContentFormat))
              .Append(",\"headerEncrypted\":").Append(item.Split.HeaderEncrypted ? "true" : "false")
              .Append(",\"needsMoreVolumes\":").Append(item.Split.NeedsMoreVolumes ? "true" : "false")
              .Append("},\"embedded\":{\"found\":").Append(item.Embedded.Found ? "true" : "false")
              .Append(",\"format\":").Append(JsonString(item.Embedded.Format))
              .Append(",\"offset\":").Append(item.Embedded.Offset)
              .Append(",\"end\":").Append(item.Embedded.EndKnown ? item.Embedded.End.ToString() : "null")
              .Append(",\"endKnown\":").Append(item.Embedded.EndKnown ? "true" : "false")
              .Append(",\"encrypted\":").Append(item.Embedded.Encrypted ? "true" : "false")
              .Append(",\"candidates\":").Append(item.Embedded.Candidates)
              .Append(",\"damaged\":").Append(item.Embedded.Damaged)
              .Append(",\"failure\":").Append(JsonString(item.Embedded.Failure))
              .Append(",\"reason\":").Append(JsonString(item.Embedded.Reason))
              .Append("}");
            if (item.Verify != null)
            {
                sb.Append(",\"verify\":{\"checked\":").Append(item.Verify.Checked ? "true" : "false")
                  .Append(",\"ok\":").Append(item.Verify.Ok ? "true" : "false")
                  .Append(",\"reason\":").Append(JsonString(item.Verify.Reason))
                  .Append(",\"warning\":").Append(JsonString(item.Verify.Warning))
                  .Append(",\"encrypted\":").Append(item.Verify.Encrypted ? "true" : "false")
                  .Append(",\"corrupt\":").Append(item.Verify.Corrupt ? "true" : "false")
                  .Append(",\"invalid\":").Append(item.Verify.Invalid ? "true" : "false")
                  .Append(",\"incomplete\":").Append(item.Verify.Incomplete ? "true" : "false")
                  .Append(",\"missing\":").Append(JsonArray(item.Verify.Missing))
                  .Append(",\"volumes\":").Append(item.Verify.Volumes)
                  .Append(",\"size\":").Append(item.Verify.Size)
                  .Append(",\"code\":").Append(item.Verify.Code)
                  .Append("}");
            }
            if (item.Encoding != null)
            {
                sb.Append(",\"encoding\":{\"checked\":").Append(item.Encoding.Checked ? "true" : "false")
                  .Append(",\"readable\":").Append(item.Encoding.Readable ? "true" : "false")
                  .Append(",\"locked\":").Append(item.Encoding.Locked ? "true" : "false")
                  .Append(",\"encrypted\":").Append(item.Encoding.Encrypted ? "true" : "false")
                  .Append(",\"incomplete\":").Append(item.Encoding.Incomplete ? "true" : "false")
                  .Append(",\"garbled\":").Append(item.Encoding.Garbled ? "true" : "false")
                  .Append(",\"codePage\":").Append(JsonString(item.Encoding.CodePage))
                  .Append(",\"detectedCodePage\":").Append(JsonString(item.Encoding.DetectedCodePage))
                  .Append(",\"recommendedCodePage\":").Append(JsonString(item.Encoding.RecommendedCodePage))
                  .Append(",\"entries\":").Append(item.Encoding.Entries)
                  .Append(",\"reason\":").Append(JsonString(item.Encoding.Reason))
                  .Append("}");
            }
            if (item.Precheck != null)
            {
                sb.Append(",\"precheck\":{\"checked\":").Append(item.Precheck.Checked ? "true" : "false")
                  .Append(",\"enough\":").Append(item.Precheck.Enough ? "true" : "false")
                  .Append(",\"needBytes\":").Append(item.Precheck.NeedBytes)
                  .Append(",\"conflicts\":").Append(item.Precheck.Conflicts)
                  .Append(",\"targetDir\":").Append(JsonString(item.Precheck.TargetDir))
                  .Append(",\"targetFreeBytes\":").Append(item.Precheck.TargetFreeBytes)
                  .Append(",\"tempDir\":").Append(JsonString(item.Precheck.TempDir))
                  .Append(",\"tempFreeBytes\":").Append(item.Precheck.TempFreeBytes)
                  .Append(",\"reason\":").Append(JsonString(item.Precheck.Reason))
                  .Append("}");
            }
            if (item.Nested != null)
            {
                sb.Append(",\"nested\":{\"checked\":").Append(item.Nested.Checked ? "true" : "false")
                  .Append(",\"readable\":").Append(item.Nested.Readable ? "true" : "false")
                  .Append(",\"count\":").Append(item.Nested.Count)
                  .Append(",\"truncated\":").Append(item.Nested.Truncated ? "true" : "false")
                  .Append(",\"entries\":[");
                for (var ni = 0; ni < item.Nested.Entries.Count; ni++)
                {
                    if (ni > 0) sb.Append(",");
                    var ne = item.Nested.Entries[ni];
                    sb.Append("{\"path\":").Append(JsonString(ne.Path))
                      .Append(",\"name\":").Append(JsonString(ne.Name))
                      .Append(",\"extension\":").Append(JsonString(ne.Extension))
                      .Append(",\"size\":").Append(ne.Size)
                      .Append(",\"encrypted\":").Append(ne.Encrypted ? "true" : "false")
                      .Append(",\"formatHint\":").Append(JsonString(ne.FormatHint)).Append("}");
                }
                sb.Append("],\"reason\":").Append(JsonString(item.Nested.Reason)).Append("}");
            }
            sb.Append(",\"reason\":").Append(JsonString(item.Reason))
              .Append(",\"errors\":[");
            for (var i = 0; i < item.Errors.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("{\"path\":").Append(JsonString(item.Errors[i].Path))
                  .Append(",\"message\":").Append(JsonString(item.Errors[i].Message)).Append("}");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static string JsonArray(List<string> values)
        {
            var sb = new StringBuilder("[");
            for (var i = 0; i < values.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append(JsonString(values[i]));
            }
            return sb.Append("]").ToString();
        }

        public static string JsonString(string value)
        {
            value = value ?? "";
            var sb = new StringBuilder("\"");
            foreach (var c in value)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append("\"").ToString();
        }
    }
}
