using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading;
using ATAS.Indicators;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;

namespace TrainingPlanExport;

public sealed partial class TrainingReplayIndicator
{
    private sealed record Button(Rectangle Box, ActionId Action, bool Enabled);
    private sealed record Handle(Rectangle Box, TrainingPlan Plan, PriceHandle Kind);
    private sealed record PlanBody(Rectangle Box, TrainingPlan Plan);
    private sealed record HitMap(Rectangle Area, Rectangle Panel, List<Button> Buttons, List<Handle> Handles,
        List<PlanBody> Bodies)
    {
        // Body order follows the book, not the currently highlighted layer.
        // Repeated clicks can therefore reach a plan below an overlapping one.
        public TrainingPlan? PickBody(Point point, string? selected)
        {
            var options = Bodies.Where(b => b.Box.Contains(point)).Select(b => b.Plan).DistinctBy(p => p.Id).ToArray();
            if (options.Length == 0) return null;
            var current = Array.FindIndex(options, p => p.Id == selected);
            return options[current <= 0 ? options.Length - 1 : current - 1];
        }
    }
    private HitMap? _view;
    private readonly RenderFont _font = new("Microsoft YaHei", 10);
    private static readonly Color Ink = Color.FromArgb(242, 246, 250);
    private static readonly Color Hint = Color.FromArgb(182, 202, 216);
    private static readonly Color Slate = Color.FromArgb(45, 59, 76);
    private static readonly Color Blue = Color.FromArgb(41, 100, 157);
    private static readonly Color Green = Color.FromArgb(15, 115, 103);
    private static readonly Color Red = Color.FromArgb(164, 60, 61);
    private static readonly RenderPen Guide = new(Color.FromArgb(203, 147, 57), 1);
    private static readonly RenderPen ProfitLine = new(Color.FromArgb(22, 156, 129), 1);
    private static readonly RenderPen RiskLine = new(Color.FromArgb(207, 86, 77), 1);
    private static readonly RenderPen EntryLine = new(Color.FromArgb(64, 137, 194), 2);
    private static readonly RenderPen CancelledLine = new(Color.FromArgb(132, 143, 154), 1);

    protected override void OnRender(RenderContext context, DrawingLayouts layout)
    {
        var area = Container?.Region ?? Rectangle.Empty;
        if (_disposed != 0 || ChartInfo is not { } chart || area.Width < 2 || area.Height < 2)
        {
            Volatile.Write(ref _view, null);
            return;
        }
        try
        {
            if (!Prepare(chart))
            {
                StopRecording("invalid_chart");
                Volatile.Write(ref _view, null);
                context.DrawString("手动复盘需要已加载的日内或日线时间图", _font, chart.ColorsStore.AxisTextColor,
                    area.Left + 15, area.Bottom - 35);
                return;
            }
            if (_book.Active) Mask(context, area, chart);
            var handles = new List<Handle>();
            var bodies = new List<PlanBody>();
            if (_store != null) DrawPlans(context, area, chart, handles, bodies);
            DrawPanel(context, area, handles, bodies);
            RecordingRender(context, area);
        }
        catch (Exception error)
        {
            StopRecording("chart_render_error");
            Volatile.Write(ref _view, null);
            _error = error.GetBaseException().Message;
            if (_book.Active) context.FillRectangle(Color.FromArgb(34, 43, 54), area);
            context.DrawString("回放暂停，请刷新图表或查看指标设置的错误信息", _font, Color.DarkOrange,
                area.Left + 12, area.Bottom - 36);
        }
    }

    private void Mask(RenderContext context, Rectangle area, IChart chart)
    {
        var pane = chart.PriceChartContainer;
        int x;
        if (_cut < pane.FirstVisibleBarNumber || _cut < 0) x = area.Left;
        else if (_cut > pane.LastVisibleBarNumber) return;
        else if (_cut < pane.LastVisibleBarNumber && _cut + 1 < CurrentBar)
            x = pane.GetXByBar(_cut + 1, true);
        else
            x = pane.GetXByBar(_cut, true) + Math.Max(1, (int)Math.Round(pane.BarsWidth + pane.BarSpacing));
        x = Math.Max(area.Left, x);
        if (x >= area.Right) return;
        context.FillRectangle(Color.FromArgb(255, chart.ColorsStore.BaseBackgroundColor),
            Rectangle.FromLTRB(x, area.Top, area.Right, area.Bottom));
        context.DrawLine(Guide, x, area.Top, x, area.Bottom - 1);
    }

