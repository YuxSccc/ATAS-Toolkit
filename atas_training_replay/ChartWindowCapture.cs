using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using ATAS.Indicators;
using CrossInstrumentDrawings;
using OFT.Rendering.Context;
using SkiaSharp;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;
using Size = System.Drawing.Size;

namespace TrainingPlanExport;

// Only the chart that owns this indicator may supply the window and crop.
// The reviewer cannot pass in a window handle, pixel rectangle or executable path.
internal readonly record struct ChartWindow(nint Handle, int Dpi, Rectangle ScreenArea)
{
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    internal static ChartWindow Locate(IChart chart, Rectangle plot)
    {
        var core = NativeChartAccess.ResolveCore(chart);
        var parent = NativeChartAccess.Get(core, "ParentViewModel");
        var view = parent == null ? null : NativeChartAccess.Get(parent, "View");
        if (view == null || view.GetType().FullName != "OFT.Platform.Views.Charting.ChartView")
            throw new InvalidOperationException("未找到当前图表视图。");
        var field = view.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .SingleOrDefault(f => f.FieldType.FullName == "OFT.Rendering.Wpf.Control.RenderControl");
        if (field?.GetValue(view) is not FrameworkElement host || !host.Dispatcher.CheckAccess() ||
            !host.IsVisible || !host.IsLoaded || !host.IsArrangeValid ||
            Window.GetWindow(host) is not { IsVisible: true } window || window.WindowState == WindowState.Minimized ||
            NativeChartAccess.Get(host, "CanvasSize") is not Size canvas ||
            !new Rectangle(Point.Empty, canvas).Contains(plot))
            throw new InvalidOperationException("请保持专用图表可见，勿最小化或切换标签。");
        var handle = new WindowInteropHelper(window).Handle;
        var origin = host.PointToScreen(new System.Windows.Point(0, 0));
        var corner = host.PointToScreen(new System.Windows.Point(host.ActualWidth, host.ActualHeight));
        int dpi = checked((int)GetDpiForWindow(handle));
        if (handle == 0 || dpi <= 0 || Math.Abs(corner.X - origin.X - canvas.Width) > 2 ||
            Math.Abs(corner.Y - origin.Y - canvas.Height) > 2)
            throw new InvalidOperationException("图表尺寸或 DPI 不匹配，已跳过截图。");
        plot.Offset(checked((int)Math.Round(origin.X)), checked((int)Math.Round(origin.Y)));
        return new ChartWindow(handle, dpi, plot);
    }
}

internal readonly record struct FrameStamp(Point At, int Code)
{
    public static FrameStamp New(Point at) => new(at, Random.Shared.Next(1 << 22) * 4 + 1);

    // Opaque colors avoid dependence on chart theme or transparency settings.
    public void Paint(RenderContext context, Rectangle area)
    {
        for (int i = 0; i < 24; i++)
            context.FillRectangle((Code & (1 << i)) == 0 ? Color.FromArgb(95, 36, 50) : Color.FromArgb(21, 91, 82),
                new Rectangle(area.Left + At.X + 3 * i, area.Top + At.Y, 3, 4));
    }
}

internal static class ChartWindowCapture
{
    internal static string WorkerPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AtasTrainingReplay", "Capture", "1.3.0", "AtasChartFrame.exe");

    internal static async Task<CapturedFrame> ReadAsync(ChartWindow window, FrameStamp stamp, CancellationToken token,
        string? testWorker = null)
    {
        var path = testWorker ?? WorkerPath;
        var area = window.ScreenArea;
        if (window.Handle == 0 || area.Width < 80 || area.Height < 32 || (long)area.Width * area.Height > 24_000_000 ||
            !new Rectangle(Point.Empty, area.Size).Contains(new Rectangle(stamp.At, new Size(72, 4))))
            throw new InvalidOperationException("窗口或主图校验区域无效。");
        if (!File.Exists(path)) throw new FileNotFoundException("缺少本机窗口截图组件。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        ct.ThrowIfCancellationRequested();
        using var worker = new Process
        {
            StartInfo = new ProcessStartInfo(path)
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(path)!
            }
        };
        if (!worker.Start()) throw new IOException("无法启动窗口截图组件。");
        using var cancel = ct.Register(() =>
        {
            try { if (!worker.HasExited) worker.Kill(); } catch (Exception) { }
        });
        try
        {
            using (var writer = new BinaryWriter(worker.StandardInput.BaseStream))
            {
                writer.Write(window.Handle.ToInt64());
                writer.Write(Environment.ProcessId);
                writer.Write(window.Dpi);
                writer.Write(area.Left);
                writer.Write(area.Top);
                writer.Write(area.Right);
                writer.Write(area.Bottom);
                writer.Write(stamp.At.X);
                writer.Write(stamp.At.Y);
                writer.Write(stamp.Code);
                writer.Write(0); // native alignment
            }
            var output = worker.StandardOutput.BaseStream;
            var timestamp = new byte[8];
            try { await output.ReadExactlyAsync(timestamp, ct).ConfigureAwait(false); }
            catch (EndOfStreamException)
            {
                await worker.WaitForExitAsync(ct).ConfigureAwait(false);
                throw new IOException(worker.ExitCode switch
                {
                    2 => "截图组件未确认窗口归属。",
                    3 => "图窗已隐藏、移动或尺寸变化。",
                    4 => "当前 Windows 不支持窗口捕获。",
                    5 => "窗口超时，未收到画面。",
                    6 => "画面未匹配本次复盘标记，已丢弃。",
                    _ => $"窗口截图失败 ({worker.ExitCode}) {worker.StandardError.ReadToEnd().Trim()}"
                });
            }
            var bitmap = new SKBitmap(area.Width, area.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            try
            {
                int bytes = checked(bitmap.RowBytes * bitmap.Height);
                var chunk = new byte[Math.Min(bytes, 65536)];
                for (int offset = 0; offset < bytes; offset += chunk.Length)
                {
                    int n = Math.Min(bytes - offset, chunk.Length);
                    await output.ReadExactlyAsync(chunk.AsMemory(0, n), ct).ConfigureAwait(false);
                    Marshal.Copy(chunk, 0, bitmap.GetPixels() + offset, n);
                }
                await worker.WaitForExitAsync(ct).ConfigureAwait(false);
                if (worker.ExitCode != 0) throw new IOException("窗口图像传输未完成。");
                return new CapturedFrame(bitmap, "window_crop", BitConverter.ToInt64(timestamp));
            }
            catch { bitmap.Dispose(); throw; }
        }
        finally
        {
            if (!worker.HasExited) worker.Kill();
        }
    }
}
