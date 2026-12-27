using System;
using System.Collections.Generic;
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
        public readonly List<string> Candidates = new List<string>();
        public readonly List<string> Used = new List<string>();
        public PasswordLibraryData LibraryInfo;
        public string Issue = "";

        public int CandidateCount
        {
            get
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var n = 0;
                foreach (var p in Candidates)
                    if (!string.IsNullOrEmpty(p) && seen.Add(p)) n++;
                return n;
            }
        }

        public static PasswordSession Create(ConfigSnapshot config, string commandPassword, VaultCredential credential = null)
        {
            var session = new PasswordSession();
            if (!string.IsNullOrEmpty(commandPassword)) session.Candidates.Add(commandPassword);
            if (config == null) return session;
            var appDir = config.AppDir;
            var text = config.ToText();
            PasswordLibraryData info = null;
            if (config.IsVaultProtected())
            {
                if (credential != null)
                {
                    try { info = PasswordLibrary.ParsePasswordLibrary(text, credential); }
                    catch (Exception ex) { session.Issue = ex.Message; }
                }
                else
                {
                    session.Issue = "密码库已锁定，无可用密码";
                }
            }
            else
            {
                var rawExternal = PathUtil.TrimPathText(config.Get("vaultPath"));
                if (rawExternal != "")
                {
                    var ini = IniDocument.FromText(config.ConfigPath, text);
                    info = PasswordLibrary.ReadExternalPasswordLibrary(ini, appDir);
                    if (info.Status != "ok") session.Issue = "密码库读取失败";
                }
                else
                {
                    try { info = PasswordLibrary.ParsePasswordLibrary(text); }
                    catch (Exception ex) { session.Issue = ex.Message; }
                }
            }
            session.LibraryInfo = info;
            if (info != null)
            {
                if (!string.IsNullOrEmpty(info.LastPass)) session.Candidates.Add(info.LastPass);
                foreach (var value in info.Values) session.Candidates.Add(value);
            }
            return session;
        }

        public bool Contains(string password)
        {
            return Candidates.Contains(password ?? "");
        }
    }
}
