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
var decision = Bar(0, 104, 110, 99, 100);
var closes = new[] { decision, Bar(1, 100, 101, 94, 95) };
var onClose = One(closes, shortPlan, offset: TrainingAnalysis.DecisionCloseOffset);
Check(One(closes, shortPlan).Status == TradeStatus.AMBIGUOUS_ENTRY && onClose.Status == TradeStatus.TP &&
    onClose.EntryTimeResolution == "decision_close_model" && onClose.EntryUtc == t.AddMinutes(1) &&
    onClose.PlanStartUtc == onClose.EntryUtc && onClose.WaitingBars == 0 && onClose.TouchBar?.Index == 1 &&
    onClose.ObservedBars == 1 && onClose.HoldingBars == 1 && onClose.MaeOhlcBoundTicks == 1,
    "a short decided at the close ignores an ambiguous pre-entry spike and excursion on its left candle");
var apparentStop = new[] { decision with { Open = 100 }, closes[1] };
Check(One(apparentStop, shortPlan).Status == TradeStatus.SL &&
    One(apparentStop, shortPlan, offset: 1).Status == TradeStatus.TP,
    "the legacy apparent same-bar stop is not used for an order decided at the close");
Check(One(new[] { Bar(0, 100, 111, 90, 100), Bar(1, 102, 107, 101, 105) }, offset: 1) is
    { Status: TradeStatus.TP, ObservedBars: 1, MaeOhlcBoundTicks: 0 },
    "a long at the close does not require retrading that price or reuse the decision extremes");
Check(One(new[] { decision, Bar(1, 106, 108, 106, 107) }, shortPlan, offset: 1) is
    { Status: TradeStatus.SL, ExitPrice: 106, ExitTimeResolution: "bar_open_model" },
    "the first following open can gap beyond a close entry stop");
Check(One(new[] { decision, Bar(1, 102, 108, 91, 101) }, offset: 1).Status == TradeStatus.AMBIGUOUS_BOTH,
    "a genuine next-bar double touch stays ambiguous");
var orderDecision = Bar(0, 100, 106, 91, 102);
var waiting = One(new[] { orderDecision, Bar(1, 102, 106, 101, 105) }, offset: 1);
Check(waiting is { Status: TradeStatus.PENDING, EntryUtc: null, WaitingBars: null, ObservedBars: 1 },
    "a non-close resting order ignores a pre-decision entry touch and target before fill");
var fillLater = One(new[] { orderDecision, Bar(1, 102, 103, 101, 101), Bar(2, 100, 106, 99, 106) }, offset: 1);
Check(fillLater.Status == TradeStatus.TP && fillLater.WaitingBars == 1 &&
    fillLater.EntryUtc == t.AddMinutes(2) && fillLater.PlanStartUtc == t.AddMinutes(1),
    "resting orders measure waiting from the decision close to the actual later entry");
Check(One(new[] { decision }, shortPlan, TrainingWindow.AllLoaded(new[] { decision }), 1) is
    { Status: TradeStatus.OPEN, ObservedBars: 0, Coverage: "range_end_reached" } &&
    One(new[] { orderDecision }, offset: 1).Status == TradeStatus.PENDING,
    "a valid final decision is retained even when there is no later bar");
Check(One(new[] { decision with { Complete = false } }, offset: 1) is
    { Status: TradeStatus.PENDING, EntryUtc: null, Coverage: "decision_bar_incomplete" },
    "a forming decision cannot fill at its provisional close");
Check(One(closes, shortPlan, window with { EndUtc = decision.CloseUtc }, 1) is { Status: TradeStatus.OPEN, ObservedBars: 0 } &&
    TrainingAnalysis.Run(new[] { shortPlan }, closes, new[] { window with { EndUtc = decision.CloseUtc.AddTicks(-1) } }, 1, 1, false, false).Rows.Count == 0,
    "window membership follows decision time, with no reads of later bars past the cutoff");
