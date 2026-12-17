using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace TrainingPlanExport;

/// <summary>Both axes project the same grouped settlements. Only trading time carries flat intervals.</summary>
internal sealed class EquityChart : FrameworkElement
{
    private static readonly Typeface Numbers = new("Segoe UI");
    private static readonly Pen GridLine = new(ReportColors.Grid, 1);
    private static readonly Pen InitialLevel = new(ReportColors.Secondary, 1) { DashStyle = DashStyles.Dash };
    private readonly IReadOnlyList<EquityPoint> _points;
    private readonly double _minimum;
    private readonly double _maximum;
    private static readonly Pen Flat = new(ReportColors.Curve, 1.8);
    private static readonly Pen Gain = new(ReportColors.Positive, 2.2);
    private static readonly Pen Loss = new(ReportColors.Negative, 2.2);
    private Rect _plot;
    private int _hover = -1;
    public bool ByTime { get; private set; } = true;

    public EquityChart(IReadOnlyList<EquityPoint> points)
    {
        _points = points;
        _minimum = (double)points.Min(p => p.Value);
        _maximum = (double)points.Max(p => p.Value);
    }

    public void SetAxis(bool time)
    {
        ByTime = time;
        _hover = -1;
        InvalidateVisual();
    }

    internal double Fraction(int index)
    {
        if (index == 0) return 0;
        if (!ByTime) return (double)_points[index].Closed / _points[^1].Closed;
        long span = (_points[^1].Utc - _points[0].Utc).Ticks;
        return span <= 0 ? 1 : (double)(_points[index].Utc - _points[0].Utc).Ticks / span;
    }

