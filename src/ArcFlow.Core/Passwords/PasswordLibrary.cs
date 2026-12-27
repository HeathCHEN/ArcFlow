using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using ArcFlow.Core.Archives;

namespace ArcFlow.Core.Passwords
{
    public sealed class PasswordLibraryData
    {
        public List<string> Values = new List<string>();
        public List<long> Counts = new List<long>();
        public Dictionary<int, string> Categories = new Dictionary<int, string>();
        public Dictionary<string, int> Memberships = new Dictionary<string, int>();
        public long LastCategoryId;
        public string LastPass = "";
        public bool Changed;
        public int Total;
    }

    /// <summary>
    /// SmartZip 4.16 modules/PasswordLibrary.ahk 的解析/修复/元数据部分迁移。
    /// 密码库状态归 PasswordLibraryData（单次读取/一次操作），不复用静态共享状态。
    /// 加密 [passwordVault] 的 AES-GCM 解锁待 PasswordVault 模块迁移后接入。
    /// </summary>
    public static class PasswordLibrary
    {
        [DllImport("ntdll.dll")]
        private static extern uint RtlComputeCrc32(uint initial, byte[] data, uint length);

        private static readonly string[] MojibakeMarkers = { "锟斤拷", "烫烫烫", "屯屯屯", "ï»¿", "â€" };
        private static readonly string[] SuspiciousMarkers = { "Ã", "Â", "æ", "ç", "è", "é", "å", "ä", "ã" };

        public static bool IsLikelyMojibake(string s)
        {
            s = s ?? "";
            foreach (var m in MojibakeMarkers)
                if (s.IndexOf(m, StringComparison.Ordinal) >= 0) return true;
            var n = 0;
            foreach (var m in SuspiciousMarkers)
                if (s.IndexOf(m, StringComparison.Ordinal) >= 0) n++;
            return n >= 2;
        }

        public static string RepairMojibakeText(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length > 256 || !Regex.IsMatch(s, "[^\\x00-\\x7F]")) return s;
            if (!IsLikelyMojibake(s)) return s;
            var cur = s;
            for (var pass = 0; pass < 2; pass++)
            {
                var fixedText = "";
                try
                {
                    var bytes = Encoding.GetEncoding(936).GetBytes(cur);
                    var cand = Encoding.UTF8.GetString(bytes);
                    if (!string.IsNullOrEmpty(cand) && cand != cur && cand.IndexOf('\uFFFD') < 0
                        && !Regex.IsMatch(cand, "[\\x00-\\x08\\x0B\\x0C\\x0E-\\x1F]"))
                        fixedText = cand;
                }
                catch { }
                if (fixedText == "") break;
                cur = fixedText;
            }
            return cur;
        }

        public static bool PasswordIsSane(string p)
        {
            if (string.IsNullOrEmpty(p) || p.Trim(' ', '\t').Length == 0) return false;
            if (p.Length > 256) return false;
            if (p.IndexOf('\uFFFD') >= 0) return false;
            if (Regex.IsMatch(p, "[\\x00-\\x08\\x0A-\\x1F]")) return false;
            foreach (var marker in new[] { "锟斤拷", "烫烫烫", "屯屯屯", "ï»¿", "â€", "Ã¤", "Ã©" })
                if (p.IndexOf(marker, StringComparison.Ordinal) >= 0) return false;
            if (Regex.IsMatch(p, "^\\?+$")) return false;
            return true;
        }

        private static List<string> SplitLines(string text)
        {
            var result = new List<string>();
            text = text ?? "";
            var start = 0;
            for (var i = 0; i <= text.Length; i++)
            {
                if (i == text.Length || text[i] == '\n')
                {
                    var len = i - start;
                    if (len > 0 && text[start + len - 1] == '\r') len--;
                    result.Add(text.Substring(start, len));
                    start = i + 1;
                }
            }
            return result;
        }

        public static PasswordLibraryData ParsePasswordLines(string text)
        {
            const int maxPasswords = 2000;
            var res = new PasswordLibraryData();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var lines = SplitLines(text);
            for (var idx = 0; idx < lines.Count; idx++)
            {
                var line = lines[idx];
                res.Total++;
                if (idx == 0 && line.StartsWith("\uFEFF", StringComparison.Ordinal))
                    line = line.Substring(1);
                if (line.Trim(' ', '\t').Length == 0)
                {
                    res.Changed = true;
                    continue;
                }
                var p = RepairMojibakeText(line);
                if (p != line) res.Changed = true;
                if (!PasswordIsSane(p) || seen.Contains(p) || res.Values.Count >= maxPasswords)
                {
                    res.Changed = true;
                    continue;
                }
                seen.Add(p);
                res.Values.Add(p);
            }
            if (res.Values.Count != res.Total) res.Changed = true;
            return res;
        }

        public static bool HasVaultSection(string text)
        {
            return Regex.IsMatch(text ?? "", "(?im)^[ \\t]*\\[passwordVault\\][ \\t]*\\r?$");
        }

