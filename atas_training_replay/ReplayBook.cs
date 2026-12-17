using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TrainingPlanExport;

internal sealed record ReplayBook(bool Active, DateTime? CutUtc, TrainingPlan[] Plans)
{
    public static readonly ReplayBook Empty = new(false, null, []);
    // Keep imported IDs after deletion, otherwise a leftover native drawing
    // can silently put a deleted simulation back into the next report.
    public string[] ImportedIds { get; init; } = [];

    public TrainingPlan[] AdditionalNativePlans(IEnumerable<TrainingPlan> native, DateTime end)
    {
        var known = new HashSet<string>(ImportedIds, StringComparer.OrdinalIgnoreCase);
        known.UnionWith(Plans.Select(p => p.Id));
        return native.Where(p => p.LeftUtc < end && !known.Contains(p.Id)).ToArray();
    }

    public ReplayBook Seek(DateTime cut) => this with { Active = true, CutUtc = cut };
    public ReplayBook Stop() => this with { Active = false };

    public TrainingPlan[] Revealed(DateTime? end, TimeSpan period, string? selection) =>
        Plans.Where(p => !end.HasValue || p.LeftUtc + period <= end.Value)
            .Select(p => p with { Selected = p.Id == selection,
                CancelledUtc = p.CancelledUtc > end ? null : p.CancelledUtc }).ToArray();

    public ReplayBook CancelPending(string id, DateTime atClose, TrainingResult? result)
    {
        var plan = Plans.FirstOrDefault(p => p.Id == id);
        if (!Active || plan == null || result is not { Status: TradeStatus.PENDING } ||
            result.Plan.Id != id || result.ObservedUntilUtc != atClose || CutUtc != atClose ||
            (result.Plan with { Selected = plan.Selected, CancelledUtc = plan.CancelledUtc }) != plan)
            throw new InvalidOperationException("只能撤销当前尚未入场的挂单。");
        return Put(plan with { CancelledUtc = atClose });
    }

    public ReplayBook Put(TrainingPlan plan)
    {
        if (plan.EntryPrice <= 0 || plan.TargetPrice <= 0 || plan.StopPrice <= 0 ||
            (plan.IsLong ? !(plan.StopPrice < plan.EntryPrice && plan.EntryPrice < plan.TargetPrice)
                : !(plan.TargetPrice < plan.EntryPrice && plan.EntryPrice < plan.StopPrice)))
            throw new ArgumentException("请检查入场、止损和止盈的价格。");
        var i = Array.FindIndex(Plans, p => p.Id == plan.Id);
        if (i < 0) return this with { Plans = [..Plans, plan] };
        var next = (TrainingPlan[])Plans.Clone();
        next[i] = plan;
        return this with { Plans = next };
    }

    public ReplayBook Remove(string id) => this with { Plans = Plans.Where(p => p.Id != id).ToArray() };
}

internal enum PriceHandle { Entry, Target, Stop }

internal static class ReplayRules
{
    public static string BookKey(string instrument, string chartType, string frame, string group) =>
        string.Join("\n", instrument, chartType, frame, group.Trim());

    public static string RangeGroup(DateOnly start, DateOnly end) =>
        FormattableString.Invariant($"dates:{start:yyyy-MM-dd}..{end:yyyy-MM-dd}");

    public static decimal Snap(decimal price, decimal tick) => Math.Round(price / tick, MidpointRounding.AwayFromZero) * tick;

    public static (decimal Reward, decimal Risk, decimal Ratio) Distances(TrainingPlan plan, decimal tick)
    {
        var reward = Math.Abs(plan.TargetPrice - plan.EntryPrice) / tick;
        var risk = Math.Abs(plan.StopPrice - plan.EntryPrice) / tick;
        return (reward, risk, risk > 0 ? reward / risk : 0);
    }

