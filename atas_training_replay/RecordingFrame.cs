using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using OFT.Rendering;
using OFT.Rendering.Context;
using OFT.Rendering.Control;
using OFT.Rendering.Heatmap;
using OFT.Rendering.Skia;
using SkiaSharp;
using Commands = OFT.Rendering.Context.CommandBufferRenderContext.CommandBufferRenderContext;

namespace TrainingPlanExport;

// Owns CPU pixels only. The GPU canvas, command lists and chart objects never escape OnRender.
internal sealed class CapturedFrame(SKBitmap pixels, string source, long? systemRelativeTicks = null) : IDisposable
{
    public string Source { get; } = source;
    public long? SystemRelativeTicks { get; } = systemRelativeTicks;
    public object? Context { get; set; }
    public int Width { get; } = pixels.Width;
    public int Height { get; } = pixels.Height;

    // The stamp alone proves freshness, not the presence of a price chart.
    // Ignore the replay panel, status strip and anything behind the mask.
    internal void ValidatePlot(int maskX, Rectangle panel)
    {
        int visible = Math.Min(Width, maskX);
        var bytes = pixels.GetPixelSpan();
        int n = 0, transparent = 0, contrast = 0;
        for (int y = Math.Min(64, Height / 8); y < Height - 4; y += 3)
        {
            int prev = -1;
            for (int x = 1; x < visible - 1; x += 3)
            {
                if (panel.Contains(x, y)) { prev = -1; continue; }
                int i = y * pixels.RowBytes + x * 4;
                n++;
                if (bytes[i + 3] < 250) ++transparent;
                int light = bytes[i] + bytes[i + 1] * 2 + bytes[i + 2];
                if (prev >= 0 && Math.Abs(light - prev) > 60) ++contrast;
                prev = light;
            }
        }
        if (n == 0 || transparent * 20 > n || contrast < 8)
            throw new InvalidOperationException("未检测到可用的主图内容，已丢弃空白或透明画面。");
    }

    internal byte[] Encode()
    {
        using var stream = new MemoryStream();
        if (!pixels.Encode(stream, SKEncodedImageFormat.Png, 100))
            throw new IOException("无法编码图表 PNG。");
        return stream.ToArray();
    }

    // Never export later chart layers to the right of a historical cut.
    internal void MaskFuture(int? x, Color background)
    {
        if (x == null || x >= Width) return;
        using var canvas = new SKCanvas(pixels);
        canvas.ClipRect(new SKRect(Math.Max(0, x.Value), 0, Width, Height));
        canvas.Clear(new SKColor(background.R, background.G, background.B));
    }

    internal void Annotate(ReviewMarks marks)
    {
        using var canvas = new SKCanvas(pixels);
        using var paint = new SKPaint { IsAntialias = true };
        foreach (var order in marks.Orders)
        {
            var gray = new SKColor(134, 145, 153);
            void Band(int exit, SKColor color)
            {
                if (order.Cancelled) color = gray;
                paint.Color = color.WithAlpha((byte)(order.Cancelled ? 8 : order.Selected ? 46 : 23));
                canvas.DrawRect(new SKRect(order.X, Math.Min(order.Entry, exit),
                    order.End, Math.Max(order.Entry, exit)), paint);
                paint.Color = color;
                paint.StrokeWidth = order.Selected ? 2 : 1;
                canvas.DrawLine(order.X, exit, order.End, exit, paint);
            }
            if (order.ResultSide != "SL") Band(order.Target, new SKColor(22, 156, 129));
            if (order.ResultSide != "TP") Band(order.Stop, new SKColor(207, 86, 77));
            paint.Color = order.Cancelled ? gray : new SKColor(64, 137, 194);
            paint.StrokeWidth = 2;
            canvas.DrawLine(order.X, order.Entry, order.End, order.Entry, paint);
        }
        if (marks.Pointer is { } p)
        {
            paint.Color = new SKColor(230, 129, 24);
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = 2;
            canvas.DrawCircle(p.X, p.Y, 6, paint);
        }
    }

    public void SavePng(string path)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                if (!pixels.Encode(stream, SKEncodedImageFormat.Png, 100))
                    throw new IOException("无法编码图表 PNG。");
            File.Move(temp, path);
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { }
        }
    }

    public void Dispose() => pixels.Dispose();
}

