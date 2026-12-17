using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace TrainingPlanExport;

public sealed partial class TrainingReplayIndicator
{
    private string _error = "";
    private int _reportBusy;
    private CancellationTokenSource? _work;
    private IReadOnlyList<TrainingWindow> _ranges = [];
    private TrainingStatisticsWindow? _statistics;
    private TrainingResult? _selectedResult;
    private bool CanCancel => _book.Active && _cut >= 0 &&
        _selectedResult is { Status: TradeStatus.PENDING } r &&
        r.Plan.Id == _selected && r.ObservedUntilUtc == _book.CutUtc;

    private bool IsCancelled(TrainingPlan plan) =>
        plan.CancelledUtc is { } when && (!_book.Active || when <= _book.CutUtc);

    [Display(Name = "最近一次错误", GroupName = "统计", Order = 4)]
    [ReadOnly(true)]
    public string LastReplayError => _error;

    private void InvalidateResults()
    {
        StopOutcomeLookup();
        Interlocked.Exchange(ref _work, null)?.Cancel();
        _reportBusy = 0;
        _selectedResult = null;
        _message = "";
        var previous = _statistics;
        _statistics = null;
        if (previous != null) previous.Dispatcher.BeginInvoke(new Action(previous.Close));
    }

    private TrainingBar ReadTrainingBar(int index, Session session)
    {
        var c = GetCandle(index) ?? throw new InvalidOperationException("K 线尚未加载完成。");
        var start = DateTime.SpecifyKind(c.Time, DateTimeKind.Utc);
        return new TrainingBar(index, start, start + session.Period, c.Open, c.High, c.Low, c.Close, true, c.Volume);
    }

    private void RefreshSelected()
    {
        _selectedResult = null;
        if (_book.Active && _selected != null && _reportBusy == 0) Schedule(true, false);
    }

    private void QueueReport(bool ranges, TrainingStatisticsWindow? editFrom = null)
    {
        if (_reportBusy == 0) Schedule(false, ranges, editFrom);
    }

