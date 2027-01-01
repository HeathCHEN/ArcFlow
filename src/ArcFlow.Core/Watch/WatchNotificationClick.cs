using System;
using System.IO;

namespace ArcFlow.Core.Watch
{
    public sealed class WatchClickPlan
    {
        public string Action = "task-list";
        public string Folder = "";
        public string SelectFile = "";
        public bool OpensLocation { get { return Action == "location"; } }
    }

    /// <summary>下载监视通知点击动作的纯决策：完成/复制成功且产物存在时定位产物，否则打开任务列表。</summary>
    public static class WatchNotificationClick
    {
        public static WatchClickPlan Resolve(WatchNotification notice)
        {
            return notice == null ? new WatchClickPlan()
                : Resolve(notice.Kind, notice.Success, notice.OutputPath);
        }

        public static WatchClickPlan Resolve(string kind, bool success, string outputPath)
        {
            return Resolve(kind, success, outputPath, Directory.Exists, File.Exists);
        }

        public static WatchClickPlan Resolve(string kind, bool success, string outputPath,
            Func<string, bool> directoryExists, Func<string, bool> fileExists)
        {
            var plan = new WatchClickPlan();
            if (!success || string.IsNullOrWhiteSpace(outputPath)) return plan;
            if (kind != "done" && kind != "copy") return plan;
            var path = outputPath.Trim();
            if (directoryExists != null && directoryExists(path))
            {
                plan.Action = "location";
                plan.Folder = path;
                return plan;
            }
            if (fileExists != null && fileExists(path))
            {
                var folder = Path.GetDirectoryName(path) ?? "";
                if (folder == "") return plan;
                plan.Action = "location";
                plan.Folder = folder;
                plan.SelectFile = path;
                return plan;
            }
            return plan;
        }
    }

    /// <summary>仅记录实际弹出的托盘通知；连续通知时点击跟随最近一次实际弹出的通知。</summary>
    public sealed class WatchBalloonClickState
    {
        private WatchNotification current;
        public WatchNotification Current { get { return current; } }
        public void OnShown(WatchNotification notice) { current = notice; }
        public WatchClickPlan ResolveClick() { return WatchNotificationClick.Resolve(current); }
    }
}
