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
    bool SelectedOnly, bool IncludeHidden, string? Path = null);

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
    private readonly ExportContext _context;
    private readonly DateTime? _replayEnd;
    public ExportRequest? Request { get; private set; }

    public TrainingExportDialog(ExportContext context, IReadOnlyList<TrainingPlan> plans,
        TrainingWindow loaded, IReadOnlyList<TrainingWindow> previousCustomWindows, DateTime? replayEnd = null,
        bool replayTool = false)
    {
        _replayEnd = replayEnd;
        Title = "训练区间与筛选";
        Width = 880;
        Height = 560;
        MinWidth = 760;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _context = context;
        var root = new DockPanel { Margin = new Thickness(18), LastChildFill = true };
        Content = root;
        var header = new StackPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        header.Children.Add(new TextBlock
        {
            Text = $"{context.Instrument}  ·  {context.Timeframe}  ·  已读取 {plans.Count} 个多空头寸",
            FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10)
        });
        var chartZone = context.ChartUtcOffsetHours == TrainingTime.OffsetHours ? "" :
            $"当前图表使用 UTC{context.ChartUtcOffsetHours:+0.##;-0.##;0}。";
        header.Children.Add(new TextBlock
        {
            Text = (replayEnd.HasValue ? $"回放截止 {TrainingTime.Format(replayEnd)}。仅统计已揭示的 K 线。" : "默认使用图表全部已加载的 K 线。") +
                $"时间按北京时间（UTC+8）填写。{chartZone}",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 5)
        });
        var rule = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        header.Children.Add(rule);
        var advanced = new StackPanel { Margin = new Thickness(16, 6, 0, 0) };
        var entryPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        entryPanel.Children.Add(new TextBlock { Text = "左锚点后移根数", VerticalAlignment = VerticalAlignment.Center });
        _offset = new TextBox
        {
            Text = context.EntryOffsetBars.ToString(CultureInfo.InvariantCulture), Width = 60, Margin = new Thickness(5, 0, 12, 0),
            ToolTip = "默认 1，左锚点收盘决策。0 从左锚点当根开始。更大的值用于旧 BarReplay 图形。"
        };
        _offset.TextChanged += (_, _) => UpdateRule();
        UpdateRule();
        void UpdateRule()
        {
            rule.Text = int.TryParse(_offset.Text, out var offset) && offset is >= 0 and <= 5000
                ? offset == TrainingAnalysis.DecisionCloseOffset
                    ? "左锚点收盘决策。入场线等于收盘价时按收盘进场，其他挂单及所有止盈止损从下一根起算。"
                    : $"当前按左锚点后移 {offset} 根，从该根开始检查入场、止盈和止损。"
                : "请填写 0 到 5000 之间的后移根数。";
        }
        entryPanel.Children.Add(_offset);
        entryPanel.Children.Add(new TextBlock
        {
            Text = "默认 1 从下一根起算，0 包括左锚点当根。",
            VerticalAlignment = VerticalAlignment.Center
        });
        advanced.Children.Add(entryPanel);
        var filters = new StackPanel { Orientation = Orientation.Horizontal };
        _selected = new CheckBox
        {
            Content = $"只用手动选中的头寸图形（已选 {plans.Count(x => x.Selected)} 个）",
            ToolTip = "只处理点击按钮时在图表上选中的多空图形。与下单时间无关。",
            IsChecked = false, Margin = new Thickness(0, 0, 20, 0)
        };
        _hidden = new CheckBox
        {
            Content = $"包含手动隐藏的头寸图形（隐藏 {plans.Count(x => !x.Visible)} 个）",
            ToolTip = "默认跳过设置为隐藏的图形。滚动到屏幕外的图形仍会统计。",
            IsChecked = false
        };
        filters.Children.Add(_selected);
        filters.Children.Add(_hidden);
        advanced.Children.Add(filters);
        header.Children.Add(new Expander
        {
            Header = "高级设置", Content = advanced, Margin = new Thickness(0, 0, 0, 12),
            IsExpanded = context.EntryOffsetBars != TrainingAnalysis.DecisionCloseOffset
        });

        var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        footer.Children.Add(new TextBlock
        {
            Text = "训练统计只计入能确定止盈或止损的平仓单。未进场、未平仓和先后不明的计划会单独计数。\n" +
                (replayTool ? "仅在触价先后不明的 K 线核对逐笔。回放自建计划始终按左锚点收盘决策，后移设置仅适用于原生图形。" :
                    "使用 BarReplay 遮挡后续行情时，请将区间结束时间设为训练截止时间。"),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", MinWidth = 90, Padding = new Thickness(12, 6, 12, 6), IsCancel = true };
        cancel.Click += (_, _) => Close();
        var overview = new Button { Content = "查看统计", MinWidth = 125, Margin = new Thickness(12, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
        overview.Click += (_, _) => Confirm(saveCsv: false);
        var export = new Button { Content = "选择保存位置并导出 CSV", MinWidth = 180, Margin = new Thickness(12, 0, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
        export.IsEnabled = plans.Count > 0;
        export.Click += (_, _) => Confirm(saveCsv: true);
        actions.Children.Add(cancel);
        actions.Children.Add(overview);
        if (!replayTool) actions.Children.Add(export);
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
                ? lastEnd.AddSeconds(1).ToString(TrainingTime.TimestampFormat, CultureInfo.InvariantCulture)
                : TrainingTime.Format(loaded.StartUtc);
            _ranges.Add(new RangeRow { Label = $"区间{_ranges.Count + 1}", Start = start,
                End = ParseLocal(start, out var parsed) ? parsed.AddHours(1).ToString(TrainingTime.TimestampFormat, CultureInfo.InvariantCulture) : start });
        };
        var remove = new Button { Content = "删除选中区间", Margin = new Thickness(10, 0, 0, 0), Padding = new Thickness(10, 4, 10, 4) };
        remove.Click += (_, _) => { if (_grid.SelectedItem is RangeRow row) _ranges.Remove(row); };
        rangeActions.Children.Add(add);
        rangeActions.Children.Add(remove);
        void SetRanges(IEnumerable<TrainingWindow> windows)
        {
            _grid.CancelEdit(DataGridEditingUnit.Cell);
            _grid.CancelEdit(DataGridEditingUnit.Row);
            _ranges.Clear();
            foreach (var range in windows)
                _ranges.Add(new RangeRow { Label = range.Label, Start = TrainingTime.Format(range.StartUtc), End = TrainingTime.Format(range.EndUtc) });
        }
        var all = new Button { Content = replayEnd.HasValue ? "使用已回放范围" : "使用全部已加载范围", Margin = new Thickness(10, 0, 0, 0), Padding = new Thickness(10, 4, 10, 4) };
        all.Click += (_, _) => SetRanges(new[] { loaded });
        rangeActions.Children.Add(all);
        if (previousCustomWindows.Count > 0)
        {
            var previous = new Button { Content = "上次自定义区间", Margin = new Thickness(10, 0, 0, 0), Padding = new Thickness(10, 4, 10, 4) };
            previous.Click += (_, _) => SetRanges(previousCustomWindows);
            rangeActions.Children.Add(previous);
        }
        DockPanel.SetDock(rangeActions, Dock.Top);
        middle.Children.Add(rangeActions);
        foreach (var spec in new[] { ("区间名称", nameof(RangeRow.Label), 150.0), ("开始时间（UTC+8）", nameof(RangeRow.Start), 290.0), ("结束时间（UTC+8）", nameof(RangeRow.End), 290.0) })
            _grid.Columns.Add(new DataGridTextColumn
            {
                Header = spec.Item1, Binding = new Binding(spec.Item2) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
                Width = new DataGridLength(spec.Item3)
            });
        middle.Children.Add(_grid);
        SetRanges(new[] { loaded });
    }

    private static bool ParseLocal(string text, out DateTime result) => DateTime.TryParseExact(text.Trim(),
        new[] { "yyyy-MM-dd HH:mm:ss", TrainingTime.TimestampFormat, "yyyy-MM-dd HH:mm", "yyyy-MM-dd" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out result);

    private void Confirm(bool saveCsv)
    {
        try
        {
            var request = ReadSelection();
            string? path = saveCsv ? ChooseCsvPath(this, _context) : null;
            if (saveCsv && path is null) return;
            Request = request with { Path = path };
            DialogResult = true;
        }
        catch (ArgumentException error)
        {
            MessageBox.Show(this, error.Message, "检查训练范围", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    internal ExportRequest ReadSelection()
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
            if (_replayEnd.HasValue && TrainingTime.ToUtc(end) > _replayEnd.Value)
                throw new ArgumentException("结束时间超过了当前回放位置，请缩短区间或先推进回放。");
            windows.Add(new TrainingWindow(row.Label.Trim(), TrainingTime.ToUtc(start), TrainingTime.ToUtc(end)));
        }
        TrainingAnalysis.ValidateWindows(windows);
        return new ExportRequest(windows.AsReadOnly(), offset, _selected.IsChecked == true, _hidden.IsChecked == true);
    }

    internal static string? ChooseCsvPath(Window owner, ExportContext context)
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var initialDirectory = Path.Combine(documents, "ATASExports", "Training");
        var safeName = string.Concat(context.Instrument.Select(x => Path.GetInvalidFileNameChars().Contains(x) ? '_' : x));
        var save = new SaveFileDialog
        {
            Title = "保存训练 CSV", Filter = "CSV 文件 (*.csv)|*.csv", DefaultExt = ".csv", AddExtension = true,
            OverwritePrompt = true, FileName = $"training_{safeName}_{TrainingTime.FileStamp(context.CapturedUtc)}.csv",
            InitialDirectory = Directory.Exists(initialDirectory) ? initialDirectory : documents
        };
        return save.ShowDialog(owner) == true ? save.FileName : null;
    }
}
