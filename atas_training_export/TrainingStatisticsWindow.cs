using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace TrainingPlanExport;

internal static class ReportColors
{
    public static readonly SolidColorBrush Background = Solid(0x12, 0x18, 0x20);
    public static readonly SolidColorBrush Panel = Solid(0x19, 0x22, 0x2d);
    public static readonly SolidColorBrush Grid = Solid(0x34, 0x42, 0x50);
    public static readonly SolidColorBrush Text = Solid(0xee, 0xf3, 0xf8);
    public static readonly SolidColorBrush Secondary = Solid(0xa7, 0xb8, 0xc9);
    public static readonly SolidColorBrush Positive = Solid(0x4d, 0xdc, 0xbb);
    public static readonly SolidColorBrush Negative = Solid(0xff, 0x94, 0x89);
    public static readonly SolidColorBrush Curve = Solid(0x82, 0xbd, 0xf1);
    public static readonly SolidColorBrush Selection = Solid(0x31, 0x60, 0x89);

    private static SolidColorBrush Solid(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

internal sealed class TrainingStatisticsWindow : Window
{
    private readonly Action _editRanges;
    private bool _byTime = true, _bySession = true;
    private const string Unavailable = "—";

    public TrainingStatisticsWindow(Action editRanges)
    {
        _editRanges = editRanges;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 968;
        Height = 690;
        MinWidth = 780;
        MinHeight = 560;
        ShowInTaskbar = false;
        Background = ReportColors.Background;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        UseLayoutRounding = true;
    }

    public void Present(ExportContext context, ExportRequest request, TrainingStatistics stats,
        Func<Window, Task<bool>>? exportCsv = null)
    {
        Title = $"训练统计  ·  {context.Instrument}  {context.Timeframe}";
        var root = new DockPanel
        {
            Background = ReportColors.Background, LastChildFill = true,
            Margin = new Thickness(24, 19, 24, 16)
        };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 18) };
        if (exportCsv != null)
        {
            var save = new Button
            {
                Content = "导出 CSV", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(8, 0, 0, 0),
                MinWidth = 98, VerticalAlignment = VerticalAlignment.Center, IsEnabled = stats.Total.Plans > 0,
                Foreground = ReportColors.Background, Background = ReportColors.Curve, FontSize = 13,
                ToolTip = "导出本次统计区间和筛选下的所有计划，含未平仓和顺序不明的记录。"
            };
            save.Click += async (_, _) =>
            {
                save.IsEnabled = false;
                try
                {
                    if (await exportCsv(this)) save.Content = "已导出 CSV";
                }
                catch (Exception error)
                {
                    save.Content = "导出 CSV";
                    if (IsVisible) MessageBox.Show(this, error.GetBaseException().Message, "导出 CSV 失败",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
                finally { save.IsEnabled = true; }
            };
            DockPanel.SetDock(save, Dock.Right);
            header.Children.Add(save);
        }
        var edit = new Button
        {
            Content = "调整区间", Padding = new Thickness(16, 6, 16, 6),
            MinWidth = 98, VerticalAlignment = VerticalAlignment.Center,
            Foreground = ReportColors.Background, Background = ReportColors.Text, FontSize = 13
        };
        edit.Click += (_, _) => _editRanges();
        DockPanel.SetDock(edit, Dock.Right);
        header.Children.Add(edit);
        var identity = new StackPanel();
        identity.Children.Add(Text($"{context.Instrument}   ·   {context.Timeframe}", 21, ReportColors.Text, true));
        string Range(TrainingWindow window) => $"{TrainingTime.Format(window.StartUtc)} – {TrainingTime.Format(window.EndUtc)}";
        var windows = request.Windows.OrderBy(w => w.StartUtc).ToArray();
        var range = windows.Length == 1 ? Range(windows[0]) : $"{windows.Length} 个训练区间";
        var filters = (request.SelectedOnly ? "   ·   仅选中" : "") + (request.IncludeHidden ? "   ·   含隐藏" : "");
        var subtitle = Text($"{range}   UTC+8   ·   " +
            $"{stats.Total.Plans} 笔计划，{stats.Total.Closed} 笔已平仓{filters}", 12.5, ReportColors.Secondary);
        subtitle.ToolTip = string.Join(Environment.NewLine, windows.Select(w => $"{w.Label}   {Range(w)}"));
        subtitle.Margin = new Thickness(0, 4, 8, 0);
        identity.Children.Add(subtitle);
        header.Children.Add(identity);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var metrics = new UniformGrid { Rows = 1, Columns = 6, Margin = new Thickness(0, 0, 0, 18) };
        bool hasResults = stats.Total.Closed > 0;
        metrics.Children.Add(Metric("当前净值", hasResults ? stats.EndValue.ToString("F4") : Unavailable));
        metrics.Children.Add(Metric("累计盈亏", hasResults ? Signed(stats.Total.TotalR) : Unavailable, SignColor(stats.Total.TotalR)));
        metrics.Children.Add(Metric("胜率", Percent(stats.Total.WinRate)));
        metrics.Children.Add(Metric("盈亏比", Ratio(stats.Total.PayoffRatio), hint: "盈利单的平均 R ÷ 亏损单的平均绝对 R。需要同时有盈利和亏损。"));
        metrics.Children.Add(Metric("逐笔夏普", stats.Total.TradeSharpe?.ToString("F2") ?? Unavailable,
            hint: "每笔 R 的均值 ÷ 样本标准差。基准为零，未年化。至少两笔且标准差大于零时显示。"));
        metrics.Children.Add(Metric("最大回撤", hasResults ? stats.MaxDrawdown.ToString("0.00%") : Unavailable,
            stats.MaxDrawdown > 0 ? ReportColors.Negative : ReportColors.Text,
            "按已平仓净值相对历史峰值的最大跌幅计算。同一时刻平仓合并结算。"));
        DockPanel.SetDock(metrics, Dock.Top);
        root.Children.Add(metrics);

        var bottom = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        var tabs = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
        var description = Text("", 12, ReportColors.Secondary);
        description.VerticalAlignment = VerticalAlignment.Center;
        description.Margin = new Thickness(12, 0, 0, 0);
        var sessions = Breakdown(stats, true);
        var sides = Breakdown(stats, false);
        var sections = Switch("按时段", "按方向", _bySession, session =>
        {
            _bySession = session;
            sessions.Visibility = session ? Visibility.Visible : Visibility.Collapsed;
            sides.Visibility = session ? Visibility.Collapsed : Visibility.Visible;
            description.Text = session ? "按入场时间归属 · 北京时间 · 仅统计已平仓单" : "按计划方向汇总";
            description.ToolTip = session ? "按 CSV 的入场时间划分。无逐笔时，盘中触价沿用该根收盘时间估计。美盘跨午夜至次日 06:00。" : null;
        });
        tabs.Children.Add(sections);
        tabs.Children.Add(description);
        bottom.Children.Add(tabs);
        bottom.Children.Add(sessions);
        bottom.Children.Add(sides);
        var note = Text(Coverage(stats), 12.5, ReportColors.Secondary);
        note.TextWrapping = TextWrapping.Wrap;
        note.Margin = new Thickness(0, 6, 0, 0);
        bottom.Children.Add(note);
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);

        var pane = new DockPanel();
        var heading = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var chart = hasResults ? new EquityChart(stats.Curve) : null;
        var caption = Text("", 12, ReportColors.Secondary);
        caption.VerticalAlignment = VerticalAlignment.Center;
        caption.Margin = new Thickness(12, 0, 0, 0);
        if (chart != null)
        {
            var axis = Switch("按时间", "按笔数", _byTime, time =>
            {
                _byTime = time;
                chart.SetAxis(time);
                caption.Text = time ? "平仓时间 · 北京时间" : "累计平仓笔数";
                caption.ToolTip = time ? "从首笔已结算计划的决策到最后平仓，横轴按实际经过时间排列。悬停查看最近一次结算。" : "每笔等距，同时平仓合并结算。";
            });
            DockPanel.SetDock(axis, Dock.Right);
            heading.Children.Add(axis);
        }
        var title = Text("训练净值曲线", 15, ReportColors.Text, true);
        title.VerticalAlignment = VerticalAlignment.Center;
        heading.Children.Add(title);
        heading.Children.Add(caption);
        DockPanel.SetDock(heading, Dock.Top);
        pane.Children.Add(heading);
        var timing = stats.ConfirmedLater > 0 ? $"    ·    {stats.ConfirmedLater} 笔按最晚确认时间结算" : "";
        var basis = Text("初始净值 1.0000    ·    每笔 1R 固定为初始净值的 1%    ·    同时平仓合并结算    ·    未扣费用" + timing, 12, ReportColors.Secondary);
        basis.TextWrapping = TextWrapping.Wrap;
        basis.Margin = new Thickness(0, 8, 0, 0);
        DockPanel.SetDock(basis, Dock.Bottom);
        pane.Children.Add(basis);
        if (chart != null)
            pane.Children.Add(chart);
        else
        {
            var message = Text(stats.Total.Plans == 0 ? "当前范围没有训练计划，请调整区间或筛选条件。" :
                "暂无可确定结果的平仓单，请核对区间结束时间和已加载的 K 线。", 15, ReportColors.Secondary);
            message.VerticalAlignment = VerticalAlignment.Center;
            message.HorizontalAlignment = HorizontalAlignment.Center;
            pane.Children.Add(message);
        }
        root.Children.Add(new Border
        {
            Background = ReportColors.Panel, Padding = new Thickness(17, 13, 17, 12),
            CornerRadius = new CornerRadius(8), Child = pane
        });
        Content = root;
    }

    private static TextBlock Text(string value, double size, Brush color, bool bold = false) => new()
    {
        Text = value, FontSize = size, Foreground = color,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    private static StackPanel Metric(string name, string value, Brush? color = null, string? hint = null)
    {
        var panel = new StackPanel { ToolTip = hint };
        panel.Children.Add(Text(name, 12.5, ReportColors.Secondary));
        var number = Text(value, 23, color ?? ReportColors.Text, true);
        number.Margin = new Thickness(0, 2, 6, 0);
        number.ToolTip = hint ?? value;
        panel.Children.Add(number);
        return panel;
    }

    private static StackPanel Switch(string first, string second, bool initial, Action<bool> select)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        Button Option(string label)
        {
            var button = new Button
            {
                Content = label, Padding = new Thickness(12, 3, 12, 3), FontSize = 12.5,
                BorderThickness = new Thickness(0), MinWidth = 70,
                Foreground = ReportColors.Text, Margin = new Thickness(1, 0, 0, 0)
            };
            row.Children.Add(button);
            return button;
        }
        var a = Option(first);
        var b = Option(second);
        void Set(bool left)
        {
            a.Background = left ? ReportColors.Selection : ReportColors.Grid;
            b.Background = left ? ReportColors.Grid : ReportColors.Selection;
            select(left);
        }
        a.Click += (_, _) => Set(true);
        b.Click += (_, _) => Set(false);
        Set(initial);
        return row;
    }

    private static Grid Breakdown(TrainingStatistics stats, bool sessions)
    {
        var grid = new Grid();
        var titles = new[] { sessions ? "时段" : "方向", sessions ? "多 / 空" : "计划", "已平仓", "盈 / 亏", "胜率", "盈亏比", "逐笔夏普", "平均每笔", "累计盈亏" };
        for (int i = 0; i < titles.Length; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(
                sessions && i == 0 ? 143 : 1, sessions && i == 0 ? GridUnitType.Pixel : GridUnitType.Star) });
        AddRow(titles, null);
        if (sessions)
        {
            foreach (var group in stats.Sessions)
                AddSide($"{group.Name}   {group.Hours}", group.Metrics, $"{group.Long} / {group.Short}");
            AddSide("合计", stats.Total, $"{stats.Long.Closed} / {stats.Short.Closed}");
        }
        else
        {
            AddSide("做多", stats.Long);
            AddSide("做空", stats.Short);
            AddSide("合计", stats.Total);
        }
        return grid;

        void AddSide(string name, TradeMetrics side, string? counts = null) => AddRow(
            [name, counts ?? side.Plans.ToString(), side.Closed.ToString(), $"{side.Wins} / {side.Losses}",
             Percent(side.WinRate), Ratio(side.PayoffRatio), side.TradeSharpe?.ToString("F2") ?? Unavailable, Signed(side.AverageR),
             side.Closed > 0 ? Signed(side.TotalR) : Unavailable], side);

        void AddRow(string[] values, TradeMetrics? side)
        {
            int row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < values.Length; i++)
            {
                var color = side == null ? ReportColors.Secondary : i >= 7 ? SignColor(side.TotalR) : ReportColors.Text;
                int totalRow = sessions ? 4 : 3;
                var label = Text(values[i], row == 0 ? 12 : 13, color, row == totalRow);
                label.TextAlignment = i == 0 ? TextAlignment.Left : TextAlignment.Right;
                label.ToolTip = values[i];
                var cell = new Border
                {
                    BorderBrush = ReportColors.Grid, BorderThickness = new Thickness(0, 0, 0, row == 0 || row == totalRow - 1 ? 1 : 0),
                    Padding = new Thickness(0, 3, 0, 3), Child = label
                };
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, i);
                grid.Children.Add(cell);
            }
        }
    }

    private static string Coverage(TrainingStatistics stats)
    {
        var statuses = new List<string>();
        void Add(string name, int count)
        {
            if (count > 0) statuses.Add($"{name} {count}");
        }
        Add("未进场", stats.Pending);
        Add("已撤单", stats.Cancelled);
        Add("持仓中", stats.Open);
        Add("同根止盈止损", stats.AmbiguousBoth);
        Add("入场先后不明", stats.AmbiguousEntry);
        Add("参数无效", stats.Invalid);
        string text = statuses.Count == 0 ? "按已平仓的训练计划计算" : "未计入盈亏    " + string.Join("    ·    ", statuses);
        if (stats.IncompleteHistory > 0) text += $"    |    其中 {stats.IncompleteHistory} 笔历史未加载到区间末尾";
        if (stats.MissingHistory > 0) text += $"    |    图表另有 {stats.MissingHistory} 笔起点无法定位";
        return text;
    }

    private static Brush SignColor(decimal r) => r > 0 ? ReportColors.Positive : r < 0 ? ReportColors.Negative : ReportColors.Text;
    private static string Signed(decimal? r) => r is { } value ? value.ToString("+0.00;-0.00;0.00") + " R" : Unavailable;
    private static string Ratio(decimal? r) => r?.ToString("F2") ?? Unavailable;
    private static string Percent(decimal? r) => r?.ToString("0.0%") ?? Unavailable;
}
