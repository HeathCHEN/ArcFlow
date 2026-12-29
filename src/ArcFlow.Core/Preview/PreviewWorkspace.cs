using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ArcFlow.Core.Extraction;

namespace ArcFlow.Core.Preview
{
    public sealed class PreviewWorkspace : IDisposable
    {
        private readonly string parent;
        private readonly HashSet<string> owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private const string OpenPrefix = "ArcFlow-open-";
        private const string Lease = ".arcflow-open";

        public PreviewWorkspace(string directory)
        {
            parent = Path.GetFullPath(directory);
        }

        public string Create()
        {
            var path = OutputCommit.Temporary(parent);
            owned.Add(path);
            return path;
        }

        public void Release(string path)
        {
            if (path == null || !owned.Contains(path)) return;
            try
            {
                OutputCommit.CheckPath(path);
                OutputCommit.Clean(path);
                owned.Remove(path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // Keep only the handed-off file. A later preview may remove that exact,
        // unchanged file after a grace period. Never sweep other session trees.
        public string HandOff(string source, Action<string> open)
        {
            if (!owned.Any(p => OutputCommit.Within(source, p))) throw new InvalidOperationException();
            OutputCommit.CheckPath(source);
            var name = Path.GetFileName(source);
            if (!PreviewTree.SafeEntry(name) || String.Equals(name, Lease, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException();
            var dir = OutputCommit.Reserve(Path.Combine(parent, OpenPrefix + Guid.NewGuid().ToString("N")), false);
            var path = Path.Combine(dir, name);
            try
            {
                File.Move(source, path);
                var file = new FileInfo(path);
                using (var stream = new FileStream(Path.Combine(dir, Lease), FileMode.CreateNew, FileAccess.Write))
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write(Path.GetFileName(dir));
                    writer.Write(name);
                    writer.Write(file.Length);
                    writer.Write(file.LastWriteTimeUtc.Ticks);
                }
                open(path);
                return path;
            }
            catch
            {
                owned.Add(dir);
                Release(dir);
                throw;
            }
        }

        public void Reap(DateTime utcNow)
        {
            try
            {
                OutputCommit.CheckPath(parent);
                foreach (var dir in Directory.EnumerateDirectories(parent, OpenPrefix + "*"))
                {
                    try
                    {
                        Guid id;
                        var key = Path.GetFileName(dir);
                        if (!Guid.TryParseExact(key.Substring(OpenPrefix.Length), "N", out id)) continue;
                        var marker = Path.Combine(dir, Lease);
                        OutputCommit.CheckPath(marker);
                        var lease = new FileInfo(marker);
                        if (!lease.Exists || lease.Length > 2048 || (utcNow - lease.LastWriteTimeUtc).TotalDays < 1) continue;
                        using (var reader = new BinaryReader(File.OpenRead(marker)))
                        {
                            if (reader.ReadString() != key) continue;
                            var name = reader.ReadString();
                            if (!PreviewTree.SafeEntry(name) || name != Path.GetFileName(name)) continue;
                            var file = new FileInfo(Path.Combine(dir, name));
                            OutputCommit.CheckPath(file.FullName);
                            if (file.Exists)
                            {
                                if (file.Length != reader.ReadInt64() || file.LastWriteTimeUtc.Ticks != reader.ReadInt64()) continue;
                                using (File.Open(file.FullName, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                                file.Delete();
                            }
                        }
                        lease.Delete();
                        Directory.Delete(dir, false);
                    }
                    catch (Exception) { } // in use, changed or not our lease
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            foreach (var path in owned.ToArray()) Release(path);
        }
    }
}
