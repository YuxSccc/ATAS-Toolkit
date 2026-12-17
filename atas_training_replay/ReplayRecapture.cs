using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using ATAS.Indicators;
using OFT.Rendering.Context;

namespace TrainingPlanExport;

public sealed partial class TrainingReplayIndicator
{
    [Display(Name = "本机截图通道", GroupName = "复盘截图", Order = 1,
        Description = "默认留空关闭。仅在专用复盘图填写通道名（如 GC5），允许同一 Windows 用户临时定位并读取这张图的主图。录制时拒绝定位。")]
    public string ReviewChannel { get; set; } = "";

    [Display(Name = "通道状态", GroupName = "复盘截图", Order = 2), ReadOnly(true)]
    public string ReviewNotice => _reviewServer is { } server
        ? (DedicatedReview ? "专用图 · 可切日期 · " : "仅截图 · ") + server.Notice
        : _reviewNotice;

    private string _reviewNotice = "已关闭";
    private readonly object _listenerGate = new();
    private ChartReviewServer? _reviewServer;
    private sealed class RequestedView(ReviewPosition position, ReviewIndexes indexes, Rectangle area, FrameStamp stamp)
    {
        public ReviewPosition Position { get; } = position;
        public ReviewIndexes Indexes { get; } = indexes;
        public Rectangle Area { get; } = area;
        public FrameStamp Stamp { get; } = stamp;
        public volatile FrameView? Painted;
        public volatile string? Error;
    }
    private volatile RequestedView? _requestedView;

