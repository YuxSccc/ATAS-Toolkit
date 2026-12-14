using System.Globalization;
using System.IO;
using ATAS.Indicators;

internal sealed record Bar(DateTime OpenUtc, int Open, int High, int Low, int Close,
    int Volume, IReadOnlyDictionary<int, (int Bid, int Ask)> Levels)
{
    public IndicatorCandle Candle()
    {
        var data = Fake.Make<IIntCandle>((method, _) => method.Name switch
        {
            "get_BeginTime" => OpenUtc,
            "get_LastTime" => OpenUtc.AddMinutes(5).AddTicks(-1),
            "get_Open" => Open, "get_Close" => Close, "get_High" => High, "get_Low" => Low,
            "get_Volume" => (decimal)Volume, _ => Fake.Default(method.ReturnType)
        });
        return new IndicatorCandle(Fake.Make<ISupportedPriceInfo>((m, _) => m.Name == "GetAllPriceLevels"
            ? Levels.Select(l => new PriceVolumeInfo { Price = l.Key / 10m, Bid = l.Value.Bid, Ask = l.Value.Ask,
                Volume = l.Value.Bid + l.Value.Ask }).ToArray() : Fake.Default(m.ReturnType)), data, 0.1m);
    }
}

internal static class History
{
    private static readonly DateTime First = new(2025, 10, 1, 7, 30, 0, DateTimeKind.Utc);
    public const string Source = @"E:\ATASExports\Level1\GC\atas_export_GC_20251001.csv";

    public static Bar[] Load()
    {
        var rows = Enumerable.Range(0, 24).Select(_ => new List<(int Tick, int Volume, bool Buy)>()).ToArray();
        foreach (var line in File.ReadLines(Source).Skip(1))
        {
            var s = line.Split(',');
            var utc = DateTime.Parse(s[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            if (utc < First) continue;
            var index = (int)((utc - First).TotalMinutes / 5);
            if (index >= rows.Length) break;
            var price = decimal.Parse(s[2], CultureInfo.InvariantCulture) * 10;
            if (price != decimal.Truncate(price) || s[4] is not ("Buy" or "Sell"))
                throw new InvalidDataException("Unexpected GC tick or side");
            rows[index].Add(((int)price, int.Parse(s[3], CultureInfo.InvariantCulture), s[4] == "Buy"));
        }
        return rows.Select((r, i) => new Bar(First.AddMinutes(i * 5), r.First().Tick, r.Max(t => t.Tick),
            r.Min(t => t.Tick), r.Last().Tick, r.Sum(t => t.Volume),
            r.GroupBy(t => t.Tick).ToDictionary(g => g.Key,
                g => (g.Where(t => !t.Buy).Sum(t => t.Volume), g.Where(t => t.Buy).Sum(t => t.Volume))))).ToArray();
    }
}
