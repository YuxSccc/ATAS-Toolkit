using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using ATAS.Indicators;
using OFT.Attributes.Editors;
using OFT.Rendering.Context;

namespace TrainingPlanExport;

public sealed partial class TrainingReplayIndicator
{
    [Display(Name = "录制目录", GroupName = "训练录制", Order = 1,
        Description = "留空沿用本机 AtasTrainingReplay\\RecordingDirectory.txt 中的目录，未配置时存入本机 LocalAppData。仅手动开始后写入。")]
    public string RecordingDirectory { get; set; } = "";

    [Display(Name = "完整检查点（秒）", GroupName = "训练录制", Order = 2)]
    [NumericEditor(10, 1800), Range(10, 1800)]
    public int CheckpointSeconds { get; set; } = 120;

    [Display(Name = "主图留图（秒，0 关闭）", GroupName = "训练录制", Order = 3)]
    [NumericEditor(0d, 1800d), Range(0, 1800)]
    public int ScreenshotSeconds { get; set; } = 60;

    [Display(Name = "保存已揭示的足迹", GroupName = "训练录制", Order = 4,
        Description = "仅从本张训练图读取当前已揭示的可见 K 线，不另发历史请求。")]
    public bool RecordFootprints { get; set; } = true;

    [Display(Name = "最近录制位置", GroupName = "训练录制", Order = 5), ReadOnly(true)]
    public string LastRecordingPath { get; private set; } = "";

    [Display(Name = "最近录制提示", GroupName = "训练录制", Order = 6), ReadOnly(true)]
    public string RecordingNotice => _recording?.Fault is { Length: > 0 } error ? error :
        _recording?.ImageError is { Length: > 0 } image ? image : _recordingNotice;

    private RecordingSession? _recording;
    private RecordingState? _observed;
    private RecordingObjects? _objectReader;
    private DispatcherTimer? _recordTimer;
    private long _nextCheck, _nextImage, _nextInventory, _nextRedraw, _lastMove, _lastViewSample;
    private int _needFrame, _sampling;
    private string _recordingNotice = "";
    private readonly HashSet<DateTime> _storedBars = [];
    private readonly HashSet<DateTime> _storedAnchors = [];
    private int _scanFrom = -1, _scanTo = -1, _scanNext = -1;
    private bool _missingRowsReported;
    private Dispatcher? _recordDispatcher;
    private WindowTicket? _pendingWindow;
    private volatile bool _tryWindowFirst;

    internal RecordingSession.StartAudio Microphone { get; init; } = RecordingAudio.Start;

