using System;
using System.Collections.Generic;
using ArcFlow.Core;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

namespace ArcFlow.Settings
{
    /// <summary>
    /// 中英双语资源与运行时界面翻译。
    /// 资源源文件为 ui/LocalizationStrings.tsv（中文原文 -> English，按行 TAB 分隔，\n/\t 转义），
    /// 默认简体中文；英文模式下对 WPF 逻辑/视觉树中的文字属性按原文查表翻译，
    /// 切回中文时恢复原文，不重建页面、不丢失当前页面/设置/主题。
    /// </summary>
    internal static class Localization
    {
        internal const string Chinese = UiText.Chinese, English = UiText.English;
        internal static string Current { get { return UiText.Current; } }
        internal static bool IsEnglish { get { return UiText.IsEnglish; } }
        internal static string Normalize(string language) { return UiText.Normalize(language); }
        internal static void SetCurrent(string language) { UiText.SetCurrent(language); }
        internal static bool HasTranslation(string text) { return UiText.HasTranslation(text); }
        internal static string T(string text) { return UiText.T(text); }
        internal static string T(string text, string language) { return UiText.T(text, language); }
        internal static string Format(string template, params object[] args) { return UiText.Format(template, args); }
        internal static string TranslateDetail(string text) { return UiText.TranslateDetail(text); }

        internal static string TranslateMenuName(string label, int index)
        {
            var standard = ArcFlow.Core.Shell.ShellMenuService.DefaultLabels[index];
            if (standard == "打开ArcFlow控制面板") standard = "打开 ArcFlow 设置";
            if (label == standard || (standard == "用 7-Zip 打开" && label == "用7-Zip打开")
                || (standard == "创建压缩包" && label == "压缩")
                || (standard == "打开 ArcFlow 设置" && label == "打开ArcFlow控制面板"))
                return T(standard, English);
            return label;
        }

        // ---------- WPF 运行时翻译 ----------
        private sealed class TextTrack
        {
            internal string Original;
            internal string Rendered;
        }

        private static readonly ConditionalWeakTable<DependencyObject, Dictionary<string, TextTrack>> Tracks =
            new ConditionalWeakTable<DependencyObject, Dictionary<string, TextTrack>>();

        private static void ApplyValue(DependencyObject target, string property, string current, Action<string> setter)
        {
            if (string.IsNullOrEmpty(current))
                return;
            Dictionary<string, TextTrack> map;
            if (!Tracks.TryGetValue(target, out map))
            {
                map = new Dictionary<string, TextTrack>();
                Tracks.Add(target, map);
            }
            TextTrack track;
            if (!map.TryGetValue(property, out track))
            {
                track = new TextTrack { Original = current, Rendered = current };
                map[property] = track;
            }
            else if (!string.Equals(current, track.Rendered, StringComparison.Ordinal))
            {
                track.Original = current;
                track.Rendered = current;
            }
            string next = T(track.Original);
            if (!string.Equals(current, next, StringComparison.Ordinal))
                setter(next);
            track.Rendered = next;
        }

        private static void ApplyProperty(DependencyObject obj, string key, Func<string> getter, Action<string> setter)
        {
            string value = getter();
            if (string.IsNullOrEmpty(value))
                return;
            ApplyValue(obj, key, value, setter);
        }

        internal static void ApplyTree(DependencyObject root)
        {
            if (root == null)
                return;
            var visited = new HashSet<DependencyObject>();
            Visit(root, visited);
        }