var afterBreak = new[] { decision, Bar(60, 99, 99, 94, 94) };
var entire = TrainingWindow.AllLoaded(afterBreak);
Check(entire.StartUtc == t && entire.EndUtc == t.AddMinutes(61) && One(afterBreak, shortPlan, entire, 1).PlanStartUtc == decision.CloseUtc,
    "the entire loaded interval includes gaps and preserves the pre-break decision timestamp");
Check(TrainingWindow.AllLoaded(bars).EndUtc == t.AddMinutes(4) &&
    TrainingWindow.AllLoaded(bars.Take(2).ToArray()).EndUtc == t.AddMinutes(2),
    "the default time range is recomputed from each new chart snapshot");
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

// A possible exit at entry and an open position must give the same payoff before
// we can include the trade. Deliberately stop at the FIRST later touch.
var possibleUpper = Bar(0, 106, 107, 99, 100);
var possibleLower = Bar(0, 94, 101, 93, 100);
var quiet = Bar(1, 100, 104, 96, 99);
var upper = Bar(2, 99, 105, 98, 102);
var lower = Bar(2, 99, 101, 95, 98);
var confirmed = One(new[] { possibleUpper, quiet, upper, Bar(3, 102, 103, 92, 94) });
Check(confirmed is { Status: TradeStatus.TP, ConfirmedLater: true, HoldingBars: null, PnlTicks: 5, RMultiple: 1,
    ObservedBars: 3 } && confirmed.ExitUtc == upper.CloseUtc && confirmed.TouchBar == possibleUpper,
    "a repeated target settles once at the latest possible exit and preserves the earlier candidate");
Check(One(new[] { possibleLower, quiet, lower }) is { Status: TradeStatus.SL, ConfirmedLater: true, RMultiple: -1 } &&
    One(new[] { possibleLower, quiet, lower }, shortPlan) is { Status: TradeStatus.TP, ConfirmedLater: true, PnlTicks: 5 } &&
    One(new[] { possibleUpper, quiet, upper }, shortPlan) is { Status: TradeStatus.SL, ConfirmedLater: true, PnlTicks: -5 },
    "the same two-path rule handles long and short wins and losses");
var conflict = One(new[] { possibleUpper, quiet, lower, Bar(3, 98, 106, 97, 105) });
Check(conflict is { Status: TradeStatus.AMBIGUOUS_ENTRY, ExitUtc: null, PnlTicks: null, ObservedBars: 3 } &&
    conflict.TouchBar == possibleUpper && conflict.ObservedUntilUtc == lower.CloseUtc &&
    One(new[] { possibleLower, quiet, upper }, shortPlan).Status == TradeStatus.AMBIGUOUS_ENTRY,
    "opposite first exit keeps both paths possible even if a matching exit follows later");
Check(One(new[] { possibleUpper, quiet, Bar(2, 100, 106, 94, 101) }) is
    { Status: TradeStatus.AMBIGUOUS_BOTH, PnlTicks: null, TouchBar: { Index: 2 } },
    "a double touch after an uncertain entry never becomes a win or loss");
Check(One(new[] { possibleUpper, quiet, upper }, w: window with { EndUtc = quiet.CloseUtc }) is
    { Status: TradeStatus.AMBIGUOUS_ENTRY, ObservedBars: 2, Coverage: "range_end_reached" } &&
    One(new[] { possibleUpper, quiet, upper with { Complete = false } }) is
    { Status: TradeStatus.AMBIGUOUS_ENTRY, ObservedBars: 2, Coverage: "forming_bar_excluded" } &&
    One(new[] { possibleUpper, quiet, upper }, w: window with { EndUtc = upper.CloseUtc.AddTicks(-1) }) is
    { Status: TradeStatus.AMBIGUOUS_ENTRY, ObservedBars: 2, Coverage: "partial_end_bar_excluded" },
    "deferred exits cannot see past the training cutoff or use an unfinished bar");
var repeatGap = One(new[] { possibleUpper, Bar(1, 107, 109, 106, 108) });
Check(repeatGap is { Status: TradeStatus.TP, ConfirmedLater: true, ExitPrice: 105 } &&
    repeatGap.ExitUtc == possibleUpper.CloseUtc &&
    One(new[] { possibleLower, Bar(1, 95, 97, 93, 96) }) is { Status: TradeStatus.SL, ExitPrice: 95 } &&
    One(new[] { possibleLower, Bar(1, 93, 94, 92, 93) }) is
    { Status: TradeStatus.AMBIGUOUS_ENTRY, ExitPrice: null, RMultiple: null },
    "a repeat target gap respects the limit while different possible stop prices are not collapsed");