    private void DrawPlans(RenderContext ctx, Rectangle area, IChart chart, List<Handle> handles, List<PlanBody> bodies)
    {
        var pane = chart.PriceChartContainer;
        var first = Math.Max(0, pane.FirstVisibleBarNumber);
        var last = Math.Min(CurrentBar - 1, pane.LastVisibleBarNumber);
        if (first > last) return;
        var firstTime = StartAt(Math.Max(0, first - 500));
        var lastTime = StartAt(last);
        if (_book.Active && _cut < 0) return;
        if (_book.Active && _cut < last) lastTime = StartAt(_cut);
        var stride = Math.Max(1, (double)(pane.BarsWidth + pane.BarSpacing));
        var clip = ctx.ClipBounds;
        ctx.SetClip(area);
        try
        {
            var pos = chart.MouseLocationInfo.LastPosition;
            var hover = !chart.MouseLocationInfo.IsMouseLeave && area.Contains(pos) && _tool == Tool.Normal;
            TrainingPlan? selected = null;
            TrainingPlan? hovered = null;
            foreach (var p in _book.Plans)
            {
                if (p.LeftUtc < firstTime || p.LeftUtc > lastTime) continue;
                var plan = p.Id == _selected ? _preview ?? p : p;
                var index = FindAnchor(plan.LeftUtc);
                if (index < 0) continue;
                var width = _book.ImportedIds.Contains(p.Id)
                    ? Math.Clamp((plan.RightUtc - plan.LeftUtc) / _session!.Period, 1, 500)
                    : PlanWidth;
                if (index + width < first) continue;
                int x = pane.GetXByBar(index, false);
                int right = Math.Min(area.Right, x + Math.Max(8, (int)Math.Round(width * stride)));
                if (right <= area.Left || x >= area.Right) continue;
                int target = pane.GetYByPrice(plan.TargetPrice, false), stop = pane.GetYByPrice(plan.StopPrice, false);
                var box = Rectangle.Intersect(area, Rectangle.FromLTRB(x, Math.Min(target, stop) - 4, right, Math.Max(target, stop) + 5));
                if (box.IsEmpty) continue;
                bodies.Add(new PlanBody(box, plan));
                if (plan.Id == _selected) selected = plan;
                if (hover && box.Contains(pos)) hovered = plan;
            }
            var focus = selected ?? hovered;
            foreach (var body in bodies)
                if (body.Plan != focus) DrawPlan(body, false);
            if (focus != null) DrawPlan(bodies.First(b => b.Plan.Id == focus.Id), true);
            if (chart.MouseLocationInfo.IsMouseLeave) return;
            if (!area.Contains(pos)) return;
            if (_tool == Tool.Pick)
            {
                var i = chart.MouseLocationInfo.BarBelowMouse;
                if (i < 0 || i > _last) return;
                int x = pane.GetXByBar(i, false);
                ctx.DrawLine(Guide, x, area.Top, x, area.Bottom);
                Tag(EndAt(i).AddHours(8).ToString("MM-dd HH:mm"), x + 6, pos.Y, Blue);
            }
            else if (_tool is Tool.Long or Tool.Short)
            {
                var value = MousePrice(pos.Y);
                var y = pane.GetYByPrice(value, false);
                ctx.DrawLine(EntryLine, area.Left, y, area.Right, y);
                Tag((_tool == Tool.Long ? "模拟多 " : "模拟空 ") + Price(value), pos.X + 15, y, Blue);
            }
        }
        finally { ctx.SetClip(clip); }

        void DrawPlan(PlanBody body, bool focus)
        {
            var p = body.Plan;
            int x = body.Box.Left, right = body.Box.Right;
            int entry = pane.GetYByPrice(p.EntryPrice, false);
            int target = pane.GetYByPrice(p.TargetPrice, false);
            int stop = pane.GetYByPrice(p.StopPrice, false);
            var cancelled = IsCancelled(p);
            int alpha = cancelled ? 12 : focus ? 60 : 33;
            ctx.FillRectangle(Color.FromArgb(alpha, 17, 165, 138),
                Rectangle.FromLTRB(x, Math.Min(entry, target), right, Math.Max(entry, target) + 1));
            ctx.FillRectangle(Color.FromArgb(alpha, 210, 74, 74),
                Rectangle.FromLTRB(x, Math.Min(entry, stop), right, Math.Max(entry, stop) + 1));
            void Level(int y, PriceHandle kind, RenderPen pen)
            {
                if (y < area.Top || y >= area.Bottom) return;
                ctx.DrawLine(cancelled ? CancelledLine : pen, x, y, right, y);
                if (cancelled) return;
                if (focus && p.Id == _selected)
                    ctx.FillRectangle(kind == PriceHandle.Entry ? Blue : kind == PriceHandle.Target ? Green : Red,
                        new Rectangle(right - 6, y - 3, 7, 7));
                handles.Add(new Handle(Rectangle.FromLTRB(Math.Max(x, area.Left), y - 4, right, y + 5), p, kind));
            }
            Level(target, PriceHandle.Target, ProfitLine);
            Level(stop, PriceHandle.Stop, RiskLine);
            Level(entry, PriceHandle.Entry, EntryLine);
            if (!focus) return;
            var distances = ReplayRules.Distances(p, _session!.Tick);
            string side = p.IsLong ? "多" : "空";
            var state = cancelled ? "已撤单" : $"{side} · {distances.Ratio:0.00}R";
            var labels = new[] {
                (y:target, text:$"止盈 +{distances.Reward:0.##} ticks", color:Green),
                (y:entry, text:$"{state} · {(p.LeftUtc + _session.Period).AddHours(8):HH:mm}", color:Blue),
                (y:stop, text:$"止损 −{distances.Risk:0.##} ticks", color:Red)
            };
            var ordered = labels.Where(a => a.y >= area.Top && a.y < area.Bottom).OrderBy(a => a.y).ToArray();
            int gap = ctx.MeasureString("止盈 20 ticks", _font).Height + 6;
            int previous = area.Top - gap / 2;
            for (int i = 0; i < ordered.Length; i++)
            {
                var line = ordered[i];
                int y = Math.Min(Math.Max(line.y, previous + gap), area.Bottom - (ordered.Length - i) * gap + gap / 2);
                var tag = Tag(line.text, right + 5, y, cancelled ? Slate : line.color);
                bodies.Add(new PlanBody(tag, p));
                previous = y;
            }
        }

        Rectangle Tag(string text, int x, int y, Color bg)
        {
            var size = ctx.MeasureString(text, _font);
            x = Math.Max(area.Left, Math.Min(x, area.Right - size.Width - 10));
            y = Math.Max(area.Top, Math.Min(y - size.Height / 2 - 2, area.Bottom - size.Height - 4));
            var box = new Rectangle(x, y, size.Width + 10, size.Height + 4);
            ctx.FillRectangle(bg, box);
            ctx.DrawString(text, _font, Ink, x + 5, y + 2);
            return box;
        }
    }

