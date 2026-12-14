using System.IO;

internal static class Scenario
{
    // Script time stands in for a monotonic audio clock. There is no microphone or user input.
    public const int Before = 5, After = 12;
    public static async Task<Timeline> Capture(Bar[] bars, string output)
    {
        using var chart = new ChartFixture(bars);
        var timeline = new Timeline(output);
        async Task Step(int ms, string action, Action perform, bool checkpoint = false)
        {
            perform();
            await chart.Settle();
            timeline.Add(ms, action, chart, checkpoint);
        }

        var zone = new Band("area-01", bars[6].OpenUtc, 3915.5m, bars[9].OpenUtc, 3915m, true);
        await Step(0, "Start", () => chart.Press("Start"), true);
        await Step(640, "AreaAdded", () => chart.Zone = ChartFixture.RectangleFor(zone));
        await Step(1150, "PointToHistory", () => chart.PointAt(9, 39153));
        await Step(1730, "LongTool", () => chart.Press("Long"));
        await Step(2420, "PlaceLimit", () => chart.Place(11, 39160));
        await Step(4100, "ReferenceBeforeEdit", () => chart.PointAt(9, 39153), true);

        // Native drawing adapters filter out incomplete objects. A snapshot then would be unsafe.
        chart.Zone!.IsUnderCursor = true;
        bool incompleteRejected = false;
        try { chart.ReadBand(); }
        catch (InvalidDataException) { incompleteRejected = true; }
        chart.Zone.IsUnderCursor = false;
        Program.Check(incompleteRejected && chart.ReadBand() == zone, "incomplete rectangle rejected, same id and prices recovered");

        await Step(5030, "ZoomX", () => chart.View.BarsWidth = 88);
        await Step(5580, "PanOnePixel", () => chart.View.OffsetX++);
        await Step(6020, "ZoomY", () => chart.PixelsPerTick = 4);
        await Step(6300, "AreaMoved", () =>
        {
            chart.Zone.TrueFirstPrice += 1m;
            chart.Zone.TrueSecondPrice += 1m;
        });
        await Step(6940, "DragPreview", () => chart.DragStop(39105, 39115));
        await Step(7650, "CommitDrag", chart.Release);
        await Step(8500, "ReferenceAfterEdit", () => chart.PointAt(9, 39163), true);
        await Step(9400, "Next", () => chart.Press("Next"));
        await Step(10000, "Next", () => chart.Press("Next"));
        await Step(10530, "Fold", () => chart.Press("Fold"));
        await Step(11050, "Expand", () => chart.Press("Expand"));
        await Step(11900, "Back", () => chart.Press("Back"));
        await Step(12600, "Back", () => chart.Press("Back"), true);
        await Step(13500, "CancelPending", () => chart.Press("CancelPending"));
        await Step(14300, "UndoCancel", () => chart.Press("Undo"));
        await Step(16200, "ShortTool", () => chart.Press("Short"));
        await Step(16500, "PlaceAtClose", () => chart.Press("AtClose"));
        await Step(17200, "DeleteSelected", () => chart.Press("Delete"));
        await Step(18150, "UndoDelete", () => chart.Press("Undo"), true);
        await Step(19200, "AreaRemoved", () => chart.Zone = null);
        await Step(19700, "PanOneBar", () => chart.View.LastVisibleBarNumber--);
        await Step(20210, "PointToMaskedFuture", () => chart.PointAt(14, 39160));
        await Step(20800, "RepeatNext", () => chart.Press("Next"), true);
        timeline.Close();
        return timeline;
    }
}
