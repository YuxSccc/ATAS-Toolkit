using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Program;

internal sealed record Loss(string Name, int[] Dropped, int StateMismatchesWithoutRepair,
    int FrameMismatchesWithoutRepair, int FirstMismatch, int LastMismatch, int FirstRepair,
    int DifferentPixelsAtRepair, int DifferentPixelsAfterRepair, int VerifiedThroughEnd,
    CursorInfo? BeforeCorrection, CursorInfo? AfterCorrection);

internal static class FaultChecks
{
    public static Loss Run(Timeline timeline, Bar[] bars, string directory, string name, int[] lost,
        int repairAt = Scenario.After, bool truncate = false)
    {
        // Independent paths from the same incomplete log. Only the second may take another checkpoint.
        using var player = new ChartFixture(bars);
        var drift = timeline.ReadCheckpoint(0)!;
        var fixedPath = drift.DeepClone().AsObject();
        var badState = new List<int>();
        var badFrames = new List<int>();
        CursorInfo? beforeCorrection = null, afterCorrection = null;
        int diffAtRepair = 0, diffAfter = -1, verified = 0, firstRepair = -1;
        foreach (var e in timeline.Events)
        {
            int i = e.Sequence;
            if (!lost.Contains(i))
            {
                Timeline.Apply(drift, e);
                Timeline.Apply(fixedPath, e);
            }
            var raw = drift.Deserialize<State>()!;
            player.Restore(raw);
            var expected = timeline.Golden(i);
            int pixels = Raster.DifferentPixels(expected, player.Paint());
            if (pixels != 0) badFrames.Add(i);
            if (Timeline.Fingerprint(player.Observe()) != e.StateHash) badState.Add(i);

            var checkpoint = timeline.ReadCheckpoint(i, truncate && i == Scenario.After);
            // Do not patch this branch with any golden-frame pixels or per-step truth.
            if (checkpoint != null && Timeline.Fingerprint(fixedPath.Deserialize<State>()!) != e.StateHash)
            {
                if (firstRepair < 0) firstRepair = i;
                if (i == repairAt)
                {
                    diffAtRepair = pixels;
                    beforeCorrection = player.PointedAt();
                    if (name == "Combined")
                        File.WriteAllBytes(Path.Combine(directory, "missed-12.png"), player.Png());
                }
                fixedPath = checkpoint;
            }
            if (i < repairAt) continue;
            player.Restore(fixedPath.Deserialize<State>()!);
            int difference = Raster.DifferentPixels(expected, player.Paint());
            if (i == repairAt)
            {
                diffAfter = difference;
                afterCorrection = player.PointedAt();
                if (name == "Combined")
                    File.WriteAllBytes(Path.Combine(directory, "restored-12.png"), player.Png());
            }
            if (difference != 0 || Timeline.Fingerprint(player.Observe()) != e.StateHash ||
                player.PointedAt() != e.Cursor)
                throw new InvalidDataException($"{name} still wrong after recovery at {i}");
            verified++;
        }
        Check(badState.FirstOrDefault(-1) == lost[0] && badFrames.FirstOrDefault(-1) == lost[0] &&
            firstRepair == repairAt && diffAtRepair > 0 && diffAfter == 0 && verified == timeline.Count - repairAt,
            $"{name}: {badFrames.Count} bad frames without correction, {diffAtRepair} -> {diffAfter} px at {repairAt}, {verified} exact including repair");
        return new(name, lost, badState.Count, badFrames.Count, badFrames.First(), badFrames.Last(),
            firstRepair, diffAtRepair, diffAfter, verified, beforeCorrection, afterCorrection);
    }

