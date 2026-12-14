using System.Globalization;
using Microsoft.VisualBasic.FileIO;
using TrainingPlanExport;

var passed = 0;
void Check(bool condition, string note)
{
    if (!condition) throw new InvalidOperationException(note);
    Console.WriteLine("PASS " + note);
    passed++;
}
var t = new DateTime(2025, 10, 1, 8, 0, 0, DateTimeKind.Utc);
var period = TimeSpan.FromMinutes(5);
var pending = ReplayRules.NewPlan(t, period, true, 100m, 1m, 5, 5, 10);
var closeEntry = pending with { EntryPrice = 102 };
var sell = ReplayRules.NewPlan(t, period, false, 100, 1, 5, 5, 10);
TrainingBar Bar(int i, params decimal[] prices) => new(i, t + period*i, t + period*(i+1),
    prices[0], prices.Max(), prices.Min(), prices[^1], true, prices.Length);
var decision = Bar(0, 90, 115, 102);
var early = Bar(1, 106, 107, 100, 99, 101);
var both = Bar(1, 102, 105, 100, 94, 103);
var later = Bar(2, 101, 105, 100);
ReplayPrint[] Prints(TrainingBar b, params decimal[] prices) =>
    prices.Select((p,i) => new ReplayPrint(b.OpenUtc.AddSeconds(i+1), p, 1)).ToArray();
ReplayTape Tape(TrainingBar b, params decimal[] prices) =>
    ReplayTape.Verify(b, Prints(b, prices), "level1_tick") ?? throw new Exception("Fixture error");
var reads = new List<int>();
async Task<AnalysisReport> Run(TrainingPlan[] plans, TrainingBar[] bars, ReplayTape? tape, DateTime? cut = null)
{
    reads.Clear();
    var window = new TrainingWindow("test", t, cut ?? bars[^1].CloseUtc);
    return await new ReplayAnalysis().RunAsync(plans, bars, [window], 1, 1, false, false, (b, _) =>
    {
        reads.Add(b.Index);
        return Task.FromResult(b.Index == 1 ? tape : null);
    }, default);
}
var plain = await Run([pending], [decision, Bar(1, 102, 100, 99), later], null);
Check(plain.Rows.Single().Status == TradeStatus.TP && reads.Count == 0, "ordinary bars require zero requests");
var pre = Tape(early, 106, 107, 100, 99, 101);
var waiting = await Run([pending], [decision, early, later], pre, decision.CloseUtc);
Check(waiting.Rows.Single().Status == TradeStatus.PENDING && reads.Count == 0, "no lookahead even with a loaded conflict");
var open = await Run([pending], [decision, early, later], pre, early.CloseUtc);
Check(open.Rows.Single() is { Status: TradeStatus.OPEN, ExitUtc: null, EntryTimeResolution: "level1_tick" }
    && open.Rows[0].EntryUtc == early.OpenUtc.AddSeconds(3) && reads.SequenceEqual([1]), "pre-entry target ignored at replay edge");
var next = await Run([pending, pending with {Id="second"}], [decision, early, later], pre);
Check(next.Rows.All(r => r is {Status: TradeStatus.TP, HoldingBars: 1, ConfirmedLater: false}) &&
    reads.SequenceEqual([1]), "duplicate requests coalesced, exit on later ordinary candle");
var now = await Run([pending], [decision, early, later], Tape(early,106,100,99,107,101));
Check(now.Rows[0] is {Status: TradeStatus.TP, HoldingBars: 0, ExitTimeResolution: "level1_tick"} &&
    now.Rows[0].ExitUtc == early.OpenUtc.AddSeconds(4), "identical OHLC but target reached after actual entry");
var stop = await Run([pending], [decision, both], Tape(both,102,105,100,94,103));
Check(stop.Rows[0] is {Status: TradeStatus.SL, ExitPrice: 95, HoldingBars: 0}, "ignore pre-fill high in a double touch");
var two = await Run([closeEntry, sell], [decision, both], Tape(both,102,105,100,94,103));
Check(two.Rows.All(r => r.Status == TradeStatus.TP) && reads.Count == 1, "existing long and pending short take different paths on one tape");
var opposite = await Run([closeEntry], [decision, both], Tape(both,102,100,94,105,103));
Check(opposite.Rows[0].Status == TradeStatus.SL, "reversing the extrema reverses the result");
var gapBar = Bar(1,90,106,100);
var gap = await Run([closeEntry], [decision,gapBar], Tape(gapBar,90,106,100));
Check(gap.Rows[0] is {Status:TradeStatus.SL,ExitPrice:90}, "open position gap through stop uses actual open");
var unknown = await Run([pending], [decision, early, later], null);
Check(unknown.Rows[0] is {Status:TradeStatus.AMBIGUOUS_ENTRY, PnlTicks:null, Coverage:"unverified_ticks"} &&
    reads.Count == 1, "no later-bar shortcut if entry chronology unavailable");
