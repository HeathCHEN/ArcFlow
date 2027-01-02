using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;

namespace ArcFlow.Core.Cache
{
    // Cache complete directory listings, never authorization, expanded temp paths or UI state.
    // Each nested listing is keyed independently and rebound to the current session's file.
    public sealed class PreviewListingCache
    {
        private const int MaxBytes = 16 * 1024 * 1024;
        private readonly PreviewCacheService store;
        private readonly int limit, days, mb, files;
        private readonly string settings;
        private readonly bool enabled;

        public PreviewListingCache(ConfigSnapshot config, int codePage, string directory = null)
        {
            enabled = config.GetBool("previewCache", true);
            store = new PreviewCacheService(directory);
            limit = Math.Min(100000, Math.Max(1, config.GetInt("previewMaxTreeCacheNodes", 4000)));
            days = config.GetInt("previewCacheMaxDays", 30);
            mb = config.GetInt("previewCacheMaxMB", 200);
            files = config.GetInt("previewCacheMaxFiles", 200);
            var parts = new List<string> { "directory-v2", codePage.ToString() };
            foreach (var key in new[] { "zipDir", "embeddedAuto", "previewAutoProbe", "previewMaxNested",
                "previewMaxProbeCandidates", "previewMaxEmbeddedProbes", "previewMaxProbeMB", "previewPasswordBudgetSec",
                "previewPageSize", "previewMaxTreeCacheNodes", "nesting", "nestingMuilt", "extractToSameNameFolder" })
                parts.Add(key + "=" + config.Get(key));
            foreach (var key in new[] { "ext", "deleteExt", "deleteName", "deleteExp", "renameName", "renameExt", "renameExp" })
                parts.Add(key + "=" + String.Join("\n", config.GetList(key)));
            settings = PreviewCacheService.TextSha256(String.Join("\0", parts));
        }

        private string Key(string path, bool nested)
        {
            if (!enabled || settings == "") return "";
            var hash = PreviewCacheService.FileHash(path);
            if (hash == "") return "";
            var info = new FileInfo(path);
            string identity = nested ? info.Name : info.FullName + "|" + info.LastWriteTimeUtc.Ticks;
            return PreviewCacheService.TextSha256(settings + "|" + identity + "|" + hash);
        }

        private string Location(string key)
        {
            var tag = key.Length > 32 ? key.Substring(0, 32) : key;
            return Path.Combine(store.CacheDir, "preview_" + tag + ".cache");
        }

        private bool Fits(ArchiveListing listing)
        {
            if (listing == null || listing.ZipPrefix != 0 || listing.Entries.Count > limit || listing.Incomplete || listing.Truncated ||
                !listing.Readable || listing.Locked || listing.Encrypted) return false;
            var folders = new HashSet<string>(StringComparer.Ordinal);
            int count = 0;
            foreach (var e in listing.Entries)
            {
                if (e.Encrypted || e.Size < 0 || String.IsNullOrEmpty(e.Path) || e.Path.Length > 4096) return false;
                var name = e.Path.Replace('/', '\\').TrimEnd('\\');
                if (!e.Folder) count++;
                else folders.Add(name);
                for (int i = name.IndexOf('\\'); i >= 0; i = name.IndexOf('\\', i + 1))
                    folders.Add(name.Substring(0, i));
                if (folders.Count + count > limit) return false;
            }
            return true;
        }

        public ArchiveListing Read(string path, bool nested, Func<ArchiveListing> load, Func<bool> cancel)
        {
            OutputCommit.Check(cancel);
            var key = "";
            try
            {
                key = Key(path, nested);
                if (key != "")
                {
                    var file = new FileInfo(Location(key));
                    if (file.Exists && file.Length <= MaxBytes && (days <= 0 || (DateTime.UtcNow - file.LastWriteTimeUtc).TotalDays <= days))
                    {
                        OutputCommit.CheckPath(file.FullName);
                        using (var stream = File.OpenRead(file.FullName))
                        using (var reader = new BinaryReader(stream, Encoding.UTF8))
                        {
                            if (stream.Length > MaxBytes || reader.ReadString() != key) throw new InvalidDataException();
                            var checksum = reader.ReadString();
                            var data = reader.ReadBytes((int)(stream.Length - stream.Position));
                            if (checksum == "" || checksum != PreviewCacheService.Sha256Hex(data)) throw new InvalidDataException();
                            using (var entries = new BinaryReader(new MemoryStream(data), Encoding.UTF8))
                            {
                                int count = entries.ReadInt32();
                                if (count < 0 || count > limit) throw new InvalidDataException();
                                var result = new ArchiveListing { Archive = path, Readable = true, TotalEntries = count, ReturnedEntries = count };
                                for (int i = 0; i < count; i++)
                                {
                                    OutputCommit.Check(cancel);
                                    var entry = new ArchiveListEntry { Path = entries.ReadString(), Folder = entries.ReadBoolean(),
                                        Size = entries.ReadInt64(), Time = entries.ReadString() };
                                    result.Entries.Add(entry);
                                    if (entry.Folder) result.Folders++;
                                    else { result.Files++; result.Bytes = checked(result.Bytes + entry.Size); }
                                }
                                // 新格式在条目后附带 detectedCodePage；旧缓存没有该字段则保持空。
                                if (entries.BaseStream.Position < entries.BaseStream.Length)
                                {
                                    try { result.DetectedCodePage = entries.ReadString() ?? ""; }
                                    catch { result.DetectedCodePage = ""; }
                                }
                                if (Fits(result)) return result;
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { } // A missing, damaged or inaccessible cache is a miss.
            OutputCommit.Check(cancel);
            var listing = load();
            OutputCommit.Check(cancel);
            if (key == "" || !Fits(listing)) return listing;
            string owned = null;
            try
            {
                if (key != Key(path, nested)) return listing;
                byte[] data;
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8))
                {
                    writer.Write(listing.Entries.Count);
                    foreach (var e in listing.Entries)
                    {
                        OutputCommit.Check(cancel);
                        writer.Write(e.Path);
                        writer.Write(e.Folder);
                        writer.Write(e.Size);
                        writer.Write(e.Time ?? "");
                        if (stream.Length > MaxBytes - 256) return listing;
                    }
                    writer.Write(listing.DetectedCodePage ?? "");
                    data = stream.ToArray();
                }
                OutputCommit.CheckPath(store.CacheDir);
                Directory.CreateDirectory(store.CacheDir);
                var file = Location(key);
                var temp = file + ".tmp." + Guid.NewGuid().ToString("N").Substring(0, 8);
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new BinaryWriter(stream, Encoding.UTF8))
                {
                    owned = temp;
                    writer.Write(key);
                    writer.Write(PreviewCacheService.Sha256Hex(data));
                    writer.Write(data);
                }
                OutputCommit.Check(cancel);
                if (File.Exists(file)) File.Replace(temp, file, null);
                else File.Move(temp, file);
                owned = null;
                store.Trim(mb, days, files);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { }
            finally { if (owned != null) try { File.Delete(owned); } catch { } }
            return listing;
        }
    }
}