internal static class RecordingFrame
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const long MaxPixels = 24_000_000;

    // The caller supplies this chart's main panel, after the replay mask has been painted.
    // Never fall back to a desktop, an active window, an adjacent pane or a previous frame.
    public static CapturedFrame Capture(RenderContext context, Rectangle region)
    {
        if (!context.IsValid || region.Width < 1 || region.Height < 1 ||
            region.Left < 0 || region.Top < 0 || region.Width > context.Size.Width - region.Left ||
            region.Height > context.Size.Height - region.Top)
            throw new InvalidOperationException("当前图表区域尚未稳定，已跳过截图。");
        if (context is SkiaRenderContext skia)
        {
            var canvas = UniqueField<SKCanvas>(skia);
            var provider = UniqueField<ISkiaRenderSurface>(skia);
            var surface = provider.SkiaSurface;
            if (surface == null || canvas.Handle != surface.Canvas.Handle)
                throw new NotSupportedException("当前渲染层不是图表主画布。");
            return Copy(surface, region, "skia_pixels");
        }
        if (context is Commands buffer)
        {
            using var target = new Mirror(buffer, new Budget());
            target.Draw();
            return Copy(target.SkiaSurface, region, "command_preview");
        }
        throw new NotSupportedException("当前渲染方式没有可安全读取的图表画面。");
    }

    private static T UniqueField<T>(SkiaRenderContext ctx) where T : class =>
        typeof(SkiaRenderContext).GetFields(Instance).SingleOrDefault(f => f.FieldType == typeof(T))
            ?.GetValue(ctx) as T ?? throw new NotSupportedException("此版本无法安全识别图表画布。");

    private static CapturedFrame Copy(SKSurface surface, Rectangle region, string source)
    {
        var matrix = surface.Canvas.TotalMatrix;
        if (matrix.SkewX != 0 || matrix.SkewY != 0 || matrix.Persp0 != 0 || matrix.Persp1 != 0 ||
            matrix.Persp2 != 1 || matrix.ScaleX <= 0 || matrix.ScaleY <= 0)
            throw new NotSupportedException("无法安全确定图表的像素范围。");
        var r = matrix.MapRect(new SKRect(region.Left, region.Top, region.Right, region.Bottom));
        var rect = Rectangle.FromLTRB(checked((int)Math.Ceiling(r.Left)), checked((int)Math.Ceiling(r.Top)),
            checked((int)Math.Floor(r.Right)), checked((int)Math.Floor(r.Bottom)));
        var clip = surface.Canvas.DeviceClipBounds;
        if (rect.Width <= 0 || rect.Height <= 0 || (long)rect.Width * rect.Height > MaxPixels ||
            rect.Left < clip.Left || rect.Top < clip.Top || rect.Right > clip.Right || rect.Bottom > clip.Bottom)
            throw new InvalidOperationException("当前画布仅包含部分图表，已跳过截图。");
        var info = new SKImageInfo(rect.Width, rect.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var pixels = new SKBitmap(info);
        try
        {
            if (!surface.ReadPixels(info, pixels.GetPixels(), pixels.RowBytes, rect.Left, rect.Top))
                throw new InvalidOperationException("当前图表画布不支持读取像素。");
            // A separately painted transparent overlay is not a usable chart.
            var span = pixels.GetPixelSpan();
            int samples = 0, transparent = 0;
            for (int i = 3; i < span.Length; i += 4 * 101)
            {
                samples++;
                if (span[i] < 250) transparent++;
            }
            if (transparent * 20 > samples)
                throw new InvalidOperationException("当前只有透明叠加层，缺少完整图表。");
            return new CapturedFrame(pixels, source);
        }
        catch
        {
            pixels.Dispose();
            throw;
        }
    }

    private sealed class Budget
    {
        public long Pixels = MaxPixels;
        public int CommandsLeft = 150_000;
        public int LayersLeft = 24;
    }

    // ATAS 8.0.15.306 normally defers rendering. Render() would DRAIN the host queue,
    // and its binary round-trip loses glyphs. This exact build has a side-effect-free
    // visitor per command. Enumerate without dequeuing; give the visitor no source
    // context and only a private CPU destination. Unknown builds fail closed.
    private sealed class Mirror : ISkiaRenderSurface, ISkiaLayoutManager, IRenderContextSettings, IDisposable
    {
        private static readonly Guid Supported = new("62e0ae11-e716-4b64-3fb4-d066126d5d83");
        private readonly Budget _budget;
        private readonly Commands _buffer;
        private readonly Dictionary<DrawingLayout, Mirror> _children = new(ReferenceEqualityComparer.Instance);
        private static readonly FieldInfo? Layers = typeof(Commands).GetFields(Instance).SingleOrDefault(f =>
            f.FieldType == typeof(Dictionary<DrawingLayout, Commands>));
        private static readonly FieldInfo? Queue = typeof(Commands).GetFields(Instance).SingleOrDefault(f =>
            f.FieldType.IsGenericType && f.FieldType.GetGenericTypeDefinition() == typeof(Queue<>));

        public Mirror(Commands buffer, Budget budget)
        {
            if (typeof(Commands).Module.ModuleVersionId != Supported)
                throw new NotSupportedException("当前版本的绘图指令尚未验证，已跳过截图。");
            Size = buffer.Size;
            _budget = budget;
            _buffer = buffer;
            if (Size.Width <= 0 || Size.Height <= 0 || --budget.LayersLeft < 0 ||
                (budget.Pixels -= (long)Size.Width * Size.Height) < 0)
                throw new InvalidOperationException("图表图层过大，已跳过截图。");
            SkiaSurface = SKSurface.Create(new SKImageInfo(Size.Width, Size.Height,
                SKColorType.Bgra8888, SKAlphaType.Premul)) ?? throw new InvalidOperationException("无法创建图表副本。");
            SkiaSurface.Canvas.Clear(SKColors.Transparent);
            ResourceCache = new SkiaResourceCache(this);
            TextRenderer = new SkiaTextRenderer(this);
        }

        public void Draw()
        {
            var queue = Queue?.GetValue(_buffer) as ICollection ?? throw Unsupported();
            if (queue.Count == 0 || (_budget.CommandsLeft -= queue.Count) < 0) throw Unsupported();
            var commandType = Queue!.FieldType.GetGenericArguments()[0];
            var visit = commandType.GetMethods(Instance).SingleOrDefault(m => m.IsAbstract &&
                m.ReturnType == typeof(void) && m.GetParameters() is [var first, var second] &&
                first.ParameterType == typeof(Commands) && second.ParameterType == typeof(RenderContext))
                ?? throw Unsupported();
            var target = new SkiaRenderContext(SkiaSurface.Canvas, this, Size)
            {
                FontAntiAliasingMinSize = _buffer.FontAntiAliasingMinSize
            };
            var parameters = new object?[] { null, target };
            var checkedTypes = new Dictionary<Type, FieldInfo?>();
            foreach (var item in queue)
            {
                var type = item.GetType();
                if (!checkedTypes.TryGetValue(type, out var image))
                {
                    var fields = type.GetFields(Instance);
                    if (type.Module != typeof(Commands).Module || fields.Any(f =>
                        f.FieldType == typeof(HeatmapControl) || f.FieldType.FullName == "System.Drawing.Image"))
                        throw Unsupported();
                    checkedTypes[type] = image = fields.SingleOrDefault(f => f.FieldType == typeof(IBitmapImage));
                }
                // ATAS can include a small provider logo in its own bitmap wrapper. Never call
                // a third-party implementation of GetData() or share a host GPU texture.
                if (image != null && (image.GetValue(item) is not DrawingBitmapImage bitmap ||
                    bitmap.GetType() != typeof(DrawingBitmapImage) || (long)bitmap.Size.Width * bitmap.Size.Height > 1_000_000))
                    throw Unsupported();
                try { visit.Invoke(item, parameters); }
                catch (TargetInvocationException ex)
                {
                    throw new InvalidOperationException("图表引用的缓存图层不可用，已跳过截图。", ex.InnerException);
                }
            }
        }

        public SKSurface GetLayoutSurface(DrawingLayout layout)
        {
            if (_children.TryGetValue(layout, out var child)) return child.SkiaSurface;
            if (Layers?.GetValue(_buffer) is not Dictionary<DrawingLayout, Commands> layouts ||
                !layouts.TryGetValue(layout, out var source)) throw Unsupported();
            child = new Mirror(source, _budget);
            _children.Add(layout, child);
            child.Draw();
            return child.SkiaSurface;
        }

        public void Dispose()
        {
            foreach (var child in _children.Values) child.Dispose();
            ResourceCache.Reset();
            SkiaSurface.Dispose();
        }

        private static NotSupportedException Unsupported() => new("无法完整复制当前图表的绘图指令。");
        public SKSurface SkiaSurface { get; }
        public SkiaResourceCache ResourceCache { get; }
        public ISkiaLayoutManager LayoutManager => this;
        public ITextRenderer TextRenderer { get; }
        public IRenderContextSettings Settings => this;
        public GRContext? GrContext => null;
        public double DpiScale => 1;
        public Size Size { get; }
        public string Name => "CPU preview";
        public string EngineName => Name;
        public bool IsInitialized => true;
        public bool IsHardwareHeatmapSupported => false;
        public bool IsGPUAccelerated => false;
        public bool VerticalSynchronization { get; set; }
        public bool DeferredCommit { get; set; }
        public ExceptionCollector? ErrorCollector { get; set; } = new();
        public void DrawHeatmap(SKCanvas c, HeatmapControl map, Rectangle rect) => throw Unsupported();
        public void DrawCachedHeatmap(SKCanvas c, HeatmapControl map, Rectangle rect) => throw Unsupported();
        public void PrepareHeatmap(HeatmapControl map) => throw Unsupported();
        public bool IsNeedToRedraw(int width, int height) => false;
        public void SetWindowsFormsHandle(IntPtr handle) => throw Unsupported();
        public void Initialize(IRenderControl control, double x, double y) => throw Unsupported();
        public RenderContext BeginRender(int width, int height) => throw Unsupported();
        public int EndRender(RenderContext context) => throw Unsupported();
        public void DeInit() => throw Unsupported();
        public void Reset() => throw Unsupported();
        public object CreateCustomControl() => throw Unsupported();
        public RenderContext GetOrCreateLayoutRenderContext(DrawingLayout layout) => throw Unsupported();
        public void OnLayoutRendered(DrawingLayout layout, long version) => throw Unsupported();
        public void CommitFrame() => throw Unsupported();
    }
}