var failBoth = await Run([closeEntry], [decision,both], null);
Check(failBoth.Rows[0] is {Status:TradeStatus.AMBIGUOUS_BOTH, ExitUtc:null}, "no invented ordering on missing tape");
var tied = Prints(both,102,105,100,94,103);
tied[2] = tied[2] with {Utc = tied[1].Utc};
tied[3] = tied[3] with {Utc = tied[1].Utc};
var sameTime = await Run([closeEntry], [decision, both], ReplayTape.Verify(both,tied,"atas_tick"));
Check(sameTime.Rows[0].Status == TradeStatus.AMBIGUOUS_BOTH, "equal-time conflict left unresolved");
Check(ReplayTape.Verify(both, Prints(both,102,105,94,103),"x") == null &&
    ReplayTape.Verify(both, Prints(both,102,106,100,94,103),"x") == null &&
    ReplayTape.Verify(both, [..tied[..^1],tied[^1] with {Utc=both.CloseUtc}],"x") == null,
    "reject partial volume, mismatched high, or a print belonging to the next candle");
var secondConflict = Bar(2,101,106,94,102);
reads.Clear();
var afterTwo = await new ReplayAnalysis().RunAsync([pending], [decision,early,secondConflict],
    [new("training",t,secondConflict.CloseUtc)], 1,1,false,false,(b,_) =>
    {
        reads.Add(b.Index);
        return Task.FromResult<ReplayTape?>(b.Index == 1 ? pre : Tape(secondConflict,101,106,94,102));
    },default);
Check(reads.SequenceEqual([1,2]) && afterTwo.Rows[0] is {Status:TradeStatus.TP,HoldingBars:1},
    "resolve another conflict later without replaying the interval");
var changed = ReplayRules.Move(pending,PriceHandle.Entry,99.3m,1);
Check(changed is {EntryPrice:99,TargetPrice:104,StopPrice:94} &&
    ReplayRules.Move(sell, PriceHandle.Target,105,1).TargetPrice == 99 &&
    ReplayRules.Move(pending, PriceHandle.Stop,105,1).StopPrice == 99, "editing keeps bracket order and grid");
var book = ReplayBook.Empty.Seek(t+period).Put(pending).Put(sell with {LeftUtc=t+period});
Check(book.Revealed(t+period,period,null).Length == 1 && book.Revealed(t,period,null).Length == 0 &&
    book.Stop().Plans.Length == 2, "rewind hides later plans without erasing them");
Check(ReplayRules.LastClosed(3, i=>t+period*(i+1),t+period*2)==1 &&
    ReplayRules.LastClosed(3, i=>t+period*(i+1),t)==-1,"closed-bar cursor includes exact end only");
var moved = ReplayRules.Move(pending,PriceHandle.Stop,97m,1m);
var d = ReplayRules.Distances(moved, .1m);
Check(d.Reward==50 && d.Risk==30 && d.Ratio==5m/3m && ReplayRules.Distances(sell, .25m)==(20,20,1),
    "tick labels use the chart tick and reward / risk in both directions");
var unfilled = Bar(1,102,104,101);
var wait = await Run([pending], [decision, unfilled], null);
var cancelBook = ReplayBook.Empty.Seek(unfilled.CloseUtc).Put(pending)
    .CancelPending(pending.Id,unfilled.CloseUtc,wait.Rows.Single());
var voided = await Run(cancelBook.Plans,[decision,unfilled,secondConflict],null);
var voidRow = voided.Rows.Single();
Check(voidRow is { Status:TradeStatus.CANCELLED, EntryUtc:null, ExitUtc:null, PnlTicks:null, ObservedBars:1 }
      && reads.Count==0 && TrainingStatistics.Calculate(voided) is {Cancelled:1, Pending:0, Total.Closed:0},
    "cancellation prevents all future fills and requests and is excluded from performance");