    public static void CheckEvidence(Timeline t, Bar[] bars, string directory)
    {
        using var player = new ChartFixture(bars);
        var before = t.Seek(Scenario.Before).Snapshot;
        var after = t.Seek(Scenario.After).Snapshot;
        var cue = t.At(4650);
        var revisit = t.At(12700);
        Check(cue.Sequence == Scenario.Before && cue.KnownUntilUtc == bars[11].OpenUtc.AddMinutes(5)
            && cue.Cursor == new CursorInfo(bars[9].OpenUtc, 3915.3m) &&
            revisit.KnownUntilUtc == cue.KnownUntilUtc && revisit.Segment > cue.Segment &&
            t.Seek(revisit.Sequence).Snapshot.Band == after.Band && before.Band!.Id == after.Band!.Id &&
            before.Band.A == 3915.5m && after.Band.A == 3916.5m, "cue refers to the old area, replaying the same market time does not overwrite it");
        Check(before.Plans.Single().StopPrice == 3910.5m && after.Plans.Single().StopPrice == 3911.5m
            && before.Plans.Single().Id == after.Plans.Single().Id &&
            t.Seek(10).Snapshot.Preview?.StopPrice == 3911.5m && t.Seek(10).Snapshot.Plans.Single().StopPrice == 3910.5m &&
            t.Seek(19).Snapshot.Plans.Single().CancelledUtc == before.CutUtc &&
            t.Seek(20).Snapshot.Plans.Single().CancelledUtc == null &&
            t.Seek(22).Snapshot.Plans.Length == 2 && t.Seek(23).Snapshot.Plans.Single().Id == before.Selected &&
            t.Seek(24).Snapshot.Plans.Length == 2 && t.Seek(25).Snapshot.Band == null,
            "preview, commit, cancellation, selective deletion, undo, area removal");
        Check(t.Events[27].Cursor == new CursorInfo(null, null), "masked future has no pointed market data");
        Check(t.Seek(14, corrupt: Scenario.After).Origin == Scenario.Before,
            "truncated checkpoint ignored, valid earlier checkpoint plus complete changes suffices");

        // A valid picture cannot attest to the hidden undo state.
        Check(after.Undo.Available && after.Undo.Steps[0].Length == 1, "the source really has a nonempty undo history");
        var wrongUndo = after with { Undo = after.Undo with { Steps = [[]] } };
        player.Restore(wrongUndo);
        Check(Raster.DifferentPixels(t.Golden(Scenario.After), player.Paint()) == 0 &&
            Timeline.Fingerprint(player.Observe()) != t.Events[Scenario.After].StateHash,
            "nonvisual undo data can differ while pixels match");

        // A pointer excursion can leave the start and end checkpoints identical.
        player.Restore(before);
        var start = player.Paint();
        player.PointAt(8, 39118);
        var middle = player.Paint();
        player.PointAt(9, 39153);
        var end = player.Paint();
        Check(Raster.DifferentPixels(start, middle) > 0 && Raster.DifferentPixels(start, end) == 0 &&
            Timeline.Fingerprint(player.Observe()) == Timeline.Fingerprint(before),
            "a lost round trip between two checkpoints is not recoverable from the endpoints");

        // Poison future data to confirm neither the mask nor the selected plan leaks it back.
        var changed = bars.Select(b => b.OpenUtc < before.CutUtc ? b : b with
        {
            Open = 39120, High = 39220, Low = 39070, Close = 39200, Volume = 99999,
            Levels = new Dictionary<int, (int, int)> { [39200] = (123, 99876) }
        }).ToArray();
        using var other = new ChartFixture(changed);
        other.Restore(before);
        Check(Raster.DifferentPixels(t.Golden(Scenario.Before), other.Paint()) == 0,
            "changing all future candles leaves the earlier image unchanged");
        other.Restore(t.Seek(13).Snapshot);
        Check(Raster.DifferentPixels(t.Golden(13), other.Paint()) > 0,
            "positive control: on stepping forward the changed candle is visible");

        // A changed drawing backend may disagree with a perfect semantic checkpoint.
        player.Restore(before);
        var correct = player.Paint();
        var buffer = player.Commands(correct);
        File.WriteAllBytes(Path.Combine(directory, "command-roundtrip-05.png"), player.Png());
        Check(buffer.Direct == 0, "in-memory OFT command buffer matches immediate rendering");
        Console.WriteLine($"Serialized command replay: {buffer.RoundTrip} different pixels");
        File.WriteAllText(Path.Combine(directory, "command-test.json"), JsonSerializer.Serialize(new
        {
            buffer.Length, buffer.Direct, buffer.RoundTrip
        }));
    }
}
