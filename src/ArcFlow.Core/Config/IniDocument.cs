using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Config
{
    /// <summary>
    /// SmartZip.ini 的兼容 INI 文本读写。行为对照 SmartZip 4.16 modules/IniStore.ahk 的 IniText。
    /// 状态归本对象所有；不提供静态全局配置字段。
    /// </summary>
    public sealed class IniDocument
    {
        private readonly string path;
        private readonly List<string> lines;

        public string Path { get { return path; } }

        private IniDocument(string path, List<string> lines)
        {
            this.path = path;
            this.lines = lines ?? new List<string>();
        }

        internal void ClearNumberedKeys(string section)
        {
            var active = false;
            for (var i = 0; i < lines.Count; i++)
            {
                string name;
                if (IsSectionLine(lines[i], out name))
                    active = name.Equals(section, StringComparison.OrdinalIgnoreCase);
                else if (active && Regex.IsMatch(lines[i], @"^\s*\d+\s*="))
                    lines.RemoveAt(i--);
            }
        }

        internal void CopySectionsFrom(IniDocument source, params string[] sections)
        {
            var selected = new HashSet<string>(sections, StringComparer.OrdinalIgnoreCase);
            var active = false;
            foreach (var line in source.lines)
            {
                string name;
                if (IsSectionLine(line, out name))
                    active = selected.Contains(name);
                if (active) lines.Add(line);
            }
        }

        public static IniDocument Load(string path)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("path");
            var text = ConfigFileLock.WithLock(path, () => ReadTextLocked(path, true));
            return new IniDocument(path, SplitLines(text));
        }

        public static IniDocument Empty(string path)
        {
            return new IniDocument(path, new List<string>());
        }

        public static IniDocument FromText(string path, string text)
        {
            return new IniDocument(path, SplitLines(text ?? ""));
        }

        private static List<string> SplitLines(string text)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(text)) return result;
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
            // Text ending in \n produces one trailing empty element in AHK StrSplit;
            // preserve it only when there is real trailing content.
            if (result.Count > 0 && result[result.Count - 1].Length == 0 && text.EndsWith("\n", StringComparison.Ordinal))
                result.RemoveAt(result.Count - 1);
            return result;
        }

        internal static string ReadTextLocked(string path, bool allowMissing = false)
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                try { return Decode(File.ReadAllBytes(path)); }
                catch (FileNotFoundException) { if (allowMissing) return ""; throw; }
                catch (DirectoryNotFoundException) { if (allowMissing) return ""; throw; }
                catch (IOException)
                {
                    if (attempt == 19) throw;
                    Thread.Sleep(10);
                }
                catch (UnauthorizedAccessException)
                {
                    if (attempt == 19) throw;
                    Thread.Sleep(10);
                }
            }
            throw new IOException("无法读取配置文件。");
        }

        internal static string Decode(byte[] bytes)
        {
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return new UnicodeEncoding(false, false, true).GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return new UnicodeEncoding(true, false, true).GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return new UTF8Encoding(false, true).GetString(bytes, 3, bytes.Length - 3);
            try
            {
                var strict = new UTF8Encoding(false, true);
                return strict.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                return Encoding.GetEncoding(Encoding.Default.CodePage,
                    EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(bytes);
            }
        }

        private static string EscapeKey(string key)
        {
            var sb = new StringBuilder();
            foreach (var ch in key)
            {
                if ("\\.^$|()[]{}*+?".IndexOf(ch) >= 0) sb.Append('\\');
                sb.Append(ch);
            }
            return sb.ToString();
        }

        private static bool IsSectionLine(string line, out string name)
        {
            var m = Regex.Match(line, "^\\s*\\[(.*?)\\]\\s*$");
            if (!m.Success) { name = ""; return false; }
            name = m.Groups[1].Value.Trim().ToLowerInvariant();
            return true;
        }

        private int Find(string section, string key, bool requireValue = false)
        {
            section = (section ?? "").Trim().ToLowerInvariant();
            var pattern = "^\\s*" + EscapeKey(key ?? "") + "\\s*=(.*)$";
            var rx = new Regex(pattern, RegexOptions.IgnoreCase);
            string current = "";
            for (var i = 0; i < lines.Count; i++)
            {
                string header;
                if (IsSectionLine(lines[i], out header))
                {
                    current = header;
                    continue;
                }
                if (current != section) continue;
                var m = rx.Match(lines[i]);
                if (m.Success) return i;
            }
            return -1;
        }

        public string Get(string section, string key, string defaultValue = "")
        {
            var idx = Find(section, key);
            if (idx < 0) return defaultValue;
            var line = lines[idx];
            var p = line.IndexOf('=');
            if (p < 0) return defaultValue;
            return line.Substring(p + 1).Trim(' ', '\t');
        }

        public bool Has(string section, string key)
        {
            return Find(section, key) >= 0;
        }

        public Dictionary<string, string> AllValues()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string current = "";
            foreach (var line in lines)
            {
                string name;
                if (IsSectionLine(line, out name))
                {
                    current = name;
                    continue;
                }
                var p = line.IndexOf('=');
                if (p <= 0) continue;
                var key = line.Substring(0, p).Trim();
                if (key.Length == 0) continue;
                map[current + "." + key] = line.Substring(p + 1).Trim(' ', '\t');
            }
            return map;
        }

        public void Set(string section, string key, string value)
        {
            SetInternal(section, key, value ?? "", false);
        }

        public void Delete(string section, string key)
        {
            SetInternal(section, key, null, true);
        }

        private void SetInternal(string section, string key, string value, bool remove)
        {
            section = section ?? "";
            key = key ?? "";
            var linesList = lines;
            var sectionLower = section.Trim().ToLowerInvariant();
            var keyRx = new Regex("^\\s*" + EscapeKey(key) + "\\s*=", RegexOptions.IgnoreCase);
            var header = -1;
            var keyIdx = -1;
            string current = "";
            for (var i = 0; i < linesList.Count; i++)
            {
                string name;
                if (IsSectionLine(linesList[i], out name))
                {
                    current = name;
                    if (header < 0 && current == sectionLower) header = i;
                    continue;
                }
                if (header < 0 || current != sectionLower) continue;
                if (keyRx.IsMatch(linesList[i]))
                {
                    keyIdx = i;
                    break;
                }
            }
            if (remove)
            {
                if (keyIdx >= 0) linesList.RemoveAt(keyIdx);
                return;
            }
            var newLine = key + "=" + value;
            if (keyIdx >= 0)
            {
                linesList[keyIdx] = newLine;
                return;
            }
            if (header >= 0)
            {
                var insertAt = header + 1;
                for (var i = header + 1; i < linesList.Count; i++)
                {
                    if (Regex.IsMatch(linesList[i], "^\\s*\\[")) break;
                    if (linesList[i].Trim().Length > 0) insertAt = i + 1;
                }
                if (insertAt >= linesList.Count) linesList.Add(newLine);
                else linesList.Insert(insertAt, newLine);
                return;
            }
            if (linesList.Count > 0 && linesList[linesList.Count - 1].Trim().Length > 0)
                linesList.Add("");
            linesList.Add("[" + section + "]");
            linesList.Add(newLine);
        }

        public string ToText()
        {
            var sb = new StringBuilder();
            foreach (var line in lines) sb.Append(line).Append("\r\n");
            return sb.ToString();
        }

        public void Save()
        {
            if (string.IsNullOrEmpty(path)) throw new InvalidOperationException("path");
            ConfigFileLock.WithLock(path, () => FileIo.WriteTextAtomic(path, ToText()));
        }
    }
}
