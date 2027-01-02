using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using ArcFlow.Core;
using ArcFlow.Core.Tasks;

namespace ArcFlow.Settings
{
    internal sealed class TaskPipelineView : ScrollViewer
    {
        private readonly StackPanel rows = new StackPanel { Margin = new Thickness(4, 4, 8, 4) };
        private string detail, language;
        private int batchCount;
        private bool expanded;

        internal TaskPipelineView()
        {
            Content = rows;
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            AutomationProperties.SetName(this, "任务流水线");
        }

        internal void Show(string text, int count)
        {
            if (detail == text && batchCount == count && language == Localization.Current) return;
            if (detail != text) expanded = false;
            detail = text;
            batchCount = count;
            language = Localization.Current;
            rows.Children.Clear();
            if (string.IsNullOrEmpty(text)) { ScrollToTop(); return; }
            Rebuild();
        }

        private void Rebuild()
        {
            rows.Children.Clear();
            if (string.IsNullOrEmpty(detail)) return;
            var entry = TaskLog.Parse(detail);
            if (entry == null) return;
            var flow = new TaskPipeline(entry, batchCount);
            var info = new StackPanel();
            info.Children.Add(Label(flow.Summary, "Ink", true));
            if (flow.Reason != null) info.Children.Add(Label(flow.Reason, "Validation"));
            info.Children.Add(PathLine("输入", flow.Input));
            if (flow.Output != "") info.Children.Add(PathLine("产物", flow.Output));
            var banner = new Border { Child = info, Padding = new Thickness(10, 5, 10, 5),
                CornerRadius = new CornerRadius(7), Margin = new Thickness(0, 0, 0, 4) };
            banner.SetResourceReference(Border.BackgroundProperty, "BadgeFill");
            rows.Children.Add(banner);
            if (flow.HasDetails)
            {
                rows.Children.Add(DetailToggle());
                if (expanded) rows.Children.Add(DetailPanel(flow));
            }
            for (int i = 0; i < flow.Stations.Count; i++)
                rows.Children.Add(Station(flow.Stations[i], i, flow.Stations.Count));
        }

        private FrameworkElement DetailToggle()
        {
            string text = Localization.T(expanded ? "收起产物明细" : "查看全部产物明细");
            var toggle = new ToggleButton {
                Content = text, IsChecked = expanded, MinWidth = 0, Height = 24,
                Padding = new Thickness(9, 0, 9, 0), FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Left, Cursor = Cursors.Hand,
                Margin = new Thickness(0, 0, 0, 4), ToolTip = text
            };
            toggle.Style = (Style)Application.Current.FindResource("AppearanceSegment");
            AutomationProperties.SetName(toggle, Localization.T(expanded ? "收起产物明细" : "显示全部产物明细"));
            toggle.Checked += (sender, args) => { if (!expanded) { expanded = true; Rebuild(); } };
            toggle.Unchecked += (sender, args) => { if (expanded) { expanded = false; Rebuild(); } };
            return toggle;
        }

        private static FrameworkElement DetailPanel(TaskPipeline flow)
        {
            var panel = new StackPanel();
            AddSection(panel, Localization.Format("产物：{1} 项", flow.Outputs.Count), flow.Outputs);
            AddSection(panel, Localization.Format("移动 {1} 项", flow.Moved.Count), flow.Moved);
            AddSection(panel, Localization.Format("复制 {1} 项", flow.Copies.Count), flow.Copies);
            AddSection(panel, Localization.Format("重命名 {1} 项", flow.Renames.Count), flow.Renames);
            var box = new Border { Child = panel, Padding = new Thickness(10, 6, 10, 8),
                CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 0, 0, 4) };
            box.SetResourceReference(Border.BackgroundProperty, "ControlFill");
            return box;
        }

        private static void AddSection(StackPanel panel, string title, IList<string> items)
        {
            if (items == null || items.Count == 0) return;
            var head = Label(title, "Ink", true);
            head.Margin = new Thickness(0, panel.Children.Count == 0 ? 0 : 8, 0, 2);
            panel.Children.Add(head);
            foreach (var item in items)
            {
                string display = Localization.TranslateDetail(item);
                var line = Label(display, "Muted");
                line.Margin = new Thickness(10, 1, 0, 1);
                line.ToolTip = display;
                panel.Children.Add(line);
            }
        }

        internal void RefreshLanguage()
        {
            if (language != Localization.Current) Show(detail, batchCount);
        }

        private static TextBlock Label(string value, string brush, bool strong = false)
        {
            var label = new TextBlock { Text = value, FontSize = strong ? 13 : 12,
                FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
                TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            label.SetResourceReference(TextBlock.ForegroundProperty, brush);
            return label;
        }

        private static TextBlock PathLine(string name, string value)
        {
            var line = Label(Localization.T(name) + "   " + value, "Muted");
            line.ToolTip = value;
            line.TextWrapping = TextWrapping.NoWrap;
            line.TextTrimming = TextTrimming.CharacterEllipsis;
            return line;
        }

        private static Grid Station(TaskPipeline.Station station, int index, int count)
        {
            var stage = station.Stage;
            string color = stage == null ? "Muted" : stage.Status == "ok" ? "PathValid" :
                stage.Status == "fail" ? "Validation" : stage.Status == "run" ? "IconAccent" : "Muted";
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            var rail = new Border { Width = 2, HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, index == 0 ? 14 : 0, 0, 0) };
            if (index == count - 1) { rail.Height = 14; rail.VerticalAlignment = VerticalAlignment.Top; rail.Margin = new Thickness(0); }
            if (count <= 1) rail.Visibility = Visibility.Collapsed;
            rail.SetResourceReference(Border.BackgroundProperty, "StageGroup");
            row.Children.Add(rail);
            var number = Label(stage == null ? "…" : (index + 1).ToString("00"), color);
            number.HorizontalAlignment = HorizontalAlignment.Center;
            var node = new Border { Child = number, Height = 23, MinWidth = 23,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 4, 0, 0), CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1.5) };
            node.SetResourceReference(Border.BorderBrushProperty, color);
            node.SetResourceReference(Border.BackgroundProperty, "Canvas");
            row.Children.Add(node);

            var body = new StackPanel();
            var title = new DockPanel();
            if (stage != null)
            {
                string duration = stage.Status == "unknown" ? "" : UiText.Measure(TaskLog.FormatDuration(stage.DurMs)) + "   ·   ";
                var status = Label(duration + Localization.T(TaskLog.StageStatusText(stage)), color);
                status.Margin = new Thickness(8, 0, 0, 0);
                DockPanel.SetDock(status, Dock.Right);
                title.Children.Add(status);
            }
            title.Children.Add(Label((station.Depth > 0 ? "↳  " : "") +
                Localization.T(stage == null ? "操作记录" : stage.Name), "Ink", true));
            body.Children.Add(title);
            if (station.Notes.Count > 0) body.Children.Add(Label(string.Join("  ·  ", station.Notes), "Muted"));
            var tile = new Border { Child = body, Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(Math.Min(station.Depth, 4) * 14, 2, 0, 2), CornerRadius = new CornerRadius(6) };
            tile.SetResourceReference(Border.BackgroundProperty, "ControlFill");
            Grid.SetColumn(tile, 1);
            row.Children.Add(tile);
            return row;
        }
    }
}
