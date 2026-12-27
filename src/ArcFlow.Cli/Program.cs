using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Config;
using ArcFlow.Core.Util;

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

        private static bool IsTaskPath(string path)
        {
            return !string.IsNullOrEmpty(path) && Regex.IsMatch(path, "^(?:[a-z]:\\\\|\\\\\\\\)[^\"\\r\\n]*$", RegexOptions.IgnoreCase);
        }

        private sealed class DetectCliOptions
        {
            public string ResultPath = "";
            public string PrecheckDir = "";
            public string CodePage = "";
            public bool Verify;
            public bool Encoding;
            public bool Precheck;
            public bool Deep;
        }

        private static int Main(string[] args)
        {
            if (args.Length == 0)
            {
                WriteStderr("SmartZip: 缺少输入路径。用法：SmartZip.exe xc [选项] <文件路径>\n");
                return 2;
            }
            var command = args[0];
            var rest = new List<string>();
            for (var i = 1; i < args.Length; i++) rest.Add(args[i]);
            if (command == "detect")
                return RunDetect(rest);
            if (command == "info")
                return RunInfo(rest);
            WriteStderr("SmartZip: ArcFlow CLI 尚未迁移命令：" + command + "\n");
            return 2;
        }

        private static int RunInfo(List<string> args)
        {
            var exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            var dir = Path.GetDirectoryName(exe) ?? "";
            var info = "{\"version\":\"1.0.0\",\"app\":\"ArcFlow\",\"executable\":" + ArchiveDetect.JsonString(exe)
                + ",\"scriptDir\":" + ArchiveDetect.JsonString(dir)
                + ",\"iniPath\":" + ArchiveDetect.JsonString(Path.Combine(dir, "ArcFlow.ini"))
                + ",\"iniExists\":" + (File.Exists(Path.Combine(dir, "ArcFlow.ini")) ? "true" : "false")
                + ",\"resultVersion\":1,\"commands\":[\"detect\",\"info\"]}";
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
                var options = new DetectOptions
                {
                    Verify = opts.Verify, Encoding = opts.Encoding, Precheck = opts.Precheck,
                    PrecheckDir = opts.PrecheckDir, Deep = opts.Deep, CodePage = opts.CodePage,
                    ConfiguredExts = configuredExts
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

        private static List<string> LoadConfiguredExts()
        {
            try
            {
                var exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                var iniPath = Path.Combine(Path.GetDirectoryName(exe) ?? "", "SmartZip.ini");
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
