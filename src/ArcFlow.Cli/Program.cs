using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Compression;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Passwords;
using ArcFlow.Core.Tasks;
using ArcFlow.Core.Util;
using ArcFlow.Core.Verification;
using ArcFlow.Core.Watch;

namespace ArcFlow.Cli
{
    internal static class Program
    {
        private static void WriteStdout(string text)
        {
            var bytes = new UTF8Encoding(false).GetBytes(text ?? "");
            var s = Console.OpenStandardOutput();
            s.Write(bytes, 0, bytes.Length);
            s.Flush();
        }

        private static void WriteStderr(string text)
        {
            try
            {
                var bytes = new UTF8Encoding(false).GetBytes(text ?? "");
                var s = Console.OpenStandardError();
                s.Write(bytes, 0, bytes.Length);
                s.Flush();
            }
            catch { }
        }

        [DllImport("kernel32.dll")]
        private static extern int IsValidCodePage(uint codePage);

        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int processId);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetStdHandle(int handleId);

        private const int StdOutputHandle = -11;
        private const int StdErrorHandle = -12;
        private const int AttachParentProcess = -1;

        private static void EnsureConsoleForCli()
        {
            try
            {
                // 发布程序是 winexe（双击不弹控制台窗口）；命令行模式下若 stdout/stderr 都未被
                // 重定向，则附加到父进程控制台，让交互式命令行仍能看到输出。
                if (GetStdHandle(StdOutputHandle) == IntPtr.Zero && GetStdHandle(StdErrorHandle) == IntPtr.Zero)
                    AttachConsole(AttachParentProcess);
            }
            catch { }
        }

        private static bool IsTaskPath(string path)
        {
            return !string.IsNullOrEmpty(path) && Regex.IsMatch(path, "^(?:[a-z]:\\\\|\\\\\\\\)[^\"\\r\\n]*$", RegexOptions.IgnoreCase);
        }

