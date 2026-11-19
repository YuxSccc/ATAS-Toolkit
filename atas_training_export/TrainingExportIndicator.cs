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
[Description("Export final native Long/Short drawings to CSV, filtered by training ranges, with OHLC TP/SL evaluation.")]
public sealed class TrainingExportIndicator : Indicator
{
    private sealed record ButtonHit(Rectangle Bounds);
    private ButtonHit _hit = new(Rectangle.Empty);
    private readonly RenderFont _font = new("Microsoft YaHei", 10);
    private int _busy;
    private int _disposed;
    private bool _pressed;
    private string _status = "";
    private int _offsetBars;
    private int _offsetX = 12;
    private int _offsetY = 48;
    private IReadOnlyList<TrainingWindow> _lastWindows = Array.Empty<TrainingWindow>();
    private bool _selectedOnly;
    private bool _includeHidden;

    [Display(Name = "Entry offset bars", GroupName = "Export", Order = 10,
        Description = "Default 0: left edge starts the plan; entry is the first subsequent price touch. Use 3 only for legacy Bar Replay drawings with left extension 3.")]
    [NumericEditor(0.0, 5000.0)]
    [Range(0, 5000)]
    public int EntryOffsetBars { get => _offsetBars; set => _offsetBars = Math.Clamp(value, 0, 5000); }

    [Display(Name = "Button right offset", GroupName = "Display", Order = 10)]
    [NumericEditor(0.0, 3000.0)]
    [Range(0, 3000)]
    public int OffsetX { get => _offsetX; set { _offsetX = Math.Clamp(value, 0, 3000); RedrawChart(); } }

    [Display(Name = "Button top offset", GroupName = "Display", Order = 20)]
    [NumericEditor(0.0, 3000.0)]
    [Range(0, 3000)]
    public int OffsetY { get => _offsetY; set { _offsetY = Math.Clamp(value, 0, 3000); RedrawChart(); } }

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
        var container = Container;
        if (container is null) return;
        var region = container.Region;
        var text = Volatile.Read(ref _busy) == 0 ? "导出训练 CSV" : "正在导出…";
        var size = context.MeasureString(text, _font);
        var width = size.Width + 22;
        var height = size.Height + 14;
        if (region.Width < width + 8 || region.Height < height + 8) return;
        var x = Math.Clamp(region.Right - width - _offsetX, region.Left + 4, region.Right - width - 4);
        var y = Math.Clamp(region.Top + _offsetY, region.Top + 4, region.Bottom - height - 4);
        var box = new Rectangle(x, y, width, height);
        context.FillRectangle(Color.FromArgb(235, 30, 85, 120), box);
        context.DrawString(text, _font, Color.WhiteSmoke, x + 11, y + 7);
        Volatile.Write(ref _hit, new ButtonHit(box));
        var status = Volatile.Read(ref _status);
        if (status.Length > 0)
            context.DrawString(status, _font, Color.DarkTurquoise,
                new Rectangle(region.Left + 8, Math.Min(region.Bottom - 20, box.Bottom + 6), Math.Max(0, region.Width - 16), 22));
    }

    public override bool ProcessMouseDown(RenderControlMouseEventArgs e)
    {
        _pressed = false;
        if (e.Button == RenderControlMouseButtons.Left && Volatile.Read(ref _hit).Bounds.Contains(e.Location))
        {
            _pressed = true;
            QueueExport();
            return true;
        }
        return base.ProcessMouseDown(e);
    }

    public override bool ProcessMouseUp(RenderControlMouseEventArgs e)
    {
        if (_pressed) { _pressed = false; return true; }
        return base.ProcessMouseUp(e);
    }

    private void QueueExport()
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            Volatile.Write(ref _busy, 0);
            Volatile.Write(ref _status, "无法打开ATAS界面线程。");
            return;
        }
        dispatcher.BeginInvoke(new Action(async () => await ExportOnUi()));
    }

    private async Task ExportOnUi()
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var chart = ChartInfo ?? throw new InvalidOperationException("图表尚未准备好。");
            var info = InstrumentInfo ?? throw new InvalidOperationException("合约信息尚未准备好。");
            var barCount = CurrentBar;
            if (barCount < 1) throw new InvalidOperationException("请先加载训练区间的历史K线。");
            var plans = NativePositionReader.Capture(chart);
            if (plans.Count == 0) throw new InvalidOperationException("当前图表未发现已完成的原生做多/做空头寸。");
            var period = ChartPeriod.Parse(chart.ChartType, chart.TimeFrame);
            var captured = DateTime.UtcNow;
            var bars = new List<TrainingBar>(barCount);
            for (var i = 0; i < barCount; i++)
            {
                var candle = GetCandle(i);
                if (candle is null) throw new InvalidOperationException("历史K线尚未完整加载。");
                var open = DateTime.SpecifyKind(candle.Time, DateTimeKind.Utc);
                var end = DateTime.SpecifyKind(period.HasValue ? candle.Time + period.Value : candle.LastTime, DateTimeKind.Utc);
                var complete = period.HasValue ? end <= captured : i < barCount - 1;
                bars.Add(new TrainingBar(i, open, end, candle.Open, candle.High, candle.Low, candle.Close, complete));
            }
            var context = new ExportContext(info.Instrument, chart.ChartType, chart.TimeFrame, info.TickSize, info.TimeZone, _offsetBars, captured);
            var first = Math.Clamp(FirstVisibleBarNumber, 0, bars.Count - 1);
            var last = Math.Clamp(LastVisibleBarNumber, first, bars.Count - 1);
            var defaultEnd = bars[last].CloseUtc > bars[first].OpenUtc ? bars[last].CloseUtc : bars[first].OpenUtc.AddHours(1);
            var dialog = new TrainingExportDialog(context, plans, _lastWindows, bars[first].OpenUtc, defaultEnd, _selectedOnly, _includeHidden);
            var owner = Application.Current?.MainWindow;
            if (owner?.IsVisible == true) dialog.Owner = owner;
            if (dialog.ShowDialog() != true || dialog.Request is not { } request) return;
            _lastWindows = request.Windows;
            _offsetBars = request.EntryOffsetBars;
            _selectedOnly = request.SelectedOnly;
            _includeHidden = request.IncludeHidden;
            context = context with { EntryOffsetBars = request.EntryOffsetBars };
            var report = await Task.Run(() =>
            {
                var analyzed = TrainingAnalysis.Run(plans, bars, request.Windows, request.EntryOffsetBars,
                    context.TickSize, request.SelectedOnly, request.IncludeHidden);
                WriteCsvAtomically(request.Path, context, analyzed.Rows);
                return analyzed;
            });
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
            Volatile.Write(ref _status, "导出失败：" + cause.Message);
            MessageBox.Show(cause.Message, "训练导出失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
            if (Volatile.Read(ref _disposed) == 0) RedrawChart();
        }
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
        base.OnDispose();
    }
}
