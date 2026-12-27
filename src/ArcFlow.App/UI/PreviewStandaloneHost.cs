using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Preview;

namespace ArcFlow.Settings
{
    /// <summary>
    /// ArcFlow 独立预览窗口的基础宿主：用 C# Core 读取压缩包目录并发送树/条目/状态消息。
    /// 当前迁移范围：目录预览、文件夹展开、基本信息；内层解出/嵌入探测/解压仍需后续接入。
    /// </summary>
    internal sealed class PreviewStandaloneHost
    {
        private sealed class Node
        {
            public string Id = "";
            public string Type = "leaf";
            public string Header = "";
            public string EntryPath = "";
            public string ArchivePath = "";
            public long Size;
            public string Time = "";
            public string ParentId = "0";
            public bool ChildrenSent;
            public List<Node> Children = new List<Node>();
        }

        private readonly List<string> archives;
        private readonly string appDir;
        private readonly ConfigSnapshot config;
        private readonly Action<string[]> send;
        private string currentArchive = "";
        private int currentIndex = 1;
        private readonly Dictionary<string, Node> nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        private int nextId;

        public PreviewStandaloneHost(IEnumerable<string> archives, string appDir, ConfigSnapshot config, Action<string[]> send)
        {
            this.archives = archives != null ? new List<string>(archives) : new List<string>();
            this.appDir = appDir;
            this.config = config;
            this.send = send;
        }

        private void Emit(params string[] values)
        {
            try { send(values); } catch { }
        }

        public void SelectArchive(int index)
        {
            LoadArchive(index, "");
        }

        private void LoadArchive(int index, string password)
        {
            if (index <= 0 || index > archives.Count) return;
            currentIndex = index;
            currentArchive = archives[index - 1];
            nodes.Clear();
            nextId = 0;
            rootChildren.Clear();
            var snapshot = config;
            string sevenZip = Path.Combine(snapshot.ResolvePath("zipDir"), "7z.exe");
            var passwords = PasswordSession.Create(snapshot, password ?? "", null);
            var result = ArchiveListService.List(currentArchive, passwords, sevenZip, 0);
            var locked = result.Listing == null || !result.Listing.Readable || result.Listing.Locked;
            if (locked)
            {
                var reason = result.Issues.Count > 0 ? result.Issues[0].Message : "无法读取压缩包目录";
                var encrypted = result.Issues.Any(i => !string.IsNullOrEmpty(i.Message)
                    && (i.Message.Contains("加密") || i.Message.Contains("密码")));
                if (encrypted)
                {
                    Emit("state", "压缩包已加密", "需要密码才能查看目录", "", "0", "1", "0");
                    Emit("tree", "", "压缩包已加密，需要密码");
                    Emit("embedded", "0", "");
                    Emit("password", "0", "0", "0", string.IsNullOrEmpty(password)
                        ? "此压缩包已加密；请点击「输入密码预览」输入密码。"
                        : "密码不正确，或压缩包已损坏。");
                }
                else
                {
                    Emit("state", "无法读取压缩包目录", reason, "请检查压缩包是否完整或需要密码。", "0", "0", "0");
                    Emit("tree", "", reason);
                    Emit("embedded", "0", "");
                    Emit("password", "0", "0", "0", "");
                }
                return;
            }
            var listing = result.Listing;
            var destination = BuildDestination(currentArchive);
            Emit("password", "0", "0", "0", "");
            Emit("state", "共 " + listing.Files + " 个文件 / " + listing.Folders + " 个文件夹（" + FormatSize(listing.Bytes) + "）",
                destination, "", "1", "0", "1");
            Emit("tree", destination, "");
            Emit("embedded", "0", "");
            BuildTree(listing);
            autoExpanded = 0;
            if (config.GetBool("previewAutoProbe", true))
            {
                var maxNested = config.GetInt("previewMaxNested", 30);
                if (maxNested > 0) AutoExpandList(rootChildren, 0, maxNested);
            }
            EmitItems("0", rootChildren);
        }

        private int autoExpanded;
        private int embeddedProbes;

