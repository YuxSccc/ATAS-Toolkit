using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace TrainingPlanExport;

// A session spans multiple recording runs. Wall time keeps advancing during pauses.
// No ATAS object crosses the queue: payloads are immutable observations and detached frames.
internal sealed class RecordingSession
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed record Entry(long Seq, long Ms, int Segment, DateTime Utc, string Kind, long ActiveMs, object Data);
    private readonly object _gate = new();
    private readonly Channel<Entry> _queue = Channel.CreateBounded<Entry>(
        new BoundedChannelOptions(2048) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool _withAudio;
    internal delegate RecordingAudio StartAudio(string path, Action<string, object> log, CancellationToken token);
    private readonly StartAudio _startAudio;
    private CancellationTokenSource? _micToken;
    private sealed class SoundRun(int segment)
    {
        public int Segment = segment;
        public bool ErrorReported;
    }
    private SoundRun? _soundRun;
    private Task _audioTask = Task.CompletedTask;
    private RecordingAudio? _microphone;
    private int _audioIndex, _segment = 1;
    private long _sequence, _pausedAtMs, _totalPausedMs;
    private int _skipped, _pendingImages, _frames, _frameErrors;
    private volatile bool _paused, _stopping;
    private volatile string _fault = "", _audioStatus = "", _imageError = "";
    public string DirectoryPath { get; }
    public Task Completion { get; }
    public bool Paused => _paused;
    public bool Running => !_paused && !_stopping && _fault.Length == 0;
    public bool WithAudio => _withAudio;
    public string AudioStatus => _audioStatus;
    public string ImageError => _imageError;
    public string Fault => _fault;
    public long ElapsedMs => (long)Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
    // Keep wall time for audio alignment, and a separate running time for the panel and bookmarks.
    public long ActiveMs { get { lock (_gate) return ActiveAt(ElapsedMs); } }
    private long ActiveAt(long ms) => (_paused ? _pausedAtMs : ms) - _totalPausedMs;
    public int Segment => Volatile.Read(ref _segment);

    // Resolve on each new recording. An open session always keeps its original directory.
    internal static string ResolveRoot(string? chartOverride, string localAppData)
    {
        if (!string.IsNullOrWhiteSpace(chartOverride))
            return Environment.ExpandEnvironmentVariables(chartOverride.Trim());

        var home = Path.Combine(localAppData, "AtasTrainingReplay");
        var preference = Path.Combine(home, "RecordingDirectory.txt");
        string value;
        try { value = File.ReadAllText(preference).Trim(); }
        catch (FileNotFoundException) { value = ""; }
        catch (DirectoryNotFoundException) { value = ""; }
        if (value.Length == 0) return Path.Combine(home, "Sessions");

        // Require a drive path for automatic defaults. Never accept UNC or device paths here.
        // A missing drive or invalid preference must not silently switch back to the system disk.
        var root = Environment.ExpandEnvironmentVariables(value);
        if (!Path.IsPathFullyQualified(root) ||
            !char.IsAsciiLetter(root[0]) || root[1] != ':' || root.Contains('\n') || root.Contains('\r'))
            throw new InvalidDataException("请检查 RecordingDirectory.txt，需填写一行本机绝对路径。");
        return Path.GetFullPath(root);
    }

    public RecordingSession(string root, object chart, bool audio, StartAudio? startAudio = null)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw new ArgumentException("请设置本机录制目录的完整路径。");
        var now = DateTime.UtcNow;
        var sessionId = Guid.NewGuid().ToString("N");
        var prefix = now.AddHours(8).ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
        DirectoryPath = Path.Combine(root, prefix + "_" + sessionId[..8]);
        _withAudio = audio;
        _startAudio = startAudio ?? RecordingAudio.Start;
        Post("session", new
        {
            schema = 1, sessionId, chart, audio, startedUtc = now,
            stopwatchTicks = _start, stopwatchFrequency = Stopwatch.Frequency, displayOffsetMinutes = 480
        });
        Completion = Task.Run(Drain);
        BeginAudio();
    }

    private bool Post(string kind, object data, int? segment = null, bool final = false)
    {
        lock (_gate)
        {
            if ((!final && (_stopping || _paused)) || _fault.Length > 0) return false;
            var ms = ElapsedMs;
            var next = new Entry(++_sequence, ms, segment ?? _segment, DateTime.UtcNow, kind, ActiveAt(ms), data);
            if (_queue.Writer.TryWrite(next)) return true;
            // A missing event must never be mistaken for a clean interval.
            _skipped++;
            _fault = "写入队列已满，录制已停止";
            EndAudio();
            _queue.Writer.TryComplete();
            return false;
        }
    }

    public bool Emit(string kind, object data) => Post(kind, data);
    public void Rewind(DateTime? from, DateTime? to)
    {
        if (!Running) return;
        Interlocked.Increment(ref _segment);
        if (_soundRun != null) Volatile.Write(ref _soundRun.Segment, _segment);
        Emit("rewind", new { from, to });
    }

    public void Pause(string reason)
    {
        lock (_gate)
        {
            if (!Running) return;
            _pausedAtMs = ElapsedMs;
            _paused = true;
            Post("pause", new { reason }, final: true);
        }
        EndAudio();
    }

    // Commit the new baseline before accepting input or reopening the microphone.
    public bool Resume(object comparison, object checkpoint)
    {
        lock (_gate)
        {
            if (!_paused || _stopping || _fault.Length > 0) return false;
            _totalPausedMs += ElapsedMs - _pausedAtMs;
            _segment++;
            _paused = false;
            if (!Post("resume", new { }) || !Post("comparison", comparison) || !Post("checkpoint", checkpoint))
                return false;
            BeginAudio();
            return true;
        }
    }

    public void Stop(string reason)
    {
        lock (_gate)
        {
            if (_stopping) return;
            _stopping = true;
        }
        EndAudio();
        _ = Finish(reason);
    }

    private async Task Finish(string reason)
    {
        try { await _audioTask.ConfigureAwait(false); }
        finally
        {
            Post("stop", new { reason, skipped = _skipped }, final: true);
            _queue.Writer.TryComplete();
        }
    }

    private void BeginAudio()
    {
        if (!_withAudio || !Running) return;
        var source = new CancellationTokenSource();
        _micToken = source;
        var token = source.Token;
        var previous = _audioTask;
        var index = ++_audioIndex;
        var segment = _segment;
        var run = _soundRun = new SoundRun(segment);
        _audioStatus = "开麦中";
        _audioTask = Task.Run(async () =>
        {
            try
            {
                await previous.ConfigureAwait(false);
                await _ready.Task.WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                string file = $"mic-{index:D3}.wav";
                using var mic = _startAudio(Path.Combine(DirectoryPath, file), (kind, data) =>
                {
                    if (kind == "audio_error") run.ErrorReported = true;
                    if (index == Volatile.Read(ref _audioIndex) && !token.IsCancellationRequested)
                    {
                        if (kind == "audio_start") _audioStatus = "麦开";
                        if (kind == "audio_error") _audioStatus = "麦失败";
                    }
                    Post(kind, data, Volatile.Read(ref run.Segment), final: true);
                }, token);
                Volatile.Write(ref _microphone, mic);
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (index == Volatile.Read(ref _audioIndex)) _audioStatus = "麦失败";
                if (!run.ErrorReported)
                    Post("audio_error", new { error = error.GetBaseException().Message, index }, segment, final: true);
            }
            finally
            {
                Volatile.Write(ref _microphone, null);
                Interlocked.CompareExchange(ref _micToken, null, source);
                source.Dispose();
            }
        });
    }

    private void EndAudio()
    {
        var source = Interlocked.Exchange(ref _micToken, null);
        try { source?.Cancel(); } catch (ObjectDisposedException) { }
        try { Volatile.Read(ref _microphone)?.RequestStop(); } catch (ObjectDisposedException) { }
    }

    public void Frame(Func<CapturedFrame> capture, Func<Task<CapturedFrame>>? fallback = null, bool windowFirst = false)
    {
        if (!Running) return;
        if (Interlocked.CompareExchange(ref _pendingImages, 1, 0) != 0)
        {
            Emit("frame_skipped", new { reason = "busy" });
            return;
        }
        if (windowFirst && fallback != null)
        {
            _ = WindowFrame(fallback, Segment, "");
            return;
        }
        try
        {
            var frame = capture();
            if (Post("frame", frame)) return;
            frame.Dispose();
        }
        catch (Exception error)
        {
            if (fallback != null)
            {
                _ = WindowFrame(fallback, Segment, error.GetBaseException().Message);
                return;
            }
            _imageError = error.GetBaseException().Message;
            Emit("frame_error", new { error = _imageError });
        }
        Volatile.Write(ref _pendingImages, 0);
    }

    private async Task WindowFrame(Func<Task<CapturedFrame>> capture, int segment, string renderError)
    {
        try
        {
            var frame = await capture().ConfigureAwait(false);
            lock (_gate)
            {
                if (segment == _segment && Post("frame", frame, segment)) return;
            }
            frame.Dispose();
        }
        catch (Exception e)
        {
            lock (_gate)
            {
                if (Running && segment == _segment)
                {
                    _imageError = e.GetBaseException().Message;
                    Emit("frame_error", new { error = _imageError, renderError });
                }
            }
        }
        Volatile.Write(ref _pendingImages, 0);
    }

    private async Task Drain()
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            using var stream = new FileStream(Path.Combine(DirectoryPath, "events.jsonl"), FileMode.CreateNew,
                FileAccess.Write, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false), 16384);
            _ready.TrySetResult();
            while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_queue.Reader.TryRead(out var e))
                {
                    var row = e;
                    if (e.Data is CapturedFrame frame)
                    {
                        using (frame)
                        {
                            try
                            {
                                var file = $"chart-{e.Seq:D7}.png";
                                frame.SavePng(Path.Combine(DirectoryPath, file));
                                row = e with { Data = new { file, frame.Source, frame.Width, frame.Height,
                                    frame.SystemRelativeTicks, frame.Context } };
                                _imageError = "";
                            }
                            catch (Exception error)
                            {
                                _imageError = error.GetBaseException().Message;
                                row = e with { Kind = "frame_error", Data = new { error = _imageError } };
                            }
                            finally { Volatile.Write(ref _pendingImages, 0); }
                        }
                    }
                    if (row.Kind == "frame") ++_frames;
                    if (row.Kind == "frame_error") ++_frameErrors;
                    await writer.WriteLineAsync(JsonSerializer.Serialize(row, Json)).ConfigureAwait(false);
                }
                await writer.FlushAsync().ConfigureAwait(false);
            }
            var summary = new { completed = _fault.Length == 0, error = _fault, skipped = _skipped,
                events = _sequence, segments = _segment, frames = _frames, frameErrors = _frameErrors, endedUtc = DateTime.UtcNow };
            await File.WriteAllTextAsync(Path.Combine(DirectoryPath, "summary.json"),
                JsonSerializer.Serialize(summary, Json)).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _fault = "录制写入失败：" + e.GetBaseException().Message;
            _ready.TrySetCanceled();
            EndAudio();
            _queue.Writer.TryComplete();
            while (_queue.Reader.TryRead(out var item))
                if (item.Data is CapturedFrame frame) frame.Dispose();
        }
    }
}
