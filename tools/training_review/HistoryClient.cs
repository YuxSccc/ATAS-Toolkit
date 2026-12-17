using System.Globalization;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using TrainingPlanExport;
using static TrainingPlanExport.ChartReviewProtocol;

internal static class HistoryClient
{
    private static async Task<HistoryStatus> Query(string channel, HistoryCommand command, CancellationToken token)
    {
        using var pipe = new NamedPipeClientStream(".", Pipe(channel), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(2500, token);
        await Write(pipe, JsonSerializer.SerializeToUtf8Bytes(command, Json), MaxMessage, token);
        using var doc = JsonDocument.Parse(await Read(pipe, MaxMessage, token));
        var result = doc.RootElement;
        if (!result.GetProperty("ok").GetBoolean())
        {
            var error = result.GetProperty("error").GetString();
            // Pre-1.6 servers parse a status query as a position with empty coordinates.
            if (error == "目标录制的视口、时间或可见区间无效。")
                throw new InvalidOperationException($"{channel} 仍在使用旧版截图接口。请在 ATAS 主窗口状态栏重载指标库，确认运行的 Training Replay 为 1.6.0 或更新版本。");
            throw new InvalidOperationException(error);
        }
        return result.GetProperty("status").Deserialize<HistoryStatus>(Json)
            ?? throw new InvalidDataException("缺少 ATAS 加载状态。");
    }

    private static async Task<HistoryStatus> ReadStatus(string channel)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try { return await Query(channel, new("range-status"), timeout.Token); }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            throw new IOException($"未能读取 {channel} 的图表范围，请检查通道及插件版本。", e);
        }
    }

    public static async Task<HistoryStatus> Execute(string channel, string[] args)
    {
        var current = await ReadStatus(channel);
        if (args is ["--range-status"]) return current;
        static DateOnly Parse(string s) => DateOnly.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        return await Load(channel, current, new(Parse(args[1]), Parse(args[2])));
    }

    public static async Task<HistoryStatus> Ensure(string channel, ReviewPosition view, ReviewDates? dates)
    {
        var current = await ReadStatus(channel);
        RequireDedicatedChart(current);
        if (view.Instrument != current.Instrument || view.ChartType != current.ChartType ||
            view.TimeFrame != current.TimeFrame || view.PeriodSeconds != current.PeriodSeconds ||
            !string.IsNullOrEmpty(view.Exchange) && view.Exchange != current.Exchange)
            throw new InvalidOperationException("录制和专用图的品种或周期不符，未切换日期。");

        bool Covers(HistoryStatus s) => !s.Loading && s.FirstUtc <= view.FirstUtc &&
            s.LastUtc >= view.KnownUntilUtc.AddSeconds(-view.PeriodSeconds);
        if (Covers(current) && (dates == null || dates == current.Dates)) return current;
        // Older sessions only tell us the visible candles. Allow for an overnight
        // session and a weekend. The usual exact bar/anchor checks still run.
        var end = DateOnly.FromDateTime(view.KnownUntilUtc).AddDays(1);
        var today = DateOnly.FromDateTime(DateTime.Today);
        var range = dates ?? new ReviewDates(DateOnly.FromDateTime(view.FirstUtc).AddDays(-3), end > today ? today : end);
        var loaded = await Load(channel, current, range);
        if (!Covers(loaded)) throw new InvalidOperationException("已切换日期，但实际返回的 K 线未覆盖录制视口。");
        return loaded;
    }

    private static void RequireDedicatedChart(HistoryStatus current)
    {
        if (!current.Dedicated || current.Loading || current.Blocked != null)
            throw new InvalidOperationException(current.Blocked ?? "请选择允许切换日期的空闲专用图。");
    }

    private static async Task<HistoryStatus> Load(string channel, HistoryStatus current, ReviewDates range)
    {
        range.Validate(current.PeriodSeconds);
        RequireDedicatedChart(current);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        try
        {
            // Issue at most one load. A slow response must never result in a second reload.
            await Query(channel, new("load-range", current.ChartId, range), token);
            HistoryStatus? previous = null;
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(500, token);
                HistoryStatus s;
                try { s = await Query(channel, new("range-status"), token); }
                catch (Exception e) when (e is TimeoutException or IOException)
                {
                    // ATAS may dispose and recreate the indicator while changing dates.
                    previous = null;
                    continue;
                }
                if (s.ChartId != current.ChartId || !s.Dedicated || s.Instrument != current.Instrument ||
                    s.TimeFrame != current.TimeFrame || s.ChartType != current.ChartType || s.Exchange != current.Exchange)
                    throw new InvalidOperationException("加载期间图表已变更，停止请求。");
                if (s.Failure != null) throw new InvalidOperationException(s.Failure);
                if (!s.Loading && s.Dates == range && s.Bars > 0 && s.FirstUtc is { } first && s.LastUtc is { } last &&
                    first <= last && DateOnly.FromDateTime(first).DayNumber >= range.From.DayNumber - 1 &&
                    DateOnly.FromDateTime(last).DayNumber <= range.To.DayNumber + 1 &&
                    previous is { Loading: false } && previous.Dates == range &&
                    previous.Bars == s.Bars && previous.FirstUtc == first && previous.LastUtc == last)
                {
                    RequireDedicatedChart(s);
                    return s;
                }
                previous = s;
            }
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException or IOException)
        {
            throw new IOException("未确认图表重载结果，先用 --range-status 核对，未重复请求。", e);
        }
        throw new TimeoutException("未确认历史已加载，请检查 --range-status 的日期和首尾 K 线。");
    }
}
