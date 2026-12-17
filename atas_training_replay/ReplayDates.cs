using System;
using System.Collections;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Advanced_Time_And_Sales.Chartingg;
using ATAS.Indicators;
using CrossInstrumentDrawings;
using OFT.Controls.Chart.TimeFrameSelector;
using OFT.Platform.Core.Models.Chart;
using OFT.Platform.ViewModels.Charting;

namespace TrainingPlanExport;

internal static class ChartDates
{
    public static ReviewDates? Fixed(TimeFrameParameters? frame)
    {
        if (frame == null || !(frame.IgnoreAutoSetDate ||
            frame.LoadCustomDateSetting && frame.CustomDateSetting == TimeframeCustomDateSettingType.DaysPeriod))
            return null;
        var from = DateOnly.FromDateTime(frame.CustomStartDate);
        var to = DateOnly.FromDateTime(frame.CustomEndDate);
        return from != default && from <= to ? new(from, to) : null;
    }

    public static TimeFrameParameters WithDates(TimeFrameParameters original, ReviewDates dates)
    {
        // Clone the actual period (M5, H1, etc). No changes to a shared preset.
        var next = original.Clone();
        next.IgnoreAutoSetDate = false;
        next.EndDateFromMenu = default;
#pragma warning disable CS0618 // ATAS migrates non-null legacy flags over the new date mode when reopening templates.
        next.LoadCustomDaysCount = next.LoadCustomEndDate = null;
#pragma warning restore CS0618
        next.IsCustomPeriodSet = true;
        next.LoadCustomDateSetting = true;
        next.CustomDateSetting = TimeframeCustomDateSettingType.DaysPeriod;
        next.CustomStartDate = dates.From.ToDateTime(TimeOnly.MinValue);
        next.CustomEndDate = dates.To.ToDateTime(TimeOnly.MinValue);
        return next;
    }

    public static bool HasStrategies(ChartCore core)
    {
        // Query the same per-chart manager ATAS uses during a period change.
        // Never serialize any strategy settings or use a global list of accounts.
        var field = typeof(ChartCore).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .SingleOrDefault(f => f.FieldType.FullName == "OFT.Platform.Managers.Strategies.Chart.IChartStrategiesManager");
        if (field?.GetValue(core) is not { } manager ||
            field.FieldType.GetMethod("GetStrategies", [typeof(IChartCore)])?.Invoke(manager, [core]) is not IEnumerable items)
            throw new NotSupportedException("无法核实专用图是否有策略，未切换日期。");
        return items.Cast<object>().Any();
    }
}

public sealed partial class TrainingReplayIndicator
{
    private const string ReplayVersion = "1.6.1";
    private volatile bool _changingDates;
    private string? _historyFailure;
    private ReviewDates? _loadedDates;
    private DateTime _firstLoaded;

    [Display(Name = "专用截图图表（允许切换日期）", GroupName = "复盘截图", Order = 3,
        Description = "仅在独立、未联动、无策略的截图图表启用。需同时填写通道名。此图停用训练操作，允许本机按日期重新加载历史。")]
    public bool AllowHistoryChange { get; set; }

    private bool DedicatedReview => AllowHistoryChange && !string.IsNullOrWhiteSpace(ReviewChannel);

    private ReviewDates? TrainingDates(IChart chart, bool reset)
    {
        // Prefer the date picker, including dates without trades. A rolling chart
        // has no fixed interval. Freeze its observed coverage until the next load.
        var fixedDates = ChartDates.Fixed((chart.ColorsStore as ChartParameters)?.TimeFrame);
        if (fixedDates.HasValue)
        {
            _loadedDates = null;
            return fixedDates;
        }
        var first = StartAt(0);
        if (reset || _loadedDates == null || first != _firstLoaded)
        {
            var last = StartAt(CurrentBar - 1);
            if (first == default || last < first) throw new InvalidDataException("等待图表历史日期。");
            _firstLoaded = first;
            _loadedDates = new(DateOnly.FromDateTime(first.AddHours(8)), DateOnly.FromDateTime(last.AddHours(8)));
        }
        return _loadedDates;
    }

