using System.IO;
using System.Text.Json;
using System.Windows.Input;
using TrainingPlanExport;
using static Program;

internal sealed partial class ChartFixture
{
    private sealed class KeyboardSource : System.Windows.PresentationSource
    {
        public override System.Windows.Media.Visual RootVisual { get; set; } = null!;
        protected override System.Windows.Media.CompositionTarget GetCompositionTargetCore() => null!;
        public override bool IsDisposed => false;
    }

    private bool UndoByKey() => PlanKey(Key.Z, ModifierKeys.Control);

    public void DeleteSelected() => Check(PlanKey(Key.Delete, ModifierKeys.None), "selected plan deleted by key");

    private bool PlanKey(Key code, ModifierKeys modifiers)
    {
        var source = new KeyboardSource();
        var key = new KeyEventArgs(Keyboard.PrimaryDevice, source, 1, code) { RoutedEvent = Keyboard.KeyDownEvent };
        var up = new KeyEventArgs(Keyboard.PrimaryDevice, source, 2, code) { RoutedEvent = Keyboard.KeyUpEvent };
        bool handled = _indicator.ProcessChartKey(key, modifiers, null, false);
        bool released = _indicator.ProcessKeyUp(up);
        if (handled != released || key.Handled != handled || up.Handled != released)
            throw new InvalidOperationException("Inconsistent undo routing");
        return handled;
    }

    private static void CheckRecordingLocation(string output)
    {
        var local = Path.Combine(output, "locations", Guid.NewGuid().ToString("N"));
        var home = Path.Combine(local, "AtasTrainingReplay");
        var preference = Path.Combine(home, "RecordingDirectory.txt");
        var legacy = Path.Combine(home, "Sessions");
        var selected = Path.Combine(local, "custom location", "Sessions");
        Check(RecordingSession.ResolveRoot(null, local) == legacy && !Directory.Exists(home),
            "first run keeps the original path without creating folders");
        Directory.CreateDirectory(home);
        Check(RecordingSession.ResolveRoot("", local) == legacy, "existing unconfigured profile keeps its path");
        File.WriteAllText(preference, "  " + selected + Environment.NewLine);
        Check(RecordingSession.ResolveRoot(" ", local) == selected && !Directory.Exists(selected),
            "blank chart property inherits the per-user recording directory");
        File.WriteAllText(preference, "relative");
        Check(RecordingSession.ResolveRoot(selected, local) == selected, "chart path wins over the machine default");
        foreach (string invalid in new[] { "relative", @"\\host\share", selected + "\n" + legacy })
        {
            File.WriteAllText(preference, invalid);
            try
            {
                RecordingSession.ResolveRoot("", local);
                throw new InvalidOperationException("Invalid preference was accepted");
            }
            catch (InvalidDataException) { }
        }
        File.WriteAllText(preference, "  ");
        Check(RecordingSession.ResolveRoot("", local) == legacy,
            "invalid defaults fail closed and clearing the preference restores the old path");
    }

