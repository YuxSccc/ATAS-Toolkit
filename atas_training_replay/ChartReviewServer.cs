using System;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using static TrainingPlanExport.ChartReviewProtocol;

namespace TrainingPlanExport;

internal sealed record ChartReply(object Details, byte[] Png);
internal sealed record HistoryReply(HistoryStatus Status, Action? AfterReply = null);

// A single listener per explicitly named chart. The server owns no output directory.
internal sealed class ChartReviewServer : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly string _name;
    private readonly Func<ReviewPosition, CancellationToken, Task<ChartReply>> _capture;
    private readonly Func<HistoryCommand, CancellationToken, HistoryReply>? _history;
    private readonly Dispatcher _dispatcher;
    private readonly Task _run;
    private volatile string _notice = "等待本机请求";
    public string Notice => _notice;
    public string Channel { get; }

    public ChartReviewServer(string channel, Dispatcher dispatcher, Func<ReviewPosition, CancellationToken, Task<ChartReply>> capture,
        Func<HistoryCommand, CancellationToken, HistoryReply>? history = null)
    {
        Channel = channel;
        _name = Pipe(channel);
        _dispatcher = dispatcher;
        _capture = capture;
        _history = history;
        _run = Task.Run(Listen);
    }

    // A history reload can create the new indicator before the old instance has
    // released the pipe. Keep exclusive ownership, with a short handover window.
    private async Task<NamedPipeServerStream> Open(CancellationToken stop)
    {
        int[] delays = [100, 200, 400, 800, 1500];
        for (int i = 0; ; i++)
        {
            stop.ThrowIfCancellationRequested();
            try
            {
                var pipe = new NamedPipeServerStream(_name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
                _notice = "等待本机请求";
                return pipe;
            }
            catch (Exception e) when (i < delays.Length && e is IOException or UnauthorizedAccessException)
            {
                _notice = "等待上一实例释放截图通道";
                await Task.Delay(delays[i], stop).ConfigureAwait(false);
            }
        }
    }

    private async Task Listen()
    {
        var stop = _stop.Token;
        try
        {
            await using var pipe = await Open(stop).ConfigureAwait(false);
            while (!stop.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                try
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(3));
                    var bytes = await Read(pipe, MaxMessage, timeout.Token).ConfigureAwait(false);
                    using var envelope = JsonDocument.Parse(bytes);
                    if (envelope.RootElement.TryGetProperty("operation", out _))
                    {
                        if (_history == null) throw new InvalidOperationException("当前通道不支持查询加载范围。");
                        var command = envelope.RootElement.Deserialize<HistoryCommand>(Json)!;
                        command.Validate();
                        var history = await _dispatcher.InvokeAsync(() => _history(command, timeout.Token),
                            DispatcherPriority.Background, timeout.Token).Task.ConfigureAwait(false);
                        await Write(pipe, JsonSerializer.SerializeToUtf8Bytes(new { ok = true, status = history.Status }, Json), MaxMessage, timeout.Token)
                            .ConfigureAwait(false);
                        // Reload can dispose this indicator and its pipe. Acknowledge
                        // before starting the work, then let the caller poll the same panel.
                        if (history.AfterReply != null)
                            _ = _dispatcher.BeginInvoke(DispatcherPriority.Normal, history.AfterReply);
                        if (command.Operation == "load-range") _notice = $"已请求 {command.Dates}";
                        continue;
                    }
                    var target = JsonSerializer.Deserialize<ReviewPosition>(bytes, Json)
                        ?? throw new InvalidDataException("缺少录制定位参数。");
                    target.Validate();
                    timeout.CancelAfter(TimeSpan.FromSeconds(12));
                    _notice = "正在按旧录制定位";
                    var reply = await _dispatcher.InvokeAsync(() => _capture(target, timeout.Token),
                        DispatcherPriority.Background, timeout.Token).Task.Unwrap().ConfigureAwait(false);
                    await Write(pipe, JsonSerializer.SerializeToUtf8Bytes(reply.Details, Json), MaxMessage, timeout.Token)
                        .ConfigureAwait(false);
                    await Write(pipe, reply.Png, MaxImage, timeout.Token).ConfigureAwait(false);
                    _notice = $"已返回 {target.KnownUntilUtc.AddHours(8):MM-dd HH:mm} 北京时间的重新截图";
                }
                catch (Exception error) when (!stop.IsCancellationRequested)
                {
                    _notice = error is OperationCanceledException ? "定位或截图超时，保持图表可见后重试。" :
                        error.GetBaseException().Message;
                    try
                    {
                        using var send = new CancellationTokenSource(1000);
                        await Write(pipe, JsonSerializer.SerializeToUtf8Bytes(new { ok = false, error = _notice }, Json),
                            MaxMessage, send.Token).ConfigureAwait(false);
                    }
                    catch (Exception) { /* client disconnected */ }
                }
                finally
                {
                    if (pipe.IsConnected) pipe.Disconnect();
                }
            }
        }
        catch (Exception e)
        {
            if (!stop.IsCancellationRequested) _notice = "截图通道不可用，请检查通道重名。 " + e.GetBaseException().Message;
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _ = _run.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
    }
}