    private string? BlockHistoryChange(ChartCore core)
    {
        if (!DedicatedReview) return "请仅在专用图开启「专用截图图表（允许切换日期）」。";
        if (_disposed != 0 || !Visible || _reviewServer?.Channel != ReviewChannel.Trim() ||
            _recording != null || _requestedView != null || _pressed || _drag != null ||
            _tool != Tool.Normal || _reportBusy != 0 || _statistics != null || _book.Active ||
            _session is { Dedicated: false })
            return "当前图表正在使用，无法切换日期。";
        if (core.IsLoading || _changingDates) return "图表正在加载历史。";
        try
        {
            if (ChartDates.HasStrategies(core)) return "此图包含 ATAS 策略，拒绝重新加载。";
            if (NativeChartAccess.Get(core.ParentViewModel, "LinkedPanels") is IEnumerable links &&
                links.Cast<object>().Any()) return "请使用没有联动面板的专用图。";
        }
        catch (Exception) { return "无法核实图表策略或联动状态，未切换日期。"; }
        return null;
    }

    private static Guid PanelIdentity(ChartCore core)
    {
        // The panel survives a history reload even if the indicator is recreated.
        var panel = core.ParentViewModel;
        var id = NativeChartAccess.Get(panel, "Id") as string;
        if (string.IsNullOrEmpty(id)) id = RuntimeHelpers.GetHashCode(panel).ToString("X8");
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.ProcessId + "/" + id)).AsSpan(0, 16));
    }

    private HistoryReply HandleHistory(HistoryCommand command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        command.Validate();
        System.Windows.Application.Current?.Dispatcher.VerifyAccess();
        if (_disposed != 0 || ChartInfo is not { } chart || InstrumentInfo is not { } info ||
            NativeChartAccess.ResolveCore(chart) is not ChartCore core || core.Parameters.TimeFrame is not { } frame ||
            ChartPeriod.Parse(chart.ChartType, chart.TimeFrame) is not { } period)
            throw new InvalidOperationException("未找到可用的 ATAS 时间图。");
        var requested = command.Dates;
        var current = ChartDates.Fixed(frame);
        var chartId = PanelIdentity(core);
        Action? start = null;
        var blocked = BlockHistoryChange(core);
        if (requested is { } range)
        {
            if (command.ChartId != chartId) throw new InvalidOperationException("图表已变更，请重新读取状态。");
            if (blocked != null) throw new InvalidOperationException(blocked);
            range.Validate((int)period.TotalSeconds);
            _historyFailure = null;
            if (current != range || CurrentBar == 0)
            {
                var next = ChartDates.WithDates(frame, range);
                var channel = ReviewChannel;
                start = () => _ = ChangeDatesAsync(core, frame, next, channel, chartId);
            }
        }
        bool loading = _changingDates || core.IsLoading || !core.Parameters.IsReceivedHistoryCandles;
        int count = loading ? 0 : CurrentBar;
        return new(new(chartId, ReplayVersion, info.Instrument, info.Exchange, chart.ChartType, chart.TimeFrame,
            (int)period.TotalSeconds, current, count > 0 ? StartAt(0) : null, count > 0 ? StartAt(count - 1) : null,
            count, DedicatedReview, loading, blocked, _historyFailure, CurrentTraining), start);
    }

    private async Task ChangeDatesAsync(ChartCore core, TimeFrameParameters original, TimeFrameParameters next,
        string channel, Guid chartId)
    {
        try
        {
            if (BlockHistoryChange(core) is { } reason) throw new InvalidOperationException(reason);
            if (ReviewChannel != channel || PanelIdentity(core) != chartId || !ReferenceEquals(core.Parameters.TimeFrame, original)
                || ChartInfo == null || !ReferenceEquals(NativeChartAccess.ResolveCore(ChartInfo), core))
                throw new InvalidOperationException("截图图表已变化，取消日期切换。");
            _changingDates = true;
            await core.TimeFrameApplyParameters(next);
            if (ChartDates.Fixed(core.Parameters.TimeFrame) != ChartDates.Fixed(next))
                _historyFailure = "ATAS 未接受指定日期，请检查图表设置。";
        }
        catch (Exception e) { _historyFailure = e.GetBaseException().Message; }
        finally { _changingDates = false; }
    }
}
