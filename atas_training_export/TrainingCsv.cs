using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace TrainingPlanExport;

public sealed record ExportContext(string Instrument, string ChartType, string Timeframe, decimal TickSize,
    double ChartUtcOffsetHours, int EntryOffsetBars, DateTime CapturedUtc);

public static class TrainingCsv
{
    public const string Header = "instrument,chart_type,timeframe,tick_size,object_id,side,plan_start_time_utc,plan_start_time_chart," +
        "entry_time_utc,entry_time_chart,entry_time_resolution,entry_bar_open_utc,entry_bar_close_utc,waiting_seconds,waiting_bars," +
        "entry_price,stop_price,target_price,planned_risk_ticks,planned_reward_ticks," +
        "status,exit_reason,exit_time_utc,exit_time_chart,exit_time_resolution,first_touch_bar_open_utc,first_touch_bar_close_utc,exit_price," +
        "holding_seconds,holding_bars,pnl_ticks_gross,r_multiple_gross,observed_until_utc,observed_bars,coverage," +
        "mfe_ticks_ohlc_upper_bound,mae_ticks_ohlc_upper_bound,visual_left_utc,visual_right_utc,entry_offset_bars,chart_utc_offset_hours,captured_utc,note";

    public static void Write(TextWriter writer, ExportContext context, IReadOnlyList<TrainingResult> rows)
    {
        string Utc(DateTime? time) => time?.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture) ?? "";
        string Chart(DateTime? time) => time?.AddHours(context.ChartUtcOffsetHours)
            .ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture) ?? "";
        string Number(decimal? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";
        writer.WriteLine(Header);
        foreach (var row in rows)
        {
            var p = row.Plan;
            var closed = row.Status is TradeStatus.TP or TradeStatus.SL;
            var valid = row.Status != TradeStatus.INVALID_PLAN;
            var values = new[]
            {
                context.Instrument, context.ChartType, context.Timeframe, Number(context.TickSize), p.Id, p.IsLong ? "BUY" : "SELL",
                Utc(row.PlanStartBar.OpenUtc), Chart(row.PlanStartBar.OpenUtc), Utc(row.EntryUtc), Chart(row.EntryUtc), row.EntryTimeResolution,
                Utc(row.EntryBar?.OpenUtc), Utc(row.EntryBar?.CloseUtc),
                row.EntryUtc.HasValue ? (row.EntryUtc.Value - row.PlanStartBar.OpenUtc).TotalSeconds.ToString("0.#######", CultureInfo.InvariantCulture) : "",
                row.EntryBar.HasValue ? (row.EntryBar.Value.Index - row.PlanStartBar.Index).ToString(CultureInfo.InvariantCulture) : "",
                Number(p.EntryPrice), Number(p.StopPrice), Number(p.TargetPrice),
                valid ? Number(Math.Abs(p.EntryPrice - p.StopPrice) / context.TickSize) : "",
                valid ? Number(Math.Abs(p.TargetPrice - p.EntryPrice) / context.TickSize) : "",
                row.Status.ToString(), closed ? row.Status.ToString() : "", Utc(row.ExitUtc), Chart(row.ExitUtc), row.ExitTimeResolution,
                Utc(row.TouchBar?.OpenUtc), Utc(row.TouchBar?.CloseUtc), Number(row.ExitPrice),
                row.ExitUtc.HasValue && row.EntryUtc.HasValue ? (row.ExitUtc.Value - row.EntryUtc.Value).TotalSeconds.ToString("0.#######", CultureInfo.InvariantCulture) : "",
                row.HoldingBars?.ToString(CultureInfo.InvariantCulture) ?? "", Number(row.PnlTicks), Number(row.RMultiple),
                Utc(row.ObservedUntilUtc), row.ObservedBars.ToString(CultureInfo.InvariantCulture), row.Coverage,
                Number(row.MfeOhlcBoundTicks), Number(row.MaeOhlcBoundTicks), Utc(p.LeftUtc), Utc(p.RightUtc),
                context.EntryOffsetBars.ToString(CultureInfo.InvariantCulture), context.ChartUtcOffsetHours.ToString(CultureInfo.InvariantCulture),
                Utc(context.CapturedUtc), row.Note
            };
            writer.WriteLine(string.Join(",", Array.ConvertAll(values, Escape)));
        }
    }

    private static string Escape(string value)
    {
        // Protect free-form labels/names when opened in spreadsheet software.
        if (value.Length > 0 && "=+@".Contains(value[0])) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
