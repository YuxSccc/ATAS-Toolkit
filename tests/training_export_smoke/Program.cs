using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using TrainingPlanExport;

var passed = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException("FAILED: " + name);
    passed++;
    Console.WriteLine("PASS: " + name);
}
void Reject(Action action, string name)
{
    var rejected = false;
    try { action(); } catch (ArgumentException) { rejected = true; }
    Check(rejected, name);
}
var t = new DateTime(2026, 11, 7, 9, 0, 0, DateTimeKind.Utc);
TrainingBar Bar(int i, decimal open, decimal high, decimal low, decimal close, bool complete = true)
    => new(i, t.AddMinutes(i), t.AddMinutes(i + 1), open, high, low, close, complete);
var plan = new TrainingPlan("p1", true, t, t.AddMinutes(1), 100, 95, 105, true, true);
var window = new TrainingWindow("session", t, t.AddMinutes(4));
TrainingResult One(TrainingBar[] data, TrainingPlan? p = null, TrainingWindow? w = null, int offset = 0)
    => TrainingAnalysis.Run(new[] { p ?? plan }, data, new[] { w ?? window }, offset, 1, false, true).Rows.Single();
var bars = new[] { Bar(0, 100, 101, 99, 100), Bar(1, 100, 104, 99, 102),
    Bar(2, 102, 106, 101, 105), Bar(3, 105, 110, 90, 100) };
var tp = One(bars);
Check(tp.Status == TradeStatus.TP && tp.ExitPrice == 105 && tp.HoldingBars == 2, "find first TP even beyond visual right edge");
Check(tp.PnlTicks == 5 && tp.RMultiple == 1 && tp.ExitUtc == t.AddMinutes(3), "TP gross ticks/R and estimated duration");
Check(tp.ExitTimeResolution == "bar_close_estimate", "OHLC exit timestamp explicitly marked approximate");
var open = One(bars, w: window with { EndUtc = t.AddMinutes(2) });
Check(open.Status == TradeStatus.OPEN && open.ExitUtc == null && open.ExitPrice == null && open.PnlTicks == null && open.HoldingBars == null,
    "range-censored open trade retained with empty exit/result fields");
Check(open.Plan.StopPrice == 95 && open.Plan.TargetPrice == 105 && open.ObservedBars == 2 && open.ObservedUntilUtc == t.AddMinutes(2),
    "open trade retains planned stops and actual observation horizon");
Check(One(bars, w: window with { EndUtc = t.AddMinutes(2.5) }).Status == TradeStatus.OPEN,
    "do not inspect candle that straddles selected end");
Check(One(bars, w: window with { EndUtc = t.AddMinutes(3) }).Status == TradeStatus.TP,
    "complete candle ending exactly at range end is usable");
Check(One(bars, w: window with { EndUtc = t.AddMinutes(1) }).Status == TradeStatus.OPEN,
    "selected horizon excludes later exit candles");
Check(One(bars, w: window with { StartUtc = t }).Status == TradeStatus.TP,
    "plan start exactly at selected start included");
Check(One(new[] { Bar(0, 100, 110, 90, 100), Bar(1, 100, 104, 99, 102) }).Status == TradeStatus.AMBIGUOUS_BOTH,
    "entry candle both touches recorded independently");
var sl = One(new[] { bars[0], Bar(1, 100, 101, 94, 95) });
Check(sl.Status == TradeStatus.SL && sl.PnlTicks == -5 && sl.RMultiple == -1, "long SL uses planned level");
var shortPlan = plan with { IsLong = false, StopPrice = 105, TargetPrice = 95 };
Check(One(new[] { bars[0], Bar(1, 100, 101, 94, 95) }, shortPlan).Status == TradeStatus.TP, "short TP reverses price direction");
Check(One(new[] { bars[0], Bar(1, 100, 106, 99, 105) }, shortPlan).Status == TradeStatus.SL, "short SL reverses price direction");
var ambiguous = One(new[] { bars[0], Bar(1, 100, 106, 94, 100) });
Check(ambiguous.Status == TradeStatus.AMBIGUOUS_BOTH && ambiguous.ExitUtc == null && ambiguous.ExitPrice == null &&
    ambiguous.PnlTicks == null && ambiguous.TouchBar?.Index == 1, "same candle both touched retains bar but no invented outcome");