Check(One(new[] { possibleUpper with { Close = 105 }, lower }) is
    { Status: TradeStatus.TP, ConfirmedLater: false, HoldingBars: 0 } &&
    One(new[] { Bar(0, 103, 104, 94, 101), upper }) is
    { Status: TradeStatus.SL, ConfirmedLater: false, HoldingBars: 0 },
    "a provable open-entry-exit or entry-close path settles immediately, ignoring later reversals");

// M5 examples under the default close-decision rule. The extreme above the
// target on the fill candle can precede the long entry in each case.
TrainingResult GcLong(decimal entry, decimal stop, decimal target, TrainingBar fill, TrainingBar follow)
{
    var order = plan with { EntryPrice = entry, StopPrice = stop, TargetPrice = target };
    var prior = Bar(0, fill.Open, fill.Open, fill.Open, fill.Open);
    var data = new[] { prior, fill, follow }.Select((bar, i) => bar with
        { Index = i, OpenUtc = t.AddMinutes(5 * i), CloseUtc = t.AddMinutes(5 * (i + 1)) }).ToArray();
    return TrainingAnalysis.Run([order], data, [TrainingWindow.AllLoaded(data)],
        TrainingAnalysis.DecisionCloseOffset, .1m, false, false).Rows.Single();
}
var firstLong = GcLong(3916m, 3910.5m, 3918.5m,
    Bar(1, 3919.1m, 3920m, 3915.1m, 3915.7m), Bar(2, 3916m, 3921.1m, 3915.4m, 3916.1m));
var secondLong = GcLong(3899.5m, 3897.5m, 3901.5m,
    Bar(1, 3901.7m, 3903.6m, 3899m, 3899.3m), Bar(2, 3899.4m, 3903.4m, 3898.1m, 3901.9m));
var thirdLong = GcLong(3891m, 3887.3m, 3894.5m,
    Bar(1, 3894.8m, 3895.2m, 3887.4m, 3891m), Bar(2, 3889.8m, 3889.8m, 3886.6m, 3887.9m));
Check(firstLong is { Status: TradeStatus.TP, PnlTicks: 25, ConfirmedLater: true } &&
    secondLong is { Status: TradeStatus.TP, PnlTicks: 20, ConfirmedLater: true } &&
    thirdLong is { Status: TradeStatus.AMBIGUOUS_ENTRY, PnlTicks: null } &&
    Statistics(firstLong, secondLong, thirdLong) is
        { Total.Wins: 2, Total.Closed: 2, ConfirmedLater: 2, AmbiguousEntry: 1 },
    "GC M5 resting longs include the two repeat targets but leave the reversal out of realized returns");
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
var exportContext = new ExportContext("GCZ6", "TimeFrame", "M1", 1, -5, 0, t.AddHours(7).AddTicks(1234000));
var bad = One(bars, plan with { StopPrice = 102 });
var csvResults = new[] { open, tp, ambiguous, gapStop, pending, delayed, uncertainEntry, bad,
    One(bars.Take(2).ToArray()), forming, One(bars, w: window with { EndUtc = t.AddMinutes(2.5) }),
    One(bars, cutoffStart, window with { EndUtc = t.AddMinutes(2) }), confirmed, conflict };
