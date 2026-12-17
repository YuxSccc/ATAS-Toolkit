using System.Collections;
using System.Collections.ObjectModel;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Advanced_Time_And_Sales;
using Advanced_Time_And_Sales.Chartingg;
using ATAS.Indicators;
using CrossInstrumentDrawings;
using OFT.Platform.DrawingObjects;
using OFT.Rendering.Context;
using OFT.Rendering.Control;
using TrainingPlanExport;

internal sealed record Band(string Id, DateTime From, decimal A, DateTime To, decimal B, bool ExtendRight);
internal sealed record CursorInfo(DateTime? BarOpenUtc, decimal? Price);
internal sealed record State(int Width, DateTime RightBarUtc, int Offset, int TopTick, int PixelsPerTick,
    int MouseX, int MouseY, Band? Band, DateTime CutUtc, TrainingPlan[] Plans, string? Selected,
    ReplayUndo Undo, TrainingPlan? Preview, TrainingResult? Result, string Tool, bool Folded, string Message);

// All SDK objects here belong to this process. No ATAS window, real input, account or chart is attached.
internal sealed partial class ChartFixture : IDisposable
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly Rectangle Plot = new(0, 44, 1344, 760);
    internal static readonly Size Size = new(1440, 850);
    private static readonly Color Background = Color.FromArgb(244, 246, 249);
    private readonly Bar[] _bars;
    private readonly TrainingReplayIndicator _indicator;
    private readonly IMouseLocationInfo _mouse;
    private readonly NativeDrawingReader _reader = new();
    private readonly DrawingList _list = new();
    private readonly object _chartAdapter;
    private readonly Raster _raster = new(Size);
    private Point _pointer;
    public readonly ChartParameters View = new(new ChartTradingSettings())
    {
        BarsWidth = 72, OffsetX = 10, LastVisibleBarNumber = 18,
        UseAutoScale = false, CustomScale = 1, Step = 0.1
    };
    public int TopTick = 39250;
    public int PixelsPerTick = 3;
    public RectangleObj? Zone { get => _list.Zone; set => _list.Zone = value; }

    private sealed class DrawingList
    {
        public RectangleObj? Zone;
        public RectangleObj[] GetAllObjects(string _) => Zone == null ? [] : [Zone];
    }

    private int Stride => (int)View.BarsWidth + 4;
    private int X(int i, bool start = false) =>
        Plot.Right - View.OffsetX - (View.LastVisibleBarNumber - i + 1) * Stride + (start ? 0 : Stride / 2);
    private int Y(int ticks) => Plot.Top + (TopTick - ticks) * PixelsPerTick;
    private int Index(int x) => View.LastVisibleBarNumber -
        (int)Math.Floor((Plot.Right - View.OffsetX - 1 - x) / (double)Stride);
    private decimal Price(int y) => (TopTick - Math.Round((y - Plot.Top) / (decimal)PixelsPerTick)) / 10m;
    private int BarAt(DateTime open)
    {
        int index = Array.FindIndex(_bars, c => c.OpenUtc == open);
        return index >= 0 ? index : throw new InvalidDataException($"Missing bar {open:O}");
    }
    private FieldInfo Field(string name) => typeof(TrainingReplayIndicator).GetField(name, Private)
        ?? throw new MissingFieldException(name);
    private object? Read(string name) => Field(name).GetValue(_indicator);
    private void Set(string name, object? value) => Field(name).SetValue(_indicator, value);

    public ChartFixture(Bar[] bars, string? trainingRoot = null)
    {
        _bars = bars;
        var native = new { Data = new { Instrument = "GC", DrawingObjects = _list,
            Panels = Array.Empty<Advanced_Time_And_Sales.Indicators.other.IPanel>() } };
        _chartAdapter = new { ChartCore = native };
        _mouse = Fake.Make<IMouseLocationInfo>((m, _) => m.Name switch
        {
            "get_LastPosition" => _pointer,
            "get_BarBelowMouse" => Index(_pointer.X),
            "get_PriceBelowMouse" => Price(_pointer.Y),
            _ => Fake.Default(m.ReturnType)
        });
        var pane = Fake.Make<IChartContainer>((m, a) => m.Name switch
        {
            "get_FirstVisibleBarNumber" => Math.Max(0, Index(0)),
            "get_LastVisibleBarNumber" => View.LastVisibleBarNumber,
            "get_TotalBars" => bars.Length,
            "get_BarsWidth" => View.BarsWidth, "get_BarSpacing" => 4m,
            "GetXByBar" => X((int)a![0]!, (bool)a[1]!),
            "GetPriceByY" => Price((int)a![0]!),
            "GetYByPrice" => Y((int)((decimal)a![0]! * 10)),
            _ => Fake.Default(m.ReturnType)
        });
        var colors = Fake.Make<IChartColorsStore>((m, _) =>
            m.Name == "get_BaseBackgroundColor" ? Background : Fake.Default(m.ReturnType));
        var chart = Fake.Make<IChart>((m, _) => m.Name switch
        {
            "get_ChartType" => "TimeFrame", "get_TimeFrame" => "M5", "get_PriceChartContainer" => pane,
            "get_ColorsStore" => trainingRoot == null ? colors : View, "get_MouseLocationInfo" => _mouse, _ => Fake.Default(m.ReturnType)
        });
        ((Fake)(object)chart).ChartCore = native;
        var instrument = Fake.Make<IInstrumentInfo>((m, _) => m.Name switch
        {
            "get_Instrument" => "GC_TEST", "get_Exchange" => "Fixture", "get_TickSize" => 0.1m,
            _ => Fake.Default(m.ReturnType)
        });
        var candles = bars.Select(b => b.Candle()).ToList();
        var creator = Fake.Make<ICandleCreator>((m, _) => m.Name == "get_Candles" ? candles : Fake.Default(m.ReturnType));
        var series = new CandlePartSeries(creator, DataSeriesType.Close);
        var all = new ObservableCollection<CandlePartSeries> { series };
        var online = Fake.Make<IOnlineDataProvider>((m, _) => m.Name == "RequestCumulativeTrades"
            ? throw new InvalidOperationException("This test must remain offline") : Fake.Default(m.ReturnType));
        _indicator = new TrainingReplayIndicator
        {
            Microphone = RecordingAudioTests.OpenSynthetic,
            TrainingGroup = Guid.NewGuid().ToString("N"), GroupByDates = trainingRoot != null, TrainingStorage = trainingRoot,
            FollowCursor = false, IncludeNativePlans = false,
            QueryAtas = false, Level1Directory = "", StartBeijing = "2025-10-01 16:30",
            ProfitTicks = 25, RiskTicks = 55, PlanWidth = 4, Visible = true,
            DataProvider = Fake.Make<IIndicatorDataProvider>((m, _) => m.Name switch
            {
                "get_ChartInfo" => chart, "get_InstrumentInfo" => instrument, "get_OnlineDataProvider" => online,
                "get_CandlesDataSeries" => all, "get_Panels" => new ObservableCollection<string>(),
                _ => Fake.Default(m.ReturnType)
            }),
            SourceDataSeries = series,
            Container = Fake.Make<IIndicatorContainer>((m, _) => m.Name == "get_Region" ? Plot : Fake.Default(m.ReturnType))
        };
        RenderIndicator(_raster.Context);
        if (trainingRoot != null) return;
        var store = Field("_store");
        store.SetValue(_indicator, Activator.CreateInstance(store.FieldType,
            Path.Combine(AppContext.BaseDirectory, "synthetic-books"), _indicator.TrainingGroup));
    }

    private void RenderIndicator(RenderContext ctx)
    {
        typeof(TrainingReplayIndicator).GetMethod("OnRender", Private)!.Invoke(_indicator, [ctx, DrawingLayouts.Final]);
        var dedicated = _indicator.AllowHistoryChange && !string.IsNullOrWhiteSpace(_indicator.ReviewChannel);
        if ((Read("_view") == null) != dedicated || _indicator.LastReplayError.Length > 0)
            throw new InvalidOperationException("Indicator render failed " + _indicator.LastReplayError);
    }

    public static RectangleObj RectangleFor(Band b) => new()
    {
        Id = b.Id, _firstTime = b.From, _secondTime = b.To,
        TrueFirstPrice = b.A, TrueSecondPrice = b.B, ExtendRight = b.ExtendRight,
        AutoSetSecondPos = false, IsUnderCursor = false
    };

    public Band? ReadBand()
    {
        var result = _reader.Capture(_chartAdapter, Guid.Empty, "GC", false, DateTimeOffset.UnixEpoch);
        // A transiently filtered drawing is not evidence of deletion.
        if (result.SkippedObjects != 0) throw new InvalidDataException("Unstable rectangle, postpone snapshot");
        var s = result.Shapes.SingleOrDefault();
        return s == null ? null : new(s.Id, s.FirstTime, s.FirstPrice, s.SecondTime, s.SecondPrice, s.ExtendRight);
    }

    public State Observe()
    {
        var book = Read("_book")!;
        T Property<T>(string name) => (T)book.GetType().GetProperty(name)!.GetValue(book)!;
        if (!Property<bool>("Active")) throw new InvalidOperationException("Replay inactive");
        return new((int)View.BarsWidth, _bars[View.LastVisibleBarNumber].OpenUtc, View.OffsetX,
            TopTick, PixelsPerTick, _mouse.LastPosition.X, _mouse.LastPosition.Y, ReadBand(),
            Property<DateTime>("CutUtc"), Property<TrainingPlan[]>("Plans"), (string?)Read("_selected"),
            (ReplayUndo)Read("_undo")!, (TrainingPlan?)Read("_preview"), (TrainingResult?)Read("_selectedResult"),
            Read("_tool")!.ToString()!, (bool)Read("_folded")!, (string)Read("_message")!);
    }

    // Restore into a private playback fixture. This targets visual state, not an interactive trading session.
    public void Restore(State s)
    {
        View.BarsWidth = s.Width;
        View.LastVisibleBarNumber = BarAt(s.RightBarUtc);
        View.OffsetX = s.Offset;
        TopTick = s.TopTick;
        PixelsPerTick = s.PixelsPerTick;
        _pointer = new(s.MouseX, s.MouseY);
        Zone = s.Band == null ? null : RectangleFor(s.Band);
        Set("_book", Activator.CreateInstance(Field("_book").FieldType, true, s.CutUtc, s.Plans));
        Set("_selected", s.Selected);
        Set("_undo", s.Undo);
        Set("_preview", s.Preview);
        Set("_selectedResult", s.Result);
        Set("_tool", Enum.Parse(Field("_tool").FieldType, s.Tool));
        Set("_folded", s.Folded);
        Set("_message", s.Message);
    }

    public CursorInfo PointedAt()
    {
        int i = _mouse.BarBelowMouse;
        if (!Plot.Contains(_mouse.LastPosition) || i < 0 || i > (int)Read("_cut")!) return new(null, null);
        var panel = Read("_view")!;
        if (((Rectangle)panel.GetType().GetProperty("Panel")!.GetValue(panel)!).Contains(_pointer))
            return new(null, null);
        return new(_bars[i].OpenUtc, _mouse.PriceBelowMouse);
    }

    public async Task Settle()
    {
        for (int i = 0; Read("_work") != null && i < 500; i++) await Task.Delay(5);
        if (Read("_work") != null) throw new TimeoutException("Indicator still busy");
        RenderIndicator(_raster.Context);
    }

    public void Press(string action)
    {
        var map = Read("_view")!;
        var buttons = (IEnumerable)map.GetType().GetProperty("Buttons")!.GetValue(map)!;
        var button = buttons.Cast<object>().Single(b => b.GetType().GetProperty("Action")!.GetValue(b)!.ToString() == action);
        var box = (Rectangle)button.GetType().GetProperty("Box")!.GetValue(button)!;
        Click(new Point(box.X + box.Width / 2, box.Y + box.Height / 2));
    }

    public void PointAt(int bar, int ticks) => _pointer = new(X(bar), Y(ticks));
    public void Place(int bar, int ticks) => Click(new Point(X(bar), Y(ticks)));
    private RenderControlMouseEventArgs Args() => new(RenderControlMouseButtons.Left, 1, _pointer.X, _pointer.Y, 0, default);
    private void Click(Point p)
    {
        _pointer = p;
        if (!_indicator.ProcessMouseDown(Args()) || !_indicator.ProcessMouseUp(Args()))
            throw new InvalidOperationException("Fixture click missed");
    }

    public void DragStop(int from, int to)
    {
        PointAt(13, from);
        if (!_indicator.ProcessMouseDown(Args())) throw new InvalidOperationException("Stop handle missed");
        PointAt(13, to);
        if (!_indicator.ProcessMouseMove(Args())) throw new InvalidOperationException("Drag missed");
    }

    public void Release()
    {
        if (!_indicator.ProcessMouseUp(Args())) throw new InvalidOperationException("Release missed");
    }

    public void Dispose()
    {
        _indicator.Dispose();
        _raster.Dispose();
    }
}
