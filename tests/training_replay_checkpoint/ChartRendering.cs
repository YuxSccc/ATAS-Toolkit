using System.Drawing;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;

// Controlled, illustrative footprint and axes. The mask, plans, handles, labels and
// bottom panel are painted by the real TrainingReplayIndicator.OnRender method.
internal sealed partial class ChartFixture
{
    private static readonly RenderFont Font = new("Microsoft YaHei", 10);
    private static readonly Color Ink = Color.FromArgb(37, 54, 73);
    private static readonly Color Grid = Color.FromArgb(219, 226, 233);
    private static readonly Color Buy = Color.FromArgb(30, 99, 171);
    private static readonly Color Sell = Color.FromArgb(180, 61, 58);
    private static readonly RenderPen Cursor = new(Color.FromArgb(105, 34, 47, 64), 1);
    private static readonly RenderPen BandLine = new(Color.FromArgb(75, 66, 217), 1);
    private static readonly RenderPen Outline = new(Ink, 1);

    public byte[] Paint()
    {
        Draw(_raster.Context);
        return _raster.Pixels();
    }
    public byte[] Png() => _raster.Png();
    public (long Length, int Direct, int RoundTrip) Commands(byte[] expected) => _raster.TryCommands(Draw, expected);

    private void Draw(RenderContext ctx)
    {
        var whole = new Rectangle(Point.Empty, Size);
        ctx.SetClip(whole);
        ctx.FillRectangle(Background, whole);
        ctx.FillRectangle(Ink, new Rectangle(0, 0, Size.Width, Plot.Top));
        ctx.DrawString("GC    /    M5       2025-10-01    北京时间   UTC+8", Font, Color.White, 16, 11);
        ctx.DrawString("离线测试     ·     历史逐笔合成足迹", Font, Color.FromArgb(181, 210, 234), 1185, 11);
        for (int tick = TopTick - TopTick % 20; Y(tick) <= Plot.Bottom; tick -= 20)
        {
            if (Y(tick) < Plot.Top + 10) continue;
            ctx.FillRectangle(Grid, new Rectangle(0, Y(tick), Plot.Width, 1));
            ctx.DrawString($"{tick / 10m:F1}", Font, Ink, Plot.Right + 16, Y(tick) - 9);
        }
        for (int i = 0; i <= View.LastVisibleBarNumber; i++)
        {
            if (X(i) < 25 || X(i) > Plot.Right - 25) continue;
            ctx.DrawString(_bars[i].OpenUtc.AddHours(8).ToString("HH:mm"), Font, Ink, X(i) - 19, Plot.Bottom + 12);
        }

        ctx.SetClip(Plot);
        // Draw the entire loaded range, including future bars. The real indicator must mask them.
        for (int i = Math.Max(0, Index(Plot.Left)); i <= View.LastVisibleBarNumber; i++)
        {
            var bar = _bars[i];
            int center = X(i), half = Stride / 2 - 6;
            int top = Y(bar.High), bottom = Y(bar.Low);
            int body = Y(Math.Max(bar.Open, bar.Close));
            var color = bar.Close >= bar.Open ? Buy : Sell;
            ctx.FillRectangle(Color.FromArgb(22, color), new Rectangle(center - half, top, half * 2, bottom - top + 1));
            ctx.FillRectangle(color, new Rectangle(center - half, body, 5, Math.Abs(Y(bar.Open) - Y(bar.Close)) + 1));
            int max = bar.Levels.Values.Max(l => Math.Max(l.Bid, l.Ask));
            int poc = bar.Levels.MaxBy(l => l.Value.Bid + l.Value.Ask).Key;
            foreach (var (tick, row) in bar.Levels)
            {
                int y = Y(tick);
                int w = Math.Max(1, (half - 7) * row.Bid / max);
                if (row.Bid > 0) ctx.FillRectangle(Sell, new Rectangle(center - w - 1, y, w, PixelsPerTick - 1));
                w = Math.Max(1, (half - 7) * row.Ask / max);
                if (row.Ask > 0) ctx.FillRectangle(Buy, new Rectangle(center + 1, y, w, PixelsPerTick - 1));
            }
            ctx.DrawRectangle(Outline, new Rectangle(center - half, Y(poc) - 1, 2 * half, PixelsPerTick + 1));
            ctx.DrawString(bar.Volume.ToString(), Font, Ink, center - 17, top - 25);
        }

        RenderIndicator(ctx);
        ctx.SetClip(Plot);
        if (Zone is { } zone)
        {
            int x = X(BarAt(zone._firstTime)), end = zone.ExtendRight ? Plot.Right - 1 : X(BarAt(zone._secondTime));
            int y1 = Y((int)(zone.TrueFirstPrice * 10)), y2 = Y((int)(zone.TrueSecondPrice * 10));
            var box = Rectangle.FromLTRB(x, Math.Min(y1, y2), end, Math.Max(y1, y2));
            ctx.FillRectangle(Color.FromArgb(48, BandLine.Color), box);
            ctx.DrawRectangle(BandLine, box);
        }
        ctx.SetClip(whole);
        var focus = PointedAt();
        if (focus.BarOpenUtc is { } utc && focus.Price is { } price)
        {
            ctx.DrawLine(Cursor, _pointer.X, Plot.Top, _pointer.X, Plot.Bottom);
            ctx.DrawLine(Cursor, Plot.Left, _pointer.Y, Plot.Right, _pointer.Y);
            ctx.FillRectangle(Ink, new Rectangle(Plot.Right, _pointer.Y - 13, 96, 26));
            ctx.DrawString($"{price:F1}", Font, Color.White, Plot.Right + 16, _pointer.Y - 10);
            ctx.FillRectangle(Ink, new Rectangle(_pointer.X - 33, Plot.Bottom + 5, 66, 31));
            ctx.DrawString(utc.AddHours(8).ToString("HH:mm"), Font, Color.White, _pointer.X - 19, Plot.Bottom + 11);
        }
        ctx.FillRectangle(Ink, new Rectangle(_pointer.X - 4, _pointer.Y - 4, 9, 9));
        ctx.FillRectangle(Color.White, new Rectangle(_pointer.X - 2, _pointer.Y - 2, 5, 5));
    }
}
