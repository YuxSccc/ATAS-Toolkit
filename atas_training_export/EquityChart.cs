using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace TrainingPlanExport;

/// <summary>Resolution-independent snapshot. The horizontal axis counts closed trades.</summary>
internal sealed class EquityChart : FrameworkElement
{
    private static readonly Typeface Numbers = new("Segoe UI");
    private static readonly Pen GridLine = new(ReportColors.Grid, 1);
    private static readonly Pen InitialLevel = new(ReportColors.Secondary, 1) { DashStyle = DashStyles.Dash };
    private readonly IReadOnlyList<EquityPoint> _points;
    private readonly double _minimum;
    private readonly double _maximum;

    public EquityChart(IReadOnlyList<EquityPoint> points)
    {
        _points = points;
        _minimum = (double)points.Min(p => p.Value);
        _maximum = (double)points.Max(p => p.Value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (ActualWidth < 160 || ActualHeight < 70) return;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        FormattedText Label(string text) => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            Numbers, 12, ReportColors.Secondary, dpi);
        var axisWidth = Label(_minimum.ToString("0.0000", CultureInfo.InvariantCulture)).Width;
        var plot = new Rect(Math.Max(58, axisWidth + 12), 12, ActualWidth - Math.Max(58, axisWidth + 12) - 22,
            ActualHeight - 42);
        var trades = _points[^1].Closed;
        if (trades == 0) return;

        double span = Math.Max(_maximum - _minimum, .001);
        double step = NiceStep(span / Math.Clamp(plot.Height / 46, 2, 6));
        double bottom = _minimum - span * .08;
        double top = _maximum + span * .08;
        double X(int n) => plot.Left + n * plot.Width / trades;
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

        var increment = (int)Math.Max(1, NiceStep(trades / Math.Max(2, plot.Width / 80)));
        for (int n = 0; n < trades; n += increment)
        {
            if (n > 0 && plot.Right - X(n) < 44) break;
            DrawCount(n);
        }
        DrawCount(trades);

        var path = new StreamGeometry();
        using (var g = path.Open())
        {
            g.BeginFigure(new Point(plot.Left, Y(1)), isFilled: true, isClosed: false);
            foreach (var point in _points.Skip(1))
                g.LineTo(new Point(X(point.Closed), Y((double)point.Value)), isStroked: true, isSmoothJoin: true);
            g.LineTo(new Point(plot.Right, Y(1)), isStroked: false, isSmoothJoin: false);
        }
        path.Freeze();
        var stroke = _points[^1].Value >= 1 ? ReportColors.Positive : ReportColors.Negative;
        var fill = new LinearGradientBrush(Color.FromArgb(70, stroke.Color.R, stroke.Color.G, stroke.Color.B),
            Color.FromArgb(6, stroke.Color.R, stroke.Color.G, stroke.Color.B), _points[^1].Value >= 1 ? 90 : 270);
        dc.DrawGeometry(fill, new Pen(stroke, 2.4) { LineJoin = PenLineJoin.Round }, path);
        var end = new Point(plot.Right, Y((double)_points[^1].Value));
        dc.DrawEllipse(stroke, new Pen(ReportColors.Panel, 1.5), end, 4.6, 4.6);

        void DrawCount(int count)
        {
            var label = Label(count.ToString(CultureInfo.InvariantCulture));
            var x = Math.Min(X(count) - label.Width / 2, ActualWidth - label.Width);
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