        private static void Visit(DependencyObject obj, HashSet<DependencyObject> visited)
        {
            if (obj == null || !visited.Add(obj))
                return;
            try
            {
                var window = obj as Window;
                if (window != null)
                    ApplyProperty(window, "Title", () => window.Title, v => window.Title = v);
                var run = obj as Run;
                if (run != null)
                    ApplyProperty(run, "Text", () => run.Text, v => run.Text = v);
                var textBlock = obj as TextBlock;
                if (textBlock != null)
                    ApplyProperty(textBlock, "Text", () => textBlock.Text, v => textBlock.Text = v);
                var contentControl = obj as ContentControl;
                if (contentControl != null)
                {
                    string content = contentControl.Content as string;
                    if (content != null)
                        ApplyProperty(contentControl, "Content", () => contentControl.Content as string, v => contentControl.Content = v);
                }
                var headeredContent = obj as HeaderedContentControl;
                if (headeredContent != null)
                {
                    string header = headeredContent.Header as string;
                    if (header != null)
                        ApplyProperty(headeredContent, "Header", () => headeredContent.Header as string, v => headeredContent.Header = v);
                }
                var headeredItems = obj as HeaderedItemsControl;
                if (headeredItems != null)
                {
                    string header = headeredItems.Header as string;
                    if (header != null)
                        ApplyProperty(headeredItems, "Header", () => headeredItems.Header as string, v => headeredItems.Header = v);
                }
                var menuItem = obj as MenuItem;
                if (menuItem != null)
                {
                    string header = menuItem.Header as string;
                    if (header != null)
                        ApplyProperty(menuItem, "Header", () => menuItem.Header as string, v => menuItem.Header = v);
                }
                var grid = obj as DataGrid;
                if (grid != null)
                {
                    foreach (var column in grid.Columns)
                    {
                        string header = column.Header as string;
                        if (header != null)
                            ApplyProperty(column, "Header", () => column.Header as string, v => column.Header = v);
                        else if (column.Header is DependencyObject)
                            Visit(column.Header as DependencyObject, visited);
                    }
                }
                var element = obj as FrameworkElement;
                if (element != null)
                {
                    if (element.ToolTip is string)
                        ApplyProperty(element, "ToolTip", () => element.ToolTip as string, v => element.ToolTip = v);
                    else if (element.ToolTip is DependencyObject)
                        Visit(element.ToolTip as DependencyObject, visited);
                    if (element.ContextMenu != null)
                        Visit(element.ContextMenu, visited);
                }
                string autoName = AutomationProperties.GetName(obj);
                if (!string.IsNullOrEmpty(autoName))
                    ApplyProperty(obj, "AutomationName", () => AutomationProperties.GetName(obj), v => AutomationProperties.SetName(obj, v));
                string autoHelp = AutomationProperties.GetHelpText(obj);
                if (!string.IsNullOrEmpty(autoHelp))
                    ApplyProperty(obj, "AutomationHelp", () => AutomationProperties.GetHelpText(obj), v => AutomationProperties.SetHelpText(obj, v));
                string autoStatus = AutomationProperties.GetItemStatus(obj);
                if (!string.IsNullOrEmpty(autoStatus))
                    ApplyProperty(obj, "AutomationStatus", () => AutomationProperties.GetItemStatus(obj), v => AutomationProperties.SetItemStatus(obj, v));
            }
            catch
            {
            }

            try
            {
                if (obj is Visual || obj is System.Windows.Media.Media3D.Visual3D)
                {
                    int count = VisualTreeHelper.GetChildrenCount(obj);
                    for (int i = 0; i < count; i++)
                        Visit(VisualTreeHelper.GetChild(obj, i), visited);
                }
            }
            catch
            {
            }
            try
            {
                foreach (object child in LogicalTreeHelper.GetChildren(obj))
                {
                    var dependency = child as DependencyObject;
                    if (dependency != null)
                        Visit(dependency, visited);
                }
            }
            catch
            {
            }
            try
            {
                var contentControl = obj as ContentControl;
                if (contentControl != null && contentControl.Content is DependencyObject && !(contentControl.Content is string))
                    Visit(contentControl.Content as DependencyObject, visited);
                var decorator = obj as Decorator;
                if (decorator != null && decorator.Child != null)
                    Visit(decorator.Child, visited);
                var panel = obj as Panel;
                if (panel != null)
                {
                    foreach (UIElement child in panel.Children)
                        Visit(child, visited);
                }
                var rich = obj as RichTextBox;
                if (rich != null && rich.Document != null)
                    VisitFlowDocument(rich.Document, visited);
            }
            catch
            {
            }
        }

        private static void VisitFlowDocument(FlowDocument document, HashSet<DependencyObject> visited)
        {
            foreach (Block block in document.Blocks)
                VisitBlock(block, visited);
        }

        private static void VisitBlock(Block block, HashSet<DependencyObject> visited)
        {
            var paragraph = block as Paragraph;
            if (paragraph != null)
            {
                foreach (Inline inline in paragraph.Inlines)
                {
                    var run = inline as Run;
                    if (run != null)
                    {
                        ApplyProperty(run, "Text", () => run.Text, v => run.Text = v);
                        visited.Add(run);
                    }
                    var span = inline as Span;
                    if (span != null)
                        foreach (Inline child in span.Inlines)
                            if (child is Run)
                            {
                                var childRun = (Run)child;
                                ApplyProperty(childRun, "Text", () => childRun.Text, v => childRun.Text = v);
                                visited.Add(childRun);
                            }
                }
                return;
            }
            var section = block as Section;
            if (section != null)
                foreach (Block child in section.Blocks)
                    VisitBlock(child, visited);
        }

        internal static void Attach(Window window, Action extra = null)
        {
            if (window == null)
                return;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
            timer.Tick += (sender, args) =>
            {
                try
                {
                    ApplyTree(window);
                    if (extra != null)
                        extra();
                }
                catch
                {
                }
            };
            window.Closed += (sender, args) => timer.Stop();
            timer.Start();
            try
            {
                ApplyTree(window);
                if (extra != null)
                    extra();
            }
            catch
            {
            }
        }
    }
}
