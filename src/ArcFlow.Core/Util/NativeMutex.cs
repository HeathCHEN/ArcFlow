using System;
using System.Runtime.InteropServices;

namespace ArcFlow.Core.Util
{
    /// <summary>SmartZip 4.16 modules/Util.ahk WithNamedMutex 的迁移。</summary>
    public static class NativeMutex
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateMutexW(IntPtr lpMutexAttributes, bool bInitialOwner, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReleaseMutex(IntPtr hMutex);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("ntdll.dll")]
        private static extern uint RtlComputeCrc32(uint initial, byte[] data, uint length);

        public static uint PathCrcKey(string path)
        {
            var bytes = System.Text.Encoding.Unicode.GetBytes((path ?? "").ToLowerInvariant());
            return RtlComputeCrc32(0, bytes, (uint)bytes.Length);
        }

        public static void WithNamedMutex(string mutexName, int timeoutMs, string timeoutMessage, Action action)
        {
            WithNamedMutex<object>(mutexName, timeoutMs, timeoutMessage, () => { action(); return null; });
        }

        public static T WithNamedMutex<T>(string mutexName, int timeoutMs, string timeoutMessage, Func<T> action)
        {
            var mutex = CreateMutexW(IntPtr.Zero, false, mutexName);
            if (mutex == IntPtr.Zero)
                throw new InvalidOperationException(timeoutMessage ?? "无法创建互斥量。");
            var acquired = false;
            try
            {
                var state = WaitForSingleObject(mutex, (uint)timeoutMs);
                if (state == 0 || state == 0x80)
                {
                    acquired = true;
                    return action();
                }
                throw new TimeoutException(timeoutMessage ?? "等待互斥量超时。");
            }
            finally
            {
                if (acquired) ReleaseMutex(mutex);
                CloseHandle(mutex);
            }
        }
    }
}