var gapStop = One(new[] { bars[0], Bar(1, 94, 94, 93, 94) });
Check(gapStop.Status == TradeStatus.SL && gapStop.ExitPrice == 94 && gapStop.PnlTicks == -6 && gapStop.ExitUtc == t.AddMinutes(1),
    "single-threshold stop gap uses opening price");
var gapTarget = One(new[] { bars[0], Bar(1, 106, 107, 106, 106) });
Check(gapTarget.Status == TradeStatus.TP && gapTarget.ExitPrice == 105 && gapTarget.ExitTimeResolution == "bar_open_model",
    "single-threshold target gap conservatively uses limit");
Check(One(new[] { bars[0], Bar(1, 106, 107, 106, 106) }, shortPlan).ExitPrice == 106, "short stop gap uses adverse opening price");
Check(One(new[] { bars[0], Bar(1, 94, 94, 93, 94) }, shortPlan).ExitPrice == 95, "short target gap uses planned target");
Check(One(new[] { bars[0], Bar(1, 94, 106, 93, 100) }).Status == TradeStatus.AMBIGUOUS_BOTH,
    "both-threshold status applied consistently even when candle opens beyond stop");
var safeBars = Enumerable.Range(0, 8).Select(i => Bar(i, 100, 101, 99, 100)).ToArray();
safeBars[4] = Bar(4, 100, 106, 99, 105);
var corrected = One(safeBars, w: window with { EndUtc = t.AddMinutes(8) }, offset: 3);
Check(corrected.EntryBar?.Index == 3 && corrected.TouchBar?.Index == 4 && corrected.HoldingBars == 1,
    "BarReplay left extension corrected by three actual bars");
var rightChanged = One(bars, plan with { RightUtc = t.AddYears(1) });
Check(tp.ExitUtc == rightChanged.ExitUtc && tp.PnlTicks == rightChanged.PnlTicks, "drawn right boundary never determines result");
var windows = new[] { window with { EndUtc = t.AddMinutes(2) }, new TrainingWindow("later", t.AddMinutes(4), t.AddMinutes(8)) };
var laterPlan = plan with { Id = "later", LeftUtc = t.AddMinutes(5) };
var multiple = TrainingAnalysis.Run(new[] { plan, laterPlan }, safeBars, windows, 0, 1, false, true);
Check(multiple.Rows.Count == 2 && multiple.Rows.All(x => x.Status == TradeStatus.OPEN) && multiple.Rows[0].ObservedUntilUtc == t.AddMinutes(2),
    "disjoint training windows do not scan across intervening history");
var filtered = TrainingAnalysis.Run(new[] { plan, plan with { Id = "outside", LeftUtc = t.AddMinutes(3) },
    plan with { Id = "hidden", Visible = false }, plan with { Id = "unselected", Selected = false } },
    bars, new[] { window with { EndUtc = t.AddMinutes(2) } }, 0, 1, true, false);
Check(filtered.Rows.Count == 1 && filtered.FilteredPlans == 3, "range/selection/visibility filters preserve old drawings without exporting them");
Check(TrainingAnalysis.Run(new[] { plan, plan with { TargetPrice = 106 } }, bars, new[] { window }, 0, 1, false, true).Rows.Count == 1,
    "duplicate native object IDs exported only once");
var missing = TrainingAnalysis.Run(new[] { plan with { LeftUtc = t.AddDays(-1) }, plan with { Id = "future", LeftUtc = t.AddDays(1) } },
    bars, new[] { window }, 0, 1, false, true);
Check(missing.Rows.Count == 0 && missing.MissingPlanHistory == 2, "unloaded plan anchors reported without assigning nearest arbitrary bar");
Check(TrainingAnalysis.Run(new[] { plan }, new[] { bars[0], bars[0] with { Index = 1 } }, new[] { window }, 0, 1, false, true).MissingPlanHistory == 1,
    "duplicate candle timestamps reported as ambiguous anchors instead of silently choosing last candle");
Check(TrainingAnalysis.Run(new[] { plan }, bars, new[] { window }, 20, 1, false, true).MissingPlanHistory == 1,
    "entry correction beyond available history reported");
