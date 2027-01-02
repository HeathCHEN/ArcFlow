using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Extraction;

namespace ArcFlow.Core.Preview
{
    // 7-Zip SDK ABI. Only the password callback sees the credential. Never start a
    // second process or fall back to a CLI password if a codec is unavailable.
    public static class PreviewNativeArchive
    {
        private const int Abort = unchecked((int)0x80004004);
        private const int Failed = unchecked((int)0x80004005);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll")]
        private static extern bool FreeLibrary(IntPtr module);
        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(IntPtr value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateObject(ref Guid format, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IArchive archive);

        [ComImport, Guid("23170F69-40C1-278A-0000-000600600000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IArchive
        {
            [PreserveSig] int Open(IInput stream, IntPtr max, IOpen callback);
            [PreserveSig] int Close();
            [PreserveSig] int GetNumberOfItems(out uint count);
            [PreserveSig] int GetProperty(uint index, uint id, IntPtr value);
            [PreserveSig] int Extract([In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] uint[] indices,
                uint count, int test, IExtract callback);
        }

        [ComImport, Guid("23170F69-40C1-278A-0000-000600030000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISetProperties
        {
            [PreserveSig] int SetProperties(IntPtr names, IntPtr values, uint count);
        }

        [ComVisible(true), Guid("23170F69-40C1-278A-0000-000300030000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IInput
        {
            [PreserveSig] int Read(IntPtr data, uint size, IntPtr processed);
            [PreserveSig] int Seek(long offset, uint origin, IntPtr position);
        }

        [ComVisible(true), Guid("23170F69-40C1-278A-0000-000300020000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IOutput
        {
            [PreserveSig] int Write(IntPtr data, uint size, IntPtr processed);
        }

        [ComVisible(true), Guid("23170F69-40C1-278A-0000-000600100000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IOpen
        {
            [PreserveSig] int SetTotal(IntPtr files, IntPtr bytes);
            [PreserveSig] int SetCompleted(IntPtr files, IntPtr bytes);
        }

        [ComVisible(true), Guid("23170F69-40C1-278A-0000-000500100000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IPassword
        {
            [PreserveSig] int CryptoGetTextPassword([MarshalAs(UnmanagedType.BStr)] out string value);
        }

        [ComVisible(true), Guid("23170F69-40C1-278A-0000-000600200000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IExtract
        {
            [PreserveSig] int SetTotal(ulong bytes);
            [PreserveSig] int SetCompleted(IntPtr bytes);
            [PreserveSig] int GetStream(uint index, [MarshalAs(UnmanagedType.Interface)] out IOutput stream, int mode);
            [PreserveSig] int PrepareOperation(int mode);
            [PreserveSig] int SetOperationResult(int result);
        }

        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        private sealed class Callback : IInput, IOpen, IPassword, IExtract, IOutput, IDisposable
        {
            internal List<FileStream> Inputs = new List<FileStream>();
            private long[] inputStarts;
            private long inputLength;
            private long inputPosition;
            internal string Password;
            internal Func<bool> Cancel;
            internal readonly List<ArchiveListEntry> NativeItems = new List<ArchiveListEntry>();
            internal string Destination;
            internal bool Error;
            internal int Completed;
            private FileStream output;
            private readonly byte[] read = new byte[81920], write = new byte[81920];

            internal void SetInputs(IEnumerable<FileStream> streams)
            {
                Inputs.Clear();
                foreach (var stream in streams)
                    if (stream != null) Inputs.Add(stream);
                inputStarts = new long[Inputs.Count];
                long offset = 0;
                for (var i = 0; i < Inputs.Count; i++)
                {
                    inputStarts[i] = offset;
                    offset += Inputs[i].Length;
                }
                inputLength = offset;
                inputPosition = 0;
            }

            private int InputIndex(long position)
            {
                for (var i = Inputs.Count - 1; i >= 0; i--)
                    if (position >= inputStarts[i]) return i;
                return 0;
            }

            private int Check() { return Cancel != null && Cancel() ? Abort : 0; }
            public int SetTotal(IntPtr files, IntPtr bytes) { return Check(); }
            public int SetCompleted(IntPtr files, IntPtr bytes) { return Check(); }
            public int SetTotal(ulong bytes) { return Check(); }
            public int SetCompleted(IntPtr bytes) { return Check(); }
            public int PrepareOperation(int mode) { return Check(); }
            public int CryptoGetTextPassword(out string value) { value = Password; return Check(); }

            public int Read(IntPtr data, uint size, IntPtr processed)
            {
                if (Check() != 0) return Abort;
                try
                {
                    long remaining = Math.Min((long)size, Math.Max(0, inputLength - inputPosition));
                    long done = 0;
                    while (done < remaining)
                    {
                        if (Check() != 0) return Abort;
                        var index = InputIndex(inputPosition);
                        var stream = Inputs[index];
                        var local = inputPosition - inputStarts[index];
                        var available = stream.Length - local;
                        if (available <= 0) break;
                        stream.Position = local;
                        var want = (int)Math.Min(Math.Min(remaining - done, available), read.Length);
                        var n = stream.Read(read, 0, want);
                        if (n <= 0) break;
                        Marshal.Copy(read, 0, IntPtr.Add(data, (int)done), n);
                        done += n;
                        inputPosition += n;
                    }
                    if (processed != IntPtr.Zero) Marshal.WriteInt32(processed, (int)done);
                    return 0;
                }
                catch (Exception) { return Failed; }
            }

            public int Seek(long offset, uint origin, IntPtr position)
            {
                try
                {
                    long n;
                    if (origin == 0) n = offset;
                    else if (origin == 1) n = inputPosition + offset;
                    else if (origin == 2) n = inputLength + offset;
                    else return Failed;
                    if (n < 0) return Failed;
                    inputPosition = n;
                    if (position != IntPtr.Zero) Marshal.WriteInt64(position, n);
                    return Check();
                }
                catch (Exception) { return Failed; }
            }

            public int GetStream(uint index, out IOutput stream, int mode)
            {
                stream = null;
                if (Check() != 0) return Abort;
                if (mode != 0) return 0; // test or skip (solid archives)
                try
                {
                    CloseOutput();
                    var entry = NativeItems[(int)index];
                    if (!PreviewTree.SafeEntry(entry.Path)) return Failed;
                    var name = Path.Combine(Destination, entry.Path);
                    if (!OutputCommit.Within(name, Destination)) return Failed;
                    OutputCommit.CheckPath(name);
                    Directory.CreateDirectory(entry.Folder ? name : Path.GetDirectoryName(name));
                    if (!entry.Folder)
                    {
                        output = new FileStream(name, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        stream = this;
                    }
                    return 0;
                }
                catch (Exception) { return Failed; }
            }

            public int Write(IntPtr data, uint size, IntPtr processed)
            {
                try
                {
                    int count = checked((int)size);
                    for (int i = 0; i < count; )
                    {
                        if (Check() != 0) return Abort;
                        int n = Math.Min(write.Length, count - i);
                        Marshal.Copy(IntPtr.Add(data, i), write, 0, n);
                        output.Write(write, 0, n);
                        i += n;
                    }
                    if (processed != IntPtr.Zero) Marshal.WriteInt32(processed, count);
                    return 0;
                }
                catch (Exception) { return Failed; }
            }

            public int SetOperationResult(int result)
            {
                try { CloseOutput(); }
                catch (Exception) { return Failed; }
                if (result != 0) { Error = true; return Failed; }
                Completed++;
                return Check();
            }

            private void CloseOutput()
            {
                if (output != null) output.Dispose();
                output = null;
            }

            public void Dispose()
            {
                Password = null;
                CloseOutput();
                foreach (var stream in Inputs)
                    try { stream.Dispose(); } catch { }
                Inputs.Clear();
            }
        }

        private static void ConfigureZip(IArchive archive, int cp)
        {
            var name = Marshal.StringToCoTaskMemUni("cp");
            var names = Marshal.AllocCoTaskMem(IntPtr.Size);
            var value = Marshal.AllocCoTaskMem(24);
            try
            {
                Marshal.WriteIntPtr(names, name);
                Marshal.Copy(new byte[24], 0, value, 24);
                Marshal.WriteInt16(value, 19); // VT_UI4
                Marshal.WriteInt32(value, 8, cp);
                if (((ISetProperties)archive).SetProperties(names, value, 1) != 0) throw new InvalidDataException();
            }
            finally
            {
                Marshal.FreeCoTaskMem(value);
                Marshal.FreeCoTaskMem(names);
                Marshal.FreeCoTaskMem(name);
            }
        }

        private static object Property(IArchive archive, uint index, uint id, IntPtr value)
        {
            Marshal.Copy(new byte[24], 0, value, 24);
            try
            {
                if (archive.GetProperty(index, id, value) != 0) throw new InvalidDataException();
                switch (Marshal.ReadInt16(value))
                {
                    case 8: return Marshal.PtrToStringBSTR(Marshal.ReadIntPtr(value, 8));
                    case 11: return Marshal.ReadInt16(value, 8) != 0;
                    case 19: return (long)(uint)Marshal.ReadInt32(value, 8);
                    case 21: return Marshal.ReadInt64(value, 8);
                    case 64: return DateTime.FromFileTimeUtc(Marshal.ReadInt64(value, 8)).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
                    default: return null;
                }
            }
            finally { PropVariantClear(value); }
        }

        private static ArchiveListing ReadItems(IArchive archive, string path, Func<bool> cancel, List<ArchiveListEntry> nativeItems)
        {
            uint count;
            if (archive.GetNumberOfItems(out count) != 0 || count > Int32.MaxValue) throw new InvalidDataException();
            var listing = new ArchiveListing { Archive = path, Encrypted = true, Readable = true };
            var value = Marshal.AllocCoTaskMem(24);
            try
            {
                for (uint i = 0; i < count; i++)
                {
                    OutputCommit.Check(cancel);
                    // kpidIsAnti marks a deletion. Preserve the DLL's original item indices.
                    if ((bool?)Property(archive, i, 21, value) == true)
                    {
                        nativeItems.Add(null);
                        continue;
                    }
                    var entry = new ArchiveListEntry {
                        Path = ((string)Property(archive, i, 3, value) ?? "").Replace('/', '\\').TrimEnd('\\'),
                        Folder = (bool?)Property(archive, i, 6, value) ?? false,
                        Size = (long?)Property(archive, i, 7, value) ?? 0,
                        Time = (string)Property(archive, i, 12, value) ?? "",
                        Encrypted = (bool?)Property(archive, i, 15, value) ?? false
                    };
                    nativeItems.Add(entry);
                    listing.Entries.Add(entry);
                    if (entry.Folder) listing.Folders++;
                    else { listing.Files++; listing.Bytes = checked(listing.Bytes + entry.Size); }
                }
                listing.TotalEntries = listing.ReturnedEntries = listing.Entries.Count;
                return listing;
            }
            finally { Marshal.FreeCoTaskMem(value); }
        }

        // Split volumes created by 7-Zip (numeric .001/.002/... and split .z01/.zip)
        // are plain byte partitions of one archive. The 7z SDK IInStream contract has
        // no volume callback in this host, so expose the concatenation as one seekable
        // stream. RAR volumes have independent headers and are handled by the CLI only.
        internal static List<string> VolumeFiles(string path)
        {
            var result = new List<string>();
            try
            {
                var split = ArchiveDetect.InspectSplit(path);
                if (split == null || !split.IsVolume || !split.Complete || split.Members == null || split.Members.Count <= 1)
                    return result;
                if (split.Kind == "numeric" || split.Kind == "7z-split")
                {
                    result.AddRange(split.Members.OrderBy(m => m.Index).Select(m => m.Path));
                }
                else if (split.Kind == "zip-split")
                {
                    var members = split.Members.OrderBy(m => m.Index).Select(m => m.Path).ToList();
                    var main = members.FirstOrDefault(p => String.Equals(Path.GetExtension(p), ".zip", StringComparison.OrdinalIgnoreCase));
                    if (main != null)
                    {
                        members.RemoveAll(p => String.Equals(p, main, StringComparison.OrdinalIgnoreCase));
                        members.Add(main);
                    }
                    result.AddRange(members);
                }
            }
            catch { }
            return result;
        }

        internal static ArchiveListing Run(string exe, string path, string password, int codePage, Func<bool> cancel,
            string destination = null, ICollection<string> selected = null, bool test = false,
            IList<string> volumes = null)
        {
            OutputCommit.Check(cancel);
            string format = ArchiveDetect.MagicFormat(path).ToUpperInvariant();
            string handler = format == "7Z" ? "07" : format == "RAR5" ? "CC" : format.StartsWith("RAR") ? "03" :
                format.StartsWith("ZIP") ? "01" : null;
            if (handler == null) return null;
            if (volumes == null || volumes.Count == 0)
            {
                var split = ArchiveDetect.InspectSplit(path);
                if (split != null && split.IsVolume && split.Complete && split.Members != null && split.Members.Count > 1)
                    volumes = VolumeFiles(path);
            }
            var dll = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(exe)), "7z.dll");
            var module = LoadLibraryExW(dll, IntPtr.Zero, 0x900); // DLL directory and System32 only
            if (module == IntPtr.Zero) throw new InvalidOperationException("无法加载同位数 7z.dll，无法在进程内解密。");
            IArchive archive = null;
            try
            {
                var export = GetProcAddress(module, "CreateObject");
                if (export == IntPtr.Zero) return null;
                var create = (CreateObject)Marshal.GetDelegateForFunctionPointer(export, typeof(CreateObject));
                var cls = new Guid("23170F69-40C1-278A-1000-000110" + handler + "0000");
                var iid = typeof(IArchive).GUID;
                if (create(ref cls, ref iid, out archive) != 0 || archive == null) return null;
                if (handler == "01" && codePage > 0) ConfigureZip(archive, codePage);
                var files = volumes != null && volumes.Count > 0 ? volumes : new List<string> { path };
                var streams = new List<FileStream>();
                using (var callback = new Callback { Password = password, Cancel = cancel, Destination = destination })
                {
                    try
                    {
                        foreach (var file in files)
                        {
                            if (!File.Exists(file)) return null;
                            streams.Add(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                            callback.SetInputs(streams);
                        }
                        if (archive.Open(callback, IntPtr.Zero, callback) != 0) return null;
                        var listing = ReadItems(archive, path, cancel, callback.NativeItems);
                        if (!test && destination == null) return listing;
                        var indices = new List<uint>();
                        for (int i = 0; i < callback.NativeItems.Count; i++)
                        {
                            var item = callback.NativeItems[i];
                            if (item != null && (selected == null || selected.Contains(item.Path))) indices.Add((uint)i);
                        }
                        if (indices.Count == 0 || (selected != null && indices.Count != selected.Count)) return null;
                        int result = archive.Extract(indices.ToArray(), (uint)indices.Count, test ? 1 : 0, callback);
                        return result == 0 && !callback.Error && callback.Completed > 0 ? listing : null;
                    }
                    finally { archive.Close(); }
                }
            }
            finally
            {
                if (archive != null) Marshal.FinalReleaseComObject(archive);
                FreeLibrary(module);
                OutputCommit.Check(cancel);
            }
        }
    }
}
