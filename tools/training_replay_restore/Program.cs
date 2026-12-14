using System.Globalization;
using System.Text;
using Microsoft.VisualBasic.FileIO;
using TrainingPlanExport;

// Restore only the plan geometry. Outcomes are recomputed from candles at the
// user's replay cursor, including for CSV rows that used to be ambiguous.
if (args.Length is < 4 or > 5 || (args.Length == 5 && args[4] != "--apply"))
{
    Console.Error.WriteLine("TrainingReplayRestore <UTC+8 CSV> <record directory> <group> <expected count> [--apply]");
    return 2;
}
var root = Path.GetFullPath(args[1]);
var expected = int.Parse(args[3], CultureInfo.InvariantCulture);
var plans = new List<TrainingPlan>();
using var reader = new TextFieldParser(args[0], Encoding.UTF8) { HasFieldsEnclosedInQuotes = true };
reader.SetDelimiters(",");
var columns = reader.ReadFields() ?? throw new InvalidDataException("CSV 缺少表头。");
var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
string? key = null;
while (!reader.EndOfData)
{
    var fields = reader.ReadFields()!;
    if (fields.Length != columns.Length) throw new InvalidDataException("CSV 列数不一致。");
    var row = columns.Zip(fields).ToDictionary(pair => pair.First, pair => pair.Second);
    var current = ReplayRules.BookKey(row["instrument"], row["chart_type"], row["timeframe"], args[2]);
    var period = ChartPeriod.Parse(row["chart_type"], row["timeframe"]);
    key ??= current;
    if (key != current || period == null || row["entry_offset_bars"] != "1")
        throw new InvalidDataException("仅支持单一品种和时间周期、收盘决策的 UTC+8 导出文件。");
    var id = row["object_id"];
    if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
        throw new InvalidDataException("订单 ID 缺失或重复。");
    DateTime Utc(string name) => TrainingTime.ToUtc(DateTime.ParseExact(row[name], TrainingTime.TimestampFormat,
        CultureInfo.InvariantCulture, DateTimeStyles.None));
    decimal Price(string name) => decimal.Parse(row[name], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
    var left = Utc("visual_left_utc8");
    var right = Utc("visual_right_utc8");
    var decision = Utc("plan_start_time_utc8");
    var buy = row["side"] switch { "BUY" => true, "SELL" => false, _ => throw new InvalidDataException("未知方向。") };
    DateTime? cancel = row["status"] == "CANCELLED" ? Utc("cancel_time_utc8") : null;
    if (left + period.Value != decision || right < left || cancel < decision)
        throw new InvalidDataException("CSV 时间锚点与决策时间不一致。");
    var plan = new TrainingPlan(id, buy, left, right, Price("entry_price"), Price("stop_price"),
        Price("target_price"), false, true) { CancelledUtc = cancel };
    plans.Add(plan);
}
if (key == null || plans.Count != expected) throw new InvalidDataException($"读取 {plans.Count} 笔，预期 {expected} 笔。");
var store = new ReplayBookStore(root, key);
var original = store.Load();
var merged = original;
var known = new HashSet<string>(original.ImportedIds, StringComparer.OrdinalIgnoreCase);
known.UnionWith(original.Plans.Select(p => p.Id));
var additions = plans.Where(p => known.Add(p.Id)).ToArray();
foreach (var plan in additions) merged = merged.Put(plan);
merged = merged with { ImportedIds = [..original.ImportedIds, ..additions.Select(p => p.Id)] };
Console.WriteLine($"{key.Replace('\n','/')}   source={plans.Count}  add={additions.Length}  kept={original.Plans.Length}  total={merged.Plans.Length}  active={merged.Active}  cutoff={TrainingTime.Format(merged.CutUtc)} UTC+8");
if (args.Length == 5 && additions.Length > 0)
{
    var backups = Path.Combine(root, "Backups");
    Directory.CreateDirectory(backups);
    var backup = Path.Combine(backups, $"before-import-{Guid.NewGuid():N}.json");
    store.Save(merged, backup);
    if (File.Exists(backup)) Console.WriteLine("Original saved to " + backup);
    var actual = store.Load();
    if (actual.CutUtc != original.CutUtc || actual.Active != original.Active ||
        !actual.Plans.SequenceEqual(merged.Plans) || !actual.ImportedIds.SequenceEqual(merged.ImportedIds))
        throw new InvalidDataException("恢复后的训练记录核验失败，请检查备份。");
    Console.WriteLine("Verified all plans and replay cursor.");
}
return 0;