var forming = One(new[] { bars[0], Bar(1, 100, 106, 94, 100, false) });
Check(forming.Status == TradeStatus.OPEN && forming.ObservedBars == 1 && forming.Coverage == "forming_bar_excluded", "forming candle excluded");
Check(One(new[] { Bar(0, 100, 101, 99, 100, false) }).Status == TradeStatus.PENDING,
    "plan on forming candle retained without assuming entry");
Check(One(bars, plan with { StopPrice = 102 }).Status == TradeStatus.INVALID_PLAN, "invalid SL/TP retained with explicit status");
Check(One(bars.Take(2).ToArray()).Coverage == "loaded_history_ends_before_range", "insufficient loaded history distinguished from completed observation");
Check(open.Coverage == "range_end_reached" && One(bars, w: window with { EndUtc = t.AddMinutes(2.5) }).Coverage == "partial_end_bar_excluded",
    "coverage distinguishes full horizon from partial last candle");
Check(tp.MfeOhlcBoundTicks == 6 && tp.MaeOhlcBoundTicks == 1, "excursion metrics explicitly include first-touch candle as OHLC bounds");

var pendingBars = Enumerable.Range(0, 62).Select(i => Bar(i, 102, 103, 101, 102)).ToArray();
pendingBars[60] = Bar(60, 102, 103, 99, 101);
pendingBars[61] = Bar(61, 101, 106, 100, 105);
var pendingWindow = window with { EndUtc = t.AddMinutes(62) };
var delayed = One(pendingBars, w: pendingWindow);
Check(delayed.PlanStartBar.OpenUtc == t && delayed.EntryBar?.OpenUtc == t.AddHours(1) && delayed.EntryUtc == t.AddMinutes(61),
    "one-hour delayed entry separated from plan start, with intrabar timestamp explicitly estimated");
Check(delayed.EntryTimeResolution == "bar_close_estimate" && delayed.Status == TradeStatus.TP && delayed.HoldingBars == 1,
    "pending order does not evaluate exits until first entry-level touch");
var pending = One(pendingBars, w: window with { EndUtc = t.AddMinutes(60) });
Check(pending.Status == TradeStatus.PENDING && pending.EntryBar == null && pending.EntryUtc == null && pending.ExitUtc == null && pending.PnlTicks == null,
    "never-filled order retained separately from open position");
Check(One(pendingBars, w: window with { EndUtc = t.AddMinutes(60.5) }).Status == TradeStatus.PENDING,
    "entry candle straddling range end cannot retroactively fill pending order");
Check(One(pendingBars, w: window with { EndUtc = t.AddMinutes(61) }).Status == TradeStatus.OPEN,
    "fill at last inspected candle retained OPEN, ignoring exit beyond selected horizon");
Check(One(new[] { Bar(0, 108, 110, 107, 109), Bar(1, 102, 103, 99, 101) }).Status == TradeStatus.OPEN,
    "TP touches before entry do not close a pending plan");
var uncertainEntry = One(new[] { Bar(0, 102, 106, 99, 101) });
Check(uncertainEntry.Status == TradeStatus.AMBIGUOUS_ENTRY && uncertainEntry.EntryBar != null && uncertainEntry.ExitPrice == null,
    "same-bar TP may predate entry and is not invented as profit");
Check(One(new[] { Bar(0, 98, 101, 94, 99) }).Status == TradeStatus.AMBIGUOUS_ENTRY,
    "same-bar SL may predate entry and is not invented as loss");
Check(One(new[] { Bar(0, 102, 103, 94, 99) }).Status == TradeStatus.SL,
    "single threshold across entry line must occur after fill");
Check(One(new[] { Bar(0, 98, 106, 97, 101) }).Status == TradeStatus.TP,
    "single target across entry line must occur after fill");
Check(One(new[] { Bar(0, 102, 106, 99, 105) }).Status == TradeStatus.TP,
    "close at target proves post-entry target touch even when initial extreme ordering is unknown");
Check(One(new[] { Bar(0, 98, 101, 94, 95) }).Status == TradeStatus.SL,
    "close at stop proves post-entry stop touch");
Check(One(new[] { Bar(0, 98, 106, 97, 101) }, shortPlan).Status == TradeStatus.SL,
    "entry-candle chronology symmetric for shorts");
