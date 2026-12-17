using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Windows;
using System.Text.Json;
using SkiaSharp;

internal static class Program
{
    private static readonly string Home = Environment.GetEnvironmentVariable("ATAS_HOME") ?? @"D:\ATAS Platform";
    [STAThread]
    public static int Main(string[] args)
    {
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            var path = Path.Combine(Home, name.Name + ".dll");
            return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
        };
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await Verify(args); app.Shutdown(0); }
            catch (Exception e) { Console.Error.WriteLine(e); app.Shutdown(1); }
        }));
        return app.Run();
    }

    public static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task Verify(string[] args)
    {
        NativeLibrary.SetDllImportResolver(typeof(SKSurface).Assembly, (name, _, _) =>
            name.Contains("SkiaSharp") ? NativeLibrary.Load(Path.Combine(Home, @"runtimes\win-x64\native\libSkiaSharp.dll")) : 0);

        if (args is ["--review-fixture", var session, var client, var dir])
        {
            await ChartReviewTests.Run(session, client, dir);
            return;
        }
        if (args is ["--window-fixture", var worker, var png])
        {
            await WindowCaptureTests.Verify(worker, png);
            return;
        }
        if (args is ["--frames"])
        {
            RecordingFrameTests.Run();
            return;
        }
        if (args is ["--native"])
        {
            NativeRecordingTests.Run();
            RecordingAudioTests.Run();
            return;
        }
        if (args is ["--recording-root", var profile])
        {
            Console.WriteLine(TrainingPlanExport.RecordingSession.ResolveRoot("", Path.GetFullPath(profile)));
            return;
        }
        var bars = History.Load();
        if (args is ["--ranges", var reviewer, var dataRoot])
        {
            await ChartFixture.VerifyDates(bars, dataRoot);
            await RangeTests.VerifyPipe(reviewer);
            return;
        }
        var output = Path.Combine(AppContext.BaseDirectory, "proof");
        if (args is ["--record"] or ["--record", _])
        {
            if (args.Length == 2) output = Path.GetFullPath(args[1]);
            await ChartFixture.VerifyRecording(bars, output);
            return;
        }
        if (args is ["--audit"])
        {
            SnapshotAudit.Run(bars, output);
            return;
        }
        if (args is ["--verify-only"])
        {
            VerifyFromDisk(bars, output);
            return;
        }
        if (args.Length != 0)
            throw new ArgumentException("Usage: Checkpoint [--verify-only|--audit|--native|--frames|--record [output]|--recording-root localAppData|--ranges reviewer output]");
        Directory.CreateDirectory(output);
        var timeline = await Scenario.Capture(bars, output);
        using var player = new ChartFixture(bars);
        var initial = timeline.ReadCheckpoint(0)!;
        foreach (var e in timeline.Events)
        {
            Timeline.Apply(initial, e);
            VerifyFrame(e, initial.Deserialize<State>()!);
        }
        Console.WriteLine($"PASS {timeline.Count} frames from first checkpoint plus changes");
        var random = new Random(42);
        foreach (var e in timeline.Events.OrderBy(_ => random.Next()))
            VerifyFrame(e, timeline.Seek(e.Sequence).Snapshot);
        Console.WriteLine($"PASS {timeline.Count} random-access seeks");
        FaultChecks.CheckEvidence(timeline, bars, output);

        Loss[] losses =
        [
            FaultChecks.Run(timeline, bars, output, "ZoomX", [6]),
            FaultChecks.Run(timeline, bars, output, "PanOnePixel", [7]),
            FaultChecks.Run(timeline, bars, output, "ZoomY", [8]),
            FaultChecks.Run(timeline, bars, output, "AreaMoved", [9]),
            FaultChecks.Run(timeline, bars, output, "DragStop", [10, 11]),
            FaultChecks.Run(timeline, bars, output, "Combined", [6, 7, 8, 9, 10, 11]),
            FaultChecks.Run(timeline, bars, output, "CombinedAndTruncated", [6, 7, 8, 9, 10, 11], 18, true)
        ];
        var sizes = timeline.PngSizes;
        var combined = losses.Single(l => l.Name == "Combined");
        Check(combined.BeforeCorrection == new CursorInfo(bars[7].OpenUtc, 3913.4m) &&
            combined.AfterCorrection == new CursorInfo(bars[9].OpenUtc, 3916.3m),
            "same pixel position maps to a different candle and price without the viewport change");
        var summary = new
        {
            Source = "GC 2025-10-01 M5, scripted elapsed times, no real audio or live chart",
            Chart = new { Id = "offline-1", Instrument = "GC", TimeFrame = "M5", TimeZone = "UTC+08:00",
                Contract = (string?)null, ExecutionInstrument = (string?)null, TickSize = 0.1m },
            Clock = new { Elapsed = "synthetic ms", Market = "UTC close of last revealed bar",
                Cursor = "UTC opening time of pointed bar, null outside revealed price area" },
            LocalSdk = typeof(Advanced_Time_And_Sales.Chartingg.ChartParameters).Assembly.GetName().Version?.ToString(),
            Width = ChartFixture.Size.Width, Height = ChartFixture.Size.Height, Frames = timeline.Count,
            Checkpoints = timeline.Events.Where(e => e.Checkpoint != null).Select(e => e.Sequence),
            SequentialMatches = timeline.Count, RandomAccessMatches = timeline.Count,
            timeline.LogBytes, PngBytes = sizes, MeanPngBytes = Math.Round(sizes.Average()),
            EstimatedMiB30MinEvery5s = Math.Round(sizes.Average() * 360 / 1048576, 1),
            Losses = losses
        };
        File.WriteAllText(Path.Combine(output, "report.json"),
            JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Proof: {output}");

        void VerifyFrame(Event e, State snapshot)
        {
            player.Restore(snapshot);
            var pixels = player.Paint();
            if (Timeline.Fingerprint(player.Observe()) != e.StateHash ||
                Timeline.Digest(pixels) != e.PixelsHash ||
                Raster.DifferentPixels(timeline.Golden(e.Sequence), pixels) != 0 ||
                player.PointedAt() != e.Cursor)
                throw new InvalidDataException($"Frame {e.Sequence} failed {e.Action}");
        }
    }

    // Read only the on-disk samples in a second process. No simulated mouse inputs, no golden arrays.
    private static void VerifyFromDisk(Bar[] bars, string output)
    {
        var timeline = new Timeline(output);
        timeline.LoadLog();
        using var player = new ChartFixture(bars);
        int references = 0;
        foreach (var e in timeline.Events.Reverse())
        {
            player.Restore(timeline.Seek(e.Sequence).Snapshot);
            var pixels = player.Paint();
            if (Timeline.Digest(pixels) != e.PixelsHash || player.PointedAt() != e.Cursor ||
                Timeline.Fingerprint(player.Observe()) != e.StateHash)
                throw new InvalidDataException($"Cold read differs at {e.Sequence}");
            if (e.ReferenceImage == null) continue;
            using var png = SKBitmap.Decode(Path.Combine(output, e.ReferenceImage));
            if (png == null || Raster.DifferentPixels(png.Bytes, pixels) != 0)
                throw new InvalidDataException($"Saved reference differs at {e.Sequence}");
            references++;
        }
        Check(timeline.Count == 29 && references == 6,
            $"cold read of {timeline.Count} event states in reverse, {references} independent PNG comparisons");
    }
}

public class Fake : DispatchProxy
{
    public object? ChartCore { get; set; }
    private Func<MethodInfo,object?[]?,object?> _handler=null!;
    public static T Make<T>(Func<MethodInfo,object?[]?,object?> handler) where T: class
    {
        var proxy=Create<T,Fake>();
        ((Fake)(object)proxy)._handler=handler;
        return proxy;
    }
    public static object? Default(Type type)=>!type.IsValueType || type==typeof(void)?null:Activator.CreateInstance(type);
    protected override object? Invoke(MethodInfo? method,object?[]? args)=>_handler(method!,args);
}
