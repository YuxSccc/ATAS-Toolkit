using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TrainingPlanExport;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var passed = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException("FAILED: " + name);
            passed++;
            Console.WriteLine("PASS: " + name);
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var t = new DateTime(2026, 11, 6, 9, 0, 0, DateTimeKind.Utc);
        var context = new ExportContext("GCZ6", "TimeFrame", "M1", 0.1m, -5, TrainingAnalysis.DecisionCloseOffset, t);
        var plans = new[] { new TrainingPlan("p1", true, t, t.AddMinutes(1), 4200, 4195, 4210, true, true) };
        var loaded = TrainingWindow.AllLoaded(Enumerable.Range(0, 60).Select(i =>
            new TrainingBar(i, t.AddMinutes(i), t.AddMinutes(i + 1), 4000, 4001, 3999, 4000, i != 59)).ToArray());
        var dialog = new TrainingExportDialog(context, plans, loaded, Array.Empty<TrainingWindow>());
        var root = (FrameworkElement)dialog.Content;
        root.Measure(new Size(844, 524));
        root.Arrange(new Rect(0, 0, 844, 524));
        root.UpdateLayout();
        app.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        var controls = Descendants(root).ToArray();
        var grid = controls.OfType<DataGrid>().Single();
        var range = grid.Items.Cast<RangeRow>().Single();
        Check(range.Start == "2026-11-06 17:00:00" && range.End == "2026-11-06 18:00:00" &&
            grid.Columns.Skip(1).All(col => col.Header.ToString()!.Contains("UTC+8")),
            "Beijing range values and labels are independent of chart timezone");
        Check(grid.Columns.Count == 3 && grid.ActualHeight >= 100, "range grid has editable label/start/end and usable height");
        var cellValues = Descendants(grid).OfType<TextBlock>().Select(x => x.Text).ToArray();
        Check(cellValues.Contains(range.Start) && cellValues.Contains(range.End), "WPF bindings display range values");
        var add = controls.OfType<Button>().Single(x => Equals(x.Content, "添加区间"));
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(grid.Items.Count == 2 && ((RangeRow)grid.Items[1]).Start == "2026-11-06 18:00:01", "new inclusive interval starts after previous boundary");
        grid.SelectedIndex = 1;
        controls.OfType<Button>().Single(x => Equals(x.Content, "删除选中区间")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(grid.Items.Count == 1, "remove interval does not remove chart drawings");
        var advanced = controls.OfType<Expander>().Single();
        Check(!advanced.IsExpanded && dialog.ReadSelection() is { EntryOffsetBars: 1, SelectedOnly: false, IncludeHidden: false },
            "default is a close decision with both filters off and advanced controls collapsed");
        advanced.IsExpanded = true;
        root.UpdateLayout();
        var advancedControls = Descendants(advanced).ToArray();
        var filters = advancedControls.OfType<CheckBox>().ToArray();
        var offset = advancedControls.OfType<TextBox>().Single();
        Check(filters.Length == 2 && filters.All(f => f.IsChecked == false) && offset.Text == "1",
            "advanced settings expose optional filters and one-bar offset");
        offset.Text = "0";
        foreach (var filter in filters) filter.IsChecked = true;
        Check(dialog.ReadSelection() is { EntryOffsetBars: 0, SelectedOnly: true, IncludeHidden: true },
            "legacy manual override and explicit drawing selection remain available");
        offset.Text = "1";
        foreach (var filter in filters) filter.IsChecked = false;
        advanced.IsExpanded = false;
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(controls.OfType<Button>().Any(b => Equals(b.Content, "查看统计")) &&
            dialog.ReadSelection() is { Windows.Count: 2, Path: null }, "multi-range statistics do not require a save path");
        controls.OfType<Button>().Single(b => Equals(b.Content, "使用全部已加载范围")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var request = dialog.ReadSelection();
        Check(request.Windows.Single().StartUtc == t && request.Windows.Single().EndUtc == t.AddHours(1),
            "restore entire loaded history and convert back from Beijing time");
        root.UpdateLayout();
        app.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        root.UpdateLayout();
        var restored = Descendants(grid).OfType<TextBlock>().Select(x => x.Text).ToArray();
        Check(restored.Contains(range.Start) && restored.Contains(range.End), "restored range is also visible in the grid");
        if (args.Length > 0)
        {
            var bitmap = new RenderTargetBitmap(844, 524, 96, 96, PixelFormats.Pbgra32);
            var background = new DrawingVisual();
            using (var dc = background.RenderOpen()) dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 844, 524));
            bitmap.Render(background);
            bitmap.Render(root);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(args[0]);
            png.Save(output);
            Console.WriteLine("Dialog layout saved: " + args[0]);
        }
        dialog.Close();
        var crossDay = new TrainingWindow("night", t.AddHours(6), t.AddHours(7).AddTicks(1234567));
        var empty = new TrainingExportDialog(context, Array.Empty<TrainingPlan>(), loaded, new[] { crossDay });
        var buttons = Descendants(Layout(empty, 844, 524)).OfType<Button>().ToArray();
        Check(empty.ReadSelection().Windows.Single() == loaded, "custom ranges do not replace the current loaded-history default");
        buttons.Single(b => Equals(b.Content, "上次自定义区间")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(empty.ReadSelection().Windows.Single() == crossDay,
            "previous ranges preserve fractional seconds across Beijing midnight");
        Check(buttons.Single(b => Equals(b.Content, "查看统计")).IsEnabled &&
            !buttons.Single(b => Equals(b.Content, "选择保存位置并导出 CSV")).IsEnabled,
            "an empty chart permits range editing without exporting an empty file");
        empty.Close();
        var replay = new TrainingExportDialog(context, plans, loaded, [crossDay], loaded.EndUtc, replayTool: true);
        var replayUi = Descendants(Layout(replay, 844, 524)).ToArray();
        Check(!replayUi.OfType<Button>().Any(b => b.Content?.ToString()?.Contains("CSV") == true),
            "replay range editor adjusts the displayed report without a second export action");
        var replayRange = replayUi.OfType<DataGrid>().Single().Items.Cast<RangeRow>().Single();
        Check(replay.ReadSelection().Windows.Single().EndUtc == loaded.EndUtc,
            "the last revealed close can be included in a replay report");
        replayRange.End = TrainingTime.Format(loaded.EndUtc.AddTicks(1));
        bool rejected = false;
        try { replay.ReadSelection(); }
        catch (ArgumentException e) when (e.Message.Contains("回放位置")) { rejected = true; }
        Check(rejected, "replay rejects even a fractional second past the current close");
        replayUi.OfType<Button>().Single(b => Equals(b.Content, "使用已回放范围"))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(replay.ReadSelection().Windows.Single() == loaded, "restore revealed range after invalid edit");
        replay.Close();
        var editing = false;
        var overview = new TrainingStatisticsWindow(() => editing = true);
        var results = SampleReport(t, request);
        var stats = TrainingStatistics.Calculate(results);
        var sample = context with { Instrument = "GC  ·  模拟样本" };
        int exports = 0;
        overview.Present(sample, request, stats, owner =>
        {
            if (ReferenceEquals(owner, overview)) exports++;
            return System.Threading.Tasks.Task.FromResult(false);
        });
        var body = Layout(overview, 948, 648);
        var chart = Descendants(body).OfType<EquityChart>().Single();
        Check(chart.ActualWidth > 700 && chart.ActualHeight > 180, "chart fills the report");
        var labels = Descendants(body).OfType<TextBlock>().Select(x => x.Text).ToArray();
        Check(labels.Any(x => x.Contains("2026-11-06 17:00:00") && x.Contains("UTC+8")),
            "statistics and CSV range use the same clock on a non-Beijing chart");
        Check(labels.Contains("做多") && labels.Contains("做空") && labels.Contains("逐笔夏普") &&
            labels.Contains(stats.EndValue.ToString("F4")) && labels.Any(x => x.Contains("持仓中 1") && x.Contains("同根止盈止损 1")),
            "window shows results, directions and counts for unsettled plans");
        Descendants(body).OfType<Button>().Single(b => Equals(b.Content, "调整区间")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(editing, "overview can return to range selection");
        if (args.Length > 1) RenderOverview(body, 948, 648, args[1]);
        Press("导出 CSV");
        Check(exports == 1 && Descendants(body).OfType<Button>().Single(b => Equals(b.Content, "导出 CSV")).IsEnabled,
            "export uses the statistics window as owner and remains available after cancelling save");
        void Press(string label) => Descendants(body).OfType<Button>().Single(b => Equals(b.Content, label))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(chart.ByTime && labels.Any(t => t.Contains("亚盘")) && labels.Any(t => t.Contains("欧盘")) &&
            labels.Any(t => t.Contains("美盘")), "time chart and session breakdown are the defaults");
        Press("按笔数");
        Press("按方向");
        Layout(overview, 948, 648);
        Check(!chart.ByTime && Math.Abs(chart.Fraction(1) - (double)stats.Curve[1].Closed / stats.Total.Closed) < 1e-9,
            "trade-count mode plots the same settlements by cumulative fills");
        if (args.Length > 2) RenderOverview(body, 948, 648, args[2]);
        Press("按时段");
        Press("按时间");
        var uneven = new EquityChart([new(0,1,0,t,0), new(1,1.02m,0,t.AddMinutes(2),2),
            new(2,1.01m,.01m,t.AddMinutes(3),-1), new(3,1.03m,0,t.AddHours(1),2)]);
        Check(chart.ByTime && Math.Abs(uneven.Fraction(2) - .05) < 1e-9 && uneven.Nearest(.04) == 1 &&
            uneven.Nearest(.06) == 2 && uneven.Nearest(1) == 3, "real duration preserves inactive gaps and hover selects nearest settlement");
        uneven.SetAxis(false);
        Check(Math.Abs(uneven.Fraction(2) - 2d/3) < 1e-9 && uneven.Nearest(.7) == 2, "hover follows the selected axis");
        if (args.Length > 3)
        {
            var across = results with { Rows = results.Rows.Select((r,i) =>
            {
                if (!r.CountsForStatistics) return r;
                int minutes = i < 16 ? 12+i*7 : i < 30 ? 450+(i-16)*3 : 805+(i-30)*12;
                var when = t.Date.AddMinutes(minutes);
                return r with { PlanStartBar = r.PlanStartBar with { OpenUtc = when.AddMinutes(-2), CloseUtc = when.AddMinutes(-1) },
                    EntryUtc = when, ExitUtc = when.AddMinutes(2) };
            }).ToArray() };
            var sampleRange = request with { Windows = [new TrainingWindow("模拟", t.Date, t.Date.AddHours(18))] };
            overview.Present(sample, sampleRange, TrainingStatistics.Calculate(across));
            var wide = Layout(overview, 948, 648);
            RenderOverview(wide, 948, 648, args[3]);
            overview.Present(sample, request, stats);
            body = Layout(overview, 948, 648);
            chart = Descendants(body).OfType<EquityChart>().Single();
        }
        Layout(overview, 762, 520);
        Check(chart.ActualHeight > 90, "chart remains visible at minimum size");
        foreach (var status in new[] { TradeStatus.SL, TradeStatus.TP, TradeStatus.OPEN })
        {
            var single = results with { Rows = new[] { results.Rows.First(x => x.Status == status) } };
            overview.Present(context, request, TrainingStatistics.Calculate(single));
            var content = Layout(overview, 762, 520);
            var curves = Descendants(content).OfType<EquityChart>();
            Check(status == TradeStatus.OPEN ? !curves.Any() && Descendants(content).OfType<TextBlock>().Any(x => x.Text.Contains("暂无可确定"))
                : curves.Single().ActualHeight > 90, $"replacing the preview handles {status}");
        }
        var repeat = TrainingAnalysis.Run(plans,
            [new(0, t, t.AddMinutes(1), 4212, 4212, 4211, 4211, true),
             new(1, t.AddMinutes(1), t.AddMinutes(2), 4211, 4212, 4199, 4200, true),
             new(2, t.AddMinutes(2), t.AddMinutes(3), 4200, 4210, 4198, 4209, true)],
            request.Windows, request.EntryOffsetBars, context.TickSize, false, false);
        overview.Present(context, request, TrainingStatistics.Calculate(repeat));
        var later = Layout(overview, 762, 520);
        Check(Descendants(later).OfType<TextBlock>().Any(x => x.Text.Contains("1 笔按最晚确认时间结算")) &&
            Descendants(later).OfType<EquityChart>().Single().ActualHeight > 90,
            "the curve identifies later confirmations even at minimum size");
        overview.Close();
        ArrowMaskChecks.Run(Check);
        app.Shutdown();
        Console.WriteLine($"{passed} training-export UI checks passed.");
    }

    private static AnalysisReport SampleReport(DateTime t, ExportRequest request)
    {
        decimal[] outcomes = [1.5m, -1, -1, 2, .8m, -1, 1.8m, 1.2m, -1, -1, -1, 2.5m, -1, 1.4m,
            1.2m, 2, -1, .7m, -1, 1.8m, -1, -1, -1, -1, 2, -1, 1.5m, 2.3m, .8m, -1, 1.1m,
            -1, 2.2m, 1.1m, -1, -1, 1.5m, -1, .9m, 1.6m, 1.3m, -1, -1, 2];
        var plans = new List<TrainingPlan>();
        var bars = new List<TrainingBar> { new(0, t, t.AddMinutes(1), 4000, 4010, 3990, 4000, true) };
        for (int i = 0; i < outcomes.Length; i++)
        {
            bool buy = i % 5 is 0 or 2 or 3;
            int sign = buy ? 1 : -1;
            decimal target = 4000 + sign * (outcomes[i] > 0 ? outcomes[i] : 2);
            decimal end = outcomes[i] > 0 ? target : 4000 - sign;
            plans.Add(new TrainingPlan(i.ToString(), buy, t.AddMinutes(i), t.AddMinutes(i + 1), 4000, 4000 - sign, target, false, true));
            bars.Add(new TrainingBar(i + 1, t.AddMinutes(i + 1), t.AddMinutes(i + 2), 4000, Math.Max(end, 4000), Math.Min(end, 4000), end, true));
        }
        var first = plans[0];
        plans.Add(first with { Id = "unfilled", EntryPrice = 3980, StopPrice = 3979, TargetPrice = 3982 });
        plans.Add(first with { Id = "open", StopPrice = 3960, TargetPrice = 4040 });
        plans.Add(first with { Id = "both", LeftUtc = t.AddMinutes(44), RightUtc = t.AddMinutes(45), StopPrice = 3999, TargetPrice = 4001 });
        for (int i = 45; i < 60; i++)
            bars.Add(new TrainingBar(i, t.AddMinutes(i), t.AddMinutes(i + 1), 4000, 4001, 3999, 4000, true));
        return TrainingAnalysis.Run(plans, bars, request.Windows, request.EntryOffsetBars, .1m, request.SelectedOnly, request.IncludeHidden);
    }

    private static FrameworkElement Layout(Window window, int width, int height)
    {
        var body = (FrameworkElement)window.Content;
        body.Measure(new Size(width, height));
        body.Arrange(new Rect(0, 0, width, height));
        body.UpdateLayout();
        return body;
    }

    private static void RenderOverview(FrameworkElement body, int width, int height, string path)
    {
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var dc = background.RenderOpen()) dc.DrawRectangle(ReportColors.Background, null, new Rect(0, 0, width, height));
        bitmap.Render(background);
        bitmap.Render(body);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        png.Save(file);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
