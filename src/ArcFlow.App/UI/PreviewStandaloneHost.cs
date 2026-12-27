using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Execution;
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
                        Emit("status", "内层压缩包预览尚未迁移；可展开目录或勾选条目解压。");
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
