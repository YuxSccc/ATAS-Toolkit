using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Advanced_Time_And_Sales.Indicators.other;
using ATAS.Indicators;
using CrossInstrumentDrawings;
using OFT.Platform.DrawingObjects;
using OFT.Rendering.Settings;
using MediaColor = System.Windows.Media.Color;

namespace TrainingPlanExport;

internal sealed record RecordedLevel(int Number, bool Show, decimal Percentage, decimal Price, int Argb, int Width,
    string Style, string? Text, int TextArgb, bool ShowText);
internal sealed record RecordedStroke(int Argb, int Width, string Style);
internal sealed record RecordedFont(string Family, int Size, bool Bold, bool Italic, bool Underline, bool Strikeout);

internal sealed record RecordedShape(string Id, string Kind, DateTime? Start, decimal? First, DateTime? End,
    decimal? Second, bool Left, bool Right, bool Visible, int Argb, int Width, string Style, bool Global,
    bool Locked, bool InPanel, int PanelId, int? FillArgb, string? Text, bool Reverse, RecordedLevel[]? Levels)
{
    public bool OnTimeFrame { get; init; }
    public bool BelowChart { get; init; }
    public bool Selected { get; init; }
    public int? AreaOpacity { get; init; }
    public RecordedStroke? MiddleLine { get; init; }
    public bool StartArrow { get; init; }
    public bool EndArrow { get; init; }
    public string? TextPosition { get; init; }
    public RecordedFont? Font { get; init; }
    public double? TextSize { get; init; }
    public int? PixelX { get; init; }
    public int? PixelY { get; init; }
    public bool? IsLong { get; init; }
    public decimal? EntryPrice { get; init; }
    public int? LossArgb { get; init; }
    public bool? ShowAxisLabel { get; init; }
    public bool ExtendOverSubCharts { get; init; }
}

internal sealed record RecordedIndicator(int Instance, string PanelId, bool PanelHidden, bool PanelCollapsed,
    string Name, string? Alias, bool Visible, string TypeName, string Module, string? Version, Guid Build);

// A null collection means "no authoritative update". An empty array is a confirmed empty collection.
internal sealed record ObjectSample(RecordedShape[]? Shapes, RecordedIndicator[]? Indicators, string[] Warnings);

/// <summary>
/// Use one reader per recording, on the chart dispatcher. Only detached values leave this method.
/// Never load assemblies or enumerate arbitrary plugin settings from the captured inventory.
/// </summary>
internal sealed class RecordingObjects
{
    private const int Limit = 10000;
    private readonly ConditionalWeakTable<Indicator, InstanceId> _instances = new();
    private sealed record InstanceId(int Value);
    private int _nextId;
    private object? _chart;
    private object? _core;
    private RecordedShape[] _previous = [];
    private Dictionary<string, RecordedShape> _known = new(StringComparer.Ordinal);
    private HashSet<string> _missing = new(StringComparer.Ordinal);

    public ObjectSample Read(object chart, bool includeIndicators)
    {
        var warnings = new List<string>();
        object data;
        try
        {
            if (!ReferenceEquals(chart, _chart))
            {
                _core = NativeChartAccess.ResolveCore(chart);
                _chart = chart;
                _previous = [];
                _known.Clear();
                _missing.Clear();
            }
            data = NativeChartAccess.Get(_core!, "Data") ?? throw new InvalidOperationException();
        }
        catch (Exception)
        {
            _missing.Clear();
            return new(null, null, ["chart-unavailable"]);
        }

        RecordedShape[]? shapes = null;
        RecordedIndicator[]? indicators = null;
        try
        {
            var objects = NativePositionReader.ChartObjects(data);
            shapes = ReadShapes(objects, warnings);
        }
        catch (Exception)
        {
            warnings.Add("drawings-unavailable");
        }
        if (shapes == null) _missing.Clear();
        if (includeIndicators)
        {
            try
            {
                if (NativeChartAccess.Get(data, "Panels") is not IEnumerable<IPanel> panels)
                    throw new InvalidOperationException();
                indicators = Inventory(panels);
            }
            catch (Exception)
            {
                warnings.Add("indicator-list-unavailable");
            }
        }
        return new(shapes, indicators, warnings.ToArray());
    }

