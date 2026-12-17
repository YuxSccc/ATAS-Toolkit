using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Input;
using ATAS.Indicators;
using OFT.Attributes.Editors;
using OFT.Rendering.Control;

namespace TrainingPlanExport;

[DisplayName("Training Replay · 手动复盘")]
[Category("Custom")]
[Description("手动复盘、模拟多空、训练统计与分段录制。仅点击「录制＋麦」时使用麦克风。仅模拟，不发送订单。")]
public sealed partial class TrainingReplayIndicator : Indicator
{
    private enum ActionId { Start, Pick, Back, Next, Five, Exit, Long, Short, AtClose,
        Cancel, CancelPending, Undo, Delete, Statistics, Fold, Expand,
        RecordWithMic, PauseRecord, EndRecord, ResultsOnly, TogglePlans }
    private enum Tool { Normal, Pick, Long, Short }
    private sealed record Session(string Instrument, string ChartType, string Frame, string Group, decimal Tick,
        TimeSpan Period, string Level1, bool NativeTicks, ReviewDates? Dates, bool Dedicated);
    private sealed record Drag(TrainingPlan Original, PriceHandle Handle);
    private Session? _session;
    private ReplayBookStore? _store;
    private ReplayBook _book = ReplayBook.Empty;
    private DateTime? _resume;
    private string? _selected;
    private TrainingPlan? _preview;
    private Drag? _drag;
    private Tool _tool;
    private ActionId? _pressedReport;
    private bool _pressed, _folded, _followPending, _deletePressed;
    private int _cut = -1, _last = -1, _reset = 1, _disposed;
    private string _message = "";
    private string _followNotice = "";

    [Display(Name = "按加载日期自动分组", GroupName = "回放", Order = 0,
        Description = "同一品种和周期按图表加载的起止日期保存进度与模拟计划。滚动缩放不换组，关闭后可用原来的手动训练组。")]
    public bool GroupByDates { get; set; } = true;

    [Display(Name = "训练组（手动）", GroupName = "回放", Order = 1,
        Description = "关闭按日期分组后生效，保留旧的训练组及存档。")]
    public string TrainingGroup { get; set; } = "1";

    [Display(Name = "当前训练", GroupName = "回放", Order = 5), ReadOnly(true)]
    public string CurrentTraining => DedicatedReview ? "专用截图图表" :
        _session?.Dates?.ToString() ?? _session?.Group ?? "";

    [Display(Name = "起点（北京时间）", GroupName = "回放", Order = 2,
        Description = "可选，填写 yyyy-MM-dd HH:mm。留空时可继续进度或在图上选一根。")]
    public string StartBeijing { get; set; } = "";

    [Display(Name = "首次显示根数", GroupName = "回放", Order = 3)]
    [NumericEditor(1, 500000)]
    [Range(1, 500000)]
    public int InitialBars { get; set; } = 275;

    [Display(Name = "推进时跟随", GroupName = "回放", Order = 4)]
    public bool FollowCursor { get; set; } = true;

    [Display(Name = "止盈跳数", GroupName = "模拟计划", Order = 1)]
    [NumericEditor(1, 100000)]
    [Range(1, 100000)]
    public int ProfitTicks { get; set; } = 40;

    [Display(Name = "止损跳数", GroupName = "模拟计划", Order = 2)]
    [NumericEditor(1, 100000)]
    [Range(1, 100000)]
    public int RiskTicks { get; set; } = 20;

    [Display(Name = "区域宽度（根）", GroupName = "模拟计划", Order = 3)]
    [NumericEditor(1, 500)]
    [Range(1, 500)]
    public int PlanWidth { get; set; } = 6;

    [Display(Name = "区域透明度（%）", GroupName = "模拟计划", Order = 4,
        Description = "数值越大，止盈和止损底色越淡。选中或悬停时略加深。100 关闭底色，仍可选中和拖动。")]
    [NumericEditor(0d, 100d)]
    [Range(0, 100)]
    public int PlanTransparency { get; set; } = 91;

    [Display(Name = "只看结果", GroupName = "模拟计划", Order = 5,
        Description = "仅已确定平仓的模拟计划隐藏未触发的一侧。未平仓或顺序不明时仍保留两侧。可在面板随时切换。")]
    public bool ShowResultsOnly { get; set; }

    private bool _hidePlans;

