using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace TrainingPlanExport;

public sealed record TrainingPlan(string Id, bool IsLong, DateTime LeftUtc, DateTime RightUtc,
    decimal EntryPrice, decimal StopPrice, decimal TargetPrice, bool Selected, bool Visible);

public readonly record struct TrainingBar(int Index, DateTime OpenUtc, DateTime CloseUtc,
    decimal Open, decimal High, decimal Low, decimal Close, bool Complete);

/// <summary>Plan starts in [Start, End]; inspected complete bars may close exactly at End.</summary>
public sealed record TrainingWindow(string Label, DateTime StartUtc, DateTime EndUtc);
public enum TradeStatus { TP, SL, PENDING, OPEN, AMBIGUOUS_BOTH, AMBIGUOUS_ENTRY, INVALID_PLAN }

public sealed record TrainingResult(TrainingPlan Plan, TrainingWindow Window, TrainingBar PlanStartBar,
    TrainingBar? EntryBar, DateTime? EntryUtc, string EntryTimeResolution,
    TradeStatus Status, TrainingBar? TouchBar, DateTime? ExitUtc, decimal? ExitPrice, string ExitTimeResolution,
    int? HoldingBars, decimal? PnlTicks, decimal? RMultiple, DateTime ObservedUntilUtc, int ObservedBars,
    string Coverage, decimal MfeOhlcBoundTicks, decimal MaeOhlcBoundTicks, string Note);

public sealed record AnalysisReport(IReadOnlyList<TrainingResult> Rows, int CapturedPlans, int FilteredPlans,
    int MissingPlanHistory);

public static class TrainingAnalysis
{
    public static void ValidateWindows(IReadOnlyList<TrainingWindow> windows)
    {
        if (windows.Count == 0) throw new ArgumentException("请至少添加一个训练区间。");
        var sorted = windows.OrderBy(x => x.StartUtc).ToArray();
        for (var i = 0; i < sorted.Length; i++)
        {
            if (sorted[i].StartUtc >= sorted[i].EndUtc) throw new ArgumentException("每个区间的结束时间必须晚于开始时间。");
            if (i > 0 && sorted[i].StartUtc <= sorted[i - 1].EndUtc)
                throw new ArgumentException("训练区间不能重叠或共用边界时刻，避免同一笔计划重复或混用观察期限。");
        }
    }

    public static AnalysisReport Run(IReadOnlyList<TrainingPlan> plans, IReadOnlyList<TrainingBar> bars,
        IReadOnlyList<TrainingWindow> windows, int entryOffsetBars, decimal tickSize, bool selectedOnly, bool includeHidden)
    {
        ValidateWindows(windows);
        if (tickSize <= 0 || entryOffsetBars < 0 || entryOffsetBars > 5000)
            throw new ArgumentException("无效的最小价格变动或开仓后移根数。");
        for (var i = 0; i < bars.Count; i++)
        {
            var b = bars[i];
            if (b.CloseUtc < b.OpenUtc || b.High < b.Low || b.Open < b.Low || b.Open > b.High ||
                b.Close < b.Low || b.Close > b.High || (i > 0 && b.OpenUtc < bars[i - 1].OpenUtc))
                throw new ArgumentException("K 线数据无效或未按时间排列。");
        }
        var results = new List<TrainingResult>();
        var missing = 0;
        var filtered = 0;
        foreach (var plan in plans.GroupBy(x => x.Id, StringComparer.Ordinal).Select(x => x.Last()))
        {
            if ((selectedOnly && !plan.Selected) || (!includeHidden && !plan.Visible)) { filtered++; continue; }
            var anchor = AnchorBar(bars, plan.LeftUtc);
            var start = anchor < 0 ? -1 : anchor + entryOffsetBars;
            if (start < 0 || start >= bars.Count) { missing++; continue; }
            var window = windows.SingleOrDefault(x => bars[start].OpenUtc >= x.StartUtc && bars[start].OpenUtc <= x.EndUtc);
            if (window is null) { filtered++; continue; }
            results.Add(Evaluate(plan, bars, start, window, tickSize));
        }
        return new AnalysisReport(results.OrderBy(x => x.PlanStartBar.OpenUtc).ThenBy(x => x.Plan.Id, StringComparer.Ordinal).ToArray(),
            plans.Count, filtered, missing);
    }

