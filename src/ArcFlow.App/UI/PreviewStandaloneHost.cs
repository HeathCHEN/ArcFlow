using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Passwords;

namespace SmartZip.Settings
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
            public List<Node> Children = new List<Node>();
        }

        private readonly List<string> archives;
        private readonly string appDir;
        private readonly ConfigSnapshot config;
        private readonly Action<string[]> send;
        private string currentArchive = "";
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
            if (index <= 0 || index > archives.Count) return;
            currentArchive = archives[index - 1];
            nodes.Clear();
            nextId = 0;
            var snapshot = config;
            string sevenZip = Path.Combine(snapshot.ResolvePath("zipDir"), "7z.exe");
            var passwords = PasswordSession.Create(snapshot, "", null);
            var result = ArchiveListService.List(currentArchive, passwords, sevenZip, 0);
            if (result.Listing == null || !result.Listing.Readable || result.Listing.Locked)
            {
                var reason = result.Issues.Count > 0 ? result.Issues[0].Message : "无法读取压缩包目录";
                Emit("state", "无法读取压缩包目录", reason, "请检查压缩包是否完整或需要密码。", "0", "0", "0");
                Emit("tree", "", reason);
                Emit("embedded", "0", "");
                return;
            }
            var listing = result.Listing;
            var destination = BuildDestination(currentArchive);
            Emit("state", "共 " + listing.Files + " 个文件 / " + listing.Folders + " 个文件夹（" + FormatSize(listing.Bytes) + "）",
                destination, "", "1", "0", "1");
            Emit("tree", destination, "");
            Emit("embedded", "0", "");
            BuildTree(listing);
            EmitItems("0", rootChildren);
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

        private Node FindOrCreateFolder(Node parent, string name, string entryPath)
        {
            var list = parent == null ? rootChildren : parent.Children;
            var existing = list.FirstOrDefault(n => n.Type == "folder" && string.Equals(n.EntryPath, entryPath, StringComparison.OrdinalIgnoreCase));
            if (existing != null) return existing;
            var folder = new Node
            {
                Id = (++nextId).ToString(), Type = "folder", Header = name + "\\",
                EntryPath = entryPath, ArchivePath = currentArchive, Time = ""
            };
            list.Add(folder);
            nodes[folder.Id] = folder;
            return folder;
        }

        private void BuildTree(ArchiveListing listing)
        {
            rootChildren.Clear();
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
                        parent = FindOrCreateFolder(parent, part, prefix);
                        continue;
                    }
                    var ext = Path.GetExtension(part).TrimStart('.').ToLowerInvariant();
                    var type = ArchiveExtensions.IsArchiveExt(ext) ? "archive" : "leaf";
                    var leaf = new Node
                    {
                        Id = (++nextId).ToString(), Type = type, Header = part,
                        EntryPath = raw, ArchivePath = currentArchive, Size = entry.Size, Time = entry.Time ?? ""
                    };
                    (parent == null ? rootChildren : parent.Children).Add(leaf);
                    nodes[leaf.Id] = leaf;
                }
            }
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
                            if (data.Length > 1 && nodes.TryGetValue(data[1], out parent))
                                EmitItems(parent.Id, parent.Children);
                            break;
                        }
                    case "ask-password":
                        Emit("password", "0", "1", "0", "此压缩包需要密码；预览页手动密码解锁尚在迁移。");
                        break;
                    case "unlock":
                        Emit("password", "0", "0", "0", "预览页手动密码解锁尚在迁移。");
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
                    case "extract-many":
                        Emit("status", "预览页按条目解压尚未迁移；可点击「智能解压」解压整个压缩包。");
                        break;
                    case "open-file":
                    case "preview-inner":
                    case "more":
                        Emit("state", "预览扩展功能尚未迁移", "内层压缩包预览/文件打开将在后续接入。", "", "1", "0", "1");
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
