using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;

namespace ArcFlow.Core.Extraction
{
    internal sealed class OutputRenameRule
    {
        public string Key = "";
        public string Value = "";
    }

    // Shared SmartZip 4.16 output-rule helpers used by both the extractor and the
    // preview projector so preview naming/layout cannot drift from real extraction.
    internal static class OutputRules
    {
        public static string ArchiveOutputFolderName(string archivePath, string layout, string customName = "")
        {
            var archiveName = Path.GetFileName(archivePath ?? "");
            if (!string.IsNullOrEmpty(customName)) return customName;
            if (layout == "archive-file-name") return archiveName;
            var name = Regex.Replace(archiveName,
                "(?i)\\.(?:tar\\.(?:gz|bz2|xz|zst|lzma)|(?:zip|7z|rar)\\.\\d+|part\\d+\\.rar|[^.]+)$", "")
                .TrimEnd(' ', '.');
            return name != "" ? name : archiveName;
        }

        public static bool ValidOutputName(string name)
        {
            return !Regex.IsMatch(name ?? "",
                "(?i)[<>:\"/\\\\|?*]|[ .]$|^(?:con|prn|aux|nul|conin\\$|conout\\$|com[0-9¹²³]|lpt[0-9¹²³])\\s*(?:\\.|$)");
        }

        public static string PathDupl(string path, bool isDirectory, Func<string, bool> exists = null, int limit = 1000)
        {
            if (exists == null) exists = OutputCommit.Exists;
            if (!exists(path)) return path;
            var dir = Path.GetDirectoryName(path) ?? "";
            var ext = Path.GetExtension(path);
            var nameNoExt = Path.GetFileNameWithoutExtension(path);
            // A folder name containing a dot is still a whole folder name (old " D:\1.2" case).
            if (isDirectory && !string.IsNullOrEmpty(ext))
            {
                nameNoExt = Path.GetFileName(path);
                ext = "";
            }
            else if (isDirectory || string.IsNullOrEmpty(ext))
                ext = "";
            for (var i = 1; i <= limit; i++)
            {
                var candidate = Path.Combine(dir, nameNoExt + "_" + i.ToString(CultureInfo.InvariantCulture) + ext);
                if (!exists(candidate)) return candidate;
            }
            throw new IOException("同名目标过多，已达到 " + limit + " 次上限：" + path);
        }

        public static List<OutputRenameRule> ParseRenameRules(ConfigSnapshot config, string section, bool rulesOn,
            IDictionary<string, string> overrides = null)
        {
            var list = new List<OutputRenameRule>();
            if (rulesOn && config != null)
            {
                foreach (var item in config.GetList(section))
                {
                    var key = Regex.Replace(item, "<--->.*", "");
                    var value = Regex.Replace(item, ".+<--->", "");
                    if (key == "") continue;
                    AddOrUpdate(list, key, value, false);
                }
            }
            if (section == "renameExt" && overrides != null)
            {
                foreach (var kv in overrides)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    AddOrUpdate(list, kv.Key.ToLowerInvariant(), (kv.Value ?? "").ToLowerInvariant(), true);
                }
            }
            return list;
        }

