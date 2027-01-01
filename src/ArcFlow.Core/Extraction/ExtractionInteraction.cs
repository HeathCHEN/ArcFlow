using System;

namespace ArcFlow.Core.Extraction
{
    /// <summary>
    /// 交互式解压（右键/命令行默认）与无头/静默模式的纯决策。
    /// 下载监视的 watchSilent 由监视流程单独控制，不参与这里的判断。
    /// </summary>
    public static class ExtractionInteraction
    {
        public const long Megabyte = 1024L * 1024L;

        public static bool IsInteractive(bool userInteractive, string resultPath, string notify)
        {
            if (!userInteractive) return false;
            if (!string.IsNullOrEmpty(resultPath)) return false;
            return !string.Equals(notify ?? "", "off", StringComparison.OrdinalIgnoreCase);
        }

        public static bool ShouldShowProgress(int hideRunSizeMb, long sourceBytes)
        {
            if (hideRunSizeMb <= 0) return true;
            return sourceBytes >= (long)hideRunSizeMb * Megabyte;
        }

        public static bool ShouldShowResultSummary(bool resultNotify, string status)
        {
            if (resultNotify) return true;
            // 关闭结果摘要后仍提示部分成功（含失败任务）、失败、取消和全部跳过，避免无声失败。
            return status == "failed" || status == "partial" || status == "cancelled" || status == "skipped";
        }

        public static bool ShouldOpenFolder(bool openFolderRequested, string status, bool anySuccess)
        {
            if (!openFolderRequested || !anySuccess) return false;
            return status == "ok" || status == "partial";
        }
    }
}
