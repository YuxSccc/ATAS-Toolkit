using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TrainingPlanExport;

/// <summary>
/// One explicitly requested microphone segment. The worker owns the WinMM device and the WAV.
/// Start and Dispose wait for setup/teardown and belong on the recorder's background thread.
/// RequestStop can be called directly from the chart to delimit the segment before disk I/O.
/// </summary>
internal sealed class RecordingAudio : IDisposable
{
    internal const int SampleRate = 16_000;
    internal const int BlockBytes = SampleRate * sizeof(short) / 10;
    private const int HeaderBytes = 44;
    private readonly AutoResetEvent _ready = new(false);
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _worker;
    private readonly Func<long> _now;
    private long _stop;

    public static RecordingAudio Start(string wavPath, Action<string, object> log) =>
        Start(wavPath, log, CancellationToken.None);

    public static RecordingAudio Start(string wavPath, Action<string, object> log, CancellationToken token) =>
        StartCore(Path.GetFileName(wavPath), log, token, new WaveInput(),
            () => new FileStream(wavPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read),
            Stopwatch.GetTimestamp);

    // The same pump can be exercised using a synthetic source, an in-memory file and a virtual clock.
    internal static RecordingAudio StartCore(string file, Action<string, object> log, CancellationToken token,
        IInput input, Func<Stream> open, Func<long> now)
    {
        token.ThrowIfCancellationRequested();
        var segment = new RecordingAudio(file, log, token, input, open, now);
        try { segment._worker.Start(); }
        catch { segment._ready.Dispose(); throw; }
        segment._started.Task.GetAwaiter().GetResult();
        return segment;
    }

    private RecordingAudio(string file, Action<string, object> log, CancellationToken token,
        IInput input, Func<Stream> open, Func<long> now)
    {
        _now = now;
        _worker = new Thread(() => Run(file, log, token, input, open))
            { Name = "Training microphone segment", IsBackground = true };
    }