Check(One(new[] { Bar(0, 102, 103, 94, 99) }, shortPlan).Status == TradeStatus.TP,
    "short entry-candle target chronology correct");
Check(One(new[] { Bar(0, 102, 106, 99, 101) }, shortPlan).Status == TradeStatus.AMBIGUOUS_ENTRY &&
    One(new[] { Bar(0, 98, 101, 94, 99) }, shortPlan).Status == TradeStatus.AMBIGUOUS_ENTRY,
    "short stop/target that may predate fill remain ambiguous");
Check(One(new[] { Bar(0, 102, 103, 101, 102), Bar(1, 98, 99, 97, 98) }).Status == TradeStatus.PENDING,
    "strict touch model does not guess fills when gap skips the entry level");
var cutoffStart = plan with { LeftUtc = t.AddMinutes(2) };
Check(One(bars, cutoffStart, window with { EndUtc = t.AddMinutes(2) }).Status == TradeStatus.PENDING,
    "plan starting at inclusive range end retained without using future candle");
Reject(() => TrainingAnalysis.ValidateWindows(Array.Empty<TrainingWindow>()), "empty range list rejected");
Reject(() => TrainingAnalysis.ValidateWindows(new[] { window with { EndUtc = t } }), "empty/reversed interval rejected");
Reject(() => TrainingAnalysis.ValidateWindows(new[] { window, window with { StartUtc = t.AddMinutes(2) } }), "overlapping intervals rejected");
Reject(() => TrainingAnalysis.ValidateWindows(new[] { window, window with { StartUtc = window.EndUtc, EndUtc = t.AddMinutes(8) } }), "shared inclusive boundary rejected");
Reject(() => TrainingAnalysis.Run(new[] { plan }, bars, new[] { window }, 0, 0, false, true), "zero tick size rejected");
Reject(() => One(new[] { Bar(0, 100, 99, 101, 100) }), "invalid OHLC rejected");
Check(ChartPeriod.Parse("TimeFrame", "M5") == TimeSpan.FromMinutes(5) && ChartPeriod.Parse("TimeFrame", "H1") == TimeSpan.FromHours(1) &&
    ChartPeriod.Parse("Seconds", "30") == TimeSpan.FromSeconds(30) && ChartPeriod.Parse("TimeFrame", "Daily") == TimeSpan.FromDays(1) &&
    ChartPeriod.Parse("Range", "10") == null, "time chart durations parsed, non-time charts use actual candle last time");

var core = new OFT.Platform.ViewModels.Charting.ChartCore();
var native = new OFT.Platform.DrawingObjects.DrawingPosition { Selected = true };
core.Data.DrawingObjects.Items.Add(native);
core.Data.DrawingObjects.Items.Add(new DrawingFixtures.RectangleObj());
core.Data.DrawingObjects.Items.Add(new OFT.Platform.DrawingObjects.DrawingPosition { Id = "incomplete", IsCompleted = false });
core.Data.DrawingObjects.Items.Add(new OFT.Platform.DrawingObjects.DrawingPosition { Id = "panel", IsObjectInPanel = true });
core.Data.DrawingObjects.Items.Add(new OFT.Platform.DrawingObjects.DrawingPosition { Id = "short", LongPosition = false });
var captured = NativePositionReader.Capture(new DrawingFixtures.ChartCoordinates(core));
Check(captured.Count == 2 && captured[0].IsLong && captured[0].StopPrice == 95 && captured[0].TargetPrice == 105 && captured[0].Selected,
    "readonly native adapter discovers core by type, excludes unrelated/incomplete/panel drawings");
Check(!captured[1].IsLong && captured[1].StopPrice == 105 && captured[1].TargetPrice == 95 && captured[1].LeftUtc.Kind == DateTimeKind.Utc,
    "native short position top/bottom interpreted correctly with raw UTC anchors");
native.TrueSecondPrice = 101;
Check(captured[0].EntryPrice == 100, "native snapshot detached from later drawing modifications");

