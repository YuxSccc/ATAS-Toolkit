using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ATAS.Indicators;
using OFT.Attributes.Editors;
using OFT.Rendering.Context;
using OFT.Rendering.Control;
using OFT.Rendering.Tools;
using Rectangle = System.Drawing.Rectangle;

namespace TrainingPlanExport;

[DisplayName("Training Plan Export V1")]
[Category("Custom")]
[Description("查看训练净值与多空统计，或按训练区间导出原生多空头寸的模拟结果。")]
public sealed class TrainingExportIndicator : Indicator
{
    private sealed record ButtonHit(Rectangle Statistics, Rectangle Export);
    private static readonly ButtonHit NoButtons = new(Rectangle.Empty, Rectangle.Empty);
    private ButtonHit _hit = NoButtons;
    private TrainingStatisticsWindow? _statistics;
    private readonly object _arrowGate = new();
    private TrainingArrowMask? _arrows;
    private bool _hidePositionArrows;
    private string _arrowWarning = "";
    private long _retryArrowsAfter;
    private readonly RenderFont _font = new("Microsoft YaHei", 10);
    private int _busy;
    private int _disposed;
    private bool _pressed;
    private string _status = "";
    private int _offsetBars = TrainingAnalysis.DecisionCloseOffset;
    private int _offsetX = 12;
    private int _offsetY = 48;
    private IReadOnlyList<TrainingWindow> _customWindows = Array.Empty<TrainingWindow>();

    // Old ATAS workspaces persist EntryOffsetBars (often 3). Use a fresh settings key so
    // those saved offsets cannot silently override the close-decision default.
    [Display(Name = "从左锚点后第几根起算", GroupName = "Export", Order = 10,
        Description = "默认 1，左锚点收盘决策，下一根起算。0 包含左锚点当根。其他值仅用于校正旧图形。")]
    [NumericEditor(0.0, 5000.0)]
    [Range(0, 5000)]
    public int FirstEvaluationOffsetBars { get => _offsetBars; set => _offsetBars = Math.Clamp(value, 0, 5000); }

    [Display(Name = "Button right offset", GroupName = "Display", Order = 10)]
    [NumericEditor(0.0, 3000.0)]
    [Range(0, 3000)]
    public int OffsetX { get => _offsetX; set { _offsetX = Math.Clamp(value, 0, 3000); RedrawChart(); } }

    [Display(Name = "Button top offset", GroupName = "Display", Order = 20)]
    [NumericEditor(0.0, 3000.0)]
    [Range(0, 3000)]
    public int OffsetY { get => _offsetY; set { _offsetY = Math.Clamp(value, 0, 3000); RedrawChart(); } }

    [Display(Name = "隐藏多空结果箭头", GroupName = "Display", Order = 30,
        Description = "在本训练图临时隐藏原生多空图形的灰色结果箭头和额外结果底色。全局图形及选中时的盈亏文字不变。")]
    public bool HidePositionArrows
    {
        get => Volatile.Read(ref _hidePositionArrows);
        set
        {
            lock (_arrowGate)
            {
                if (_hidePositionArrows == value) return;
                Volatile.Write(ref _hidePositionArrows, value);
                _retryArrowsAfter = 0;
                _arrowWarning = "";
                if (!value) RestoreArrows();
            }
            RedrawChart();
        }
    }

    public TrainingExportIndicator() : base(true)
    {
        DenyToChangePanel = true;
        EnableCustomDrawing = true;
        DrawAbovePrice = true;
        SubscribeToDrawingEvents(DrawingLayouts.Final);
        ((ValueDataSeries)DataSeries[0]).VisualType = VisualMode.Hide;
    }

    protected override void OnCalculate(int bar, decimal value) { }

