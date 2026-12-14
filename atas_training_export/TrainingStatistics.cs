using System;
using System.Collections.Generic;
using System.Linq;

namespace TrainingPlanExport;

internal sealed record TradeMetrics(int Plans, int Closed, int Wins, int Losses,
    decimal TotalR, decimal? PayoffRatio, double? TradeSharpe)
{
    public decimal? WinRate => Closed == 0 ? null : (decimal)Wins / Closed;
    public decimal? AverageR => Closed == 0 ? null : TotalR / Closed;

    public static TradeMetrics Calculate(int plans, IEnumerable<decimal> returns)
    {
        int closed = 0, wins = 0, losses = 0;
        decimal gains = 0, lossMagnitude = 0;
        double mean = 0, squaredDeviations = 0;
        foreach (var r in returns)
        {
            closed++;
            if (r > 0) { wins++; gains += r; }
            if (r < 0) { losses++; lossMagnitude -= r; }

            // Per-trade R, zero benchmark and sample standard deviation. No annualization.
            var difference = (double)r - mean;
            mean += difference / closed;
            squaredDeviations += difference * ((double)r - mean);
        }
        decimal? payoff = wins > 0 && losses > 0 ? (gains / wins) / (lossMagnitude / losses) : null;
        double? sharpe = closed >= 2 && squaredDeviations > 0
            ? mean / Math.Sqrt(squaredDeviations / (closed - 1)) : null;
        return new TradeMetrics(plans, closed, wins, losses, gains - lossMagnitude, payoff, sharpe);
    }
}

internal readonly record struct EquityPoint(int Closed, decimal Value, decimal Drawdown);

internal sealed record TrainingStatistics(TradeMetrics Total, TradeMetrics Long, TradeMetrics Short,
    IReadOnlyList<EquityPoint> Curve, int Pending, int Open, int AmbiguousBoth, int AmbiguousEntry,
    int Invalid, int MissingHistory, int IncompleteHistory, int ConfirmedLater, int Cancelled)
{
    // Fixed initial risk keeps overlapping positions independent of their exit order.
    private const decimal RiskPerR = 0.01m;
    public decimal EndValue => Curve[^1].Value;
    public decimal MaxDrawdown => Curve.Max(p => p.Drawdown);

    public static TrainingStatistics Calculate(AnalysisReport report)
    {
        var rows = report.Rows;
        var closed = rows.Where(row => row.CountsForStatistics)
            .OrderBy(row => row.ExitUtc).ToArray();
        if (closed.Any(row => row.ExitUtc == null || row.RMultiple == null))
            throw new InvalidOperationException("已平仓的训练记录缺少出场时间或风险倍数。");

        var points = new List<EquityPoint> { new(0, 1, 0) };
        decimal highWater = 1, cumulativeR = 0;
        int settled = 0;
        // The OHLC model often gives several exits the same time. Settle those together so
        // sorting drawings by ID cannot manufacture an intermediate peak or drawdown.
        foreach (var group in closed.GroupBy(row => row.ExitUtc!.Value))
        {
            cumulativeR += group.Sum(row => row.RMultiple!.Value);
            settled += group.Count();
            var value = 1 + cumulativeR * RiskPerR;
            highWater = Math.Max(highWater, value);
            points.Add(new EquityPoint(settled, value, (highWater - value) / highWater));
        }

        TradeMetrics Side(bool isLong) => TradeMetrics.Calculate(rows.Count(row => row.Plan.IsLong == isLong),
            closed.Where(row => row.Plan.IsLong == isLong).Select(row => row.RMultiple!.Value));
        int Count(TradeStatus status) => rows.Count(row => row.Status == status);
        return new TrainingStatistics(TradeMetrics.Calculate(rows.Count, closed.Select(row => row.RMultiple!.Value)),
            Side(true), Side(false), points, Count(TradeStatus.PENDING), Count(TradeStatus.OPEN),
            Count(TradeStatus.AMBIGUOUS_BOTH), Count(TradeStatus.AMBIGUOUS_ENTRY),
            Count(TradeStatus.INVALID_PLAN), report.MissingPlanHistory,
            rows.Count(row => row.Coverage == "loaded_history_ends_before_range"),
            closed.Count(row => row.ConfirmedLater), Count(TradeStatus.CANCELLED));
    }
}