    internal int Nearest(double fraction)
    {
        int lo = 1, hi = _points.Count - 1;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (Fraction(mid) < fraction) lo = mid + 1;
            else hi = mid;
        }
        return lo > 1 && fraction - Fraction(lo - 1) < Fraction(lo) - fraction ? lo - 1 : lo;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var at = e.GetPosition(this);
        int index = _points.Count > 1 && _plot.Width > 0 && _plot.Contains(at)
            ? Nearest((at.X - _plot.Left) / _plot.Width) : -1;
        if (index == _hover) return;
        _hover = index;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        _plot = Rect.Empty;
        if (ActualWidth < 160 || ActualHeight < 70) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        FormattedText Label(string text) => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            Numbers, 12, ReportColors.Secondary, dpi);
        var axisWidth = Math.Max(Label(_minimum.ToString("0.00000", CultureInfo.InvariantCulture)).Width,
            Label(_maximum.ToString("0.00000", CultureInfo.InvariantCulture)).Width);
        var plot = _plot = new Rect(Math.Max(58, axisWidth + 12), 12, ActualWidth - Math.Max(58, axisWidth + 12) - 12,
            ActualHeight - 42);
        var trades = _points[^1].Closed;
        if (trades == 0) return;

        double span = Math.Max(_maximum - _minimum, .001);
        double step = NiceStep(span / Math.Clamp(plot.Height / 46, 2, 6));
        double bottom = _minimum - span * .08;
        double top = _maximum + span * .08;
        double X(int index) => plot.Left + Fraction(index) * plot.Width;
        double Y(double value) => plot.Top + (top - value) / (top - bottom) * plot.Height;
        int precision = Math.Clamp((int)Math.Ceiling(-Math.Log10(step)), 3, 6);
        int first = (int)Math.Ceiling((bottom - 1) / step);
        int last = (int)Math.Floor((top - 1) / step);
        for (int index = first; index <= last; index++)
        {
            double value = 1 + index * step;
            double y = Y(value);
            var label = Label(value.ToString("F" + precision, CultureInfo.InvariantCulture));
            dc.DrawLine(index == 0 ? InitialLevel : GridLine, new Point(plot.Left, y), new Point(plot.Right, y));
            dc.DrawText(label, new Point(plot.Left - label.Width - 12, y - label.Height / 2));
        }

        if (ByTime)
        {
            var from = _points[0].Utc.AddHours(TrainingTime.OffsetHours);
            var to = _points[^1].Utc.AddHours(TrainingTime.OffsetHours);
            var duration = to - from;
            string format = from.Year != to.Year ? "yy-MM-dd HH:mm" :
                from.Date != to.Date ? "MM-dd HH:mm" : duration.TotalMinutes < 5 ? "HH:mm:ss" : "HH:mm";
            string Stamp(DateTime time) => time.ToString(format, CultureInfo.InvariantCulture);
            var startLabel = Label(Stamp(from));
            var endLabel = Label(Stamp(to));
            if (duration.Ticks > 0 && plot.Width > startLabel.Width + endLabel.Width + 16)
            {
                dc.DrawText(startLabel, new Point(plot.Left, plot.Bottom + 9));
                double seconds = duration.TotalSeconds;
                double desired = seconds / Math.Max(1, plot.Width / (startLabel.Width + 32));
                int[] steps = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 14400, 21600, 43200, 86400];
                var stride = steps.FirstOrDefault(s => s >= desired, (int)NiceStep(Math.Max(1, desired / 86400)) * 86400);
                var mark = from.Date.AddSeconds((Math.Floor(from.TimeOfDay.TotalSeconds / stride) + 1) * stride);
                double right = plot.Left + startLabel.Width;
                for (; mark < to; mark = mark.AddSeconds(stride))
                {
                    double x = plot.Left + (mark - from).TotalSeconds / seconds * plot.Width;
                    var label = Label(Stamp(mark));
                    if (x - label.Width / 2 < right + 12 || x + label.Width / 2 > plot.Right - endLabel.Width - 12) continue;
                    dc.DrawText(label, new Point(x - label.Width / 2, plot.Bottom + 9));
                    right = x + label.Width / 2;
                }
            }
            dc.DrawText(endLabel, new Point(plot.Right - endLabel.Width, plot.Bottom + 9));
        }
        else
        {
            var increment = (int)Math.Max(1, NiceStep(trades / Math.Max(2, plot.Width / 80)));
            for (int n = 0; n < trades; n += increment)
            {
                if (n > 0 && plot.Width * (trades - n) / trades < 44) break;
                DrawCount(n);
            }
            DrawCount(trades);
        }

        var lastPoint = new Point(plot.Left, Y(1));
        for (int i = 1; i < _points.Count; i++)
        {
            var p = _points[i];
            var position = new Point(X(i), Y((double)p.Value));
            if (ByTime)
            {
                var corner = new Point(position.X, lastPoint.Y);
                dc.DrawLine(Flat, lastPoint, corner);
                lastPoint = corner;
            }
            dc.DrawLine(p.ChangeR > 0 ? Gain : p.ChangeR < 0 ? Loss : Flat, lastPoint, position);
            lastPoint = position;
        }
        dc.DrawEllipse(ReportColors.Curve, new Pen(ReportColors.Panel, 1.5), lastPoint, 4, 4);

        if (_hover > 0)
        {
            var p = _points[_hover];
            var x = X(_hover);
            var y = Y((double)p.Value);
            var at = p.Utc.AddHours(TrainingTime.OffsetHours);
            var detail = Label($"{at:MM-dd HH:mm:ss}   ·   {p.Closed - _points[_hover - 1].Closed} 笔平仓   " +
                $"{p.ChangeR:+0.00;-0.00;0.00}R   ·   净值 {p.Value:F4}");
            detail.SetForegroundBrush(ReportColors.Text);
            var width = detail.Width + 20;
            var left = Math.Clamp(x - width / 2, 0, Math.Max(0, ActualWidth - width));
            var yBox = y > plot.Top + plot.Height / 2 ? plot.Top : plot.Bottom - detail.Height - 10;
            dc.DrawLine(InitialLevel, new Point(x, plot.Top), new Point(x, plot.Bottom));
            dc.DrawEllipse(ReportColors.Text, new Pen(ReportColors.Panel, 1.5), new Point(x, y), 4, 4);
            dc.DrawRoundedRectangle(ReportColors.Background, GridLine, new Rect(left, yBox, width, detail.Height + 10), 4, 4);
            dc.DrawText(detail, new Point(left + 10, yBox + 5));
        }

        void DrawCount(int count)
        {
            var label = Label(count.ToString(CultureInfo.InvariantCulture));
            var x = Math.Min(plot.Left + plot.Width * count / trades - label.Width / 2, ActualWidth - label.Width);
            dc.DrawText(label, new Point(x, plot.Bottom + 9));
        }
    }

    private static double NiceStep(double value)
    {
        double scale = Math.Pow(10, Math.Floor(Math.Log10(value)));
        double fraction = value / scale;
        return scale * (fraction <= 1 ? 1 : fraction <= 2 ? 2 : fraction <= 5 ? 5 : 10);
    }
}