        private static void AddOrUpdate(List<OutputRenameRule> list, string key, string value, bool ignoreCase)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var same = ignoreCase
                    ? string.Equals(list[i].Key, key, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(list[i].Key, key, StringComparison.Ordinal);
                if (!same) continue;
                list[i].Value = value;
                return;
            }
            list.Add(new OutputRenameRule { Key = key, Value = value });
        }

        public static List<string> ParseDeleteExp(ConfigSnapshot config, bool rulesOn)
        {
            var list = new List<string>();
            if (!rulesOn || config == null) return list;
            foreach (var item in config.GetList("deleteExp"))
                if (!string.IsNullOrEmpty(item)) list.Add(item);
            return list;
        }

        public static List<Regex> ParseDeleteRegexes(ConfigSnapshot config, bool rulesOn)
        {
            var result = new List<Regex>();
            foreach (var pattern in ParseDeleteExp(config, rulesOn))
                result.Add(new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(1)));
            return result;
        }

        public static List<Regex> ParseExcludePatterns(ConfigSnapshot config, bool rulesOn, IEnumerable<string> extras = null)
        {
            var result = new List<Regex>();
            foreach (var pattern in ParseExcludeWildcards(config, rulesOn, extras))
            {
                result.Add(new Regex("^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)));
            }
            return result;
        }

        public static List<string> ParseExcludeWildcards(ConfigSnapshot config, bool rulesOn, IEnumerable<string> extras = null)
        {
            var patterns = new List<string>();
            if (rulesOn && config != null)
            {
                foreach (var ext in config.GetList("excludeExt"))
                {
                    var value = (ext ?? "").Trim().TrimStart('.');
                    if (value.Length > 0) patterns.Add("*." + value);
                }
                foreach (var name in config.GetList("excludeName"))
                    if (!string.IsNullOrEmpty(name)) patterns.Add("*" + name + "*");
            }
            if (extras != null)
            {
                foreach (var option in extras)
                {
                    if (string.IsNullOrEmpty(option)) continue;
                    var prefix = option.StartsWith("-xr!", StringComparison.OrdinalIgnoreCase) ? 4 :
                        option.StartsWith("-x!", StringComparison.OrdinalIgnoreCase) ? 3 : 0;
                    if (prefix == 0 || option.Length == prefix) throw new ArgumentException("不支持的排除规则：" + option);
                    var value = option.Substring(prefix);
                    if (value.IndexOfAny(new[] { '\\', '/', ':', '\0', '\r', '\n', '"' }) >= 0)
                        throw new ArgumentException("无效的排除规则：" + value);
                    patterns.Add(value);
                }
            }
            foreach (var pattern in patterns)
                if (pattern.IndexOfAny(new[] { '\\', '/', ':', '\0', '\r', '\n', '"' }) >= 0)
                    throw new ArgumentException("无效的排除规则：" + pattern);
            return patterns;
        }

        public static List<string> ArchiveExtList(ConfigSnapshot config)
        {
            return config == null ? new List<string>() : config.GetList("ext");
        }

        public static string RenameOutputName(string name, bool isDir, Func<bool> isArchive,
            IList<OutputRenameRule> renameExt, IList<OutputRenameRule> renameName, IList<OutputRenameRule> renameExp,
            IList<string> archiveExts, Action onConditional = null)
        {
            if (!isDir && renameExt != null && renameExt.Count > 0)
            {
                OutputRenameRule best = null;
                var bestLength = 0;
                foreach (var rule in renameExt)
                {
                    if (string.IsNullOrEmpty(rule.Key)) continue;
                    var suffix = "." + rule.Key;
                    if (suffix.Length <= bestLength) continue;
                    if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
                    best = rule;
                    bestLength = suffix.Length;
                }
                if (best != null)
                {
                    var target = best.Value ?? "";
                    if (ArchiveExtensions.IsArchiveExt(target, archiveExts))
                    {
                        var realArchive = isArchive != null && isArchive();
                        if (!realArchive)
                        {
                            if (onConditional != null) onConditional();
                            return RenameText(name, renameName, renameExp);
                        }
                    }
                    name = name.Substring(0, name.Length - bestLength) + "." + target;
                }
            }
            return RenameText(name, renameName, renameExp);
        }

        private static string RenameText(string name, IList<OutputRenameRule> renameName, IList<OutputRenameRule> renameExp)
        {
            if (renameName != null)
            {
                foreach (var rule in renameName)
                {
                    if (string.IsNullOrEmpty(rule.Key)) continue;
                    if (name.IndexOf(rule.Key, StringComparison.Ordinal) >= 0)
                        name = name.Replace(rule.Key, rule.Value ?? "");
                }
            }
            if (renameExp != null)
            {
                foreach (var rule in renameExp)
                {
                    if (string.IsNullOrEmpty(rule.Key)) continue;
                    name = Regex.Replace(name, rule.Key, rule.Value ?? "", RegexOptions.None, TimeSpan.FromSeconds(1));
                }
            }
            return name;
        }
    }
}
