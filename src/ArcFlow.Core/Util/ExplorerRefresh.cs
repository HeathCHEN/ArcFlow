using System;
using System.IO;
using ArcFlow.Core.Watch;

namespace ArcFlow.Core.Util
{
    /// <summary>
    /// 旧版 Copy.RefreshExplorer 与 WatchState.ShellNotify* 的统一封装。
    /// 只对真实存在且相关的目标目录/文件路径发 SHChangeNotify，不刷新无关目录。
    /// </summary>
    public static class ExplorerRefresh
    {
        public const int EventRenameItem = 0x00000001;
        public const int EventCreate = 0x00000002;
        public const int EventDelete = 0x00000004;
        public const int EventMkDir = 0x00000008;
        public const int EventRenameFolder = 0x00010000;
        public const int EventUpdateDir = 0x00001000;

        public static string NormalizeDirectory(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return "";
            dir = Path.GetFullPath(dir);
            if (dir.Length > 3 && dir.EndsWith("\\", StringComparison.Ordinal)) dir = dir.TrimEnd('\\');
            return dir;
        }

        public static void RefreshDirectory(string dir, Action<int, string, string> notify = null)
        {
            if (string.IsNullOrEmpty(dir)) return;
            string target;
            try
            {
                target = NormalizeDirectory(dir);
                if (!Directory.Exists(target))
                {
                    var parent = Path.GetDirectoryName(target);
                    if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return;
                    target = parent;
                }
            }
            catch { return; }
            if (!Directory.Exists(target)) return;
            Send(notify, EventUpdateDir, target, null);
            try
            {
                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                    Send(notify, EventUpdateDir, NormalizeDirectory(parent), null);
            }
            catch { }
        }

        public static void NotifyCreated(string path, Action<int, string, string> notify = null)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                if (Directory.Exists(path)) Send(notify, EventMkDir, path, null);
                else if (File.Exists(path)) Send(notify, EventCreate, path, null);
                else return;
                UpdateParentOnly(Path.GetDirectoryName(Path.GetFullPath(path)) ?? "", notify);
            }
            catch { }
        }

        public static void NotifyRenamed(string oldPath, string newPath, Action<int, string, string> notify = null)
        {
            if (string.IsNullOrEmpty(oldPath) || string.IsNullOrEmpty(newPath)
                || string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                var folder = Directory.Exists(newPath) || Directory.Exists(oldPath);
                Send(notify, folder ? EventRenameFolder : EventRenameItem, oldPath, newPath);
                UpdateParentOnly(Path.GetDirectoryName(Path.GetFullPath(newPath)) ?? "", notify);
            }
            catch { }
        }

        public static void NotifyDeleted(string path, Action<int, string, string> notify = null)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                Send(notify, EventDelete, path, null);
                UpdateParentOnly(Path.GetDirectoryName(Path.GetFullPath(path)) ?? "", notify);
            }
            catch { }
        }

        private static void UpdateParentOnly(string dir, Action<int, string, string> notify)
        {
            if (string.IsNullOrEmpty(dir)) return;
            string target;
            try { target = NormalizeDirectory(dir); } catch { return; }
            if (Directory.Exists(target)) Send(notify, EventUpdateDir, target, null);
        }

        private static void Send(Action<int, string, string> notify, int eventId, string item1, string item2)
        {
            if (string.IsNullOrEmpty(item1)) return;
            try
            {
                if (notify != null) notify(eventId, item1, item2 ?? "");
                else WatchStateStore.ShellNotifyChange(eventId, item1, item2);
            }
            catch { }
        }
    }
}
