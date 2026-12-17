using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using TrainingPlanExport;
using static TrainingPlanExport.ChartReviewProtocol;

internal static class ChartReviewClient
{
    private static ReviewPosition Position(Review log, PlanOverlay overlay)
    {
        var chart = log.Session["chart"]!;
        var view = log.View;
        var first = (int)view.Num("first");
        var last = (int)view.Num("lastKnown");
        var period = (int)chart.Num("periodSeconds");
        var until = view["knownUntilUtc"]!.GetValue<DateTime>();
        var anchor = log.Bars.Values.FirstOrDefault(b => b.Num("index") == last);
        var pointer = log.State["pointer"] is JsonObject p && p.Text("target") == "chart" &&
            p["knownUntilUtc"]?.GetValue<DateTime>() == until ? p : null;
        var plans = new List<ReviewPlan>();
        foreach (var original in overlay.Plans)
        {
            var plan = log.State["tool"]?["preview"] is JsonObject preview && preview.Text("id") == original.Text("id")
                ? preview : original;
            var at = plan["leftUtc"]!.GetValue<DateTime>();
            if (at >= until) continue;
            var width = Math.Clamp((int)((plan["rightUtc"]!.GetValue<DateTime>() - at).TotalSeconds / period), 1, 500);
            plans.Add(new ReviewPlan(at, width, plan["entryPrice"]!.GetValue<decimal>(),
                plan["stopPrice"]!.GetValue<decimal>(), plan["targetPrice"]!.GetValue<decimal>(),
                plan["cancelledUtc"] != null, original.Flag("selected"), ResultSide(log.State, plan)));
        }
        var position = new ReviewPosition(chart.Text("instrument"), chart.Text("exchange"), chart.Text("chartType"),
            chart.Text("timeFrame"), chart["tickSize"]!.GetValue<decimal>(), period,
            view["firstUtc"]!.GetValue<DateTime>(), until, last - first + 1,
            (int)view.Num("width"), (int)view.Num("height"), view["barWidth"]!.GetValue<decimal>(),
            view["spacing"]!.GetValue<decimal>(), (int)(view.Num("firstX") - view.Num("x")),
            view["top"]!.GetValue<decimal>(), view["bottom"]!.GetValue<decimal>(),
            view.Text("mode"), view.Text("footprintVisual"), anchor?["openUtc"]?.GetValue<DateTime>(),
            anchor?["close"]?.GetValue<decimal>(), pointer?["barUtc"]?.GetValue<DateTime>(),
            pointer?["price"]?.GetValue<decimal>(), plans.ToArray(),
            view.Text("footprintContent"), view.Text("footprintColors"), SinglePlan: overlay.PlanId != null);
        position.Validate();
        return position;
    }

    // Use only the result actually displayed at this point in the recording.
    internal static string? ResultSide(JsonObject state, JsonNode plan)
    {
        if (state["tool"] is not JsonObject tool || !tool.Flag("resultsOnly") || plan["cancelledUtc"] != null ||
            tool["preview"]?.Text("id") == plan.Text("id")) return null;
        var side = tool["resultSides"]?[plan.Text("id")]?.GetValue<string>();
        return side is "TP" or "SL" ? side : null;
    }

    internal static async Task Request(Review log, PlanOverlay overlay, long ms, string path, string channel,
        JsonSerializerOptions pretty, bool autoRange)
    {
        var position = Position(log, overlay);
        var request = JsonSerializer.SerializeToUtf8Bytes(position, Json);
        if (request.Length > MaxMessage) throw new InvalidDataException("定位请求过大，未切换日期。");
        var loaded = autoRange ? await HistoryClient.Ensure(channel, position,
            log.Session["chart"]?["trainingDates"]?.Deserialize<ReviewDates>(Json)) : null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        using var pipe = new NamedPipeClientStream(".", Pipe(channel), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        try { await pipe.ConnectAsync(2500, token); }
        catch (TimeoutException)
        {
            throw new IOException($"未连接 ATAS 复盘截图通道 {channel}。请检查专用图的通道名、插件版本和窗口状态。");
        }
        await Write(pipe, request, MaxMessage, token);
        var result = JsonNode.Parse(await Read(pipe, MaxMessage, token))!.AsObject();
        if (!result.Flag("ok")) throw new InvalidDataException(result.Text("error"));
        if (result["knownUntilUtc"]?.GetValue<DateTime>() != position.KnownUntilUtc ||
            result.Text("instrument") != position.Instrument || result.Text("timeFrame") != position.TimeFrame)
            throw new InvalidDataException("ATAS 返回的品种、周期或行情截止时间不匹配。");
        var png = await Read(pipe, MaxImage, token);
        // An older ATAS instance can still answer on this channel after the DLL
        // is updated on disk. Never publish an unverified footprint as a match.
        void RequireSetting(string key, string? expected)
        {
            if (string.IsNullOrEmpty(expected)) return;
            string actual = result.Text(key);
            if (actual != expected)
                throw new InvalidDataException($"录制要求 {key} 为 {expected}，实际为 " +
                    $"{(string.IsNullOrEmpty(actual) ? "未报告" : actual)}。已拒绝保存，请重新加载复盘指标。");
        }
        RequireSetting("mode", position.Mode);
        if (position.Mode == "Clusters")
        {
            RequireSetting("footprintVisual", position.FootprintVisual);
            RequireSetting("footprintContent", position.FootprintContent);
            RequireSetting("footprintColors", position.FootprintColors);
        }
        if (!png.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            throw new InvalidDataException("ATAS 未返回有效的 PNG。");
        using (var stream = new FileStream(Path.Combine(path, "atas-recapture.png"), FileMode.CreateNew, FileAccess.Write))
            await stream.WriteAsync(png, token);
        var details = new
        {
            type = "recapture", original = false, file = "atas-recapture.png", sessionId = log.Session.Text("sessionId"),
            requestedMs = ms == long.MaxValue ? log.LastMs : ms, log.LastSeq, log.LastMs, log.Segment,
            planOverlay = overlay.Description, loaded, position, result
        };
        using (var stream = new FileStream(Path.Combine(path, "atas-recapture.json"), FileMode.CreateNew, FileAccess.Write))
            await JsonSerializer.SerializeAsync(stream, details, pretty, token);
        Console.WriteLine("ATAS 重新截图（非原始录屏） " + Path.Combine(path, "atas-recapture.png"));
    }
}