    private static int AnchorBar(IReadOnlyList<TrainingBar> bars, DateTime anchor)
    {
        int left = 0, right = bars.Count - 1, found = -1;
        while (left <= right)
        {
            var mid = (left + right) / 2;
            if (bars[mid].OpenUtc <= anchor) { found = mid; left = mid + 1; } else right = mid - 1;
        }
        // A left anchor in unloaded history, a closed-market gap, or beyond loaded data is not guessed.
        // Non-time charts can have multiple candles with the same timestamp. A native time anchor
        // cannot distinguish those candles, so do not silently pick the last one.
        if (found > 0 && bars[found - 1].OpenUtc == bars[found].OpenUtc) return -1;
        return found >= 0 && anchor <= bars[found].CloseUtc ? found : -1;
    }

    private static TrainingResult Evaluate(TrainingPlan plan, IReadOnlyList<TrainingBar> bars, int start,
        TrainingWindow window, decimal tick)
    {
        var startBar = bars[start];
        TrainingBar? entryBar = null;
        DateTime? entryUtc = null;
        var entryResolution = "";
        var entryIndex = -1;
        var observed = startBar.OpenUtc;
        var observedBars = 0;
        var coverage = "loaded_history_ends_before_range";
        decimal mfe = 0, mae = 0;
        TrainingResult Result(TradeStatus status, TrainingBar? touch, DateTime? exit, decimal? price,
            string resolution, int? holdingBars, decimal? pnl, decimal? r, string dataCoverage, string note)
            => new(plan, window, startBar, entryBar, entryUtc, entryResolution,
                status, touch, exit, price, resolution, holdingBars, pnl, r,
                observed, observedBars, dataCoverage, mfe, mae, note);
        var valid = plan.EntryPrice > 0 && plan.StopPrice > 0 && plan.TargetPrice > 0 &&
            (plan.IsLong ? plan.StopPrice < plan.EntryPrice && plan.EntryPrice < plan.TargetPrice :
                plan.TargetPrice < plan.EntryPrice && plan.EntryPrice < plan.StopPrice);
        if (!valid)
            return Result(TradeStatus.INVALID_PLAN, null, null, null, "", null, null, null,
                "not_evaluated", "止盈/止损与方向不一致，计划保留但未计算结果。");
        for (var i = start; i < bars.Count; i++)
        {
            var bar = bars[i];
            if (bar.CloseUtc > window.EndUtc)
            {
                coverage = bar.OpenUtc < window.EndUtc ? "partial_end_bar_excluded" : "range_end_before_next_bar";
                break;
            }
            if (!bar.Complete) { coverage = "forming_bar_excluded"; break; }
            observedBars++;
            observed = bar.CloseUtc;
            var justEntered = entryBar == null;
            if (justEntered)
            {
                // Native drawings contain a price level, not a broker order type. Use a strict
                // traded-range touch model; an untouched level skipped by a gap is not a fill.
                if (bar.Low > plan.EntryPrice || bar.High < plan.EntryPrice) continue;
                entryBar = bar;
                entryIndex = i;
                var atOpen = bar.Open == plan.EntryPrice;
                entryUtc = atOpen ? bar.OpenUtc : bar.CloseUtc;
                entryResolution = atOpen ? "bar_open_model" : "bar_close_estimate";
            }
            mfe = Math.Max(mfe, Math.Max(0, (plan.IsLong ? bar.High - plan.EntryPrice : plan.EntryPrice - bar.Low) / tick));
            mae = Math.Max(mae, Math.Max(0, (plan.IsLong ? plan.EntryPrice - bar.Low : bar.High - plan.EntryPrice) / tick));
            var stopAtOpen = plan.IsLong ? bar.Open <= plan.StopPrice : bar.Open >= plan.StopPrice;
            var targetAtOpen = plan.IsLong ? bar.Open >= plan.TargetPrice : bar.Open <= plan.TargetPrice;
            var stopHit = plan.IsLong ? bar.Low <= plan.StopPrice : bar.High >= plan.StopPrice;
            var targetHit = plan.IsLong ? bar.High >= plan.TargetPrice : bar.Low <= plan.TargetPrice;
            TradeStatus? status = stopHit && targetHit ? TradeStatus.AMBIGUOUS_BOTH :
                stopHit ? TradeStatus.SL : targetHit ? TradeStatus.TP : null;
            if (status is null) continue;
            if (status == TradeStatus.AMBIGUOUS_BOTH)
                return Result(status.Value, bar, null, null, "", null, null, null, "first_touch_found",
                    "同根K线同时触及TP和SL，OHLC无法确定先后；出场和收益留空。");
            if (justEntered && bar.Open != plan.EntryPrice)
            {
                var level = status == TradeStatus.TP ? plan.TargetPrice : plan.StopPrice;
                // A threshold across the entry line from the open must be reached after entry.
                // A close beyond the threshold also proves a post-entry touch. Otherwise the
                // candle's extreme may predate the fill; do not manufacture a same-bar exit.
                var acrossEntry = (bar.Open > plan.EntryPrice) != (level > plan.EntryPrice);
                var closesBeyond = level > plan.EntryPrice ? bar.Close >= level : bar.Close <= level;
                if (!acrossEntry && !closesBeyond)
                    return Result(TradeStatus.AMBIGUOUS_ENTRY, bar, null, null, "", null, null, null, "first_touch_found",
                        "入场根触及一个出场阈值，但可能发生在入场之前；先后不明，出场和收益留空。");
            }
            var gap = !justEntered && (stopAtOpen || targetAtOpen);
            // Stop gaps use open (adverse slippage); target gaps conservatively use planned limit.
            var price = gap && stopAtOpen ? bar.Open : status == TradeStatus.TP ? plan.TargetPrice : plan.StopPrice;
            var exit = gap ? bar.OpenUtc : bar.CloseUtc;
            var pnl = (plan.IsLong ? price - plan.EntryPrice : plan.EntryPrice - price) / tick;
            var risk = Math.Abs(plan.EntryPrice - plan.StopPrice) / tick;
            return Result(status.Value, bar, exit, price,
                gap ? "bar_open_model" : "bar_close_estimate", i - entryIndex, pnl, pnl / risk,
                "first_touch_found",
                gap ? "开盘已越过阈值；SL按开盘价，TP按计划价。" : "触及所在K线已知，准确盘中时刻未知；出场时间取该K线收盘。" );
        }
        if (observed >= window.EndUtc) coverage = "range_end_reached";
        return Result(entryBar == null ? TradeStatus.PENDING : TradeStatus.OPEN, null, null, null, "", null, null, null,
            coverage, entryBar == null ? "截至已观察的完整K线仍未触及入场价；保留挂单，入场和出场信息留空。" :
                "已触及入场价，但截至已观察的完整K线仍未触及TP/SL；出场和收益留空。");
    }
}

public static class ChartPeriod
{
    public static TimeSpan? Parse(string chartType, string frame)
    {
        if (chartType == "Seconds" && int.TryParse(frame, out var seconds) && seconds > 0)
            return TimeSpan.FromSeconds(seconds);
        if (chartType != "TimeFrame") return null;
        if (frame == "Daily") return TimeSpan.FromDays(1);
        if (frame == "Weekly") return TimeSpan.FromDays(7);
        if (frame.Length < 2 || !int.TryParse(frame.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) || count <= 0)
            return null;
        return frame[0] switch { 'M' => TimeSpan.FromMinutes(count), 'H' => TimeSpan.FromHours(count),
            'D' => TimeSpan.FromDays(count), 'W' => TimeSpan.FromDays(7 * count), _ => null };
    }
}
