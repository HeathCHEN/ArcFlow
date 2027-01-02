using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using ArcFlow.Core.Config;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Passwords
{
    /// <summary>
    /// 单次任务的密码候选会话（对应 SmartZip PasswordRuntime 的主要候选装配逻辑）。
    /// 候选顺序与旧版对齐：命令密码 → lastPass → 剪贴板 → 密码库/外部主文件 →
    /// 额外密码文件/字典（旧版编码、前 200 万行）→ 目录名（由提取帧按 addDir2Pass 追加）。
    /// 状态（候选列表、已用密码）归本对象，不落全局静态字段；日志/步骤不暴露明文密码。
    /// </summary>
    public sealed class PasswordSession
    {
        private readonly List<string> candidates = new List<string>();
        private readonly List<string> primary = new List<string>();
        private readonly List<string> extras = new List<string>();
        private readonly List<string> extraFiles = new List<string>();
        private readonly HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> sources = new Dictionary<string, string>(StringComparer.Ordinal);
        private bool inExtras;
        public ReadOnlyCollection<string> Candidates { get; private set; }
        // 密码库/命令行/上次密码/剪贴板候选（旧版 this.password）；额外密码文件/字典候选（旧版 PassExtraFiles）。
        public ReadOnlyCollection<string> PrimaryCandidates { get; private set; }
        public ReadOnlyCollection<string> ExtraCandidates { get; private set; }
        public ReadOnlyCollection<string> DictionaryFiles { get { return extraFiles.AsReadOnly(); } }
        public SuccessHistory Used { get; private set; }
        public PasswordLibraryData LibraryInfo { get; private set; }
        public string Issue { get; private set; }
        public string LibraryStatus { get; private set; }
        public bool VaultProtected { get; private set; }
        public string VaultMode { get; private set; }
        public VaultCredential Credential { get; private set; }
        public string ExternalPath { get; private set; }
        public int CandidateCount { get { return candidates.Count; } }

        public PasswordSession()
        {
            Candidates = candidates.AsReadOnly();
            PrimaryCandidates = primary.AsReadOnly();
            ExtraCandidates = extras.AsReadOnly();
            Used = new SuccessHistory(new List<string>());
            Issue = "";
            LibraryStatus = "not-configured";
            VaultMode = "";
        }

        // Internal Add preserves the original Core caller until it uses RecordSuccess.
        public sealed class SuccessHistory : ReadOnlyCollection<string>
        {
            internal SuccessHistory(List<string> values) : base(values) { }
            internal void Add(string value)
            {
                if (!string.IsNullOrEmpty(value) && !Contains(value)) Items.Add(value);
            }
        }

        public void RecordSuccess(string password)
        {
            Used.Add(password);
        }

        private bool Include(string value, string source = "library")
        {
            if (string.IsNullOrEmpty(value) || !seen.Add(value)) return false;
            candidates.Add(value);
            if (inExtras) extras.Add(value); else primary.Add(value);
            sources[value] = source ?? "";
            return true;
        }

        public static string FormatClipboard(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length >= 100) return "";
            var cleaned = text.Replace("\r", "").Replace("\n", "").Replace("\u2028", "").Replace("\u2029", "");
            return cleaned.Trim();
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr owner);
        [DllImport("user32.dll")]
        private static extern bool CloseClipboard();
        [DllImport("user32.dll")]
        private static extern IntPtr GetClipboardData(uint format);
        [DllImport("user32.dll")]
        private static extern bool IsClipboardFormatAvailable(uint format);
        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalLock(IntPtr handle);
        [DllImport("kernel32.dll")]
        private static extern bool GlobalUnlock(IntPtr handle);

        private const uint CfText = 1;
        private const uint CfUnicodeText = 13;

        public static string ReadClipboardText()
        {
            if (Environment.GetEnvironmentVariable("ARCFLOW_DISABLE_CLIPBOARD") == "1") return "";
            try
            {
                var opened = false;
                for (var i = 0; i < 5 && !opened; i++)
                {
                    opened = OpenClipboard(IntPtr.Zero);
                    if (!opened) System.Threading.Thread.Sleep(20);
                }
                if (!opened) return "";
                try
                {
                    if (IsClipboardFormatAvailable(CfUnicodeText))
                    {
                        var handle = GetClipboardData(CfUnicodeText);
                        if (handle != IntPtr.Zero)
                        {
                            var ptr = GlobalLock(handle);
                            if (ptr != IntPtr.Zero)
                            {
                                try { return Marshal.PtrToStringUni(ptr) ?? ""; }
                                finally { GlobalUnlock(handle); }
                            }
                        }
                    }
                    if (IsClipboardFormatAvailable(CfText))
                    {
                        var handle = GetClipboardData(CfText);
                        if (handle != IntPtr.Zero)
                        {
                            var ptr = GlobalLock(handle);
                            if (ptr != IntPtr.Zero)
                            {
                                try { return Marshal.PtrToStringAnsi(ptr) ?? ""; }
                                finally { GlobalUnlock(handle); }
                            }
                        }
                    }
                }
                finally { CloseClipboard(); }
            }
            catch { }
            return "";
        }

        // 测试注入：隔离测试用空剪贴板/合成剪贴板，避免依赖主机剪贴板内容。
        public static Func<string> ClipboardReader = ReadClipboardText;

        private bool IncludeExtraPasswordFiles(ConfigSnapshot config, IniDocument ini)
        {
            inExtras = true;
            try
            {
                var remainingRaw = PasswordDictionary.DefaultMaxLines;
                var sources = PasswordLibrary.GetPasswordSources(ini, config.AppDir);
                foreach (var file in sources.Extras)
                {
                    if (remainingRaw <= 0) break;
                    if (string.IsNullOrEmpty(file) || !File.Exists(file)) continue;
                    extraFiles.Add(file);
                    if (PasswordDictionary.IsIniFile(file))
                    {
                        try
                        {
                            var info = PasswordLibrary.ParsePasswordLibrary(TextFile.ReadAuto(file));
                            foreach (var value in info.Values)
                            {
                                if (remainingRaw <= 0) break;
                                if (!PasswordLibrary.PasswordIsSane(value)) continue;
                                if (Include(value, "library")) remainingRaw--;
                            }
                        }
                        catch { }
                        continue;
                    }
                    int rawUsed;
                    var lines = PasswordDictionary.ReadCandidates(file, remainingRaw, out rawUsed);
                    remainingRaw -= rawUsed;
                    foreach (var line in lines)
                    {
                        if (!PasswordLibrary.PasswordIsSane(line)) continue;
                        Include(line, "library");
                    }
                }
            }
            catch { }
            finally { inExtras = false; }
            return false;
        }

        public static PasswordSession Create(ConfigSnapshot config, string commandPassword, VaultCredential credential = null)
        {
            var session = new PasswordSession();
            session.Include(commandPassword, "user");
            if (config == null || !config.GetBool("passProbeEnabled", true)) return session;

            var text = config.ToText();
            VaultData vault = null;
            var vaultCorrupt = false;
            try { vault = PasswordVault.Parse(text); }
            catch { vaultCorrupt = true; }
            if (vaultCorrupt)
            {
                if (credential == null && PasswordLibrary.HasVaultSection(text))
                {
                    session.VaultProtected = true;
                    session.Issue = "密码库已锁定，无可用密码";
                    session.LibraryStatus = "locked";
                }
                else
                {
                    session.Issue = "密码库读取失败";
                    session.LibraryStatus = "unreadable";
                }
                return session;
            }
            if (vault != null)
            {
                session.VaultProtected = true;
                session.VaultMode = vault.Mode;
                var resolved = credential;
                if (resolved == null)
                {
                    try { resolved = PasswordVaultAccess.Resolve(config, null); }
                    catch { resolved = null; }
                }
                if (resolved == null || !PasswordVault.Matches(vault, resolved))
                {
                    session.Issue = "密码库已锁定，无可用密码";
                    session.LibraryStatus = "locked";
                    return session;
                }
                session.Credential = resolved;
                try
                {
                    var info = PasswordLibrary.ParsePasswordLibrary(text, resolved);
                    info.Status = "ok";
                    session.LibraryInfo = info;
                    session.LibraryStatus = "ok";
                    session.Include(info.LastPass, "library");
                    session.Include(FormatClipboard(SafeClipboard()), "library");
                    foreach (var value in info.Values) session.Include(value, "library");
                }
                catch (Exception)
                {
                    session.Issue = "密码库读取失败";
                    session.LibraryStatus = "unreadable";
                }
                return session;
            }

            try
            {
                var ini = IniDocument.FromText(config.ConfigPath, text);
                var sources = PasswordLibrary.GetPasswordSources(ini, config.AppDir);
                PasswordLibraryData info;
                if (sources.Primary != "")
                {
                    session.ExternalPath = sources.Primary;
                    info = PasswordLibrary.ReadExternalPasswordLibrary(ini, config.AppDir, credential);
                    session.LibraryStatus = info.Status;
                    if (info.Status != "ok" && info.Status != "empty")
                    {
                        session.LibraryInfo = info;
                        session.Issue = "密码库读取失败";
                        // 主文件失败时仍继续尝试额外文件，避免单个路径错误挡住可用字典。
                        session.Include(info.LastPass, "library");
                        session.Include(FormatClipboard(SafeClipboard()), "library");
                        session.IncludeExtraPasswordFiles(config, ini);
                        return session;
                    }
                }
                else
                {
                    info = PasswordLibrary.ParsePasswordLibrary(text, credential);
                    info.Status = "ok";
                    session.LibraryStatus = "ok";
                }
                session.LibraryInfo = info;
                session.Include(info.LastPass, "library");
                session.Include(FormatClipboard(SafeClipboard()), "library");
                foreach (var value in info.Values) session.Include(value, "library");
                session.IncludeExtraPasswordFiles(config, ini);
            }
            catch (Exception)
            {
                session.Issue = "密码库读取失败";
                session.LibraryStatus = "unreadable";
            }
            return session;
        }

        private static string SafeClipboard()
        {
            try { return ClipboardReader != null ? ClipboardReader() ?? "" : ""; }
            catch { return ""; }
        }

        public bool Contains(string password)
        {
            return seen.Contains(password ?? "");
        }

        // 候选来源（library/user）：只包含类别代码，不写入日志或配置。
        public string SourceOf(string password)
        {
            string source;
            return password != null && sources.TryGetValue(password, out source) ? source : "";
        }
    }
}
