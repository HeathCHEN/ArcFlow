using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using ArcFlow.Core.Tasks;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Shell
{
    /// <summary>Only replay complete, structured records. Never recover a password from history.</summary>
    public static class ShellTaskRetry
    {
        private static readonly Dictionary<string, string[]> Allowed = new Dictionary<string, string[]> {
            { "x", ("nested folder notify open-folder mojibake source copy-source fallback rules layout folder-name "
                + "output copy-to code-page as-ext rename-ext exclude-ext exclude-name parallel precheck").Split(' ') },
            { "a", "format level output name volume solid method threads delete-source encrypt-header exclude-ext exclude-name notify".Split(' ') },
            { "copy", new[] { "to", "notify" } },
            { "t", new[] { "notify", "code-page" } },
            { "o", new[] { "notify", "open-folder" } }
        };

        public static string Arguments(TaskLogEntry entry)
        {
            string[] keys;
            if (entry == null || !TaskLog.CanRetryTask(entry) || string.IsNullOrEmpty(entry.Id)
                || string.IsNullOrEmpty(entry.Action) || !Allowed.TryGetValue(entry.Action, out keys)) return null;
            if ((entry.Action == "a" || entry.Action == "o") && (entry.PasswordUsed || !string.IsNullOrEmpty(entry.Password)
                || entry.Passwords.Count != 0)) return null;
            var args = new List<string> { entry.Action };
            var destination = false;
            var codePage = false;
            foreach (var option in entry.Options)
            {
                var match = Regex.Match(option ?? "", "\\A--([a-z-]+)=([^\"\\x00-\\x1F]+)\\z");
                var key = match.Groups[1].Value;
                if (!match.Success || !keys.Contains(key)) return null;
                if (key == "to") destination = true;
                if (key == "code-page") codePage = true;
                args.Add(PathUtil.QuoteArg(option));
            }
            if (entry.Action == "copy" && !destination) return null;
            if (entry.Action == "x" && !codePage && !string.IsNullOrEmpty(entry.CodePage))
            {
                if (!Regex.IsMatch(entry.CodePage, @"\A[0-9]+\z")) return null;
                args.Add(PathUtil.QuoteArg("--code-page=" + entry.CodePage));
            }
            args.Add("--");
            foreach (var path in entry.Sources)
            {
                if (!TaskLog.IsTaskPath(path) || path.Any(char.IsControl)) return null;
                args.Add(PathUtil.QuoteArg(path));
            }
            return string.Join(" ", args);
        }
    }
}
