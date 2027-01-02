using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace ArcFlow.Settings
{
    internal sealed partial class SettingsWindow
    {
        private static TextBox EntryField(Panel content, string label, string value)
        {
            var title = Text(label);
            title.Margin = new Thickness(0, content.Children.Count == 0 ? 0 : 10, 0, 0);
            content.Children.Add(title);
            var input = new TextBox { Text = value, Margin = new Thickness(0, 6, 0, 0) };
            AutomationProperties.SetName(input, label);
            content.Children.Add(input);
            return input;
        }

        private bool ShowConfirmDialog(string title, string message, string confirmLabel, string cancelLabel = "取消")
        {
            var titleText = Localization.T(title);
            var dialog = new Window {
                Owner = this, Title = titleText,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, SizeToContent = SizeToContent.Height,
                Width = 460, FontFamily = FontFamily, FontSize = FontSize
            };
            SettingsTheme.Attach(dialog);
            var frame = SettingsBackdrop.Configure(dialog, titleText, false, false);
            var content = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
            var messageText = Text(Localization.T(message), 13);
            messageText.TextWrapping = TextWrapping.Wrap;
            content.Children.Add(messageText);
            var cancel = new Button { Content = Localization.T(cancelLabel), IsCancel = true, MinWidth = 92, Height = 32, Margin = new Thickness(8, 0, 0, 0) };
            AutomationProperties.SetName(cancel, Localization.T(cancelLabel));
            var confirm = Button(Localization.T(confirmLabel), () => { dialog.DialogResult = true; });
            confirm.MinWidth = 92;
            confirm.Height = 32;
            confirm.Margin = new Thickness(8, 0, 0, 0);
            AutomationProperties.SetName(confirm, Localization.T(confirmLabel));
            confirm.IsDefault = true;
            confirm.Style = (Style)Application.Current.FindResource("PrimaryButton");
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            actions.Children.Add(cancel);
            actions.Children.Add(confirm);
            var footer = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(20, 12, 20, 12), Child = actions };
            footer.SetResourceReference(Border.BackgroundProperty, "DialogFooterFill");
            footer.SetResourceReference(Border.BorderBrushProperty, "Line");
            var shell = new DockPanel();
            DockPanel.SetDock(footer, Dock.Bottom);
            shell.Children.Add(footer);
            shell.Children.Add(content);
            frame.Body.Content = shell;
            dialog.Loaded += (sender, args) => cancel.Focus();
            return dialog.ShowDialog() == true;
        }

        private bool ShowEntryEditor(string title, StackPanel content, Control first, Func<string> validate, string confirmLabel = "保存")
        {
            var dialog = new Window {
                Owner = this, Title = title,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, SizeToContent = SizeToContent.Height,
                Width = 460, FontFamily = FontFamily, FontSize = FontSize
            };
            // 对话框是独立窗口，需要单独挂一份当前外观调色板；标题栏在 Configure 里构建，
            // 所以必须先挂调色板，标题文字才能取到当前主题的颜色。
            SettingsTheme.Attach(dialog);
            var frame = SettingsBackdrop.Configure(dialog, title, false, false);
            var error = Text("", 13);
            error.Margin = new Thickness(0, 8, 0, 0);
            error.SetResourceReference(TextBlock.ForegroundProperty, "Validation");
            error.Visibility = Visibility.Collapsed;
            content.Children.Add(error);

            var save = Button(confirmLabel, () =>
            {
                string problem = validate();
                if (problem != null)
                {
                    error.Text = problem;
                    error.Visibility = Visibility.Visible;
                    first.Focus();
                    return;
                }
                dialog.DialogResult = true;
            });
            save.IsDefault = true;
            save.MinWidth = 92;
            save.Height = 32;
            save.Margin = new Thickness(8, 0, 0, 0);
            save.Style = (Style)Application.Current.FindResource("PrimaryButton");
            var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 92, Height = 32, Margin = new Thickness(8, 0, 0, 0) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            actions.Children.Add(cancel);
            actions.Children.Add(save);
            content.Margin = new Thickness(20, 16, 20, 16);
            var footer = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(20, 12, 20, 12), Child = actions };
            footer.SetResourceReference(Border.BackgroundProperty, "DialogFooterFill");
            footer.SetResourceReference(Border.BorderBrushProperty, "Line");
            var shell = new DockPanel();
            DockPanel.SetDock(footer, Dock.Bottom);
            shell.Children.Add(footer);
            shell.Children.Add(content);
            frame.Body.Content = shell;
            dialog.Loaded += (sender, args) =>
            {
                Keyboard.Focus(first);
                var textBox = first as TextBox;
                if (textBox != null)
                    textBox.SelectAll();
            };
            return dialog.ShowDialog() == true;
        }
    }
}