var originalCulture = CultureInfo.CurrentCulture;
string csv;
try
{
    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
    using var writer = new StringWriter();
    TrainingCsv.Write(writer, exportContext with { Instrument = "GC,\"测试\"" }, csvResults);
    csv = writer.ToString();
}
finally { CultureInfo.CurrentCulture = originalCulture; }
var lines = csv.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
var headers = ParseCsvRow(lines[0]);
Dictionary<string, string> CsvRow(int i) => headers.Zip(ParseCsvRow(lines[i])).ToDictionary(x => x.First, x => x.Second);
var openRow = CsvRow(1);
Check(lines.Length == csvResults.Length + 1 && lines.Skip(1).All(x => ParseCsvRow(x).Length == headers.Length), "CSV rows match full schema");
Check(openRow["instrument"] == "GC,\"测试\"" && openRow["stop_price"] == "95" && openRow["target_price"] == "105", "CSV escaping and planned TP/SL preserved for OPEN");
Check(headers.All(x => !x.StartsWith("range_", StringComparison.Ordinal)), "export window labels and boundaries omitted from CSV");
Check(new[] { "exit_reason", "exit_time_utc8", "exit_price", "holding_seconds", "holding_bars", "pnl_ticks_gross", "r_multiple_gross" }
    .All(key => openRow[key] == ""), "all realized OPEN fields remain truly blank");
var timeFields = new Dictionary<string, string>
{
    ["plan_start_time_utc8"] = "2026-11-07 17:00:00", ["entry_time_utc8"] = "2026-11-07 17:00:00",
    ["entry_bar_open_utc8"] = "2026-11-07 17:00:00", ["entry_bar_close_utc8"] = "2026-11-07 17:01:00",
    ["exit_time_utc8"] = "2026-11-07 17:03:00", ["first_touch_bar_open_utc8"] = "2026-11-07 17:02:00",
    ["first_touch_bar_close_utc8"] = "2026-11-07 17:03:00", ["observed_until_utc8"] = "2026-11-07 17:03:00",
    ["visual_left_utc8"] = "2026-11-07 17:00:00", ["visual_right_utc8"] = "2026-11-07 17:01:00",
    ["captured_utc8"] = "2026-11-08 00:00:00.1234"
};
var tpRow = CsvRow(2);
using (var writer = new StringWriter())
{
    TrainingCsv.Write(writer, exportContext with { EntryOffsetBars = 1 }, new[] { onClose, fillLater });
    var records = writer.ToString().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries).Skip(1)
        .Select(line => headers.Zip(ParseCsvRow(line)).ToDictionary(pair => pair.First, pair => pair.Second)).ToArray();
    Check(records[0]["visual_left_utc8"] == "2026-11-07 17:00:00" && records[0]["plan_start_time_utc8"] == "2026-11-07 17:01:00" &&
        records[0]["entry_time_utc8"] == "2026-11-07 17:01:00" && records[0]["entry_time_resolution"] == "decision_close_model" &&
        records[0]["waiting_bars"] == "0" && records[0]["waiting_seconds"] == "0" && records[0]["holding_seconds"] == "60" &&
        records[0]["entry_offset_bars"] == "1" && records[1]["waiting_bars"] == "1" && records[1]["waiting_seconds"] == "60",
        "CSV keeps the original visual anchor and exports the close decision, fill and wait separately");
}
Check(timeFields.All(field => tpRow[field.Key] == field.Value) && tpRow["holding_seconds"] == "180",
    "all timestamps use Beijing time regardless of chart offset, with midnight carry and no change to durations");
Check(headers.All(h => !h.EndsWith("_utc") && !h.EndsWith("_chart") && h != "chart_utc_offset_hours") &&
    TrainingTime.FileStamp(exportContext.CapturedUtc) == "20261108_000000", "filename follows UTC+8, no conflicting time columns");
using (var writer = new StringWriter())
{
    TrainingCsv.Write(writer, exportContext with { Instrument = "GC,\"测试\"", ChartUtcOffsetHours = 8 }, csvResults);
    Check(csv == writer.ToString(), "UTC+8 chart does not receive a second offset");
}
Check(CsvRow(3)["exit_reason"] == "" && CsvRow(3)["first_touch_bar_open_utc8"] == "2026-11-07 17:01:00" && CsvRow(3)["pnl_ticks_gross"] == "",
    "ambiguous first-touch bar retained without fabricated exit");
