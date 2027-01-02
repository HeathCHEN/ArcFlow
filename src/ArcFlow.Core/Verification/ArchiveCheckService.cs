using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ArcFlow.Core.Archives;
using ArcFlow.Core.Cache;
using ArcFlow.Core.Config;
using ArcFlow.Core.Execution;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Passwords;

namespace ArcFlow.Core.Verification
{
    public sealed class VerifyInfo
    {
        public bool Ok;
        public int Code = -1;
        public bool Encrypted;
        public bool Incomplete;
        public bool Corrupt;
        public bool Invalid;
        public string Warning = "";
        public string Detail = "";
        public bool PasswordUsed;
        public List<string> Missing = new List<string>();
    }

    public sealed class ArchiveCheckResult
    {
        public string Path = "";
        public string Name = "";
        public bool Ok;
        public string Reason = "";
        public string Warning = "";
        public int Volumes;
        public long Size;
        public bool Encrypted;
        public bool Corrupt;
        public bool Invalid;
        public bool Incomplete;
        public List<string> Missing = new List<string>();
        public int Code = -1;
        public bool PasswordUsed;
    }

    /// <summary>SmartZip 4.16 ArchiveCheck.ahk + ArchiveDetect verify helpers 的迁移。</summary>
    public sealed class ArchiveCheckService
    {
        private readonly SevenZipRunner runner = new SevenZipRunner();
        private readonly PasswordSession passwords;
        private readonly string sevenZipExe;
        private readonly Func<bool> cancel;
        private readonly Util.DebugLog debugLog;
        private readonly ConfigSnapshot config;
        private readonly ProbeCacheStore probeCache;

        public ArchiveCheckService(ConfigSnapshot config, PasswordSession passwords, string sevenZipExe,
            Func<bool> cancel = null, ProbeCacheStore probeCache = null)
        {
            this.config = config;
            this.passwords = passwords;
            this.sevenZipExe = sevenZipExe;
            this.cancel = cancel;
            this.debugLog = new Util.DebugLog(config);
            this.probeCache = probeCache;
        }