var rewound = await Run(cancelBook.Plans,[decision,unfilled,secondConflict], null, decision.CloseUtc);
Check(rewound.Rows.Single().Status==TradeStatus.PENDING &&
    cancelBook.Revealed(decision.CloseUtc,period,null).Single().CancelledUtc==null,
    "rewind and restricted windows do not disclose a future cancellation");
var immediateCancel = ReplayBook.Empty.Seek(decision.CloseUtc).Put(pending)
    .CancelPending(pending.Id,decision.CloseUtc,waiting.Rows.Single());
Check((await Run(immediateCancel.Plans,[decision,early],pre)).Rows.Single().Status==TradeStatus.CANCELLED && reads.Count==0,
    "a pending order can be cancelled at the decision close without seeing any later prints");
bool blocked=false;
try { ReplayBook.Empty.Seek(early.CloseUtc).Put(pending).CancelPending(pending.Id,early.CloseUtc,open.Rows.Single()); }
catch(InvalidOperationException) {blocked=true;}
Check(blocked, "an open position cannot be cancelled");
var pastFill=await Run([pending with { CancelledUtc=early.CloseUtc }],[decision,early,later],pre);
Check(pastFill.Rows.Single().Status==TradeStatus.TP, "an earlier fill takes precedence over cancellation");
using (var csv = new StringWriter())
{
    TrainingCsv.Write(csv,new ExportContext("GC","TimeFrame","M5",1,8,1,t),[voidRow,rewound.Rows.Single()],true);
    var lines=csv.ToString().Split('\n',StringSplitOptions.RemoveEmptyEntries).Select(s=>s.TrimEnd()).ToArray();
    Check(lines[0].EndsWith("cancel_time_utc8") && lines[1].Contains("\"CANCELLED\",\"0\"") &&
        lines[1].EndsWith("\"2025-10-01 16:10:00\"") && lines[2].EndsWith("\"\""),
        "only actually cancelled plans export the Beijing cancellation timestamp");
}
var restored = book with {ImportedIds=[pending.Id]};
TrainingPlan[] old = [pending, pending with {Id = "native-2"}];
Check(restored.AdditionalNativePlans(old,early.CloseUtc).Single().Id=="native-2" &&
    restored.Remove(pending.Id).AdditionalNativePlans(old,early.CloseUtc).Single().Id=="native-2",
    "the original native drawing never duplicates or revives a restored plan");
var root = Path.Combine(AppContext.BaseDirectory,"simulation-test-"+Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var a=new ReplayBookStore(root,"GC/M5");
    var b=new ReplayBookStore(root,"GC/M5");
    a.Load(); b.Load(); a.Save(book);
    var refused=false;
    try {b.Save(ReplayBook.Empty);} catch(IOException){refused=true;}
    Check(refused && b.Load().Plans.SequenceEqual(book.Plans) && new ReplayBookStore(root,"GC/H1").Load().Plans.Length==0,
        "state survives reload and stale chart cannot overwrite another chart");
    var legacyFile=Path.Combine(root,"old.json");
    File.WriteAllText(legacyFile,"""{"GC":{"Active":true,"CutUtc":"2025-10-02T19:05:00"}}""");
    Check(ReplayBookStore.LegacyCut(legacyFile,"GC")?.Kind==DateTimeKind.Utc && ReplayBookStore.LegacyCut(legacyFile,"ES")==null,
        "optional old cursor is read by instrument in UTC");
    Directory.CreateDirectory(Path.Combine(root,"GC"));
    var sample=Path.Combine(root,"GC","atas_export_GC_20251001.csv");
    File.WriteAllLines(sample,new[]{"time,index,price,volume,side,parent_id"}
        .Concat(Enumerable.Range(1,500).Select(i=>$"{t.AddMilliseconds(i):O},{i},105,1,Buy,"))
        .Concat(Prints(early,106,107,100,99,101).Select((x,i)=>$"{x.Utc:O},{501+i},{x.Price},1,Buy,"))
        .Append($"{early.CloseUtc:O},506,110,1,Buy,"));
    Check(DailyReplayTicks.Read(root,"GC",early,default)?.Trace(pending,true)?.Entry==early.OpenUtc.AddSeconds(3),
        "seek only the requested minute range, exclude the first tick at close");
    var incomplete = File.ReadAllLines(sample);
    incomplete[^3] = incomplete[^3].Replace(",504,", ",506,");
    File.WriteAllLines(sample, incomplete);
    Check(DailyReplayTicks.Read(root,"GC",early,default) is null, "reject missing or repeated print index");
}
finally
{
    foreach(var file in Directory.EnumerateFiles(root)) File.Delete(file);
    var gc = Path.Combine(root, "GC");
    if (Directory.Exists(gc)) {File.Delete(Path.Combine(gc,"atas_export_GC_20251001.csv")); Directory.Delete(gc);}
    Directory.Delete(root);
}