    private static string Price(decimal price) => price.ToString("0.########", CultureInfo.InvariantCulture);

    private void DrawPanel(RenderContext ctx, Rectangle area, List<Handle> handles, List<PlanBody> bodies)
    {
        var buttons = new List<Button>();
        var active = _book.Active;
        var unit = ctx.MeasureString("复盘", _font);
        int h = Math.Max(25, unit.Height + 10);
        int w = Math.Min(area.Width - 16, Math.Max(354, unit.Width * 13));
        int step = h + 4;
        var rec = _recording;
        bool small = _folded || area.Width < 340 || area.Height < step * (active ? 5 : 3) + 30;
        int rows = small ? 1 : active ? 5 : 3;
        if (small) w = Math.Min(w, active ? rec != null ? 320 : 202 : 104);
        var panel = new Rectangle(area.Left + 8, area.Bottom - 8 - step * rows - 8, w, step * rows + 8);
        if (w < 86 || panel.Top < area.Top) { Volatile.Write(ref _view, null); return; }
        int x = panel.Left + 6, top = panel.Top + 6, width = w - 12;
        ctx.FillRectangle(Color.FromArgb(249, 22, 32, 45), panel);
        void ButtonAt(int row, int a, int b, int count, string title, ActionId action, Color color, bool enabled = true)
        {
            int left = x + (width + 4) * a / count;
            int right = x + (width + 4) * b / count - 4;
            var rect = new Rectangle(left, top + step * row, right - left, h);
            ctx.FillRectangle(enabled ? color : Color.FromArgb(34, 44, 57), rect);
            var size = ctx.MeasureString(title, _font);
            ctx.DrawString(title, _font, enabled ? Ink : Color.FromArgb(128, 143, 162),
                left + (rect.Width - size.Width) / 2, rect.Top + (h - size.Height) / 2);
            buttons.Add(new Button(rect, action, enabled));
        }
        void Label(int row, string text, int available, Color color)
        {
            ctx.DrawString(text, _font, color, new Rectangle(x + 4, top + row * step + (h - unit.Height) / 2, available - 4, h));
        }
        if (small)
        {
            bool showRec = rec != null && w >= 145;
            int n = active && w >= (showRec ? 240 : 170) ? (showRec ? 5 : 3) : showRec ? 3 : 1;
            ButtonAt(0, 0, 1, n, rec != null && !showRec ? "停录" : "展开",
                rec != null && !showRec ? ActionId.EndRecord : ActionId.Expand, Slate);
            if (n == 5 || n == 3 && !showRec)
            {
                ButtonAt(0, 1, 2, n, "−1", ActionId.Back, Slate, _cut > 0);
                ButtonAt(0, 2, 3, n, "+1", ActionId.Next, Blue, _cut >= 0 && _cut < _last);
            }
            if (showRec && rec != null)
            {
                ButtonAt(0, n - 2, n - 1, n, rec.Paused ? rec.WithAudio ? "续＋麦" : "续录" :
                    rec.WithAudio ? rec.AudioStatus : "暂停", ActionId.PauseRecord, rec.Paused ? Green : Red);
                ButtonAt(0, n - 1, n, n, "停录", ActionId.EndRecord, Red);
            }
        }
        else
        {
            string stamp = active && _cut >= 0 ? EndAt(_cut).AddHours(8).ToString("MM-dd HH:mm") : "";
            Label(0, active ? _cut < 0 ? "回放早于已加载历史" : $"模拟  {stamp}   ·   {_cut+1}/{_last+1}" : "手动复盘    ·    北京时间", width * 4 / 5, Ink);
            ButtonAt(0, 4, 5, 5, "收起", ActionId.Fold, Slate);
            bool ready = _store != null && _last >= 0;
            bool busy = _reportBusy != 0;
            if (!active)
            {
                bool resume = ready && string.IsNullOrWhiteSpace(StartBeijing) &&
                    _resume >= EndAt(0) && _resume <= EndAt(_last);
                int count = _undo != null || _selected != null ? 6 : 4;
                ButtonAt(1, 0, 1, count, resume ? "继续" : "开始", ActionId.Start, Blue, ready);
                ButtonAt(1, 1, 2, count, _tool == Tool.Pick ? "取消" : "选起点", _tool == Tool.Pick ? ActionId.Cancel : ActionId.Pick, Slate, ready);
                ButtonAt(1, 2, 3, count, "统计", ActionId.Statistics, Green, ready && !busy);
                ButtonAt(1, 3, 4, count, "CSV", ActionId.Export, Slate, ready && !busy);
                if (count == 6)
                {
                    ButtonAt(1, 4, 5, count, "删除", ActionId.Delete, Slate, _selected != null);
                    ButtonAt(1, 5, 6, count, "还原", ActionId.Undo, Slate, _undo != null);
                }
            }
            else
            {
                if (rec == null)
                {
                    ButtonAt(3, 0, 1, 3, "录制", ActionId.Record, Green, _cut >= 0);
                    ButtonAt(3, 1, 2, 3, "录制＋麦", ActionId.RecordWithMic, Slate, _cut >= 0);
                    ctx.DrawString("未录制", _font, Hint, x + width * 2 / 3 + 12, top + step * 3 + (h - unit.Height) / 2);
                }
                else
                {
                    var elapsed = TimeSpan.FromMilliseconds(rec.ActiveMs);
                    var clock = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
                    var mic = rec.Paused ? "已暂停" : rec.WithAudio ? rec.AudioStatus : "录制";
                    string badge = rec.Fault.Length > 0 ? "写入失败" : $"{mic} {clock}";
                    ctx.DrawString(badge, _font, rec.Paused ? Hint : Color.Salmon, x + 3, top + 3 * step + (h - unit.Height) / 2);
                    ButtonAt(3, 4, 7, 12, rec.Paused ? rec.WithAudio ? "续录＋麦" : "继续录制" : "暂停录制",
                        ActionId.PauseRecord, rec.Paused ? Green : Slate);
                    ButtonAt(3, 7, 9, 12, "书签", ActionId.Bookmark, Blue, rec.Running);
                    ButtonAt(3, 9, 12, 12, "结束录制", ActionId.EndRecord, Red);
                }
                bool canStep = _cut >= 0 && _cut < _last;
                ButtonAt(1, 0, 1, 6, "−1", ActionId.Back, Slate, _cut > 0);
                ButtonAt(1, 1, 3, 6, "+1", ActionId.Next, Blue, canStep);
                ButtonAt(1, 3, 4, 6, "+3", ActionId.Three, Slate, canStep);
                ButtonAt(1, 4, 5, 6, "+5", ActionId.Five, Slate, canStep);
                ButtonAt(1, 5, 6, 6, "退出", ActionId.Exit, Slate);
                if (_tool is Tool.Long or Tool.Short)
                {
                    ButtonAt(2, 0, 2, 3, "按当前收盘价进场", ActionId.AtClose, _tool == Tool.Long ? Green : Red);
                    ButtonAt(2, 2, 3, 3, "取消", ActionId.Cancel, Slate);
                }
                else
                {
                    ButtonAt(2, 0, 1, 7, "做多", ActionId.Long, Green, _cut >= 0);
                    ButtonAt(2, 1, 2, 7, "做空", ActionId.Short, Red, _cut >= 0);
                    ButtonAt(2, 2, 3, 7, "撤单", ActionId.CancelPending, Slate, CanCancel);
                    ButtonAt(2, 3, 4, 7, "删除", ActionId.Delete, Slate, _selected != null);
                    ButtonAt(2, 4, 5, 7, "还原", ActionId.Undo, Slate, _undo != null);
                    ButtonAt(2, 5, 6, 7, "统计", ActionId.Statistics, Slate, _cut >= 0 && !busy);
                    ButtonAt(2, 6, 7, 7, "CSV", ActionId.Export, Slate, _cut >= 0 && !busy);
                }
            }
            var note = _tool switch
            {
                _ when _preview is { } p => BracketText(p, _session!.Tick),
                Tool.Pick => "点击最后一根已知 K 线，右键取消",
                Tool.Long => "模拟做多  ·  在图上点选入场价格",
                Tool.Short => "模拟做空  ·  在图上点选入场价格",
                _ when busy => "正在统计，按需核对冲突 K 线…",
                _ when rec is { Paused: true } => "暂停中 · 续录时按当前图表建立检查点",
                _ when rec is { Running: true, ImageError.Length: > 0 } && _selected == null => "主图留图失败，操作仍在记录 · 详见设置",
                _ when _message.Length > 0 => _message,
                _ when _followNotice.Length > 0 => _followNotice,
                _ when active => $"止盈 {ProfitTicks} 跳    ·    止损 {RiskTicks} 跳    ·    仅模拟",
                _ => "选起点后逐根推进    ·    未启用回放"
            };
            Label(rows - 1, note, width, Hint);
        }
        Volatile.Write(ref _view, new HitMap(area, panel, buttons, handles, bodies));
    }

    private static string BracketText(TrainingPlan plan, decimal tick)
    {
        var (reward, risk, ratio) = ReplayRules.Distances(plan, tick);
        return $"+{reward:0.##} / −{risk:0.##} ticks · {ratio:0.00}R";
    }
}