    public void RequestStop()
    {
        if (Interlocked.CompareExchange(ref _stop, _now(), 0) != 0) return;
        try { _ready.Set(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        RequestStop();
        if (Thread.CurrentThread != _worker) _worker.Join();
    }

    private void Run(string file, Action<string, object> log, CancellationToken token, IInput input, Func<Stream> open)
    {
        long start = 0, samples = 0;
        Exception? failure = null;
        bool announced = false;
        void Emit(string kind, long ticks, string? message = null) =>
            log(kind, new { file, stopwatchTicks = ticks, stopwatchFrequency = Stopwatch.Frequency,
                sampleRate = SampleRate, samples, message });

        try
        {
            using var registration = token.Register(RequestStop);
            token.ThrowIfCancellationRequested();
            using var wav = open();
            WriteHeader(wav, 0);
            try
            {
                using (input)
                {
                    input.Open(_ready);
                    token.ThrowIfCancellationRequested();
                    input.Start();
                    start = _now();
                    token.ThrowIfCancellationRequested();
                    Emit("audio_start", start);
                    announced = true;
                    _started.SetResult();
                    var bytes = new byte[BlockBytes];
                    long lastBlock = start, lastSync = 0;
                    bool draining = false;
                    while (true)
                    {
                        if (!draining && Volatile.Read(ref _stop) != 0)
                        {
                            input.Stop();
                            draining = true;
                        }
                        if (!input.TryRead(bytes, !draining, out var count))
                        {
                            if (draining) break;
                            if (Stopwatch.GetElapsedTime(lastBlock, _now()).TotalSeconds > 5)
                                throw new IOException("麦克风连续 5 秒未返回数据，请检查输入设备。");
                            _ready.WaitOne(200);
                            continue;
                        }
                        if (count < 0 || count > bytes.Length || count % sizeof(short) != 0 || (!draining && count == 0))
                            throw new IOException("麦克风返回的音频块无效。");
                        if (count == 0) continue;
                        lastBlock = _now();
                        var cutoff = Volatile.Read(ref _stop);
                        if (cutoff != 0)
                            count = (int)Math.Min(count, Math.Max(0, Limit(start, cutoff) - samples) * sizeof(short));
                        if (wav.Position + count > (long)uint.MaxValue + 8)
                            throw new IOException("录音达到 WAV 文件大小上限，请开始新片段。");
                        wav.Write(bytes, 0, count);
                        samples += count / sizeof(short);
                        if (samples - lastSync < SampleRate || draining) continue;
                        lastSync = samples;
                        // Keep a readable prefix even if the host exits without disposing the indicator.
                        WriteHeader(wav, samples);
                        Emit("audio_progress", lastBlock);
                    }
                }
            }
            finally
            {
                RequestStop();
                samples = Math.Min(samples, Limit(start, Volatile.Read(ref _stop)));
                long length = HeaderBytes + samples * sizeof(short);
                if (wav.Length > length) wav.SetLength(length);
                WriteHeader(wav, samples);
            }
        }
        catch (Exception ex) { failure = ex; }
        finally
        {
            RequestStop();
            var end = Volatile.Read(ref _stop);
            bool canceled = failure is OperationCanceledException && token.IsCancellationRequested;
            // Do not allow a failing log sink to terminate the process or leave Start blocked.
            try
            {
                if (failure != null && !canceled) Emit("audio_error", end, failure.Message);
                if (announced) Emit("audio_end", end);
            }
            catch (Exception) { }
            _ready.Dispose();
            if (canceled) _started.TrySetCanceled(token);
            else if (failure != null) _started.TrySetException(failure);
        }
    }

    private static long Limit(long start, long stop) =>
        (long)((Int128)Math.Max(0, stop - start) * SampleRate / Stopwatch.Frequency);

    private static void WriteHeader(Stream wav, long samples)
    {
        var bytes = checked((uint)(samples * sizeof(short)));
        wav.Position = 0;
        using var header = new BinaryWriter(wav, Encoding.UTF8, leaveOpen: true);
        header.Write("RIFF"u8);
        header.Write(checked(36u + bytes));
        header.Write("WAVEfmt "u8);
        header.Write(16u);
        header.Write((ushort)1); // PCM
        header.Write((ushort)1); // mono
        header.Write(SampleRate);
        header.Write(SampleRate * sizeof(short));
        header.Write((ushort)sizeof(short));
        header.Write((ushort)16);
        header.Write("data"u8);
        header.Write(bytes);
        wav.Position = HeaderBytes + (long)bytes;
        wav.Flush();
    }

    internal interface IInput : IDisposable
    {
        void Open(AutoResetEvent ready);
        void Start();
        bool TryRead(byte[] destination, bool recycle, out int count);
        void Stop();
    }

    // CALLBACK_EVENT has no managed callback on the driver thread. Headers and samples have
    // fixed unmanaged addresses until waveInReset returns all queued buffers to this worker.
    private sealed class WaveInput : IInput
    {
        private const uint Mapper = 0xFFFFFFFF, CallbackEvent = 0x50000, HeaderDone = 1;
        private static readonly uint HeaderSize = (uint)Marshal.SizeOf<WaveHeader>();
        private static readonly int FlagsOffset = (int)Marshal.OffsetOf<WaveHeader>(nameof(WaveHeader.Flags));
        private readonly nint[] _blocks = new nint[16];
        private nint _device;
        private int _prepared, _next, _queued;
        private bool _reset;
        private SafeHandle? _event;
        private bool _retained;

        public void Open(AutoResetEvent ready)
        {
            var format = new WaveFormat
            {
                FormatTag = 1, Channels = 1, SamplesPerSecond = SampleRate,
                AverageBytesPerSecond = SampleRate * sizeof(short), BlockAlign = sizeof(short), BitsPerSample = 16
            };
            _event = ready.SafeWaitHandle;
            _event.DangerousAddRef(ref _retained);
            Check(waveInOpen(out var handle, Mapper, ref format, _event.DangerousGetHandle(), 0, CallbackEvent),
                "无法打开默认麦克风，请检查系统权限及设备占用");
            _device = handle;
            for (var i = 0; i < _blocks.Length; i++)
            {
                var header = _blocks[i] = Marshal.AllocHGlobal((int)HeaderSize + BlockBytes);
                Marshal.StructureToPtr(new WaveHeader { Data = header + (int)HeaderSize, BufferLength = BlockBytes },
                    header, false);
                Check(waveInPrepareHeader(_device, header, HeaderSize), "无法准备录音缓冲区");
                _prepared++;
                Queue(header);
            }
        }

        public void Start() => Check(waveInStart(_device), "无法启动麦克风");

        private void Queue(nint header)
        {
            Check(waveInAddBuffer(_device, header, HeaderSize), "无法提交录音缓冲区");
            _queued++;
        }

        public bool TryRead(byte[] destination, bool recycle, out int count)
        {
            count = 0;
            if (_queued == 0) return false;
            var ptr = _blocks[_next];
            // A single event can cover several blocks. Check ownership before reading any
            // driver-written byte count, including blocks returned after the original signal.
            if ((Marshal.ReadInt32(ptr, FlagsOffset) & HeaderDone) == 0) return false;
            Thread.MemoryBarrier();
            var header = Marshal.PtrToStructure<WaveHeader>(ptr);
            if (header.BytesRecorded > BlockBytes) throw new IOException("麦克风返回的数据过长。");
            count = (int)header.BytesRecorded;
            Marshal.Copy(header.Data, destination, 0, count);
            _next = (_next + 1) % _blocks.Length;
            _queued--;
            if (recycle) Queue(ptr);
            return true;
        }

        public void Stop()
        {
            if (_device == 0 || _reset) return;
            Check(waveInReset(_device), "无法停止麦克风");
            _reset = true;
        }

        public void Dispose()
        {
            try { Stop(); }
            finally
            {
                if (_device != 0)
                {
                    for (int i = 0; i < _prepared; i++) waveInUnprepareHeader(_device, _blocks[i], HeaderSize);
                    // If a faulty driver still owns a buffer, freeing memory or the event would be unsafe.
                    Check(waveInClose(_device), "无法释放麦克风设备");
                    _device = 0;
                }
                if (_retained) { _event!.DangerousRelease(); _retained = false; }
                for (int i = 0; i < _blocks.Length; i++)
                {
                    if (_blocks[i] != 0) Marshal.FreeHGlobal(_blocks[i]);
                    _blocks[i] = 0;
                }
            }
        }

        private static void Check(uint code, string message)
        {
            if (code != 0) throw new IOException($"{message}（WinMM {code}）。");
        }

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        private struct WaveFormat
        {
            public ushort FormatTag, Channels;
            public uint SamplesPerSecond, AverageBytesPerSecond;
            public ushort BlockAlign, BitsPerSample, ExtraSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveHeader
        {
            public nint Data;
            public uint BufferLength, BytesRecorded;
            public nuint User;
            public uint Flags, Loops;
            public nint Next;
            public nuint Reserved;
        }

        [DllImport("winmm.dll")]
        private static extern uint waveInOpen(out nint handle, uint id, ref WaveFormat format, nint callback,
            nuint instance, uint flags);
        [DllImport("winmm.dll")] private static extern uint waveInPrepareHeader(nint device, nint buffer, uint size);
        [DllImport("winmm.dll")] private static extern uint waveInAddBuffer(nint device, nint buffer, uint size);
        [DllImport("winmm.dll")] private static extern uint waveInStart(nint device);
        [DllImport("winmm.dll")] private static extern uint waveInReset(nint device);
        [DllImport("winmm.dll")] private static extern uint waveInUnprepareHeader(nint device, nint buffer, uint size);
        [DllImport("winmm.dll")] private static extern uint waveInClose(nint device);
    }
}
