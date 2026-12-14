using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
    private enum ActionId { Start, Pick, Back, Next, Three, Five, Exit, Long, Short, AtClose,
        Cancel, CancelPending, Undo, Delete, Statistics, Export, Fold, Expand,
        Record, RecordWithMic, PauseRecord, EndRecord, Bookmark }
    private enum Tool { Normal, Pick, Long, Short }
    private sealed record Session(string Instrument, string ChartType, string Frame, string Group, decimal Tick,
        TimeSpan Period, string Level1, bool NativeTicks);
    private sealed record Drag(TrainingPlan Original, PriceHandle Handle);
    private Session? _session;
    private ReplayBookStore? _store;
    private ReplayBook _book = ReplayBook.Empty;
    private DateTime? _resume;
    private string? _selected;
    private TrainingPlan? _preview;
    private Drag? _drag;
    private TrainingPlan[]? _undo;
    private Tool _tool;
    private ActionId? _pressedReport;
    private bool _pressed, _folded, _followPending, _deletePressed;
    private int _cut = -1, _last = -1, _reset = 1, _disposed;
    private string _message = "";
    private string _followNotice = "";

    [Display(Name = "训练组", GroupName = "回放", Order = 1,
        Description = "同一品种和周期按组保存进度与模拟计划。多张同周期图表可用不同组。")]
    public string TrainingGroup { get; set; } = "1";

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
        var id = new Session(info.Instrument, chart.ChartType, chart.TimeFrame, TrainingGroup?.Trim() ?? "",
            info.TickSize, period.Value, Level1Directory ?? "", QueryAtas);
        var reset = Interlocked.Exchange(ref _reset, 0) != 0;
        if (_session != id || reset)
        {
            if (_recording != null) StopRecording(_session != id ? "chart_changed" : "recalculate");
            InvalidateResults();
            ResetTools();
            _selected = null;
            _undo = null;
            _session = id;
            _tapes = new();
            _ranges = [];
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var key = ReplayRules.BookKey(id.Instrument, id.ChartType, id.Frame, id.Group);
            var store = new ReplayBookStore(Path.Combine(local, "AtasTrainingReplay"), key);
            _store = null;
            _book = ReplayBook.Empty;
            _resume = null;
            try
            {
                _book = store.Load();
                _resume = _book.CutUtc ?? ReplayBookStore.LegacyCut(Path.Combine(local, "BarReplay", "state.json"), id.Instrument);
                _store = store;
                _message = "";
                _followPending = _book.Active;
            }
            catch (Exception e) { _message = "无法读取训练记录，请检查训练组"; _error = e.Message; }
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
        _store.Save(change);
        InvalidateResults();
        if (edit) _undo = _book.Plans;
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
        _undo = null;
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
            case ActionId.Record:
            case ActionId.RecordWithMic: BeginRecording(action == ActionId.RecordWithMic); return;
            case ActionId.PauseRecord: TogglePause(); return;
            case ActionId.EndRecord: ObserveRecording("stop"); StopRecording("button"); return;
            case ActionId.Bookmark:
                if (_recording is { Running: true } rec)
                {
                    rec.Emit("bookmark", new { until = _book.CutUtc, selected = _selected, focus = _observed?.LastChartPoint });
                    ObserveRecording("bookmark");
                    RequestFrame(rec);
                }
                return;
            case ActionId.Exit: ObserveRecording("stop"); StopRecording("exit"); break;
        }
        ApplyAction(action);
        ObserveRecording();
    }

    private void ApplyAction(ActionId action)
    {
        _message = "";
        switch (action)
        {
            case ActionId.Start: Start(); break;
            case ActionId.Pick: ResetTools(); _tool = Tool.Pick; break;
            case ActionId.Exit:
                Save(_book.Stop()); _selected = null; _undo = null; _followNotice = ""; break;
            case ActionId.Back:
            case ActionId.Next:
            case ActionId.Three:
            case ActionId.Five:
                int delta = action switch { ActionId.Back => -1, ActionId.Three => 3, ActionId.Five => 5, _ => 1 };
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
                    _message = "已删除选中计划，可点「还原」恢复";
                }
                break;
            case ActionId.Undo:
                if (_undo != null) { Save(_book with { Plans = _undo }); _undo = null; _selected = null; }
                break;
            case ActionId.Statistics: QueueReport(false); break;
            case ActionId.Export: QueueReport(true); break;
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

    public override bool ProcessKeyDown(KeyEventArgs e)
    {
        // Only handle unmodified keys routed by this chart. No global keyboard hook.
        if (_disposed != 0 || e.Handled || Keyboard.Modifiers != ModifierKeys.None ||
            Keyboard.FocusedElement is TextBoxBase or PasswordBox or ComboBox)
            return base.ProcessKeyDown(e);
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
        if (e.IsRepeat || _tool != Tool.Normal || _drag != null || _selected == null ||
            view == null || !view.Bodies.Any(b => b.Plan.Id == _selected))
            return base.ProcessKeyDown(e);
        _deletePressed = true;
        e.Handled = true;
        try { Act(ActionId.Delete); }
        catch (Exception error) { ReportError(error); }
        RedrawChart();
        return true;
    }

    public override bool ProcessKeyUp(KeyEventArgs e)
    {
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
        if (e.Button != RenderControlMouseButtons.Left) return base.ProcessMouseDown(e);
        try
        {
            var hit = view.Buttons.FirstOrDefault(b => b.Box.Contains(e.Location));
            if (hit != null)
            {
                // Opening a window on mouse-down lets ATAS reactivate the chart
                // over it on mouse-up. Commit window buttons on release only.
                if (hit.Enabled && hit.Action is ActionId.Statistics or ActionId.Export or ActionId.Record
                    or ActionId.RecordWithMic or ActionId.PauseRecord or ActionId.EndRecord or ActionId.Bookmark)
                    _pressedReport = hit.Action;
                else if (hit.Enabled) Act(hit.Action);
            }
            else if (view.Panel.Contains(e.Location)) { /* consume the panel gutters */ }
            else if (!view.Area.Contains(e.Location)) { Deselect(); return base.ProcessMouseDown(e); }
            else if (_tool == Tool.Pick) Seek(ChartInfo!.MouseLocationInfo.BarBelowMouse);
            else if (_tool is Tool.Long or Tool.Short)
            {
                Place(MousePrice(e.Y));
                ObserveRecording();
            }
            else
            {
                var handle = view.Handles.LastOrDefault(h => h.Box.Contains(e.Location));
                var plan = handle?.Plan ?? view.PickBody(e.Location, _selected);
                if (plan == null) { Deselect(); return base.ProcessMouseDown(e); }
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
