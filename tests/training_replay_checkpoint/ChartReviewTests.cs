using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OFT.Platform.ViewModels.Charting;
using System.Windows.Threading;
using Advanced_Time_And_Sales;
using Advanced_Time_And_Sales.Chartingg;
using TrainingPlanExport;
using static Program;

internal static class ChartReviewTests
{
    public static async Task Run(string session, string tool, string root)
    {
        static bool Reject(Action action)
        {
            try { action(); return false; }
            catch (InvalidDataException) { return true; }
        }
        var channel = "test" + Guid.NewGuid().ToString("N")[..14];
        int count = 0;
        int dateChanges = 0;
        var status = new HistoryStatus(Guid.NewGuid(), "test", "GC", "Commodity Exchange", "TimeFrame", "M5",
            300, new(new(2026, 10, 8), new(2026, 10, 20)),
            new DateTime(2026, 10, 7, 22, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 10, 20, 20, 55, 0, DateTimeKind.Utc), 2484, true, false, null, null, "");
        using var server = new ChartReviewServer(channel, Dispatcher.CurrentDispatcher, (p, token) =>
        {
            token.ThrowIfCancellationRequested();
            Check(p.Instrument == "GC" && p.TimeFrame == "M5" &&
                p.KnownUntilUtc == new DateTime(2025, 10, 2, 19, 5, 0, DateTimeKind.Utc) &&
                p.AnchorUtc == p.KnownUntilUtc.AddMinutes(-5) && p.AnchorClose == 3880.8m,
                "prior GC session addresses the correct last known bar by UTC and price");
            DateTime Open(int i) => p.FirstUtc.AddMinutes(5 * (i - 9));
            var indexes = ReviewIndexes.Find(p, 80, Open, _ => 3880.8m);
            int anchor = count == 0 ? 33 : 35;
            Check(indexes == new ReviewIndexes(9, anchor, anchor), "position survives a different history length");
            Check(Reject(() => ReviewIndexes.Find(p, 24, Open, _ => 3880.8m)) &&
                Reject(() => ReviewIndexes.Find(p, 80, Open, _ => 3900m)) &&
                Reject(() => ReviewIndexes.Find(p with { ShownBars = 24 }, 80, Open, _ => 3880.8m)),
                "missing history, contract price mismatch and session gaps rejected");
            int x = ReviewViewport.TargetAnchor(p, new Rectangle(0, 0, p.Width, p.Height));
            Check(Math.Abs(x - (count == 0 ? 2031 : 2155)) < 3, "original anchor position");
            var settings = new ChartParameters(new ChartTradingSettings())
                { ClusterSettings = new ClusterSettings(), BarsWidth = 72, OffsetX = 35, LastVisibleBarNumber = 52, Step = 0.1 };
            // ChartCoordinates requires a non-null core even for pure coordinate math.
            // No ATAS services or UI are initialized.
            var stub = (ChartCore)RuntimeHelpers.GetUninitializedObject(typeof(ChartCore));
            GC.SuppressFinalize(stub);
            ATAS.Indicators.IChart coords = new ChartCoordinates(settings, stub) { Height = p.Height, Width = p.Width };
            coords.ChartVisualMode = ATAS.Indicators.ChartVisualModes.Candles;
            coords.FootprintContentMode = ATAS.Indicators.FootprintContentModes.Volume;
            coords.FootprintVisualMode = ATAS.Indicators.FootprintVisualModes.FullRow;
            coords.FootprintColorScheme = ATAS.Indicators.FootprintColorSchemes.Solid;
            var pane = (ChartCoordinates)coords;
            var rect = new Rectangle(0, 0, p.Width, p.Height);
            var viewport = new ReviewViewport(coords, p, rect);
            viewport.Set(p, indexes, rect);
            viewport.VerifyMode();
            Check(coords.ChartVisualMode.ToString() == "Clusters" && coords.FootprintContentMode.ToString() == "BidXAsk" &&
                coords.FootprintVisualMode.ToString() == "BidAskLadder" && coords.FootprintColorScheme.ToString() == "HeatMapDelta",
                "recorded footprint mode and style applied to an ordinary candle chart");
            Console.WriteLine($"zoom {settings.BarsWidth} + {settings.SpacingBetweenBars} last {settings.LastVisibleBarNumber} offset {settings.OffsetX} manual {pane.IsAutoScaleDisabled} prices {pane.Maximum}-{pane.Minimum}");
            Check(settings.LastVisibleBarNumber == anchor && settings.OffsetX > 0 &&
                Math.Abs(settings.BarsWidth + settings.SpacingBetweenBars - p.BarWidth - p.Spacing) < 0.01m &&
                pane.IsAutoScaleDisabled && pane.Maximum == p.Top && pane.Minimum == p.Bottom,
                "ATAS chart parameters positioned with original zoom and price bounds");
            coords.ChartVisualMode = ATAS.Indicators.ChartVisualModes.Candles;
            bool refused = false;
            try { viewport.VerifyMode(); }
            catch (InvalidOperationException) { refused = true; }
            Check(refused, "refuse silent fallback to ordinary candles");
            coords.ChartVisualMode = ATAS.Indicators.ChartVisualModes.Clusters;
            viewport.Restore();
            Check(settings.BarsWidth == 72 && settings.OffsetX == 35 && settings.LastVisibleBarNumber == 52 &&
                !pane.IsAutoScaleDisabled && coords.ChartVisualMode == ATAS.Indicators.ChartVisualModes.Candles &&
                coords.FootprintContentMode == ATAS.Indicators.FootprintContentModes.Volume &&
                coords.FootprintVisualMode == ATAS.Indicators.FootprintVisualModes.FullRow &&
                coords.FootprintColorScheme == ATAS.Indicators.FootprintColorSchemes.Solid,
                "ATAS view and original footprint settings restored after request");
            if (count == 4)
                Check(p.Plans.Length == 0 && !p.SinglePlan, "clean capture sends no historical plans");
            else
            {
                Check(p.Plans.Any(plan => plan.Entry == 3880.8m && plan.Stop == (count == 0 ? 3878.8m : 3876.4m)),
                    "historical plan follows edit at requested millisecond");
                Check(count == 5 ? p.SinglePlan && p.Plans.Length == 1 : !p.SinglePlan && p.Plans.Length > 1,
                    "single-plan capture filters before sending and normal capture keeps older plans");
            }
            Check(Reject(() => (p with { SinglePlan = true, Plans = [] }).Validate()),
                "single-plan flag requires exactly one simulated plan");
            using var raster = new Raster(new Size(480, 240));
            raster.Context.Clear(Color.White);
            raster.Context.DrawString("SYNTHETIC PIPE TEST", new OFT.Rendering.Tools.RenderFont("Arial", 14), Color.Blue, 20, 100);
            ++count;
            return Task.FromResult(new ChartReply(new { ok = true, p.KnownUntilUtc,
                p.Instrument, p.TimeFrame, mode = count == 3 ? "Candles" : p.Mode,
                p.FootprintVisual, footprintContent = count == 4 ? null : p.FootprintContent, p.FootprintColors,
                source = "synthetic-test-only" }, raster.Png()));
        }, (command, _) =>
        {
            if (command.Operation == "range-status") return new(status);
            Check(count == 4 && command.ChartId == status.ChartId && command.Dates == new ReviewDates(new(2025, 9, 29), new(2025, 10, 3)),
                "old recording with no saved date range requests only the target region plus padding");
            return new(status, () =>
            {
                ++dateChanges;
                status = status with { Dates = command.Dates, Bars = 1380,
                    FirstUtc = new DateTime(2025, 9, 28, 22, 0, 0, DateTimeKind.Utc),
                    LastUtc = new DateTime(2025, 10, 3, 20, 55, 0, DateTimeKind.Utc) };
            });
        });
        string? targetId = null;
        int planCount = 0;
        foreach (var (ms, mismatch, filter) in new[] { (1065000, "", ""), (1113500, "", ""), (1113500, "mode", ""),
            (1113500, "footprintContent", ""), (1113500, "", "none"), (1113500, "", "single"),
            (1113500, "ID", "missing"), (1113500, "disabled", "none") })
        {
            if (mismatch == "disabled") status = status with { Dedicated = false, Blocked = "disabled" };
            string outDir = Path.Combine(root, "synthetic-pipe-test-" + ms + mismatch + filter);
            using var cli = new Process
            {
                StartInfo = new ProcessStartInfo("dotnet")
                {
                    ArgumentList = { tool, "--atas", channel },
                    UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardError = true
                }
            };
            var args = cli.StartInfo.ArgumentList;
            if (filter != "") args.Add("--auto-range");
            if (filter == "none") args.Add("--hide-plans");
            if (filter is "single" or "missing")
            {
                args.Add("--plan");
                args.Add(filter == "single" ? targetId! : "unavailable-at-this-time");
            }
            args.Add(session);
            args.Add(ms.ToString());
            args.Add(outDir);
            cli.Start();
            await cli.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            if (mismatch.Length > 0)
            {
                var error = await cli.StandardError.ReadToEndAsync();
                Check(cli.ExitCode != 0 && error.Contains(mismatch, StringComparison.Ordinal) &&
                    !File.Exists(Path.Combine(outDir, "atas-recapture.png")) &&
                    !File.Exists(Path.Combine(outDir, "atas-recapture.json")),
                    $"client refuses wrong or missing {mismatch} without publishing a capture");
                continue;
            }
            if (cli.ExitCode != 0) Console.Error.WriteLine(server.Notice + " " + await cli.StandardError.ReadToEndAsync());
            Check(cli.ExitCode == 0 && File.Exists(Path.Combine(outDir, "atas-recapture.png")) &&
                File.Exists(Path.Combine(outDir, "atas-recapture.json")), "read-only reviewer and named pipe round trip");
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(outDir, "state.json")));
            var plans = json.RootElement.GetProperty("state").GetProperty("plans");
            if (ms == 1113500 && filter == "")
            {
                planCount = plans.GetArrayLength();
                targetId = plans.EnumerateArray().Single(p => p.GetProperty("entryPrice").GetDecimal() == 3880.8m &&
                    p.GetProperty("stopPrice").GetDecimal() == 3876.4m).GetProperty("id").GetString();
            }
            if (filter != "")
            {
                var overlay = json.RootElement.GetProperty("planOverlay");
                Check(plans.GetArrayLength() == planCount && overlay.GetProperty("mode").GetString() == filter &&
                    overlay.GetProperty("count").GetInt32() == (filter == "none" ? 0 : 1),
                    "filter only affects rendering and retains all plans in the JSON state");
            }
        }
        Check(count == 6, "missing plan or disabled auto-range with existing coverage rejected before touching the chart");
        Check(dateChanges == 1, "only an explicit auto-range outside current coverage reloads the chart");
        using var invalid = new MemoryStream([255,255,255,127]);
        try { await ChartReviewProtocol.Read(invalid, 100, default); throw new Exception("Oversized request accepted"); }
        catch (InvalidDataException) { Check(true, "oversized message refused before allocation"); }
    }
}
