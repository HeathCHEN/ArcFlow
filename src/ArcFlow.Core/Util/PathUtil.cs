using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace ArcFlow.Core.Util
{
    /// <summary>SmartZip 4.16 Util.ahk 的路径/引号工具行为等价迁移。</summary>
    public static class PathUtil
    {
        private static readonly char[] PathWhitespaceChars = BuildWhitespaceChars();

        private static char[] BuildWhitespaceChars()
        {
            var list = new List<char> { ' ', '\t', '\r', '\n', '\u0085', '\u00A0', '\u1680' };
            for (var c = 0x2000; c <= 0x200B; c++) list.Add((char)c);
            list.Add('\u2028');
            list.Add('\u2029');
            list.Add('\u202F');
            list.Add('\u205F');
            list.Add('\u3000');
            list.Add('\uFEFF');
            return list.ToArray();
        }

        public static string TrimPathText(string value)
        {
            return value == null ? "" : value.Trim(PathWhitespaceChars);
        }

        public static string ExpandEnvVariables(string value)
        {
            if (string.IsNullOrEmpty(value) || value.IndexOf('%') < 0)
                return value ?? "";
            var sb = new StringBuilder();
            var i = 0;
            var len = value.Length;
            while (i < len)
            {
                if (value[i] != '%')
                {
                    sb.Append(value[i]);
                    i++;
                    continue;
                }
                var end = value.IndexOf('%', i + 1);
                if (end < 0)
                {
                    sb.Append(value.Substring(i));
                    break;
                }
                var name = value.Substring(i + 1, end - i - 1);
                var validName = name.Length > 0 && name.Length <= 64 && name.IndexOf(' ') < 0 && name.IndexOf('\t') < 0;
                var env = validName ? Environment.GetEnvironmentVariable(name) : null;
                if (string.IsNullOrEmpty(env))
                    sb.Append(value.Substring(i, end - i + 1));
                else
                    sb.Append(env);
                i = end + 1;
            }
            return sb.ToString();
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFullPathNameW(string lpFileName, uint nBufferLength, StringBuilder lpBuffer, IntPtr lpFilePart);

        public static string GetFullPathText(string path)
        {
            if (path == null) return "";
            const uint size = 32768;
            var buf = new StringBuilder((int)size);
            var len = GetFullPathNameW(path, size, buf, IntPtr.Zero);
            if (len == 0 || len >= size)
                return path;
            return buf.ToString(0, (int)len);
        }

        public static string RelativePath(string value, string appDir)
        {
            var str = TrimPathText(value);
            if (str.Length == 0) return "";
            appDir = appDir ?? "";
            str = ExpandEnvVariables(str.Replace("%SmartZipDir%", appDir));
            if (str.Length == 0) return "";
            if (str.StartsWith("\\\\", StringComparison.Ordinal) || str.StartsWith("//", StringComparison.Ordinal))
                return str;
            if (!Regex.IsMatch(str, "^[a-zA-Z]:") && !str.StartsWith("\\", StringComparison.Ordinal) && !str.StartsWith("/", StringComparison.Ordinal))
                str = appDir.TrimEnd('\\') + "\\" + str;
            return GetFullPathText(str);
        }

        public static string QuoteArg(string value)
        {
            value = value ?? "";
            value = Regex.Replace(value, "(\\\\*)\"", m =>
            {
                var slashes = m.Groups[1].Value;
                return slashes + slashes + "\\\"";
            });
            value = Regex.Replace(value, "\\\\+$", m => m.Value + m.Value);
            return "\"" + value + "\"";
        }

        public static string ToSmartZipPath(string value, string appDir)
        {
            if (!string.IsNullOrEmpty(value) && appDir != null && value.StartsWith(appDir, StringComparison.Ordinal))
                return "%SmartZipDir%" + value.Substring(appDir.Length);
            return value ?? "";
        }
    }
}
