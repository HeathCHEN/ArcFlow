using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using ArcFlow.Core.Watch;
using ArcFlow.Core.Util;
using ArcFlow.Core;

namespace ArcFlow.Cli
{
    /// <summary>
    /// 独立隐藏通知宿主（ArcFlow.exe --watch-notify &lt;队列目录&gt;）：
    /// 通过隐藏托盘图标调用 Shell_NotifyIcon 显示系统通知，点击后按 item 513 语义打开产物位置，
    /// 否则打开设置任务列表；watcher 退出后宿主仍在，旧通知点击依然有效。
    /// </summary>
    internal static class WatchNotifyHost
    {
        private const uint WmTray = 0x0404;
        private const int NinBalloonUserClick = 0x0405;
        private const uint NimAdd = 0;
        private const uint NimModify = 1;
        private const uint NimDelete = 2;
        private const uint NifMessage = 0x1;
        private const uint NifIcon = 0x2;
        private const uint NifTip = 0x4;
        private const uint NifState = 0x8;
        private const uint NifInfo = 0x10;
        private const uint NisHidden = 0x1;
        private const uint NiifInfo = 0x1;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
            public uint uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Shell_NotifyIconW(uint message, ref NOTIFYICONDATA data);

        private sealed class NotifyWindow : NativeWindow
        {
            private readonly Action<uint> onClick;
            public NotifyWindow(Action<uint> onClick) { this.onClick = onClick; }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == (int)WmTray && m.LParam != IntPtr.Zero)
                {
                    var code = (int)(m.LParam.ToInt64() & 0xFFFF);
                    if (code == NinBalloonUserClick) onClick(unchecked((uint)m.WParam.ToInt64()));
                }
                base.WndProc(ref m);
            }
        }

        private sealed class HostForm : Form
        {
            public HostForm()
            {
                ShowInTaskbar = false;
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                Location = new Point(-32000, -32000);
                Size = new Size(1, 1);
                Opacity = 0;
                ShowIcon = false;
            }
        }

        public static int Run(string queueDir)
        {
            if (string.IsNullOrEmpty(queueDir)) return 2;
            try { if (!Directory.Exists(queueDir)) Directory.CreateDirectory(queueDir); } catch { return 1; }
            var mutexName = WatchNotifyQueue.MutexName(queueDir);
            Mutex mutex;
            try
            {
                bool created;
                mutex = new Mutex(true, mutexName, out created);
                if (!created)
                {
                    mutex.Dispose();
                    return 0;
                }
            }
            catch { return 1; }
            var exePath = System.Reflection.Assembly.GetExecutingAssembly().Location;
            var appDir = Path.GetDirectoryName(exePath) ?? "";
            Icon icon = null;
            var messages = new Dictionary<uint, WatchNotifyMessage>();
            var window = new NotifyWindow(id =>
            {
                WatchNotifyMessage message;
                if (messages.TryGetValue(id, out message)) HandleClick(appDir, message);
            });
            var form = new HostForm();
            uint nextId = 0;
            var notifyData = new NOTIFYICONDATA();
            try
            {
                form.CreateControl();
                window.CreateHandle(new CreateParams { Caption = "ArcFlow Watch Notify", Style = 0, ExStyle = 0 });
                IntPtr iconHandle = IntPtr.Zero;
                try
                {
                    icon = Icon.ExtractAssociatedIcon(exePath);
                    if (icon != null) iconHandle = icon.Handle;
                }
                catch { }
                if (iconHandle == IntPtr.Zero)
                {
                    try { iconHandle = LoadIcon(IntPtr.Zero, (IntPtr)32512); } catch { }
                }
                notifyData = new NOTIFYICONDATA
                {
                    cbSize = Marshal.SizeOf(typeof(NOTIFYICONDATA)),
                    hWnd = window.Handle,
                    uID = 1,
                    uFlags = NifMessage | NifIcon | NifTip | NifState,
                    uCallbackMessage = WmTray,
                    hIcon = iconHandle,
                    szTip = "ArcFlow",
                    dwState = NisHidden,
                    dwStateMask = NisHidden,
                    szInfo = "",
                    szInfoTitle = "",
                    guidItem = Guid.Empty
                };
                var missingSince = DateTime.MinValue;
                var timer = new System.Windows.Forms.Timer { Interval = 50 };
                timer.Tick += (sender, args) =>
                {
                    try
                    {
                        if (Directory.Exists(queueDir)) missingSince = DateTime.MinValue;
                        else if (missingSince == DateTime.MinValue) missingSince = DateTime.UtcNow;
                        else if ((DateTime.UtcNow - missingSince).TotalSeconds > 30)
                        {
                            timer.Stop();
                            Application.ExitThread();
                            return;
                        }
                        foreach (var message in WatchNotifyQueue.Drain(queueDir))
                        {
                            // Each notification needs its own icon ID: a click can arrive after later completions.
                            var data = notifyData;
                            data.uID = ++nextId;
                            data.szTip = Truncate(message.Title ?? "ArcFlow", 63);
                            if (!Shell_NotifyIconW(NimAdd, ref data)) continue;
                            messages.Add(data.uID, message);
                            ShowBalloon(ref data, message.Title, message.Body);
                            if (nextId > 64)
                            {
                                data.uID = nextId - 64;
                                if (messages.Remove(data.uID)) Shell_NotifyIconW(NimDelete, ref data);
                            }
                        }
                    }
                    catch { }
                };
                timer.Start();
                Application.Run(new ApplicationContext());
                timer.Dispose();
                foreach (var id in messages.Keys)
                {
                    notifyData.uID = id;
                    try { Shell_NotifyIconW(NimDelete, ref notifyData); } catch { }
                }
            }
            catch { return 1; }
            finally
            {
                try { if (window.Handle != IntPtr.Zero) window.DestroyHandle(); } catch { }
                try { form.Dispose(); } catch { }
                try { if (icon != null) icon.Dispose(); } catch { }
                try { mutex.ReleaseMutex(); } catch { }
                try { mutex.Dispose(); } catch { }
            }
            return 0;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);

        private static void ShowBalloon(ref NOTIFYICONDATA data, string title, string body)
        {
            try
            {
                data.uFlags = NifInfo;
                data.szInfoTitle = Truncate(title ?? "ArcFlow", 63);
                data.szInfo = Truncate(body ?? "", 255);
                data.uTimeoutOrVersion = 10000;
                data.dwInfoFlags = NiifInfo;
                Shell_NotifyIconW(NimModify, ref data);
            }
            catch { }
        }

        private static string Truncate(string text, int length)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Length <= length ? text : text.Substring(0, length);
        }

        private static void HandleClick(string appDir, WatchNotifyMessage message)
        {
            var plan = WatchNotifyQueue.ResolveClick(message);
            if (plan != null && plan.Action == "location" && !string.IsNullOrEmpty(plan.Folder) && Directory.Exists(plan.Folder))
            {
                try
                {
                    var args = !string.IsNullOrEmpty(plan.SelectFile)
                        ? "/select,\"" + plan.SelectFile + "\""
                        : "\"" + plan.Folder + "\"";
                    using (Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true })) { }
                    return;
                }
                catch { }
            }
            try
            {
                var settings = Path.Combine(appDir, "ArcFlow.Settings.exe");
                if (File.Exists(settings))
                    using (Process.Start(new ProcessStartInfo(settings, "--task-list")
                        { WorkingDirectory = appDir, UseShellExecute = false })) { }
            }
            catch { }
        }
    }
}