    private void BeginRecording()
    {
        if (_recording != null || !_book.Active || _cut < 0 || _session is not { } id || _disposed != 0) return;
        var directory = RecordingSession.ResolveRoot(RecordingDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        var dispatcher = System.Windows.Application.Current?.Dispatcher ??
            Dispatcher.FromThread(Thread.CurrentThread) ?? throw new InvalidOperationException("图表调度器不可用");
        var rec = new RecordingSession(directory, new
        {
            instrument = id.Instrument, exchange = InstrumentInfo?.Exchange, chartType = id.ChartType,
            timeFrame = id.Frame, group = id.Group, trainingDates = id.Dates, tickSize = id.Tick, periodSeconds = id.Period.TotalSeconds,
            utcBasis = "ATAS candle open UTC", version = ReplayVersion, footprints = RecordFootprints,
            checkpointSeconds = Math.Clamp(CheckpointSeconds, 10, 1800),
            screenshotSeconds = Math.Clamp(ScreenshotSeconds, 0, 1800)
        }, audio: true, startAudio: Microphone);
        _recording = rec;
        try
        {
            LastRecordingPath = rec.DirectoryPath;
            _recordingNotice = "";
            // Prefer the displayed chart, including indicators drawn after our own layer.
            // Keep the CPU renderer for hosts without the native window component.
            _tryWindowFirst = ChartInfo is Advanced_Time_And_Sales.Chartingg.ChartCoordinates &&
                File.Exists(ChartWindowCapture.WorkerPath);
            _storedBars.Clear();
            _storedAnchors.Clear();
            _missingRowsReported = false;
            _scanTo = _scanNext = _scanFrom = -1;
            _lastMove = _lastViewSample = -100;
            _nextInventory = _nextRedraw = 0;
            _recordDispatcher = dispatcher;
            _objectReader = new RecordingObjects();
            _observed = new RecordingState(rec);
            _recordTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            { Interval = TimeSpan.FromMilliseconds(250) };
            _recordTimer.Tick += RecordingTick;
            _recordTimer.Start();
            ObserveRecording("start");
            RequestFrame(rec);
        }
        catch
        {
            StopRecording("initialization_error");
            throw;
        }
    }

    private void TogglePause()
    {
        if (_recording is not { } rec) return;
        if (rec.Paused)
        {
            ObserveRecording("resume");
        }
        else
        {
            ObserveRecording("pause");
            rec.Pause("button");
            CancelWindow();
            Interlocked.Exchange(ref _needFrame, 0);
        }
    }

    private void StopRecording(string reason)
    {
        var rec = Interlocked.Exchange(ref _recording, null);
        if (rec == null) return;
        // Bound the audio segment before any UI cleanup, including off-thread chart disposal.
        rec.Stop(reason);
        CancelWindow();
        Interlocked.Exchange(ref _needFrame, 0);
        if (Interlocked.Exchange(ref _recordTimer, null) is { } timer)
        {
            void Detach()
            {
                timer.Stop();
                timer.Tick -= RecordingTick;
            }
            if (timer.Dispatcher.CheckAccess()) Detach();
            else if (!timer.Dispatcher.HasShutdownStarted) timer.Dispatcher.BeginInvoke((Action)Detach);
        }
        _observed = null;
        _objectReader = null;
        _recordDispatcher = null;
        _recordingNotice = rec.Fault.Length > 0 ? rec.Fault : rec.ImageError;
        _message = rec.Fault.Length > 0 ? "录制写入失败，请查看指标设置" : "录制结束 · 保存位置见指标设置";
        _ = FinishRecording(rec);
    }

    private async System.Threading.Tasks.Task FinishRecording(RecordingSession rec)
    {
        await rec.Completion.ConfigureAwait(false);
        if (LastRecordingPath != rec.DirectoryPath || _disposed != 0 || rec.Fault.Length == 0) return;
        _recordingNotice = rec.Fault;
        _message = "录制写入失败，请查看指标设置";
    }

    private void RequestFrame(RecordingSession rec)
    {
        if (ScreenshotSeconds <= 0 || !rec.Running) return;
        Interlocked.Exchange(ref _needFrame, 1);
        _nextImage = rec.ElapsedMs + Math.Clamp(ScreenshotSeconds, 1, 1800) * 1000L;
        if (Container is { } host) RedrawChart(new RedrawArg(host.Region) { ForceRedraw = true });
    }

    private sealed record WindowTicket(FrameStamp Stamp, FrameView View, Rectangle Panel, CancellationTokenSource Stop);
    private sealed record FrameView(Rectangle Area, int First, int Last, decimal BarWidth, decimal Spacing,
        decimal Top, decimal Bottom, int MaskX, DateTime? KnownUntilUtc, decimal DpiX, decimal DpiY);

    private FrameView CaptureView(IChart chart, Rectangle area, int cut, DateTime? until)
    {
        var pane = chart.PriceChartContainer;
        return new(area, pane.FirstVisibleBarNumber, pane.LastVisibleBarNumber, pane.BarsWidth, pane.BarSpacing,
            pane.GetPriceByY(area.Top), pane.GetPriceByY(area.Bottom - 1), MaskStart(area, chart, cut) - area.Left,
            until, chart.DpiX, chart.DpiY);
    }

    private void CancelWindow()
    {
        var old = Interlocked.Exchange(ref _pendingWindow, null);
        try { old?.Stop.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void RecordingRender(RenderContext context, Rectangle area)
    {
        try { RequestRecordingPixels(context, area); }
        catch (Exception error)
        {
            // An unavailable view must never take down training or audio.
            CancelWindow();
            _recording?.Emit("frame_error", new { error = error.GetBaseException().Message });
        }
    }

    private void RequestRecordingPixels(RenderContext context, Rectangle area)
    {
        if (_recording is not { Running: true } rec || ChartInfo is not { } chart) return;
        if (Volatile.Read(ref _pendingWindow) is { } current)
        {
            if (current.View == CaptureView(chart, area, _cut, _book.CutUtc))
                current.Stamp.Paint(context, area);
            else CancelWindow();
        }
        if (Interlocked.Exchange(ref _needFrame, 0) == 0 || ScreenshotSeconds <= 0) return;
        var view = CaptureView(chart, area, _cut, _book.CutUtc);
        var requestedMs = rec.ElapsedMs;
        rec.Frame(() =>
        {
            var copy = RecordingFrame.Capture(context, area);
            try
            {
                if (_view is { } map)
                {
                    var panel = map.Panel;
                    panel.Offset(-area.Left, -area.Top);
                    copy.ValidatePlot(view.MaskX, panel);
                }
                copy.Context = new { view, requestedMs };
                return copy;
            }
            catch { copy.Dispose(); throw; }
        }, () =>
        {
            if (_view is not { } map || _recordDispatcher is not { } dispatcher)
                throw new InvalidOperationException("训练面板未就绪。");
            var stamp = FrameStamp.New(new Point(map.Panel.Left + 6 - area.Left, map.Panel.Top + 1 - area.Top));
            stamp.Paint(context, area);
            var panel = map.Panel;
            panel.Offset(-area.Left, -area.Top);
            var ticket = new WindowTicket(stamp, view, panel, new CancellationTokenSource());
            Volatile.Write(ref _pendingWindow, ticket);
            return ReadRecordingFrame(dispatcher, rec, ticket, chart, requestedMs);
        }, _tryWindowFirst);
    }

    private async Task<CapturedFrame> ReadRecordingFrame(Dispatcher dispatcher, RecordingSession rec,
        WindowTicket ticket, IChart chart, long requestedMs)
    {
        var token = ticket.Stop.Token;
        try
        {
            // Wait for the marked chart to be presented. Never block the render thread.
            await Task.Delay(60, token).ConfigureAwait(false);
            ChartWindow Locate()
            {
                if (!rec.Running || !ReferenceEquals(_recording, rec) || _disposed != 0 || !Visible ||
                    !ReferenceEquals(ChartInfo, chart) || ScreenshotSeconds <= 0 ||
                    Container is not { } pane || CaptureView(chart, pane.Region, _cut, _book.CutUtc) != ticket.View)
                    throw new InvalidOperationException("图表位置已改变，已放弃上一帧。");
                return ChartWindow.Locate(chart, pane.Region);
            }
            var window = await dispatcher.InvokeAsync(Locate, DispatcherPriority.Background, token).Task.ConfigureAwait(false);
            var copy = await Task.Run(() => ChartWindowCapture.ReadAsync(window, ticket.Stamp, token), token).ConfigureAwait(false);
            try
            {
                copy.ValidatePlot(ticket.View.MaskX, ticket.Panel);
                if (window != await dispatcher.InvokeAsync(Locate, DispatcherPriority.Background, token).Task.ConfigureAwait(false))
                    throw new InvalidOperationException("图窗位置已改变，已跳过截图。");
                copy.Context = new { view = ticket.View, requestedMs, receivedMs = rec.ElapsedMs };
                _tryWindowFirst = true;
                return copy;
            }
            catch { copy.Dispose(); throw; }
        }
        finally
        {
            Interlocked.CompareExchange(ref _pendingWindow, null, ticket);
            ticket.Stop.Dispose();
        }
    }

    private void RecordingTick(object? sender, EventArgs args)
    {
        if (!ReferenceEquals(sender, _recordTimer) || _recording is not { } rec) return;
        try
        {
            if (rec.Fault.Length != 0 || _disposed != 0 || Volatile.Read(ref _reset) != 0 ||
                !Visible || !_book.Active || _cut < 0 || _cut >= CurrentBar || ChartInfo == null)
            {
                StopRecording("chart_unavailable");
                RedrawChart();
                return;
            }
            if (rec.Paused) return;
            long now = rec.ElapsedMs;
            ObserveRecording(now >= _nextCheck ? "periodic" : null);
            if (ScreenshotSeconds > 0 && now >= _nextImage) RequestFrame(rec);
            if (now >= _nextRedraw || Volatile.Read(ref _needFrame) != 0)
            {
                _nextRedraw = now + 1000;
                RedrawChart();
            }
        }
        catch (Exception error) { RecordingProblem(rec, error); }
    }

    private void RecordingProblem(RecordingSession rec, Exception error)
    {
        var issue = error.GetBaseException().Message;
        if (_recordingNotice != issue) rec.Emit("sample_error", new { error = issue });
        _recordingNotice = issue;
    }

    private void RecordPointer(string kind, Point pos, string? button = null)
    {
        if (_recording is not { Running: true } rec || _observed == null || ChartInfo is not { } chart) return;
        try
        {
            if (kind == "move")
            {
                long now = rec.ElapsedMs;
                if (now - _lastMove < 33) return;
                _lastMove = now;
            }
            var view = Volatile.Read(ref _view);
            string target = view == null || !view.Area.Contains(pos) ? "outside" :
                view.Panel.Contains(pos) ? "panel" : "chart";
            DateTime? barTime = null;
            decimal? price = null;
            if (target == "chart")
            {
                var mouse = chart.MouseLocationInfo;
                int index = mouse.BarBelowMouse;
                var pane = chart.PriceChartContainer;
                if (index >= 0 && index <= _cut && index < CurrentBar)
                {
                    barTime = StartAt(index);
                    price = ReplayRules.Snap(pane.GetPriceByY(pos.Y), _session!.Tick);
                }
                else target = "masked";
            }
            _observed.Move(new(pos.X, pos.Y, target, barTime, price, _book.CutUtc), kind, button);
        }
        catch (Exception e) { RecordingProblem(rec, e); }
    }

    public override bool ProcessMouseWheel(int delta)
    {
        _recording?.Emit("wheel", new { delta });
        return base.ProcessMouseWheel(delta);
    }

    private void ObserveRecording(string? reason = null, bool lightweight = false)
    {
        bool resuming = reason == "resume";
        if (_recording is not { } rec || !(resuming ? rec.Paused : rec.Running) ||
            _observed is not { } state || _objectReader is not { } reader ||
            !_book.Active || _cut < 0 || _session is not { } session || ChartInfo is not { } chart ||
            Container is not { } container || _disposed != 0) return;
        if (_recordDispatcher?.CheckAccess() == false)
        {
            _recordDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (ReferenceEquals(_recording, rec)) ObserveRecording(reason, lightweight);
            }));
            return;
        }
        if (Interlocked.Exchange(ref _sampling, 1) != 0) return;
        try
        {
            var now = rec.ElapsedMs;
            if (lightweight && now - _lastViewSample < 50) return;
            _lastViewSample = now;
            var area = container.Region;
            var pane = chart.PriceChartContainer;
            if (area.IsEmpty || CurrentBar == 0) return;
            int first = Math.Clamp(pane.FirstVisibleBarNumber, 0, CurrentBar - 1);
            int last = Math.Min(CurrentBar - 1, pane.LastVisibleBarNumber);
            var until = _book.CutUtc;
            if (state.Cut.HasValue && until < state.Cut && reason != "resume")
            {
                rec.Rewind(state.Cut, until);
                reason = "rewind";
            }
            var view = new ChartView(area.X, area.Y, area.Width, area.Height, pane.GetPriceByY(area.Top),
                pane.GetPriceByY(area.Bottom - 1), first, StartAt(first), pane.GetXByBar(first, false), last,
                Math.Min(last, _cut), until, _cut, _cut >= last ? null : _cut < first ? area.X : pane.GetXByBar(_cut + 1, true),
                pane.BarsWidth, pane.BarSpacing, chart.ChartVisualMode.ToString(), chart.FootprintContentMode.ToString(),
                chart.FootprintVisualMode.ToString(), chart.FootprintColorScheme.ToString(), chart.DpiX, chart.DpiY);
            var tools = new RecordedTool(_selected, _tool.ToString(), _folded, _drag?.Handle.ToString(), _preview,
                _selectedResult?.Status.ToString(), _message, PlanWidth, ProfitTicks, RiskTicks, PlanAlpha,
                ShowResultsOnly, VisibleOutcomes(), HidePlans);
            var plans = _book.Revealed(until, session.Period, _selected);
            var mouse = chart.MouseLocationInfo;
            if (!resuming && !mouse.IsMouseLeave) RecordPointer("move", mouse.LastPosition);
            bool inventory = reason != null || now >= _nextInventory;
            if (lightweight && reason == null)
            {
                state.UpdateInteraction(view, tools, plans);
                return;
            }
            var sample = reader.Read(chart, inventory);
            if (reason is "pause" or "resume" or "stop" && sample.Warnings.Contains("drawing-removal-unconfirmed"))
                sample = reader.Read(chart, true);
            if (inventory) _nextInventory = now + 3000;
            state.Observe(view, tools, plans, sample, reason);
            if (!rec.Running) return;
            if (resuming)
            {
                _lastMove = _lastViewSample = -100;
                RequestFrame(rec);
            }
            RecordAnchors(rec, sample.Shapes, plans);
            if (reason != null) _nextCheck = now + Math.Clamp(CheckpointSeconds, 10, 1800) * 1000L;
            ReadVisibleBars(rec, first, Math.Min(last, _cut));
        }
        catch (Exception error) { RecordingProblem(rec, error); }
        finally { Volatile.Write(ref _sampling, 0); }
    }

