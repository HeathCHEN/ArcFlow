using System;
using ArcFlow.Core.Config;
using ArcFlow.Core.Extraction;

namespace ArcFlow.Core.Passwords
{
    /// <summary>
    /// 统一密码库凭据入口（list/detect/t/preview/watch/提取与交互解锁）：
    /// - 未开启保护或没有密码库时返回 null 且不报“已锁定”；
    /// - restart 模式优先复用本次 Windows 登录期间记住的 DPAPI 凭据；
    /// - 提供回调时按需解锁（ask 模式或 restart 未记住），仅 restart 模式写入 remember；
    /// - 凭据必须与当前密码库匹配并实际能解密，否则按未解锁处理。
    /// 旧版 HKCU\Software\SmartZip\PasswordVaultSession-v1 注册表缓存未迁移（仅失效忽略）。
    /// </summary>
    public static class PasswordVaultAccess
    {
        public static VaultCredential Resolve(ConfigSnapshot config,
            Func<VaultUnlockRequest, VaultCredential> unlock = null, string archive = "", bool rememberRestart = true)
        {
            if (config == null) return null;
            VaultData vault;
            try { vault = PasswordVault.Parse(config.ToText()); }
            catch { return null; }
            if (vault == null) return null;
            VaultCredential credential = null;
            try { credential = PasswordVaultRemember.TryLoad(config); }
            catch { credential = null; }
            if (credential != null && PasswordVault.Matches(vault, credential))
            {
                try { PasswordVault.Open(vault, credential); return credential; }
                catch { credential = null; }
            }
            if (unlock == null) return null;
            try
            {
                credential = unlock(new VaultUnlockRequest
                {
                    Config = config, Vault = vault, Archive = archive ?? ""
                });
            }
            catch { credential = null; }
            if (credential == null || !PasswordVault.Matches(vault, credential)) return null;
            try { PasswordVault.Open(vault, credential); }
            catch { return null; }
            if (vault.Mode == "restart" && rememberRestart)
            {
                try { PasswordVaultRemember.Remember(config, vault, credential); }
                catch { }
            }
            return credential;
        }

    }
}
