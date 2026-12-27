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
            var temp = path + ".tmp." + System.Diagnostics.Process.GetCurrentProcess().Id;
            try
            {
                File.WriteAllText(temp, text ?? "", encoding ?? new UTF8Encoding(false));
                if (File.Exists(path)) File.Delete(path);
                File.Move(temp, path);
            }
            catch
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }

        public static int WriteResultFileAtomic(string path, string text, string errorLabel = "结果文件")
        {
            var temp = path + ".tmp." + System.Diagnostics.Process.GetCurrentProcess().Id;
            try
            {
                File.WriteAllText(temp, (text ?? "") + "\n", new UTF8Encoding(false));
                if (File.Exists(path)) throw new IOException("文件已存在");
                File.Move(temp, path);
                return 0;
            }
            catch (Exception ex)
            {
                try
                {
                    var writer = Console.OpenStandardError();
                    var bytes = new UTF8Encoding(false).GetBytes("SmartZip: 无法写入" + errorLabel + "：" + ex.Message + "\n");
                    writer.Write(bytes, 0, bytes.Length);
                    writer.Flush();
                }
                catch { }
                return 3;
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }
    }
}
