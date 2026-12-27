using System;
using System.IO;
using System.Text;

namespace ArcFlow.Core.Util
{
    /// <summary>SmartZip 4.16 Util.ahk ReadTextFileAuto 的迁移。</summary>
    public static class TextFile
    {
        public static string ReadAuto(string path)
        {
            Encoding encoding;
            return ReadAuto(path, out encoding);
        }

        public static string ReadAuto(string path, out Encoding encoding)
        {
            encoding = Encoding.Default;
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || Directory.Exists(path)) return "";
            try
            {
                var bytes = File.ReadAllBytes(path);
                if (bytes.Length == 0) return "";
                if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                {
                    encoding = new UTF8Encoding(false);
                    return encoding.GetString(bytes, 3, bytes.Length - 3);
                }
                if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
                {
                    encoding = Encoding.Unicode;
                    var bigEndian = bytes[0] == 0xFE;
                    if (bigEndian) encoding = Encoding.BigEndianUnicode;
                    return encoding.GetString(bytes, 2, bytes.Length - 2);
                }
                try
                {
                    var strict = new UTF8Encoding(false, true);
                    var u = strict.GetString(bytes);
                    if (u.Length > 0 && HasNonAscii(u))
                    {
                        encoding = new UTF8Encoding(false);
                        return u;
                    }
                }
                catch (DecoderFallbackException) { }
                encoding = Encoding.Default;
                return Encoding.Default.GetString(bytes);
            }
            catch { return ""; }
        }

        private static bool HasNonAscii(string s)
        {
            foreach (var c in s)
                if (c > 0x7F) return true;
            return false;
        }
    }
}
