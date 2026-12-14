using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TrainingPlanExport;

internal readonly record struct ReplayPrint(DateTime Utc, decimal Price, decimal Volume);

internal sealed class ReplayTape
{
    private readonly ReplayPrint[] _prints;
    private readonly string _resolution;
    public int Count => _prints.Length;

    private ReplayTape(ReplayPrint[] prints, string resolution) => (_prints, _resolution) = (prints, resolution);

    // A range response can be truncated or come from a different expiry. A
    // matching high/low alone cannot establish that the first crossing was present.
    public static ReplayTape? Verify(TrainingBar bar, IReadOnlyList<ReplayPrint> data, string resolution)
    {
        if (!bar.Complete || bar.Volume <= 0 || data.Count == 0 ||
            data[0].Price != bar.Open || data[^1].Price != bar.Close) return null;
        var last = bar.OpenUtc;
        decimal high = bar.Open, low = bar.Open, volume = 0;
        var copy = new ReplayPrint[data.Count];
        for (int i = 0; i < data.Count; i++)
        {
            var print = data[i];
            if (print.Utc < last || print.Utc >= bar.CloseUtc || print.Price <= 0 ||
                print.Volume <= 0 || print.Volume > bar.Volume - volume) return null;
            last = print.Utc;
            volume += print.Volume;
            high = Math.Max(high, print.Price);
            low = Math.Min(low, print.Price);
            copy[i] = print;
        }
        return high == bar.High && low == bar.Low && volume == bar.Volume ? new ReplayTape(copy, resolution) : null;
    }

    public IntrabarResult? Trace(TrainingPlan plan, bool entering)
    {
        var upper = Math.Max(plan.TargetPrice, plan.StopPrice);
        var lower = Math.Min(plan.TargetPrice, plan.StopPrice);
        var fromAbove = _prints[0].Price > plan.EntryPrice;
        DateTime? fill = null;
        bool live = !entering;
        for (int i = 0; i < _prints.Length;)
        {
            int start = i;
            var at = _prints[i].Utc;
            decimal high = _prints[i].Price, low = high;
            do
            {
                high = Math.Max(high, _prints[i].Price);
                low = Math.Min(low, _prints[i].Price);
                i++;
            } while (i < _prints.Length && _prints[i].Utc == at);

            // A CSV index is an export counter, not an exchange sequence. Do not
            // choose an order for simultaneous prints if it could change the result.
            if (!live)
            {
                if (fromAbove ? low > plan.EntryPrice : high < plan.EntryPrice) continue;
                if (!(start == 0 && _prints[0].Price == plan.EntryPrice) &&
                    (fromAbove ? high >= upper : low <= lower)) return null;
                fill = at;
                live = true;
            }
            if (high < upper && low > lower) continue;
            if (high >= upper && low <= lower) return null;
            bool win = plan.IsLong ? high >= upper : low <= lower;
            bool gapStop = !entering && start == 0 &&
                (plan.IsLong ? _prints[0].Price <= plan.StopPrice : _prints[0].Price >= plan.StopPrice);
            decimal price = win ? plan.TargetPrice : gapStop ? _prints[0].Price : plan.StopPrice;
            return new IntrabarResult(fill, win ? TradeStatus.TP : TradeStatus.SL, at, price, _resolution);
        }
        return live ? new IntrabarResult(fill, null, null, null, _resolution) : null;
    }
}

