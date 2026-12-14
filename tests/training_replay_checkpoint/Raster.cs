using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using OFT.Rendering.Context;
using OFT.Rendering.Context.CommandBufferRenderContext;
using OFT.Rendering.Skia;
using SkiaSharp;

internal sealed class Raster : IDisposable
{
    private readonly SKSurface _surface;
    private readonly ISkiaRenderSurface _provider;
    private readonly SkiaResourceCache _cache;
    private readonly BackendAgnosticSkiaLayoutManager _layout;
    private readonly Size _size;
    public SkiaRenderContext Context { get; }

    public Raster(Size size)
    {
        _size = size;
        _surface = SKSurface.Create(new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        _provider = Fake.Make<ISkiaRenderSurface>((m, _) => m.Name switch
        {
            "get_SkiaSurface" => _surface, "get_Size" => size, "get_ResourceCache" => _cache,
            "get_LayoutManager" => _layout, "get_IsInitialized" => true, "get_DpiScale" => 1.0,
            _ => Fake.Default(m.ReturnType)
        });
        _cache = new SkiaResourceCache(_provider);
        _layout = new BackendAgnosticSkiaLayoutManager(_provider);
        Context = new SkiaRenderContext(_surface.Canvas, _provider, size);
        Context.SetClip(new Rectangle(Point.Empty, size));
    }

    public byte[] Pixels()
    {
        using var image = _surface.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);
        return bitmap.Bytes;
    }

    public byte[] Png()
    {
        using var image = _surface.Snapshot();
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    public static int DifferentPixels(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) throw new InvalidDataException("Frame dimensions changed");
        var first = MemoryMarshal.Cast<byte, uint>(a);
        var second = MemoryMarshal.Cast<byte, uint>(b);
        var count = 0;
        for (int i = 0; i < first.Length; i++)
            if (first[i] != second[i]) count++;
        return count;
    }

    // A separate experiment. Only round-trip commands created in this process.
    public (long Length, int Direct, int RoundTrip) TryCommands(Action<RenderContext> draw, byte[] expected)
    {
        var settings = Fake.Make<IRenderContextSettings>((m, _) => m.Name == "get_EngineName"
            ? "test" : Fake.Default(m.ReturnType));
        var target = new CommandBufferSurface((size, surface) => new(size, surface, settings))
        {
            TextRenderer = new SkiaTextRenderer(_provider)
        };
        using var stream = new MemoryStream();
        int direct;
        using (var buffer = new CommandBufferRenderContext(_size, target, settings))
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
        {
            draw(buffer);
            buffer.Serialize(writer);
            _surface.Canvas.Clear(SKColors.Fuchsia);
            buffer.Render(Context);
            direct = DifferentPixels(expected, Pixels());
        }
        stream.Position = 0;
        using var reader = new BinaryReader(stream);
        using var replay = CommandBufferRenderContext.Deserialize(reader, size => new(size, target, settings));
        _surface.Canvas.Clear(SKColors.Fuchsia);
        replay.Render(Context);
        return (stream.Length, direct, DifferentPixels(expected, Pixels()));
    }

    public void Dispose()
    {
        _layout.Dispose();
        _surface.Dispose();
    }
}
