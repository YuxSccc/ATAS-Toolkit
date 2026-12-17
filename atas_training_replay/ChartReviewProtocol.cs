using System;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TrainingPlanExport;

// This is the entire request surface. No filesystem paths, scripting, order
// instructions, window handles, input events or credential fields.
internal sealed record ReviewPosition(string Instrument, string Exchange, string ChartType, string TimeFrame,
    decimal TickSize, int PeriodSeconds, DateTime FirstUtc, DateTime KnownUntilUtc, int ShownBars,
    int Width, int Height, decimal BarWidth, decimal Spacing, int FirstX, decimal Top, decimal Bottom,
    string Mode, string FootprintVisual, DateTime? AnchorUtc, decimal? AnchorClose,
    DateTime? PointerUtc, decimal? PointerPrice, ReviewPlan[] Plans,
    string? FootprintContent = null, string? FootprintColors = null, bool SinglePlan = false)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Instrument) || string.IsNullOrWhiteSpace(TimeFrame) ||
            FirstUtc.Kind != DateTimeKind.Utc || KnownUntilUtc.Kind != DateTimeKind.Utc ||
            FirstUtc >= KnownUntilUtc || TickSize <= 0 || PeriodSeconds is < 1 or > 86400 ||
            Width is < 80 or > 16384 || Height is < 32 or > 16384 || ShownBars is < 1 or > 150000 ||
            BarWidth is < 0.05m or > 5000 || Spacing is < 0 or > 5000 || FirstX is < -10000 or > 16384 ||
            Top <= Bottom || Top > 1e10m || Bottom < -1e10m || Plans == null || Plans.Length > 512 ||
            (SinglePlan && Plans.Length != 1) ||
            PointerPrice is < -1e10m or > 1e10m || AnchorUtc >= KnownUntilUtc || PointerUtc >= KnownUntilUtc)
            throw new InvalidDataException("目标录制的视口、时间或可见区间无效。");
        foreach (var p in Plans)
            if (p == null || p.LeftUtc.Kind != DateTimeKind.Utc || p.LeftUtc >= KnownUntilUtc ||
                p.ResultSide is not (null or "TP" or "SL") ||
                p.Width is < 1 or > 500 || p.Entry is < -1e10m or > 1e10m ||
                p.Stop is < -1e10m or > 1e10m || p.Target is < -1e10m or > 1e10m)
                throw new InvalidDataException("录制的模拟计划参数无效。");
    }
}

internal sealed record ReviewPlan(DateTime LeftUtc, int Width, decimal Entry, decimal Stop, decimal Target,
    bool Cancelled, bool Selected, string? ResultSide = null);

// Calendar dates exactly as shown by ATAS. The exchange session can open on the
// previous UTC date and the last available candle can precede a weekend.
internal readonly record struct ReviewDates(DateOnly From, DateOnly To)
{
    public override string ToString() => FormattableString.Invariant($"{From:yyyy-MM-dd} 至 {To:yyyy-MM-dd}");

    public void Validate(int periodSeconds)
    {
        if (From == default || To < From || To > DateOnly.FromDateTime(DateTime.Today) ||
            periodSeconds <= 0 || (To.DayNumber - From.DayNumber + 1L) * 86400 > 150000L * periodSeconds)
            throw new InvalidDataException("需要已过去或当天的有效日期区间，单次最多加载约 15 万根 K 线。");
    }
}

internal sealed record HistoryCommand(string Operation, Guid? ChartId = null, ReviewDates? Dates = null)
{
    public void Validate()
    {
        if (Operation == "range-status" && ChartId == null && Dates == null) return;
        if (Operation == "load-range" && ChartId is { } id && id != Guid.Empty && Dates != null) return;
        throw new InvalidDataException("无效的日期请求。");
    }
}

internal sealed record HistoryStatus(Guid ChartId, string PluginVersion, string Instrument, string Exchange,
    string ChartType, string TimeFrame, int PeriodSeconds, ReviewDates? Dates, DateTime? FirstUtc, DateTime? LastUtc,
    int Bars, bool Dedicated, bool Loading, string? Blocked, string? Failure, string Training);

internal static class ChartReviewProtocol
{
    public const int MaxMessage = 256 * 1024;
    public const int MaxImage = 96 * 1024 * 1024;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 16 };

    public static string Pipe(string channel)
    {
        if (channel.Length is < 1 or > 32 ||
            !System.Linq.Enumerable.All(channel, c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            throw new ArgumentException("通道名需为 1 至 32 位英文字母、数字、下划线或短横线。");
        return "AtasTrainingReplay.chart.v1." + channel;
    }

    public static async Task<byte[]> Read(Stream pipe, int limit, CancellationToken token)
    {
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 1 || length > limit) throw new InvalidDataException("无效的截图消息长度。");
        var bytes = new byte[length];
        await pipe.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }

    public static async Task Write(Stream pipe, byte[] bytes, int limit, CancellationToken token)
    {
        if (bytes.Length < 1 || bytes.Length > limit) throw new InvalidDataException("截图消息过大。");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await pipe.WriteAsync(header, token).ConfigureAwait(false);
        await pipe.WriteAsync(bytes, token).ConfigureAwait(false);
    }
}
