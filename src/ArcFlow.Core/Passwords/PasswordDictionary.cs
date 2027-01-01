using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Passwords
{
    /// <summary>
    /// 旧版 FallbackEngines.ahk DictionaryEncoding/CountDictLines 的迁移：
    /// 密码/字典文件编码优先 BOM，其次按样本严格 UTF-8，最后回退系统 ANSI；
    /// 读取按文件顺序最多取指定行数（默认 200 万行，空行跳过但计数）。
    /// </summary>
    public static class PasswordDictionary
    {
        public const int DefaultMaxLines = 2000000;
        private const int SampleBytes = 4096;

        public static bool IsIniFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                var info = new FileInfo(path);
                if (info.Length > 1024 * 1024) return false;
                return PasswordLibrary.PasswordLibraryLooksLikeIni(TextFile.ReadAuto(path));
            }
            catch { return false; }
        }

        public static Encoding DetectEncoding(string path)
        {
            var bomLength = 0;
            return DetectEncoding(path, out bomLength);
        }

        public static Encoding DetectEncoding(string path, out int bomLength)
        {
            bomLength = 0;
            byte[] head;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var buffer = new byte[SampleBytes];
                    var count = stream.Read(buffer, 0, buffer.Length);
                    head = new byte[count];
                    Array.Copy(buffer, head, count);
                }
            }
            catch { return Encoding.Default; }
            if (head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF)
            {
                bomLength = 3;
                return new UTF8Encoding(false);
            }
            if (head.Length >= 2 && head[0] == 0xFF && head[1] == 0xFE)
            {
                bomLength = 2;
                return Encoding.Unicode;
            }
            if (head.Length >= 2 && head[0] == 0xFE && head[1] == 0xFF)
            {
                bomLength = 2;
                return Encoding.BigEndianUnicode;
            }
            if (head.Length >= 4 && head[1] == 0 && head[3] == 0 && head[0] != 0)
                return Encoding.Unicode;
            if (head.Length > 3)
            {
                try
                {
                    var strict = new UTF8Encoding(false, true);
                    var text = strict.GetString(head, 0, head.Length - 3);
                    if (text.IndexOf('\uFFFD') < 0) return new UTF8Encoding(false);
                }
                catch { }
            }
            return Encoding.Default;
        }

        public static List<string> ReadCandidates(string path, int remainingRawLines, out int rawLinesUsed)
        {
            rawLinesUsed = 0;
            var result = new List<string>();
            if (remainingRawLines <= 0 || string.IsNullOrEmpty(path) || !File.Exists(path)) return result;
            int bomLength;
            var encoding = DetectEncoding(path, out bomLength);
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (bomLength > 0) stream.Seek(bomLength, SeekOrigin.Begin);
                    using (var reader = new StreamReader(stream, encoding, false, 4096))
                    {
                        while (rawLinesUsed < remainingRawLines)
                        {
                            var line = reader.ReadLine();
                            if (line == null) break;
                            rawLinesUsed++;
                            if (rawLinesUsed == 1 && line.Length > 0 && line[0] == '\uFEFF')
                                line = line.Substring(1);
                            if (line.Length == 0) continue;
                            result.Add(line);
                        }
                    }
                }
            }
            catch { }
            return result;
        }
    }
}
