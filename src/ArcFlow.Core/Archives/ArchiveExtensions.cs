using System;
using System.Collections.Generic;

namespace ArcFlow.Core.Archives
{
    /// <summary>SmartZip 4.16 ArchiveSupport.ahk BuiltinArchiveExtensions 与 IsArchiveExt 规则。</summary>
    public static class ArchiveExtensions
    {
        private static readonly string[] Builtin = {
            "001", "7z", "apk", "br", "brotli", "bz2", "bzip2", "cab", "ear",
            "gz", "gzip", "iso", "jar", "liz", "lz4", "lz5", "lzma", "rar", "tar",
            "tb2", "tbz", "tbz2", "tgz", "tliz", "tlz4", "tlz5", "txz", "tz2",
            "tzst", "tzstd", "war", "wim", "xz", "zip", "zst", "zstd"
        };

        public static IList<string> BuiltinArchiveExtensions()
        {
            return Array.AsReadOnly(Builtin);
        }

        public static bool IsBuiltinArchiveExtension(string ext)
        {
            ext = (ext ?? "").ToLowerInvariant();
            for (var i = 0; i < Builtin.Length; i++)
                if (Builtin[i] == ext) return true;
            return false;
        }

        public static bool IsArchiveExt(string ext, IEnumerable<string> configuredExts = null)
        {
            ext = (ext ?? "").ToLowerInvariant();
            if (configuredExts != null)
            {
                foreach (var e in configuredExts)
                    if (string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return IsBuiltinArchiveExtension(ext);
        }
    }
}
