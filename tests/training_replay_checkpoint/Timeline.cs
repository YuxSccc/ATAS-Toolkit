using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal sealed record Event(int Sequence, int ElapsedMs, int Segment, string Action,
    DateTime KnownUntilUtc, CursorInfo Cursor, JsonObject Changes, string StateHash, string PixelsHash,
    string? Checkpoint, string? ReferenceImage);

internal sealed class Timeline(string directory)
{
    private readonly List<Event> _events = [];
    private readonly List<byte[]> _golden = [];
    private JsonObject? _lastObserved;
    private string Log => Path.Combine(directory, "events.jsonl");
    public IReadOnlyList<Event> Events => _events;
    public byte[] Golden(int i) => _golden[i];
    public int Count => _events.Count;
    public long LogBytes => new FileInfo(Log).Length;
    public List<int> PngSizes { get; } = [];
    public static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    public static string Fingerprint(State s) => Digest(JsonSerializer.SerializeToUtf8Bytes(s));

    public void Add(int ms, string action, ChartFixture source, bool checkpoint)
    {
        int i = Count;
        if (i > 0 && ms <= _events[^1].ElapsedMs) throw new InvalidOperationException("Clock regressed");
        // Independent read from the source, never from the state accumulated in the player.
        var pixels = source.Paint();
        var actual = source.Observe();
        var observed = JsonSerializer.SerializeToNode(actual)!.AsObject();
        var changes = new JsonObject();
        if (_lastObserved != null)
        {
            foreach (var (name, value) in observed)
                if (!JsonNode.DeepEquals(value, _lastObserved[name])) changes.Add(name, value?.DeepClone());
        }
        _lastObserved = observed;
        int segment = i == 0 ? 1 : _events[^1].Segment + (actual.CutUtc < _events[^1].KnownUntilUtc ? 1 : 0);
        string? stateFile = checkpoint ? $"state-{i:00}.json" : null;
        string? reference = checkpoint ? $"source-{i:00}.png" : null;
        if (checkpoint)
        {
            File.WriteAllBytes(Path.Combine(directory, stateFile!), JsonSerializer.SerializeToUtf8Bytes(actual));
            var png = source.Png();
            File.WriteAllBytes(Path.Combine(directory, reference!), png);
            PngSizes.Add(png.Length);
        }
        _golden.Add(pixels);
        _events.Add(new(i, ms, segment, action, actual.CutUtc, source.PointedAt(), changes,
            Fingerprint(actual), Digest(pixels), stateFile, reference));
    }

    public void Close()
    {
        File.WriteAllLines(Log, _events.Select(e => JsonSerializer.Serialize(e)), new UTF8Encoding(false));
        LoadLog();
    }

    public void LoadLog()
    {
        _events.Clear();
        _lastObserved = null;
        foreach (var line in File.ReadLines(Log))
        {
            var e = JsonSerializer.Deserialize<Event>(line)!;
            if (e.Sequence != Count || (Count > 0 && e.ElapsedMs <= _events[^1].ElapsedMs) ||
                (e.Checkpoint != null && e.Checkpoint != $"state-{Count:00}.json") ||
                (e.ReferenceImage != null && e.ReferenceImage != $"source-{Count:00}.png"))
                throw new InvalidDataException($"Corrupt or noncontiguous test log at {Count}");
            _events.Add(e);
        }
        if (Count == 0) throw new InvalidDataException("Empty scenario");
    }

    public static void Apply(JsonObject target, Event item)
    {
        foreach (var (key, value) in item.Changes) target[key] = value?.DeepClone();
    }

    public JsonObject? ReadCheckpoint(int i, bool simulateTruncation = false)
    {
        var e = _events[i];
        if (e.Checkpoint == null) return null;
        string path = Path.Combine(directory, e.Checkpoint);
        if (!File.Exists(path)) return null;
        var bytes = File.ReadAllBytes(path);
        if (simulateTruncation) bytes = bytes[..(bytes.Length / 2)];
        return Digest(bytes) == e.StateHash ? JsonNode.Parse(bytes)!.AsObject() : null;
    }

    // Seeking is causal. No later checkpoint or final book is allowed to fill earlier gaps.
    public (int Origin, State Snapshot) Seek(int i, int corrupt = -1)
    {
        for (int j = i; j >= 0; --j)
        {
            var state = ReadCheckpoint(j, j == corrupt);
            if (state == null) continue;
            for (int k = j + 1; k <= i; k++) Apply(state, _events[k]);
            var restored = state.Deserialize<State>()!;
            if (Fingerprint(restored) != _events[i].StateHash) throw new InvalidDataException($"Unverified state {i}");
            return (j, restored);
        }
        throw new InvalidDataException("No usable prior checkpoint");
    }

    public Event At(int elapsedMs) => _events.Last(e => e.ElapsedMs <= elapsedMs);
}
