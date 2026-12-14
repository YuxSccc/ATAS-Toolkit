using System.Drawing;
using System.IO;
using System.Text.Json;
using CrossInstrumentDrawings;
using OFT.Platform.DrawingObjects;
using OFT.Rendering.Tools;
using static Program;

// Only synthetic, completed drawings, with time anchors supplied in UTC by this fixture.
// There is no attempt to instantiate a saved indicator type or to edit a running chart.
internal sealed record Mark(string Id, string Kind, DateTime? Start, decimal? First,
    DateTime? End, decimal? Second, bool Left, bool Right, bool Visible, int Argb, int Width)
{
    private static int Rgb(System.Windows.Media.Color c) => Color.FromArgb(255, c.R, c.G, c.B).ToArgb();
    private static DateTime Anchor(DateTime t) => DateTime.SpecifyKind(t, DateTimeKind.Utc);

    public static Mark? Read(DrawingObject d)
    {
        if (!d.IsCompleted || string.IsNullOrEmpty(d.Id)) return null;
        return d switch
        {
            RectangleObj r => new(r.Id, "Rectangle", Anchor(r._firstTime), r.TrueFirstPrice, Anchor(r._secondTime),
                r.TrueSecondPrice, r.ExtendLeft, r.ExtendRight, r.Visible, Rgb(r.Color), r.Width),
            TrendLine t => new(t.Id, "Trend", Anchor(t._firstTime), t.TrueFirstPrice, Anchor(t._secondTime),
                t.TrueSecondPrice, t.LineRenderType == TrendLine.LineType.ExtendedLine,
                t.LineRenderType != TrendLine.LineType.TrendLine || t.Ray, t.Visible, Rgb(t.Color), t.Width),
            HorizontalRay h => new(h.Id, "HorizontalRay", Anchor(h._firstTime), h.TruePrice, null, null,
                false, true, h.Visible, Rgb(h.Color), h.Width),
            HLine h when d.GetType() == typeof(HLine) => new(h.Id, "Horizontal", null, h.TruePrice, null, null,
                true, true, h.Visible, Rgb(h.Color), h.Width),
            VerticalLine v when d.GetType() == typeof(VerticalLine) => new(v.Id, "Vertical", Anchor(v._time), null, null, null,
                false, false, v.Visible, Rgb(v.Color), v.Width),
            _ => null
        };
    }

    public static Mark[] ReadStable(IEnumerable<DrawingObject> objects) =>
        objects.Select(o => Read(o) ?? throw new InvalidDataException("Incomplete or unsupported drawing")).ToArray();
}

internal sealed partial class ChartFixture
{
    public byte[] PaintMarks(IEnumerable<Mark> marks)
    {
        var ctx = _raster.Context;
        Draw(ctx);
        ctx.SetClip(Plot);
        foreach (var m in marks.Where(m => m.Visible))
        {
            var color = Color.FromArgb(m.Argb);
            var pen = new RenderPen(color, Math.Clamp(m.Width, 1, 5));
            int x = m.Start.HasValue ? X(BarAt(m.Start.Value)) : Plot.Left;
            int y = m.First.HasValue ? Y((int)(m.First.Value * 10)) : Plot.Top;
            int x2 = m.End.HasValue ? X(BarAt(m.End.Value)) : Plot.Right - 1;
            int y2 = m.Second.HasValue ? Y((int)(m.Second.Value * 10)) : Plot.Bottom - 1;
            switch (m.Kind)
            {
                case "Rectangle":
                    var rect = Rectangle.FromLTRB(m.Left ? Plot.Left : Math.Min(x, x2), Math.Min(y, y2),
                        m.Right ? Plot.Right - 1 : Math.Max(x, x2), Math.Max(y, y2));
                    ctx.FillRectangle(Color.FromArgb(42, color), rect);
                    ctx.DrawRectangle(pen, rect);
                    break;
                case "Trend":
                    var extent = m.Left ? LineExtent.Infinite : m.Right ? LineExtent.Ray : LineExtent.Segment;
                    if (TimeProjection.ClipLine(x, y, x2, y2, Plot, extent, out var a, out var b))
                        ctx.DrawLine(pen, (int)a.X, (int)a.Y, (int)b.X, (int)b.Y);
                    break;
                case "HorizontalRay":
                case "Horizontal": ctx.DrawLine(pen, x, y, Plot.Right - 1, y); break;
                case "Vertical": ctx.DrawLine(pen, x, Plot.Top, x, Plot.Bottom - 1); break;
                default: throw new InvalidDataException(m.Kind);
            }
        }
        return _raster.Pixels();
    }
}

