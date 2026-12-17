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
            TrainingGroup=Guid.NewGuid().ToString("N"), GroupByDates=false, FollowCursor=false, IncludeNativePlans=false,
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
            var other = ButtonCenter("TogglePlans");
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
        bool UndoKey(ModifierKeys modifiers = ModifierKeys.Control, IInputElement? focus = null,
            bool alreadyHandled = false, bool checkRepeat = false, Key key = Key.Z)
        {
            var down = new KeyEventArgs(Keyboard.PrimaryDevice, keyboardSource, 1, key)
                { RoutedEvent = Keyboard.KeyDownEvent, Handled = alreadyHandled };
            var consumed = indicator.ProcessChartKey(down, modifiers, focus, false);
            if (consumed && checkRepeat)
            {
                var plans = Plans();
                var repeat = new KeyEventArgs(Keyboard.PrimaryDevice, keyboardSource, 2, key)
                    { RoutedEvent = Keyboard.KeyDownEvent };
                Check(indicator.ProcessChartKey(repeat, modifiers, focus, true) && repeat.Handled &&
                    ReferenceEquals(plans, Plans()), "holding Ctrl+Z consumes repeats without undoing more edits");
            }
            var up = new KeyEventArgs(Keyboard.PrimaryDevice, keyboardSource, 3, key)
                { RoutedEvent = Keyboard.KeyUpEvent };
            var released = indicator.ProcessKeyUp(up);
            if (consumed != released || down.Handled != (consumed || alreadyHandled) || up.Handled != released)
                throw new Exception("Unbalanced hotkey routing");
            Paint();
            return consumed;
        }
        async Task Wait(string expected)
        {
            for(var i=0;i<200 && !Status().Contains(expected);i++) await Task.Delay(10);
            Check(Status().Contains(expected),expected+" / "+Status()+" / "+indicator.LastReplayError);
            Paint();
        }
        async Task WaitOverlay()
        {
            for(int i = 0; i < 300 && Field("_outcomeWork") != null; i++) await Task.Delay(10);
            if(Field("_outcomeWork") != null) throw new TimeoutException("Outcome rendering stalled");
            Paint();
        }
        object[] Hits(string kind, string id)
        {
            var view = Field("_view")!;
            var items = (IEnumerable)view.GetType().GetProperty(kind)!.GetValue(view)!;
            return items.Cast<object>().Where(item =>
                ((TrainingPlan)item.GetType().GetProperty("Plan")!.GetValue(item)!).Id == id).ToArray();
        }
        bool HasLevel(string id, string level) => Hits("Handles", id)
            .Any(item => item.GetType().GetProperty("Kind")!.GetValue(item)!.ToString() == level);
        bool BodyAt(string id, int x, int y) => Hits("Bodies",id)
            .Any(item => ((Rectangle)item.GetType().GetProperty("Box")!.GetValue(item)!).Contains(x,y));
        void Snapshot(string name)
        {
            if (args.Length < 3) return;
            using var snap = canvas.Snapshot();
            using var png = snap.Encode(SKEncodedImageFormat.Png,100);
            File.WriteAllBytes(Path.Combine(args[2],name+".png"),png.ToArray());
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
            var panelButtons = (IEnumerable)Field("_view")!.GetType().GetProperty("Buttons")!.GetValue(Field("_view"))!;
            var actions = panelButtons.Cast<object>().Select(b =>
                b.GetType().GetProperty("Action")!.GetValue(b)!.ToString()).ToHashSet();
            Check(actions.Contains("RecordWithMic") && actions.Contains("Statistics") && actions.Contains("TogglePlans") &&
                !actions.Overlaps(["Export", "Three", "Record", "Bookmark", "Delete"]),
                "compact chart panel keeps microphone recording, statistics and visibility");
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
            (SKColor Profit, SKColor Risk, SKColor Entry) Overlap()
            {
                Paint();
                using var image = canvas.Snapshot();
                using var pixels = SKBitmap.FromImage(image);
                // x=120 is the gold replay boundary after advancing two bars.
                return (pixels.GetPixel(130,150), pixels.GetPixel(130,210), pixels.GetPixel(130,192));
            }
            var normalFill = Overlap();
            if (args.Length > 1)
            {
                using var image = canvas.Snapshot();
                using var png = image.Encode(SKEncodedImageFormat.Png, 100);
                File.WriteAllBytes(args[1], png.ToArray());
            }
            Check(indicator.PlanTransparency == 91 && normalFill.Profit.Red is >= 180 and <= 185 &&
                normalFill.Risk.Green is >= 197 and <= 202, "overlapping plans use lighter profit and risk fills");
            var bookBeforeHide = Field("_book");
            var undoBeforeHide = (ReplayUndo)Field("_undo")!;
            Press("TogglePlans");
            var noPlans = Overlap();
            Check(indicator.HidePlans && Field("_selected") == null &&
                noPlans.Profit == new SKColor(239,242,245) && noPlans.Risk == noPlans.Profit &&
                noPlans.Entry == noPlans.Profit && Plans().All(p =>
                    Hits("Handles", p.Id).Length == 0 && Hits("Bodies", p.Id).Length == 0),
                "hide removes every body, line, tag and hit region but retains the replay mask");
            Snapshot("hidden");
            Press("Long"); Press("Undo");
            Check(ReferenceEquals(undoBeforeHide, Field("_undo")), "toggle preserves the Ctrl+Z boundary");
            // Delete belongs to ATAS here, so only the shortcut boundary can change.
            Check(!DeleteKey() && !UndoKey() && Field("_tool")!.ToString()=="Normal" &&
                ReferenceEquals(bookBeforeHide, Field("_book")) &&
                ReferenceEquals(undoBeforeHide.Steps, ((ReplayUndo)Field("_undo")!).Steps),
                "hidden plans cannot be edited and hiding preserves book and edit history");
            await VerifyReportGesture("Statistics");
            Press("TogglePlans");
            Check(!indicator.HidePlans && HasLevel(newer.Id,"Entry") && HasLevel(earlier.Id,"Stop") &&
                ReferenceEquals(bookBeforeHide, Field("_book")), "unhide restores both overlapping plans");
            Click(120,150); await Wait("等待入场");
            Check(Selected().Id == newer.Id, "no hidden selection survives the toggle");
            indicator.PlanTransparency = 100;
            var linesOnly = Overlap();
            Check(linesOnly.Profit == new SKColor(239,242,245) && linesOnly.Risk == linesOnly.Profit &&
                linesOnly.Entry == normalFill.Entry && linesOnly.Entry != linesOnly.Profit,
                "100% transparency hides both fills and preserves the entry line");
            Click(120,150);
            await Wait("等待入场");
            indicator.PlanTransparency = 91;
            Check(Selected().Id==earlier.Id,"click inside overlapping plans selects the older plan");
            Check(DeleteKey() && Plans().Single().Id==newer.Id, "Delete removes only the selected older plan");
            Check(!UndoKey(ModifierKeys.None) && !UndoKey(ModifierKeys.Control | ModifierKeys.Shift) &&
                !UndoKey(focus:new System.Windows.Controls.TextBox()) && !UndoKey(alreadyHandled:true) &&
                Plans().Single()==newer, "plain Z, Ctrl+Shift+Z, text editors and handled events bypass plan undo");
            Check(UndoKey(checkRepeat:true) && Plans().SequenceEqual(new[] { earlier, newer }),
                "Ctrl+Z restores the exact deleted plan in the original order without selection");
            Click(120,150);
            Click(120,150);
            Check(Selected().Id==earlier.Id && DeleteKey(), "same plan can be deleted again");
            Check(!DeleteKey() && Plans().Length==1, "no selected simulation leaves Delete to the chart");
            Press("Undo");Click(120,150);
            await Wait("等待入场");
            Check(Selected().Id==newer.Id && Plans().Length==2,"undo restores the deleted plan and both IDs");
            Press("CancelPending");await Wait("已撤单");
            Check(Selected().CancelledUtc==Start.AddMinutes(5) && Plans().Length==2,
                "cancelling keeps a record with the current decision time");
            var cancelledRow = (TrainingResult)Field("_selectedResult")!;
            Check(UndoKey() && Plans().Single(p => p.Id == newer.Id).CancelledUtc == null,
                "Ctrl+Z restores the pending order after cancellation");
            // The export button must save the displayed snapshot even if the chart has since changed.
            var csv = Path.Combine(temp, "report.csv");
            try
            {
                var exportContext = new ExportContext("GC", "TimeFrame", "M5", 0.1m, 8, 1, Start);
                TrainingReplayIndicator.WriteReport(csv, exportContext, [cancelledRow]);
                var lines = File.ReadAllLines(csv);
                Check(lines.Length == 2 && lines[0].EndsWith(",cancel_time_utc8", StringComparison.Ordinal) &&
                    lines[1].Contains(newer.Id) && !lines[1].Contains(earlier.Id) &&
                    lines[1].Contains(",\"CANCELLED\",\"0\",") &&
                    lines[1].EndsWith(",\"2025-10-01 16:05:00\"", StringComparison.Ordinal),
                    "CSV keeps only the reported rows and the UTC+8 cancellation time after undo");
            }
            finally { File.Delete(csv); }
            Click(120,150);Check(DeleteKey(), "Delete key removes pending order");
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
            Check(!indicator.ShowResultsOnly && HasLevel(earlier.Id, "Stop"), "two-sided rendering is the default");
            Press("ResultsOnly"); await WaitOverlay();
            var winOnly = Overlap();
            Check(indicator.ShowResultsOnly && HasLevel(earlier.Id, "Target") && !HasLevel(earlier.Id, "Stop") &&
                HasLevel(earlier.Id, "Entry") && BodyAt(earlier.Id,120,150) && !BodyAt(earlier.Id,120,210) &&
                winOnly.Risk == new SKColor(239,242,245) && winOnly.Profit != winOnly.Risk,
                $"TP hides stop fill, line and hit region while keeping the entry and reward (enabled {indicator.ShowResultsOnly}, " +
                $"target {HasLevel(earlier.Id,"Target")}, stop {HasLevel(earlier.Id,"Stop")}, entry {HasLevel(earlier.Id,"Entry")}, " +
                $"bodies {BodyAt(earlier.Id,120,150)} {BodyAt(earlier.Id,120,210)}, pixels {winOnly})");
            Snapshot("won");
            Press("Back"); await Wait("持仓中"); await WaitOverlay();
            Check(HasLevel(earlier.Id,"Stop") && HasLevel(earlier.Id,"Target") && BodyAt(earlier.Id,120,210),
                "rewind hides future outcome and restores full plan");
            Press("Next"); await Wait("止盈 +5"); await WaitOverlay();
            Check(!HasLevel(earlier.Id,"Stop") && requests.Count == 1, "stepping back in reuses verified tick cache");
            Press("ResultsOnly");
            Check(HasLevel(earlier.Id,"Stop") && Plans().Single() == earlier, "display toggle never edits the original plan");
            await VerifyReportGesture("Statistics");
            Press("Fold");Press("Back");
            await Wait("持仓中");
            Press("Expand");Press("Next");await Wait("止盈 +5");
            Check(requests.Count==1,"rewind clears outcome, re-advance reuses verified prints");
            Check(DeleteKey(), "Delete key removes settled order");Press("Undo");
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
            Check(UndoKey() && Plans()[^1] is { EntryPrice:102, TargetPrice:98, StopPrice:107 },
                "Ctrl+Z reverses one complete entry drag with both boundaries");
            Check(UndoKey() && Plans()[^1] is { EntryPrice:102, TargetPrice:97, StopPrice:107 },
                "a second Ctrl+Z reverses the earlier target drag");
            Click(120,156);
            Drag(120,216,204);
            Drag(120,156,168);
            Press("Undo");
            Click(120,156);
            Check(Selected() is { EntryPrice:102, TargetPrice:98, StopPrice:107 }, "undo reverts last edit");
            Press("Next");await Wait("止损 -5");
            var loser = Selected();
            Press("ResultsOnly"); await WaitOverlay();
            Check(HasLevel(loser.Id,"Stop") && !HasLevel(loser.Id,"Target") && HasLevel(loser.Id,"Entry") &&
                !BodyAt(loser.Id,120,185) && BodyAt(loser.Id,120,122), "SL on a short keeps only the loss side");
            Snapshot("lost");
            Press("ResultsOnly");
            Check(!UndoKey(), "advancing clears undo and leaves Ctrl+Z to ATAS");
            Check(requests.Count==1,"a settled short with no conflict needs no more ticks");
            Press("Five");
            Check((int)Field("_cut")! == 3, "manual skip stops at the last complete candle");
            Press("Back");Press("Long");Press("AtClose");Press("Next");
            await Wait("顺序不明");
            Check(requests.Count==2 && requests[^1].Begin==Start.AddMinutes(15) && requests[^1].End==Start.AddMinutes(20),
                "a second conflict rejects the fake provider's old prints");
            Press("Back");await Wait("持仓中");Press("Next");await Wait("顺序不明");
            Press("ResultsOnly"); await WaitOverlay();
            Check(HasLevel(Selected().Id,"Target") && HasLevel(Selected().Id,"Stop"),
                "ambiguous exits always retain both sides");
            Snapshot("mixed");
            Press("ResultsOnly");
            Check(requests.Count==2,"manual stepping does not flood a provider missing the requested candle");
            var original = Plans();
            Press("Long");Press("AtClose");
            Check(!UndoKey(ModifierKeys.None,key:Key.F12) && !UndoKey() && Plans().Length == original.Length+1,
                "native drawing shortcut yields keyboard undo to ATAS");
            Press("Short");Press("AtClose");
            Check(UndoKey() && !UndoKey() && Plans().Length == original.Length+1,
                "new edits rearm Ctrl+Z without crossing the native edit boundary");
            Press("Undo");
            Check(Plans().SequenceEqual(original), "panel undo retains simulation history across native tools");
            Press("ResultsOnly"); await WaitOverlay();
            indicator.HidePlans = true;
            Paint();
            Check(indicator.ShowResultsOnly && Field("_outcomeWork") == null && Field("_outcomes") == null,
                "property switch suppresses result lookups without losing the result mode");
            Press("Exit"); Press("TogglePlans"); await WaitOverlay();
            Check(!indicator.HidePlans && indicator.ShowResultsOnly && Plans().SequenceEqual(original),
                "detached review restores visibility without restarting training");
            var history = ReplayUndo.Empty;
            for (int i = 0; i < 50; i++) history = history.Push(original);
            Check(history.Steps.Length == 32 && history.ShortcutDepth == 32, "undo storage is bounded");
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
