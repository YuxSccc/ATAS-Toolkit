using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using ATAS.Indicators;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;
using Utils.Common.Logging;
using Size = System.Drawing.Size;

namespace AtasZoneAge;

[DisplayName("Rectangle Age Labels · 区域年龄")]
[Category("Custom")]
[Description("在原生右延矩形的右上方，显示距区域左侧时间锚点已经过了多久。")]
public sealed class RectangleAgeIndicator : Indicator
{
    private sealed record Frame(IChart Chart, string Instrument, AgeZone[] Zones);
    private readonly NativeZones _reader = new();
    private RenderFont _font = new("Microsoft YaHei", 9);
    private Frame? _frame;
    private DispatcherTimer? _timer;
    private int _disposed;
    private bool _readError;

    [Display(Name = "字号", GroupName = "显示")]
    [Range(7, 16)]
    public int FontSize
    {
        get => (int)_font.Size;
        set
        {
            int clamped = Math.Clamp(value, 7, 16);
            if (clamped == FontSize) return;
            Volatile.Write(ref _font, new RenderFont("Microsoft YaHei", clamped));
            RedrawChart();
        }
    }

    public RectangleAgeIndicator() : base(true)
    {
        DenyToChangePanel = true;
        DrawAbovePrice = true;
        EnableCustomDrawing = true;
        SubscribeToDrawingEvents(DrawingLayouts.Final);
        var series = (ValueDataSeries)DataSeries[0];
        series.VisualType = VisualMode.Hide;
        series.IsHidden = true;
    }

    protected override void OnInitialize()
    {
        base.OnInitialize();
        if (Application.Current?.Dispatcher is not { } dispatcher) return;
        dispatcher.BeginInvoke(new Action(() =>
        {
            if (Volatile.Read(ref _disposed) != 0 || _timer != null) return;
            _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += Refresh;
            _timer.Start();
            Refresh(null, EventArgs.Empty);
        }));
    }

    protected override void OnRecalculate()
    {
        Volatile.Write(ref _frame, null);
        base.OnRecalculate();
    }

    protected override void OnCalculate(int bar, decimal value) { }

    private void Refresh(object? sender, EventArgs args)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var previous = Volatile.Read(ref _frame);
        try
        {
            var chart = ChartInfo;
            string instrument = InstrumentInfo?.Instrument ?? "";
            if (chart != null && instrument.Length != 0)
            {
                var zones = _reader.Read(chart, UtcTime);
                _readError = false;
                if (previous != null && ReferenceEquals(previous.Chart, chart) && previous.Instrument == instrument &&
                    zones.AsSpan().SequenceEqual(previous.Zones)) return;
                Volatile.Write(ref _frame, new Frame(chart, instrument, zones));
                if (zones.Length != 0 || previous is { Zones.Length: > 0 }) RedrawChart();
                return;
            }
        }
        catch (Exception error)
        {
            if (!_readError) this.LogWarn($"Rectangle Age Labels: {error.GetBaseException().Message}");
            _readError = true;
        }
        Volatile.Write(ref _frame, null);
        if (previous is { Zones.Length: > 0 }) RedrawChart();
    }

    protected override void OnRender(RenderContext context, DrawingLayouts layout)
    {
        var frame = Volatile.Read(ref _frame);
        var chart = ChartInfo;
        if (frame is null || frame.Zones.Length == 0 || chart?.PriceChartContainer is not { } price ||
            !ReferenceEquals(frame.Chart, chart) || frame.Instrument != InstrumentInfo?.Instrument) return;
        var area = price.Region;
        if (area.Width < 8 || area.Height < 8) return;
        var font = Volatile.Read(ref _font);
        var textColor = chart.ColorsStore.AxisTextColor;
        bool startOfLevel = chart.ChartVisualMode is ChartVisualModes.Clusters or ChartVisualModes.Line;
        var sizes = new Dictionary<string, Size>(StringComparer.Ordinal);
        var candidates = new List<LabelCandidate>();
        foreach (var zone in frame.Zones)
        {
            if (!zone.ExtendLeft && zone.StartBar >= price.FirstVisibleBarNumber &&
                price.GetXByBar(zone.StartBar, true) >= area.Right) continue;
            int upper = price.GetYByPrice(zone.High, startOfLevel);
            int lower = price.GetYByPrice(startOfLevel ? zone.Low - price.Step : zone.Low, startOfLevel);
            if (Math.Min(upper, lower) >= area.Bottom || Math.Max(upper, lower) < area.Top) continue;
            if (!sizes.TryGetValue(zone.Text, out var size))
                sizes[zone.Text] = size = context.MeasureString(zone.Text, font);
            if (ZoneLabels.LabelY(area, upper, lower, size.Height) is { } y)
                candidates.Add(new LabelCandidate(zone.Text, y, size, zone.Start));
        }
        foreach (var label in ZoneLabels.Arrange(area, candidates))
            context.DrawString(label.Text, font, textColor, label.Location.X, label.Location.Y);
    }

    protected override void OnDispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        if (_timer is { } timer)
            timer.Dispatcher.BeginInvoke(new Action(() => { timer.Stop(); timer.Tick -= Refresh; }));
        Volatile.Write(ref _frame, null);
        base.OnDispose();
    }
}
