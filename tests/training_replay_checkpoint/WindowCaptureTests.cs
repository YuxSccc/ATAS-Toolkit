using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using SkiaSharp;
using TrainingPlanExport;
using static Program;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;
using Color = System.Drawing.Color;

internal static class WindowCaptureTests
{
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint handle);

    // Synthetic content is outside the desktop. A one-DIP transparent edge keeps
    // the compositor active. No user applications or ATAS handles are inspected.
    public static async Task Verify(string worker, string output)
    {
        var stamp = FrameStamp.New(new Point(14, 22));
        var example = new Window
        {
            Title = "TrainingReplay offscreen fixture",
            Left = SystemParameters.VirtualScreenLeft - 759,
            Top = SystemParameters.VirtualScreenTop - 459,
            Width = 760, Height = 460, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowStyle = WindowStyle.None, AllowsTransparency = true, ResizeMode = ResizeMode.NoResize,
            Background = System.Windows.Media.Brushes.Transparent,
            IsHitTestVisible = false
        };
        try
        {
            var handle = new WindowInteropHelper(example).EnsureHandle();
            int dpi = (int)GetDpiForWindow(handle);
            double scale = dpi / 96d;
            var crop = new Rectangle(20, 35, 560, 342);
            using var raster = new Raster(new System.Drawing.Size(670, 406));
            var ctx = raster.Context;
            ctx.Clear(Color.Magenta);
            ctx.FillRectangle(Color.White, crop);
            ctx.FillRectangle(Color.Navy, new Rectangle(202, 128, 64, 45));
            ctx.FillRectangle(Color.Red, new Rectangle(440, 100, 80, 80));
            stamp.Paint(ctx, crop);
            var src = System.Windows.Media.Imaging.BitmapSource.Create(670, 406, dpi, dpi, PixelFormats.Pbgra32,
                null, raster.Pixels(), 670 * 4);
            example.Content = new System.Windows.Controls.Image
            {
                Source = src, Stretch = Stretch.None, HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top, SnapsToDevicePixels = true
            };
            example.Show();
            await Task.Delay(350);
            var origin = example.PointToScreen(new System.Windows.Point(0, 0));
            Check(example.Left + 670 / scale < SystemParameters.VirtualScreenLeft &&
                !example.IsActive, "fixture is off the desktop and inactive");
            var target = new ChartWindow(handle, dpi, new Rectangle((int)Math.Round(origin.X) + crop.X,
                (int)Math.Round(origin.Y) + crop.Y, crop.Width, crop.Height));
            Console.WriteLine($"Synthetic crop {target.ScreenArea}, DPI {scale}");
            using var frame = await Task.Run(() => ChartWindowCapture.ReadAsync(target, stamp, default, worker));
            Check(frame.Source == "window_crop" && frame.SystemRelativeTicks > 0, "WGC marked frame + display timestamp");
            frame.ValidatePlot(372, Rectangle.Empty);
            frame.MaskFuture(372, Color.White);
            frame.SavePng(output);
            using var decoded = SKBitmap.Decode(output);
            Check(decoded.Width == crop.Width && decoded.Height == crop.Height &&
                decoded.GetPixel(0, 0) == SKColors.White && decoded.GetPixel(200, 110) == SKColors.Navy &&
                decoded.GetPixel(450, 90) == SKColors.White, "WGC real crop, sibling panel excluded, future hidden");
            try
            {
                using var stale = await Task.Run(() => ChartWindowCapture.ReadAsync(target,
                    stamp with { Code = stamp.Code ^ 0xFFFF }, default, worker));
                throw new InvalidDataException("stale frame accepted");
            }
            catch (IOException error) when (error.Message.Contains("标记") || error.Message.Contains("超时"))
            { Check(true, "WGC mismatched frame rejected"); }

            var rec = new RecordingSession(Path.Combine(Path.GetDirectoryName(output)!, "window-test"),
                new { synthetic = true }, false);
            try
            {
                rec.Frame(() => throw new InvalidOperationException("transparent overlay"),
                    () => Task.Run(() => ChartWindowCapture.ReadAsync(target, stamp, default, worker)));
                for (int i = 0; i < 75 && rec.ImageError == ""; i++)
                {
                    if (Directory.Exists(rec.DirectoryPath) && Directory.EnumerateFiles(rec.DirectoryPath, "*.png").Any()) break;
                    await Task.Delay(100);
                }
            }
            finally { rec.Stop("fixture"); }
            await rec.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            var summary = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
                File.ReadAllText(Path.Combine(rec.DirectoryPath, "summary.json")));
            Check(rec.Fault == "" && rec.ImageError == "" && summary.GetProperty("frames").GetInt32() == 1 &&
                summary.GetProperty("frameErrors").GetInt32() == 0 &&
                File.ReadAllText(Path.Combine(rec.DirectoryPath, "events.jsonl")).Contains("window_crop"),
                "transparent render falls back to marked native window and commits to session");
        }
        finally { example.Close(); }
    }
}