    public static TrainingPlan NewPlan(DateTime anchor, TimeSpan period, bool buy, decimal entry, decimal tick,
        int targetTicks, int stopTicks, int width)
    {
        entry = Snap(entry, tick);
        decimal unit = buy ? tick : -tick;
        return new TrainingPlan("sim-" + Guid.NewGuid().ToString("N"), buy, anchor, anchor + period * width,
            entry, entry - unit * stopTicks, entry + unit * targetTicks, false, true);
    }

    public static TrainingPlan Move(TrainingPlan p, PriceHandle handle, decimal price, decimal tick)
    {
        var value = Snap(price, tick);
        decimal above = p.EntryPrice + tick, below = p.EntryPrice - tick;
        var delta = value - p.EntryPrice;
        var candidate = handle switch
        {
            PriceHandle.Target => p with { TargetPrice = p.IsLong ? Math.Max(above, value) : Math.Min(below, value) },
            PriceHandle.Stop => p with { StopPrice = p.IsLong ? Math.Min(below, value) : Math.Max(above, value) },
            _ => p with { EntryPrice = value, TargetPrice = p.TargetPrice + delta, StopPrice = p.StopPrice + delta }
        };
        return candidate.TargetPrice > 0 && candidate.StopPrice > 0 ? candidate : p;
    }

    public static int LastClosed(int count, Func<int, DateTime> endAt, DateTime cutoff)
    {
        int left = 0, right = count;
        while (left < right)
        {
            var mid = left + (right - left) / 2;
            if (endAt(mid) <= cutoff) left = mid + 1;
            else right = mid;
        }
        return left - 1;
    }
}

// Only this indicator's simulated drawings and cursor are written. Never change
// the third-party replay state, native drawing objects, or Level1 archives.
internal sealed class ReplayBookStore
{
    private readonly string _file;
    private Guid _revision;
    private static readonly object Gate = new();
    private sealed record Snapshot(int Version, Guid Revision, ReplayBook Book);

    public ReplayBookStore(string root, string key)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        _file = Path.Combine(root, hash + ".json");
    }

    private Snapshot Read()
    {
        if (!File.Exists(_file)) return new Snapshot(1, Guid.Empty, ReplayBook.Empty);
        var saved = JsonSerializer.Deserialize<Snapshot>(File.ReadAllBytes(_file));
        if (saved is not { Version: 1, Book.Plans: not null, Book.ImportedIds: not null } || saved.Revision == Guid.Empty ||
            (saved.Book.Active && !saved.Book.CutUtc.HasValue) ||
            saved.Book.Plans.Any(p => p == null || string.IsNullOrEmpty(p.Id) || p.RightUtc < p.LeftUtc))
            throw new InvalidDataException("训练记录异常，已停止写入。");
        return saved;
    }

    public ReplayBook Load()
    {
        lock (Gate)
        {
            var snapshot = Read();
            _revision = snapshot.Revision;
            return snapshot.Book;
        }
    }

    public void Save(ReplayBook book, string? backupPath = null)
    {
        lock (Gate)
        {
            if (Read().Revision != _revision)
                throw new IOException("其他图表更新了此训练记录，请刷新或换一个训练组。");
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var snapshot = new Snapshot(1, Guid.NewGuid(), book);
            string temporary = _file + "." + snapshot.Revision.ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(snapshot));
                if (backupPath != null && File.Exists(_file))
                {
                    if (File.Exists(backupPath)) throw new IOException("备份文件已存在。");
                    File.Replace(temporary, _file, backupPath);
                }
                else File.Move(temporary, _file, overwrite: true);
                _revision = snapshot.Revision;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    public static DateTime? LegacyCut(string path, string instrument)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            if (doc.RootElement.TryGetProperty(instrument, out var data) &&
                data.TryGetProperty("Active", out var active) && active.ValueKind == JsonValueKind.True &&
                data.TryGetProperty("CutUtc", out var cut) && cut.TryGetDateTime(out var time))
                return DateTime.SpecifyKind(time, DateTimeKind.Utc);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { }
        return null;
    }
}
