using System.Drawing;
using System.IO;
using OFT.Rendering;
using OFT.Rendering.Context;
using OFT.Rendering.Context.CommandBufferRenderContext;
using OFT.Rendering.Tools;
using SkiaSharp;
using TrainingPlanExport;
using static Program;

// Only in-memory, synthetic CPU charts. No screen, process, broker or desktop hooks.
internal static class RecordingFrameTests
{
    public static void Run()
    {
        var size = new Size(620, 380);
        var region = new Rectangle(16, 16, 583, 343);
        var temp = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "proof", "frames")).FullName;
        var path = Path.Combine(temp, $"test-{Guid.NewGuid():N}.png");
        var text = new RenderFont("Microsoft YaHei", 10);
        var pen = new RenderPen(Color.DarkGreen, 2);
        var bg = Color.FromArgb(239, 244, 250);
        void Paint(RenderContext context)
        {
            context.SetClip(new Rectangle(Point.Empty, size));
            context.FillRectangle(Color.Magenta, new Rectangle(Point.Empty, size));
            context.FillRectangle(bg, region);
            context.DrawString("GC · 16:35    止损 20 ticks", text, Color.Navy, 22, 31);
            context.DrawLine(pen, 55, 145, 555, 70);
            context.FillRectangle(Color.Red, new Rectangle(385, 255, 49, 38));
            context.FillRectangle(bg, Rectangle.FromLTRB(300, region.Top, region.Right, region.Bottom));
            context.DrawString("模拟多 · 0.70R", text, Color.DarkCyan, 320, 160);
        }

        static bool Rejected(Action action)
        {
            try { action(); return false; }
            catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException) { return true; }
        }

        byte[] Encode(CapturedFrame frame)
        {
            try
            {
                Task.Run(() => frame.SavePng(path)).GetAwaiter().GetResult();
                using var decoded = SKBitmap.Decode(path) ?? throw new InvalidDataException("PNG decoding failed");
                Check(decoded.Width == region.Width && decoded.Height == region.Height &&
                    decoded.GetPixel(0, 0) == new SKColor(bg.R, bg.G, bg.B) &&
                    decoded.GetPixel(380, 250) == new SKColor(bg.R, bg.G, bg.B), "capture respects crop and masks future bars");
                return decoded.Bytes;
            }
            finally { File.Delete(path); }
        }

        CapturedFrame copied;
        var blank = new SKBitmap(620, 380);
        using (var empty = new CapturedFrame(blank, "test"))
        {
            blank.Erase(SKColors.Black);
            Check(Rejected(() => empty.ValidatePlot(520, Rectangle.Empty)), "opaque black chart refused");
            blank.Erase(SKColors.Transparent);
            Check(Rejected(() => empty.ValidatePlot(520, Rectangle.Empty)), "transparent chart refused");
        }
        var annotated = new SKBitmap(120, 100);
        using (var captured = new CapturedFrame(annotated, "test"))
        {
            annotated.Erase(SKColors.White);
            captured.Annotate(new ReviewMarks([
                new ReviewMark(10, 50, 50, 80, 20, false, false, "TP"),
                new ReviewMark(70, 110, 50, 20, 80, false, false, "SL")], null));
            var green = annotated.GetPixel(20, 35);
            var red = annotated.GetPixel(80, 35);
            Check(green.Green > green.Red && red.Red > red.Green &&
                annotated.GetPixel(20, 65) == SKColors.White && annotated.GetPixel(80, 65) == SKColors.White,
                "recaptured long TP and short SL retain only their realized side");
        }
        using (var source = new Raster(size))
        {
            Paint(source.Context);
            copied = RecordingFrame.Capture(source.Context, region);
            Check(copied.Source == "skia_pixels", "direct chart copy");
            source.Context.FillRectangle(Color.Lime, region);
            Check(Rejected(() => RecordingFrame.Capture(source.Context, new Rectangle(-1, 0, 20, 30)).Dispose()),
                "out-of-chart request refused");
            source.Context.SetClip(new Rectangle(0, 0, 20, 20));
            Check(Rejected(() => RecordingFrame.Capture(source.Context, region).Dispose()), "partial chart refused");
        }
        byte[] expected;
        using (copied) expected = Encode(copied);
        using var raw = new Raster(size);
        Paint(raw.Context);
        var normal = raw.Pixels();
        var result = raw.TryCommands(context =>
        {
            Paint(context);
            using var preview = RecordingFrame.Capture(context, region);
            Check(preview.Source == "command_preview" && Raster.DifferentPixels(expected, Encode(preview)) == 0,
                "read-only command preview retains glyphs and matches direct chart copy");
        }, normal);
        Check(result.Direct == 0, "ATAS can still render the original queue unchanged after preview");

        // A complete layout in the current command batch can be mirrored without touching
        // the host cache. The layout contents must be present, not just a transparent layer.
        var settings = Fake.Make<IRenderContextSettings>((m, _) => m.Name == "get_EngineName"
            ? "layout-test" : Fake.Default(m.ReturnType));
        var target = new CommandBufferSurface((dimensions, surface) => new(dimensions, surface, settings));
        using (var context = new CommandBufferRenderContext(size, target, settings))
        {
            Paint(context);
            var layer = new DrawingLayout();
            layer.SetSizeAndCheckIsNeedToRedraw(context, 40, 40);
            var local = layer.BeginRender(context);
            local.FillRectangle(Color.Blue, new Rectangle(0, 0, 40, 40));
            layer.EndRender(local);
            context.DrawLayout(layer, new Point(100, 100));
            using var preview = RecordingFrame.Capture(context, region);
            var pixels = Encode(preview);
            var index = ((110 - region.Y) * region.Width + (110 - region.X)) * 4;
            Check(pixels[index] == 255 && pixels[index + 1] == 0 && pixels[index + 2] == 0,
                "complete nested drawing layer preserved");
        }

        // Native connector badges use a DrawingBitmapImage. A test bitmap supplies its
        // own content, without accessing any account, connector or live chart.
        using (var context = new CommandBufferRenderContext(size, target, settings))
        {
            Paint(context);
            var constructor = typeof(DrawingBitmapImage).GetConstructors().Single();
            var bitmapType = constructor.GetParameters()[0].ParameterType;
            using var bmp = (IDisposable)Activator.CreateInstance(bitmapType, 8, 8)!;
            bitmapType.GetMethod("SetPixel")!.Invoke(bmp, [2, 2, Color.Blue]);
            using var icon = (DrawingBitmapImage)constructor.Invoke([bmp]);
            typeof(RenderContext).GetMethod("DrawStaticImage", [typeof(IBitmapImage), typeof(Rectangle)])!
                .Invoke(context, [icon, new Rectangle(100, 100, 8, 8)]);
            using var preview = RecordingFrame.Capture(context, region);
            var pixels = Encode(preview);
            var index = ((102 - region.Y) * region.Width + (102 - region.X)) * 4;
            Check(pixels[index] == 255 && pixels[index + 1] == 0 && pixels[index + 2] == 0,
                "in-memory ATAS bitmap badge is preserved");
        }

        // No layout cache was supplied for this reference. The test must not invent or expose pixels.
        using (var context = new CommandBufferRenderContext(size, target, settings))
        {
            Paint(context);
            context.DrawLayout(new DrawingLayout(), new Point(10, 10));
            Check(Rejected(() => RecordingFrame.Capture(context, region).Dispose()),
                "missing cached layer is reported instead of saving a partial frame");
        }

        var bars = Enumerable.Range(0, 24).Select(i => new Bar(
            new DateTime(2025, 10, 1, 7, 30, 0, DateTimeKind.Utc).AddMinutes(i * 5),
            39110 + i, 39144 + i, 39108 + i, 39139 + i, 45,
            new Dictionary<int, (int, int)> { [39115 + i] = (18, 6), [39130 + i] = (7, 14) })).ToArray();
        using var chart = new ChartFixture(bars);
        var plan = new TrainingPlan("synthetic", true, bars[11].OpenUtc, bars[15].OpenUtc,
            3916m, 3910.5m, 3918.5m, true, true);
        chart.Restore(new State(72, bars[18].OpenUtc, 10, 39250, 3, 612, 335,
            null, bars[12].OpenUtc, [plan], plan.Id, ReplayUndo.Empty, null, null, "Normal", false, "测试截图"));
        chart.VerifyFrameCapture(temp);
    }
}