internal static class AnnotationAudit
{
    public static void Run(Bar[] bars, State state, string output)
    {
        var zone = ChartFixture.RectangleFor(new("existing-area", bars[6].OpenUtc, 3915.5m, bars[9].OpenUtc, 3915m, true));
        zone.Color = System.Windows.Media.Colors.RoyalBlue;
        var trend = SnapshotAudit.MakeTrend(bars, 1);
        trend.Color = System.Windows.Media.Colors.DarkCyan;
        trend.Width = 2;
        var h = new HLine { Id = "h1", TruePrice = 3911, IsUnderCursor = false, Visible = true };
        var v = new VerticalLine { Id = "v1", _time = bars[7].OpenUtc, IsUnderCursor = false, Visible = true };
        var r = new HorizontalRay { Id = "r1", _firstTime = bars[9].OpenUtc, TruePrice = 3918, IsUnderCursor = false, Visible = true };
        var native = new List<DrawingObject> { zone, trend, h, v };
        using var chart = new ChartFixture(bars);
        chart.Restore(state);
        var originals = new List<(byte[] Bytes, byte[] Frame, string Name)>();
        void Save(string name)
        {
            var marks = Mark.ReadStable(native);
            Check(marks.Select(m => m.Id).Distinct().Count() == marks.Length, $"unique IDs at {name}");
            var payload = JsonSerializer.SerializeToUtf8Bytes(marks);
            var pixels = chart.PaintMarks(marks);
            originals.Add((payload, pixels, name));
            File.WriteAllBytes(Path.Combine(output, name + ".json"), payload);
            File.WriteAllBytes(Path.Combine(output, name + ".png"), chart.Png());
        }

        Save("initial");
        native.Add(r);
        Save("added");
        trend._secondTime = bars[10].OpenUtc;
        trend.TrueSecondPrice = 3916.3m;
        trend.LineRenderType = TrendLine.LineType.TrendLine;
        trend.Ray = false;
        zone.TrueFirstPrice += 1m;
        zone.TrueSecondPrice += 1m;
        h.TruePrice += 1.5m;
        v._time = bars[8].OpenUtc;
        r.TruePrice -= 0.5m;
        Save("moved");
        trend.Visible = false;
        Save("hidden");
        trend.Visible = true;
        trend.IsUnderCursor = true;
        Check(Mark.Read(trend) == null, "incomplete object must not replace a valid baseline");
        trend.IsUnderCursor = false;
        native.Clear();
        Save("deleted");

        using var restored = new ChartFixture(bars);
        restored.Restore(state);
        foreach (var (bytes, frame, name) in originals.AsEnumerable().Reverse())
        {
            var saved = JsonSerializer.Deserialize<Mark[]>(File.ReadAllBytes(Path.Combine(output, name + ".json")))!;
            Check(bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(saved))
                && Raster.DifferentPixels(frame, restored.PaintMarks(saved)) == 0,
                $"historical geometry + pixels match {name} after deleting the live test objects");
            foreach (var visible in saved.Where(m => m.Visible))
                if (Raster.DifferentPixels(frame, restored.PaintMarks(saved.Where(m => m.Id != visible.Id))) == 0)
                    throw new InvalidDataException("Missing visual contribution " + visible.Id);
        }
        var first = JsonSerializer.Deserialize<Mark[]>(originals[0].Bytes)!;
        var moved = JsonSerializer.Deserialize<Mark[]>(originals[2].Bytes)!;
        Check(first[0].Right && first[0].First == 3915.5m && moved[0].First == 3916.5m &&
              first[1].Right && !moved[1].Right && first[1].End == bars[9].OpenUtc && moved[1].End == bars[10].OpenUtc &&
              first[1].Second == 3915.1m && moved[1].Second == 3916.3m &&
              first.All(m => moved.Any(later => later.Id == m.Id && m != later)),
            "pre-existing geometry, changed anchors and ray mode survive independent reads");
    }
}
