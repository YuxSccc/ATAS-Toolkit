using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Advanced_Time_And_Sales.Chartingg;
using Advanced_Time_And_Sales.Indicators.other;
using ATAS.Indicators;
using OFT.Platform.Core.Providers.Indicators;
using OFT.Platform.DrawingObjects;
using OFT.Platform.Indicators;
using OFT.Platform.Managers.Strategies.Chart;
using TrainingPlanExport;
using static Program;
using NativeTrend = OFT.Platform.DrawingObjects.TrendLine;

internal static class SnapshotAudit
{
    private sealed record IndicatorInfo(string PanelId, bool PanelHidden, bool PanelCollapsed,
        string Name, string? Alias, bool Visible, string TypeName, string Module, string? Version, Guid Build);

    // Take descriptive fields only. Do not persist executable types, settings, paths, accounts or credentials.
    private static IndicatorInfo[] Inventory(IEnumerable<IPanel> panels) =>
        panels.SelectMany(panel => panel.Indicators.Where(i => !i.IsDisposed).Select(i =>
        {
            var t = i.GetType();
            var a = t.Assembly.GetName();
            return new IndicatorInfo(panel.Id, panel.IsHidden, panel.Collapsed, i.Name, i.CustomName, i.Visible,
                t.FullName!, a.Name!, a.Version?.ToString(), t.Module.ModuleVersionId);
        })).ToArray();

    private static T Stub<T>() where T : class => Fake.Make<T>((m, _) => Fake.Default(m.ReturnType));

    public static void Run(Bar[] bars, string output)
    {
        var panel = new CustomIndicatorWrapper("price-main", Stub<IIndicatorManager>(),
            Stub<IChartStrategiesManager>(), Stub<IChartCore>(), Stub<IChart>());
        using var active = new TrainingReplayIndicator { Visible = true, CustomName = "Replay" };
        using var hidden = new TrainingReplayIndicator { Visible = false, CustomName = "Hidden test" };
        panel.AddIndicator(active);
        panel.AddIndicator(hidden);
        var list = Inventory([panel]);
        var dir = Directory.CreateDirectory(Path.Combine(output, "audit")).FullName;
        Check(list.Length == 2 && list[0].Visible && !list[1].Visible && list[0].Build == list[1].Build,
            "real ATAS wrapper includes both visible and hidden instances");
        var source = new Timeline(output);
        source.LoadLog();
        var state = source.Seek(5).Snapshot with { Band = null };
        File.WriteAllBytes(Path.Combine(dir, "indicators.json"), JsonSerializer.SerializeToUtf8Bytes(list));
        AnnotationAudit.Run(bars, state, dir);
        VerifyOptionalIndicators(bars, state, list, dir);
        Benchmark(bars, state, panel, dir);
    }

    // Optional indicator data is descriptive only. The renderer never calls Assembly.Load on a manifest entry.
    private static void VerifyOptionalIndicators(Bar[] bars, State state, IndicatorInfo[] list, string dir)
    {
        using var chart = new ChartFixture(bars);
        var marks = JsonSerializer.Deserialize<Mark[]>(File.ReadAllBytes(Path.Combine(dir, "initial.json")))!;
        chart.Restore(state);
        var baseline = chart.PaintMarks(marks);
        var oldList = new[]
        {
            list[0] with { Version = "0.9", Build = Guid.Empty },
            list[1] with { Module = "Fixture.Uninstalled", TypeName = "Fixture.Uninstalled.Drawing" }
        };
        var loaded = list.Take(1).ToArray();
        var differences = oldList.Select(item =>
        {
            var match = loaded.FirstOrDefault(l => l.TypeName == item.TypeName && l.Module == item.Module &&
                l.PanelId == item.PanelId && l.Alias == item.Alias);
            return new { item.Module, item.Visible, Status = match == null ? "missing" :
                match.Build != item.Build || match.Version != item.Version ? "changed" : "same" };
        }).ToArray();
        var replay = chart.PaintMarks(marks);
        Check(differences[0].Status == "changed" && differences[1].Status == "missing" &&
            Raster.DifferentPixels(baseline, replay) == 0,
            "version discrepancy and unavailable hidden module are advisory for base replay");
        File.WriteAllBytes(Path.Combine(dir, "optional.json"), JsonSerializer.SerializeToUtf8Bytes(differences));
    }

    private sealed record Sample(int Objects, int Bytes, double CaptureMedianMs, double CaptureP95Ms,
        double JsonWriteMedianMs, double JsonWriteP95Ms);

    private static void Benchmark(Bar[] bars, State state, IPanel panel, string dir)
    {
        // Measure only a stable, synthetic read of native objects, not discovery or a live chart.
        // Flush writes to the OS cache. There is no fsync, chart render, PNG or audio in this loop.
        const int warmup = 24, runs = 120;
        var rows = new List<Sample>();
        using var chart = new ChartFixture(bars);
        chart.Restore(state);
        foreach (var n in new[] { 10, 100, 500 })
        {
            var controls = new DrawingObject[n];
            for (int i = 0; i < n; ++i)
                controls[i] = i % 2 == 0 ? MakeTrend(bars, i) :
                    ChartFixture.RectangleFor(new($"zone-{i}", bars[5].OpenUtc, 3916.1m, bars[9].OpenUtc, 3915.2m, true));
            var read = new double[runs];
            var write = new double[runs];
            int size = 0;
            using var stream = new FileStream(Path.Combine(dir, $"sample-{n}.json"), FileMode.Create, FileAccess.Write);
            for (int i = -warmup; i < runs; ++i)
            {
                long start = Stopwatch.GetTimestamp();
                var snapshot = new { Replay = chart.Observe(), Marks = Mark.ReadStable(controls), Indicators = Inventory([panel]) };
                long captured = Stopwatch.GetTimestamp();
                var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot);
                _ = Timeline.Digest(bytes);
                stream.Position = 0;
                stream.Write(bytes);
                stream.Flush();
                long end = Stopwatch.GetTimestamp();
                if (i < 0) continue;
                size = bytes.Length;
                read[i] = Stopwatch.GetElapsedTime(start, captured).TotalMilliseconds;
                write[i] = Stopwatch.GetElapsedTime(captured, end).TotalMilliseconds;
            }
            stream.SetLength(size);
            Array.Sort(read);
            Array.Sort(write);
            var row = new Sample(n, size, read[runs/2], read[runs*95/100-1], write[runs/2], write[runs*95/100-1]);
            rows.Add(row);
            Console.WriteLine(row);
        }
        File.WriteAllBytes(Path.Combine(dir, "timings.json"), JsonSerializer.SerializeToUtf8Bytes(new { warmup, runs, rows }));
    }

    public static NativeTrend MakeTrend(Bar[] bars, int id)
    {
        var t = new NativeTrend
        {
            Id = $"t{id}", _firstTime = bars[6].OpenUtc, _secondTime = bars[9].OpenUtc,
            TrueFirstPrice = 3907.0m, TrueSecondPrice = 3915.1m, LineRenderType = NativeTrend.LineType.Ray,
            IsUnderCursor = false, Visible = true
        };
        // Emulate a finished two-click drawing inside this isolated native test object only.
        typeof(TwoCoordinateDrawingObject).GetField("_autoSetSecondPos", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(t, false);
        return t;
    }
}
