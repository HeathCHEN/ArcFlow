using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Util;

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
        public string Status = "ok";
        public int Attempts;
        // Compare only the sections owned by the library, never unrelated settings.
        internal string SourceRevision;
        internal string ExternalPath;
        internal string ExternalRevision;
    }

    public sealed class ExternalPasswordMetadata
    {
        public Dictionary<string, long> Counts = new Dictionary<string, long>();
        public Dictionary<string, int> CategoryIds = new Dictionary<string, int>();
        public Dictionary<int, string> Categories = new Dictionary<int, string>();
        public long LastCategoryId;
        public string LastPass = "";
    }

    public sealed class PasswordSourceInfo
    {
        public string Primary = "";
        public List<string> Files = new List<string>();
        public List<string> Extras = new List<string>();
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

        public static List<string> PassFileList(IniDocument ini)
        {
            var files = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 1; ; i++)
            {
                var value = PathUtil.TrimPathText(ini.Get("passFiles", i.ToString(), ""));
                if (value == "") break;
                var key = value.ToLowerInvariant();
                if (!seen.Add(key)) continue;
                files.Add(value);
            }
            if (!ini.Has("passFiles", "1"))
            {
                foreach (var keyName in new[] { "vaultPath", "passDictFile" })
                {
                    var value = PathUtil.TrimPathText(ini.Get("set", keyName, ""));
                    if (value == "") continue;
                    var dedupe = value.ToLowerInvariant();
                    if (!seen.Add(dedupe)) continue;
                    files.Add(value);
                }
            }
            return files;
        }

        /// <summary>
        /// 密码源合并规则（对齐旧版并修复 item 524）：
        /// - 显式清空的 [passFiles] 1=（列表存在但为空）视为不使用任何密码文件，避免回退到旧键；
        /// - [set] vaultPath 与 [passFiles] 彼此独立并入：主文件优先 vaultPath，其次 passFiles[1]；
        /// - 其余 passFiles 条目与旧 passDictFile 作为额外文件按顺序去重追加；
        /// - 没有 [passFiles] 节时沿用旧版 vaultPath + passDictFile 顺序。
        /// </summary>
        public static PasswordSourceInfo GetPasswordSources(IniDocument ini, string appDir)
        {
            var info = new PasswordSourceInfo();
            if (ini == null) return info;
            var hasPassFiles = ini.Has("passFiles", "1");
            var passFirst = hasPassFiles ? PathUtil.TrimPathText(ini.Get("passFiles", "1")) : "";
            if (hasPassFiles && passFirst == "") return info;
            var vaultRaw = PathUtil.TrimPathText(ini.Get("set", "vaultPath"));
            var dictRaw = PathUtil.TrimPathText(ini.Get("set", "passDictFile"));
            var passRaw = new List<string>();
            if (hasPassFiles)
            {
                for (var i = 1; ; i++)
                {
                    var value = PathUtil.TrimPathText(ini.Get("passFiles", i.ToString()));
                    if (value == "") break;
                    passRaw.Add(value);
                }
            }
            string primaryRaw = "";
            if (hasPassFiles)
            {
                var vaultResolved = vaultRaw != "" ? PathUtil.RelativePath(vaultRaw, appDir) : "";
                if (vaultResolved != "" && File.Exists(vaultResolved)) primaryRaw = vaultRaw;
                else if (passRaw.Count > 0) primaryRaw = passRaw[0];
                else if (vaultRaw != "") primaryRaw = vaultRaw;
            }
            else if (vaultRaw != "")
                primaryRaw = vaultRaw;
            if (primaryRaw != "")
            {
                var resolved = PathUtil.RelativePath(primaryRaw, appDir);
                if (resolved != "")
                {
                    info.Primary = resolved;
                    info.Files.Add(resolved);
                }
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (info.Primary != "") seen.Add(info.Primary.ToLowerInvariant());
            Action<string> add = raw =>
            {
                var resolved = PathUtil.RelativePath(raw, appDir);
                if (resolved == "") return;
                var key = resolved.ToLowerInvariant();
                if (!seen.Add(key)) return;
                info.Files.Add(resolved);
                info.Extras.Add(resolved);
            };
            if (hasPassFiles)
            {
                foreach (var raw in passRaw) add(raw);
            }
            else
            {
                if (vaultRaw != "" && primaryRaw != vaultRaw) add(vaultRaw);
                if (dictRaw != "" && primaryRaw != dictRaw) add(dictRaw);
            }
            return info;
        }

        public static List<string> PassExtraFiles(IniDocument ini, string appDir)
        {
            return new List<string>(GetPasswordSources(ini, appDir).Extras);
        }

        public static PasswordLibraryData ReadPasswordFile(string path, VaultCredential credential = null)
        {
            return ConfigFileLock.WithLock(path, () =>
            {
                var text = IniDocument.ReadTextLocked(path);
                var info = PasswordLibraryLooksLikeIni(text)
                    ? ParsePasswordLibrary(text, credential) : ParsePasswordLines(text);
                info.ExternalPath = Path.GetFullPath(path);
                info.ExternalRevision = Revision(text);
                return info;
            });
        }

        public static ExternalPasswordMetadata ReadExternalPasswordMetadata(string iniText)
        {
            var res = new ExternalPasswordMetadata();
            var section = PasswordIniSection(iniText, "passwordCategories");
            foreach (var line in SplitLines(section))
            {
                var lm = Regex.Match(line, "(?i)^\\s*lastId\\s*=\\s*(\\d+)\\s*$");
                if (lm.Success)
                {
                    long id;
                    long.TryParse(lm.Groups[1].Value, out id);
                    if (id > res.LastCategoryId) res.LastCategoryId = id;
                    continue;
                }
                var m = Regex.Match(line, "^\\s*(\\d+)\\s*=(.*)$");
                if (!m.Success) continue;
                int catId;
                int.TryParse(m.Groups[1].Value, out catId);
                if (catId > 0 && m.Groups[2].Value.Trim(' ', '\t') != "")
                {
                    res.Categories[catId] = m.Groups[2].Value;
                    if (catId > res.LastCategoryId) res.LastCategoryId = catId;
                }
            }
            section = PasswordIniSection(iniText, "passwordMeta");
            foreach (var line in SplitLines(section))
            {
                var m = Regex.Match(line, "^\\s*([0-9A-Fa-f]{8,32})\\s*=\\s*(-?\\d+)\\s*\\|\\s*(\\d+)\\s*$");
                if (!m.Success) continue;
                long count;
                long.TryParse(m.Groups[2].Value, out count);
                res.Counts[m.Groups[1].Value] = Math.Max(0, count);
                int categoryId;
                if (int.TryParse(m.Groups[3].Value, out categoryId) && categoryId > 0)
                    res.CategoryIds[m.Groups[1].Value] = categoryId;
            }
            section = PasswordIniSection(iniText, "temp");
            foreach (var line in SplitLines(section))
            {
                var m = Regex.Match(line, "(?i)^\\s*lastPass\\s*=(.*)$");
                if (m.Success) { res.LastPass = m.Groups[1].Value; break; }
            }
            return res;
        }

        public static string ExternalVaultPath(IniDocument ini, string appDir)
        {
            return GetPasswordSources(ini, appDir).Primary;
        }

        public static PasswordLibraryData ReadExternalPasswordLibrary(IniDocument ini, string appDir, VaultCredential credential = null, string probeStatus = null, string text = null, int attempts = 0)
        {
            var path = ExternalVaultPath(ini, appDir);
            if (path == "")
            {
                var none = ParsePasswordLines("");
                none.Status = "not-configured";
                none.Attempts = 0;
                return none;
            }
            string status;
            var probeText = "";
            var probeAttempts = 0;
            if (probeStatus != null)
            {
                status = probeStatus;
                probeText = text ?? "";
                probeAttempts = attempts;
            }
            else if (text != null)
            {
                status = "ok";
                probeText = text;
                probeAttempts = 0;
            }
            else
            {
                var probe = PasswordExternalProbe.Probe(path, appDir);
                status = probe.Status;
                probeText = probe.Text;
                probeAttempts = probe.Attempts;
            }
            PasswordLibraryData info;
            if (status == "ok")
            {
                if (PasswordLibraryLooksLikeIni(probeText))
                    info = ParsePasswordLibrary(probeText, credential);
                else info = ParsePasswordLines(probeText);
            }
            else info = ParsePasswordLines("");

            var meta = ReadExternalPasswordMetadata(ini.ToText());
            info.Categories = meta.Categories;
            info.LastCategoryId = meta.LastCategoryId;
            info.LastPass = meta.LastPass;
            info.Counts.Clear();
            for (var i = 0; i < info.Values.Count; i++)
            {
                var value = info.Values[i];
                var key = PasswordMetaKey(value);
                long count;
                meta.Counts.TryGetValue(key, out count);
                info.Counts.Add(count);
                int categoryId;
                if (meta.CategoryIds.TryGetValue(key, out categoryId) && categoryId != 0 && info.Categories.ContainsKey(categoryId))
                    info.Memberships[value] = categoryId;
            }
            info.Status = status;
            info.Attempts = probeAttempts;
            if (status == "ok" || status == "empty")
            {
                try
                {
                    info.ExternalPath = Path.GetFullPath(path);
                    info.ExternalRevision = Revision(probeText);
                }
                catch { }
            }
            return info;
        }

        public static void WriteExternalPasswordMetadata(string iniPath, PasswordLibraryData info)
        {
            if (info == null) throw new ArgumentNullException("info");
            ConfigFileLock.WithLock(iniPath, () =>
            {
                var original = IniDocument.ReadTextLocked(iniPath, true);
                if (original == "" && File.Exists(iniPath) && new FileInfo(iniPath).Length > 3)
                    throw new InvalidOperationException("无法读取配置文件，请稍后重试。");
                var text = StripPasswordSections(original, info.LastPass ?? "", true);
                var categories = new StringBuilder("[passwordCategories]\r\nlastId=" + info.LastCategoryId + "\r\n");
                foreach (var kv in info.Categories)
                    categories.Append(kv.Key).Append('=').Append(kv.Value).Append("\r\n");
                var meta = new StringBuilder("[passwordMeta]\r\n");
                var limit = Math.Min(info.Values.Count, 2000);
                for (var i = 0; i < limit; i++)
                {
                    var value = info.Values[i];
                    int categoryId;
                    info.Memberships.TryGetValue(value, out categoryId);
                    var count = i < info.Counts.Count ? info.Counts[i] : 0;
                    if (count == 0 && categoryId == 0) continue;
                    meta.Append(PasswordMetaKey(value)).Append('=').Append(count).Append('|').Append(categoryId).Append("\r\n");
                }
                var updated = text.TrimEnd('\r', '\n') + "\r\n\r\n" + categories + "\r\n" + meta;
                FileIo.WriteTextAtomic(iniPath, updated);
            });
        }

        public static void WriteExternalPasswordLibrary(string iniPath, IniDocument ini, string appDir, PasswordLibraryData info)
        {
            var path = ExternalVaultPath(ini, appDir);
            if (path == "")
                throw new InvalidOperationException("请先设置密码库文件位置。");
            WriteExternalPasswordFile(path, info);
            WriteExternalPasswordMetadata(iniPath, info);
            PasswordExternalProbe.ClearCache();
        }

        public static string StripPasswordSections(string original, string lastPass, bool writeLastPass = true)
        {
            var text = "";
            var keep = true;
            var section = "";
            var hasTemp = false;
            foreach (var line in SplitLines(original))
            {
                var hm = Regex.Match(line, "^\\s*\\[(.*?)\\]\\s*$");
                if (hm.Success)
                {
                    section = hm.Groups[1].Value.Trim(' ', '\t');
                    keep = !Regex.IsMatch(section, "(?i)^password(?:Sort|Category|Categories|Vault|Meta)?$");
                    if (section == "temp" && !hasTemp)
                    {
                        hasTemp = true;
                        text += line + "\r\n";
                        if (writeLastPass && lastPass != "")
                            text += "lastPass=" + lastPass + "\r\n";
                        continue;
                    }
                }
                if (keep && !(section == "temp" && Regex.IsMatch(line, "(?i)^\\s*lastPass\\s*=")))
                    text += line + "\r\n";
            }
            if (writeLastPass && !hasTemp && lastPass != "")
                text += "[temp]\r\nlastPass=" + lastPass + "\r\n";
            return text;
        }

        public static void WriteExternalPasswordFile(string path, PasswordLibraryData info)
        {
            if (info == null) throw new ArgumentNullException("info");
            if (info.Values.Count > 2000) throw new InvalidOperationException("密码库条目超过上限，未保存。");
            var text = new StringBuilder();
            foreach (var value in info.Values) text.Append(value).Append("\r\n");
            ConfigFileLock.WithLock(path, () =>
            {
                var target = Path.GetFullPath(path);
                var editing = string.Equals(target, info.ExternalPath, StringComparison.OrdinalIgnoreCase);
                var original = IniDocument.ReadTextLocked(target, !editing);
                if (editing && info.ExternalRevision != Revision(original))
                    throw new InvalidOperationException("外部密码库已更改，请刷新后重试。");
                if (PasswordLibraryLooksLikeIni(original))
                    throw new InvalidOperationException("不能用纯文本覆盖 INI 密码库。");
                var updated = text.ToString();
                var revision = Revision(updated);
                FileIo.WriteTextAtomic(target, updated);
                info.ExternalPath = target;
                info.ExternalRevision = revision;
            });
        }

        internal static string LibraryRevision(string original)
        {
            var snapshot = new StringBuilder();
            var section = "";
            foreach (var line in SplitLines(original))
            {
                var header = Regex.Match(line, @"^\s*\[(.*?)\]\s*$");
                if (header.Success) section = header.Groups[1].Value.Trim().ToLowerInvariant();
                if (line.Length == 0) continue;
                if (Regex.IsMatch(section, @"^password(?:sort|category|categories|vault|meta)?$")
                    || (section == "temp" && Regex.IsMatch(line, @"(?i)^\s*lastPass\s*=")))
                    snapshot.Append(line).Append('\n');
            }
            return Revision(snapshot.ToString());
        }

        private static string Revision(string text)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(text)));
        }

        public static PasswordLibraryData ParsePasswordLibrary(string text, VaultCredential credential = null)
        {
            const int maxPasswords = 2000;
            var res = new PasswordLibraryData();
            text = text ?? "";
            res.SourceRevision = LibraryRevision(text);
            if (HasVaultSection(text))
            {
                var vault = PasswordVault.Parse(text);
                if (vault == null) throw new InvalidOperationException("密码库保护格式无法读取。");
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
