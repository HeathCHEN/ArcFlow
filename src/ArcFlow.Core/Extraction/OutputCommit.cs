using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Extraction
{
    // One lock for manual, preview and watcher commits, independent of Watch ownership.
    internal sealed class ExtractionLock : IDisposable
    {
        private readonly Mutex mutex;
        private bool held;

        internal ExtractionLock(string name)
        {
            mutex = new Mutex(false, name);
        }

        internal bool Enter(bool nonBlocking, Func<bool> cancel)
        {
            do
            {
                if (cancel != null && cancel()) throw new OperationCanceledException();
                try { held = mutex.WaitOne(nonBlocking ? 0 : 100); }
                catch (AbandonedMutexException) { held = true; }
            } while (!held && !nonBlocking);
            return held;
        }

        public void Dispose()
        {
            if (held) mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    internal enum MoveKind { Moved, SamePath, CopiedSourceRetained, Failed }

    internal sealed class PublishedCopyException : IOException
    {
        internal readonly string Published;
        internal PublishedCopyException(string path, Exception error)
            : base("副本已提交，暂存区清理失败：" + path + " / " + error.Message, error)
        {
            Published = path;
        }
    }

    internal sealed class MoveOutcome
    {
        internal readonly MoveKind Kind;
        internal readonly string Source;
        internal readonly string Destination;
        internal readonly string Reason;
        internal MoveOutcome(MoveKind kind, string source, string destination, string reason)
        {
            Kind = kind;
            Source = source;
            Destination = destination;
            Reason = reason;
        }
    }

    internal static class OutputCommit
    {
        internal const int Limit = 1000;
        internal const string TemporaryNamePrefix = "ArcFlow-";
        internal const int TemporaryNameHexLength = 16;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern bool CreateDirectoryW(string path, IntPtr security);

        internal static bool Exists(string path)
        {
            var io = PathUtil.IoPath(path);
            return File.Exists(io) || Directory.Exists(io);
        }

        internal static bool Same(string a, string b)
        {
            return String.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }

        internal static bool Within(string path, string root)
        {
            return (Path.GetFullPath(path).TrimEnd('\\') + "\\").StartsWith(
                Path.GetFullPath(root).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        internal static void Check(Func<bool> cancel)
        {
            if (cancel != null && cancel()) throw new OperationCanceledException();
        }

        internal static void CheckPath(string path)
        {
            for (var p = Path.GetFullPath(path); !String.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
            {
                if (Exists(p) && (File.GetAttributes(PathUtil.IoPath(p)) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("不支持重解析点：" + p);
            }
        }

        internal static void CheckTree(string path, Func<bool> cancel)
        {
            Check(cancel);
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("不支持重解析点：" + path);
            if ((attributes & FileAttributes.Directory) != 0)
                foreach (var item in Directory.GetFileSystemEntries(path)) CheckTree(item, cancel);
        }

        internal static string Name(string path, bool directory, int index)
        {
            if (index == 0) return path;
            var extension = directory ? "" : Path.GetExtension(path);
            return path.Substring(0, path.Length - extension.Length) + "_" + index + extension;
        }

        internal static IOException Exhausted(string path)
        {
            return new IOException("同名目标过多，已达到 " + Limit + " 次上限：" + path);
        }

        internal static string Reserve(string path, bool number)
        {
            return Reserve(path, number, target => CreateDirectoryW(PathUtil.IoPath(target), IntPtr.Zero) ? 0 : Marshal.GetLastWin32Error());
        }

        internal static string Reserve(string path, bool number, Func<string, int> create)
        {
            path = Path.GetFullPath(path);
            CheckPath(Path.GetDirectoryName(path));
            for (var i = 0; i < Limit; i++)
            {
                var target = Name(path, true, i);
                var error = create(target);
                if (error == 0) return target;
                if (number && (error == 80 || error == 183)) continue;
                throw new IOException("创建目录失败：" + target + " / " + new Win32Exception(error).Message);
            }
            throw Exhausted(path);
        }

        internal static string Temporary(string parent)
        {
            return Reserve(Path.Combine(parent, TemporaryNamePrefix + Guid.NewGuid().ToString("N").Substring(0, TemporaryNameHexLength)), false);
        }

        internal static bool IsTemporaryName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (name.Length != TemporaryNamePrefix.Length + TemporaryNameHexLength) return false;
            if (!name.StartsWith(TemporaryNamePrefix, StringComparison.OrdinalIgnoreCase)) return false;
            for (var i = TemporaryNamePrefix.Length; i < name.Length; i++)
            {
                var c = name[i];
                if ((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')) continue;
                return false;
            }
            return true;
        }

        internal static bool IsTemporaryPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string full;
            try { full = Path.GetFullPath(path); }
            catch { full = path; }
            var root = "";
            try { root = Path.GetPathRoot(full) ?? ""; } catch { }
            var rest = full.Length > root.Length ? full.Substring(root.Length) : full;
            foreach (var segment in rest.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
                if (IsTemporaryName(segment)) return true;
            return false;
        }

        // Only the caller that successfully reserved a private staging directory may clean it.
        internal static void Clean(string staging)
        {
            if (String.IsNullOrEmpty(staging) || !Exists(staging)) return;
            DeleteTreeSafe(staging);
        }

        // 删除自己管辖的暂存树时绝不跟随重解析点：链接本身直接删除，避免清理阶段被指向外部目录。
        private static void DeleteTreeSafe(string path)
        {
            path = PathUtil.IoPath(path);
            var attributes = File.GetAttributes(path);
            var directory = (attributes & FileAttributes.Directory) != 0;
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                if ((attributes & FileAttributes.ReadOnly) != 0)
                    try { File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly); } catch { }
                if (directory) Directory.Delete(path, false);
                else File.Delete(path);
                return;
            }
            if (directory)
            {
                if ((attributes & FileAttributes.ReadOnly) != 0)
                    try { File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly); } catch { }
                foreach (var item in Directory.GetFileSystemEntries(path)) DeleteTreeSafe(item);
                Directory.Delete(path, false);
                return;
            }
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            File.Delete(path);
        }

        internal static MoveOutcome Move(string source, string destination, Func<bool> cancel, Action<string, int> written = null)
        {
            try
            {
                Check(cancel);
                if (Same(source, destination)) return new MoveOutcome(MoveKind.SamePath, source, destination, "");
                var directory = Directory.Exists(PathUtil.IoPath(source));
                CheckPath(source);
                CheckPath(Path.GetDirectoryName(destination));
                if (directory && Within(destination, source)) throw new IOException("目标位于源目录内");
                if (!String.Equals(Path.GetPathRoot(Path.GetFullPath(source)), Path.GetPathRoot(Path.GetFullPath(destination)), StringComparison.OrdinalIgnoreCase))
                {
                    // Cross-volume moves are staged at the destination. Never recursively
                    // remove the source here: its owner disposes of its own staging area.
                    var published = Copy(source, destination, cancel, null, written);
                    return new MoveOutcome(MoveKind.CopiedSourceRetained, source, published, "跨卷复制，源由暂存区所有者清理");
                }
                for (var i = 0; i < Limit; i++)
                {
                    Check(cancel);
                    var target = Name(destination, directory, i);
                    if (Exists(target)) continue;
                    try
                    {
                        if (directory) Directory.Move(PathUtil.IoPath(source), PathUtil.IoPath(target));
                        else File.Move(PathUtil.IoPath(source), PathUtil.IoPath(target));
                        return new MoveOutcome(MoveKind.Moved, source, target, "");
                    }
                    catch (UnauthorizedAccessException)
                    {
                        if (!Exists(target)) throw;
                    }
                    catch (IOException ex)
                    {
                        var code = ex.HResult & 0xffff;
                        if (code != 80 && code != 183 && !(code == 5 && Exists(target))) throw;
                    }
                }
                throw Exhausted(destination);
            }
            catch (OperationCanceledException) { throw; }
            catch (PublishedCopyException) { throw; }
            catch (Exception ex) { return new MoveOutcome(MoveKind.Failed, source, destination, ex.Message); }
        }

        internal static string Copy(string source, string destination, Func<bool> cancel, Predicate<string> omit, Action<string, int> written = null)
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(destination));
            CheckPath(source);
            CheckPath(parent);
            if (Directory.Exists(PathUtil.IoPath(source)) && Within(parent, source)) throw new IOException("复制目标位于源目录内：" + parent);
            var staging = Temporary(parent);
            string published = null;
            try
            {
                var item = Path.Combine(staging, "item");
                CopyTree(source, item, cancel, omit, written);
                var outcome = Move(item, destination, cancel);
                if (outcome.Kind != MoveKind.Moved) throw new IOException(destination + " / " + outcome.Reason);
                published = outcome.Destination;
                return published;
            }
            finally
            {
                try { Clean(staging); }
                catch (Exception ex)
                {
                    if (published != null) throw new PublishedCopyException(published, ex);
                    throw;
                }
            }
        }

        private static void CopyTree(string source, string destination, Func<bool> cancel, Predicate<string> omit, Action<string, int> written)
        {
            Check(cancel);
            source = PathUtil.IoPath(source);
            destination = PathUtil.IoPath(destination);
            var attributes = File.GetAttributes(source);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("不支持重解析点：" + source);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                Reserve(destination, false);
                foreach (var child in Directory.GetFileSystemEntries(source))
                    if (omit == null || !omit(child)) CopyTree(child, Path.Combine(destination, Path.GetFileName(child)), cancel, omit, written);
                PreserveMetadata(source, destination, true, attributes);
                return;
            }
            using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                var stamp = new FileStamp(source);
                for (var attempt = 0; ; attempt++)
                {
                    bool writing = false;
                    try
                    {
                        using (var input = File.OpenRead(source))
                        {
                            if (attempt != 0 && !stamp.Matches()) throw new IOException("复制过程中源已变化：" + source);
                            input.Position = output.Position;
                            int count;
                            while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                Check(cancel);
                                writing = true;
                                output.Write(buffer, 0, count);
                                writing = false;
                                if (written != null) written(source, count);
                            }
                            if (output.Position != stamp.Size) throw new IOException("复制长度不匹配：" + source);
                        }
                        break;
                    }
                    catch (IOException ex)
                    {
                        var error = ex.HResult & 0xffff;
                        if (writing || attempt >= 2 || (error != 53 && error != 59 && error != 64 && error != 121 && error != 1231)) throw;
                        for (var tick = 0; tick < (attempt + 1) * 5; tick++) { Check(cancel); Thread.Sleep(100); }
                    }
                }
            }
            PreserveMetadata(source, destination, false, attributes);
        }

        // 旧版 NetworkCopy/Copy 保留创建时间、修改时间与属性（含只读）。
        // 时间先设、属性（尤其只读）后设，避免只读目标拒绝时间写入。
        private static void PreserveMetadata(string source, string destination, bool directory, FileAttributes sourceAttributes)
        {
            try
            {
                var creation = File.GetCreationTimeUtc(source);
                var lastWrite = File.GetLastWriteTimeUtc(source);
                var lastAccess = File.GetLastAccessTimeUtc(source);
                if (directory)
                {
                    Directory.SetCreationTimeUtc(destination, creation);
                    Directory.SetLastWriteTimeUtc(destination, lastWrite);
                    Directory.SetLastAccessTimeUtc(destination, lastAccess);
                }
                else
                {
                    File.SetCreationTimeUtc(destination, creation);
                    File.SetLastWriteTimeUtc(destination, lastWrite);
                    File.SetLastAccessTimeUtc(destination, lastAccess);
                }
                var keep = sourceAttributes & ~(FileAttributes.ReparsePoint | (directory ? 0 : FileAttributes.Directory));
                if (keep == 0) keep = FileAttributes.Normal;
                File.SetAttributes(destination, keep);
            }
            catch
            {
                // 属性/时间复制失败不应破坏已复制的内容；尽量回写修改时间。
                try { File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source)); } catch { }
            }
        }
    }
}