    [Display(Name = "隐藏全部交易计划", GroupName = "模拟计划", Order = 6,
        Description = "隐藏本指标所有模拟计划和拖动手柄。录制、统计和 CSV 仍保留计划。点「显示计划」恢复编辑。")]
    public bool HidePlans
    {
        get => _hidePlans;
        set
        {
            if (_hidePlans == value) return;
            _hidePlans = value;
            if (value)
            {
                // A stale handle or a pending drag must never edit an invisible plan.
                if (_tool is Tool.Long or Tool.Short || _drag != null) ResetTools();
                Deselect();
                StopOutcomeLookup();
            }
            if (_session != null && _disposed == 0) RedrawChart();
        }
    }

    [Display(Name = "统计包含原生多空头寸", GroupName = "统计", Order = 1,
        Description = "兼容已有图形。不会更改原生箭头或绘图属性。")]
    public bool IncludeNativePlans { get; set; } = true;

    [Display(Name = "逐笔目录（只读）", GroupName = "统计", Order = 2,
        Description = "Level1 根目录或品种目录。留空时跳过本地逐笔。")]
    public string Level1Directory { get; set; } = @"E:\ATASExports\Level1";

    [Display(Name = "缺失时向 ATAS 查询冲突 K 线", GroupName = "统计", Order = 3)]
    public bool QueryAtas { get; set; } = true;

    public TrainingReplayIndicator() : base(true)
    {
        DenyToChangePanel = true;
        DrawAbovePrice = true;
        EnableCustomDrawing = true;
        SubscribeToDrawingEvents(DrawingLayouts.Final);
        ((ValueDataSeries)DataSeries[0]).VisualType = VisualMode.Hide;
    }

    protected override void OnCalculate(int bar, decimal value) { }
    protected override void OnRecalculate()
    {
        Interlocked.Exchange(ref _reset, 1);
        base.OnRecalculate();
    }

    private DateTime StartAt(int index) => DateTime.SpecifyKind(GetCandle(index).Time, DateTimeKind.Utc);
    private DateTime EndAt(int index) => StartAt(index) + _session!.Period;
    private int FindAnchor(DateTime at)
    {
        int i = ReplayRules.LastClosed(CurrentBar, StartAt, at);
        return i >= 0 && StartAt(i) == at ? i : -1;
    }

    private bool Prepare(IChart chart)
    {
        var info = InstrumentInfo;
        var period = ChartPeriod.Parse(chart.ChartType, chart.TimeFrame);
        if (CurrentBar < 1 || info == null || info.TickSize <= 0 || string.IsNullOrWhiteSpace(info.Instrument) ||
            period == null || period.Value <= TimeSpan.Zero || period.Value > TimeSpan.FromDays(1)) return false;
        var reset = Interlocked.Exchange(ref _reset, 0) != 0;
        bool dedicated = DedicatedReview;
        var dates = GroupByDates && !dedicated ? TrainingDates(chart, reset) : null;
        var group = dates is { } range ? ReplayRules.RangeGroup(range.From, range.To) : TrainingGroup?.Trim() ?? "";
        var id = new Session(info.Instrument, chart.ChartType, chart.TimeFrame, group,
            info.TickSize, period.Value, Level1Directory ?? "", QueryAtas, dates, dedicated);
        if (_session != id || reset)
        {
            if (_recording != null) StopRecording(_session != id ? "chart_changed" : "recalculate");
            InvalidateResults();
            ResetTools();
            _pressed = _deletePressed = _undoPressed = false;
            Volatile.Write(ref _view, null);
            _selected = null;
            ClearUndo();
            _session = id;
            _tapes = new();
            _outcomes = null;
            _ranges = [];
            _store = null;
            _book = ReplayBook.Empty;
            _resume = null;
            _message = _followNotice = "";
            _followPending = false;
            if (!dedicated) LoadTraining(id);
        }
        var count = CurrentBar;
        var now = UtcTime;
        _last = now > DateTime.UnixEpoch ? ReplayRules.LastClosed(count, EndAt, now) : count - 2;
        _cut = _book.Active && _book.CutUtc.HasValue
            ? ReplayRules.LastClosed(_last + 1, EndAt, _book.CutUtc.Value) : -1;
        if (_followPending && _cut >= 0)
        {
            _followPending = false;
            _followNotice = FollowCursor && !TryFollow(chart) ? "请手动滚到回放位置" : "";
        }
        return true;
    }

