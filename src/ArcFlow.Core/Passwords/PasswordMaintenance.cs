using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ArcFlow.Core.Config;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Passwords
{
    /// <summary>
    /// 成功后运行期密码库维护（旧版 PasswordRuntime AddPass/SaveUsedPassword/
    /// MaintainPasswords/StoreSortedPasswords 的迁移）：
    /// - autoAddPass 把成功密码写回内置/保护/外部主密码库；
    /// - dynamicPassSort 累加使用次数并按次数稳定排序；
    /// - autoRemovePass 在排序后裁剪到上限（最多 2000 条）；
    /// - 外部库安全原子写并回写本机 [passwordMeta]；外部只读/写入失败不影响已完成任务；
    /// - 保护库未解锁时不写回；所有失败信息不含明文密码。
    /// </summary>
    public sealed class PasswordMaintenance
    {
        public const int MaxEntries = 2000;
        private readonly ConfigSnapshot config;
        private readonly PasswordSession session;
        private readonly string iniPath;
        private readonly string appDir;
        private readonly Action saved;
        public string LastWarning { get; private set; }

        private PasswordMaintenance(ConfigSnapshot config, PasswordSession session, Action saved)
        {
            this.config = config;
            this.session = session;
            iniPath = config != null ? (config.ConfigPath ?? "") : "";
            appDir = config != null ? (config.AppDir ?? "") : "";
            this.saved = saved;
            LastWarning = "";
        }

        public static PasswordMaintenance For(ConfigSnapshot config, PasswordSession session, Action saved = null)
        {
            return new PasswordMaintenance(config, session, saved);
        }

        private bool Protected
        {
            get { return session != null && session.VaultProtected; }
        }

        private bool CanWrite
        {
            get
            {
                if (config == null || session == null || iniPath.Length == 0) return false;
                if (Protected && session.Credential == null) return false;
                return true;
            }
        }

        private bool AutoAdd { get { return config.GetBool("autoAddPass", false); } }
        private bool DynamicSort { get { return config.GetBool("dynamicPassSort", false); } }
        private int AutoRemove
        {
            get
            {
                var value = config.GetInt("autoRemovePass", 0);
                return value > 0 ? Math.Min(value, MaxEntries) : 0;
            }
        }

        public void RecordSuccess(string password, string source)
        {
            if (!CanWrite || string.IsNullOrEmpty(password)) return;
            if (!PasswordLibrary.PasswordIsSane(password) || password.IndexOf('\r') >= 0 || password.IndexOf('\n') >= 0)
                return;
            try
            {
                if (DynamicSort || AutoAdd || Protected)
                {
                    if (UpdateLibrary(info =>
                    {
                        var changed = false;
                        var index = info.Values.IndexOf(password);
                        if (index >= 0)
                        {
                            if (DynamicSort)
                            {
                                while (info.Counts.Count <= index) info.Counts.Add(0);
                                info.Counts[index] = info.Counts[index] + 1;
                                changed = true;
                            }
                        }
                        else if (AutoAdd && info.Values.Count < MaxEntries)
                        {
                            info.Values.Add(password);
                            info.Counts.Add(DynamicSort ? 1 : 0);
                            changed = true;
                        }
                        if (info.LastPass != password)
                        {
                            info.LastPass = password;
                            changed = true;
                        }
                        return changed;
                    })) NotifySaved();
                }
                else
                {
                    if (UpdateLastPass(password)) NotifySaved();
                }
            }
            catch (Exception ex)
            {
                if (LastWarning == "")
                    LastWarning = "密码库回写失败：" + (ex.Message ?? "");
            }
        }

        public void Finish()
        {
            if (!CanWrite) return;
            try
            {
                if (!DynamicSort && AutoRemove <= 0) return;
                if (UpdateLibrary(info =>
                {
                    var changed = false;
                    if (DynamicSort && info.Values.Count > 1)
                    {
                        var order = new List<int>();
                        for (var i = 0; i < info.Values.Count; i++) order.Add(i);
                        var sorted = StableSort(order, info);
                        for (var i = 0; i < sorted.Count; i++)
                        {
                            if (sorted[i] != i) { changed = true; break; }
                        }
                        if (changed)
                        {
                            var values = new List<string>();
                            var counts = new List<long>();
                            foreach (var index in sorted)
                            {
                                values.Add(info.Values[index]);
                                counts.Add(index < info.Counts.Count ? info.Counts[index] : 0);
                            }
                            info.Values = values;
                            info.Counts = counts;
                        }
                    }
                    if (AutoRemove > 0 && (DynamicSort || AutoAdd) && info.Values.Count > AutoRemove)
                    {
                        info.Values.RemoveRange(AutoRemove, info.Values.Count - AutoRemove);
                        if (info.Counts.Count > AutoRemove)
                            info.Counts.RemoveRange(AutoRemove, info.Counts.Count - AutoRemove);
                        changed = true;
                    }
                    return changed;
                })) NotifySaved();
            }
            catch (Exception ex)
            {
                if (LastWarning == "")
                    LastWarning = "密码库整理失败：" + (ex.Message ?? "");
            }
        }

        private static List<int> StableSort(List<int> order, PasswordLibraryData info)
        {
            if (order.Count <= 1) return order;
            var mid = order.Count / 2;
            var left = StableSort(order.GetRange(0, mid), info);
            var right = StableSort(order.GetRange(mid, order.Count - mid), info);
            var result = new List<int>(order.Count);
            var i = 0;
            var j = 0;
            while (i < left.Count && j < right.Count)
            {
                var li = left[i];
                var ri = right[j];
                var lc = li < info.Counts.Count ? info.Counts[li] : 0;
                var rc = ri < info.Counts.Count ? info.Counts[ri] : 0;
                if (lc >= rc) { result.Add(li); i++; }
                else { result.Add(ri); j++; }
            }
            while (i < left.Count) result.Add(left[i++]);
            while (j < right.Count) result.Add(right[j++]);
            return result;
        }

        private void NotifySaved()
        {
            var handler = saved;
            if (handler == null) return;
            try { handler(); }
            catch { }
        }

        private bool UpdateLastPass(string password)
        {
            var wrote = false;
            ConfigFileLock.WithLock(iniPath, () =>
            {
                var original = IniDocument.ReadTextLocked(iniPath, !File.Exists(iniPath));
                if (original == "" && File.Exists(iniPath) && new FileInfo(iniPath).Length > 3)
                    throw new InvalidOperationException("无法读取配置文件，请稍后重试。");
                var doc = IniDocument.FromText(iniPath, original);
                if (doc.Get("temp", "lastPass") == password) return;
                doc.Set("temp", "lastPass", password);
                FileIo.WriteTextAtomic(iniPath, doc.ToText());
                wrote = true;
            });
            return wrote;
        }

        private bool UpdateLibrary(Func<PasswordLibraryData, bool> mutate)
        {
            var iniText = ReadIniText();
            var ini = IniDocument.FromText(iniPath, iniText);
            var sources = PasswordLibrary.GetPasswordSources(ini, appDir);
            if (Protected || sources.Primary == "")
            {
                return UpdateInternal(mutate, iniText);
            }
            var primary = sources.Primary;
            var changed = false;
            PasswordLibraryData updatedInfo = null;
            ConfigFileLock.WithLock(primary, () =>
            {
                if (!File.Exists(primary)) throw new IOException("外部密码库文件不存在。");
                var original = IniDocument.ReadTextLocked(primary, false);
                PasswordExternalProbe.ClearCache();
                var info = PasswordLibrary.ReadExternalPasswordLibrary(ini, appDir, session.Credential,
                    "ok", original, 1);
                changed = mutate(info);
                if (!changed) return;
                PasswordLibrary.WriteExternalPasswordFile(primary, info);
                updatedInfo = info;
            });
            if (changed)
            {
                PasswordLibrary.WriteExternalPasswordMetadata(iniPath, updatedInfo);
                PasswordExternalProbe.ClearCache();
            }
            return changed;
        }

        private bool UpdateInternal(Func<PasswordLibraryData, bool> mutate, string fallbackIniText)
        {
            if (!File.Exists(iniPath))
            {
                var info = PasswordLibrary.ParsePasswordLibrary(fallbackIniText, session.Credential);
                if (mutate(info))
                {
                    info.SourceRevision = null;
                    PasswordLibraryStore.WriteToIni(iniPath, info, session.Credential);
                    return true;
                }
                return false;
            }
            var wrote = false;
            ConfigFileLock.WithLock(iniPath, () =>
            {
                var original = IniDocument.ReadTextLocked(iniPath, true);
                var vault = PasswordVault.Parse(original);
                if (vault != null && !PasswordVault.Matches(vault, session.Credential))
                    throw new InvalidOperationException("密码库保护已更改，请重新解锁。");
                if (vault == null && PasswordLibrary.HasVaultSection(original))
                    throw new InvalidOperationException("密码库保护格式已损坏，未写入。");
                var info = PasswordLibrary.ParsePasswordLibrary(original, session.Credential);
                if (!mutate(info)) return;
                PasswordLibraryStore.WriteLocked(iniPath, original, info, session.Credential, null, false);
                wrote = true;
            });
            return wrote;
        }

        private string ReadIniText()
        {
            if (File.Exists(iniPath))
                return ConfigFileLock.WithLock(iniPath, () => IniDocument.ReadTextLocked(iniPath, true));
            return config.ToText();
        }
    }
}