    protected override void OnRender(RenderContext context, DrawingLayouts layout)
    {
        if (HidePositionArrows && ChartInfo is { } chart) ApplyArrowMask(chart);
        var region = Container?.Region ?? Rectangle.Empty;
        const string statsText = "训练统计", exportText = "导出 CSV";
        var statsSize = context.MeasureString(statsText, _font);
        var exportSize = context.MeasureString(exportText, _font);
        var width = statsSize.Width + exportSize.Width + 37;
        var height = Math.Max(statsSize.Height, exportSize.Height) + 12;
        if (region.Width < width + 8 || region.Height < height + 8)
        {
            Volatile.Write(ref _hit, NoButtons);
            return;
        }
        var x = Math.Clamp(region.Right - width - _offsetX, region.Left + 4, region.Right - width - 4);
        var y = Math.Clamp(region.Top + _offsetY, region.Top + 4, region.Bottom - height - 4);
        var statsBox = new Rectangle(x, y, statsSize.Width + 18, height);
        var exportBox = new Rectangle(statsBox.Right + 1, y, exportSize.Width + 18, height);
        context.FillRectangle(Color.FromArgb(240, 17, 104, 100), statsBox);
        context.FillRectangle(Color.FromArgb(235, 30, 85, 120), exportBox);
        context.DrawString(statsText, _font, Color.WhiteSmoke, statsBox.Left + 9, y + 6);
        context.DrawString(exportText, _font, Color.WhiteSmoke, exportBox.Left + 9, y + 6);
        Volatile.Write(ref _hit, new ButtonHit(statsBox, exportBox));
        var status = Volatile.Read(ref _arrowWarning);
        if (status.Length == 0) status = Volatile.Read(ref _status);
        if (status.Length > 0)
            context.DrawString(status, _font, Color.DarkTurquoise,
                new Rectangle(region.Left + 8, Math.Min(region.Bottom - 20, exportBox.Bottom + 6), Math.Max(0, region.Width - 16), 22));
    }

    private void ApplyArrowMask(object chart)
    {
        lock (_arrowGate)
        {
            if (!_hidePositionArrows || Volatile.Read(ref _disposed) != 0 || Environment.TickCount64 < _retryArrowsAfter) return;
            try
            {
                if (!ReferenceEquals(_arrows?.Chart, chart))
                {
                    RestoreArrows();
                    _arrows = new TrainingArrowMask(chart);
                }
                _arrows!.Apply();
                _arrowWarning = "";
            }
            catch (Exception e)
            {
                // An incompatible chart must never disable the read-only export or statistics.
                var incompatible = e is NotSupportedException;
                _retryArrowsAfter = incompatible ? long.MaxValue : Environment.TickCount64 + 2000;
                _arrowWarning = incompatible ? "当前 ATAS 版本暂不支持隐藏箭头" : "暂时无法隐藏多空箭头";
                RestoreArrows();
            }
        }
    }

    private void RestoreArrows()
    {
        var arrows = _arrows;
        _arrows = null;
        try { arrows?.Dispose(); }
        catch (Exception) { _arrowWarning = "恢复多空箭头失败，请重新加载图表"; }
    }

    public override bool ProcessMouseDown(RenderControlMouseEventArgs e)
    {
        Volatile.Read(ref _arrows)?.Invalidate();
        _pressed = false;
        var hit = Volatile.Read(ref _hit);
        bool export = hit.Export.Contains(e.Location);
        if (e.Button == RenderControlMouseButtons.Left && (export || hit.Statistics.Contains(e.Location)))
        {
            _pressed = true;
            QueueAnalysis(chooseRanges: export);
            return true;
        }
        return base.ProcessMouseDown(e);
    }

    public override bool ProcessMouseUp(RenderControlMouseEventArgs e)
    {
        Volatile.Read(ref _arrows)?.Invalidate();
        if (_pressed) { _pressed = false; return true; }
        return base.ProcessMouseUp(e);
    }

