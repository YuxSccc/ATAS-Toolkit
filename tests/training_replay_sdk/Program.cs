using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using ATAS.Indicators;
using OFT.Rendering.Control;
using OFT.Rendering.Skia;
using SkiaSharp;
using TrainingPlanExport;
using Point = System.Drawing.Point;
using Size = System.Drawing.Size;

// Real ATAS indicator lifecycle and off-screen CPU render, fake chart and history.
// No existing workspace, broker, chart window, or network connection is used.
internal static class Program
{
    private static readonly string Home = Environment.GetEnvironmentVariable("ATAS_HOME") ?? @"D:\ATAS Platform";
    private static readonly DateTime Start = new(2025, 10, 1, 8, 0, 0, DateTimeKind.Utc);
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [STAThread]
    public static int Main(string[] args)
    {
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            var path = Path.Combine(Home, name.Name + ".dll");
            return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
        };
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await Verify(args); app.Shutdown(0); }
            catch (Exception e) { Console.Error.WriteLine(e); app.Shutdown(1); }
        }));
        return app.Run();
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task Verify(string[] args)
    {
        NativeLibrary.SetDllImportResolver(typeof(SKSurface).Assembly, (name, _, _) =>
            name.Contains("SkiaSharp") ? NativeLibrary.Load(Path.Combine(Home, @"runtimes\win-x64\native\libSkiaSharp.dll")) : 0);
        const int w = 740, h = 460;
        using var canvas = SKSurface.Create(new SKImageInfo(w,h));
        SkiaResourceCache? cache = null;
        ISkiaLayoutManager? layout = null;
        var provider = Fake.Make<ISkiaRenderSurface>((m,_)=>m.Name switch
        {
            "get_SkiaSurface" => canvas, "get_Size" => new Size(w,h), "get_ResourceCache" => cache,
            "get_LayoutManager" => layout, "get_IsInitialized" => true, "get_DpiScale" => 1.0,
            _ => Fake.Default(m.ReturnType)
        });
        cache = new SkiaResourceCache(provider);
        using var layouts = new BackendAgnosticSkiaLayoutManager(provider);
        layout = layouts;
        var context = new SkiaRenderContext(canvas.Canvas, provider, new Size(w,h));
        var area = new Rectangle(0,0,w,h);
        context.SetClip(area);
        var colors = Fake.Make<IChartColorsStore>((m,_)=>m.Name=="get_BaseBackgroundColor" ? Color.FromArgb(239,242,245) : Fake.Default(m.ReturnType));
        var panel = Fake.Make<IIndicatorContainer>((m,_)=>m.Name=="get_Region" ? area : Fake.Default(m.ReturnType));
        var mouse = new Point(201,180);
        var location = Fake.Make<IMouseLocationInfo>((m,_)=>m.Name switch
        {
            "get_LastPosition"=>mouse,"get_BarBelowMouse"=>mouse.X/40,_=>Fake.Default(m.ReturnType)
        });
        int[][] values = [[102,103,101,102],[106,107,100,99,101],[101,105,100],[100,106,94,103],[104,106,102,103]];
        var candles = values.Select((px,index) =>
        {
            var data = Fake.Make<IIntCandle>((m,_)=>m.Name switch
            {
                "get_BeginTime"=>Start.AddMinutes(index*5), "get_LastTime"=>Start.AddMinutes(index*5+5).AddTicks(-1),
                "get_Open"=>px[0],"get_Close"=>px[^1],"get_High"=>px.Max(),"get_Low"=>px.Min(),
                "get_Volume"=>(decimal)px.Length, _=>Fake.Default(m.ReturnType)
            });
            return new IndicatorCandle(Fake.Make<ISupportedPriceInfo>((m,_)=>Fake.Default(m.ReturnType)),data,1m);
        }).ToList();
        var pane = Fake.Make<IChartContainer>((m,a)=>m.Name switch
        {
            "get_FirstVisibleBarNumber"=>0, "get_LastVisibleBarNumber"=>4, "get_TotalBars"=>candles.Count,
            "get_BarsWidth"=>38m, "get_BarSpacing"=>2m, "GetXByBar"=>40*(int)a![0]!+((bool)a[1]! ? 0 : 20),
            "GetPriceByY"=>100m+(180-(int)a![0]!)/12m,"GetYByPrice"=>180-(int)(((decimal)a![0]!-100)*12),
            _=>Fake.Default(m.ReturnType)
        });
        var chart = Fake.Make<IChart>((m,_)=>m.Name switch
        {
            "get_ChartType"=>"TimeFrame", "get_TimeFrame"=>"M5", "get_PriceChartContainer"=>pane,
            "get_ColorsStore"=>colors,"get_MouseLocationInfo"=>location,_=>Fake.Default(m.ReturnType)
        });
        var instrument=Fake.Make<IInstrumentInfo>((m,_)=>m.Name switch
        {
            "get_Instrument"=>"GC_TEST", "get_Exchange"=>"Fixture", "get_TickSize"=>1m, _=>Fake.Default(m.ReturnType)
        });
        var ui = Environment.CurrentManagedThreadId;
        var requests = new List<(DateTime Begin, DateTime End, int Thread)>();
        Action<CumulativeTradesRequest,IEnumerable<CumulativeTrade>>? send = null;
        var online=Fake.Make<IOnlineDataProvider>((m,a)=>
        {
            switch(m.Name)
            {
                case "add_HistoricalCumulativeTrades": send+=(Action<CumulativeTradesRequest,IEnumerable<CumulativeTrade>>)a![0]!;break;
                case "remove_HistoricalCumulativeTrades": send-=(Action<CumulativeTradesRequest,IEnumerable<CumulativeTrade>>)a![0]!;break;
                case "RequestCumulativeTrades":
                    var r = (CumulativeTradesRequest)a![0]!;
                    requests.Add((r.BeginTime,r.EndTime,Environment.CurrentManagedThreadId));
                    var prints=values[1].Select((price,i)=>new MarketDataArg{Time=Start.AddMinutes(5).AddSeconds(i+1),Price=price,Volume=1}).ToList();
                    prints.Add(new MarketDataArg{Time=Start.AddMinutes(10),Price=150,Volume=1});
                    send!(r,[new CumulativeTrade{Ticks=prints}]);
                    break;
            }
            return Fake.Default(m.ReturnType);
        });
        var creator=Fake.Make<ICandleCreator>((m,_)=>m.Name=="get_Candles"?candles:Fake.Default(m.ReturnType));
        var series = new CandlePartSeries(creator,DataSeriesType.Close);
        var all = new ObservableCollection<CandlePartSeries>{series};
        using var indicator = new TrainingReplayIndicator
        {
            TrainingGroup=Guid.NewGuid().ToString("N"), FollowCursor=false, IncludeNativePlans=false,
            Level1Directory="", InitialBars=1, ProfitTicks=5, RiskTicks=5, Visible=true
        };
        indicator.DataProvider=Fake.Make<IIndicatorDataProvider>((m,_)=>m.Name switch
        {
            "get_ChartInfo"=>chart,"get_InstrumentInfo"=>instrument,"get_OnlineDataProvider"=>online,
            "get_CandlesDataSeries"=>all,"get_Panels"=>new ObservableCollection<string>(),_=>Fake.Default(m.ReturnType)
        });
        indicator.SourceDataSeries=series;
        indicator.Container=panel;
        var type=indicator.GetType();
        object? Field(string name)=>type.GetField(name,Private)!.GetValue(indicator);
        string Status()=>(string)Field("_message")!;
        void Paint()
        {
            canvas.Canvas.Clear(SKColors.DarkGray);
            type.GetMethod("OnRender",Private)!.Invoke(indicator,[context, DrawingLayouts.Final]);
            if (Field("_view")==null || indicator.LastReplayError.Length!=0)
                throw new Exception("Render failed: "+indicator.LastReplayError);
        }
        void Click(int x,int y)
        {
            mouse=new Point(x,y);
            var args=new RenderControlMouseEventArgs(RenderControlMouseButtons.Left,1,x,y,0,default);
            if(!indicator.ProcessMouseDown(args) || !indicator.ProcessMouseUp(args)) throw new Exception("Click ignored");
            Paint();
        }
        Point ButtonCenter(string action)
        {
            var map=Field("_view")!;
            var buttons=(IEnumerable)map.GetType().GetProperty("Buttons")!.GetValue(map)!;
            var button=buttons.Cast<object>().Single(b=>b.GetType().GetProperty("Action")!.GetValue(b)!.ToString()==action);
            var box=(Rectangle)button.GetType().GetProperty("Box")!.GetValue(button)!;
            return new Point(box.X+box.Width/2,box.Y+box.Height/2);
        }
        void Press(string action)
        {
            var center=ButtonCenter(action);
            Click(center.X,center.Y);
        }
        async Task VerifyReportGesture(string action)
        {
            var center = ButtonCenter(action);
            var other = ButtonCenter(action == "Statistics" ? "Export" : "Statistics");
            RenderControlMouseEventArgs Event(Point point) =>
                new(RenderControlMouseButtons.Left,1,point.X,point.Y,0,default);
            bool Idle() => (int)Field("_reportBusy")! == 0 && Field("_statistics") == null;
            mouse = center;
            Check(indicator.ProcessMouseDown(Event(center)) && Idle(), action+" does not queue a window on mouse-down");
            await Task.Delay(30);
            Paint();
            mouse = other;
            Check(indicator.ProcessMouseUp(Event(other)) && Idle(), action+" cancels release over a different button");
            mouse = center;
            Check(indicator.ProcessMouseDown(Event(center)) && Idle() && indicator.ProcessMouseUp(Event(center))
                && (int)Field("_reportBusy")! == 1 && !indicator.ProcessMouseUp(Event(center)),
                action+" queues exactly once on release over the same button");
            // Cancel before the queued dispatcher callback to keep this test offscreen.
            type.GetMethod("InvalidateResults",Private)!.Invoke(indicator,null);
            await Task.Delay(30);
            Check(Idle() && indicator.LastReplayError.Length == 0,action+" cancelled request leaves no window");
            Paint();
        }
        void Drag(int x,int from,int to)
        {
            RenderControlMouseEventArgs Event(int y) => new(RenderControlMouseButtons.Left,1,x,y,0,default);
            mouse=new Point(x,from);
            if (!indicator.ProcessMouseDown(Event(from))) throw new Exception("Missed price line");
            mouse=new Point(x,to);
            if (!indicator.ProcessMouseMove(Event(to))) throw new Exception("Missed drag");
            Paint();
            if (!indicator.ProcessMouseUp(Event(to))) throw new Exception("Missed release");
            Paint();
        }
        TrainingPlan Selected()
        {
            return Plans().Single(p=>p.Id==(string?)Field("_selected"));
        }
        TrainingPlan[] Plans()
        {
            var b=Field("_book")!;
            return (TrainingPlan[])b.GetType().GetProperty("Plans")!.GetValue(b)!;
        }
        var keyboardSource = new TestSource();
        bool DeleteKey()
        {
            var down = new KeyEventArgs(Keyboard.PrimaryDevice,keyboardSource,1,Key.Delete)
                { RoutedEvent = Keyboard.KeyDownEvent };
            var up = new KeyEventArgs(Keyboard.PrimaryDevice,keyboardSource,2,Key.Delete)
                { RoutedEvent = Keyboard.KeyUpEvent };
            var consumed = indicator.ProcessKeyDown(down);
            var released = indicator.ProcessKeyUp(up);
            Paint();
            return consumed && released && down.Handled && up.Handled;
        }
        async Task Wait(string expected)
        {
            for(var i=0;i<200 && !Status().Contains(expected);i++) await Task.Delay(10);
            Check(Status().Contains(expected),expected+" / "+Status()+" / "+indicator.LastReplayError);
            Paint();
        }
        Paint();
        var store=type.GetField("_store",Private)!;
        var temp=Path.Combine(AppContext.BaseDirectory,indicator.TrainingGroup);
        store.SetValue(indicator,Activator.CreateInstance(store.FieldType,temp,"test"));
        try
        {
            VerifyReportOwner(type, Check);
            await VerifyReportGesture("Statistics");
            Press("Start");
            using (var image=canvas.Snapshot())
            using (var pixels=SKBitmap.FromImage(image))
                Check(pixels.GetPixel(38,60)==SKColors.DarkGray && pixels.GetPixel(41,60).Red==239,"mask starts at first unrevealed candle");
            Press("Long");Click(260,180);
            await Wait("等待入场");
            Check(requests.Count==0,"placing simulated order did not read the next candle");
            var earlier = Selected();
            Press("Long");Click(280,192);
            await Wait("等待入场");
            var newer = Selected();
            Click(120,150);
            await Wait("等待入场");
            Check(Selected().Id==earlier.Id,"click inside overlapping plans selects the older plan");
            Check(DeleteKey() && Plans().Single().Id==newer.Id, "Delete removes only the selected older plan");
            Check(!DeleteKey() && Plans().Length==1, "no selected simulation leaves Delete to the chart");
            Press("Undo");Click(120,150);
            await Wait("等待入场");
            Check(Selected().Id==newer.Id && Plans().Length==2,"undo restores the deleted plan and both IDs");
            Press("CancelPending");await Wait("已撤单");
            Check(Selected().CancelledUtc==Start.AddMinutes(5) && Plans().Length==2,
                "cancelling keeps a record with the current decision time");
            Press("Undo");Click(120,150);Press("Delete");
            Click(120,150);await Wait("等待入场");
            Check(Selected().Id==earlier.Id && Plans().Length==1, "a body click selects without moving the order");
            Press("Next");
            await Wait("持仓中");
            Press("CancelPending");
            Check(Selected().CancelledUtc==null,"cancel is disabled after entry");
            Check(requests.Count==1 && requests[0].Begin==Start.AddMinutes(5) && requests[0].End==Start.AddMinutes(10)
                && requests[0].Thread!=ui,"only one off-thread five-minute ATAS request");
            Press("Next");
            await Wait("止盈 +5");
            if(args.Length>0) {using var snap=canvas.Snapshot(); using var png=snap.Encode(SKEncodedImageFormat.Png,100); File.WriteAllBytes(args[0],png.ToArray());}
            await VerifyReportGesture("Statistics");
            await VerifyReportGesture("Export");
            Press("Fold");Press("Back");
            await Wait("持仓中");
            Press("Expand");Press("Next");await Wait("止盈 +5");
            Check(requests.Count==1,"rewind clears outcome, re-advance reuses verified prints");
            Press("Delete");Press("Undo");
            Press("Exit");Press("Start");
            Check((int)Field("_cut")! == 2,"explicit exit preserves the resume position");
            Press("Exit");Press("Pick");Click(20,180);
            Press("Short");Press("AtClose");
            await Wait("持仓中");
            Check(Selected() is {IsLong:false, EntryPrice:102, TargetPrice:97, StopPrice:107},
                "manual anchor picker and short at the last revealed close");
            Drag(120,216,204);
            Check(Selected() is { EntryPrice:102, TargetPrice:98, StopPrice:107 }, "drag target only");
            Drag(120,156,168);
            Check(Selected() is { EntryPrice:101, TargetPrice:97, StopPrice:106 }, "drag entry moves both levels");
            Press("Undo");
            Click(120,156);
            Check(Selected() is { EntryPrice:102, TargetPrice:98, StopPrice:107 }, "undo reverts last edit");
            Press("Next");await Wait("止损 -5");
            Check(requests.Count==1,"a settled short with no conflict needs no more ticks");
            Press("Five");
            Check((int)Field("_cut")! == 3, "manual skip stops at the last complete candle");
            Press("Back");Press("Long");Press("AtClose");Press("Next");
            await Wait("顺序不明");
            Check(requests.Count==2 && requests[^1].Begin==Start.AddMinutes(15) && requests[^1].End==Start.AddMinutes(20),
                "a second conflict rejects the fake provider's old prints");
            Press("Back");await Wait("持仓中");Press("Next");await Wait("顺序不明");
            Check(requests.Count==2,"manual stepping does not flood a provider missing the requested candle");
        }
        finally
        {
            if(Directory.Exists(temp))
            {
                foreach(var file in Directory.EnumerateFiles(temp,"*.json")) File.Delete(file);
                Directory.Delete(temp);
            }
        }
    }

    private static void VerifyReportOwner(Type type, Action<bool,string> check)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var configure=type.GetMethod("ConfigureReportWindow", flags)!;
        var dashboard=new Window {ShowInTaskbar=false, ShowActivated=false};
        var chart=new Window {ShowInTaskbar=false, ShowActivated=false};
        var report=new Window {ShowInTaskbar=false, ShowActivated=false};
        try
        {
            Application.Current.MainWindow=dashboard;
            // Allocate an owner handle without displaying or activating either window.
            var handle=new WindowInteropHelper(chart).EnsureHandle();
            configure.Invoke(null,[report,chart]);
            check(handle!=IntPtr.Zero && report.Owner==chart && report.Owner!=Application.Current.MainWindow
                && report.WindowStartupLocation==WindowStartupLocation.CenterOwner && !report.Topmost,
                "a detached chart owns the modeless report instead of the dashboard");
            configure.Invoke(null,[report,null]);
            check(report.Owner==null && report.ShowInTaskbar &&
                report.WindowStartupLocation==WindowStartupLocation.CenterScreen,
                "unrecognized chart host leaves an independent taskbar entry");
        }
        finally
        {
            report.Close();
            chart.Close();
            dashboard.Close();
        }
    }
}

internal sealed class TestSource : PresentationSource
{
    public override System.Windows.Media.Visual RootVisual { get; set; } = null!;
    protected override System.Windows.Media.CompositionTarget GetCompositionTargetCore() => null!;
    public override bool IsDisposed => false;
}

public class Fake : DispatchProxy
{
    private Func<MethodInfo,object?[]?,object?> _handler=null!;
    public static T Make<T>(Func<MethodInfo,object?[]?,object?> handler) where T: class
    {
        var proxy=Create<T,Fake>();
        ((Fake)(object)proxy)._handler=handler;
        return proxy;
    }
    public static object? Default(Type type)=>!type.IsValueType || type==typeof(void)?null:Activator.CreateInstance(type);
    protected override object? Invoke(MethodInfo? method,object?[]? args)=>_handler(method!,args);
}