        public static bool PasswordLibraryLooksLikeIni(string text)
        {
            if (HasVaultSection(text)) return true;
            if (!Regex.IsMatch(text ?? "", "(?im)^[ \\t]*\\[password\\][ \\t]*\\r?$")) return false;
            return Regex.IsMatch(text ?? "", "(?im)^[ \\t]*\\d+[ \\t]*=");
        }

        public static string PasswordIniSection(string text, string name)
        {
            var m = Regex.Match(text ?? "", "(?ims)^[ \\t]*\\[" + Regex.Escape(name) + "\\][ \\t]*\\r?$(.*?)(?=^[ \\t]*\\[|\\z)");
            return m.Success ? m.Groups[1].Value : "";
        }

        public static List<string> ParseIniPasswordValues(string text)
        {
            var arr = new List<string>();
            var section = "";
            foreach (var line in SplitLines(text))
            {
                var hm = Regex.Match(line, "^\\s*\\[(.*?)\\]\\s*$");
                if (hm.Success)
                {
                    section = hm.Groups[1].Value.Trim(' ', '\t');
                    continue;
                }
                if (section == "password")
                {
                    var m = Regex.Match(line, "^\\s*\\d+\\s*=(.*)$");
                    if (m.Success) arr.Add(m.Groups[1].Value);
                }
            }
            return arr;
        }

        public static string PasswordMetaKey(string password)
        {
            var bytes = Encoding.UTF8.GetBytes(password ?? "");
            if (bytes.Length == 0) return "0000000000000000";
            var a = RtlComputeCrc32(0, bytes, (uint)bytes.Length);
            var b = RtlComputeCrc32(0xFFFFFFFF, bytes, (uint)bytes.Length);
            return a.ToString("X8") + b.ToString("X8");
        }

        public static PasswordLibraryData ParsePasswordLibrary(string text, VaultCredential credential = null)
        {
            const int maxPasswords = 2000;
            var res = new PasswordLibraryData();
            text = text ?? "";
            if (HasVaultSection(text))
            {
                var vault = PasswordVault.Parse(text);
                if (vault != null)
                    text = PasswordVault.Open(vault, credential);
            }
            var section = "";
            var kept = new List<KeyValuePair<int, string>>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var oldCounts = new Dictionary<int, long>();
            var oldMemberships = new Dictionary<int, int>();
            foreach (var line in SplitLines(text))
            {
                var hm = Regex.Match(line, "^\\s*\\[(.*?)\\]\\s*$");
                if (hm.Success)
                {
                    section = hm.Groups[1].Value.Trim(' ', '\t');
                    continue;
                }
                if (section == "temp")
                {
                    var lm = Regex.Match(line, "(?i)^\\s*lastPass\\s*=(.*)$");
                    if (lm.Success) res.LastPass = lm.Groups[1].Value;
                }
                if (section != "password" && section != "passwordSort" && section != "passwordCategories" && section != "passwordCategory")
                    continue;
                if (section == "passwordCategories")
                {
                    var lm = Regex.Match(line, "(?i)^\\s*lastId\\s*=\\s*(\\d+)\\s*$");
                    if (lm.Success)
                    {
                        long id;
                        long.TryParse(lm.Groups[1].Value, out id);
                        if (id > res.LastCategoryId) res.LastCategoryId = id;
                        continue;
                    }
                }
                var m = Regex.Match(line, "^\\s*(\\d+)\\s*=(.*)$");
                if (!m.Success) continue;
                int index;
                int.TryParse(m.Groups[1].Value, out index);
                if (section == "passwordSort")
                {
                    double num;
                    oldCounts[index] = double.TryParse(m.Groups[2].Value, out num) ? (long)num : 0;
                    continue;
                }
                if (section == "passwordCategories")
                {
                    if (index > 0 && m.Groups[2].Value.Trim(' ', '\t') != "")
                    {
                        res.Categories[index] = m.Groups[2].Value;
                        if (index > res.LastCategoryId) res.LastCategoryId = index;
                    }
                    continue;
                }
                if (section == "passwordCategory")
                {
                    int cat;
                    if (int.TryParse(m.Groups[2].Value.Trim(), out cat)) oldMemberships[index] = cat;
                    continue;
                }
                res.Total++;
                var raw = m.Groups[2].Value;
                var p = RepairMojibakeText(raw);
                if (p != raw) res.Changed = true;
                if (!PasswordIsSane(p) || seen.Contains(p) || kept.Count >= maxPasswords)
                {
                    res.Changed = true;
                    continue;
                }
                seen.Add(p);
                kept.Add(new KeyValuePair<int, string>(index, p));
            }
            for (var i = 0; i < kept.Count; i++)
            {
                var item = kept[i];
                if (item.Key != i + 1) res.Changed = true;
                res.Values.Add(item.Value);
                long count;
                oldCounts.TryGetValue(item.Key, out count);
                res.Counts.Add(count);
                int category;
                oldMemberships.TryGetValue(item.Key, out category);
                if (res.Categories.ContainsKey(category))
                    res.Memberships[item.Value] = category;
            }
            if (res.Values.Count != res.Total) res.Changed = true;
            return res;
        }
    }
}
