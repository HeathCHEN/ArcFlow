using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace ArcFlow.Core.Execution
{
    /// <summary>
    /// 链接/硬链接/重解析点守卫。旧版 FallbackEngines 只在解压后用 AHK 属性 L 检查，
    /// 且 WinRAR 分支完全缺失；这里统一为解压前列表检查 + 解压后递归扫描（不跟随链接）。
    /// </summary>
    internal static class ArchiveLinkGuard
    {
        private const uint InvalidFileAttributes = 0xFFFFFFFF;
        private const uint FileAttributeDirectory = 0x10;
        private const uint FileAttributeReparsePoint = 0x400;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFileAttributesW(string path);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(IntPtr handle, out ByHandleFileInformation info);

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandleFileInformation
        {
            public uint FileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        public static bool Contains7zLinks(string listing)
        {
            if (string.IsNullOrEmpty(listing)) return false;
            return Regex.IsMatch(listing, @"(?im)^[ \t]*(?:Symbolic Link|Hard Link|Copy Link)[ \t]*=[ \t]*\S")
                || Regex.IsMatch(listing, @"(?im)^[ \t]*Characteristics[ \t]*=.*\bLink:");
        }

        public static bool ContainsUnrarLinks(string listing)
        {
            if (string.IsNullOrEmpty(listing)) return false;
            // 新 WinRAR 的 UnRAR lt 输出为 Type: Windows symbolic link；旧版为 Symbolic Link / Hard Link。
            return Regex.IsMatch(listing, @"(?im)^[ \t]*Type:[ \t]*.*\b(?:symbolic|hard)[ \t]+link\b");
        }

        public static bool ContainsBsdtarLinks(string listing)
        {
            if (string.IsNullOrEmpty(listing)) return false;
            foreach (var raw in listing.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (raw.Length == 0) continue;
                var mode = raw[0];
                if (mode == 'l' || mode == 'h' || mode == 'L' || mode == 'H') return true;
            }
            return false;
        }

        /// <summary>
        /// 解压后扫描：发现任何重解析点或 NTFS 硬链接（链接数 &gt; 1）即返回路径，不跟随链接。
        /// </summary>
        public static string FindExtractedLink(string root)
        {
            if (string.IsNullOrEmpty(root)) return null;
            try
            {
                var attributes = GetAttributes(root);
                if ((attributes & FileAttributeReparsePoint) != 0) return root;
                if ((attributes & FileAttributeDirectory) == 0) return null;
                var pending = new Stack<string>();
                pending.Push(root);
                while (pending.Count > 0)
                {
                    var dir = pending.Pop();
                    string[] entries;
                    try { entries = Directory.GetFileSystemEntries(dir); }
                    catch { continue; }
                    Array.Sort(entries, StringComparer.OrdinalIgnoreCase);
                    foreach (var entry in entries)
                    {
                        var attr = GetAttributes(entry);
                        if (attr == InvalidFileAttributes) continue;
                        if ((attr & FileAttributeReparsePoint) != 0) return entry;
                        if ((attr & FileAttributeDirectory) != 0)
                        {
                            pending.Push(entry);
                            continue;
                        }
                        if (IsHardLink(entry)) return entry;
                    }
                }
            }
            catch { }
            return null;
        }

        private static uint GetAttributes(string path)
        {
            try
            {
                var value = GetFileAttributesW(path);
                if (value != InvalidFileAttributes) return value;
            }
            catch { }
            try
            {
                var value = (uint)File.GetAttributes(path);
                if ((value & FileAttributeReparsePoint) != 0) return value;
                return value;
            }
            catch { return InvalidFileAttributes; }
        }

        private static bool IsHardLink(string path)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    ByHandleFileInformation info;
                    if (!GetFileInformationByHandle(stream.SafeFileHandle.DangerousGetHandle(), out info)) return false;
                    return info.NumberOfLinks > 1;
                }
            }
            catch { return false; }
        }
    }
}
