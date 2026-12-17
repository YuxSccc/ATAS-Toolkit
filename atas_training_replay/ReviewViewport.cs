using System;
using System.Drawing;
using System.IO;
using Advanced_Time_And_Sales.Chartingg;
using ATAS.Indicators;

namespace TrainingPlanExport;

internal readonly record struct ReviewIndexes(int First, int Anchor, int Cut)
{
    public static ReviewIndexes Find(ReviewPosition target, int count, Func<int, DateTime> start,
        Func<int, decimal> close)
    {
        target.Validate();
        int Exact(DateTime time)
        {
            int i = ReplayRules.LastClosed(count, start, time);
            if (i < 0 || start(i) != time)
                throw new InvalidDataException($"图表缺少北京时间 {time.AddHours(8):yyyy-MM-dd HH:mm:ss} 的 K 线，请加载这段历史。");
            return i;
        }
        int first = Exact(target.FirstUtc);
        int cut = Exact(target.KnownUntilUtc.AddSeconds(-target.PeriodSeconds));
        int anchor = target.AnchorUtc is { } utc ? Exact(utc) : checked(first + target.ShownBars - 1);
        if (anchor < first || anchor > cut || anchor - first + 1 != target.ShownBars)
            throw new InvalidDataException("录制和当前图表的 K 线数量不一致，请核对合约、周期与交易时段。");
        if (target.AnchorClose is { } price && Math.Abs(close(anchor) - price) >= target.TickSize / 2)
            throw new InvalidDataException("同一时刻收盘价不符，已拒绝错月或行情不一致的截图。");
        return new(first, anchor, cut);
    }
}

// Only public view properties on the dedicated chart. No Seek, Save, drawing edits,
// trading manager calls or changes to the indicator list.
internal sealed class ReviewViewport
{
    private readonly record struct Presentation(ChartVisualModes Mode, FootprintVisualModes Visual,
        FootprintContentModes Content, FootprintColorSchemes Colors)
    {
        public static Presentation Read(IChart chart) =>
            new(chart.ChartVisualMode, chart.FootprintVisualMode, chart.FootprintContentMode, chart.FootprintColorScheme);

        public Presentation Requested(ReviewPosition p)
        {
            static T Parse<T>(string? name) where T : struct, Enum =>
                Enum.TryParse<T>(name, out var value) && Enum.IsDefined(value) && value.ToString() == name
                    ? value : throw new InvalidDataException($"此版本无法识别录制的显示模式 {name}。");
            var mode = Parse<ChartVisualModes>(p.Mode);
            return mode == ChartVisualModes.Clusters
                ? new(mode, Parse<FootprintVisualModes>(p.FootprintVisual),
                    string.IsNullOrEmpty(p.FootprintContent) ? Content : Parse<FootprintContentModes>(p.FootprintContent),
                    string.IsNullOrEmpty(p.FootprintColors) ? Colors : Parse<FootprintColorSchemes>(p.FootprintColors))
                : this with { Mode = mode };
        }

        public void Apply(IChart chart)
        {
            // Changing bar width alone does not run the ATAS mouse-zoom mode switch.
            // Set the mode first because it also changes the native bar spacing.
            if (chart.ChartVisualMode != Mode) chart.ChartVisualMode = Mode;
            if (chart.FootprintContentMode != Content) chart.FootprintContentMode = Content;
            if (chart.FootprintVisualMode != Visual) chart.FootprintVisualMode = Visual;
            if (chart.FootprintColorScheme != Colors) chart.FootprintColorScheme = Colors;
        }
    }

    private readonly Presentation _original, _requested;
    private readonly ChartParameters _settings;
    private readonly ChartCoordinates _coordinates;
    private readonly int _last, _offset;
    private readonly decimal _width, _high, _low;
    private readonly bool _manual;
    private readonly int _targetX;

    public ReviewViewport(IChart chart, ReviewPosition target, Rectangle area)
    {
        if (chart.ColorsStore is not ChartParameters settings ||
            chart.PriceChartContainer is not ChartCoordinates coordinates)
            throw new NotSupportedException("此 ATAS 图表类型未提供复盘视口接口。");
        _settings = settings;
        _coordinates = coordinates;
        _original = Presentation.Read(chart);
        _requested = _original.Requested(target);
        _last = settings.LastVisibleBarNumber;
        _offset = settings.OffsetX;
        _width = settings.BarsWidth;
        _high = coordinates.Maximum;
        _low = coordinates.Minimum;
        _manual = coordinates.IsAutoScaleDisabled;
        _targetX = TargetAnchor(target, area);
    }

    internal static int TargetAnchor(ReviewPosition target, Rectangle area)
    {
        var center = target.FirstX + (target.ShownBars - 1) * (target.BarWidth + target.Spacing);
        return area.Left + Math.Clamp((int)Math.Round(center * area.Width / target.Width), 1, area.Width - 1);
    }

    public void Set(ReviewPosition target, ReviewIndexes indexes, Rectangle area)
    {
        _requested.Apply(_coordinates);
        var stride = (target.BarWidth + target.Spacing) * area.Width / target.Width;
        _settings.BarsWidth = Math.Clamp(target.BarWidth * area.Width / target.Width, 0.05m, 5000m);
        // Spacing may be controlled by the template. Don't freeze a custom
        // width/spacing on the user's chart. Only compensate via normal zoom.
        for (int i = 0; i < 3; i++)
            _settings.BarsWidth = Math.Clamp(stride - _settings.SpacingBetweenBars, 0.05m, 5000m);
        _settings.LastVisibleBarNumber = indexes.Anchor;
        _settings.OffsetX = Math.Max(0, area.Right - _targetX -
            (int)Math.Round(_settings.BarsWidth / 2 + _settings.SpacingBetweenBars));
        _coordinates.IsAutoScaleDisabled = true;
        _coordinates.SetMaximumMinimum(target.Top, target.Bottom);
    }

    public void VerifyMode()
    {
        var actual = Presentation.Read(_coordinates);
        if (_requested.Mode != actual.Mode || _requested.Mode == ChartVisualModes.Clusters && _requested != actual)
            throw new InvalidOperationException($"ATAS 显示模式不匹配，要求 {_requested.Mode}/{_requested.Visual}，" +
                $"当前 {actual.Mode}/{actual.Visual}。已放弃截图。");
    }

    public bool Correct(int anchor)
    {
        int error = _coordinates.GetXByBar(anchor, false) - _targetX;
        int next = Math.Max(0, _settings.OffsetX + error);
        bool changed = Math.Abs(error) > 2 && next != _settings.OffsetX;
        if (changed) _settings.OffsetX = next;
        return changed;
    }

    public void Restore()
    {
        _original.Apply(_coordinates);
        _settings.BarsWidth = _width;
        _settings.LastVisibleBarNumber = _last;
        _settings.OffsetX = _offset;
        _coordinates.IsAutoScaleDisabled = _manual;
        if (_high > _low) _coordinates.SetMaximumMinimum(_high, _low);
    }
}
