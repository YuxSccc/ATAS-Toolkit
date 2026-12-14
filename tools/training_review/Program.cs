using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

// Standalone, read-only inspector. No ATAS references, plugin loading or UI automation.
internal static class Program
{
    private static readonly JsonSerializerOptions Pretty = new(JsonSerializerDefaults.Web)
        { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length is < 2 or > 3)
                throw new ArgumentException("TrainingReview <session directory> <elapsed ms | hh:mm:ss.fff | end> [new output directory]");
            var root = Path.GetFullPath(args[0]);
            long target = args[1] == "end" ? long.MaxValue : args[1].Contains(':')
                ? checked((long)TimeSpan.Parse(args[1], CultureInfo.InvariantCulture).TotalMilliseconds)
                : long.Parse(args[1], CultureInfo.InvariantCulture);
            ArgumentOutOfRangeException.ThrowIfNegative(target);
            var log = Inspect(root, target);
            string path = args.Length == 3 ? Path.GetFullPath(args[2]) :
                Path.Combine(root, "review", $"{log.LastMs}-{Guid.NewGuid():N}");
            if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
                throw new IOException("输出目录必须为空，已保留现有内容。");
            Directory.CreateDirectory(path);
            var png = Path.Combine(path, "reconstruction.png");
            bool ready = !log.Paused && !log.NeedsCheckpoint;
            if (ready) ReviewChart.Draw(log, png);
            var output = new
            {
                requestedMs = target == long.MaxValue ? (long?)null : target,
                log.LastMs, log.LastSeq, log.Segment, log.CheckpointMs, log.Paused, log.Stopped, log.NeedsCheckpoint,
                log.Session, log.State, log.LastFrame, log.AudioStart,
                audioOffsetMs = log.AudioOffset(target), log.Bookmark, log.Findings,
                visibleBars = log.Bars.Values.Where(b => b.Num("index") >= log.View.Num("first") &&
                    b.Num("index") <= log.View.Num("lastKnown")).OrderBy(b => b.Num("index")).ToArray(),
                reconstruction = ready ? "reconstruction.png" : null
            };
            using var json = new FileStream(Path.Combine(path, "state.json"), FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(json, output, Pretty);
            Console.WriteLine(path);
            Console.WriteLine($"{log.LastMs} ms, segment {log.Segment}, {log.Findings.Count} notices" +
                (ready ? ", reconstructed view" : ", paused or missing checkpoint: last known state only"));
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    private static Review Inspect(string root, long target)
    {
        using var file = new FileStream(Path.Combine(root, "events.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file);
        var log = new Review();
        bool reachedLaterEvent = false;
        while (reader.ReadLine() is { } line)
        {
            JsonObject row;
            try { row = JsonNode.Parse(line)!.AsObject(); }
            catch (JsonException)
            {
                log.Findings.Add($"Unreadable event after {log.LastSeq}");
                log.NeedsCheckpoint = true;
                continue;
            }
            var ms = row["ms"]!.GetValue<long>();
            if (ms > target)
            {
                reachedLaterEvent = true;
                break;
            }
            long seq = row["seq"]!.GetValue<long>();
            if (seq != log.LastSeq + 1)
            {
                log.Findings.Add($"Event gap between {log.LastSeq} and {seq}");
                log.NeedsCheckpoint = true;
                log.LastFrame = null;
                log.Bookmark = null;
                log.AudioStart = null;
            }
            if (ms < log.LastMs || seq <= log.LastSeq) throw new InvalidDataException("记录序列乱序。");
            log.LastMs = ms;
            log.LastSeq = seq;
            int segment = row["segment"]!.GetValue<int>();
            var kind = row.Text("kind");
            if (!kind.StartsWith("audio_", StringComparison.Ordinal)) log.Segment = segment;
            var data = row["data"]!;
            switch (kind)
            {
                case "session":
                    log.Session = data.AsObject();
                    if (data.Num("schema") != 1) throw new InvalidDataException("不支持这个录制版本。");
                    break;
                case "pause": log.Paused = true; log.AudioStart = null; break;
                case "resume":
                case "rewind":
                    log.Paused = false;
                    log.NeedsCheckpoint = true;
                    log.LastFrame = null;
                    log.Bookmark = null;
                    break;
                case "stop": log.Stopped = true; break;
                case "frame": log.LastFrame = row; break;
                case "audio_start": log.AudioStart = row; break;
                case "audio_end":
                    if (log.AudioStart?["data"]?.Text("file") == data.Text("file")) log.AudioStart = null;
                    break;
                case "bookmark": log.Bookmark = row; break;
                case "checkpoint":
                    log.CheckpointMs = ms;
                    log.NeedsCheckpoint = false;
                    log.Paused = false;
                    log.State = data["state"]!.DeepClone().AsObject();
                    break;
                case "comparison":
                    if (data.Flag("inspect")) log.Findings.Add($"At {ms} ms check {data["changed"]}");
                    break;
                case "pointer": log.State["pointer"] = data["pointer"]?.DeepClone(); break;
                case "view":
                case "tool":
                case "indicators":
                case "warnings": log.State[kind] = data.DeepClone(); break;
                case "drawings":
                case "plans": ApplyChanges(log, kind, data); break;
                case "bars":
                    foreach (var b in data.AsArray().OfType<JsonObject>())
                        log.Bars[(int)b.Num("index")] = b;
                    break;
                case "anchors":
                    foreach (var (time, index) in data.AsObject())
                        log.Anchors[DateTime.Parse(time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)] =
                            index!.GetValue<int>();
                    break;
                case "sample_error":
                case "audio_error":
                case "footprint_unavailable":
                case "frame_error":
                case "frame_skipped": log.Findings.Add($"{ms} ms {kind} {data.ToJsonString()}"); break;
            }
        }
        if (log.Session.Count == 0 || log.State["view"] == null)
            throw new InvalidDataException("这个时刻还没有可用的起始检查点。");
        if (target != long.MaxValue && target > log.LastMs && log.Stopped)
            log.Findings.Add("Requested time is after stop. Returned the last recorded state.");
        if (!reachedLaterEvent && target > log.LastMs && !log.Stopped)
            log.Findings.Add("Open or incomplete session. Last observed state only.");
        if (log.NeedsCheckpoint) log.Findings.Add("Waiting for an authoritative checkpoint. State may be stale.");
        return log;
    }

    private static void ApplyChanges(Review log, string kind, JsonNode change)
    {
        var map = log.State.ArrayOf(kind).ToDictionary(item => item.Text("id"));
        foreach (var item in change.ArrayOf("upsert")) map[item.Text("id")] = item;
        foreach (var id in change["removed"]!.AsArray()) map.Remove(id!.GetValue<string>());
        var ordered = new JsonArray();
        foreach (var id in change["order"]!.AsArray())
        {
            if (map.TryGetValue(id!.GetValue<string>(), out var item)) ordered.Add(item.DeepClone());
            else log.Findings.Add($"Missing {kind} item at {log.LastMs} ms");
        }
        log.State[kind] = ordered;
    }

    internal static string Text(this JsonNode node, string key) => node[key]?.GetValue<string>() ?? "";
    internal static double Num(this JsonNode node, string key) => node[key]?.GetValue<double>() ?? 0;
    internal static bool Flag(this JsonNode node, string key) => node[key]?.GetValue<bool>() ?? false;
    internal static IEnumerable<JsonObject> ArrayOf(this JsonNode node, string key) =>
        node[key]?.AsArray().OfType<JsonObject>() ?? [];
}

internal sealed class Review
{
    public JsonObject State = new(), Session = new();
    public JsonObject View => State["view"]!.AsObject();
    public long LastMs, LastSeq, CheckpointMs;
    public int Segment;
    public bool Paused, Stopped, NeedsCheckpoint;
    public JsonObject? LastFrame, AudioStart, Bookmark;
    public readonly Dictionary<int, JsonObject> Bars = [];
    public readonly Dictionary<DateTime, int> Anchors = [];
    public readonly List<string> Findings = [];

    public long? AudioOffset(long requested)
    {
        if (AudioStart?["data"] is not JsonObject start || Paused || NeedsCheckpoint || Stopped) return null;
        double frequency = Session.Num("stopwatchFrequency");
        if (frequency <= 0 || start.Num("stopwatchFrequency") != frequency) return null;
        double offset = (start.Num("stopwatchTicks") - Session.Num("stopwatchTicks")) * 1000 / frequency;
        long position = requested == long.MaxValue ? LastMs : requested;
        return Math.Max(0, (long)Math.Round(position - offset));
    }
}