    private RecordedIndicator[] Inventory(IEnumerable<IPanel> panels)
    {
        var result = new List<RecordedIndicator>();
        foreach (var panel in panels)
        {
            foreach (var indicator in panel.Indicators)
            {
                if (indicator.IsDisposed || result.Count >= Limit) throw new InvalidOperationException();
                // Name, CustomName, Visible and IsDisposed are non-virtual ATAS base properties.
                var type = indicator.GetType();
                var assembly = type.Assembly.GetName();
                var instance = _instances.GetValue(indicator, _ => new InstanceId(++_nextId));
                result.Add(new(instance.Value, panel.Id, panel.IsHidden, panel.Collapsed, indicator.Name,
                    indicator.CustomName, indicator.Visible, type.FullName ?? type.Name, assembly.Name ?? "",
                    assembly.Version?.ToString(), type.Module.ModuleVersionId));
            }
        }
        return result.ToArray();
    }

    private RecordedShape[]? ReadShapes(System.Collections.IEnumerable objects, List<string> warnings)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var next = new List<RecordedShape>(_previous.Length);
        var incomplete = 0;
        var unsupported = 0;
        var failed = 0;
        var count = 0;
        bool unknownIdentity = false;
        foreach (var item in objects)
        {
            if (++count > Limit)
            {
                warnings.Add("drawing-limit-exceeded");
                return null;
            }
            if (item is not DrawingObject d || item.GetType().Assembly != typeof(DrawingObject).Assembly)
            {
                unsupported++;
                unknownIdentity = true;
                continue;
            }

            var type = d.GetType();
            // Deliberately exclude trading objects, broker executions, account positions and order tools.
            if (type.Name is "OrderObject" or "MyTradeObject" or "PositionObject" or "OrderPlacer") continue;

            var id = d.Id;
            if (string.IsNullOrWhiteSpace(id))
            {
                incomplete++;
                continue;
            }
            if (!seen.Add(id))
            {
                warnings.Add("drawing-duplicate-id");
                return null;
            }
            _known.TryGetValue(id, out var prior);
            RecordedShape? value = null;
            try
            {
                if (!d.IsCompleted || d.IsUnderCursor) incomplete++;
                else if ((value = Describe(d, prior)) == null) unsupported++;
            }
            catch (Exception)
            {
                // An in-progress drag can expose incomplete anchors during an otherwise valid sample.
                failed++;
            }
            if (value != null && prior != null && value == prior) value = prior;
            if ((value ?? prior) is { } shape) next.Add(shape);
        }

        if (incomplete != 0) warnings.Add($"drawing-incomplete:{incomplete}");
        if (failed != 0) warnings.Add($"drawing-read-failed:{failed}");
        if (unsupported != 0) warnings.Add($"drawing-unsupported:{unsupported}");

