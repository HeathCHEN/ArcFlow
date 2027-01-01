using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Passwords
{
    public sealed class ExternalVaultProbeResult
    {
        public string Status = "missing";
        public string Text = "";
        public int Attempts;
    }

    /// <summary>
    /// 旧版 PasswordVault.ExternalProbe/SourceSnapshot 的迁移：
    /// - 本地文件限次读取；
    /// - UNC/映射网络盘通过同程序 --sz-vault-probe 只读子进程探测并限时结束，避免设置页被 SMB 阻塞；
    /// - 结果做短时缓存（本地按大小/修改时间校验，网络按 1s/3s TTL）。
    /// 超时/失败不会传出密码内容，也不会把未配置当成读取失败。
    /// </summary>
    public static class PasswordExternalProbe
    {
        public static int DefaultTimeoutMs = 2500;
        private const int RetryDelayMs = 120;

        private sealed class CachedProbe
        {
            public string Path = "";
            public string Signature = "";
            public long At;
            public long AgeMs;
            public ExternalVaultProbeResult Result;
        }

        private static readonly object CacheGate = new object();
        private static CachedProbe cache;

        // 测试注入：模拟网络读取阻塞/超时；正常运行时为 null。
        public static Func<string, string> ReadOverride;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetDriveTypeW(string rootPathName);

        public static bool IsNetworkPath(string path)
        {
            path = path ?? "";
            if (path.StartsWith("\\\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
                return true;
            if (path.Length >= 2 && path[1] == ':' && (path[2] == '\\' || path[2] == '/'))
            {
                try { return GetDriveTypeW(path.Substring(0, 2) + "\\") == 4; }
                catch { return false; }
            }
            return false;
        }

        public static void ClearCache()
        {
            lock (CacheGate) cache = null;
        }

        public static string ClassifyText(string text, bool exists)
        {
            if (!exists) return "missing";
            if (text == null) return "unreadable";
            if (text.Trim(' ', '\t', '\r', '\n').Length != 0) return "ok";
            return "empty";
        }

        public static string ClassifyText(string text, long length, bool exists)
        {
            if (!exists) return "missing";
            if (text == null) return "unreadable";
            if (text.Trim(' ', '\t', '\r', '\n').Length != 0) return "ok";
            if (text.Length != 0 || length == 0) return "empty";
            return "unreadable";
        }

        public static ExternalVaultProbeResult Probe(string path, string appDir, int timeoutMs = 0, bool force = false)
        {
            path = PathUtil.TrimPathText(path ?? "");
            if (path.Length == 0)
                return new ExternalVaultProbeResult { Status = "missing", Text = "", Attempts = 0 };
            if (timeoutMs <= 0) timeoutMs = DefaultTimeoutMs;
            var network = ReadOverride != null || IsNetworkPath(path);
            var signature = network ? "" : LocalSignature(path);
            ExternalVaultProbeResult cached;
            if (!force && TryCache(path, signature, out cached)) return cached;

            ExternalVaultProbeResult result;
            if (ReadOverride != null)
                result = ProbeWithReader(path, timeoutMs, ReadOverride, network);
            else if (network)
                result = ProbeNetwork(path, appDir, timeoutMs);
            else
                result = ProbeLocal(path);
            StoreCache(path, signature, result);
            return result;
        }

        public static ExternalVaultProbeResult ProbeLocal(string path)
        {
            string last = "missing";
            var attempts = 0;
            for (var i = 0; i < 2; i++)
            {
                attempts = i + 1;
                if (!File.Exists(path))
                {
                    last = "missing";
                    break;
                }
                try
                {
                    var text = TextFile.ReadAuto(path);
                    var length = new FileInfo(path).Length;
                    var status = ClassifyText(text, length, true);
                    if (status == "ok" || status == "empty")
                        return new ExternalVaultProbeResult { Status = status, Text = status == "ok" ? text : "", Attempts = attempts };
                    last = status;
                }
                catch
                {
                    last = "unreadable";
                }
                if (i == 0) Thread.Sleep(RetryDelayMs);
            }
            return new ExternalVaultProbeResult { Status = last, Text = "", Attempts = attempts };
        }

        private static ExternalVaultProbeResult ProbeWithReader(string path, int timeoutMs, Func<string, string> reader, bool retry)
        {
            var attempts = 0;
            var last = "unreadable";
            var times = retry ? 2 : 1;
            for (var i = 0; i < times; i++)
            {
                attempts = i + 1;
                bool timedOut;
                var text = BoundedRead(path, timeoutMs, reader, out timedOut);
                if (timedOut)
                {
                    last = "timeout";
                    if (i + 1 < times) Thread.Sleep(RetryDelayMs);
                    continue;
                }
                if (!File.Exists(path)) return new ExternalVaultProbeResult { Status = "missing", Text = "", Attempts = attempts };
                var status = ClassifyText(text, File.Exists(path) ? new FileInfo(path).Length : 0, true);
                if (status == "ok") return new ExternalVaultProbeResult { Status = "ok", Text = text ?? "", Attempts = attempts };
                if (status == "empty") return new ExternalVaultProbeResult { Status = "empty", Text = "", Attempts = attempts };
                last = status;
                if (i + 1 < times) Thread.Sleep(RetryDelayMs);
            }
            return new ExternalVaultProbeResult { Status = last, Text = "", Attempts = attempts };
        }

        private static string BoundedRead(string path, int timeoutMs, Func<string, string> reader, out bool timedOut)
        {
            timedOut = false;
            string text = null;
            var done = new ManualResetEventSlim(false);
            var thread = new Thread(() =>
            {
                try { text = reader(path); }
                catch { text = null; }
                finally { try { done.Set(); } catch { } }
            }) { IsBackground = true, Name = "ArcFlow vault probe" };
            thread.Start();
            if (!done.Wait(timeoutMs))
            {
                timedOut = true;
                return "";
            }
            return text;
        }

        private static ExternalVaultProbeResult ProbeNetwork(string path, string appDir, int timeoutMs)
        {
            var exe = Path.Combine(appDir ?? "", "ArcFlow.exe");
            if (File.Exists(exe))
            {
                var attempts = 0;
                var last = "unreadable";
                for (var i = 0; i < 2; i++)
                {
                    attempts = i + 1;
                    string status = null;
                    try { status = ProbeNetworkProcess(exe, appDir, path, timeoutMs); }
                    catch { status = "unreadable"; }
                    if (status == "timeout" || status == "unreadable" || status == "missing")
                    {
                        last = status;
                        if (i == 0) Thread.Sleep(RetryDelayMs);
                        continue;
                    }
                    if (status == "empty")
                        return new ExternalVaultProbeResult { Status = "empty", Text = "", Attempts = attempts };
                    if (status == "ok")
                    {
                        try
                        {
                            var text = TextFile.ReadAuto(path);
                            var real = ClassifyText(text, File.Exists(path) ? new FileInfo(path).Length : 0, true);
                            if (real == "ok") return new ExternalVaultProbeResult { Status = "ok", Text = text, Attempts = attempts };
                            if (real == "empty") return new ExternalVaultProbeResult { Status = "empty", Text = "", Attempts = attempts };
                            last = real;
                        }
                        catch { last = "unreadable"; }
                    }
                    if (i == 0) Thread.Sleep(RetryDelayMs);
                }
                return new ExternalVaultProbeResult { Status = last, Text = "", Attempts = attempts };
            }
            // 找不到同程序时退化为受限线程读，仍然不让调用方无限阻塞。
            var result = ProbeWithReader(path, timeoutMs, p => TextFile.ReadAuto(p), true);
            if (result.Status == "ok" || result.Status == "empty") return result;
            return result;
        }

        private static string ProbeNetworkProcess(string exe, string appDir, string path, int timeoutMs)
        {
            var outFile = Path.Combine(Path.GetTempPath(),
                "ArcFlow-vault-probe-" + Process.GetCurrentProcess().Id + "-" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                var args = "--sz-vault-probe " + PathUtil.QuoteArg("--sz-vault-path=" + path) + " "
                    + PathUtil.QuoteArg("--sz-vault-probe-out=" + outFile);
                using (var process = Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = args,
                    WorkingDirectory = appDir ?? "",
                    UseShellExecute = false,
                    CreateNoWindow = true
                }))
                {
                    if (process == null) return "unreadable";
                    if (!process.WaitForExit(timeoutMs))
                    {
                        try { if (File.Exists(outFile)) { var early = File.ReadAllText(outFile, Encoding.UTF8).Trim(); if (early != "") return early; } }
                        catch { }
                        try { process.Kill(); } catch { }
                        try { process.WaitForExit(1000); } catch { }
                        return "timeout";
                    }
                }
                if (!File.Exists(outFile)) return "unreadable";
                var status = File.ReadAllText(outFile, Encoding.UTF8).Trim();
                return status == "" ? "unreadable" : status;
            }
            catch { return "unreadable"; }
            finally
            {
                try { if (File.Exists(outFile)) File.Delete(outFile); } catch { }
            }
        }

        public static string ReadStatusForChild(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "missing";
                var text = TextFile.ReadAuto(path);
                var length = new FileInfo(path).Length;
                return ClassifyText(text, length, true);
            }
            catch { return "unreadable"; }
        }

        private static string LocalSignature(string path)
        {
            try
            {
                if (!File.Exists(path)) return "missing";
                var info = new FileInfo(path);
                return "f:" + info.Length + ":" + info.LastWriteTimeUtc.Ticks;
            }
            catch { return "unknown"; }
        }

        private static bool TryCache(string path, string signature, out ExternalVaultProbeResult result)
        {
            result = null;
            lock (CacheGate)
            {
                if (cache == null || cache.Path != path || cache.Signature != signature) return false;
                var age = (Environment.TickCount & 0x7FFFFFFF) - cache.At;
                if (age < 0 || age >= cache.AgeMs) return false;
                result = Clone(cache.Result);
                return true;
            }
        }

        private static void StoreCache(string path, string signature, ExternalVaultProbeResult result)
        {
            if (result == null) return;
            lock (CacheGate)
            {
                cache = new CachedProbe
                {
                    Path = path,
                    Signature = signature,
                    At = Environment.TickCount & 0x7FFFFFFF,
                    AgeMs = result.Status == "ok" ? 1000 : 3000,
                    Result = Clone(result)
                };
            }
        }

        private static ExternalVaultProbeResult Clone(ExternalVaultProbeResult value)
        {
            return new ExternalVaultProbeResult
            {
                Status = value.Status, Text = value.Text, Attempts = value.Attempts
            };
        }
    }
}
