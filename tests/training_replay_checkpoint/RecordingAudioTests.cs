using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TrainingPlanExport;

// Audio samples are synthetic. Only the session integration test writes to the test directory.
internal static class RecordingAudioTests
{
    private sealed class SyntheticInput : RecordingAudio.IInput
    {
        public static readonly long Origin = Stopwatch.Frequency * 100;
        public long Now = Origin;
        public Action? Opening;
        public bool FailReading;
        public bool Started, Stopped, Disposed;
        private int _index;

        public void Open(AutoResetEvent ready) => Opening?.Invoke();
        public void Start() => Started = true;

        public bool TryRead(byte[] destination, bool recycle, out int count)
        {
            if (FailReading) throw new IOException("Synthetic input disconnected");
            if (_index >= 11 || (recycle && _index >= 10))
            {
                count = 0;
                return false;
            }
            Array.Fill(destination, (byte)(++_index));
            if (recycle) Interlocked.Exchange(ref Now, Origin + Stopwatch.Frequency * _index / 10);
            // A returned final buffer can include input that arrived after the requested stop.
            count = recycle ? destination.Length : destination.Length * 3 / 4;
            return true;
        }

        public void Stop() => Stopped = true;
        public void Dispose() => Disposed = true;
    }

    private static void Verify(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    public static RecordingAudio OpenSynthetic(string path, Action<string, object> log, CancellationToken token)
    {
        var source = new SyntheticInput();
        return RecordingAudio.StartCore(Path.GetFileName(path), log, token, source,
            () => File.Open(path, FileMode.CreateNew, FileAccess.Write), () => Volatile.Read(ref source.Now));
    }

    public static void Run()
    {
        CheckSegment(false);
        CheckSegment(true);
        CheckFailures();
        Console.WriteLine("PASS synthetic microphone: WAV header, sample alignment, cutoff, cancellation, failure and disposal");
    }

    public static async Task CheckPauseAsync(string output)
    {
        var timeout = TimeSpan.FromSeconds(5);
        TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Signal();
        var closed = Signal();
        var second = Signal();
        RecordingAudio Open(string path, Action<string, object> log, CancellationToken token)
        {
            var source = new SyntheticInput();
            var name = Path.GetFileName(path);
            return RecordingAudio.StartCore(name, (kind, data) =>
            {
                log(kind, data);
                if (kind == "audio_progress") (name == "mic-001.wav" ? first : second).TrySetResult();
                if (kind == "audio_end" && name == "mic-001.wav") closed.TrySetResult();
            }, token, source, () => File.Open(path, FileMode.CreateNew, FileAccess.Write),
                () => Volatile.Read(ref source.Now));
        }
        var rec = new RecordingSession(Path.Combine(output, "synthetic"), new { }, true, Open);
        try
        {
            await first.Task.WaitAsync(timeout);
            rec.Pause("button");
            await closed.Task.WaitAsync(timeout);
            Verify(rec.Paused && !rec.Emit("wheel", new { delta = 120 }) && !second.Task.IsCompleted,
                "Pause should close the first microphone and reject chart events");
            Verify(rec.Resume(new { reason = "resume" }, new { reason = "resume" }), "Resume failed");
            await second.Task.WaitAsync(timeout);
        }
        finally
        {
            rec.Stop("button");
            await rec.Completion.WaitAsync(timeout);
        }
        var kinds = File.ReadLines(Path.Combine(rec.DirectoryPath, "events.jsonl"))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line).GetProperty("kind").GetString());
        Verify(kinds.SequenceEqual(["session", "audio_start", "audio_progress", "pause", "audio_end",
            "resume", "comparison", "checkpoint", "audio_start", "audio_progress", "audio_end", "stop"]),
            "Checkpoints must precede the new audio segment");
        foreach (var name in new[] { "mic-001.wav", "mic-002.wav" })
            Verify(new FileInfo(Path.Combine(rec.DirectoryPath, name)).Length == 32044, "Unexpected audio duration");
        Console.WriteLine("PASS two synthetic WAV segments, no gap input, resume checkpoint precedes microphone");
    }

    private static void CheckSegment(bool stopByToken)
    {
        using var stream = new MemoryStream();
        using var progressed = new ManualResetEventSlim();
        using var token = new CancellationTokenSource();
        var source = new SyntheticInput();
        var log = new List<(string Name, JsonElement Payload)>();
        byte[]? prefix = null;
        void Log(string name, object payload)
        {
            log.Add((name, JsonSerializer.SerializeToElement(payload)));
            if (name != "audio_progress") return;
            prefix = stream.ToArray();
            progressed.Set();
        }
        using (var audio = RecordingAudio.StartCore("test.wav", Log, token.Token, source,
                   () => stream, () => Volatile.Read(ref source.Now)))
        {
            Verify(progressed.Wait(TimeSpan.FromSeconds(3)), "No synthetic audio progress");
            Interlocked.Exchange(ref source.Now, SyntheticInput.Origin + Stopwatch.Frequency * 21 / 20);
            if (stopByToken) token.Cancel(); else audio.RequestStop();
            Interlocked.Exchange(ref source.Now, SyntheticInput.Origin + Stopwatch.Frequency * 2);
            audio.Dispose(); // A second disposal by the owner must also be safe.
        }

        Verify(source.Started && source.Stopped && source.Disposed, "Input lifetime");
        Verify(log.Select(l => l.Name).SequenceEqual(new[] { "audio_start", "audio_progress", "audio_end" }),
            "Audio event sequence");
        Verify(log[0].Payload.GetProperty("stopwatchTicks").GetInt64() == SyntheticInput.Origin &&
               log[1].Payload.GetProperty("samples").GetInt64() == 16000 &&
               log[2].Payload.GetProperty("samples").GetInt64() == 16800 &&
               log[2].Payload.GetProperty("stopwatchTicks").GetInt64() ==
                    SyntheticInput.Origin + Stopwatch.Frequency * 21 / 20, "Sample count or clock drift");
        Verify(prefix is { Length: 32044 } && BitConverter.ToUInt32(prefix, 40) == 32000,
            "WAV prefix should be readable before closing");
        var wav = stream.ToArray();
        Verify(wav.Length == 33644 && wav.AsSpan(0, 4).SequenceEqual("RIFF"u8) &&
               wav.AsSpan(8, 8).SequenceEqual("WAVEfmt "u8) && wav.AsSpan(36, 4).SequenceEqual("data"u8) &&
               BitConverter.ToUInt32(wav, 4) == wav.Length - 8 && BitConverter.ToUInt32(wav, 40) == wav.Length - 44 &&
               BitConverter.ToUInt16(wav, 20) == 1 && BitConverter.ToUInt16(wav, 22) == 1 &&
               BitConverter.ToUInt32(wav, 24) == 16000 && BitConverter.ToUInt16(wav, 34) == 16 &&
               wav[44] == 1 && wav[32043] == 10 && wav[^1] == 11, "PCM header, order or sample cutoff");
    }

    private static void CheckFailures()
    {
        using var cts = new CancellationTokenSource();
        var opening = new SyntheticInput { Opening = cts.Cancel };
        try
        {
            using var _ = RecordingAudio.StartCore("test.wav", (_, _) => { }, cts.Token, opening,
                () => new MemoryStream(), Stopwatch.GetTimestamp);
            throw new InvalidOperationException("Expected startup cancellation");
        }
        catch (OperationCanceledException) { }
        Verify(!opening.Started && opening.Disposed, "Cancellation while opening must prevent input start");

        var unavailable = new SyntheticInput { Opening = () => throw new IOException("Synthetic open failure") };
        var events = new List<string>();
        try
        {
            using var _ = RecordingAudio.StartCore("test.wav", (name, _) => events.Add(name), CancellationToken.None,
                unavailable, () => new MemoryStream(), Stopwatch.GetTimestamp);
            throw new InvalidOperationException("Expected input startup failure");
        }
        catch (IOException ex) when (ex.Message == "Synthetic open failure") { }
        Verify(unavailable.Disposed && events.SequenceEqual(new[] { "audio_error" }), "Startup failure reporting");
        events.Clear();
        var unplugged = new SyntheticInput { FailReading = true };
        using (RecordingAudio.StartCore("test.wav", (name, _) => events.Add(name), CancellationToken.None,
                   unplugged, () => new MemoryStream(), Stopwatch.GetTimestamp)) { }
        Verify(unplugged.Disposed && events.SequenceEqual(new[] { "audio_start", "audio_error", "audio_end" }),
            "Input disconnection reporting and cleanup");
    }
}