        private void AutoExpandList(List<Node> list, int depth, int maxNested)
        {
            if (list == null || depth > 8) return;
            var maxProbeCandidates = config.GetInt("previewMaxProbeCandidates", 60);
            var maxEmbedded = config.GetInt("previewMaxEmbeddedProbes", 12);
            var maxProbeBytes = (long)config.GetInt("previewMaxProbeMB", 10240) * 1024L * 1024L;
            var candidates = 0;
            foreach (var node in list.ToArray())
            {
                if (autoExpanded >= maxNested) return;
                if (node.Type == "archive" && !string.IsNullOrEmpty(node.EntryPath))
                {
                    List<Node> children;
                    if (!TryExpandNodeChildren(node, out children)) continue;
                    autoExpanded++;
                    node.Type = "nested";
                    node.Children = children;
                    AutoExpandList(children, depth + 1, maxNested);
                    continue;
                }
                if (node.Type != "leaf" || string.IsNullOrEmpty(node.EntryPath) || node.Size <= 0 || node.Size > maxProbeBytes) continue;
                if (maxProbeCandidates > 0 && candidates >= maxProbeCandidates) continue;
                var ext = Path.GetExtension(node.EntryPath).TrimStart('.').ToLowerInvariant();
                if (!PreviewProbePolicy.CarrierExt(ext, false)) continue;
                if (maxEmbedded > 0 && embeddedProbes >= maxEmbedded) continue;
                candidates++;
                List<Node> kids;
                if (!TryExpandEmbeddedNode(node, out kids)) continue;
                embeddedProbes++;
                autoExpanded++;
                node.Type = "nested";
                node.Children = kids;
                AutoExpandList(kids, depth + 1, maxNested);
            }
        }