    public static async Task VerifyRecording(Bar[] bars, string output)
    {
        CheckRecordingLocation(output);
        await RecordingAudioTests.CheckPauseAsync(output);
        var root = Path.Combine(output, "recordings");
        using var chart = new ChartFixture(bars);
        chart._indicator.RecordingDirectory = root;
        chart.Press("Start");
        await chart.Settle();
        chart.Zone = RectangleFor(new("before", bars[6].OpenUtc, 3915.5m, bars[9].OpenUtc, 3915m, true));
        chart.Zone.VisibleOnCurrentTimeFrame = true;
        chart.Paint();
        Check(chart.Read("_recording") == null, "ordinary replay does not record or enable audio");
        chart.Press("RecordWithMic");
        chart.Paint();
        var rec = (RecordingSession)chart.Read("_recording")!;
        Check(rec.Running && rec.WithAudio, "explicit record requests the synthetic microphone");
        chart.Press("ResultsOnly");
        await chart.Settle();
        chart.Press("ResultsOnly");
        await chart.Settle();
        chart.Press("Long");
        await chart.Settle();
        chart.Place(11, 39160);
        await chart.Settle();
        var atPlacement = chart.Observe();
        chart.DragStop(39105, 39110);
        Check(chart.UndoByKey(), "Ctrl+Z consumes an unfinished drag");
        chart.Release();
        await chart.Settle();
        Check(chart.Observe().Plans.SequenceEqual(atPlacement.Plans) && chart.Observe().Undo == atPlacement.Undo,
            "releasing a cancelled preview neither saves nor consumes a step");
        chart.DragStop(39105, 39115);
        await chart.Settle();
        chart.Release();
        await chart.Settle();
        Check(chart.UndoByKey() && chart.Observe().Plans.SequenceEqual(atPlacement.Plans),
            "Ctrl+Z while recording restores the pre-drag stop");
        await chart.Settle();
        chart.DragStop(39105, 39115);
        chart.Release();
        await chart.Settle();
        chart.Zone.TrueFirstPrice += 1;
        chart.Zone.TrueSecondPrice += 1;
        Check(!chart.UndoByKey() && chart.Observe().Plans.Single().StopPrice == 3911.5m,
            "a native rectangle change yields Ctrl+Z even when ATAS consumed the pointer");
        chart.PointAt(9, 39163);
        chart.View.OffsetX++;
        chart.Set("_nextCheck", 0L);
        await Task.Delay(450);
        chart.Paint();
        File.WriteAllBytes(Path.Combine(output, "recording-panel.png"), chart.Png());
        chart.Press("TogglePlans");
        chart.Paint();
        File.WriteAllBytes(Path.Combine(output, "hidden-recording-panel.png"), chart.Png());
        chart.Set("_nextCheck", 0L);
        await Task.Delay(450);
        chart.Press("TogglePlans");
        chart.Paint();
        chart.Press("Next");
        await chart.Settle();
        chart.Press("Back");
        await chart.Settle();
        chart.Press("PauseRecord");
        chart.Paint();
        Check(rec.Paused, "pause without leaving manual replay");
        var frozen = rec.ActiveMs;
        var wall = rec.ElapsedMs;
        chart.View.OffsetX += 30;
        chart.Zone = null;
        chart.PointAt(10, 39120);
        chart._indicator.ProcessMouseMove(chart.Args());
        chart._indicator.ProcessMouseWheel(120);
        chart.Press("Next");
        await chart.Settle();
        await Task.Delay(350);
        chart.Paint();
        Check(rec.ActiveMs == frozen && rec.ElapsedMs >= wall + 300,
            "displayed duration freezes while the session clock continues");
        File.WriteAllBytes(Path.Combine(output, "paused-panel.png"), chart.Png());
        chart.Press("PauseRecord");
        chart.Paint();
        Check(rec.Running && rec.Segment == 3, "rewind and resume start distinct segments");
        await Task.Delay(620);
        Check(rec.ActiveMs >= frozen + 550 && rec.ElapsedMs - rec.ActiveMs >= 300,
            "resuming advances only the active duration");
        chart.Press("EndRecord");
        chart.Paint();
        await rec.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Check(rec.Fault == "" && Directory.EnumerateFiles(rec.DirectoryPath, "*.wav").Count() == 2,
            "microphone recording closed with two synthetic audio files");
        var events = File.ReadLines(Path.Combine(rec.DirectoryPath, "events.jsonl"))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        string Kind(JsonElement e) => e.GetProperty("kind").GetString()!;
        JsonElement Data(JsonElement e) => e.GetProperty("data");
        var kinds = events.Select(Kind).ToArray();
        var edits = events.Where(e => Kind(e) == "action").Select(e => Data(e).GetProperty("action").GetString()).ToList();
        Check(edits.Count(a => a == "ResultsOnly") == 2 && events.Where(e => Kind(e) == "tool").Select(Data)
            .Any(d => d.GetProperty("resultsOnly").GetBoolean()), "recorded overlay follows result-only toggle");
        Check(edits.Contains("CancelDrag") && edits.Count(a => a == "Undo") == 1,
            "recorded actions distinguish committed undo, preview cancellation and native input");
        Check(kinds[0] == "session" && kinds[^1] == "stop" &&
            events.Select((e, i) => e.GetProperty("seq").GetInt32() == i+1).All(ok => ok) &&
            events.Zip(events.Skip(1)).All(pair => pair.Second.GetProperty("ms").GetInt64() >= pair.First.GetProperty("ms").GetInt64()),
            "ordered timestamped events including clean close");
        if (kinds.Any(k => k.EndsWith("error")))
            throw new InvalidDataException(string.Join("\n", events.Where(e => Kind(e).EndsWith("error"))));
        var points = events.Where(e => Kind(e) == "checkpoint").Select(Data).ToList();
        var fill = points[0].GetProperty("state").GetProperty("tool").GetProperty("fillAlpha");
        Check(fill.GetProperty("normal").GetInt32() == 23 && fill.GetProperty("focus").GetInt32() == 46 &&
              fill.GetProperty("cancelled").GetInt32() == 8, "recorded chart preserves plan fill levels");
        Check(points.Select(e => e.GetProperty("reason").GetString()).ToHashSet()
            .IsSupersetOf(["start","periodic","rewind","pause","resume","stop"]),
            "periodic and boundary checkpoints");
        Check(points.First().GetProperty("state").GetProperty("drawings")[0].GetProperty("id").GetString() == "before" &&
            points.Last().GetProperty("state").GetProperty("drawings").GetArrayLength() == 0,
            "existing drawing recorded, removal confirmed");
        Check(events.Where(e => Kind(e) == "comparison").Select(Data).Any(d => d.GetProperty("inspect").GetBoolean()),
            "unannounced changes flagged before correction");
        var chartKinds = kinds.Where(k => !k.StartsWith("audio_", StringComparison.Ordinal)).ToArray();
        Check(Array.IndexOf(chartKinds, "pause") + 1 == Array.IndexOf(chartKinds, "resume"), "no chart events while paused");
        JsonElement StateAt(string reason) => points.Single(p => p.GetProperty("reason").GetString() == reason)
            .GetProperty("state");
        var paused = StateAt("pause");
        var hidden = points.Select(p => p.GetProperty("state"))
            .First(s => s.GetProperty("tool").GetProperty("hidePlans").GetBoolean());
        Check(edits.Count(a => a == "TogglePlans") == 2 &&
            hidden.GetProperty("tool").GetProperty("hidePlans").GetBoolean() &&
            hidden.GetProperty("plans").GetArrayLength() == 1 &&
            !paused.GetProperty("tool").GetProperty("hidePlans").GetBoolean() &&
            hidden.GetProperty("plans")[0].GetProperty("id").GetString() ==
                paused.GetProperty("plans")[0].GetProperty("id").GetString(),
            "a hidden checkpoint retains the plan and its identity across visibility changes");
        var resumed = StateAt("resume");
        var before = paused.GetProperty("view");
        var after = resumed.GetProperty("view");
        Check(after.GetProperty("firstX").GetInt32() == before.GetProperty("firstX").GetInt32() - 30 &&
              after.GetProperty("cut").GetInt32() == before.GetProperty("cut").GetInt32() + 1,
            "resume checkpoint reflects pan and changed replay position");
        Check(paused.GetProperty("drawings").GetArrayLength() == 1 &&
              resumed.GetProperty("drawings").GetArrayLength() == 0,
            "resume checkpoint reflects drawing deleted during pause");
        var resumeIndex = Array.IndexOf(kinds, "resume");
        Check(kinds[resumeIndex + 1] == "comparison" && kinds[resumeIndex + 2] == "checkpoint" &&
              !kinds.Skip(resumeIndex).Contains("drawings"),
            "gap changes become the baseline without a synthetic interaction or late deletion");
        Check(resumed.GetProperty("pointer").ValueKind == JsonValueKind.Null &&
              events[resumeIndex - 1].GetProperty("activeMs").GetInt64() == frozen &&
              events.Zip(events.Skip(1)).All(p => p.First.GetProperty("activeMs").GetInt64() <=
                  p.Second.GetProperty("activeMs").GetInt64()),
            "resume clears pre-pause focus and recorded durations match the panel");
        Check(kinds.Contains("plans") && kinds.Contains("pointer") && kinds.Contains("rewind") &&
            !kinds.Contains("bookmark") && kinds.Count(k => k == "audio_start") == 2,
            "simulation, pointer, rewind and microphone events without bookmarks");
        Check(events.Where(e => Kind(e) == "tool").Select(Data)
            .Any(t => t.GetProperty("preview").ValueKind == JsonValueKind.Object &&
                      t.GetProperty("preview").GetProperty("stopPrice").GetDecimal() == 3911.5m),
            "short drag preview survives throttling");
        var capturedBars = events.Where(e => Kind(e) == "bars").SelectMany(e => Data(e).EnumerateArray()).ToArray();
        Check(capturedBars.Select(b => b.GetProperty("openUtc").GetDateTime()).Distinct().Count() == capturedBars.Length,
            "no duplicate bars across rewind and resume");
        Check(capturedBars.Length > 0 && capturedBars.Max(e => e.GetProperty("index").GetInt32()) == 12 &&
            capturedBars.All(e => e.GetProperty("levels").GetArrayLength() > 0), "visible historical levels without future candles");
        Check(kinds.Contains("frame") && events.Where(e => Kind(e) == "frame")
            .All(e => File.Exists(Path.Combine(rec.DirectoryPath, Data(e).GetProperty("file").GetString()!))),
            "only detached chart samples saved");
        Console.WriteLine(rec.DirectoryPath);
        chart._indicator.ScreenshotSeconds = 0;
        chart.Press("RecordWithMic");
        chart.Paint();
        var noFrames = (RecordingSession)chart.Read("_recording")!;
        for (int i = 0; i < 2; i++)
        {
            chart.Press("PauseRecord");
            chart.Paint();
            long atPause = noFrames.ActiveMs;
            await Task.Delay(85);
            Check(noFrames.Paused && noFrames.ActiveMs == atPause, "repeated pause keeps the clock frozen");
            chart.Press("PauseRecord");
            chart.Paint();
        }
        Check(noFrames.Running && noFrames.Segment == 3 && noFrames.ElapsedMs - noFrames.ActiveMs >= 140,
            "both pauses are excluded from the display clock");
        chart.Press("PauseRecord");
        chart.Paint();
        chart.Press("Exit");
        await noFrames.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Check(chart.Read("_recording") == null && !Directory.EnumerateFiles(noFrames.DirectoryPath, "*.png").Any(),
            "exiting replay stops recording and screenshots can be disabled");
    }
}
