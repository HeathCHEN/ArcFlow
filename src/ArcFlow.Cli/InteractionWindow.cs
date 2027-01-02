using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using ArcFlow.Core;
using ArcFlow.Core.Extraction;
using ArcFlow.Core.Passwords;
using ArcFlow.Desktop;

namespace ArcFlow.Cli
{
    internal class InteractionWindow : Window
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        protected readonly DockPanel Body = new DockPanel { Margin = new Thickness(20, 16, 20, 16) };
        protected readonly DockPanel Footer = new DockPanel { LastChildFill = true };

        private static void LoadResources()
        {
            if (Application.Current != null) return;
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var assembly = typeof(InteractionWindow).Assembly;
            using (var styles = assembly.GetManifestResourceStream("SettingsStyles.xaml"))
                app.Resources = (ResourceDictionary)XamlReader.Load(styles);
            using (var controls = assembly.GetManifestResourceStream("SettingsControls.xaml"))
                app.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Load(controls));
        }

        private void ApplyNativeFrame()
        {
            try
            {
                var handle = new WindowInteropHelper(this).Handle;
                if (handle == IntPtr.Zero) return;
                // DWMWA_USE_IMMERSIVE_DARK_MODE (20), DWMWA_WINDOW_CORNER_PREFERENCE (33, DWMWCP_ROUND = 2)
                var dark = SettingsTheme.EffectiveDark ? 1 : 0;
                DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
                var rounded = 2;
                DwmSetWindowAttribute(handle, 33, ref rounded, sizeof(int));
                // DWMWA_BORDER_COLOR (34): match crisp DialogBorder token so modal dialogs stand out on light/dark parents.
                var borderBrush = TryFindResource("DialogBorder") as SolidColorBrush;
                if (borderBrush != null)
                {
                    var c = borderBrush.Color;
                    var colorRef = c.R | (c.G << 8) | (c.B << 16);
                    DwmSetWindowAttribute(handle, 34, ref colorRef, sizeof(int));
                }
            }
            catch { }
        }

        protected InteractionWindow(string title, double width, Window owner = null)
        {
            LoadResources();
            SettingsTheme.SetMode(SettingsTheme.ParseMode(Program.Appearance));
            SettingsTheme.Attach(this);
            Title = title;
            Owner = owner;
            ShowInTaskbar = owner == null;
            WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            // Win11 ContentDialog-aligned chrome: 1px glass bottom lets DWM render native drop shadow & rounded corners.
            WindowChrome.SetWindowChrome(this, new WindowChrome {
                CaptionHeight = 38, GlassFrameThickness = new Thickness(0, 0, 0, 1), ResizeBorderThickness = new Thickness(0),
                UseAeroCaptionButtons = false, CornerRadius = new CornerRadius(8)
            });
            Width = Math.Min(width, SystemParameters.WorkArea.Width - 20);
            MaxHeight = SystemParameters.WorkArea.Height - 16;
            SizeToContent = SizeToContent.Height;
            UseLayoutRounding = true;
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
            FontSize = 13;
            Background = Paint("DialogSurface");
            Foreground = Paint("Ink");
            using (var stream = typeof(InteractionWindow).Assembly.GetManifestResourceStream("ArcFlow.ico"))
                Icon = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var shell = new DockPanel();
            var caption = new DockPanel { Height = 38 };
            var close = new Button {
                Content = "\uE8BB", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 10, Width = 46, Height = 38, VerticalAlignment = VerticalAlignment.Stretch,
                Style = (Style)FindResource("CaptionClose")
            };
            AutomationProperties.SetName(close, UiText.T("关闭"));
            WindowChrome.SetIsHitTestVisibleInChrome(close, true);
            close.Click += (s, e) => Close();
            DockPanel.SetDock(close, Dock.Right);
            caption.Children.Add(close);
            caption.Children.Add(new Image {
                Source = Icon, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(16, 0, 8, 0)
            });
            caption.Children.Add(LabelText(title, 12.5));
            var captionBar = new Border {
                Background = Paint("DialogHeaderFill"),
                BorderBrush = Paint("Line"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = caption
            };
            DockPanel.SetDock(captionBar, Dock.Top);
            shell.Children.Add(captionBar);
            var footerBar = new Border {
                Background = Paint("DialogFooterFill"),
                BorderBrush = Paint("Line"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(20, 12, 20, 12),
                Child = Footer
            };
            DockPanel.SetDock(footerBar, Dock.Bottom);
            shell.Children.Add(footerBar);
            shell.Children.Add(Body);
            Content = new Border {
                BorderBrush = Paint("DialogBorder"), BorderThickness = new Thickness(1),
                Background = Paint("DialogSurface"), Child = shell
            };
            SourceInitialized += (s, e) => ApplyNativeFrame();
        }

        protected Brush Paint(string key) { return (Brush)FindResource(key); }

        protected TextBlock LabelText(string text, double size, string color = "Ink")
        {
            return new TextBlock { Text = text, Foreground = Paint(color), FontSize = size,
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        }

        protected Button AddButton(string label, bool primary, Action click)
        {
            var button = new Button {
                Content = UiText.T(label), MinWidth = 96, Height = 32, Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right
            };
            if (primary) button.Style = (Style)FindResource("PrimaryButton");
            button.Click += (s, e) => click();
            DockPanel.SetDock(button, Dock.Right);
            Footer.Children.Add(button);
            return button;
        }

        private static string Prompt(Window owner, string title, string description, string file, string error, string accept)
        {
            var window = new InteractionWindow(UiText.T(title), 490, owner);
            window.AddButton("取消", false, () => window.DialogResult = false).IsCancel = true;
            var ok = window.AddButton(accept, true, () => window.DialogResult = true);
            ok.IsDefault = true;
            ok.IsEnabled = false;
            var stack = new StackPanel();
            var name = window.LabelText(file, 16);
            name.FontWeight = FontWeights.SemiBold;
            name.ToolTip = file;
            stack.Children.Add(name);
            var head = window.LabelText(UiText.T(description), 13, "Muted");
            head.TextWrapping = TextWrapping.Wrap;
            head.Margin = new Thickness(0, 8, 0, 14);
            stack.Children.Add(head);
            var input = new PasswordBox { MaxLength = 256 };
            AutomationProperties.SetName(input, UiText.T("密码"));
            input.PasswordChanged += (s, e) => { using (var value = input.SecurePassword) ok.IsEnabled = value.Length > 0; };
            stack.Children.Add(input);
            if (!String.IsNullOrEmpty(error))
            {
                var warning = window.LabelText(UiText.T(error), 12, "Validation");
                warning.TextWrapping = TextWrapping.Wrap;
                warning.Margin = new Thickness(0, 8, 0, 0);
                stack.Children.Add(warning);
            }
            window.Body.Children.Add(new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            if (owner != null)
            {
                // Position before ShowDialog: CenterOwner overrides Top during initial layout.
                var screen = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(owner).Handle);
                var bounds = screen.WorkingArea;
                var scale = PresentationSource.FromVisual(owner).CompositionTarget.TransformFromDevice;
                var origin = scale.Transform(owner.PointToScreen(new Point()));
                var top = scale.Transform(new Point(bounds.Left, bounds.Top)).Y;
                var bottom = scale.Transform(new Point(bounds.Left, bounds.Bottom)).Y;
                var below = origin.Y + owner.ActualHeight + 8;
                var above = origin.Y - 8;
                const double promptHeight = 276;
                if (bottom - below >= promptHeight || above - top >= promptHeight)
                {
                    window.WindowStartupLocation = WindowStartupLocation.Manual;
                    window.Left = origin.X + (owner.ActualWidth - window.Width) / 2;
                    window.Top = bottom - below >= promptHeight ? below : above - promptHeight;
                    window.MaxHeight = bottom - below >= promptHeight ? bottom - below : promptHeight;
                }
            }
            window.ContentRendered += (s, e) => input.Focus();
            return window.ShowDialog() == true ? input.Password : null;
        }

        internal static string Password(Window owner, PasswordPromptRequest request)
        {
            return Prompt(owner, request.Attempt == 0 ? "ArcFlow - 输入压缩包密码" : "ArcFlow - 请输入压缩包密码",
                request.VaultLocked ? "压缩包已加密，密码库已锁定且没有可用密码。请输入压缩包密码："
                : request.CandidateCount > 0 ? "压缩包已加密，密码库中的候选密码都不正确。请输入压缩包密码："
                : "压缩包已加密，密码库中没有可用密码。请输入压缩包密码：",
                Path.GetFileName(request.Archive ?? ""), request.LastError, "确定");
        }

        internal static VaultCredential Unlock(Window owner, VaultUnlockRequest request, string accept = "确定")
        {
            var error = "";
            while (true)
            {
                var password = Prompt(owner, "ArcFlow - 解锁密码库", "密码库已受保护，请输入解锁密码以使用已保存的密码：",
                    Path.GetFileName(request.Archive ?? ""), error, accept);
                if (password == null) return null;
                try { return PasswordVault.Unlock(request.Vault, password); }
                catch (Exception ex) { error = ex.Message; }
            }
        }

        internal static bool ConfirmExtraction(Window owner, string archive, int count, Action showExisting)
        {
            var window = new InteractionWindow(UiText.T(count > 0 ? "ArcFlow - 确认再次解压" : "ArcFlow - 已有解压任务"), 540, owner);
            window.AddButton("取消", false, () => window.DialogResult = false).IsCancel = true;
            window.AddButton("继续解压", true, () => window.DialogResult = true);
            window.PreviewKeyDown += (s, e) =>
            {
                if (e.Key != Key.Escape) return;
                window.DialogResult = false;
                e.Handled = true;
            };
            if (showExisting != null)
            {
                var showBtn = new Button {
                    Content = UiText.T("查看当前窗口"), MinWidth = 96, Height = 32,
                    Margin = new Thickness(0), VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                showBtn.Click += (s, e) => { showExisting(); window.DialogResult = false; };
                DockPanel.SetDock(showBtn, Dock.Left);
                window.Footer.Children.Add(showBtn);
            }
            var row = new DockPanel();
            var iconBadge = new Border {
                Width = 36, Height = 36, CornerRadius = new CornerRadius(8),
                Background = window.Paint("BadgeFill"), Margin = new Thickness(0, 2, 14, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock {
                    Text = count > 0 ? "\uE7BA" : "\uE946",
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 18, Foreground = window.Paint("IconAccent"),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            };
            DockPanel.SetDock(iconBadge, Dock.Left);
            row.Children.Add(iconBadge);
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var name = window.LabelText(Path.GetFileName(archive), 15.5);
            name.FontWeight = FontWeights.SemiBold;
            name.ToolTip = archive;
            stack.Children.Add(name);
            var description = window.LabelText(count > 0
                ? UiText.Format("目标位置已有 {1} 项同名产物，此压缩包可能已解压过。是否继续解压？同名产物将自动编号，不会覆盖已有文件。", count)
                : UiText.T("此文件已有解压任务或结果窗口。是否继续解压？如任务仍在运行，将等待它结束。"), 13, "Muted");
            description.Margin = new Thickness(0, 6, 0, 0);
            description.LineHeight = 20;
            description.TextWrapping = TextWrapping.Wrap;
            stack.Children.Add(description);
            row.Children.Add(stack);
            window.Body.Children.Add(row);
            return window.ShowDialog() == true;
        }

        internal static bool Message(string title, string text, Window owner = null, bool confirm = false, bool defaultNo = false)
        {
            var window = new InteractionWindow(title, confirm ? 520 : 640, owner);
            if (confirm)
            {
                var cancel = window.AddButton("取消", false, () => window.DialogResult = false);
                cancel.IsCancel = true;
                cancel.IsDefault = defaultNo;
            }
            var ok = window.AddButton("确定", true, () => window.DialogResult = true);
            ok.IsDefault = !defaultNo;
            ok.IsCancel = !confirm;
            var box = new TextBox { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = Math.Min(365, window.MaxHeight - 140), MinHeight = confirm ? 80 : 150,
                Padding = new Thickness(12, 10, 12, 10) };
            AutomationProperties.SetName(box, UiText.T("结果摘要"));
            window.Body.Children.Add(box);
            return window.ShowDialog() == true;
        }
    }
}