    // ATAS recreates indicators on a period change. An obscured chart can
    // finish its calculation long before it receives another Final paint.
    protected override void OnFinishRecalculate()
    {
        base.OnFinishRecalculate();
        if (_disposed == 0 && DedicatedReview && Visible && _reviewServer == null &&
            System.Windows.Application.Current?.Dispatcher is { HasShutdownStarted: false } dispatcher)
            _ = dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (_disposed == 0 && DedicatedReview && Visible) UpdateReviewListener();
            }));
    }

    private void UpdateReviewListener()
    {
        if (_disposed != 0) return;
        if (_reviewServer == null && string.IsNullOrWhiteSpace(ReviewChannel))
        {
            _reviewNotice = "已关闭";
            return;
        }
        lock (_listenerGate)
        {
            if (_disposed == 0) BindReviewListener();
        }
    }

    private void BindReviewListener()
    {
        var name = ReviewChannel?.Trim() ?? "";
        if (_reviewServer?.Channel == name) return;
        Interlocked.Exchange(ref _reviewServer, null)?.Dispose();
        _reviewNotice = "已关闭";
        if (name.Length == 0 || _disposed != 0) return;
        try
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher ?? Dispatcher.FromThread(Thread.CurrentThread)
                ?? throw new InvalidOperationException("当前图表没有可用的调度器。");
            _reviewServer = new ChartReviewServer(name, dispatcher, Recapture, HandleHistory);
        }
        catch (Exception e) { _reviewNotice = e.Message; }
    }

    private bool RenderRequestedReview(RenderContext context, Rectangle area, IChart chart)
    {
        if (_requestedView is not { } request) return false;
        Volatile.Write(ref _view, null);
        try
        {
            if (request.Area != area || _recording != null || _session == null || !Visible ||
                request.Indexes.Cut >= CurrentBar || EndAt(request.Indexes.Cut) != request.Position.KnownUntilUtc)
                throw new InvalidOperationException("定位时图表已改变。");
            Mask(context, area, chart, request.Indexes.Cut);
            // Identifies the new chart and prevents a previous compositor frame
            // being used after a seek. The recorded session is never modified.
            context.FillRectangle(Slate, new Rectangle(area.X + 6, area.Bottom - 32, 224, 28));
            context.DrawString($"重新截图  {request.Position.KnownUntilUtc.AddHours(8):MM-dd HH:mm} 北京",
                _font, Ink, area.X + 10, area.Bottom - 31);
            request.Stamp.Paint(context, area);
            request.Painted = CaptureView(chart, area, request.Indexes.Cut, request.Position.KnownUntilUtc);
        }
        catch (Exception e)
        {
            request.Error = e.GetBaseException().Message;
            context.FillRectangle(Slate, area);
        }
        return true;
    }

    private async Task<ChartReply> Recapture(ReviewPosition target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (DedicatedReview && _disposed == 0 && Visible && !_changingDates && (_reset != 0 || _session == null))
        {
            RedrawChart();
            for (int i = 0; i < 25 && _disposed == 0 && (_reset != 0 || _session == null); i++)
                await Task.Delay(80, token);
            if (_reset != 0 || _session == null)
                throw new InvalidOperationException("历史已加载，但专用图未完成首次绘制。请让该图保持当前标签页并露出一部分。");
        }
        if (_disposed != 0 || !Visible || _reset != 0 || _recording != null || _requestedView != null ||
            _changingDates || _drag != null || _pressed || _tool != Tool.Normal || _reportBusy != 0 ||
            _session is not { } id || ChartInfo is not { } chart || Container is not { } container ||
            _reviewServer?.Channel != ReviewChannel?.Trim())
            throw new InvalidOperationException("图表未就绪或正在训练录制、编辑、统计。请使用独立的空闲复盘图。");
        if (id.Instrument != target.Instrument || id.Frame != target.TimeFrame || id.ChartType != target.ChartType ||
            id.Tick != target.TickSize || id.Period.TotalSeconds != target.PeriodSeconds ||
            !string.IsNullOrEmpty(target.Exchange) && InstrumentInfo?.Exchange != target.Exchange)
            throw new InvalidOperationException($"图表品种或周期不符。目标 {target.Instrument} {target.TimeFrame}，实际 {id.Instrument} {id.Frame}。");
        var area = container.Region;
        if (area.Width < 260 || area.Height < 120) throw new InvalidOperationException("复盘图区域过小。");
        var indexes = ReviewIndexes.Find(target, CurrentBar, StartAt, i => GetCandle(i).Close);
        var viewport = new ReviewViewport(chart, target, area);
        var window = ChartWindow.Locate(chart, area);
        var request = new RequestedView(target, indexes, area, FrameStamp.New(new Point(12, area.Height - 9)));
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (request.Error != null) throw new InvalidOperationException(request.Error);
            if (_disposed != 0 || !Visible || _reset != 0 || _recording != null || _session != id ||
                !ReferenceEquals(chart, ChartInfo) || Container?.Region != area || _reviewServer?.Channel != ReviewChannel?.Trim() ||
                _requestedView != request || window != ChartWindow.Locate(chart, area))
                throw new InvalidOperationException("复盘图位置、可见性或会话已改变。");
        }
        async Task<FrameView> Redraw()
        {
            request.Painted = null;
            RedrawChart(new RedrawArg(area) { ForceRedraw = true });
            for (int i = 0; i < 60; i++)
            {
                await Task.Delay(80, token);
                Check();
                if (request.Painted is { } view) return view;
                if (i is 9 or 29) RedrawChart(new RedrawArg(area) { ForceRedraw = true });
            }
            throw new TimeoutException("ATAS 未重绘复盘图，尚未开始截图。请让专用图露出一部分并保持当前标签页可见。");
        }

        _requestedView = request;
        try
        {
            viewport.Set(target, indexes, area);
            await Redraw();
            if (viewport.Correct(indexes.Anchor)) await Redraw();
            viewport.VerifyMode();
            // Request a fresh, uniquely stamped paint after positioning. This
            // prevents the frame settling during a correction from being used.
            request = new RequestedView(target, indexes, area, FrameStamp.New(request.Stamp.At));
            _requestedView = request;
            var drawn = await Redraw();
            viewport.VerifyMode();
            var pane = chart.PriceChartContainer;
            int anchorX = pane.GetXByBar(indexes.Anchor, false);
            int desiredX = ReviewViewport.TargetAnchor(target, area);
            if (indexes.Anchor < drawn.First || indexes.Anchor > drawn.Last || drawn.MaskX <= 0 ||
                Math.Abs(anchorX - desiredX) > Math.Max(16, (int)Math.Ceiling(pane.BarsWidth)) ||
                drawn.Bottom >= target.Top || drawn.Top <= target.Bottom)
                throw new InvalidOperationException("目标 K 线未进入对应视口。请核对图表缩放和加载范围。");

            using var frame = await Task.Run(() => ChartWindowCapture.ReadAsync(window, request.Stamp, token), token);
            Check();
            viewport.VerifyMode();
            if (drawn != request.Painted || drawn != CaptureView(chart, area, indexes.Cut, target.KnownUntilUtc))
                throw new InvalidOperationException("截图过程中视口发生变化，请重新请求。");
            var inventory = new RecordingObjects().Read(chart, true);
            var warnings = new List<string>();
            if (Math.Abs(drawn.BarWidth * target.Width / area.Width - target.BarWidth) > 0.5m)
                warnings.Add("模板的柱间距与原记录不同，已优先对齐各柱中心。");
            if (Math.Abs(drawn.Top - target.Top) > id.Tick || Math.Abs(drawn.Bottom - target.Bottom) > id.Tick ||
                Math.Abs(anchorX - desiredX) > 3 || Math.Abs((drawn.BarWidth + drawn.Spacing) * target.Width /
                    area.Width - target.BarWidth - target.Spacing) > 0.5m)
                warnings.Add("视口与录制有偏差，请按实际价格范围和位置核对。");
            if (target.AnchorClose == null) warnings.Add("旧记录缺少目标 K 线收盘价，未核对价格。");
            // An explicit single-plan request annotates the PNG copy only.
            bool suppressPlans = HidePlans && !target.SinglePlan;
            var marks = ProjectReview(suppressPlans ? target with { Plans = [] } : target, indexes.Cut, pane, area);
            if (target.SinglePlan && marks.Orders.Length == 0)
                warnings.Add("指定计划在当前视口外，未叠加。");
            var details = new
            {
                ok = true, target.KnownUntilUtc, instrument = id.Instrument, timeFrame = id.Frame,
                anchorUtc = StartAt(indexes.Anchor), anchorX, desiredX, capturedUtc = DateTime.UtcNow,
                frame.Source, frame.Width, frame.Height, frame.SystemRelativeTicks, view = drawn, warnings,
                pluginVersion = ReplayVersion, mode = chart.ChartVisualMode.ToString(),
                plansSuppressed = suppressPlans, projectedPlans = marks.Orders.Length,
                footprintVisual = chart.FootprintVisualMode.ToString(), footprintContent = chart.FootprintContentMode.ToString(),
                footprintColors = chart.FootprintColorScheme.ToString(),
                indicators = inventory.Indicators, inventoryWarnings = inventory.Warnings,
                note = "ATAS 当前模板与原生画线。模拟计划和指针来自旧录制，无法证明历史指标当时的显示状态。"
            };
            var background = chart.ColorsStore.BaseBackgroundColor;
            return await Task.Run(() =>
            {
                frame.ValidatePlot(drawn.MaskX, new Rectangle(6, frame.Height - 32, 224, 28));
                frame.MaskFuture(drawn.MaskX, background);
                frame.Annotate(marks);
                return new ChartReply(details, frame.Encode());
            }, token);
        }
        finally
        {
            _requestedView = null;
            if (_disposed == 0 && _reset == 0 && ReferenceEquals(chart, ChartInfo) && _session == id)
            {
                viewport.Restore();
                RedrawChart(new RedrawArg(area) { ForceRedraw = true });
            }
        }
    }

    private ReviewMarks ProjectReview(ReviewPosition target, int cut, IChartContainer pane, Rectangle area)
    {
        var orders = new List<ReviewMark>();
        foreach (var plan in target.Plans)
        {
            int index = FindAnchor(plan.LeftUtc);
            if (index < 0 || index > cut || index + plan.Width < pane.FirstVisibleBarNumber ||
                index > pane.LastVisibleBarNumber) continue;
            int x = pane.GetXByBar(index, false) - area.Left;
            int end = x + Math.Max(6, (int)Math.Round((pane.BarsWidth + pane.BarSpacing) * plan.Width));
            orders.Add(new ReviewMark(x, end, pane.GetYByPrice(plan.Entry, false) - area.Top,
                pane.GetYByPrice(plan.Stop, false) - area.Top, pane.GetYByPrice(plan.Target, false) - area.Top,
                plan.Cancelled, plan.Selected, plan.ResultSide));
        }
        Point? point = null;
        if (target.PointerUtc is { } at && target.PointerPrice is { } price)
        {
            int i = FindAnchor(at);
            if (i >= pane.FirstVisibleBarNumber && i >= 0 && i <= cut && i <= pane.LastVisibleBarNumber)
                point = new(pane.GetXByBar(i, false) - area.Left, pane.GetYByPrice(price, false) - area.Top);
        }
        return new(orders.ToArray(), point);
    }
}

internal readonly record struct ReviewMark(int X, int End, int Entry, int Stop, int Target, bool Cancelled, bool Selected,
    string? ResultSide = null);
internal sealed record ReviewMarks(ReviewMark[] Orders, Point? Pointer);