    // Floating charts have a different top-level window from the ATAS dashboard.
    // Resolve the originating window before asynchronous tick lookups can change focus.
    private static Window? ChartHost()
    {
        var app = Application.Current;
        if (app == null || !app.Dispatcher.CheckAccess()) return null;
        if (Mouse.DirectlyOver is DependencyObject source &&
            Window.GetWindow(source) is { IsVisible: true } hovered && hovered is not TrainingStatisticsWindow)
            return hovered;
        return app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w is not TrainingStatisticsWindow);
    }

    private static void ConfigureReportWindow(Window report, Window? owner)
    {
        if (report.Owner != owner) report.Owner = owner;
        // In an unrecognized chart host the report must still be reachable.
        report.ShowInTaskbar = owner == null;
        report.WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
    }

    private void Schedule(bool preview, bool ranges, TrainingStatisticsWindow? editFrom = null)
    {
        if (_session is not { } session || _disposed != 0 || Application.Current?.Dispatcher is not { } dispatcher) return;
        var chartHost = preview ? null : editFrom != null ? editFrom.Owner : ChartHost();
        var work = new CancellationTokenSource();
        Interlocked.Exchange(ref _work, work)?.Cancel();
        _reportBusy = preview ? 0 : 1;
        if (preview) _message = "正在核对选中计划…";
        // Let the host finish processing the release before any new window opens.
        dispatcher.BeginInvoke(preview ? DispatcherPriority.Normal : DispatcherPriority.Background, new Action(async () =>
        {
            try
            {
                work.Token.ThrowIfCancellationRequested();
                if (!preview && editFrom == null) chartHost ??= ChartHost();
                await ReportAsync(session, preview, ranges, chartHost, editFrom, work.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                if (ReferenceEquals(_work, work)) ReportError(e);
            }
            finally
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref _work, null, work), work))
                {
                    _reportBusy = 0;
                    if (_disposed == 0) RedrawChart();
                }
                work.Dispose();
            }
        }));
    }

    private async Task ReportAsync(Session session, bool preview, bool chooseRanges,
        Window? chartHost, TrainingStatisticsWindow? editFrom, CancellationToken cancel)
    {
        if (ChartInfo is not { } chart || InstrumentInfo is not { } info || _session != session ||
            info.Instrument != session.Instrument || chart.TimeFrame != session.Frame) return;
        var book = _book;
        var cache = _tapes;
        var endIndex = book.Active ? _cut : _last;
        // Physically omit future bars from the analysis input, even for a user-supplied range.
        if (endIndex < 0 || endIndex >= CurrentBar || (book.Active && EndAt(endIndex) > book.CutUtc))
            throw new InvalidOperationException("当前回放位置没有完整 K 线。");
        var end = EndAt(endIndex);
        var own = book.Revealed(end, session.Period, _selected);
        var first = 0;
        if (preview)
        {
            own = own.Where(p => p.Selected).ToArray();
            if (own.Length != 1 || (first = FindAnchor(own[0].LeftUtc)) < 0) return;
        }
        IReadOnlyList<TrainingPlan> old = [];
        if (!preview && IncludeNativePlans)
        {
            try { old = book.AdditionalNativePlans(NativePositionReader.Capture(chart), end); }
            catch (Exception e)
            {
                throw new InvalidOperationException("原生头寸读取失败，可关闭统计包含原生多空头寸。 " + e.Message);
            }
        }
        var bars = new List<TrainingBar>(endIndex - first + 1);
        for (int i = first; i <= endIndex; i++) bars.Add(ReadTrainingBar(i, session));
        var loaded = TrainingWindow.AllLoaded(bars);
        var context = new ExportContext(session.Instrument, session.ChartType, session.Frame, session.Tick,
            info.TimeZoneOffset.TotalHours, TrainingAnalysis.DecisionCloseOffset, DateTime.UtcNow);
        var request = new ExportRequest([loaded], TrainingAnalysis.DecisionCloseOffset, false, false);
        if (chooseRanges)
        {
            var dialog = new TrainingExportDialog(context, own.Concat(old).ToArray(), loaded, _ranges,
                book.Active ? end : null, replayTool: true);
            var owner = editFrom ?? chartHost;
            if (owner?.IsVisible == true) dialog.Owner = owner;
            if (dialog.ShowDialog() != true || dialog.Request is not { } choice) return;
            cancel.ThrowIfCancellationRequested();
            request = choice;
            if (choice.Windows.Count != 1 || choice.Windows[0].StartUtc != loaded.StartUtc || choice.Windows[0].EndUtc != end)
                _ranges = choice.Windows;
            context = context with { EntryOffsetBars = choice.EntryOffsetBars };
        }

        var analysis = new ReplayAnalysis();
        var (report, ownRows) = await Task.Run(async () =>
        {
            Task<AnalysisReport> Analyze(IReadOnlyList<TrainingPlan> plans, int offset) =>
                analysis.RunAsync(plans, bars, request.Windows, offset, session.Tick, request.SelectedOnly,
                    request.IncludeHidden, (b, ct) => LoadTape(session, cache, b, preview, ct), cancel);
            var result = await Analyze(own, TrainingAnalysis.DecisionCloseOffset);
            var simulationRows = result.Rows;
            if (old.Count > 0)
            {
                var legacy = await Analyze(old, request.EntryOffsetBars);
                result = new AnalysisReport(result.Rows.Concat(legacy.Rows).OrderBy(r => r.PlanStartUtc).ToArray(),
                    result.CapturedPlans + legacy.CapturedPlans, result.FilteredPlans + legacy.FilteredPlans,
                    result.MissingPlanHistory + legacy.MissingPlanHistory);
            }
            cancel.ThrowIfCancellationRequested();
            return (result, simulationRows);
        }, cancel);
        cancel.ThrowIfCancellationRequested();
        // A manual retry may have supplied ticks missing from an earlier lookup.
        if (ShowResultsOnly && _outcomes is { } current && current.IsFor(book, cache, end))
            current.Merge(ownRows);
        if (preview)
        {
            if (_selected != own[0].Id || _drag != null) return;
            _selectedResult = report.Rows.FirstOrDefault();
            _message = _selectedResult == null ? "计划起点不在图内" : Describe(_selectedResult, session.Tick);
            return;
        }
        var checkedText = analysis.Requested == 0 ? "" : $"   逐笔核验 {analysis.Verified}/{analysis.Requested} 根";
        _message = $"已统计 {report.Rows.Count} 笔" + checkedText;
        if (_statistics == null)
        {
            var window = new TrainingStatisticsWindow(() => QueueReport(true, _statistics));
            window.Closed += (_, _) => { if (_statistics == window) _statistics = null; };
            _statistics = window;
        }
        ConfigureReportWindow(_statistics, chartHost is { IsVisible: true } ? chartHost : null);
        // Bind export to these rows. Re-reading the chart can change filters or reveal later bars.
        _statistics.Present(context, request, TrainingStatistics.Calculate(report),
            owner => ExportSnapshot(owner, context, report.Rows));
        if (_statistics.WindowState == WindowState.Minimized) _statistics.WindowState = WindowState.Normal;
        if (!_statistics.IsVisible) _statistics.Show();
        _statistics.Activate();
    }

    private static string Describe(TrainingResult result, decimal tick)
    {
        var p = result.Plan;
        var label = result.Status switch
        {
            TradeStatus.PENDING => "等待入场",
            TradeStatus.CANCELLED => "已撤单",
            TradeStatus.OPEN => "持仓中",
            TradeStatus.TP => $"止盈 +{result.PnlTicks:0.##} 跳",
            TradeStatus.SL => $"止损 {result.PnlTicks:0.##} 跳",
            TradeStatus.INVALID_PLAN => "价格无效",
            _ => "逐笔不足，顺序不明"
        };
        bool verified = result.EntryTimeResolution is "level1_tick" or "atas_tick" ||
            result.ExitTimeResolution is "level1_tick" or "atas_tick";
        var detail = verified ? " · 逐笔" : "";
        return $"{(p.IsLong ? "多" : "空")} · {label} · {BracketText(p, tick)}{detail}";
    }

    private static async Task<bool> ExportSnapshot(Window owner, ExportContext context, IReadOnlyList<TrainingResult> rows)
    {
        var path = TrainingExportDialog.ChooseCsvPath(owner, context);
        if (path == null) return false;
        await Task.Run(() => WriteReport(path, context, rows));
        return true;
    }

    internal static void WriteReport(string path, ExportContext context, IReadOnlyList<TrainingResult> rows)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!,
            ".replay-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var writer = new StreamWriter(temporary, false, new UTF8Encoding(true)))
                TrainingCsv.Write(writer, context, rows, includeCancellation: true);
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    protected override void OnDispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        lock (_listenerGate)
            Interlocked.Exchange(ref _reviewServer, null)?.Dispose();
        StopRecording("disposed");
        ClearUndo();
        InvalidateResults();
        lock (_nativeGate)
        {
            _pending?.Reply.TrySetResult(null);
            _pending = null;
        }
        base.OnDispose();
    }
}