internal static class DailyReplayTicks
{
    // Daily files are sorted by ISO UTC timestamp. Seek near the requested
    // interval, then scan forward through [open, close), including midnight splits.
    public static ReplayTape? Read(string root, string instrument, TrainingBar bar, CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(instrument) ||
            instrument is "." or ".." || instrument.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            bar.CloseUtc <= bar.OpenUtc || bar.CloseUtc - bar.OpenUtc > TimeSpan.FromDays(1)) return null;
        var rows = new List<ReplayPrint>();
        try
        {
            var directory = Path.TrimEndingDirectorySeparator(Environment.ExpandEnvironmentVariables(root.Trim()));
            if (!String.Equals(Path.GetFileName(directory), instrument, StringComparison.OrdinalIgnoreCase))
                directory = Path.Combine(directory, instrument);
            for (var day = bar.OpenUtc.Date; day < bar.CloseUtc; day = day.AddDays(1))
            {
                cancel.ThrowIfCancellationRequested();
                var name = "atas_export_" + instrument + "_" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".csv";
                if (!Append(Path.Combine(directory, name), bar, rows, cancel)) return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
        return ReplayTape.Verify(bar, rows, "level1_tick");
    }

    private static bool Append(string path, TrainingBar bar, List<ReplayPrint> rows, CancellationToken cancel)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file, Encoding.UTF8, true, 4096, leaveOpen: true);
        if (reader.ReadLine() != "time,index,price,volume,side,parent_id") return false;

        string? Seek(long offset)
        {
            reader.DiscardBufferedData();
            file.Position = offset;
            reader.ReadLine(); // partial line, or header when offset is zero
            return reader.ReadLine();
        }
        long left = 0, right = file.Length;
        while (right - left > 8192)
        {
            cancel.ThrowIfCancellationRequested();
            var middle = left + (right - left) / 2;
            var row = Seek(middle);
            if (row == null) { right = middle; continue; }
            if (!TimeOf(row, out var stamp)) return false;
            if (stamp < bar.OpenUtc) left = middle;
            else right = middle;
        }
        long? lastIndex = null;
        for (var row = Seek(left); row != null; row = reader.ReadLine())
        {
            cancel.ThrowIfCancellationRequested();
            if (!TimeOf(row, out var time)) return false;
            if (time < bar.OpenUtc) continue;
            if (time >= bar.CloseUtc) break;
            var fields = row.Split(',');
            if (fields.Length != 6 || !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
                (lastIndex.HasValue && index != lastIndex.Value + 1) ||
                !decimal.TryParse(fields[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var price) ||
                !decimal.TryParse(fields[3], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var volume))
                return false;
            lastIndex = index;
            rows.Add(new ReplayPrint(time, price, volume));
        }
        return true;
    }

    private static bool TimeOf(string line, out DateTime time)
    {
        var length = line.IndexOf(',');
        time = default;
        return length > 0 && DateTime.TryParseExact(line.AsSpan(0, length).Trim('"'),
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time);
    }
}

// Independent from rendering. Most reports take one OHLC pass. An entry
// conflict can uncover one more conflict later (both exits on a subsequent bar).
internal sealed class ReplayAnalysis
{
    private readonly Dictionary<TrainingBar, ReplayTape?> _lookups = new();
    public int Requested => _lookups.Count;
    public int Verified { get; private set; }

    public async Task<AnalysisReport> RunAsync(IReadOnlyList<TrainingPlan> plans, IReadOnlyList<TrainingBar> bars,
        IReadOnlyList<TrainingWindow> windows, int offset, decimal tick, bool selected, bool hidden,
        Func<TrainingBar, CancellationToken, Task<ReplayTape?>> getTape, CancellationToken cancel)
    {
        var missing = new HashSet<TrainingBar>();
        IntrabarResult? Resolve(TrainingPlan plan, TrainingBar bar, bool entering)
        {
            if (!_lookups.TryGetValue(bar, out var tape)) missing.Add(bar);
            return tape?.Trace(plan, entering);
        }
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var result = TrainingAnalysis.Run(plans, bars, windows, offset, tick, selected, hidden, Resolve);
            if (missing.Count == 0) return result;
            foreach (var bar in missing)
            {
                cancel.ThrowIfCancellationRequested();
                var tape = await getTape(bar, cancel).ConfigureAwait(false);
                _lookups.Add(bar, tape);
                if (tape != null) Verified++;
            }
            missing.Clear();
        }
    }
}