Check(CsvRow(4)["pnl_ticks_gross"] == "-6", "negative numeric values preserved as numbers");
Check(CsvRow(5)["plan_start_time_utc8"] != "" && new[] { "entry_time_utc8", "entry_time_resolution", "entry_bar_open_utc8", "waiting_seconds", "waiting_bars",
    "exit_time_utc8", "pnl_ticks_gross" }.All(key => CsvRow(5)[key] == ""), "pending CSV retains plan but blanks actual entry and exit fields");
Check(CsvRow(6)["plan_start_time_utc8"] == "2026-11-07 17:00:00" && CsvRow(6)["entry_bar_open_utc8"] == "2026-11-07 18:00:00" &&
    CsvRow(6)["waiting_bars"] == "60" && CsvRow(6)["waiting_seconds"] == "3660", "CSV separates plan start, entry candle and estimated wait");
Check(CsvRow(7)["status"] == "AMBIGUOUS_ENTRY" && CsvRow(7)["exit_time_utc8"] == "" && CsvRow(7)["holding_seconds"] == "",
    "ambiguous entry ordering exported as independent status with blank realized fields");
var confirmedRow = CsvRow(13);
Check(confirmedRow["exit_time_resolution"] == "confirmation_upper_bound" &&
    confirmedRow["first_touch_bar_open_utc8"] == "2026-11-07 17:00:00" &&
    confirmedRow["exit_time_utc8"] == "2026-11-07 17:03:00" && confirmedRow["holding_seconds"] == "" &&
    confirmedRow["holding_bars"] == "" && confirmedRow["exit_reason"] == "TP" && confirmedRow["pnl_ticks_gross"] == "5" &&
    CsvRow(14)["exclusion_reason"].Contains("随后先止损") && CsvRow(14)["pnl_ticks_gross"] == "",
    "CSV distinguishes confirmed payoff with unknown holding time from a real conflict");
var exported = Enumerable.Range(1, csvResults.Length).Select(CsvRow).ToArray();
Check(exported.All(r => r["status"] is "TP" or "SL"
        ? r["included_in_stats"] == "1" && r["exclusion_reason"] == ""
        : r["included_in_stats"] == "0" && r["exclusion_reason"] != "") &&
    exported.Count(r => r["included_in_stats"] == "1") == Statistics(csvResults).Total.Closed,
    "CSV inclusion flag and exclusion reasons agree with the statistics window");
Check(CsvRow(3)["exclusion_reason"].Contains("同根") && CsvRow(7)["exclusion_reason"].Contains("入场") &&
    CsvRow(8)["exclusion_reason"].Contains("无效") && CsvRow(9)["exclusion_reason"].Contains("历史未加载") &&
    CsvRow(10)["exclusion_reason"].Contains("尚未收盘") && CsvRow(11)["exclusion_reason"].Contains("跨过区间") &&
    CsvRow(12)["exclusion_reason"].Contains("没有可检查"), "review distinguishes ambiguous outcomes and data cutoffs");

// Use the evaluator's realized R, including jump losses. Drawings may settle out of plan order.
var shortWin = One(new[] { bars[0], Bar(1, 100, 101, 89, 90) }, shortPlan with { TargetPrice = 90 });
TrainingStatistics Statistics(params TrainingResult[] outcomes) =>
    TrainingStatistics.Calculate(new AnalysisReport(outcomes, outcomes.Length + 3, 2, 1));
var stats = Statistics(shortWin, sl, pending, open, ambiguous, uncertainEntry, bad);
Check(stats.Total.Plans == 7 && stats.Total.Closed == 2 && stats.Long.Plans == 6 && stats.Long.Closed == 1 &&
    stats.Short.Closed == 1 && stats.Short.Wins == 1 && stats.Long.Losses == 1, "direction table separates planned from settled trades");
Check(stats.Pending == 1 && stats.Open == 1 && stats.AmbiguousBoth == 1 && stats.AmbiguousEntry == 1 &&
    stats.Invalid == 1 && stats.MissingHistory == 1, "unresolved statuses and missing anchors remain visible outside realized metrics");
Check(stats.Total.TotalR == 1 && stats.Total.WinRate == .5m && stats.Total.PayoffRatio == 2 && stats.Total.AverageR == .5m &&
    Math.Abs(stats.Total.TradeSharpe!.Value - 0.2357022604) < 1e-9, "per-trade payoff and sample Sharpe use independent R outcomes");
