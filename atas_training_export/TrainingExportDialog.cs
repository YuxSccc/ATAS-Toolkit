using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;

namespace TrainingPlanExport;

public sealed record ExportRequest(IReadOnlyList<TrainingWindow> Windows, int EntryOffsetBars,
    bool SelectedOnly, bool IncludeHidden, string Path);

internal sealed class RangeRow
{
    public string Label { get; set; } = "";
    public string Start { get; set; } = "";
    public string End { get; set; } = "";
}

internal sealed class TrainingExportDialog : Window
{
    private readonly ObservableCollection<RangeRow> _ranges = new();
    private readonly DataGrid _grid;
    private readonly TextBox _offset;
    private readonly CheckBox _selected;
    private readonly CheckBox _hidden;
    private readonly double _timezone;
    private readonly string _instrument;
    public ExportRequest? Request { get; private set; }

    public TrainingExportDialog(ExportContext context, IReadOnlyList<TrainingPlan> plans,
        IReadOnlyList<TrainingWindow> previousWindows, DateTime defaultStart, DateTime defaultEnd,
        bool selectedOnly, bool includeHidden)
    {
        Title = "训练头寸导出 CSV";
        Width = 880;
        Height = 560;
        MinWidth = 760;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _timezone = context.ChartUtcOffsetHours;
        _instrument = context.Instrument;
        var root = new DockPanel { Margin = new Thickness(18), LastChildFill = true };
        Content = root;
        var header = new StackPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        header.Children.Add(new TextBlock
        {
            Text = $"{context.Instrument}  ·  {context.Timeframe}  ·  已读取 {plans.Count} 个多空头寸，其中 {plans.Count(x => x.Selected)} 个被选中",
            FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10)
        });
        header.Children.Add(new TextBlock
        {
            Text = $"时间按图表时区 UTC{_timezone:+0.##;-0.##;0} 填写，格式 yyyy-MM-dd HH:mm:ss。\n按计划起点筛选，含开始/结束。仅观察收盘不晚于本区间结束的完整K线；区间不写入CSV。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        });
        var entryPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        entryPanel.Children.Add(new TextBlock { Text = "左锚点后移根数：", VerticalAlignment = VerticalAlignment.Center });
        _offset = new TextBox
        {
            Text = context.EntryOffsetBars.ToString(CultureInfo.InvariantCulture), Width = 60, Margin = new Thickness(5, 0, 12, 0),
            ToolTip = "默认0：左锚点为计划生效起点，包含起点K线，向后查找首次触及入场价。旧Bar Replay图形按原左延伸根数校正；最早几根的截断须人工核对。"
        };
        entryPanel.Children.Add(_offset);
        entryPanel.Children.Add(new TextBlock
        {
            Text = "默认0：左侧为计划起点；从该根向后找首次触及入场价。",
            VerticalAlignment = VerticalAlignment.Center
        });
        header.Children.Add(entryPanel);
        var filters = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        _selected = new CheckBox { Content = "仅导出打开窗口前选中的头寸", IsChecked = selectedOnly, Margin = new Thickness(0, 0, 20, 0) };
        _hidden = new CheckBox { Content = "包含已隐藏的头寸", IsChecked = includeHidden };
        filters.Children.Add(_selected);
        filters.Children.Add(_hidden);
        header.Children.Add(filters);

        var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        footer.Children.Add(new TextBlock
        {
            Text = "右锚点不控制出场。未进场记PENDING；已进场未出场记OPEN；同根TP/SL记AMBIGUOUS_BOTH。\n入场与出场先后不明记AMBIGUOUS_ENTRY。计划起点来自左锚点，不是真实点击创建的电脑时间。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", MinWidth = 90, Padding = new Thickness(12, 6, 12, 6), IsCancel = true };
        cancel.Click += (_, _) => Close();
        var export = new Button { Content = "选择保存位置并导出", MinWidth = 180, Margin = new Thickness(12, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
        export.Click += Export;
        actions.Children.Add(cancel);
        actions.Children.Add(export);
        footer.Children.Add(actions);

        var middle = new DockPanel();
        root.Children.Add(middle);
        _grid = new DataGrid
        {
            AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false,
            SelectionMode = DataGridSelectionMode.Single, ItemsSource = _ranges, MinHeight = 100
        };
        var rangeActions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        var add = new Button { Content = "添加区间", Padding = new Thickness(10, 4, 10, 4) };
        add.Click += (_, _) =>
        {
            var previousEnd = _ranges.LastOrDefault()?.End;
            var start = previousEnd != null && ParseLocal(previousEnd, out var lastEnd)
                ? lastEnd.AddSeconds(1).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                : Local(defaultStart);
            _ranges.Add(new RangeRow { Label = $"区间{_ranges.Count + 1}", Start = start,
                End = ParseLocal(start, out var parsed) ? parsed.AddHours(1).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : start });
        };
        var remove = new Button { Content = "删除选中区间", Margin = new Thickness(10, 0, 0, 0), Padding = new Thickness(10, 4, 10, 4) };
        remove.Click += (_, _) => { if (_grid.SelectedItem is RangeRow row) _ranges.Remove(row); };
        rangeActions.Children.Add(add);
        rangeActions.Children.Add(remove);
        DockPanel.SetDock(rangeActions, Dock.Top);
        middle.Children.Add(rangeActions);
        foreach (var spec in new[] { ("区间名称", nameof(RangeRow.Label), 150.0), ("开始时间（图表时区）", nameof(RangeRow.Start), 290.0), ("结束时间（图表时区）", nameof(RangeRow.End), 290.0) })
            _grid.Columns.Add(new DataGridTextColumn
            {
                Header = spec.Item1, Binding = new Binding(spec.Item2) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
                Width = new DataGridLength(spec.Item3)
            });
        middle.Children.Add(_grid);
        foreach (var range in previousWindows)
            _ranges.Add(new RangeRow { Label = range.Label, Start = Local(range.StartUtc), End = Local(range.EndUtc) });
        if (_ranges.Count == 0)
            _ranges.Add(new RangeRow { Label = "区间1", Start = Local(defaultStart), End = Local(defaultEnd) });
    }

    private string Local(DateTime utc) => utc.AddHours(_timezone).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    private static bool ParseLocal(string text, out DateTime result) => DateTime.TryParseExact(text.Trim(),
        new[] { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out result);

    private void Export(object sender, RoutedEventArgs e)
    {
        try
        {
            _grid.CommitEdit(DataGridEditingUnit.Cell, true);
            _grid.CommitEdit(DataGridEditingUnit.Row, true);
            if (!int.TryParse(_offset.Text, out var offset) || offset < 0 || offset > 5000)
                throw new ArgumentException("左锚点后移根数应为0–5000的整数。");
            var windows = new List<TrainingWindow>();
            foreach (var row in _ranges)
            {
                if (!ParseLocal(row.Start, out var start) || !ParseLocal(row.End, out var end))
                    throw new ArgumentException("区间时间格式错误，请使用 yyyy-MM-dd HH:mm:ss。");
                windows.Add(new TrainingWindow(row.Label.Trim(), DateTime.SpecifyKind(start.AddHours(-_timezone), DateTimeKind.Utc),
                    DateTime.SpecifyKind(end.AddHours(-_timezone), DateTimeKind.Utc)));
            }
            TrainingAnalysis.ValidateWindows(windows);
            var initialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ATASExports", "Training");
            var safeName = string.Concat(_instrument.Select(x => Path.GetInvalidFileNameChars().Contains(x) ? '_' : x));
            var save = new SaveFileDialog
            {
                Title = "保存训练 CSV", Filter = "CSV 文件 (*.csv)|*.csv", DefaultExt = ".csv", AddExtension = true,
                OverwritePrompt = true, FileName = $"training_{safeName}_{DateTime.UtcNow:yyyyMMdd_HHmmss}.csv",
                InitialDirectory = Directory.Exists(initialDirectory) ? initialDirectory : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            };
            if (save.ShowDialog(this) != true) return;
            Request = new ExportRequest(windows.AsReadOnly(), offset, _selected.IsChecked == true, _hidden.IsChecked == true, save.FileName);
            DialogResult = true;
        }
        catch (ArgumentException error)
        {
            MessageBox.Show(this, error.Message, "检查导出范围", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
