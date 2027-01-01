using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using ArcFlow.Core.Config;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Passwords
{
    /// <summary>
    /// 单次任务的密码候选会话（对应 SmartZip PasswordRuntime 的主要候选装配逻辑）。
    /// 状态（候选列表、已用密码）归本对象，不落全局静态字段。
    /// </summary>
    public sealed class PasswordSession
    {
        private readonly List<string> candidates = new List<string>();
        private readonly List<string> primary = new List<string>();
        private readonly List<string> extras = new List<string>();
        private readonly HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        private bool inExtras;
        public ReadOnlyCollection<string> Candidates { get; private set; }
        // 密码库/命令行/上次密码候选（旧版 this.password）；额外密码文件/字典候选（旧版 PassExtraFiles）。
        public ReadOnlyCollection<string> PrimaryCandidates { get; private set; }
        public ReadOnlyCollection<string> ExtraCandidates { get; private set; }
        public SuccessHistory Used { get; private set; }
        public PasswordLibraryData LibraryInfo { get; private set; }
        public string Issue { get; private set; }
        public int CandidateCount { get { return candidates.Count; } }

        public PasswordSession()
        {
            Candidates = candidates.AsReadOnly();
            PrimaryCandidates = primary.AsReadOnly();
            ExtraCandidates = extras.AsReadOnly();
            Used = new SuccessHistory(new List<string>());
            Issue = "";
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

        private bool Include(string value)
        {
            if (string.IsNullOrEmpty(value) || !seen.Add(value)) return false;
            candidates.Add(value);
            if (inExtras) extras.Add(value); else primary.Add(value);
            return true;
        }

        private void IncludeExtraPasswordFiles(ConfigSnapshot config)
        {
            inExtras = true;
            try
            {
                var remaining = 2000000;
                var ini = IniDocument.FromText(config.ConfigPath, config.ToText());
                foreach (var file in PasswordLibrary.PassExtraFiles(ini, config.AppDir))
                {
                    if (remaining <= 0) break;
                    if (string.IsNullOrEmpty(file) || !File.Exists(file)) continue;
                    string text;
                    try { text = TextFile.ReadAuto(file); }
                    catch { continue; }
                    if (PasswordLibrary.PasswordLibraryLooksLikeIni(text))
                    {
                        try
                        {
                            var info = PasswordLibrary.ParsePasswordLibrary(text);
                            foreach (var value in info.Values)
                            {
                                if (remaining <= 0) break;
                                if (Include(value)) remaining--;
                            }
                        }
                        catch { }
                        continue;
                    }
                    var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                    foreach (var raw in lines)
                    {
                        if (remaining <= 0) break;
                        var line = raw;
                        if (line.Length > 0 && line[0] == '\uFEFF') line = line.Substring(1);
                        if (!PasswordLibrary.PasswordIsSane(line)) continue;
                        if (Include(line)) remaining--;
                    }
                }
            }
            catch { }
            finally { inExtras = false; }
        }

        public static PasswordSession Create(ConfigSnapshot config, string commandPassword, VaultCredential credential = null)
        {
            var session = new PasswordSession();
            session.Include(commandPassword);
            if (config == null || !config.GetBool("passProbeEnabled", true)) return session;

            var locked = config.IsVaultProtected();
            if (locked && credential == null)
            {
                session.Issue = "密码库已锁定，无可用密码";
                return session;
            }
            try
            {
                var text = config.ToText();
                var ini = IniDocument.FromText(config.ConfigPath, text);
                var info = !locked && PasswordLibrary.ExternalVaultPath(ini, config.AppDir) != ""
                    ? PasswordLibrary.ReadExternalPasswordLibrary(ini, config.AppDir, credential)
                    : PasswordLibrary.ParsePasswordLibrary(text, credential);
                session.LibraryInfo = info;
                if (info.Status != "ok")
                {
                    session.Issue = "密码库读取失败";
                    return session;
                }
                session.Include(info.LastPass);
                foreach (var value in info.Values) session.Include(value);
                session.IncludeExtraPasswordFiles(config);
            }
            catch (Exception)
            {
                session.Issue = locked ? "密码库已锁定，请重新解锁。" : "密码库读取失败";
            }
            return session;
        }

        public bool Contains(string password)
        {
            return seen.Contains(password ?? "");
        }
    }
}
