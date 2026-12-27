using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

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
            var splitReject = SplitPartRejectInfo(path);
            if (splitRaw.IsVolume && splitRaw.Complete && splitReject != null && native == null
                && !string.IsNullOrEmpty(splitRaw.First) && string.Equals(path, splitRaw.First, StringComparison.OrdinalIgnoreCase))
            {
                splitRaw.Complete = false;
                splitRaw.Reason = splitReject.Reason;
            }
            var vol = splitRaw.Vol;
            var isVol = splitRaw.IsVolume;
            var expectedVolumes = -1;
            if (isVol)
            {
                if (splitRaw.Missing.Count > 0 && !HasName(splitRaw.Missing, "其余分卷"))
                    expectedVolumes = vol.Volumes.Count + splitRaw.Missing.Count;
                else if (splitRaw.Complete)
                    expectedVolumes = vol.Volumes.Count;
            }
            var content = splitRaw.Content;
            item.Split = new DetectSplitInfo
            {
                IsVolume = isVol, Complete = splitRaw.Complete, CompleteKnown = isVol,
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

            item.Status = status;
            item.Reason = reason;
            return item;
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
              .Append("},\"reason\":").Append(JsonString(item.Reason))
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