if (args.Length == 2)
{
    // Optional integration check. All inputs are read-only and are never copied to the repo.
    var models = new List<TrainingPlan>();
    using var parser = new TextFieldParser(args[0]);
    parser.SetDelimiters(",");
    var header = parser.ReadFields()!;
    while (!parser.EndOfData)
    {
        var row = header.Zip(parser.ReadFields()!).ToDictionary(pair=>pair.First,pair=>pair.Second);
        DateTime Utc(string col) => TrainingTime.ToUtc(DateTime.Parse(row[col],CultureInfo.InvariantCulture));
        decimal Number(string col) => decimal.Parse(row[col],CultureInfo.InvariantCulture);
        models.Add(new TrainingPlan(row["object_id"],row["side"]=="BUY",Utc("visual_left_utc8"),Utc("visual_right_utc8"),
            Number("entry_price"),Number("stop_price"),Number("target_price"),false,true));
    }
    var data = new List<TrainingBar>();
    foreach (var day in new[]{"20250930","20251001","20251002"})
    {
        foreach (var line in File.ReadLines(Path.Combine(args[1],"GC","atas_export_GC_"+day+".csv")).Skip(1))
        {
            var f=line.Split(',');
            var at=DateTime.SpecifyKind(DateTime.Parse(f[0],CultureInfo.InvariantCulture),DateTimeKind.Utc);
            if(at < t.Date.AddMinutes(-30) || at >= t.Date.AddDays(1).AddHours(19).AddMinutes(5))continue;
            var start=new DateTime(at.Ticks/period.Ticks*period.Ticks,DateTimeKind.Utc);
            var price=decimal.Parse(f[2],CultureInfo.InvariantCulture);
            if(data.Count==0 || data[^1].OpenUtc!=start) data.Add(new(data.Count,start,start+period,price,price,price,price,true));
            var bar=data[^1];
            data[^1]=bar with {High=Math.Max(bar.High,price),Low=Math.Min(bar.Low,price),Close=price,
                Volume=bar.Volume+decimal.Parse(f[3],CultureInfo.InvariantCulture)};
        }
    }
    var analysis = new ReplayAnalysis();
    var actual = new Dictionary<int, ReplayTape?>();
    var result=await analysis.RunAsync(models,data,[TrainingWindow.AllLoaded(data)],1,.1m,false,false,
        (b,ct)=>Task.FromResult(actual[b.Index] = DailyReplayTicks.Read(args[1],"GC",b,ct)),default);
    var s=TrainingStatistics.Calculate(result);
    Console.WriteLine($"{data.Count} M5 bars, requested {analysis.Requested}, verified {analysis.Verified}, W/L {s.Total.Wins}/{s.Total.Losses}, net={s.Total.TotalR:F4} R");
    foreach(var r in result.Rows.Where(r=>r.EntryTimeResolution=="level1_tick"))
    {
        var onEntry = actual[r.EntryBar!.Value.Index]!.Trace(r.Plan,true);
        Console.WriteLine($"{TrainingTime.Format(r.EntryUtc)} @ {r.Plan.EntryPrice}, at entry bar close: {onEntry?.Exit?.ToString() ?? "OPEN"}, " +
            $"resolved {r.Status} {r.PnlTicks} ticks, {TrainingTime.Format(r.TouchBar?.OpenUtc)} to {TrainingTime.Format(r.ExitUtc)} ({r.ExitTimeResolution})");
    }
    Check(analysis.Requested==3 && analysis.Verified==3 && s.Total is {Wins:26, Losses:27} && s.AmbiguousEntry==0,
        "GC replay resolves all three ambiguous entries by reading three specific candles");
}
Console.WriteLine($"{passed} replay checks passed");
