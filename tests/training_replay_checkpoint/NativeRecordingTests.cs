using System.Reflection;
using System.Text.Json;
using Advanced_Time_And_Sales.Chartingg;
using Advanced_Time_And_Sales.Indicators.other;
using ATAS.Indicators;
using OFT.Platform.Core.Providers.Indicators;
using OFT.Platform.DrawingObjects;
using OFT.Platform.Indicators;
using OFT.Platform.Managers.Strategies.Chart;
using TrainingPlanExport;

internal static class NativeRecordingTests
{
    private static readonly DateTime First = new(2025, 10, 1, 8, 15, 0, DateTimeKind.Utc);
    private static readonly DateTime Second = First.AddMinutes(10);

    private sealed class Drawings
    {
        public List<DrawingObject> Objects { get; } = [];
        public bool Fail;
        public bool Unknown;
        public IEnumerable<object> GetAllObjects(string instrument) => Fail
            ? throw new InvalidOperationException("Synthetic unavailable collection") : Unknown ? [new object()] : Objects;
    }

    private sealed class DemoIndicator : Indicator
    {
        public string PrivateSetting => throw new InvalidOperationException("Do not inspect arbitrary settings");
        protected override void OnCalculate(int bar, decimal value) { }
    }

    private static void Assert(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    private static T Stub<T>() where T : class => Fake.Make<T>((m, _) => Fake.Default(m.ReturnType));

    private static T Finish<T>(T d) where T : TwoCoordinateDrawingObject
    {
        // An isolated test object never receives the native chart's second click.
        typeof(TwoCoordinateDrawingObject).GetField("_autoSetSecondPos", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(d, false);
        return d;
    }

    public static void Run()
    {
        var panel = new CustomIndicatorWrapper("price", Stub<IIndicatorManager>(), Stub<IChartStrategiesManager>(),
            Stub<IChartCore>(), Stub<IChart>());
        using var live = new DemoIndicator { Visible = true, CustomName = "visible" };
        using var hidden = new DemoIndicator { Visible = false, CustomName = "hidden" };
        panel.AddIndicator(live);
        panel.AddIndicator(hidden);

        var drawings = new Drawings();
        var chart = new { ChartCore = new { Data = new { Instrument = "TEST", DrawingObjects = drawings,
            Panels = new IPanel[] { panel } } } };
        var reader = new RecordingObjects();
        ObjectSample Read(bool indicators = false) => reader.Read(chart, indicators);
        var rect = new RectangleObj
        {
            Id = "zone", _firstTime = First, _secondTime = Second, TrueFirstPrice = 3915.5m,
            TrueSecondPrice = 3915m, ExtendRight = true, AutoSetSecondPos = false, IsUnderCursor = false, Visible = true
        };
        var trend = Finish(new TrendLine
        {
            Id = "trend", _firstTime = First, _secondTime = Second, TrueFirstPrice = 3910m, TrueSecondPrice = 3920m,
            LineRenderType = TrendLine.LineType.Ray, IsUnderCursor = false, Visible = true
        });
        var fibo = Finish(new FiboRetracement
        {
            Id = "fibo", _firstTime = First, _secondTime = Second, TrueFirstPrice = 3900m, TrueSecondPrice = 3920m,
            IsUnderCursor = false, Visible = true, ExtendLinesRight = true, Reverse = false, Show1 = true,
            Percentage1 = 0m, Show2 = true, ShowText2 = true, Percentage2 = 61.8m, Text2 = "custom",
            Show3 = true, Percentage3 = 100m, Show12 = false, Percentage12 = 150m
        });
        var ray = new HorizontalRay { Id = "ray", _firstTime = First, TruePrice = 3917.2m, IsUnderCursor = false, Visible = true };
        var h = new HLine { Id = "h", TruePrice = 3914.3m, IsUnderCursor = false, Visible = false };
        var v = new VerticalLine { Id = "v", _time = First, IsUnderCursor = false, Visible = true };
        drawings.Objects.AddRange([rect, trend, fibo, ray, h, v]);

        var initial = Read(true);
        var first = initial.Shapes ?? throw new InvalidOperationException(string.Join(", ", initial.Warnings));
        Assert(first.Length == 6 && initial.Warnings.Length == 0 &&
            first[0] is { Id: "zone", Right: true } && first[1] is { Kind: "Trend", Right: true, Left: false } &&
            first[3].Start == First && first[3].Start?.Kind == DateTimeKind.Utc &&
            first[4] is { Visible: false, Start: null } && first[5].Start == First,
            "production reader captures existing rectangles, trend, Fibonacci, horizontal ray, hidden and vertical lines");
        var inventory = initial.Indicators!;
        Assert(inventory.Length == 2 && inventory[0].Visible && !inventory[1].Visible &&
            inventory[0].Build == inventory[1].Build && inventory[0].Instance != inventory[1].Instance &&
            Read(true).Indicators!.SequenceEqual(inventory) && Read().Indicators == null,
            "indicator metadata is stable, includes hidden duplicates, and skips unrelated settings");
        var levels = first[2].Levels!;
        Assert(levels.Length == 12 && levels[0].Price == 3920m && levels[1] is
            { Price: 3907.64m, Show: true, ShowText: true, Text: "custom" } &&
            levels[2].Price == 3900m && levels[11] is { Price: 3890m, Show: false } && first[2].Right,
            "all twelve native Fibonacci levels, percentage points, extension and labels are preserved");
        Assert(ReferenceEquals(first, Read().Shapes), "no artificial drawing changes on identical reads");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(first);
        fibo.Reverse = true;
        trend.LineRenderType = TrendLine.LineType.TrendLine;
        trend.Ray = false;
        rect.TrueSecondPrice = 3914.5m;
        var changed = Read().Shapes!;
        Assert(changed[2].Levels![1].Price == 3912.36m && changed[2].Reverse && !changed[1].Right &&
            changed[0].Second == 3914.5m && bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(first)),
            "reverse and moved anchors leave previous serialized values unchanged");

        trend.IsUnderCursor = true;
        rect._firstTime = default;
        var editing = Read();
        Assert(ReferenceEquals(changed, editing.Shapes) && editing.Warnings.Length > 0,
            "incomplete and unanchored drawings do not become removals");
        trend.IsUnderCursor = false;
        rect._firstTime = First;
        drawings.Fail = true;
        var failed = Read(true);
        Assert(failed.Shapes == null && failed.Indicators?.Length == 2 &&
            failed.Warnings.Contains("drawings-unavailable"), "an unavailable collection is not an empty drawing list");
        drawings.Fail = false;
        drawings.Objects.Add(trend);
        Assert(Read().Shapes == null, "duplicate IDs do not overwrite a known drawing");
        drawings.Objects.RemoveAt(drawings.Objects.Count - 1);
        drawings.Objects.Remove(h);
        Assert(Read().Warnings.Contains("drawing-removal-unconfirmed"), "one missing drawing is provisional");
        drawings.Objects.Insert(4, h);
        Assert(ReferenceEquals(Read().Shapes, changed), "one-frame filtering retains previous geometry");
        drawings.Objects.Clear();
        drawings.Unknown = true;
        Assert(ReferenceEquals(Read().Shapes, changed) && ReferenceEquals(Read().Shapes, changed),
            "unrecognized objects with no trusted ID cannot cause deletion");
        drawings.Unknown = false;
        Assert(Read().Warnings.Contains("drawing-removal-unconfirmed"), "first empty read is provisional");
        drawings.Fail = true;
        Assert(Read().Shapes == null, "failed read interrupts the removal confirmation sequence");
        drawings.Fail = false;
        Assert(Read().Shapes!.Length == first.Length && Read().Shapes!.Length == 0,
            "two consecutive complete reads confirm deletion");
        var old = JsonSerializer.Deserialize<RecordedShape[]>(bytes)!;
        Assert(old[2].Levels![1].Price == 3907.64m && old[0].Second == 3915m,
            "geometry survives deleting all native test objects");
    }
}