internal sealed partial class ChartFixture
{
    public void VerifyFrameCapture(string directory)
    {
        var normal = Paint();
        var temp = Path.Combine(directory, $"chart-{Guid.NewGuid():N}.png");
        try
        {
            var result = _raster.TryCommands(ctx =>
            {
                Draw(ctx);
                using var frame = RecordingFrame.Capture(ctx, Plot);
                frame.SavePng(temp);
            }, normal);
            Check(result.Direct == 0, "training indicator receives untouched original draw commands");
            using var png = SKBitmap.Decode(temp) ?? throw new InvalidDataException("No training chart image");
            Check(png.Width == Plot.Width && png.Height == Plot.Height, "capture contains only the requested ATAS plot");
            for (int y = 0; y < Plot.Height; y++)
            {
                var original = normal.AsSpan(4 * ((Plot.Y + y) * Size.Width + Plot.X), 4 * Plot.Width);
                var captured = png.GetPixelSpan().Slice(y * png.RowBytes, 4 * Plot.Width);
                if (!original.SequenceEqual(captured)) throw new InvalidDataException($"Training chart differs at row {y}");
            }
            Console.WriteLine("PASS training panel, labels, bracket and mask match offscreen source pixel for pixel");
        }
        finally { File.Delete(temp); }
    }
}