    private void QueueAnalysis(bool chooseRanges)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            Volatile.Write(ref _busy, 0);
            Volatile.Write(ref _status, "无法打开ATAS界面线程。");
            return;
        }
        dispatcher.BeginInvoke(new Action(async () => await AnalyzeOnUi(chooseRanges)));
    }

    private async Task AnalyzeOnUi(bool chooseRanges)
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var chart = ChartInfo ?? throw new InvalidOperationException("图表尚未准备好。");
            var info = InstrumentInfo ?? throw new InvalidOperationException("合约信息尚未准备好。");
            var barCount = CurrentBar;
            if (barCount < 1) throw new InvalidOperationException("请先加载训练区间的历史K线。");
            var plans = NativePositionReader.Capture(chart);
            var period = ChartPeriod.Parse(chart.ChartType, chart.TimeFrame);
            var captured = DateTime.UtcNow;
            var simulationClock = UtcTime;
            var bars = new List<TrainingBar>(barCount);
            for (var i = 0; i < barCount; i++)
            {
                var candle = GetCandle(i);
                if (candle is null) throw new InvalidOperationException("历史K线尚未完整加载。");
                var open = DateTime.SpecifyKind(candle.Time, DateTimeKind.Utc);
                var end = DateTime.SpecifyKind(period.HasValue ? candle.Time + period.Value : candle.LastTime, DateTimeKind.Utc);
                var complete = period.HasValue && simulationClock > DateTime.UnixEpoch
                    ? end <= simulationClock : i < barCount - 1;
                bars.Add(new TrainingBar(i, open, end, candle.Open, candle.High, candle.Low, candle.Close, complete));
            }
            var context = new ExportContext(info.Instrument, chart.ChartType, chart.TimeFrame, info.TickSize,
                info.TimeZoneOffset.TotalHours, _offsetBars, captured);
            var loaded = TrainingWindow.AllLoaded(bars);
            ExportRequest request;
            if (chooseRanges)
            {
                var dialog = new TrainingExportDialog(context, plans, loaded, _customWindows);
                var owner = _statistics is { IsActive: true } ? _statistics : Application.Current?.MainWindow;
                if (owner?.IsVisible == true) dialog.Owner = owner;
                if (dialog.ShowDialog() != true || dialog.Request is null || Volatile.Read(ref _disposed) != 0) return;
                request = dialog.Request;
                if (request.Windows.Count != 1 || request.Windows[0].StartUtc != loaded.StartUtc ||
                    request.Windows[0].EndUtc != loaded.EndUtc)
                    _customWindows = request.Windows;
                _offsetBars = request.EntryOffsetBars;
                context = context with { EntryOffsetBars = request.EntryOffsetBars };
            }
            else
            {
                request = new ExportRequest(new[] { loaded }, _offsetBars, false, false);
            }
            Volatile.Write(ref _status, "");
            var (report, stats) = await Task.Run(() =>
            {
                var result = TrainingAnalysis.Run(plans, bars, request.Windows, request.EntryOffsetBars, context.TickSize,
                    request.SelectedOnly, request.IncludeHidden);
                if (request.Path is { } path) WriteCsvAtomically(path, context, result.Rows);
                return (result, request.Path == null ? TrainingStatistics.Calculate(result) : null);
            });
            if (Volatile.Read(ref _disposed) != 0) return;
            if (stats != null)
            {
                ShowStatistics(context, request, stats);
                return;
            }
            var summary = $"已导出 {report.Rows.Count} 笔：TP {report.Rows.Count(x => x.Status == TradeStatus.TP)}，SL {report.Rows.Count(x => x.Status == TradeStatus.SL)}，" +
                $"未进场 {report.Rows.Count(x => x.Status == TradeStatus.PENDING)}，未出场 {report.Rows.Count(x => x.Status == TradeStatus.OPEN)}，" +
                $"TP/SL顺序不明 {report.Rows.Count(x => x.Status == TradeStatus.AMBIGUOUS_BOTH)}，入场先后不明 {report.Rows.Count(x => x.Status == TradeStatus.AMBIGUOUS_ENTRY)}，" +
                $"参数无效 {report.Rows.Count(x => x.Status == TradeStatus.INVALID_PLAN)}。";
            if (report.MissingPlanHistory > 0) summary += $"\n{report.MissingPlanHistory} 个头寸无法唯一定位计划起点，请核对已加载历史和后移根数。";
            Volatile.Write(ref _status, $"已导出 {report.Rows.Count} 笔训练计划");
            MessageBox.Show(summary + "\n\n" + request.Path, "训练导出完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception error)
        {
            var cause = error is System.Reflection.TargetInvocationException { InnerException: { } inner } ? inner : error;
            if (Volatile.Read(ref _disposed) == 0)
                MessageBox.Show(cause.Message, "训练记录处理失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
            if (Volatile.Read(ref _disposed) == 0) RedrawChart();
        }
    }

    private void ShowStatistics(ExportContext context, ExportRequest request, TrainingStatistics stats)
    {
        if (_statistics == null)
        {
            var window = new TrainingStatisticsWindow(() => QueueAnalysis(chooseRanges: true));
            if (Application.Current?.MainWindow is { IsVisible: true } owner) window.Owner = owner;
            window.Closed += (_, _) => _statistics = null;
            _statistics = window;
        }
        _statistics.Present(context, request, stats);
        if (_statistics.WindowState == WindowState.Minimized) _statistics.WindowState = WindowState.Normal;
        if (!_statistics.IsVisible) _statistics.Show();
        _statistics.Activate();
    }

    private static void WriteCsvAtomically(string path, ExportContext context, IReadOnlyList<TrainingResult> rows)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, ".training-export-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = new StreamWriter(stream, new UTF8Encoding(true), 4096, leaveOpen: true))
                    TrainingCsv.Write(writer, context, rows);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    protected override void OnDispose()
    {
        Volatile.Write(ref _disposed, 1);
        lock (_arrowGate) RestoreArrows();
        Application.Current?.Dispatcher.BeginInvoke(new Action(() => _statistics?.Close()));
        base.OnDispose();
    }
}