        private bool TryExpandEmbeddedNode(Node node, out List<Node> children)
        {
            children = new List<Node>();
            try
            {
                var temp = Path.Combine(Path.GetTempPath(), "ArcFlow-probe-" + System.Diagnostics.Process.GetCurrentProcess().Id + "-" + Environment.TickCount + "-" + (++nextId));
                Directory.CreateDirectory(temp);
                string error;
                if (!TryExtractEntries(node.ArchivePath, new[] { node.EntryPath }, temp, out error)) return false;
                var extracted = Path.Combine(temp, node.EntryPath.Replace('/', '\\'));
                if (!File.Exists(extracted))
                {
                    var files = Directory.Exists(temp) ? Directory.GetFiles(temp, "*", SearchOption.AllDirectories) : new string[0];
                    extracted = files.FirstOrDefault() ?? "";
                }
                if (string.IsNullOrEmpty(extracted) || !File.Exists(extracted)) return false;
                var detected = ArchiveDetect.Detect(extracted);
                string archivePath = extracted;
                if (detected.Embedded != null && detected.Embedded.Found && detected.Embedded.Offset > 0
                    && detected.Embedded.EndKnown && detected.Embedded.End > detected.Embedded.Offset)
                {
                    var fmt = (detected.Embedded.Format ?? "").ToUpperInvariant();
                    var carvedExt = fmt.StartsWith("ZIP") ? ".zip" : fmt.StartsWith("RAR") ? ".rar" : fmt.StartsWith("7Z") ? ".7z" : ".bin";
                    var carved = extracted + carvedExt;
                    using (var input = new FileStream(extracted, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var output = new FileStream(carved, FileMode.Create, FileAccess.Write, FileShare.Read))
                    {
                        input.Seek(detected.Embedded.Offset, SeekOrigin.Begin);
                        var remaining = detected.Embedded.End - detected.Embedded.Offset;
                        var buffer = new byte[81920];
                        while (remaining > 0)
                        {
                            var want = (int)Math.Min(buffer.Length, remaining);
                            var count = input.Read(buffer, 0, want);
                            if (count <= 0) break;
                            output.Write(buffer, 0, count);
                            remaining -= count;
                        }
                    }
                    archivePath = carved;
                }
                else if (!detected.IsArchive)
                {
                    return false;
                }
                var sevenZip = Path.Combine(config.ResolvePath("zipDir"), "7z.exe");
                var read = ArchiveListService.List(archivePath, PasswordSession.Create(config, "", null), sevenZip, 0);
                if (read.Listing == null || !read.Listing.Readable || read.Listing.Locked) return false;
                node.ArchivePath = archivePath;
                children = BuildListingNodes(read.Listing, archivePath, node.Id);
                return true;
            }
            catch { return false; }
        }

        private bool TryExpandNodeChildren(Node node, out List<Node> children)
        {
            children = new List<Node>();
            try
            {
                var temp = Path.Combine(Path.GetTempPath(), "ArcFlow-preview-" + System.Diagnostics.Process.GetCurrentProcess().Id + "-" + Environment.TickCount + "-" + (++nextId));
                Directory.CreateDirectory(temp);
                string error;
                if (!TryExtractEntries(node.ArchivePath, new[] { node.EntryPath }, temp, out error)) return false;
                var extracted = Path.Combine(temp, node.EntryPath.Replace('/', '\\'));
                if (!File.Exists(extracted))
                {
                    var files = Directory.Exists(temp) ? Directory.GetFiles(temp, "*", SearchOption.AllDirectories) : new string[0];
                    extracted = files.FirstOrDefault(f => ArchiveExtensions.IsArchiveExt(Path.GetExtension(f).TrimStart('.').ToLowerInvariant()))
                        ?? files.FirstOrDefault();
                }
                if (string.IsNullOrEmpty(extracted) || !File.Exists(extracted)) return false;
                var sevenZip = Path.Combine(config.ResolvePath("zipDir"), "7z.exe");
                var read = ArchiveListService.List(extracted, PasswordSession.Create(config, "", null), sevenZip, 0);
                if (read.Listing == null || !read.Listing.Readable || read.Listing.Locked) return false;
                children = BuildListingNodes(read.Listing, extracted, node.Id);
                return true;
            }
            catch { return false; }
        }

        private readonly List<Node> rootChildren = new List<Node>();

        private string BuildDestination(string archive)
        {
            var target = config.ResolvePath("targetDir");
            if (string.IsNullOrEmpty(target) || !Directory.Exists(target))
                target = Path.GetDirectoryName(archive) ?? "";
            var name = Path.GetFileNameWithoutExtension(archive);
            if (config.GetBool("extractToSameNameFolder", false))
                return Path.Combine(target, name);
            return target;
        }

        private static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " 字节";
            double v = bytes;
            foreach (var unit in new[] { "KB", "MB", "GB", "TB" })
            {
                v /= 1024.0;
                if (v < 1024) return v.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + " " + unit;
            }
            return v.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + " TB";
        }

        private List<Node> BuildListingNodes(ArchiveListing listing, string archivePath, string parentId)
        {
            var result = new List<Node>();
            var folders = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in listing.Entries)
            {
                var raw = (entry.Path ?? "").Replace('/', '\\').TrimEnd('\\');
                if (raw == "") continue;
                var parts = raw.Split('\\');
                var parent = (Node)null;
                var prefix = "";
                for (var i = 0; i < parts.Length; i++)
                {
                    var part = parts[i];
                    var isLast = i == parts.Length - 1;
                    prefix = prefix == "" ? part : prefix + "\\" + part;
                    if (!isLast || entry.Folder)
                    {
                        Node folder;
                        if (!folders.TryGetValue(prefix, out folder))
                        {
                            folder = new Node
                            {
                                Id = (++nextId).ToString(), Type = "folder", Header = part + "\\",
                                EntryPath = prefix, ArchivePath = archivePath, Time = "",
                                ParentId = parent != null ? parent.Id : parentId
                            };
                            (parent == null ? result : parent.Children).Add(folder);
                            folders[prefix] = folder;
                            nodes[folder.Id] = folder;
                        }
                        parent = folder;
                        continue;
                    }
                    var ext = Path.GetExtension(part).TrimStart('.').ToLowerInvariant();
                    var type = ArchiveExtensions.IsArchiveExt(ext) ? "archive" : "leaf";
                    var leaf = new Node
                    {
                        Id = (++nextId).ToString(), Type = type, Header = part,
                        EntryPath = raw, ArchivePath = archivePath, Size = entry.Size, Time = entry.Time ?? "",
                        ParentId = parent != null ? parent.Id : parentId
                    };
                    (parent == null ? result : parent.Children).Add(leaf);
                    nodes[leaf.Id] = leaf;
                }
            }
            return result;
        }

