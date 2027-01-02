using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace ArcFlow.Settings
{
    /// <summary>
    /// 应用内消息/确认对话框，样式与设置窗口一致，替代系统原生 MessageBox。
    /// </summary>
    internal static class SettingsMessageDialog
    {
        internal static void Info(Window owner, string title, string message, bool error = false, bool selectable = false)
        {
            DockPanel actions;
            StackPanel content;
            var dialog = CreateWindow(owner, title, out content, out actions);
            AddBody(content, message, selectable);
            var ok = ActionButton("确定", () => { dialog.DialogResult = true; }, true);
            ok.IsDefault = true;
            ok.IsCancel = true;
            DockPanel.SetDock(ok, Dock.Right);
            actions.Children.Add(ok);
            dialog.Loaded += (sender, args) => ok.Focus();
            dialog.ShowDialog();
        }

        internal static bool Confirm(Window owner, string title, string message, string confirmLabel, string cancelLabel = "取消",
            bool defaultCancel = false)
        {
            DockPanel actions;
            StackPanel content;
            var dialog = CreateWindow(owner, title, out content, out actions);
            AddBody(content, message, false);
            var cancel = ActionButton(cancelLabel, () => { dialog.DialogResult = false; }, false);
            cancel.IsCancel = true;
            cancel.Margin = new Thickness(8, 0, 0, 0);
            var confirm = ActionButton(confirmLabel, () => { dialog.DialogResult = true; }, true);
            confirm.Margin = new Thickness(8, 0, 0, 0);
            cancel.IsDefault = defaultCancel;
            confirm.IsDefault = !defaultCancel;
            DockPanel.SetDock(confirm, Dock.Right);
            DockPanel.SetDock(cancel, Dock.Right);
            actions.Children.Add(confirm);
            actions.Children.Add(cancel);
            dialog.Loaded += (sender, args) => cancel.Focus();
            return dialog.ShowDialog() == true;
        }

        // firstLabel -> 1, secondLabel -> 0, cancel/close -> -1
        internal static int Choice(Window owner, string title, string message, string firstLabel, string secondLabel, string cancelLabel = "取消")
        {
            DockPanel actions;
            StackPanel content;
            var dialog = CreateWindow(owner, title, out content, out actions);
            AddBody(content, message, false);
            int choice = -1;
            var cancel = ActionButton(cancelLabel, () => { choice = -1; dialog.DialogResult = true; }, false);
            cancel.IsCancel = true;
            cancel.Margin = new Thickness(8, 0, 0, 0);
            var second = ActionButton(secondLabel, () => { choice = 0; dialog.DialogResult = true; }, false);
            second.Margin = new Thickness(8, 0, 0, 0);
            var first = ActionButton(firstLabel, () => { choice = 1; dialog.DialogResult = true; }, true);
            first.Margin = new Thickness(8, 0, 0, 0);
            first.IsDefault = true;
            DockPanel.SetDock(first, Dock.Right);
            DockPanel.SetDock(second, Dock.Right);
            DockPanel.SetDock(cancel, Dock.Right);
            actions.Children.Add(first);
            actions.Children.Add(second);
            actions.Children.Add(cancel);
            dialog.Loaded += (sender, args) => first.Focus();
            dialog.ShowDialog();
            return choice;
        }

        internal static void ShowStandalone(string title, string message, bool error = false, string appearance = "")
        {
            Application app = Application.Current;
            bool createdApp = false;
            try
            {
                if (app == null)
                {
                    app = Program.LoadApplication();
                    createdApp = true;
                }
                SettingsTheme.SetMode(SettingsTheme.ParseMode(appearance));
                SettingsTheme.Apply(app, SettingsTheme.EffectiveDark);
                DockPanel actions;
                StackPanel content;
                var dialog = CreateWindow(null, title, out content, out actions);
                AddBody(content, message, false);
                var ok = ActionButton("确定", () => { dialog.DialogResult = true; }, true);
                ok.IsDefault = true;
                ok.IsCancel = true;
                DockPanel.SetDock(ok, Dock.Right);
                actions.Children.Add(ok);
                dialog.Loaded += (sender, args) => ok.Focus();
                dialog.ShowDialog();
            }
            catch
            {
                // 启动阶段样式或窗口不可用时不再退回原生消息框。
            }
            finally
            {
                if (createdApp && app != null)
                {
                    try { app.Shutdown(); } catch { }
                }
            }
        }

        private static Window CreateWindow(Window owner, string title, out StackPanel content, out DockPanel actions)
        {
            var titleText = Localization.T(title);
            var dialog = new Window {
                Title = titleText,
                WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
                ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, SizeToContent = SizeToContent.Height,
                Width = 460,
                FontFamily = owner != null ? owner.FontFamily : SystemFonts.MessageFontFamily,
                FontSize = owner != null ? owner.FontSize : 14
            };
            if (owner != null)
                dialog.Owner = owner;
            SettingsTheme.Attach(dialog);
            var frame = SettingsBackdrop.Configure(dialog, titleText, false, false);
            var shell = new DockPanel();
            actions = new DockPanel { LastChildFill = false };
            var footer = new Border {
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(20, 12, 20, 12),
                Child = actions
            };
            footer.SetResourceReference(Border.BackgroundProperty, "DialogFooterFill");
            footer.SetResourceReference(Border.BorderBrushProperty, "Line");
            DockPanel.SetDock(footer, Dock.Bottom);
            shell.Children.Add(footer);
            content = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
            shell.Children.Add(content);
            frame.Body.Content = shell;
            return dialog;
        }

        private static void AddBody(StackPanel content, string message, bool selectable)
        {
            if (selectable)
            {
                var box = new TextBox {
                    Text = message, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                    BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0),
                    MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                };
                box.SetResourceReference(TextBox.ForegroundProperty, "Ink");
                AutomationProperties.SetName(box, message);
                content.Children.Add(box);
                return;
            }
            var text = new TextBlock { Text = message, FontSize = 13, TextWrapping = TextWrapping.Wrap };
            text.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            var scroll = new ScrollViewer {
                MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = text
            };
            content.Children.Add(scroll);
        }

        private static Button ActionButton(string label, Action click, bool primary)
        {
            var localized = Localization.T(label);
            var button = new Button { Content = localized, MinWidth = 92, Height = 32, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(button, localized);
            if (primary)
                button.Style = (Style)Application.Current.FindResource("PrimaryButton");
            button.Click += (sender, args) => click();
            return button;
        }
    }
}