        private sealed class DetectCliOptions
        {
            public string ResultPath = "";
            public string PrecheckDir = "";
            public string CodePage = "";
            public string Password = "";
            public bool Verify;
            public bool Encoding;
            public bool Precheck;
            public bool Deep;
        }

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 0 || (args.Length == 1 && (args[0] == "--settings" || args[0] == "--standalone")))
                return LaunchSettings();
            EnsureConsoleForCli();
            var command = args[0];
            var rest = new List<string>();
            var known = new HashSet<string> { "x", "xc", "xto", "xhere", "a", "o", "copy", "preview", "t", "plan", "list", "detect", "info", "watch" };
            if (known.Contains(command))
            {
                for (var i = 1; i < args.Length; i++) rest.Add(args[i]);
            }
            else
            {
                command = "x";
                for (var i = 0; i < args.Length; i++) rest.Add(args[i]);
            }
            if (command == "detect")
                return RunDetect(rest);
            if (command == "x" || command == "xc")
                return RunExtract(rest);
            if (command == "xto")
                return RunXto(rest);
            if (command == "o")
                return RunOpen(rest);
            if (command == "plan")
                return RunPlan(rest);
            if (command == "t")
                return RunCheck(rest);
            if (command == "list")
                return RunList(rest);
            if (command == "a")
                return RunCompress(rest);
            if (command == "copy")
                return RunCopy(rest);
            if (command == "xhere")
            {
                var hereArgs = new List<string> { "--output=source", "--layout=direct" };
                hereArgs.AddRange(rest);
                return RunExtract(hereArgs);
            }
            if (command == "preview")
                return RunPreviewWindow(rest);
            if (command == "watch")
                return RunWatch();
            if (command == "info")
                return RunInfo(rest);
            WriteStderr("SmartZip: ArcFlow CLI 尚未迁移命令：" + command + "\n");
            return 2;
        }

        private static int LaunchSettings()
        {
            var exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            var appDir = Path.GetDirectoryName(exe) ?? "";
            var settings = Path.Combine(appDir, "ArcFlow.Settings.exe");
            if (!File.Exists(settings))
            {
                WriteStderr("ArcFlow: 找不到设置窗口程序：ArcFlow.Settings.exe\n");
                return 2;
            }
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(settings, "--standalone")
                {
                    WorkingDirectory = appDir,
                    UseShellExecute = false
                });
                return 0;
            }
            catch (Exception error)
            {
                WriteStderr("ArcFlow: 启动设置窗口失败：" + error.Message + "\n");
                return 2;
            }
        }

        private static int RunInfo(List<string> args)
        {
            var exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            var dir = Path.GetDirectoryName(exe) ?? "";
            var iniPath = PathUtil.ConfigPath(dir);
            var info = "{\"version\":\"1.0.0\",\"app\":\"ArcFlow\",\"executable\":" + ArchiveDetect.JsonString(exe)
                + ",\"scriptDir\":" + ArchiveDetect.JsonString(dir)
                + ",\"iniPath\":" + ArchiveDetect.JsonString(iniPath)
                + ",\"iniExists\":" + (File.Exists(iniPath) ? "true" : "false")
                + ",\"resultVersion\":1,\"commands\":[\"x\",\"a\",\"copy\",\"t\",\"plan\",\"list\",\"detect\",\"info\",\"watch\"]}";
            WriteStdout(info + "\n");
            return 0;
        }

        private static int RunDetect(List<string> args)
        {
            var opts = new DetectCliOptions();
            var paths = new List<string>();
            var i = 0;
            while (i < args.Count && args[i].StartsWith("--", StringComparison.Ordinal))
            {
                var arg = args[i++];
                if (arg == "--") break;
                var m = Regex.Match(arg, "^--([a-z-]+)=([^\"\\x00-\\x1F]+)$");
                var allowed = new HashSet<string> { "result", "code-page", "password", "verify", "encoding", "precheck", "precheck-dir", "deep" };
                if (!m.Success || !allowed.Contains(m.Groups[1].Value))
                {
                    WriteStderr("SmartZip: 无效的命令参数：" + arg + "\n");
                    return 2;
                }
                var key = m.Groups[1].Value;
                var value = m.Groups[2].Value;
                if (key == "verify" || key == "encoding" || key == "precheck" || key == "deep")
                {
                    value = value.ToLowerInvariant();
                    if (value != "on" && value != "off")
                    {
                        WriteStderr("SmartZip: --" + key + " 可选值：on|off\n");
                        return 2;
                    }
                    if (value == "on")
                    {
                        if (key == "verify") opts.Verify = true;
                        else if (key == "encoding") opts.Encoding = true;
                        else if (key == "precheck") opts.Precheck = true;
                        else opts.Deep = true;
                    }
                }
                else if (key == "result")
                {
                    var parent = Path.GetDirectoryName(value) ?? "";
                    var ext = Path.GetExtension(value).TrimStart('.');
                    if (!IsTaskPath(value) || ext != "json" || !Directory.Exists(parent) || File.Exists(value))
                    {
                        WriteStderr("SmartZip: --result 需要尚不存在的 .json 绝对路径，且父目录须已存在。\n");
                        return 2;
                    }
                    opts.ResultPath = value;
                }
                else if (key == "precheck-dir")
                {
                    if (!IsTaskPath(value) || !Directory.Exists(value))
                    {
                        WriteStderr("SmartZip: --precheck-dir 需要已存在的绝对文件夹路径。\n");
                        return 2;
                    }
                    opts.PrecheckDir = value;
                }
                else if (key == "code-page")
                {
                    int cp;
                    if (!Regex.IsMatch(value, "^[1-9]\\d{0,4}$") || !int.TryParse(value, out cp) || cp > 65535 || IsValidCodePage((uint)cp) == 0)
                    {
                        WriteStderr("SmartZip: --code-page 需要有效的代码页编号，例如 936。\n");
                        return 2;
                    }
                    opts.CodePage = value;
                }
                else if (key == "password")
                {
                    opts.Password = value;
                }
            }
            for (var k = i; k < args.Count; k++) paths.Add(args[k]);
            foreach (var arg in paths)
            {
                if (Regex.IsMatch(arg, "^--[a-z-]+=") && !File.Exists(arg))
                {
                    WriteStderr("SmartZip: 选项应写在文件路径之前：" + arg + "\n");
                    return 2;
                }
            }
            var expanded = new List<string>();
            foreach (var arg in paths)
            {
                if (Directory.Exists(arg))
                {
                    // 与 SmartZip 4.16 `loop files RTrim(i,"\\"), "DF"` 一致：目录自身作为检测项输出失败。
                    expanded.Add(Path.GetFullPath(arg));
                }
                else if (File.Exists(arg))
                {
                    expanded.Add(Path.GetFullPath(arg));
                }
                else
                {
                    WriteStderr("SmartZip: 输入路径不存在：" + arg + "\n");
                    return 2;
                }
            }
            if (expanded.Count == 0)
            {
                WriteStderr("SmartZip: 缺少输入路径或输入路径不存在。\n");
                return 2;
            }
            try
            {
                var configuredExts = LoadConfiguredExts();
                var exePath = System.Reflection.Assembly.GetExecutingAssembly().Location;
                var appDir = Path.GetDirectoryName(exePath) ?? "";
                var config = ConfigService.Open(PathUtil.ConfigPath(appDir), new ConfigOptions(appDir, true, 174)).Snapshot();
                var zipDir = config.ResolvePath("zipDir");
                var sevenZip = Path.Combine(zipDir, "7z.exe");
                var passwords = PasswordSession.Create(config, opts.Password, null);
                var options = new DetectOptions
                {
                    Verify = opts.Verify, Encoding = opts.Encoding, Precheck = opts.Precheck,
                    PrecheckDir = opts.PrecheckDir, Deep = opts.Deep, CodePage = opts.CodePage,
                    ConfiguredExts = configuredExts, Passwords = passwords, SevenZipExe = sevenZip
                };
                var itemJson = new List<string>();
                var okCount = 0;
                var partialCount = 0;
                var uniqueStatus = "";
                foreach (var path in expanded)
                {
                    var item = ArchiveDetect.Detect(path, options);
                    itemJson.Add(ArchiveDetect.ToDetectItemJson(item));
                    if (item.Status == "ok") okCount++;
                    if (item.Status == "partial") partialCount++;
                    if (uniqueStatus == "") uniqueStatus = item.Status;
                    else if (uniqueStatus != item.Status) uniqueStatus = "failed";
                }
                var status = okCount == itemJson.Count ? "ok" : (okCount > 0 || partialCount > 0 ? "partial" : uniqueStatus);
                var report = "{\"version\":1,\"command\":\"detect\",\"status\":" + ArchiveDetect.JsonString(status)
                    + ",\"items\":[" + string.Join(",", itemJson.ToArray()) + "]}";
                WriteStdout(report + "\n");
                if (opts.ResultPath != "")
                {
                    var writeCode = FileIo.WriteResultFileAtomic(opts.ResultPath, report);
                    if (writeCode != 0) return writeCode;
                }
                return status == "ok" ? 0 : 1;
            }
            catch (Exception ex)
            {
                WriteStderr("SmartZip: " + ex.Message + "\n");
                return 1;
            }
        }

        private static bool ValidOutputName(string name)
        {
            return !Regex.IsMatch(name ?? "", "(?i)[<>:\"/\\\\|?*]|[ .]$|^(?:con|prn|aux|nul|conin\\$|conout\\$|com[0-9¹²³]|lpt[0-9¹²³])\\s*(?:\\.|$)");
        }

        private sealed class ExtractCliOptions
        {
            public string ResultPath = "";
            public string OutputDir = "";
            public bool OutputSource;
            public string Layout = "";
            public string FolderName = "";
            public string Password = "";
            public bool FolderOn;
            public bool FolderSet;
            public bool MojibakeSet;
            public bool MojibakeOn = true;
            public string Nested = "";
            public bool CopyToSet;
            public string CopyToDir = "";
            public string CopySource = "";
            public string SourceMode = "";
            public string AsExt = "";
            public string FallbackMode = "";
            public bool RulesOn = true;
            public List<string> Excludes = new List<string>();
            public Dictionary<string, string> RenameExt = new Dictionary<string, string>(StringComparer.Ordinal);
            public List<string> LogOptions = new List<string>();
        }

        private static string BuildListingJson(ArchiveListing listing)
        {
            if (listing == null) return "";
            var sb = new StringBuilder();
            sb.Append("{\"archive\":").Append(ArchiveDetect.JsonString(listing.Archive))
              .Append(",\"readable\":").Append(listing.Readable ? "true" : "false")
              .Append(",\"encrypted\":").Append(listing.Encrypted ? "true" : "false")
              .Append(",\"locked\":").Append(listing.Locked ? "true" : "false")
              .Append(",\"incomplete\":").Append(listing.Incomplete ? "true" : "false")
              .Append(",\"files\":").Append(listing.Files)
              .Append(",\"folders\":").Append(listing.Folders)
              .Append(",\"bytes\":").Append(listing.Bytes)
              .Append(",\"totalEntries\":").Append(listing.TotalEntries)
              .Append(",\"returnedEntries\":").Append(listing.ReturnedEntries)
              .Append(",\"truncated\":").Append(listing.Truncated ? "true" : "false")
              .Append(",\"entries\":[");
            for (var i = 0; i < listing.Entries.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var e = listing.Entries[i];
                sb.Append("{\"path\":").Append(ArchiveDetect.JsonString(e.Path))
                  .Append(",\"folder\":").Append(e.Folder ? "true" : "false")
                  .Append(",\"size\":").Append(e.Size)
                  .Append(",\"time\":").Append(ArchiveDetect.JsonString(e.Time))
                  .Append(",\"encrypted\":").Append(e.Encrypted ? "true" : "false").Append("}");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static int RunList(List<string> args)
        {
            var resultPath = "";
            var password = "";
            var limit = 0;
            var paths = new List<string>();
            var i = 0;
            while (i < args.Count && args[i].StartsWith("--", StringComparison.Ordinal))
            {
                var arg = args[i++];
                if (arg == "--") break;
                var m = Regex.Match(arg, "^--([a-z-]+)=([^\"\\x00-\\x1F]+)$");
                if (!m.Success || (m.Groups[1].Value != "result" && m.Groups[1].Value != "code-page" && m.Groups[1].Value != "password" && m.Groups[1].Value != "limit"))
                {
                    WriteStderr("SmartZip: 无效的命令参数：" + arg + "\n");
                    return 2;
                }
                var key = m.Groups[1].Value;
                var value = m.Groups[2].Value;
                if (key == "result")
                {
                    var parent = Path.GetDirectoryName(value) ?? "";
                    var ext = Path.GetExtension(value).TrimStart('.');
                    if (!IsTaskPath(value) || ext != "json" || !Directory.Exists(parent) || File.Exists(value))
                    {
                        WriteStderr("SmartZip: --result 需要尚不存在的 .json 绝对路径，且父目录须已存在。\n");
                        return 2;
                    }
                    resultPath = value;
                }
                else if (key == "code-page")
                {
                    int cp;
                    if (!Regex.IsMatch(value, "^[1-9]\\d{0,4}$") || !int.TryParse(value, out cp) || cp > 65535 || IsValidCodePage((uint)cp) == 0)
                    {
                        WriteStderr("SmartZip: --code-page 需要有效的代码页编号，例如 936。\n");
                        return 2;
                    }
                }
                else if (key == "limit")
                {
                    int lim;
                    if (!Regex.IsMatch(value, "^\\d{1,7}$") || !int.TryParse(value, out lim) || lim > 1000000)
                    {
                        WriteStderr("SmartZip: --limit 需要 0 到 1000000 的整数（0 表示不限制）。\n");
                        return 2;
                    }
                    limit = lim;
                }
                else if (key == "password") password = value;
            }
            for (var k = i; k < args.Count; k++) paths.Add(args[k]);
            foreach (var arg in paths)
            {
                if (Regex.IsMatch(arg, "^--[a-z-]+=") && !File.Exists(arg))
                {
                    WriteStderr("SmartZip: 选项应写在文件路径之前：" + arg + "\n");
                    return 2;
                }
            }
            var selected = new List<string>();
            foreach (var arg in paths)
            {
                if (File.Exists(arg) || Directory.Exists(arg)) selected.Add(Path.GetFullPath(arg));
                else
                {
                    WriteStderr("SmartZip: 输入路径不存在：" + arg + "\n");
                    return 2;
                }
            }
            if (selected.Count == 0)
            {
                WriteStderr("SmartZip: 缺少输入路径或输入路径不存在。\n");
                return 2;
            }
            try
            {
                var exePath = System.Reflection.Assembly.GetExecutingAssembly().Location;
                var appDir = Path.GetDirectoryName(exePath) ?? "";
                var config = ConfigService.Open(PathUtil.ConfigPath(appDir), new ConfigOptions(appDir, true, 174)).Snapshot();
                var zipDir = config.ResolvePath("zipDir");
                var sevenZip = Path.Combine(zipDir, "7z.exe");
                var passwords = PasswordSession.Create(config, password, null);
                var tasks = new List<string>();
                var okCount = 0;
                var partialCount = 0;
                var uniqueStatus = "";
                var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var path in selected)
                {
                    var vol = ArchiveDetect.GroupInfo(path);
                    var target = vol != null && !string.IsNullOrEmpty(vol.First) ? vol.First : path;
                    if (!seenTargets.Add(target)) continue;
                    var result = ArchiveListService.List(path, passwords, sevenZip, limit);
                    var sb = new StringBuilder();
                    sb.Append("{\"status\":").Append(ArchiveDetect.JsonString(result.Status))
                      .Append(",\"sources\":").Append(JsonStringArray(new List<string> { path }))
                      .Append(",\"outputs\":[],\"localOutputs\":[],\"copies\":[],\"errors\":[");
                    for (var ei = 0; ei < result.Issues.Count; ei++)
                    {
                        if (ei > 0) sb.Append(",");
                        sb.Append("{\"path\":").Append(ArchiveDetect.JsonString(result.Issues[ei].Path))
                          .Append(",\"message\":").Append(ArchiveDetect.JsonString(result.Issues[ei].Message)).Append("}");
                    }
                    sb.Append("],\"skips\":[]");
                    if (result.Listing != null) sb.Append(",\"listing\":").Append(BuildListingJson(result.Listing));
                    sb.Append("}");
                    tasks.Add(sb.ToString());
                    if (result.Status == "ok") okCount++;
                    if (result.Status == "partial") partialCount++;
                    if (uniqueStatus == "") uniqueStatus = result.Status;
                    else if (uniqueStatus != result.Status) uniqueStatus = "failed";
                }
                var status = okCount == tasks.Count ? "ok" : (okCount > 0 || partialCount > 0 ? "partial" : uniqueStatus);
                var report = "{\"version\":1,\"command\":\"list\",\"status\":" + ArchiveDetect.JsonString(status)
                    + ",\"tasks\":[" + string.Join(",", tasks.ToArray()) + "]}";
                WriteStdout(report + "\n");
                if (resultPath != "")
                {
                    var writeCode = FileIo.WriteResultFileAtomic(resultPath, report);
                    if (writeCode != 0) return writeCode;
                }
                return status == "ok" ? 0 : 1;
            }
            catch (Exception ex)
            {
                WriteStderr("SmartZip: " + ex.Message + "\n");
                return 1;
            }
        }

        private static int RunPlan(List<string> args)
        {
            var resultPath = "";
            var paths = new List<string>();
            var i = 0;
            while (i < args.Count && args[i].StartsWith("--", StringComparison.Ordinal))
            {
                var arg = args[i++];
                if (arg == "--") break;
                var m = Regex.Match(arg, "^--([a-z-]+)=([^\"\\x00-\\x1F]+)$");
                if (!m.Success || m.Groups[1].Value != "result")
                {
                    WriteStderr("SmartZip: 无效的命令参数：" + arg + "\n");
                    return 2;
                }
                var value = m.Groups[2].Value;
                var parent = Path.GetDirectoryName(value) ?? "";
                var ext = Path.GetExtension(value).TrimStart('.');
                if (!IsTaskPath(value) || ext != "json" || !Directory.Exists(parent) || File.Exists(value))
                {
                    WriteStderr("SmartZip: --result 需要尚不存在的 .json 绝对路径，且父目录须已存在。\n");
                    return 2;
                }
                resultPath = value;
            }
            for (var k = i; k < args.Count; k++) paths.Add(args[k]);
            foreach (var arg in paths)
            {
                if (Regex.IsMatch(arg, "^--[a-z-]+=") && !File.Exists(arg))
                {
                    WriteStderr("SmartZip: 选项应写在文件路径之前：" + arg + "\n");
                    return 2;
                }
            }
            var selected = new List<string>();
            foreach (var arg in paths)
            {
                if (File.Exists(arg) || Directory.Exists(arg)) selected.Add(Path.GetFullPath(arg));
                else
                {
                    WriteStderr("SmartZip: 输入路径不存在：" + arg + "\n");
                    return 2;
                }
            }
            if (selected.Count == 0)
            {
                WriteStderr("SmartZip: 缺少输入路径或输入路径不存在。\n");
                return 2;
            }
            try
            {
                var groups = ArchiveDetect.BuildVolumeGroups(selected);
                var items = new List<string>();
                var spawnable = 0;
                var blocked = 0;
                foreach (var group in groups)
                {
                    var groupBlocked = !group.FirstExists || group.Missing.Count > 0 || group.Zero.Count > 0;
                    if (!groupBlocked) spawnable++; else blocked++;
                    var sb = new StringBuilder();
                    sb.Append("{\"first\":").Append(ArchiveDetect.JsonString(group.First))
                      .Append(",\"firstExists\":").Append(group.FirstExists ? "true" : "false")
                      .Append(",\"kind\":").Append(ArchiveDetect.JsonString(group.Kind))
                      .Append(",\"selectedCount\":").Append(group.Selected.Count)
                      .Append(",\"volumeCount\":").Append(group.Volumes.Count)
                      .Append(",\"isFirstSelected\":").Append(group.IsFirstSelected ? "true" : "false")
                      .Append(",\"missing\":").Append(JsonStringArray(group.Missing))
                      .Append(",\"zero\":").Append(JsonStringArray(group.Zero))
                      .Append(",\"setBytes\":").Append(group.SetBytes)
                      .Append(",\"expectedTasks\":").Append(groupBlocked ? 0 : 1)
                      .Append("}");
                    items.Add(sb.ToString());
                }
                var text = "{\"selected\":" + selected.Count + ",\"groups\":" + groups.Count
                    + ",\"expectedTasks\":" + spawnable + ",\"blockedGroups\":" + blocked
                    + ",\"items\":[" + string.Join(",", items.ToArray()) + "]}";
                WriteStdout(text + "\n");
                if (resultPath != "")
                {
                    var writeCode = FileIo.WriteResultFileAtomic(resultPath, text);
                    if (writeCode != 0) return writeCode;
                }
                return 0;
            }
            catch (Exception ex)
            {
                WriteStderr("SmartZip: " + ex.Message + "\n");
                return 1;
            }
        }

        private sealed class CompressCliOptions
        {
            public string Format = "";
            public string Level = "";
            public string Password = "";
            public string EncryptHeader = "";
            public string Method = "";
            public string Solid = "";
            public string Threads = "";
            public string Volume = "";
            public string DeleteSource = "";
            public string CustomName = "";
            public string OutputDir = "";
            public string ResultPath = "";
            public List<string> Excludes = new List<string>();
            public List<string> LogOptions = new List<string>();
        }

        private static string UniqueCopyTarget(string path, bool isDir)
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
            var dir = Path.GetDirectoryName(path) ?? "";
            var ext = Path.GetExtension(path);
            var name = Path.GetFileNameWithoutExtension(path);
            if (isDir && ext != "") { name = Path.GetFileName(path); ext = ""; }
            if (isDir || ext == "") ext = isDir ? "" : "";
            var useExt = isDir ? "" : ext;
            for (var i = 1; ; i++)
            {
                var candidate = Path.Combine(dir, name + "_" + i + useExt);
                if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
            }
        }

        private static int RunCopy(List<string> args)
        {
            var resultPath = "";
            var toDir = "";
            var paths = new List<string>();
            var i = 0;
            while (i < args.Count && args[i].StartsWith("--", StringComparison.Ordinal))
            {
                var arg = args[i++];
                if (arg == "--") break;
                var m = Regex.Match(arg, "^--([a-z-]+)=([^\"\\x00-\\x1F]+)$");
                if (!m.Success || (m.Groups[1].Value != "to" && m.Groups[1].Value != "result"))
                {
                    WriteStderr("SmartZip: 无效的命令参数：" + arg + "\n");
                    return 2;
                }
                var key = m.Groups[1].Value;
                var value = m.Groups[2].Value;
                if (key == "to")
                {
                    if (!IsTaskPath(value))
                    {
                        WriteStderr("SmartZip: --to 需要绝对文件夹路径。\n");
                        return 2;
                    }
                    toDir = value;
                }
                else
                {
                    var parent = Path.GetDirectoryName(value) ?? "";
                    var ext = Path.GetExtension(value).TrimStart('.');
                    if (!IsTaskPath(value) || ext != "json" || !Directory.Exists(parent) || File.Exists(value))
                    {
                        WriteStderr("SmartZip: --result 需要尚不存在的 .json 绝对路径，且父目录须已存在。\n");
                        return 2;
                    }
                    resultPath = value;
                }
            }
            if (toDir == "")
            {
                WriteStderr("SmartZip: copy 需要 --to=目标文件夹。\n");
                return 2;
            }
            for (var k = i; k < args.Count; k++) paths.Add(args[k]);
            foreach (var arg in paths)
            {
                if (Regex.IsMatch(arg, "^--[a-z-]+=") && !File.Exists(arg))
                {
                    WriteStderr("SmartZip: 选项应写在文件路径之前：" + arg + "\n");
                    return 2;
                }
            }
            var sources = new List<string>();
            foreach (var arg in paths)
            {
                if (File.Exists(arg) || Directory.Exists(arg)) sources.Add(Path.GetFullPath(arg));
                else
                {
                    WriteStderr("SmartZip: 输入路径不存在：" + arg + "\n");
                    return 2;
                }
            }
            if (sources.Count == 0)
            {
                WriteStderr("SmartZip: 缺少输入路径或输入路径不存在。\n");
                return 2;
            }
            try
            {
                var result = new ExtractionResult
                {
                    TaskId = Guid.NewGuid().ToString().ToUpperInvariant(),
                    StartTime = DateTime.Now,
                    StartQpc = System.Diagnostics.Stopwatch.GetTimestamp(),
                    LogOptions = new List<string> { "--to=" + toDir }
                };
                foreach (var s in sources) result.Sources.Add(s);
                try { if (!Directory.Exists(toDir)) Directory.CreateDirectory(toDir); }
                catch (Exception ex)
                {
                    result.Errors.Add(new ExtractionIssue { Path = toDir, Message = "无法创建复制目标文件夹：" + ex.Message });
                }
                if (result.Errors.Count == 0)
                {
                    foreach (var src in sources)
                    {
                        var name = Path.GetFileName(src.TrimEnd('\\', '/'));
                        if (name == "")
                        {
                            result.Errors.Add(new ExtractionIssue { Path = src, Message = "请指定要复制的文件或文件夹。" });
                            continue;
                        }
                        var isDir = Directory.Exists(src);
                        var dest = Path.Combine(toDir, name);
                        if (File.Exists(dest) || Directory.Exists(dest)) dest = UniqueCopyTarget(dest, isDir);
                        try
                        {
                            if (isDir)
                            {
                                Directory.CreateDirectory(dest);
                                foreach (var dir in Directory.GetDirectories(src, "*", SearchOption.AllDirectories))
                                {
                                    var rel = dir.Substring(src.TrimEnd('\\', '/').Length).TrimStart('\\');
                                    Directory.CreateDirectory(Path.Combine(dest, rel));
                                }
                                foreach (var file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
                                {
                                    var rel = file.Substring(src.TrimEnd('\\', '/').Length).TrimStart('\\');
                                    var target = Path.Combine(dest, rel);
                                    var parent = Path.GetDirectoryName(target);
                                    if (!Directory.Exists(parent)) Directory.CreateDirectory(parent);
                                    File.Copy(file, target, true);
                                }
                            }
                            else
                            {
                                File.Copy(src, dest, false);
                            }
                            result.Copies.Add(new CopyRecord { Source = src, Path = dest });
                            result.Outputs.Add(dest);
                        }
                        catch (Exception ex)
                        {
                            result.Errors.Add(new ExtractionIssue { Path = src, Message = "复制到指定文件夹失败：" + ex.Message });
                        }
                    }
                }
                result.Success = result.Errors.Count == 0;
                result.Status = result.Success ? "ok" : "failed";
                result.ExitCode = result.Success ? 0 : 1;
                result.EndQpc = System.Diagnostics.Stopwatch.GetTimestamp();
                result.DurationMs = result.StartTime == DateTime.MinValue ? 0 : (long)(DateTime.Now - result.StartTime).TotalMilliseconds;
                var exePath = System.Reflection.Assembly.GetExecutingAssembly().Location;
                var appDir = Path.GetDirectoryName(exePath) ?? "";
                try
                {
                    var config = ConfigService.Open(PathUtil.ConfigPath(appDir), new ConfigOptions(appDir, true, 174)).Snapshot();
                    var entry = TaskLogWriter.BuildExtractionEntry(result, result.Sources[0], "copy");
                    TaskLogWriter.AppendEntry(appDir, config.GetInt("logMax", 100), null, entry);
                }
                catch { }
                var status = result.Success ? "ok" : "failed";
                var report = "{\"version\":1,\"command\":\"copy\",\"status\":" + ArchiveDetect.JsonString(status)
                    + ",\"tasks\":[" + BuildExtractTaskJson(result, status) + "]}";
                WriteStdout(report + "\n");
                if (resultPath != "")
                {
                    var writeCode = FileIo.WriteResultFileAtomic(resultPath, report);
                    if (writeCode != 0) return writeCode;
                }
                return status == "ok" ? 0 : 1;
            }
            catch (Exception ex)
            {
                WriteStderr("SmartZip: " + ex.Message + "\n");
                return 1;
            }
        }

        private static int RunOpen(List<string> args)
        {
            var resultPath = "";
            var optionCount = 0;
            while (optionCount < args.Count && args[optionCount].StartsWith("--", StringComparison.Ordinal))
            {
                var arg = args[optionCount];
                if (arg == "--") { optionCount++; break; }
                var m = Regex.Match(arg, "^--([a-z-]+)=([^\"\\x00-\\x1F]+)$");
                if (!m.Success || (m.Groups[1].Value != "result" && m.Groups[1].Value != "notify" && m.Groups[1].Value != "open-folder"))
                {
                    WriteStderr("SmartZip: 无效的命令参数：" + arg + "\n");
                    return 2;
                }
                if (m.Groups[1].Value == "result")
                {
                    var value = m.Groups[2].Value;
                    var parent = Path.GetDirectoryName(value) ?? "";
                    var ext = Path.GetExtension(value).TrimStart('.');
                    if (!IsTaskPath(value) || ext != "json" || !Directory.Exists(parent) || File.Exists(value))
                    {
                        WriteStderr("SmartZip: --result 需要尚不存在的 .json 绝对路径，且父目录须已存在。\n");
                        return 2;
                    }
                    resultPath = value;
                }
                optionCount++;
            }
            var paths = args.Skip(optionCount).ToList();
            foreach (var arg in paths)
            {
                if (Regex.IsMatch(arg, "^--[a-z-]+=") && !File.Exists(arg))
                {
                    WriteStderr("SmartZip: 选项应写在文件路径之前：" + arg + "\n");
                    return 2;
                }
            }
            var selected = new List<string>();
            foreach (var arg in paths)
            {
                if (File.Exists(arg) || Directory.Exists(arg)) selected.Add(Path.GetFullPath(arg));
                else
                {
                    WriteStderr("SmartZip: 输入路径不存在：" + arg + "\n");
                    return 2;
                }
            }
            if (selected.Count == 0)
            {
                WriteStderr("SmartZip: 缺少输入路径或输入路径不存在。\n");
                return 2;
            }
            try
            {
                var exePath = System.Reflection.Assembly.GetExecutingAssembly().Location;
                var appDir = Path.GetDirectoryName(exePath) ?? "";
                var config = ConfigService.Open(PathUtil.ConfigPath(appDir), new ConfigOptions(appDir, true, 174)).Snapshot();
                var zipDir = config.ResolvePath("zipDir");
                if (selected.Count == 1 && File.Exists(selected[0]) && ArchiveDetect.IsArchiveFile(selected[0]))
                {
                    var fm = Path.Combine(zipDir, "7zFM.exe");
                    if (!File.Exists(fm))
                    {
                        WriteStderr("SmartZip: 找不到 7-Zip 文件管理器：" + fm + "\n");
                        return 1;
                    }
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(fm, PathUtil.QuoteArg(selected[0])) { UseShellExecute = false });
                    return 0;
                }
                var sourceDir = Directory.Exists(selected[0])
                    ? (Path.GetDirectoryName(selected[0].TrimEnd('\\', '/')) ?? appDir)
                    : (Path.GetDirectoryName(selected[0]) ?? appDir);
                var compression = CompressionService.Compress(new CompressionRequest
                {
                    Config = config, Format = "zip", OutputDir = sourceDir, CurrentDir = sourceDir,
                    Sources = selected, SevenZipExe = Path.Combine(zipDir, "7z.exe")
                });
                if (resultPath != "")
                {
                    var status = compression.Success ? "ok" : "failed";
                    var report = "{\"version\":1,\"command\":\"o\",\"status\":" + ArchiveDetect.JsonString(status)
                        + ",\"tasks\":[" + BuildExtractTaskJson(compression, status) + "]}";
                    WriteStdout(report + "\n");
                    var writeCode = FileIo.WriteResultFileAtomic(resultPath, report);
                    if (writeCode != 0) return writeCode;
                    return status == "ok" ? 0 : 1;
                }
                return compression.Success ? 0 : 1;
            }
            catch (Exception ex)
            {
                WriteStderr("SmartZip: " + ex.Message + "\n");
                return 1;
            }
        }

        private static int RunXto(List<string> args)
        {
            var optionCount = 0;
            while (optionCount < args.Count && args[optionCount].StartsWith("--", StringComparison.Ordinal))
            {
                var arg = args[optionCount];
                if (arg == "--") { optionCount++; break; }
                if (!Regex.IsMatch(arg, "^--[a-z-]+=([^\"\\x00-\\x1F]+)$"))
                {
                    WriteStderr("SmartZip: 无效的命令参数：" + arg + "\n");
                    return 2;
                }
                optionCount++;
            }
            var paths = args.Skip(optionCount).ToList();
            foreach (var arg in paths)
            {
                if (Regex.IsMatch(arg, "^--[a-z-]+=") && !File.Exists(arg))
                {
                    WriteStderr("SmartZip: 选项应写在文件路径之前：" + arg + "\n");
                    return 2;
                }
            }
            var selected = new List<string>();
            foreach (var arg in paths)
            {
                if (File.Exists(arg) || Directory.Exists(arg)) selected.Add(Path.GetFullPath(arg));
                else
                {
                    WriteStderr("SmartZip: 输入路径不存在：" + arg + "\n");
                    return 2;
                }
            }
            if (selected.Count == 0)
            {
                WriteStderr("SmartZip: 缺少输入路径或输入路径不存在。\n");
                return 2;
            }
            try
            {
                using (var dialog = new System.Windows.Forms.FolderBrowserDialog())
                {
                    dialog.Description = "选择解压到的文件夹";
                    dialog.ShowNewFolderButton = true;
                    dialog.SelectedPath = Path.GetDirectoryName(selected[0]) ?? "";
                    if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return 0;
                    var newArgs = new List<string> { "--output=" + dialog.SelectedPath };
                    newArgs.AddRange(args);
                    return RunExtract(newArgs);
                }
            }
            catch (Exception ex)
            {
                WriteStderr("SmartZip: " + ex.Message + "\n");
                return 1;
            }
        }

        private static int RunPreviewWindow(List<string> args)
        {
            var paths = new List<string>();
            var i = 0;
            while (i < args.Count && args[i].StartsWith("--", StringComparison.Ordinal))
            {
                var arg = args[i++];
                if (arg == "--") break;
                var m = Regex.Match(arg, "^--([a-z-]+)=([^\"\\x00-\\x1F]+)$");
                if (!m.Success || m.Groups[1].Value != "code-page")
                {
                    WriteStderr("SmartZip: 无效的命令参数：" + arg + "\n");
                    return 2;
                }
                int cp;
                if (!Regex.IsMatch(m.Groups[2].Value, "^[1-9]\\d{0,4}$") || !int.TryParse(m.Groups[2].Value, out cp)
                    || cp > 65535 || IsValidCodePage((uint)cp) == 0)
                {
                    WriteStderr("SmartZip: --code-page 需要有效的代码页编号，例如 936。\n");
                    return 2;
                }
            }
            for (var k = i; k < args.Count; k++) paths.Add(args[k]);
            foreach (var arg in paths)
            {
                if (Regex.IsMatch(arg, "^--[a-z-]+=") && !File.Exists(arg))
                {
                    WriteStderr("SmartZip: 选项应写在文件路径之前：" + arg + "\n");
                    return 2;
                }
            }
            var selected = new List<string>();
            foreach (var arg in paths)
            {
                if (File.Exists(arg)) selected.Add(Path.GetFullPath(arg));
                else
                {
                    WriteStderr("SmartZip: 输入路径不存在：" + arg + "\n");
                    return 2;
                }
            }
            if (selected.Count == 0)
            {
                WriteStderr("SmartZip: 缺少输入路径或输入路径不存在。\n");
                return 2;
            }
            try
            {
                var exePath = System.Reflection.Assembly.GetExecutingAssembly().Location;
                var appDir = Path.GetDirectoryName(exePath) ?? "";
                var viewer = Path.Combine(appDir, "ArcFlow.Settings.exe");
                if (!File.Exists(viewer))
                {
                    WriteStderr("SmartZip: 找不到预览窗口程序：ArcFlow.Settings.exe\n");
                    return 1;
                }
                var psi = new System.Diagnostics.ProcessStartInfo(viewer)
                {
                    WorkingDirectory = appDir,
                    UseShellExecute = false
                };
                psi.Arguments = "--preview " + string.Join(" ", selected.Select(p => PathUtil.QuoteArg(p)).ToArray());
                var process = System.Diagnostics.Process.Start(psi);
                if (process != null) process.WaitForExit();
                return 0;
            }
            catch (Exception ex)
            {
                WriteStderr("SmartZip: " + ex.Message + "\n");
                return 1;
            }
        }

        private static int RunWatch()
        {
            try
            {
                var exePath = System.Reflection.Assembly.GetExecutingAssembly().Location;
                var appDir = Path.GetDirectoryName(exePath) ?? "";
                var iniPath = PathUtil.ConfigPath(appDir);
                var config = ConfigService.Open(iniPath, new ConfigOptions(appDir, true, 174)).Snapshot();
                if (!config.GetBool("watchEnabled", false))
                {
                    WriteStderr("SmartZip: 下载监视未启用。\n");
                    return 1;
                }
                var dirs = WatchStateStore.WatchDirsFromConfig(config);
                var hasExisting = false;
                foreach (var dir in dirs)
                    if (Directory.Exists(dir)) { hasExisting = true; break; }
                if (!hasExisting)
                {
                    WriteStderr("SmartZip: 没有可用的监视文件夹。\n");
                    return 1;
                }
                var zipDir = config.ResolvePath("zipDir");
                var sevenZip = Path.Combine(zipDir, "7z.exe");
                using (var host = new WatchServiceHost(config, null, sevenZip))
                {
                    if (!host.Start())
                    {
                        WriteStderr("SmartZip: 未能启动下载监视（已有监视实例在运行或互斥量不可用）。\n");
                        return 1;
                    }
                    RunWatchTray(host, appDir, iniPath, config);
                    host.Stop();
                }
                return 0;
            }
            catch (Exception ex)
            {
                WriteStderr("SmartZip: " + ex.Message + "\n");
                return 1;
            }
        }

        private static void OpenSettingsFromWatch(string appDir)
        {
            try
            {
                var exe = Path.Combine(appDir, "ArcFlow.exe");
                if (!File.Exists(exe)) return;
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "--settings")
                {
                    WorkingDirectory = appDir,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
            }
            catch { }
        }

        private static void RunWatchTray(WatchServiceHost host, string appDir, string iniPath, ConfigSnapshot config)
        {
            var language = config.Get("language") ?? "";
            var english = language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
            Func<string, string, string> T = (zh, en) => english ? en : zh;
            var exePath = System.Reflection.Assembly.GetExecutingAssembly().Location;
            var menu = new System.Windows.Forms.ContextMenuStrip();
            var icon = new System.Windows.Forms.NotifyIcon();
            try
            {
                var openItem = new System.Windows.Forms.ToolStripMenuItem(T("打开 ArcFlow 设置", "Open ArcFlow Settings"));
                openItem.Font = new System.Drawing.Font(openItem.Font, System.Drawing.FontStyle.Bold);
                openItem.Click += (sender, args) => OpenSettingsFromWatch(appDir);
                var pauseItem = new System.Windows.Forms.ToolStripMenuItem(T("暂停监视", "Pause monitoring"));
                Action updateTooltip = () =>
                {
                    try
                    {
                        icon.Text = host.Paused ? T("ArcFlow 下载监视（已暂停）", "ArcFlow download watch (paused)")
                            : T("ArcFlow 下载监视", "ArcFlow download watch");
                    }
                    catch { }
                };
                pauseItem.Click += (sender, args) =>
                {
                    host.SetPaused(!host.Paused);
                    pauseItem.Checked = host.Paused;
                    updateTooltip();
                };
                var scanItem = new System.Windows.Forms.ToolStripMenuItem(T("立即扫描", "Scan now"));
                scanItem.Click += (sender, args) =>
                {
                    if (host.Paused)
                    {
                        host.SetPaused(false);
                        pauseItem.Checked = false;
                        updateTooltip();
                    }
                    host.RequestScan();
                };
                var copyItem = new System.Windows.Forms.ToolStripMenuItem(T("自动复制解压结果", "Auto-copy extracted results"));
                copyItem.Checked = host.AutoCopyEnabled;
                copyItem.Click += (sender, args) =>
                {
                    var target = !copyItem.Checked;
                    try
                    {
                        host.SetAutoCopy(iniPath, appDir, target);
                        copyItem.Checked = target;
                        try
                        {
                            icon.ShowBalloonTip(1500, T("ArcFlow 下载监视", "ArcFlow download watch"),
                                target ? T("已开启自动复制解压结果", "Auto-copying extracted results: on")
                                    : T("已关闭自动复制解压结果", "Auto-copying extracted results: off"),
                                System.Windows.Forms.ToolTipIcon.Info);
                        }
                        catch { }
                    }
                    catch (Exception ex)
                    {
                        try
                        {
                            icon.ShowBalloonTip(2000, T("ArcFlow 下载监视", "ArcFlow download watch"),
                                T("切换自动复制失败：", "Failed to toggle auto-copy: ") + ex.Message,
                                System.Windows.Forms.ToolTipIcon.Warning);
                        }
                        catch { }
                    }
                };
                menu.Opening += (sender, args) =>
                {
                    pauseItem.Checked = host.Paused;
                    copyItem.Checked = host.AutoCopyEnabled;
                };
                var exitItem = new System.Windows.Forms.ToolStripMenuItem(T("退出下载监视", "Exit download watch"));
                exitItem.Click += (sender, args) =>
                {
                    try { icon.Visible = false; } catch { }
                    System.Windows.Forms.Application.Exit();
                };
                menu.Items.Add(openItem);
                menu.Items.Add(pauseItem);
                menu.Items.Add(scanItem);
                menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
                menu.Items.Add(copyItem);
                menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
                menu.Items.Add(exitItem);
                try
                {
                    var iconHandle = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
                    if (iconHandle != null) icon.Icon = iconHandle;
                }
                catch { }
                icon.ContextMenuStrip = menu;
                icon.DoubleClick += (sender, args) => OpenSettingsFromWatch(appDir);
                updateTooltip();
                icon.Visible = true;
                System.Windows.Forms.Application.Run();
            }
            finally
            {
                try { icon.Visible = false; icon.Dispose(); } catch { }
                try { menu.Dispose(); } catch { }
            }
        }

        private static int RunCompress(List<string> args)
        {
            var opts = new CompressCliOptions();
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var paths = new List<string>();
            var allowed = new Dictionary<string, string>
            {
                { "format", "zip|7z|tar" }, { "level", "" }, { "output", "" }, { "name", "" }, { "result", "" },
                { "password", "" }, { "volume", "" }, { "solid", "on|off" }, { "method", "lzma2|zstd|brotli|lz4|lz5" },
                { "threads", "" }, { "delete-source", "on|off" }, { "encrypt-header", "on|off" },
                { "exclude-ext", "" }, { "exclude-name", "" }
            };
            var i = 0;
            while (i < args.Count && args[i].StartsWith("--", StringComparison.Ordinal))
            {
                var arg = args[i++];
                if (arg == "--") break;
                var m = Regex.Match(arg, "^--([a-z-]+)=([^\"\\x00-\\x1F]+)$");
                if (!m.Success || !allowed.ContainsKey(m.Groups[1].Value))
                {
                    WriteStderr("SmartZip: 无效的命令参数：" + arg + "\n");
                    return 2;
                }
                var key = m.Groups[1].Value;
                var value = m.Groups[2].Value;
                var choices = allowed[key];
                if (choices != "")
                {
                    value = value.ToLowerInvariant();
                    if (Array.IndexOf(choices.Split('|'), value) < 0)
                    {
                        WriteStderr("SmartZip: --" + key + " 可选值：" + choices + "\n");
                        return 2;
                    }
                }
                if (key == "output")
                {
                    if (!IsTaskPath(value))
                    {
                        WriteStderr("SmartZip: --output 需要绝对文件夹路径。\n");
                        return 2;
                    }
                    if (!Directory.Exists(value))
                    {
                        WriteStderr("SmartZip: 输出文件夹不存在：" + value + "\n");
                        return 2;
                    }
                    opts.OutputDir = value;
                }
                else if (key == "result")
                {
                    var parent = Path.GetDirectoryName(value) ?? "";
                    var ext = Path.GetExtension(value).TrimStart('.');
                    if (!IsTaskPath(value) || ext != "json" || !Directory.Exists(parent) || File.Exists(value))
                    {
                        WriteStderr("SmartZip: --result 需要尚不存在的 .json 绝对路径，且父目录须已存在。\n");
                        return 2;
                    }
                    opts.ResultPath = value;
                }
                else if (key == "name")
                {
                    if (!ValidOutputName(value))
                    {
                        WriteStderr("SmartZip: --name 需要有效的单个文件名或文件夹名。\n");
                        return 2;
                    }
                    opts.CustomName = value;
                }
                else if (key == "level")
                {
                    if (!Regex.IsMatch(value, "^[0-9]$"))
                    {
                        WriteStderr("SmartZip: --level 需要 0 到 9 的整数。\n");
                        return 2;
                    }
                    opts.Level = value;
                }
                else if (key == "threads")
                {
                    int th;
                    if (!Regex.IsMatch(value, "^\\d{1,2}$") || !int.TryParse(value, out th) || th > 64)
                    {
                        WriteStderr("SmartZip: --threads 需要 0 到 64 的整数。\n");
                        return 2;
                    }
                    opts.Threads = value;
                }
                else if (key == "volume")
                {
                    if (!Regex.IsMatch(value.ToLowerInvariant(), "^\\d{1,6}[bkmg]?$"))
                    {
                        WriteStderr("SmartZip: --volume 需要类似 100m、1g 的大小（可用 b/k/m/g 结尾）。\n");
                        return 2;
                    }
                    opts.Volume = value;
                }
                else if (key == "exclude-ext")
                {
                    var extPattern = "[a-zA-Z0-9_+\\-]{1,24}";
                    var normalized = value.TrimStart('.').ToLowerInvariant();
                    if (!Regex.IsMatch(normalized, "^" + extPattern + "$"))
                    {
                        WriteStderr("SmartZip: 无效的扩展名：" + normalized + "\n");
                        return 2;
                    }
                    opts.Excludes.Add("\"-x!*." + normalized + "\"");
                }
                else if (key == "exclude-name")
                {
                    if (Regex.IsMatch(value, "[*?<>:/\\\\|]"))
                    {
                        WriteStderr("SmartZip: --exclude-name 需要文件名中的普通文字。\n");
                        return 2;
                    }
                    opts.Excludes.Add("\"-x!*" + value + "*\"");
                }
                else if (key == "password") opts.Password = value;
                else if (key == "format") opts.Format = value;
                else if (key == "solid") opts.Solid = value;
                else if (key == "method") opts.Method = value;
                else if (key == "encrypt-header") opts.EncryptHeader = value;
                else if (key == "delete-source") opts.DeleteSource = value;
                values[key] = value;
                if (key != "result" && key != "password")
                    opts.LogOptions.Add("--" + key + "=" + value);
            }
            for (var k = i; k < args.Count; k++) paths.Add(args[k]);
            foreach (var arg in paths)
            {
                if (Regex.IsMatch(arg, "^--[a-z-]+=") && !File.Exists(arg))
                {
                    WriteStderr("SmartZip: 选项应写在文件路径之前：" + arg + "\n");
                    return 2;
                }
            }
            var sources = new List<string>();
            foreach (var arg in paths)
            {
                if (File.Exists(arg) || Directory.Exists(arg)) sources.Add(Path.GetFullPath(arg));
                else if (opts.ResultPath != "")
                {
                    WriteStderr("SmartZip: 输入路径不存在：" + arg + "\n");
                    return 2;
                }
            }
            if (sources.Count == 0)
            {
                WriteStderr("SmartZip: 缺少输入路径或输入路径不存在。\n");
                return 2;
            }
            try
            {
                var exePath = System.Reflection.Assembly.GetExecutingAssembly().Location;
                var appDir = Path.GetDirectoryName(exePath) ?? "";
                var config = ConfigService.Open(PathUtil.ConfigPath(appDir), new ConfigOptions(appDir, true, 174)).Snapshot();
                var zipDir = config.ResolvePath("zipDir");
                var sevenZip = Path.Combine(zipDir, "7z.exe");
                var result = CompressionService.Compress(new CompressionRequest
                {
                    Config = config, Format = opts.Format, Level = opts.Level,
                    Password = opts.Password, EncryptHeader = opts.EncryptHeader,
                    Method = opts.Method, Solid = opts.Solid,
                    Threads = opts.Threads, Volume = opts.Volume,
                    DeleteSource = opts.DeleteSource,
                    CustomName = opts.CustomName, OutputDir = opts.OutputDir,
                    CurrentDir = Environment.CurrentDirectory, Sources = sources, SevenZipExe = sevenZip,
                    ExtraExcludes = new List<string>(opts.Excludes),
                    LogOptions = new List<string>(opts.LogOptions)
                });
                try
                {
                    var displaySource = result.Sources.Count > 0 ? result.Sources[0] : sources[0];
                    var entry = TaskLogWriter.BuildExtractionEntry(result, displaySource, "a");
                    TaskLogWriter.AppendEntry(appDir, config.GetInt("logMax", 100), new TaskLogPaths { SevenZipExe = sevenZip }, entry);
                }
                catch { }
                var status = result.Success ? "ok" : "failed";
                var report = "{\"version\":1,\"command\":\"a\",\"status\":" + ArchiveDetect.JsonString(status)
                    + ",\"tasks\":[" + BuildExtractTaskJson(result, status) + "]}";
                WriteStdout(report + "\n");
                if (opts.ResultPath != "")
                {
                    var writeCode = FileIo.WriteResultFileAtomic(opts.ResultPath, report);
                    if (writeCode != 0) return writeCode;
                }
                return status == "ok" ? 0 : 1;
            }
            catch (Exception ex)
            {
                WriteStderr("SmartZip: " + ex.Message + "\n");
                return 1;
            }
        }

        private static int RunCheck(List<string> args)
        {
            var resultPath = "";
            var password = "";
            var logOptions = new List<string>();
            var paths = new List<string>();
            var i = 0;
            while (i < args.Count && args[i].StartsWith("--", StringComparison.Ordinal))
            {
                var arg = args[i++];
                if (arg == "--") break;
                var m = Regex.Match(arg, "^--([a-z-]+)=([^\"\\x00-\\x1F]+)$");
                if (!m.Success || (m.Groups[1].Value != "result" && m.Groups[1].Value != "notify" && m.Groups[1].Value != "password"))
                {
                    WriteStderr("SmartZip: 无效的命令参数：" + arg + "\n");
                    return 2;
                }
                var key = m.Groups[1].Value;
                var value = m.Groups[2].Value;
                if (key == "notify")
                {
                    value = value.ToLowerInvariant();
                    if (value != "on" && value != "off")
                    {
                        WriteStderr("SmartZip: --notify 可选值：on|off\n");
                        return 2;
                    }
                }
                else if (key == "result")
                {
                    var parent = Path.GetDirectoryName(value) ?? "";
                    var ext = Path.GetExtension(value).TrimStart('.');
                    if (!IsTaskPath(value) || ext != "json" || !Directory.Exists(parent) || File.Exists(value))
                    {
                        WriteStderr("SmartZip: --result 需要尚不存在的 .json 绝对路径，且父目录须已存在。\n");
                        return 2;
                    }
                    resultPath = value;
                }
                else if (key == "password") password = value;
                if (key != "result" && key != "password")
                    logOptions.Add("--" + key + "=" + value);
            }
            for (var k = i; k < args.Count; k++) paths.Add(args[k]);
            foreach (var arg in paths)
            {
                if (Regex.IsMatch(arg, "^--[a-z-]+=") && !File.Exists(arg))
                {
                    WriteStderr("SmartZip: 选项应写在文件路径之前：" + arg + "\n");
                    return 2;
                }
            }
            var selected = new List<string>();
            foreach (var arg in paths)
            {
                if (File.Exists(arg) || Directory.Exists(arg)) selected.Add(Path.GetFullPath(arg));
                else if (resultPath != "")
                {
                    WriteStderr("SmartZip: 输入路径不存在：" + arg + "\n");
                    return 2;
                }
            }
            if (selected.Count == 0)
            {
                WriteStderr("SmartZip: 缺少输入路径或输入路径不存在。\n");
                return 2;
            }
            try
            {
                var exePath = System.Reflection.Assembly.GetExecutingAssembly().Location;
                var appDir = Path.GetDirectoryName(exePath) ?? "";
                var config = ConfigService.Open(PathUtil.ConfigPath(appDir), new ConfigOptions(appDir, true, 174)).Snapshot();
                var zipDir = config.ResolvePath("zipDir");
                var sevenZip = Path.Combine(zipDir, "7z.exe");
                var passwords = PasswordSession.Create(config, password, null);
                var service = new ArchiveCheckService(config, passwords, sevenZip, null);
                var targets = new List<KeyValuePair<string, string>>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in selected)
                {
                    var vol = ArchiveDetect.Volumes(file);
                    var first = vol.First;
                    if (!seen.Add(first)) continue;
                    targets.Add(new KeyValuePair<string, string>(first, file));
                }
                var checks = new List<string>();
                var errors = new List<string>();
                var logSteps = new List<string>();
                var logStartTime = DateTime.Now;
                var logStartQpc = System.Diagnostics.Stopwatch.GetTimestamp();
                var logSw = System.Diagnostics.Stopwatch.StartNew();
                var okCount = 0;
                foreach (var item in targets)
                {
                    var result = service.Check(item.Key);
                    logSteps.Add("检查: " + result.Path);
                    if (!result.Ok && result.Code == -1)
                    {
                        if (result.Reason.StartsWith("缺少分卷：", StringComparison.Ordinal))
                            logSteps.Add("缺少分卷: " + result.Reason.Substring("缺少分卷：".Length));
                        else if (result.Reason.StartsWith("找不到第一卷：", StringComparison.Ordinal))
                            logSteps.Add("缺少: " + result.Reason);
                        else logSteps.Add(result.Reason);
                    }
                    else
                    {
                        logSteps.Add("7-Zip 测试: " + (result.PasswordUsed ? "使用密码库中的密码" : "无密码"));
                        if (result.Ok)
                        {
                            logSteps.Add(result.Volumes > 1 ? "分卷齐全，检查通过: " + result.Volumes + " 卷" : "检查通过");
                            if (!string.IsNullOrEmpty(result.Warning)) logSteps.Add("警告: " + result.Warning);
                        }
                        else logSteps.Add("检查失败: " + result.Reason);
                    }
                    var sb = new StringBuilder();
                    sb.Append("{\"path\":").Append(ArchiveDetect.JsonString(result.Path))
                      .Append(",\"name\":").Append(ArchiveDetect.JsonString(result.Name))
                      .Append(",\"ok\":").Append(result.Ok ? "true" : "false")
                      .Append(",\"reason\":").Append(ArchiveDetect.JsonString(result.Reason))
                      .Append(",\"warning\":").Append(ArchiveDetect.JsonString(result.Warning))
                      .Append(",\"volumes\":").Append(result.Volumes)
                      .Append(",\"size\":").Append(result.Size).Append("}");
                    checks.Add(sb.ToString());
                    if (result.Ok) okCount++;
                    else errors.Add("{\"path\":" + ArchiveDetect.JsonString(result.Path) + ",\"message\":" + ArchiveDetect.JsonString(result.Reason) + "}");
                }
                var taskStatus = okCount == checks.Count ? "ok" : "failed";
                var status = taskStatus;
                logSw.Stop();
                try
                {
                    var logResult = new ExtractionResult
                    {
                        Success = status == "ok", Status = status,
                        TaskId = Guid.NewGuid().ToString().ToUpperInvariant(),
                        StartTime = logStartTime, StartQpc = logStartQpc,
                        EndQpc = System.Diagnostics.Stopwatch.GetTimestamp(), DurationMs = logSw.ElapsedMilliseconds,
                        LogOptions = new List<string>(logOptions)
                    };
                    foreach (var selectedPath in selected) logResult.Sources.Add(selectedPath);
                    foreach (var step in logSteps) logResult.Steps.Add(step);
                    var entry = TaskLogWriter.BuildExtractionEntry(logResult, selected[0], "t");
                    TaskLogWriter.AppendEntry(appDir, config.GetInt("logMax", 100),
                        new TaskLogPaths { SevenZipExe = sevenZip }, entry);
                }
                catch { }
                var task = "{\"status\":" + ArchiveDetect.JsonString(taskStatus)
                    + ",\"sources\":" + JsonStringArray(selected)
                    + ",\"outputs\":[],\"localOutputs\":[],\"copies\":[],\"errors\":[" + string.Join(",", errors.ToArray())
                    + "],\"skips\":[],\"checks\":[" + string.Join(",", checks.ToArray()) + "]}";
                var report = "{\"version\":1,\"command\":\"t\",\"status\":" + ArchiveDetect.JsonString(status)
                    + ",\"tasks\":[" + task + "]}";
                WriteStdout(report + "\n");
                if (resultPath != "")
                {
                    var writeCode = FileIo.WriteResultFileAtomic(resultPath, report);
                    if (writeCode != 0) return writeCode;
                }
                return status == "ok" ? 0 : 1;
            }
            catch (Exception ex)
            {
                WriteStderr("SmartZip: " + ex.Message + "\n");
                return 1;
            }
        }

        private static int RunExtract(List<string> args)
        {
            var opts = new ExtractCliOptions();
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var paths = new List<string>();
            var allowed = new Dictionary<string, string>
            {
                { "nested", "off|single|top|all" }, { "folder", "on|off" }, { "notify", "on|off" },
                { "open-folder", "on|off" }, { "mojibake", "on|off" }, { "source", "keep|delete|delete-if-password" },
                { "copy-source", "keep|delete" }, { "fallback", "none|bsdtar|winrar|both" }, { "rules", "on|off" },
                { "layout", "smart|archive-name|archive-file-name|direct" }, { "folder-name", "" }, { "output", "" },
                { "result", "" }, { "copy-to", "" }, { "code-page", "" }, { "as-ext", "" }, { "rename-ext", "" },
                { "exclude-ext", "" }, { "exclude-name", "" }, { "parallel", "" }, { "precheck", "on|off" }, { "password", "" }
            };
            var i = 0;
            while (i < args.Count && args[i].StartsWith("--", StringComparison.Ordinal))
            {
                var arg = args[i++];
                if (arg == "--") break;
                var m = Regex.Match(arg, "^--([a-z-]+)=([^\"\\x00-\\x1F]+)$");
                if (!m.Success || !allowed.ContainsKey(m.Groups[1].Value))
                {
                    WriteStderr("SmartZip: 无效的命令参数：" + arg + "\n");
                    return 2;
                }
                var key = m.Groups[1].Value;
                var value = m.Groups[2].Value;
                var choices = allowed[key];
                if (choices != "")
                {
                    value = value.ToLowerInvariant();
                    if (Array.IndexOf(choices.Split('|'), value) < 0)
                    {
                        WriteStderr("SmartZip: --" + key + " 可选值：" + choices + "\n");
                        return 2;
                    }
                }
                if (key == "output")
                {
                    if (value == "source" && !opts.OutputSource) { opts.OutputSource = true; }
                    else
                    {
                        if (!IsTaskPath(value))
                        {
                            WriteStderr("SmartZip: --output 需要绝对文件夹路径。\n");
                            return 2;
                        }
                        if (!Directory.Exists(value))
                        {
                            WriteStderr("SmartZip: 输出文件夹不存在：" + value + "\n");
                            return 2;
                        }
                        opts.OutputDir = value;
                    }
                }
                else if (key == "copy-to")
                {
                    if (!(value == "off") && !IsTaskPath(value))
                    {
                        WriteStderr("SmartZip: --copy-to 需要绝对文件夹路径。\n");
                        return 2;
                    }
                    opts.CopyToSet = true;
                    opts.CopyToDir = value;
                }
                else if (key == "copy-source")
                {
                    opts.CopySource = value;
                }
                else if (key == "result")
                {
                    var parent = Path.GetDirectoryName(value) ?? "";
                    var ext = Path.GetExtension(value).TrimStart('.');
                    if (!IsTaskPath(value) || ext != "json" || !Directory.Exists(parent) || File.Exists(value))
                    {
                        WriteStderr("SmartZip: --result 需要尚不存在的 .json 绝对路径，且父目录须已存在。\n");
                        return 2;
                    }
                    opts.ResultPath = value;
                }
                else if (key == "folder-name")
                {
                    if (!ValidOutputName(value))
                    {
                        WriteStderr("SmartZip: --folder-name 需要有效的单个文件名或文件夹名。\n");
                        return 2;
                    }
                    opts.FolderName = value;
                }
                else if (key == "code-page")
                {
                    int cp;
                    if (!Regex.IsMatch(value, "^[1-9]\\d{0,4}$") || !int.TryParse(value, out cp) || cp > 65535 || IsValidCodePage((uint)cp) == 0)
                    {
                        WriteStderr("SmartZip: --code-page 需要有效的代码页编号，例如 936。\n");
                        return 2;
                    }
                }
                else if (key == "as-ext" || key == "exclude-ext")
                {
                    var extPattern = "[a-zA-Z0-9_+\\-]{1,24}";
                    var normalized = value.TrimStart('.').ToLowerInvariant();
                    var valid = key == "as-ext"
                        ? Regex.IsMatch(normalized, "^" + extPattern + "(?:\\." + extPattern + ")?$")
                        : Regex.IsMatch(normalized, "^" + extPattern + "$");
                    if (!valid)
                    {
                        WriteStderr("SmartZip: 无效的扩展名：" + normalized + "\n");
                        return 2;
                    }
                    if (key == "exclude-ext") opts.Excludes.Add("-x!*." + normalized);
                    else opts.AsExt = normalized;
                }
                else if (key == "rename-ext")
                {
                    var extPattern = "[a-zA-Z0-9_+\\-]{1,24}";
                    var rm = Regex.Match(value, "^\\.?(" + extPattern + "):\\.?(" + extPattern + ")$");
                    if (!rm.Success)
                    {
                        WriteStderr("SmartZip: --rename-ext 用法：旧后缀:新后缀。\n");
                        return 2;
                    }
                    opts.RenameExt[rm.Groups[1].Value.ToLowerInvariant()] = rm.Groups[2].Value.ToLowerInvariant();
                }
                else if (key == "exclude-name")
                {
                    if (Regex.IsMatch(value, "[*?<>:/\\\\|]"))
                    {
                        WriteStderr("SmartZip: --exclude-name 需要文件名中的普通文字。\n");
                        return 2;
                    }
                    opts.Excludes.Add("-x!*" + value + "*");
                }
                else if (key == "rules")
                {
                    opts.RulesOn = value == "on";
                }
                else if (key == "parallel")
                {
                    int par;
                    if (!Regex.IsMatch(value, "^\\d{1,2}$") || !int.TryParse(value, out par) || par > 64)
                    {
                        WriteStderr("SmartZip: --parallel 需要 0 到 64 的整数。\n");
                        return 2;
                    }
                }
                else if (key == "folder")
                {
                    opts.FolderSet = true;
                    opts.FolderOn = value == "on";
                }
                else if (key == "mojibake")
                {
                    opts.MojibakeSet = true;
                    opts.MojibakeOn = value == "on";
                }
                else if (key == "nested")
                {
                    opts.Nested = value;
                }
                else if (key == "source")
                {
                    opts.SourceMode = value;
                }
                else if (key == "fallback")
                {
                    opts.FallbackMode = value;
                }
                else if (key == "layout")
                {
                    opts.Layout = value;
                }
                else if (key == "password")
                {
                    opts.Password = value;
                }
                values[key] = value;
                if (key != "result" && key != "password")
                    opts.LogOptions.Add("--" + key + "=" + value);
            }
            for (var k = i; k < args.Count; k++) paths.Add(args[k]);
            foreach (var arg in paths)
            {
                if (Regex.IsMatch(arg, "^--[a-z-]+=") && !File.Exists(arg)) 
                {
                    WriteStderr("SmartZip: 选项应写在文件路径之前：" + arg + "\n");
                    return 2;
                }
            }
            var sources = new List<string>();
            foreach (var arg in paths)
            {
                if (File.Exists(arg)) sources.Add(Path.GetFullPath(arg));
                else
                {
                    WriteStderr("SmartZip: 输入路径不存在：" + arg + "\n");
                    return 2;
                }
            }
            if (sources.Count == 0)
            {
                WriteStderr("SmartZip: 缺少输入路径或输入路径不存在。\n");
                return 2;
            }
            try
            {
                var exePath = System.Reflection.Assembly.GetExecutingAssembly().Location;
                var appDir = Path.GetDirectoryName(exePath) ?? "";
                var config = ConfigService.Open(PathUtil.ConfigPath(appDir), new ConfigOptions(appDir, true, 174)).Snapshot();
                var outputDir = opts.OutputDir;
                if (outputDir == "")
                {
                    var configTarget = config.ResolvePath("targetDir");
                    outputDir = configTarget != "" ? configTarget : (Path.GetDirectoryName(sources[0]) ?? "");
                }
                if (opts.OutputSource) outputDir = Path.GetDirectoryName(sources[0]) ?? "";
                if (!Directory.Exists(outputDir))
                {
                    WriteStderr("SmartZip: 输出文件夹不可用：" + outputDir + "\n");
                    return 2;
                }
                var layout = opts.Layout;
                if (layout == "")
                    layout = (opts.FolderSet ? opts.FolderOn : config.GetBool("extractToSameNameFolder")) ? "archive-name" : "smart";
                var nesting = config.GetBool("nesting", false);
                var nestingMuilt = config.GetBool("nestingMuilt", false);
                if (opts.Nested != "")
                {
                    nesting = opts.Nested == "single" || opts.Nested == "all";
                    nestingMuilt = opts.Nested == "top" || opts.Nested == "all";
                }
                var deleteIntermediate = config.GetBool("delIntermediate", true);
                var copyTo = config.GetBool("copyTo", false);
                var copyToDir = config.ResolvePath("copyToDir");
                var delAfterCopy = config.GetBool("delAfterCopy", false);
                if (opts.CopyToSet)
                {
                    if (opts.CopyToDir == "off") copyTo = false;
                    else { copyTo = true; copyToDir = opts.CopyToDir; }
                }
                if (opts.CopySource != "")
                    delAfterCopy = opts.CopySource == "delete";
                var mojibakeFix = config.GetBool("mojibakeFix", true);
                if (opts.MojibakeSet) mojibakeFix = opts.MojibakeOn;
                var delSource = config.GetBool("delSource", false);
                var delWhenHasPass = config.GetBool("delWhenHasPass", false);
                if (opts.SourceMode != "")
                {
                    delSource = opts.SourceMode == "delete";
                    delWhenHasPass = opts.SourceMode == "delete-if-password";
                }
                var zipDir = config.ResolvePath("zipDir");
                var sevenZip = Path.Combine(zipDir, "7z.exe");
                var tasks = new List<string>();
                var okCount = 0;
                var partialCount = 0;
                var uniqueStatus = "";
                foreach (var source in sources)
                {
                    var result = ExtractionService.Extract(new ExtractionRequest
                    {
                        Config = config, SourcePath = source, OutputDir = outputDir,
                        Layout = layout, FolderName = opts.FolderName, Password = opts.Password,
                        SevenZipExe = sevenZip, Nesting = nesting, NestingMuilt = nestingMuilt,
                        DeleteIntermediate = deleteIntermediate,
                        CopyTo = copyTo, CopyToDir = copyToDir, DelAfterCopy = delAfterCopy,
                        DelSource = delSource, DelWhenHasPass = delWhenHasPass, FallbackMode = opts.FallbackMode,
                        RulesOn = opts.RulesOn, MojibakeFix = mojibakeFix, Excludes = new List<string>(opts.Excludes),
                        RenameExt = new Dictionary<string, string>(opts.RenameExt),
                        LogOptions = new List<string>(opts.LogOptions)
                    });
                    try
                    {
                        var displaySource = result.Sources.Count > 0 ? result.Sources[0] : source;
                        var entry = TaskLogWriter.BuildExtractionEntry(result, displaySource);
                        TaskLogWriter.AppendEntry(appDir, config.GetInt("logMax", 100), new TaskLogPaths { SevenZipExe = sevenZip }, entry);
                    }
                    catch { }
                    var taskStatus = result.Success ? "ok" : "failed";
                    if (taskStatus == "ok") okCount++;
                    tasks.Add(BuildExtractTaskJson(result, taskStatus));
                    if (uniqueStatus == "") uniqueStatus = taskStatus;
                    else if (uniqueStatus != taskStatus) uniqueStatus = "failed";
                }
                var status = okCount == tasks.Count ? "ok" : (okCount > 0 || partialCount > 0 ? "partial" : uniqueStatus);
                var report = "{\"version\":1,\"command\":\"x\",\"status\":" + ArchiveDetect.JsonString(status)
                    + ",\"tasks\":[" + string.Join(",", tasks.ToArray()) + "]}";
                WriteStdout(report + "\n");
                if (opts.ResultPath != "")
                {
                    var writeCode = FileIo.WriteResultFileAtomic(opts.ResultPath, report);
                    if (writeCode != 0) return writeCode;
                }
                return status == "ok" ? 0 : 1;
            }
            catch (Exception ex)
            {
                WriteStderr("SmartZip: " + ex.Message + "\n");
                return 1;
            }
        }

        private static string JsonStringArray(List<string> values)
        {
            var sb = new StringBuilder("[");
            for (var i = 0; i < values.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append(ArchiveDetect.JsonString(values[i]));
            }
            return sb.Append("]").ToString();
        }

        private static string BuildExtractTaskJson(ExtractionResult result, string status)
        {
            var sb = new StringBuilder();
            sb.Append("{\"status\":").Append(ArchiveDetect.JsonString(status))
              .Append(",\"sources\":").Append(JsonStringArray(result.Sources))
              .Append(",\"outputs\":").Append(JsonStringArray(result.Outputs))
              .Append(",\"localOutputs\":").Append(JsonStringArray(result.LocalOutputs))
              .Append(",\"copies\":[");
            for (var ci = 0; ci < result.Copies.Count; ci++)
            {
                if (ci > 0) sb.Append(",");
                sb.Append("{\"source\":").Append(ArchiveDetect.JsonString(result.Copies[ci].Source))
                  .Append(",\"path\":").Append(ArchiveDetect.JsonString(result.Copies[ci].Path)).Append("}");
            }
            sb.Append("],\"errors\":[");
            for (var i = 0; i < result.Errors.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("{\"path\":").Append(ArchiveDetect.JsonString(result.Errors[i].Path))
                  .Append(",\"message\":").Append(ArchiveDetect.JsonString(result.Errors[i].Message)).Append("}");
            }
            sb.Append("],\"skips\":[]}");
            return sb.ToString();
        }

        private static List<string> LoadConfiguredExts()
        {
            try
            {
                var exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                var iniPath = PathUtil.ConfigPath(Path.GetDirectoryName(exe) ?? "");
                if (!File.Exists(iniPath)) return null;
                var doc = IniDocument.Load(iniPath);
                var list = new List<string>();
                for (var i = 1; i <= 64; i++)
                {
                    var v = doc.Get("ext", i.ToString(), "");
                    if (v == "") break;
                    list.Add(v.ToLowerInvariant());
                }
                return list;
            }
            catch { return null; }
        }
    }
}
