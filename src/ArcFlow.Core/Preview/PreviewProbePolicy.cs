using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace ArcFlow.Core.Preview
{
    public sealed class ProbeExtractClassification
    {
        public string Kind = "";
        public string Detail = "";
    }

    public sealed class ProbeSkipDetail
    {
        public string Kind = "";
        public string Name = "候选";
        public long Size;
        public string Detail = "";
    }

    public sealed class ProbeSkipOptions
    {
        public bool Truncated;
        public int MaxCandidates;
        public int FoundPending;
    }

    /// <summary>SmartZip 4.16 modules/PreviewProbePolicy.ahk 的迁移；纯函数/配置数据。</summary>
    public static class PreviewProbePolicy
    {
        private static readonly HashSet<string> Excluded = BuildExcluded();
        private static readonly HashSet<string> TextExts = BuildTextExts();

        private static HashSet<string> BuildExcluded()
        {
            var arr = new[]
            {
                "txt","md","json","xml","html","htm","css","js","ts","cs","ahk","ps1","ini","log","csv","yml","yaml","py",
                "java","c","h","cpp","go","rs","sh","bat","cmd","cfg","config","properties","toml","sql","map",
                "dat","bin","msi","msp","mst","msu","msm","dll","sys","drv","ocx","cpl","mui",
                "img","vhd","vhdx","vmdk","vdi","esd","swm",
                "db","sqlite","sqlite3","db3","mdb","accdb",
                "resource","resources","assets","ress","cache","pdb",
                "pak","pck","bundle","uasset","umap","wad","vpk","bsa","esm","esp",
                "so","dylib","lib","obj","o","a","class","pyc","pyd","dmp",
                "appx","msix","appxbundle","msixbundle",
                "docx","docm","dotx","dotm","xlsx","xlsm","xltx","xltm","pptx","pptm","potx","potm","ppsx","ppsm",
                "odt","ods","odp","ott","ots","otp","epub","xps","oxps",
                "exe","com","scr"
            };
            return new HashSet<string>(arr, StringComparer.OrdinalIgnoreCase);
        }

        private static HashSet<string> BuildTextExts()
        {
            var arr = new[]
            {
                "txt","md","json","xml","html","htm","css","js","ts","cs","ahk","ps1","ini","log","csv",
                "yml","yaml","py","java","c","h","cpp","go","rs","sh","bat","cmd","cfg","config","properties","toml","sql","map"
            };
            return new HashSet<string>(arr, StringComparer.OrdinalIgnoreCase);
        }

        public static bool IsTextExt(string ext)
        {
            ext = (ext ?? "").ToLowerInvariant();
            return ext != "" && TextExts.Contains(ext);
        }

        public static bool IsSfxExt(string ext)
        {
            ext = (ext ?? "").ToLowerInvariant();
            return ext == "exe" || ext == "com" || ext == "scr";
        }

        public static bool CarrierExt(string ext, bool archiveExt = false)
        {
            if (archiveExt) return false;
            ext = (ext ?? "").ToLowerInvariant();
            if (ext == "") return true;
            if (IsTextExt(ext)) return false;
            return !Excluded.Contains(ext);
        }

        public static ProbeExtractClassification ClassifyExtract(int exitCode, string output, bool timedOut = false, bool cancelled = false)
        {
            if (cancelled) return new ProbeExtractClassification { Kind = "cancelled" };
            if (timedOut) return new ProbeExtractClassification { Kind = "timeout" };
            var text = (output ?? "").ToLowerInvariant();
            if (Regex.IsMatch(text, "wrong password|cannot open encrypted archive|can not open encrypted archive|data error in encrypted"))
                return new ProbeExtractClassification { Kind = "auth" };
            if (exitCode == 0 && !Regex.IsMatch(text, "\\berror\\b|unexpected end|missing volume|cannot open"))
                return new ProbeExtractClassification { Kind = "" };
            return new ProbeExtractClassification { Kind = "extract", Detail = exitCode != 0 ? ("7-Zip 退出码 " + exitCode) : "" };
        }

        public static string ReasonCountLabel(string kind, bool english = false)
        {
            var zh = new Dictionary<string, string>
            {
                { "encrypted", "已加密" }, { "size", "超过体积上限" }, { "limit", "超过嵌套上限" },
                { "budget", "受单次检查上限限制" }, { "damaged", "结构损坏" }, { "disk", "临时盘不足" },
                { "timeout", "解出超时" }, { "extract", "无法解出" }, { "auth", "解密失败" }, { "unreadable", "无法读取" }
            };
            var en = new Dictionary<string, string>
            {
                { "encrypted", "Encrypted" }, { "size", "Exceeds size limit" }, { "limit", "Exceeds nesting limit" },
                { "budget", "Per-run check limit reached" }, { "damaged", "Damaged structure" }, { "disk", "Insufficient temp disk space" },
                { "timeout", "Extraction timed out" }, { "extract", "Extraction failed" }, { "auth", "Decryption failed" }, { "unreadable", "Could not read" }
            };
            var map = english ? en : zh;
            string label;
            return map.TryGetValue(kind ?? "", out label) ? label : (english ? "Not checked" : "未检查");
        }

        public static string ReasonBrief(string kind, bool english = false)
        {
            var zh = new Dictionary<string, string>
            {
                { "encrypted", "已加密" }, { "size", "超过体积上限" }, { "limit", "超过嵌套上限" },
                { "budget", "受单次检查上限限制" }, { "damaged", "结构损坏" }, { "disk", "临时盘空间不足" },
                { "timeout", "解出超时" }, { "extract", "无法解出" }, { "auth", "解密失败" },
                { "locked", "需要密码" }, { "unreadable", "无法读取" }
            };
            var en = new Dictionary<string, string>
            {
                { "encrypted", "Encrypted" }, { "size", "Exceeds size limit" }, { "limit", "Exceeds nesting limit" },
                { "budget", "Per-run check limit reached" }, { "damaged", "Damaged structure" }, { "disk", "Insufficient temp disk space" },
                { "timeout", "Extraction timed out" }, { "extract", "Extraction failed" }, { "auth", "Decryption failed" },
                { "locked", "Embedded archive requires a password" }, { "unreadable", "Could not read" }
            };
            var map = english ? en : zh;
            string label;
            return map.TryGetValue(kind ?? "", out label) ? label : (english ? "Not checked" : "未检查");
        }

        public static string ReasonLong(string kind, string detail = "", bool english = false)
        {
            switch (kind ?? "")
            {
                case "size": return english ? "Exceeds size limit" : "超过体积上限";
                case "encrypted": return english ? "Encrypted" : "已加密";
                case "locked": return english ? "Embedded archive requires a password" : "内藏包需要密码";
                case "budget": return english ? "Per-run check limit reached" : "受单次检查上限限制";
                case "limit": return english ? "Exceeds nesting limit" : "超过嵌套上限";
                case "damaged": return english ? "Damaged structure" : "结构损坏";
                case "timeout": return english ? "Extraction timed out" : "解出超时";
                case "extract": return english ? "Extraction failed" : "无法解出";
                case "auth": return english ? "Decryption failed (wrong password or damaged file)" : "解密失败（密码错误或文件损坏）";
                case "unreadable": return english ? "Could not read" : "无法读取";
                case "disk": return detail != "" ? detail : (english ? "Insufficient temp disk space" : "临时盘空间不足");
            }
            if (detail != "") return detail;
            return english ? "Not checked" : "未检查";
        }

        public static string Join(IEnumerable<string> list, string englishSep, string chineseSep, bool english)
        {
            var text = "";
            if (list == null) return "";
            var first = true;
            foreach (var item in list)
            {
                text += (first ? "" : (english ? englishSep : chineseSep)) + item;
                first = false;
            }
            return text;
        }

        public static string SkipDetailBrief(ProbeSkipDetail item, bool english = false)
        {
            if (item == null || item.Kind == "") return english ? "Not checked" : "未检查";
            if (item.Kind == "disk" && !string.IsNullOrEmpty(item.Detail)) return item.Detail;
            return ReasonBrief(item.Kind, english);
        }

        public static string SkipStatusSuffix(List<ProbeSkipDetail> details, Dictionary<string, int> counts,
            ProbeSkipOptions opts, Func<long, string> sizeTextFn = null, bool english = false)
        {
            var order = new[] { "encrypted", "size", "limit", "budget", "damaged", "disk", "timeout", "extract", "auth", "unreadable" };
            var sep = english ? "; " : "；";
            var suffix = "";
            var skipTotal = 0;
            var reasonParts = new List<string>();
            foreach (var kind in order)
            {
                int n = 0;
                if (counts != null) counts.TryGetValue(kind, out n);
                if (n <= 0) continue;
                skipTotal += n;
                reasonParts.Add(ReasonCountLabel(kind, english) + " " + n);
            }
            var truncated = opts != null && opts.Truncated;
            if (skipTotal > 0)
            {
                var template = english ? "{0} candidate(s) not checked: {1}" : "{0} 个候选未检查：{1}";
                suffix += sep + string.Format(template, skipTotal, Join(reasonParts, ", ", "、", english));
            }
            if (truncated)
            {
                var max = opts != null ? opts.MaxCandidates : 0;
                suffix += sep + (english ? "More than " + max + " candidates in total" : "候选总数超过 " + max + " 个");
            }
            var foundPending = opts != null ? opts.FoundPending : 0;
            if (foundPending > 0)
            {
                suffix += sep + (english
                    ? foundPending + " embedded archive(s) found but locked or not expandable"
                    : "已发现 " + foundPending + " 个内藏压缩包待解锁或无法展开");
            }
            if (details != null && details.Count > 0)
            {
                const int maxShow = 3;
                var showCount = Math.Min(details.Count, maxShow);
                var items = new List<string>();
                for (var i = 0; i < showCount; i++)
                {
                    var item = details[i];
                    var size = "";
                    if (item.Size > 0 && sizeTextFn != null)
                        size = " " + sizeTextFn(item.Size);
                    var name = string.IsNullOrEmpty(item.Name) ? (english ? "candidate" : "候选") : item.Name;
                    var brief = SkipDetailBrief(item, english);
                    items.Add(name + size + (english ? " (" + brief + ")" : "（" + brief + "）"));
                }
                var totalShown = Math.Max(skipTotal, details.Count);
                var joined = Join(items, ", ", "、", english);
                if (details.Count > maxShow)
                {
                    suffix += sep + (english
                        ? "Unchecked candidates (examples, " + showCount + " of " + totalShown + "): " + joined
                        : "未检查对象示例（共 " + totalShown + " 个，仅列前 " + showCount + " 个）：" + joined);
                }
                else
                {
                    suffix += sep + (english ? "Unchecked candidates: " + joined : "未检查对象：" + joined);
                }
            }
            return suffix;
        }
    }
}
