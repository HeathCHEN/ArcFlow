using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using ArcFlow.Core.Config;
using ArcFlow.Core.Watch;
using System.Text;
using System.Threading;

namespace ArcFlow.Settings
{
    internal sealed class WatchLogEntry
    {
        internal string Time = "";
        internal string Path = "";
        internal string Name = "";
        internal string SourceDir = "";
        internal string Result = "";
        internal string Reason = "";
        internal string Output = "";
        internal string Mode = "";
        internal string Chain = "";

        internal string Key
        {
            get { return Time + "\t" + Path + "\t" + Result + "\t" + Reason; }
        }
    }

    internal static class WatchLogStore
    {
        /// <summary>与监视器一致的数据目录：优先 ArcFlow，存在旧版 SmartZip 数据目录时沿用旧目录。</summary>
        internal static string ResolveDataDir(string baseDir = null)
        {
            var dir = baseDir;
            if (string.IsNullOrEmpty(dir)) dir = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrEmpty(dir)) dir = Environment.GetEnvironmentVariable("APPDATA");
            if (string.IsNullOrEmpty(dir)) dir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(dir)) dir = Path.GetTempPath();
            return ArcFlow.Core.Util.PathUtil.DataDir(dir);
        }

        internal static string RecordsPath(string dataDir)
        {
            return new WatchStateStore(dataDir).RecordsPath;
        }

        internal static string LogPath(string dataDir)
        {
            return new WatchStateStore(dataDir).LogPath;
        }

        internal static string Stamp(string dataDir)
        {
            return FileStamp(RecordsPath(dataDir)) + "|" + FileStamp(LogPath(dataDir));
        }

        private static string FileStamp(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return "-";
                var info = new FileInfo(path);
                return info.Length.ToString(CultureInfo.InvariantCulture) + ":" +
                    info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            }
            catch
            {
                return "-";
            }
        }

        internal static List<WatchLogEntry> Load(string dataDir)
        {
            var entries = new List<WatchLogEntry>();
            var store = new WatchStateStore(dataDir);
            if (File.Exists(store.RecordsPath))
            {
                foreach (var line in ReadTextWithRetry(store.RecordsPath).TrimStart('\uFEFF').Split('\n'))
                    Add(entries, WatchStateStore.ParseRecordLine(line.TrimEnd('\r')));
            }
            else
                foreach (var record in store.ParseLegacyLog()) Add(entries, record);
            return entries;
        }

        private static void Add(List<WatchLogEntry> entries, WatchRecord record)
        {
            if (record == null || string.IsNullOrEmpty(record.Path)) return;
            entries.Add(new WatchLogEntry {
                Time = record.Time, Path = record.Path, Name = record.Name, SourceDir = record.SourceDir,
                Result = record.Result, Reason = record.Reason, Output = record.Output,
                Mode = record.Mode, Chain = record.Chain
            });
        }

        private static string ReadTextWithRetry(string path)
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(stream, new UTF8Encoding(false), true))
                        return reader.ReadToEnd();
                }
                catch (IOException)
                {
                    Thread.Sleep(20);
                }
                catch (UnauthorizedAccessException)
                {
                    Thread.Sleep(20);
                }
            }
            return "";
        }

        internal static void Clear(string dataDir)
        {
            Directory.CreateDirectory(dataDir);
            var store = new WatchStateStore(dataDir);
            ConfigFileLock.WithLock(store.RecordsPath, () =>
            {
                // Delete legacy data first so a failure cannot mask it with an empty record file.
                File.Delete(store.LogPath);
                WatchStateStore.WatchWriteTextAtomic(store.RecordsPath, "version\t1\r\n");
            });
        }
    }
}