    private void LoadTraining(Session id)
    {
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var key = ReplayRules.BookKey(id.Instrument, id.ChartType, id.Frame, id.Group);
            var store = new ReplayBookStore(TrainingStorage ?? Path.Combine(local, "AtasTrainingReplay"), key);
            _book = store.Load();
            _resume = _book.CutUtc;
            if (!_resume.HasValue && !id.Dates.HasValue)
                _resume = ReplayBookStore.LegacyCut(Path.Combine(local, "BarReplay", "state.json"), id.Instrument);
            _store = store;
            _followPending = _book.Active;
        }
        catch (Exception e) { _message = "无法读取训练记录，请检查训练组"; _error = e.Message; }
    }

    internal string? TrainingStorage { get; init; }

    // Only public viewport properties on this chart. No changing native drawings.
    private bool TryFollow(IChart chart)
    {
        try
        {
            var settings = chart.ColorsStore;
            var last = settings.GetType().GetProperty("LastVisibleBarNumber");
            if (last?.SetMethod?.IsPublic != true || last.PropertyType != typeof(int)) return false;
            last.SetValue(settings, _cut);
            var offset = settings.GetType().GetProperty("OffsetX");
            if (offset?.SetMethod?.IsPublic == true && offset.PropertyType == typeof(int) &&
                offset.GetValue(settings) is int current && Container is { } container)
            {
                int w = container.Region.Width;
                if (current < w / 8 || current > w / 2) offset.SetValue(settings, w / 5);
            }
            RedrawChart();
            return true;
        }
        catch (Exception) { return false; }
    }

    private void ResetTools()
    {
        _pressedReport = null;
        _preview = null;
        _drag = null;
        _tool = Tool.Normal;
    }

    private void Save(ReplayBook change, bool edit = false)
    {
        if (_store == null) throw new InvalidOperationException("训练记录不可写，已保留原文件。");
        if (edit) CheckNativeEdits();
        var nextUndo = edit ? _undo.Push(_book.Plans) : _undo;
        _store.Save(change);
        InvalidateResults();
        _undo = nextUndo;
        _book = change;
        _resume = _book.CutUtc;
        _message = "";
        ResetTools();
    }

    private void Seek(int index)
    {
        if (index < 0 || index > _last) { _message = "请选择已加载并收盘的 K 线"; return; }
        Save(_book.Seek(EndAt(index)));
        _cut = index;
        _followPending = true;
        if (_selected != null && !_book.Plans.Any(p => p.Id == _selected && p.LeftUtc <= StartAt(index)))
            _selected = null;
        ClearUndo();
        RefreshSelected();
    }

    private void Start()
    {
        if (_last < 0) { _message = "暂无完整 K 线"; return; }
        DateTime? cut = _resume;
        if (!string.IsNullOrWhiteSpace(StartBeijing))
        {
            if (!DateTime.TryParseExact(StartBeijing.Trim(), new[] { "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                throw new ArgumentException("时间格式 yyyy-MM-dd HH:mm");
            cut = TrainingTime.ToUtc(date);
        }
        if (cut.HasValue && cut.Value >= EndAt(0) && cut.Value <= EndAt(_last))
            Seek(ReplayRules.LastClosed(_last + 1, EndAt, cut.Value));
        else if (!string.IsNullOrWhiteSpace(StartBeijing))
            _message = "起点超出已加载的时间范围";
        else Seek(Math.Clamp(InitialBars - 1, 0, Math.Max(0, _last - 1)));
    }

    private void Act(ActionId action)
    {
        _recording?.Emit("action", new { action = action.ToString(), before = _book.CutUtc, selected = _selected });
        switch (action)
        {
            case ActionId.RecordWithMic: BeginRecording(); return;
            case ActionId.PauseRecord: TogglePause(); return;
            case ActionId.EndRecord: ObserveRecording("stop"); StopRecording("button"); return;
            case ActionId.Exit: ObserveRecording("stop"); StopRecording("exit"); break;
        }
        ApplyAction(action);
        ObserveRecording();
    }

    private void ApplyAction(ActionId action)
    {
        if (HidePlans && action is ActionId.Long or ActionId.Short or ActionId.AtClose or
            ActionId.CancelPending or ActionId.Delete or ActionId.Undo) return;
        _message = "";
        switch (action)
        {
            case ActionId.Start: Start(); break;
            case ActionId.Pick: ResetTools(); _tool = Tool.Pick; break;
            case ActionId.Exit:
                Save(_book.Stop()); _selected = null; ClearUndo(); _followNotice = ""; break;
            case ActionId.Back:
            case ActionId.Next:
            case ActionId.Five:
                int delta = action switch { ActionId.Back => -1, ActionId.Five => 5, _ => 1 };
                if (_last >= 0) Seek(Math.Clamp(_cut + delta, 0, _last));
                break;
            case ActionId.Long:
            case ActionId.Short:
                ResetTools(); _tool = action == ActionId.Long ? Tool.Long : Tool.Short; break;
            case ActionId.AtClose: Place(GetCandle(_cut).Close); break;
            case ActionId.Cancel: ResetTools(); break;
            case ActionId.CancelPending:
                if (_selected != null && CanCancel)
                {
                    Save(_book.CancelPending(_selected, EndAt(_cut), _selectedResult), true);
                    RefreshSelected();
                }
                break;
            case ActionId.Delete:
                if (_selected != null)
                {
                    Save(_book.Remove(_selected), true);
                    _selected = null;
                    _message = "已删除模拟计划，Ctrl+Z 或「还原」可恢复";
                }
                break;
            case ActionId.Undo: UndoEdit(); break;
            case ActionId.TogglePlans: HidePlans = !HidePlans; break;
            case ActionId.ResultsOnly:
                ShowResultsOnly = !ShowResultsOnly;
                if (!ShowResultsOnly) StopOutcomeLookup();
                break;
            case ActionId.Statistics: QueueReport(false); break;
            case ActionId.Fold: _folded = true; ResetTools(); break;
            case ActionId.Expand: _folded = false; break;
        }
    }

    private void Place(decimal price)
    {
        if (!_book.Active || _cut < 0 || _session == null || _tool is not (Tool.Long or Tool.Short)) return;
        var plan = ReplayRules.NewPlan(StartAt(_cut), _session.Period, _tool == Tool.Long, price, _session.Tick,
            ProfitTicks, RiskTicks, PlanWidth);
        Save(_book.Put(plan), true);
        _selected = plan.Id;
        RefreshSelected();
    }

    private decimal MousePrice(int y) =>
        ReplayRules.Snap(ChartInfo!.PriceChartContainer.GetPriceByY(y), _session!.Tick);

    private void Deselect()
    {
        if (_selected == null) return;
        _selected = null;
        _selectedResult = null;
        if (_reportBusy == 0)
        {
            Interlocked.Exchange(ref _work, null)?.Cancel();
            _message = "";
        }
        RedrawChart();
    }

    private bool ProcessPlainKey(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && (_selected != null || _tool != Tool.Normal || _drag != null || _pressedReport != null))
        {
            _pressed = false;
            ResetTools();
            Deselect();
            _recording?.Emit("action", new { action = "Escape" });
            ObserveRecording();
            RedrawChart();
            e.Handled = true;
            return true;
        }
        if (e.Key != Key.Delete) return base.ProcessKeyDown(e);
        if (e.IsRepeat && _deletePressed) { e.Handled = true; return true; }
        var view = Volatile.Read(ref _view);
        if (e.IsRepeat || HidePlans || _tool != Tool.Normal || _drag != null || _selected == null ||
            view == null || !view.Bodies.Any(b => b.Plan.Id == _selected))
        {
            if (!e.IsRepeat) YieldUndoShortcut();
            return base.ProcessKeyDown(e);
        }
        _deletePressed = true;
        e.Handled = true;
        try { Act(ActionId.Delete); }
        catch (Exception error) { ReportError(error); }
        RedrawChart();
        return true;
    }

    public override bool ProcessKeyUp(KeyEventArgs e)
    {
        if (e.Key == Key.Z && _undoPressed)
        {
            _undoPressed = false;
            e.Handled = true;
            return true;
        }
        if (e.Key != Key.Delete || !_deletePressed) return base.ProcessKeyUp(e);
        _deletePressed = false;
        e.Handled = true;
        return true;
    }

    public override bool ProcessMouseDown(RenderControlMouseEventArgs e)
    {
        RecordPointer("down", e.Location, e.Button.ToString());
        _pressed = false;
        _pressedReport = null;
        var view = Volatile.Read(ref _view);
        if (_session == null || view == null || _disposed != 0) return base.ProcessMouseDown(e);
        if (e.Button == RenderControlMouseButtons.Right && (_tool != Tool.Normal || _drag != null))
        {
            ResetTools();
            ObserveRecording();
            RedrawChart();
            _pressed = true;
            return true;
        }
        if (e.Button != RenderControlMouseButtons.Left)
        {
            YieldUndoShortcut();
            return base.ProcessMouseDown(e);
        }
        try
        {
            var hit = view.Buttons.FirstOrDefault(b => b.Box.Contains(e.Location));
            if (hit != null)
            {
                // Opening a window on mouse-down lets ATAS reactivate the chart
                // over it on mouse-up. Commit window buttons on release only.
                if (hit.Enabled && hit.Action is ActionId.Statistics or ActionId.RecordWithMic
                    or ActionId.PauseRecord or ActionId.EndRecord)
                    _pressedReport = hit.Action;
                else if (hit.Enabled) Act(hit.Action);
            }
            else if (view.Panel.Contains(e.Location)) { /* consume the panel gutters */ }
            else if (!view.Area.Contains(e.Location)) { YieldUndoShortcut(); Deselect(); return base.ProcessMouseDown(e); }
            else if (_tool == Tool.Pick) Seek(ChartInfo!.MouseLocationInfo.BarBelowMouse);
            else if (_tool is Tool.Long or Tool.Short)
            {
                Place(MousePrice(e.Y));
                ObserveRecording();
            }
            else
            {
                if (HidePlans) { YieldUndoShortcut(); return base.ProcessMouseDown(e); }
                var handle = view.Handles.LastOrDefault(h => h.Box.Contains(e.Location));
                var plan = handle?.Plan ?? view.PickBody(e.Location, _selected);
                if (plan == null) { YieldUndoShortcut(); Deselect(); return base.ProcessMouseDown(e); }
                _selected = plan.Id;
                _selectedResult = null;
                _message = "";
                if (handle != null && !IsCancelled(plan))
                {
                    _drag = new Drag(plan, handle.Kind);
                    _preview = plan;
                    ObserveRecording();
                    // Keep the first preview even if the transient drag lasts under 50 ms.
                    _lastViewSample = -100;
                }
                else RefreshSelected();
            }
        }
        catch (Exception error) { ReportError(error); }
        _pressed = true;
        RedrawChart();
        return true;
    }

    public override bool ProcessMouseMove(RenderControlMouseEventArgs e)
    {
        RecordPointer("move", e.Location);
        if (_session != null && _drag is { } drag)
        {
            try { _preview = ReplayRules.Move(drag.Original, drag.Handle, MousePrice(e.Y), _session.Tick); }
            catch (Exception error) { ReportError(error); }
            ObserveRecording(lightweight: true);
            RedrawChart();
            return true;
        }
        if (_recording is { Running: true } && e.Button == RenderControlMouseButtons.Left)
            ObserveRecording(lightweight: true);
        if (_tool != Tool.Normal) RedrawChart();
        return base.ProcessMouseMove(e);
    }

    public override bool ProcessMouseUp(RenderControlMouseEventArgs e)
    {
        RecordPointer("up", e.Location, e.Button.ToString());
        if (!_pressed)
        {
            ObserveRecording();
            return base.ProcessMouseUp(e);
        }
        _pressed = false;
        if (_pressedReport is { } action)
        {
            _pressedReport = null;
            var view = Volatile.Read(ref _view);
            if (_disposed == 0 && e.Button == RenderControlMouseButtons.Left &&
                view?.Buttons.Any(b => b.Action == action && b.Enabled && b.Box.Contains(e.Location)) == true)
            {
                try { Act(action); }
                catch (Exception error) { ReportError(error); }
                RedrawChart();
            }
        }
        else if (_drag != null)
        {
            try
            {
                if (_preview != null && _preview != _drag.Original)
                    Save(_book.Put(_preview with { CancelledUtc = null }), true);
                ResetTools();
                RefreshSelected();
            }
            catch (Exception error) { ReportError(error); }
            RedrawChart();
        }
        ObserveRecording();
        return true;
    }

    private void ReportError(Exception error)
    {
        ResetTools();
        _error = error.GetBaseException().Message;
        _message = _error.Length <= 28 ? _error : "操作失败，请检查数据或保存权限";
    }
}
