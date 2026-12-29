using System;
using System.IO;
using System.Text;

namespace ArcFlow.Core.Util
{
    /// <summary>SmartZip 4.16 FileIo.ahk 的原子写入辅助。</summary>
    public static class FileIo
    {
        public static void WriteTextAtomic(string path, string text, Encoding encoding = null)
        {
            Commit(path, text ?? "", encoding ?? new UTF8Encoding(false, true), false);
        }

        // Same-directory rename for new files. Never emulate replacement by deleting
        // the destination. Only remove staging files created by this invocation.
        private static void Commit(string path, string text, Encoding encoding, bool createOnly)
        {
            var target = Path.GetFullPath(path);
            var temp = target + ".tmp." + Guid.NewGuid().ToString("N");
            var ownsTemp = false;
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownsTemp = true;
                    using (var writer = new StreamWriter(stream, encoding, 4096, true))
                        writer.Write(text);
                    stream.Flush(true);
                }
                if (createOnly || !File.Exists(target))
                    File.Move(temp, target);
                else
                {
                    // Windows can leave the old file at the backup path on a partial
                    // ReplaceFile failure. Never discard that copy on an exception.
                    var recovery = temp + ".bak";
                    try { File.Replace(temp, target, recovery); }
                    catch (IOException)
                    {
                        // ERROR_UNABLE_TO_MOVE_REPLACEMENT_2 may already have moved
                        // the destination. A no-overwrite move cannot erase a newer file.
                        if (!File.Exists(target) && File.Exists(recovery))
                            File.Move(recovery, target);
                        throw;
                    }
                    Cleanup(recovery);
                }
                ownsTemp = false;
            }
            finally
            {
                if (ownsTemp) Cleanup(temp);
            }
        }

        private static void Cleanup(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public static int WriteResultFileAtomic(string path, string text, string errorLabel = "结果文件")
        {
            try
            {
                Commit(path, (text ?? "") + "\n", new UTF8Encoding(false), true);
                return 0;
            }
            catch (Exception ex)
            {
                try
                {
                    var writer = Console.OpenStandardError();
                    var bytes = new UTF8Encoding(false).GetBytes("ArcFlow: 无法写入" + errorLabel + "：" + ex.Message + "\n");
                    writer.Write(bytes, 0, bytes.Length);
                    writer.Flush();
                }
                catch { }
                return 3;
            }
        }
    }
}