string[] ParseCsvRow(string line)
{
    var fields = new List<string>();
    var field = new System.Text.StringBuilder();
    var quoted = false;
    for (var i = 0; i < line.Length; i++)
    {
        if (line[i] == '"')
        {
            if (quoted && i + 1 < line.Length && line[i + 1] == '"') { field.Append('"'); i++; }
            else quoted = !quoted;
        }
        else if (line[i] == ',' && !quoted) { fields.Add(field.ToString()); field.Clear(); }
        else field.Append(line[i]);
    }
    fields.Add(field.ToString());
    return fields.ToArray();
}
var exportContext = new ExportContext("GCZ6", "TimeFrame", "M1", 1, 8, 0, t.AddDays(1));
var originalCulture = CultureInfo.CurrentCulture;
string csv;
try
{
    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
    using var writer = new StringWriter();
    TrainingCsv.Write(writer, exportContext with { Instrument = "GC,\"测试\"" }, new[] { open, tp, ambiguous, gapStop, pending, delayed, uncertainEntry });
    csv = writer.ToString();
}
finally { CultureInfo.CurrentCulture = originalCulture; }
var lines = csv.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
var headers = ParseCsvRow(lines[0]);
Dictionary<string, string> CsvRow(int i) => headers.Zip(ParseCsvRow(lines[i])).ToDictionary(x => x.First, x => x.Second);
var openRow = CsvRow(1);
Check(lines.Length == 8 && lines.Skip(1).All(x => ParseCsvRow(x).Length == headers.Length), "CSV rows match full schema");
Check(openRow["instrument"] == "GC,\"测试\"" && openRow["stop_price"] == "95" && openRow["target_price"] == "105", "CSV escaping and planned TP/SL preserved for OPEN");
Check(headers.All(x => !x.StartsWith("range_", StringComparison.Ordinal)), "export window labels and boundaries omitted from CSV");
Check(new[] { "exit_reason", "exit_time_utc", "exit_price", "holding_seconds", "holding_bars", "pnl_ticks_gross", "r_multiple_gross" }
    .All(key => openRow[key] == ""), "all realized OPEN fields remain truly blank");
Check(CsvRow(2)["entry_time_utc"] == "2026-11-07T09:00:00.0000000Z" && CsvRow(2)["entry_time_chart"] == "2026-11-07 17:00:00.0000000" &&
    CsvRow(2)["holding_seconds"] == "180", "UTC/chart timestamps and elapsed seconds exported explicitly");
Check(CsvRow(3)["exit_reason"] == "" && CsvRow(3)["first_touch_bar_open_utc"] != "" && CsvRow(3)["pnl_ticks_gross"] == "",
    "ambiguous first-touch bar retained without fabricated exit");
Check(CsvRow(4)["pnl_ticks_gross"] == "-6", "negative numeric values preserved as numbers");
Check(CsvRow(5)["plan_start_time_utc"] != "" && new[] { "entry_time_utc", "entry_time_resolution", "entry_bar_open_utc", "waiting_seconds", "waiting_bars",
    "exit_time_utc", "pnl_ticks_gross" }.All(key => CsvRow(5)[key] == ""), "pending CSV retains plan but blanks actual entry and exit fields");
Check(CsvRow(6)["plan_start_time_utc"] == "2026-11-07T09:00:00.0000000Z" && CsvRow(6)["entry_bar_open_utc"] == "2026-11-07T10:00:00.0000000Z" &&
    CsvRow(6)["waiting_bars"] == "60" && CsvRow(6)["waiting_seconds"] == "3660", "CSV separates plan start, entry candle and estimated wait");
Check(CsvRow(7)["status"] == "AMBIGUOUS_ENTRY" && CsvRow(7)["exit_time_utc"] == "" && CsvRow(7)["holding_seconds"] == "",
    "ambiguous entry ordering exported as independent status with blank realized fields");

if (args.Length > 0)
{
    using var stream = File.OpenRead(args[0]);
    using var pe = new PEReader(stream);
    var metadata = pe.GetMetadataReader();
    var position = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition).Single(x =>
        metadata.GetString(x.Namespace) == "OFT.Platform.DrawingObjects" && metadata.GetString(x.Name) == "DrawingPosition");
    var properties = position.GetProperties().Select(h => metadata.GetString(metadata.GetPropertyDefinition(h).Name)).ToHashSet();
    Check(new[] { "LongPosition", "TrueFirstPrice", "TrueSecondPrice", "TrueThirdPrice" }.All(properties.Contains),
        "installed ATAS native DrawingPosition exposes expected direction and three price levels");
}
Console.WriteLine($"{passed} training-export checks passed.");