Check(stats.Curve.Count == 2 && stats.EndValue == 1.01m && stats.Curve[^1].Closed == 2 && stats.MaxDrawdown == 0 &&
    stats.Curve.SequenceEqual(Statistics(sl, shortWin).Curve), "same-time settlement is independent of drawing order");
var staggered = Statistics(sl with { ExitUtc = t.AddMinutes(3) }, shortWin);
Check(staggered.Curve[0].Value == 1 && staggered.Curve[1].Value == 1.02m && staggered.EndValue == 1.01m &&
    staggered.MaxDrawdown == .01m / 1.02m, "equity follows exits and drawdown uses the preceding realized peak");
var firstLoss = Statistics(gapStop);
Check(firstLoss.EndValue == .988m && firstLoss.MaxDrawdown == .012m && firstLoss.Total.TradeSharpe == null &&
    firstLoss.Total.PayoffRatio == null && firstLoss.Total.WinRate == 0, "gap slippage included and first loss draws down from initial equity");
Check(Statistics(tp, tp).Total is { PayoffRatio: null, TradeSharpe: null, WinRate: 1 },
    "no losses or no variance yields unavailable ratios");
var noClosed = Statistics(pending, open, ambiguous);
Check(Statistics(One(bars.Take(2).ToArray()), open, forming).IncompleteHistory == 1,
    "incomplete loaded history warning excludes forming bars and fully observed open plans");
Check(noClosed.Curve.Count == 1 && noClosed.Total is { Closed: 0, WinRate: null, AverageR: null, TradeSharpe: null } &&
    TrainingStatistics.Calculate(filtered).Total.Plans == filtered.Rows.Count, "empty preview and range/selection filters follow analysis report");
var several = Statistics(shortWin, tp, gapStop);
Check(several.Total.PayoffRatio == 1.25m && several.EndValue == 1.018m, "payoff compares average win with average loss");
DateTime UtcAt(int hour, int minute = 0) =>
    new DateTime(2025, 10, 2, hour, minute, 0, DateTimeKind.Utc).AddHours(-8);
Check(SessionMetrics.Index(UtcAt(6).AddTicks(-1)) == 2 && SessionMetrics.Index(UtcAt(6)) == 0 &&
    SessionMetrics.Index(UtcAt(15).AddTicks(-1)) == 0 && SessionMetrics.Index(UtcAt(15)) == 1 &&
    SessionMetrics.Index(UtcAt(21).AddTicks(-1)) == 1 && SessionMetrics.Index(UtcAt(21)) == 2 &&
    SessionMetrics.Index(UtcAt(0)) == 2, "Beijing session boundaries include the first instant and exclude the end");
var overnight = Statistics(
    tp with { EntryUtc = UtcAt(14,55), ExitUtc = UtcAt(15,10) },
    sl with { EntryUtc = UtcAt(15), ExitUtc = UtcAt(15,10) },
    shortWin with { EntryUtc = UtcAt(21), ExitUtc = UtcAt(0).AddDays(1) },
    shortWin with { EntryUtc = UtcAt(1).AddDays(1), ExitUtc = UtcAt(2).AddDays(1) }, ambiguous, open, pending);
Check(overnight.Sessions[0].Long == 1 && overnight.Sessions[0].Metrics.Wins == 1 &&
      overnight.Sessions[1].Metrics.Losses == 1 && overnight.Sessions[2].Short == 2 &&
      overnight.Sessions.Sum(s => s.Metrics.TotalR) == overnight.Total.TotalR &&
      overnight.Sessions.Sum(s => s.Metrics.Closed) == 4,
      "attribute by fill time including midnight, excluding unconfirmed trades");
Check(overnight.Curve[1].Utc == UtcAt(15,10) && overnight.Curve[1].Closed == 2 &&
    overnight.Curve[1].ChangeR == tp.RMultiple + sl.RMultiple &&
    overnight.Curve[^1].Utc == UtcAt(2).AddDays(1), "equity settles by exit instant and nets simultaneous trades");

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
