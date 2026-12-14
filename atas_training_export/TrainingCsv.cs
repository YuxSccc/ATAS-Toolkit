using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace TrainingPlanExport;

public sealed record ExportContext(string Instrument, string ChartType, string Timeframe, decimal TickSize,
    double ChartUtcOffsetHours, int EntryOffsetBars, DateTime CapturedUtc);

// Only the presentation layer uses Beijing time. Candles, anchors and analysis windows stay in UTC.
internal static class TrainingTime
{
    public const int OffsetHours = 8;
    public const string TimestampFormat = "yyyy-MM-dd HH:mm:ss.FFFFFFF";
    private static readonly TimeSpan Offset = TimeSpan.FromHours(OffsetHours);

    private static DateTimeOffset Beijing(DateTime utc) =>
        new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToOffset(Offset);

    public static string Format(DateTime? utc) => utc.HasValue
        ? Beijing(utc.Value).ToString(TimestampFormat, CultureInfo.InvariantCulture) : "";

    public static string FileStamp(DateTime utc) => Beijing(utc).ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

    public static DateTime ToUtc(DateTime beijing) => new DateTimeOffset(beijing, Offset).UtcDateTime;
}

public static class TrainingCsv
{
    public const string Header = "instrument,chart_type,timeframe,tick_size,object_id,side,plan_start_time_utc8," +
        "status,included_in_stats,exclusion_reason," +
        "entry_time_utc8,entry_time_resolution,entry_bar_open_utc8,entry_bar_close_utc8,waiting_seconds,waiting_bars," +
        "entry_price,stop_price,target_price,planned_risk_ticks,planned_reward_ticks," +
        "exit_reason,exit_time_utc8,exit_time_resolution,first_touch_bar_open_utc8,first_touch_bar_close_utc8,exit_price," +
        "holding_seconds,holding_bars,pnl_ticks_gross,r_multiple_gross,observed_until_utc8,observed_bars,coverage," +
        "mfe_ticks_ohlc_upper_bound,mae_ticks_ohlc_upper_bound,visual_left_utc8,visual_right_utc8,entry_offset_bars,captured_utc8,note";

    public static void Write(TextWriter writer, ExportContext context, IReadOnlyList<TrainingResult> rows, bool includeCancellation = false)
    {
        string Number(decimal? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";
        writer.WriteLine(includeCancellation ? Header + ",cancel_time_utc8" : Header);
        foreach (var row in rows)
        {
            var p = row.Plan;
            var closed = row.CountsForStatistics;
            var valid = row.Status != TradeStatus.INVALID_PLAN;
            var values = new[]
            {
                context.Instrument, context.ChartType, context.Timeframe, Number(context.TickSize), p.Id, p.IsLong ? "BUY" : "SELL",
                TrainingTime.Format(row.PlanStartUtc), row.Status.ToString(), closed ? "1" : "0", ExclusionReason(row),
                TrainingTime.Format(row.EntryUtc), row.EntryTimeResolution,
                TrainingTime.Format(row.EntryBar?.OpenUtc), TrainingTime.Format(row.EntryBar?.CloseUtc),
                row.EntryUtc.HasValue ? (row.EntryUtc.Value - row.PlanStartUtc).TotalSeconds.ToString("0.#######", CultureInfo.InvariantCulture) : "",
                row.WaitingBars?.ToString(CultureInfo.InvariantCulture) ?? "",
                Number(p.EntryPrice), Number(p.StopPrice), Number(p.TargetPrice),
                valid ? Number(Math.Abs(p.EntryPrice - p.StopPrice) / context.TickSize) : "",
                valid ? Number(Math.Abs(p.TargetPrice - p.EntryPrice) / context.TickSize) : "",
                closed ? row.Status.ToString() : "", TrainingTime.Format(row.ExitUtc), row.ExitTimeResolution,
                TrainingTime.Format(row.TouchBar?.OpenUtc), TrainingTime.Format(row.TouchBar?.CloseUtc), Number(row.ExitPrice),
                !row.ConfirmedLater && row.ExitUtc.HasValue && row.EntryUtc.HasValue
                    ? (row.ExitUtc.Value - row.EntryUtc.Value).TotalSeconds.ToString("0.#######", CultureInfo.InvariantCulture) : "",
                row.HoldingBars?.ToString(CultureInfo.InvariantCulture) ?? "", Number(row.PnlTicks), Number(row.RMultiple),
                TrainingTime.Format(row.ObservedUntilUtc), row.ObservedBars.ToString(CultureInfo.InvariantCulture), row.Coverage,
                Number(row.MfeOhlcBoundTicks), Number(row.MaeOhlcBoundTicks), TrainingTime.Format(p.LeftUtc), TrainingTime.Format(p.RightUtc),
                (row.DecisionAtClose ? TrainingAnalysis.DecisionCloseOffset : context.EntryOffsetBars).ToString(CultureInfo.InvariantCulture),
                TrainingTime.Format(context.CapturedUtc), row.Note
            };
            writer.Write(string.Join(",", Array.ConvertAll(values, Escape)));
            if (includeCancellation)
                writer.Write("," + Escape(row.Status == TradeStatus.CANCELLED ? TrainingTime.Format(p.CancelledUtc) : ""));
            writer.WriteLine();
        }
    }

    private static string ExclusionReason(TrainingResult row)
    {
        if (row.CountsForStatistics) return "";
        if (row.Coverage == "unverified_ticks") return row.Note;
        if (row.Coverage == "decision_bar_incomplete") return "左锚点 K 线尚未收盘，计划尚未生效";
        var reason = row.Status switch
        {
            TradeStatus.PENDING when row.ObservedBars == 0 => "没有可检查的完整 K 线",
            TradeStatus.PENDING => "未触及入场价",
            TradeStatus.CANCELLED => "入场前已撤单",
            TradeStatus.OPEN => "已进场，未触及止盈或止损",
            TradeStatus.AMBIGUOUS_BOTH => "同根 K 线触及止盈和止损，先后不明",
            TradeStatus.AMBIGUOUS_ENTRY => row.Note,
            TradeStatus.INVALID_PLAN => "入场价、止盈或止损设置无效",
            _ => row.Note
        };
        return reason + (row.Coverage switch
        {
            "loaded_history_ends_before_range" => "（历史未加载到区间末尾）",
            "forming_bar_excluded" => "（末根 K 线尚未收盘）",
            "partial_end_bar_excluded" => "（跨过区间终点的 K 线已排除）",
            "range_end_before_next_bar" or "range_end_reached" => "（已到区间终点）",
            _ => ""
        });
    }

    private static string Escape(string value)
    {
        // Protect free-form labels/names when opened in spreadsheet software.
        if (value.Length > 0 && "=+@".Contains(value[0])) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