        // One transient absence is not a deletion. Never confirm an absence in a failed or
        // incomplete sample. Keep a prior object in its old draw order while waiting for confirmation.
        var missing = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < _previous.Length; i++)
        {
            var old = _previous[i];
            if (seen.Contains(old.Id)) continue;
            if (!unknownIdentity && failed == 0 && incomplete == 0)
            {
                if (_missing.Contains(old.Id)) continue;
                missing.Add(old.Id);
            }
            next.Insert(Math.Min(i, next.Count), old);
        }
        if (missing.Count != 0) warnings.Add("drawing-removal-unconfirmed");
        _missing = missing;
        if (next.Count == _previous.Length && _previous.SequenceEqual(next)) return _previous;
        _previous = next.ToArray();
        _known = _previous.ToDictionary(x => x.Id, StringComparer.Ordinal);
        return _previous;
    }

    // The chart data, candles and anchors use the same UTC time base. Some native properties
    // return Unspecified Kind, which must not be converted through the workstation time zone.
    private static DateTime Anchor(DateTime value) => value == default
        ? throw new InvalidOperationException("Drawing has no time anchor")
        : DateTime.SpecifyKind(value, DateTimeKind.Utc);
    private static int Argb(MediaColor color) => color.A << 24 | color.R << 16 | color.G << 8 | color.B;
    private static RecordedFont? Font(FontSetting? f) => f == null ? null :
        new(f.FontFamily, f.Size, f.Bold, f.Italic, f.Underline, f.Strikeout);

    private static RecordedShape? Describe(DrawingObject d, RecordedShape? prior)
    {
        RecordedShape Shape(string kind, DateTime? start, decimal? first, DateTime? end, decimal? second,
            bool left, bool right, MediaColor color, int width, string style, MediaColor? fill = null,
            string? text = null, bool reverse = false, RecordedLevel[]? levels = null) =>
            new(d.Id, kind, start, first, end, second, left, right, d.Visible, Argb(color), width, style,
                d.IsGlobal, d.Locked, d.IsObjectInPanel, d.PanelID, fill is { } c ? Argb(c) : null,
                text, reverse, levels)
            {
                OnTimeFrame = d.VisibleOnCurrentTimeFrame,
                Selected = d.Selected,
                BelowChart = d.ShowBelowChart
            };

        switch (d)
        {
            case RectangleObj r:
                return Shape("Rectangle", Anchor(r._firstTime), r.TrueFirstPrice, Anchor(r._secondTime), r.TrueSecondPrice,
                    r.ExtendLeft, r.ExtendRight, r.Color, r.Width, r.Style.ToString(), r.AreaColor, r.Text) with
                {
                    AreaOpacity = r.AreaOpacility,
                    MiddleLine = r.MiddleLine is { Enabled: true, Value: { } pen }
                        ? new(Argb(pen.Color), pen.Width, pen.LineDashStyle.ToString()) : null,
                    TextPosition = $"{r.HorizontalPosition}/{r.VerticalPosition}"
                };
            case TrendLine t:
                return Shape("Trend", Anchor(t._firstTime), t.TrueFirstPrice, Anchor(t._secondTime), t.TrueSecondPrice,
                    t.LineRenderType == TrendLine.LineType.ExtendedLine,
                    t.LineRenderType != TrendLine.LineType.TrendLine || t.Ray, t.Color, t.Width, t.Style.ToString(),
                    t.TextBg, t.Text) with { StartArrow = t.StartLineAsArrow, EndArrow = t.EndLineAsArrow, Font = Font(t.TextStyle) };
            case FiboRetracement f:
                var levels = ReadLevels(f);
                if (prior?.Levels is { } previous && previous.SequenceEqual(levels)) levels = previous;
                return Shape("FiboRetracement", Anchor(f._firstTime), f.TrueFirstPrice, Anchor(f._secondTime),
                    f.TrueSecondPrice, f.ExtendLinesLeft, f.ExtendLinesRight, f.Color, f.Width, f.Style.ToString(),
                    reverse: f.Reverse, levels: levels) with { TextPosition = f.Textlocation.ToString(), Font = Font(f.TextStyle) };
            case HLine h when h.GetType() == typeof(HLine) || h.GetType() == typeof(HorizontalRay):
                bool ray = h is HorizontalRay;
                return Shape(ray ? "HorizontalRay" : "Horizontal", ray ? Anchor(h._firstTime) : null, h.TruePrice,
                    null, null, !ray, true, h.Color, h.Width, h.Style.ToString(), text: h.Text) with
                    { TextSize = h.TextSize, TextPosition = h.TextPos.ToString(), ShowAxisLabel = !h.HidePrice };
            case VerticalLine v when v.GetType() == typeof(VerticalLine):
                return Shape("Vertical", Anchor(v._time), null, null, null, false, false, v.Color, v.Width,
                    v.Style.ToString()) with { ShowAxisLabel = v.ShowTimeAxisLabel, ExtendOverSubCharts = v.ExtendOverSubCharts };
            case HighlightX x:
                return Shape("HighlightX", Anchor(x._firstTime), null, Anchor(x._secondTime), null, false,
                    false, x.Color, x.Width, x.Style.ToString(), x.AreaColor) with { AreaOpacity = x.AreaOpacility };
            case HighlightY y:
                return Shape("HighlightY", null, y.TrueFirstPrice, null, y.TrueSecondPrice, true, true,
                    y.Color, y.Width, y.Style.ToString(), y.AreaColor, y.Text) with
                    { AreaOpacity = y.AreaOpacility, Font = Font(y.FontSetting), TextPosition = y.TextPos.ToString() };
            case Label l:
                return Shape("Label", null, null, null, null, false, false, l.Color, 1, "Solid", text: l.Text)
                    with { PixelX = l.Location.X, PixelY = l.Location.Y, TextSize = l.TextSize };
            case DrawingPosition p:
                // This is the native simulated risk/reward drawing. Do not read account or quantity settings.
                return Shape("DrawingPosition", Anchor(p.FirstTime), p.TrueFirstPrice, Anchor(p.SecondTime), p.TrueThirdPrice,
                    false, false, p.MiddleLine, 1, "Solid", p.ProfitColor) with
                    { IsLong = p.LongPosition, EntryPrice = p.TrueSecondPrice, AreaOpacity = p.AreaOpacity,
                        LossArgb = Argb(p.LossColor), Font = Font(p.Font) };
            default: return null;
        }
    }

    private static RecordedLevel[] ReadLevels(FiboRetracement f)
    {
        // Native FiboRetracement uses percentage points (61.8, not 0.618). The second endpoint
        // anchors 0% and the first 100%, with the two prices swapped when Reverse is enabled.
        decimal zero = f.Reverse ? f.TrueFirstPrice : f.TrueSecondPrice;
        decimal hundred = f.Reverse ? f.TrueSecondPrice : f.TrueFirstPrice;
        RecordedLevel Level(int number, bool show, decimal pct, MediaColor color, int width, LineDashStyle style,
            string? text, MediaColor textColor, bool showText) =>
            new(number, show, pct, zero + (hundred - zero) * pct / 100m,
                Argb(color), width, style.ToString(), text, Argb(textColor), showText);

        return
        [
            Level(1, f.Show1, f.Percentage1, f.Color1, f.Width1, f.Style1, f.Text1, f.TextColor1, f.ShowText),
            Level(2, f.Show2, f.Percentage2, f.Color2, f.Width2, f.Style2, f.Text2, f.TextColor2, f.ShowText2),
            Level(3, f.Show3, f.Percentage3, f.Color3, f.Width3, f.Style3, f.Text3, f.TextColor3, f.ShowText3),
            Level(4, f.Show4, f.Percentage4, f.Color4, f.Width4, f.Style4, f.Text4, f.TextColor4, f.ShowText4),
            Level(5, f.Show5, f.Percentage5, f.Color5, f.Width5, f.Style5, f.Text5, f.TextColor5, f.ShowText5),
            Level(6, f.Show6, f.Percentage6, f.Color6, f.Width6, f.Style6, f.Text6, f.TextColor6, f.ShowText6),
            Level(7, f.Show7, f.Percentage7, f.Color7, f.Width7, f.Style7, f.Text7, f.TextColor7, f.ShowText7),
            Level(8, f.Show8, f.Percentage8, f.Color8, f.Width8, f.Style8, f.Text8, f.TextColor8, f.ShowText8),
            Level(9, f.Show9, f.Percentage9, f.Color9, f.Width9, f.Style9, f.Text9, f.TextColor9, f.ShowText9),
            Level(10, f.Show10, f.Percentage10, f.Color10, f.Width10, f.Style10, f.Text10, f.TextColor10, f.ShowText10),
            Level(11, f.Show11, f.Percentage11, f.Color11, f.Width11, f.Style11, f.Text11, f.TextColor11, f.ShowText11),
            Level(12, f.Show12, f.Percentage12, f.Color12, f.Width12, f.Style12, f.Text12, f.TextColor12, f.ShowText12)
        ];
    }
}