        private static bool HasName(List<string> names, string name)
        {
            foreach (var value in names)
                if (string.Equals(value, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public ArchiveCheckResult PrepareVerify(string path, out VolumeSet vol, out string stop)
        {
            vol = ArchiveDetect.GroupInfo(path);
            return Prepare(path, vol, out stop);
        }

        private static ArchiveCheckResult Prepare(string path, VolumeSet vol, out string stop)
        {
            var result = new ArchiveCheckResult
            {
                Path = path, Name = Path.GetFileName(path), Ok = false, Reason = "", Warning = "",
                Volumes = vol.Volumes.Count, Size = ArchiveDetect.SetSize(vol),
                Encrypted = false, Corrupt = false, Invalid = false, Incomplete = false,
                Missing = new List<string>(), Code = -1
            };
            stop = "";
            if (!vol.FirstExists)
            {
                result.Reason = vol.Missing.Count > 0 ? ("缺少分卷：" + ArchiveDetect.JoinNames(vol.Missing))
                    : ("找不到第一卷：" + Path.GetFileName(vol.First));
                stop = "first-missing";
            }
            else if (vol.Missing.Count > 0)
            {
                result.Reason = "缺少分卷：" + ArchiveDetect.JoinNames(vol.Missing);
                stop = "missing";
            }
            else if (vol.Zero.Count > 0)
            {
                var names = vol.Zero.Select(Path.GetFileName).ToList();
                result.Reason = "分卷为空（可能还没下载完整）：" + ArchiveDetect.JoinNames(names);
                stop = "zero";
            }
            else if (!vol.CanProbe)
            {
                result.Reason = vol.Reason;
                stop = "incomplete";
            }
            else if (!ArchiveDetect.IsArchiveFile(vol.First))
            {
                result.Reason = "不是可识别的压缩包（可能不是压缩包、文件头已损坏或还没下载完整）";
                stop = "not-archive";
            }
            if (stop != "" && stop != "not-archive")
            {
                result.Incomplete = true;
                result.Missing = new List<string>(vol.Missing);
            }
            return result;
        }

        public VerifyInfo AnalyzeTestOutput(string text, int code)
        {
            var info = new VerifyInfo { Ok = false, Code = code };
            foreach (var raw in SplitLines(text))
            {
                var line = raw;
                var m = Regex.Match(line, "Missing volume\\s*:\\s*(.+?)\\s*$");
                if (m.Success)
                {
                    var name = m.Groups[1].Value.Trim();
                    if (name != "" && !HasName(info.Missing, name)) info.Missing.Add(name);
                    info.Incomplete = true;
                }
                if (line.IndexOf("Unexpected end of archive", StringComparison.Ordinal) >= 0) info.Incomplete = true;
                if (line.IndexOf("Can not open encrypted archive", StringComparison.Ordinal) >= 0
                    || line.IndexOf("Wrong password", StringComparison.Ordinal) >= 0) info.Encrypted = true;
                if (line.IndexOf("CRC Failed", StringComparison.Ordinal) >= 0
                    || line.IndexOf("Data Error", StringComparison.Ordinal) >= 0
                    || line.IndexOf("Headers Error", StringComparison.Ordinal) >= 0)
                {
                    info.Corrupt = true;
                    if (info.Detail == "") info.Detail = line.Trim();
                }
                if (line.IndexOf("Can not open the file as archive", StringComparison.Ordinal) >= 0
                    || line.IndexOf("Cannot open the file as archive", StringComparison.Ordinal) >= 0
                    || line.IndexOf("Can't open as archive", StringComparison.Ordinal) >= 0) info.Invalid = true;
                if (line.IndexOf("There are data after the end", StringComparison.Ordinal) >= 0)
                    info.Warning = "压缩包末尾有多余数据";
                if (line.IndexOf("Unsupported Method", StringComparison.Ordinal) >= 0)
                    info.Warning = "包含无法校验的压缩方式";
            }
            info.Ok = code == 0 && !info.Encrypted && !info.Incomplete && !info.Corrupt && !info.Invalid;
            if (!info.Ok && code == 1 && !info.Encrypted && !info.Incomplete && !info.Corrupt && !info.Invalid)
            {
                info.Ok = true;
                if (info.Warning == "") info.Warning = "7-Zip 报告 1 个警告";
            }
            return info;
        }

        private static List<string> SplitLines(string text)
        {
            var result = new List<string>();
            text = text ?? "";
            var start = 0;
            for (var i = 0; i <= text.Length; i++)
            {
                if (i == text.Length || text[i] == '\n')
                {
                    var len = i - start;
                    if (len > 0 && text[start + len - 1] == '\r') len--;
                    result.Add(text.Substring(start, len));
                    start = i + 1;
                }
            }
            return result;
        }

        public VerifyInfo RunArchiveTest(string path, string password)
        {
            string stdout, stderr;
            var run = runner.RunCapture(sevenZipExe,
                "t -bsp1 " + Util.PathUtil.QuoteArg("-p" + (password ?? "")) + " " + Util.PathUtil.QuoteArg(path),
                true, out stdout, out stderr, null, cancel);
            debugLog.LogEngine("t -bsp1 " + Util.PathUtil.QuoteArg("-p" + (password ?? "")) + " " + Util.PathUtil.QuoteArg(path),
                (stdout ?? "") + "\n" + (stderr ?? ""), run.ExitCode);
            return AnalyzeTestOutput((stdout ?? "") + "\n" + (stderr ?? ""), run.ExitCode);
        }

        public VerifyInfo TestIntegrity(string path, VolumeSet vol)
        {
            var info = RunArchiveTest(vol.First, "");
            if (!info.Ok && info.Encrypted && passwords != null)
            {
                var request = new PasswordProbeRequest
                {
                    EngineLabel = "7-Zip",
                    SevenZipExe = sevenZipExe,
                    Archive = vol.First,
                    Options = " -bsp1",
                    Primary = passwords.PrimaryCandidates,
                    Extra = passwords.ExtraCandidates,
                    Tail = ExtractionService.DirectoryPasswordCandidates(config, vol.First),
                    Run = SevenZipRunner.RunEngine,
                    Cancel = cancel,
                    MaxThreads = PasswordProbe.ProbeLimit(config, false),
                    Cache = probeCache,
                    UseProbeCache = true
                };
                var probe = PasswordProbe.Run(request);
                if (probe.Password != "")
                {
                    info = RunArchiveTest(vol.First, probe.Password);
                    info.PasswordUsed = true;
                }
                else if (probe.Tried > 0)
                    info.PasswordUsed = true;
            }
            return info;
        }

        public ArchiveCheckResult ApplyVerifyInfo(ArchiveCheckResult result, VolumeSet vol, VerifyInfo info, bool cancelled = false)
        {
            if (info == null) info = new VerifyInfo();
            result.Encrypted = info.Encrypted;
            result.Corrupt = info.Corrupt;
            result.Invalid = info.Invalid;
            result.Incomplete = info.Incomplete;
            result.Warning = info.Warning;
            result.Missing = info.Missing;
            result.Code = info.Code;
            result.PasswordUsed = info.PasswordUsed;
            if (cancelled)
            {
                result.Ok = false;
                result.Code = 255;
                result.Reason = "检查已取消";
                return result;
            }
            if (info.Ok)
            {
                result.Ok = true;
                result.Warning = info.Warning;
                result.Reason = "";
                return result;
            }
            if (info.Missing.Count > 0)
                result.Reason = "缺少分卷：" + ArchiveDetect.JoinNames(info.Missing);
            else if (info.Incomplete)
            {
                if (vol.Volumes.Count > 1)
                    result.Reason = "分卷不完整，可能最后一卷还没下载完：" + Path.GetFileName(vol.Volumes[vol.Volumes.Count - 1]);
                else result.Reason = "压缩包不完整，文件可能还没下载完或已被截断";
            }
            else if (info.Encrypted)
            {
                var locked = passwords != null && !string.IsNullOrEmpty(passwords.Issue) && passwords.Issue.Contains("锁定");
                result.Reason = locked ? "密码库已锁定，无可用密码" : "压缩包已加密，密码库中没有可用密码";
            }
            else if (info.Corrupt)
                result.Reason = info.Detail != "" ? ("压缩包数据损坏（CRC 校验失败）：" + info.Detail) : "压缩包数据损坏（CRC 校验失败）";
            else if (info.Invalid)
                result.Reason = "无法读取压缩包（不是压缩包、格式不支持或文件头损坏）";
            else if (info.Warning != "")
                result.Reason = info.Warning;
            else result.Reason = "检查失败（7-Zip 退出码 " + info.Code + "）";
            return result;
        }

        public ArchiveCheckResult Check(string path)
        {
            return Check(path, ArchiveDetect.GroupInfo(path));
        }

        public ArchiveCheckResult CheckGroup(ArchiveDetect.VolumeGroup group)
        {
            return Check(group.Snapshot.First, group.ToVolumeSet());
        }

        internal ArchiveCheckResult Check(string path, VolumeSet vol)
        {
            string stop;
            var result = Prepare(path, vol, out stop);
            if (stop != "") return result;
            var info = TestIntegrity(path, vol);
            return ApplyVerifyInfo(result, vol, info, cancel != null && cancel());
        }
    }
}