    // Persist real bar indexes for off-screen anchors. Clock arithmetic cannot span closures.
    private void RecordAnchors(RecordingSession rec, RecordedShape[]? shapes, TrainingPlan[] plans)
    {
        var anchors = new Dictionary<DateTime, int>();
        void Add(DateTime? anchor)
        {
            if (anchor is not { } utc || anchors.Count >= 96 || utc > StartAt(_cut) || !_storedAnchors.Add(utc)) return;
            int index = ReplayRules.LastClosed(_cut + 1, StartAt, utc);
            if (index >= 0) anchors[utc] = index;
        }
        foreach (var p in plans) { Add(p.LeftUtc); Add(p.RightUtc); }
        if (shapes != null) foreach (var s in shapes) { Add(s.Start); Add(s.End); }
        if (anchors.Count != 0) rec.Emit("anchors", anchors);
    }

    // A small time budget avoids materializing a full historical chart on each chart redraw.
    private void ReadVisibleBars(RecordingSession rec, int first, int last)
    {
        if (first > last) return;
        if (_scanFrom != first || _scanTo != last)
        {
            _scanFrom = first;
            _scanNext = _scanTo = last;
        }
        if (_scanNext < first) return;
        var bars = new List<RecordedBar>();
        long start = Stopwatch.GetTimestamp();
        int rows = 0;
        while (_scanNext >= first && bars.Count < 32 && rows < 8192)
        {
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds > 3 && bars.Count != 0) break;
            int index = _scanNext--;
            DateTime time = StartAt(index);
            if (_storedBars.Contains(time)) continue;
            var candle = GetCandle(index);
            RecordedRow[]? levels = null;
            if (RecordFootprints)
            {
                try
                {
                    levels = candle.GetAllPriceLevels()?.Where(x => x != null).Take(8193)
                        .Select(x => new RecordedRow(x.Price, x.Bid, x.Ask, x.Volume)).ToArray();
                    if (levels is { Length: > 8192 or 0 }) levels = null;
                }
                catch (Exception) { levels = null; }
                if (levels == null && !_missingRowsReported)
                {
                    rec.Emit("footprint_unavailable", new { index, time });
                    _missingRowsReported = true;
                }
            }
            rows += levels?.Length ?? 0;
            bars.Add(new(index, time, candle.Open, candle.High, candle.Low, candle.Close, candle.Volume, levels));
            _storedBars.Add(time);
        }
        if (bars.Count > 0) rec.Emit("bars", bars.ToArray());
    }
}