        private void BuildTree(ArchiveListing listing)
        {
            rootChildren.Clear();
            rootChildren.AddRange(BuildListingNodes(listing, currentArchive, "0"));
        }

        private void EmitItems(string parentId, List<Node> children)
        {
            var message = new List<string> { "items", parentId, "0" };
            if (children == null) children = new List<Node>();
            foreach (var node in children)
            {
                message.Add(node.Id);
                message.Add(node.Type);
                message.Add(node.Header);
                message.Add(node.EntryPath);
                message.Add(node.ArchivePath);
                message.Add(node.Size.ToString());
                message.Add(node.Time ?? "");
                message.Add("");
            }
            Emit(message.ToArray());
        }

        private string ActionDestination()
        {
            var destination = BuildDestination(currentArchive);
            if (string.IsNullOrEmpty(destination)) destination = appDir;
            Directory.CreateDirectory(destination);
            return destination;
        }

        private static string UniquePath(string path)
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
            var dir = Path.GetDirectoryName(path) ?? "";
            var ext = Path.GetExtension(path);
            var name = Path.GetFileNameWithoutExtension(path);
            for (var i = 1; ; i++)
            {
                var candidate = Path.Combine(dir, name + "_" + i + ext);
                if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
            }
        }

        private bool TryExtractEntries(string archive, IEnumerable<string> entries, string destination, out string error)
        {
            error = "";
            var sevenZip = Path.Combine(config.ResolvePath("zipDir"), "7z.exe");
            if (!File.Exists(sevenZip))
            {
                error = "找不到 7-Zip：" + sevenZip;
                return false;
            }
            var attempts = new List<string> { "" };
            var passwords = PasswordSession.Create(config, "", null);
            var seen = new HashSet<string>(StringComparer.Ordinal) { "" };
            foreach (var candidate in passwords.Candidates)
                if (!string.IsNullOrEmpty(candidate) && seen.Add(candidate)) attempts.Add(candidate);
            var entryList = new List<string>(entries);
            var runner = new SevenZipRunner();
            foreach (var password in attempts)
            {
                var args = "x -y -aoa -o" + QuoteArg(destination);
                if (password != "") args += " " + QuoteArg("-p" + password);
                args += " -- " + QuoteArg(archive);
                foreach (var entry in entryList) args += " " + QuoteArg(entry);
                string stdout, stderr;
                var run = runner.RunCapture(sevenZip, args, true, out stdout, out stderr, null, null);
                if (run.ExitCode == 0) return true;
                error = !string.IsNullOrEmpty(stderr) && stderr.Trim() != "" ? stderr.Trim()
                    : (!string.IsNullOrEmpty(stdout) && stdout.Trim() != "" ? stdout.Trim() : "7-Zip 退出码 " + run.ExitCode);
                if (!System.Text.RegularExpressions.Regex.IsMatch(error, "(?i)wrong password|encrypted|password"))
                    break;
            }
            return false;
        }

        private void ExtractFileFromPreview(string[] data)
        {
            try
            {
                if (data.Length < 2) return;
                var entryPath = data[1];
                var displayName = data.Length > 2 ? data[2] : "";
                var archive = data.Length > 3 && !string.IsNullOrEmpty(data[3]) ? data[3] : currentArchive;
                var destination = ActionDestination();
                var stage = Path.Combine(Path.GetTempPath(), "ArcFlow-extract-" + System.Diagnostics.Process.GetCurrentProcess().Id + "-" + Environment.TickCount);
                Directory.CreateDirectory(stage);
                try
                {
                    string error;
                    if (!TryExtractEntries(archive, new[] { entryPath }, stage, out error))
                        throw new InvalidOperationException(error);
                    var extracted = Path.Combine(stage, entryPath.Replace('/', '\\'));
                    if (!File.Exists(extracted))
                        extracted = Directory.GetFiles(stage, "*", SearchOption.AllDirectories).FirstOrDefault() ?? extracted;
                    if (!File.Exists(extracted))
                        throw new InvalidOperationException("7-Zip 未解出指定文件。");
                    var fileName = !string.IsNullOrEmpty(displayName) ? displayName : Path.GetFileName(entryPath);
                    var target = UniquePath(Path.Combine(destination, fileName));
                    File.Move(extracted, target);
                    Emit("status", "已解压此文件：" + target);
                }
                finally
                {
                    try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { }
                }
            }
            catch (Exception ex)
            {
                Emit("error", "解压此文件失败。\n" + ex.Message);
            }
        }

        private void ExtractManyFromPreview(string[] data)
        {
            try
            {
                int count;
                int.TryParse(data.Length > 1 ? data[1] : "0", out count);
                if (count < 1) return;
                var groups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                var index = 2;
                for (var i = 0; i < count && index + 1 < data.Length; i++)
                {
                    var entry = data[index++];
                    var archive = data[index++];
                    if (entry == "") continue;
                    if (string.IsNullOrEmpty(archive)) archive = currentArchive;
                    List<string> list;
                    if (!groups.TryGetValue(archive, out list)) { list = new List<string>(); groups[archive] = list; }
                    list.Add(entry);
                }
                if (groups.Count == 0) return;
                var destination = ActionDestination();
                var total = 0;
                foreach (var kv in groups)
                {
                    string error;
                    if (!TryExtractEntries(kv.Key, kv.Value, destination, out error))
                        throw new InvalidOperationException(error);
                    total += kv.Value.Count;
                }
                Emit("status", "已解压 " + total + " 个文件到 " + destination);
            }
            catch (Exception ex)
            {
                Emit("error", "批量解压失败。\n" + ex.Message);
            }
        }

        private void OpenFileFromPreview(string[] data)
        {
            try
            {
                if (data.Length < 2) return;
                var entryPath = data[1];
                var archive = data.Length > 3 && !string.IsNullOrEmpty(data[3]) ? data[3] : currentArchive;
                var temp = Path.Combine(Path.GetTempPath(), "ArcFlow-open-" + System.Diagnostics.Process.GetCurrentProcess().Id + "-" + Environment.TickCount);
                Directory.CreateDirectory(temp);
                string error;
                if (!TryExtractEntries(archive, new[] { entryPath }, temp, out error))
                    throw new InvalidOperationException(error);
                var extracted = Path.Combine(temp, entryPath.Replace('/', '\\'));
                if (!File.Exists(extracted))
                    extracted = Directory.GetFiles(temp, "*", SearchOption.AllDirectories).FirstOrDefault() ?? extracted;
                if (!File.Exists(extracted))
                    throw new InvalidOperationException("7-Zip 未解出指定文件。");
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(extracted) { UseShellExecute = true });
                Emit("status", "已打开：" + extracted);
            }
            catch (Exception ex)
            {
                Emit("error", "打开文件失败。\n" + ex.Message);
            }
        }

        private bool StartExtractProcess()
        {
            try
            {
                var exe = Path.Combine(appDir, "ArcFlow.exe");
                if (!File.Exists(exe)) return false;
                var args = "x --notify=off --open-folder=off " + QuoteArg(currentArchive);
                var psi = new System.Diagnostics.ProcessStartInfo(exe, args)
                {
                    WorkingDirectory = appDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                };
                System.Diagnostics.Process.Start(psi);
                return true;
            }
            catch { return false; }
        }

        private static string QuoteArg(string value)
        {
            if (value == null) return "\"\"";
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }

        private void ExpandArchiveNode(string id)
        {
            Node old;
            if (string.IsNullOrEmpty(id) || !nodes.TryGetValue(id, out old) || old.Type != "archive")
            {
                Emit("status", "未能展开内层压缩包。");
                return;
            }
            try
            {
                var temp = Path.Combine(Path.GetTempPath(), "ArcFlow-preview-" + System.Diagnostics.Process.GetCurrentProcess().Id + "-" + Environment.TickCount);
                Directory.CreateDirectory(temp);
                string error;
                if (!TryExtractEntries(old.ArchivePath, new[] { old.EntryPath }, temp, out error))
                {
                    Emit("status", "未能展开内层压缩包。");
                    return;
                }
                var extracted = Path.Combine(temp, old.EntryPath.Replace('/', '\\'));
                if (!File.Exists(extracted))
                {
                    var files = Directory.Exists(temp) ? Directory.GetFiles(temp, "*", SearchOption.AllDirectories) : new string[0];
                    extracted = files.FirstOrDefault(f => ArchiveExtensions.IsArchiveExt(Path.GetExtension(f).TrimStart('.').ToLowerInvariant()))
                        ?? files.FirstOrDefault();
                }
                if (string.IsNullOrEmpty(extracted) || !File.Exists(extracted))
                {
                    Emit("status", "未能展开内层压缩包。");
                    return;
                }
                var sevenZip = Path.Combine(config.ResolvePath("zipDir"), "7z.exe");
                var read = ArchiveListService.List(extracted, PasswordSession.Create(config, "", null), sevenZip, 0);
                if (read.Listing == null || !read.Listing.Readable || read.Listing.Locked)
                {
                    Emit("status", "未能展开内层压缩包。");
                    return;
                }
                var newId = (++nextId).ToString();
                var replacement = new Node
                {
                    Id = newId, Type = "nested", Header = old.Header, EntryPath = old.EntryPath,
                    ArchivePath = old.ArchivePath, Size = old.Size, Time = old.Time, ParentId = old.ParentId
                };
                replacement.Children = BuildListingNodes(read.Listing, extracted, newId);
                nodes.Remove(id);
                nodes[newId] = replacement;
                Emit("update", old.ParentId, id, newId, "nested", replacement.Header, replacement.EntryPath,
                    replacement.ArchivePath, replacement.Size.ToString(), replacement.Time ?? "", "");
                Emit("status", "已展开内层压缩包。");
            }
            catch
            {
                Emit("status", "未能展开内层压缩包。");
            }
        }

        public void HandleUiMessage(string[] data)
        {
            if (data == null || data.Length == 0) return;
            try
            {
                switch (data[0])
                {
                    case "select":
                        int index;
                        int.TryParse(data.Length > 1 ? data[1] : "1", out index);
                        SelectArchive(index);
                        break;
                    case "expand":
                        {
                            Node parent;
                            if (data.Length > 1 && nodes.TryGetValue(data[1], out parent) && !parent.ChildrenSent)
                            {
                                parent.ChildrenSent = true;
                                EmitItems(parent.Id, parent.Children);
                            }
                            break;
                        }
                    case "expand-node":
                        ExpandArchiveNode(data.Length > 1 ? data[1] : "");
                        break;
                    case "ask-password":
                        Emit("status", "请点击「输入密码预览」输入密码。");
                        break;
                    case "unlock":
                        LoadArchive(currentIndex, data.Length > 1 ? data[1] : "");
                        break;
                    case "cancel-password":
                        Emit("password", "0", "0", "0", "");
                        break;
                    case "extract":
                        if (StartExtractProcess())
                            Emit("close");
                        else
                            Emit("error", "无法启动智能解压。");
                        break;
                    case "extract-file":
                        ExtractFileFromPreview(data);
                        break;
                    case "extract-many":
                        ExtractManyFromPreview(data);
                        break;
                    case "open-file":
                        OpenFileFromPreview(data);
                        break;
                    case "preview-inner":
                    case "more":
                        Emit("status", "请展开内层压缩包条目以查看内容；可勾选条目解压。");
                        break;
                    default:
                        break;
                }
            }
            catch (Exception ex)
            {
                Emit("state", "预览失败", ex.Message, "", "1", "0", "0");
            }
        }
    }
}
