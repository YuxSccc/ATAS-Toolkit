using System.IO;
using System.Text.Json;
using TrainingPlanExport;
using static Program;

internal sealed partial class ChartFixture
{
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
        chart.Press("Record");
        chart.Paint();
        var rec = (RecordingSession)chart.Read("_recording")!;
        Check(rec.Running && !rec.WithAudio, "explicit silent record");
        chart.Press("Long");
        await chart.Settle();
        chart.Place(11, 39160);
        await chart.Settle();
        chart.DragStop(39105, 39115);
        await chart.Settle();
        chart.Release();
        await chart.Settle();
        chart.Zone.TrueFirstPrice += 1;
        chart.Zone.TrueSecondPrice += 1;
        chart.PointAt(9, 39163);
        chart.View.OffsetX++;
        chart.Set("_nextCheck", 0L);
        await Task.Delay(450);
        chart.Paint();
        File.WriteAllBytes(Path.Combine(output, "recording-panel.png"), chart.Png());
        chart.Press("Bookmark");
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
        Check(rec.Fault == "" && !Directory.EnumerateFiles(rec.DirectoryPath, "*.wav").Any(),
            "silent recording closed, no audio files");
        var events = File.ReadLines(Path.Combine(rec.DirectoryPath, "events.jsonl"))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        string Kind(JsonElement e) => e.GetProperty("kind").GetString()!;
        JsonElement Data(JsonElement e) => e.GetProperty("data");
        var kinds = events.Select(Kind).ToArray();
        Check(kinds[0] == "session" && kinds[^1] == "stop" &&
            events.Select((e, i) => e.GetProperty("seq").GetInt32() == i+1).All(ok => ok) &&
            events.Zip(events.Skip(1)).All(pair => pair.Second.GetProperty("ms").GetInt64() >= pair.First.GetProperty("ms").GetInt64()),
            "ordered timestamped events including clean close");
        if (kinds.Any(k => k.EndsWith("error")))
            throw new InvalidDataException(string.Join("\n", events.Where(e => Kind(e).EndsWith("error"))));
        var points = events.Where(e => Kind(e) == "checkpoint").Select(Data).ToList();
        Check(points.Select(e => e.GetProperty("reason").GetString()).ToHashSet()
            .IsSupersetOf(["start","periodic","bookmark","rewind","pause","resume","stop"]),
            "periodic, boundary and user checkpoints");
        Check(points.First().GetProperty("state").GetProperty("drawings")[0].GetProperty("id").GetString() == "before" &&
            points.Last().GetProperty("state").GetProperty("drawings").GetArrayLength() == 0,
            "existing drawing recorded, removal confirmed");
        Check(events.Where(e => Kind(e) == "comparison").Select(Data).Any(d => d.GetProperty("inspect").GetBoolean()),
            "unannounced changes flagged before correction");
        Check(Array.IndexOf(kinds, "pause") + 1 == Array.IndexOf(kinds, "resume"), "no chart events while paused");
        JsonElement StateAt(string reason) => points.Single(p => p.GetProperty("reason").GetString() == reason)
            .GetProperty("state");
        var paused = StateAt("pause");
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
        var bookmark = Array.IndexOf(kinds, "bookmark");
        Check(bookmark >= 0 && points.Any(p => p.GetProperty("reason").GetString() == "bookmark") &&
              events[bookmark].GetProperty("activeMs").GetInt64() == events[bookmark].GetProperty("ms").GetInt64(),
            "bookmark and checkpoint share the recording timeline");
        Check(kinds.Contains("plans") && kinds.Contains("pointer") && kinds.Contains("rewind") && kinds.Contains("bookmark"),
            "simulation, pointer, rewind and bookmark events");
        Check(events.Where(e => Kind(e) == "tool").Select(Data)
            .Any(t => t.GetProperty("preview").ValueKind == JsonValueKind.Object &&
                      t.GetProperty("preview").GetProperty("stopPrice").GetDecimal() == 3911.5m),
            "short drag preview survives throttling");
        var capturedBars = events.Where(e => Kind(e) == "bars").SelectMany(e => Data(e).EnumerateArray()).ToArray();
        Check(capturedBars.Select(b => b.GetProperty("openUtc").GetDateTime()).Distinct().Count() == capturedBars.Length,
            "no duplicate bars across rewind, bookmark and resume");
        Check(capturedBars.Length > 0 && capturedBars.Max(e => e.GetProperty("index").GetInt32()) == 12 &&
            capturedBars.All(e => e.GetProperty("levels").GetArrayLength() > 0), "visible historical levels without future candles");
        Check(kinds.Contains("frame") && events.Where(e => Kind(e) == "frame")
            .All(e => File.Exists(Path.Combine(rec.DirectoryPath, Data(e).GetProperty("file").GetString()!))),
            "only detached chart samples saved");
        Console.WriteLine(rec.DirectoryPath);
        chart._indicator.ScreenshotSeconds = 0;
        chart.Press("Record");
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
