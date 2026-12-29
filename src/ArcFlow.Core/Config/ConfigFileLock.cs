using System;
using ArcFlow.Core.Util;

namespace ArcFlow.Core.Config
{
    /// <summary>SmartZip 4.16 modules/IniStore.ahk WithConfigFileLock 的迁移。</summary>
    public static class ConfigFileLock
    {
        public static void WithLock(string path, Action action)
        {
            WithLock<object>(path, () => { action(); return null; });
        }

        public static T WithLock<T>(string path, Func<T> action)
        {
            var key = NativeMutex.PathCrcKey(System.IO.Path.GetFullPath(path));
            var name = "Local\\ArcFlow.Config." + key.ToString();
            return NativeMutex.WithNamedMutex(name, 15000, "配置文件暂时无法访问，请稍后重试。", action);
        }
    }
}
