using System.Text.Json.Nodes;

// Both renderers consume the same selection. Never filter the recorded state itself.
internal sealed record PlanOverlay(string Mode, string? PlanId, bool RecordedHidden, JsonObject[] Plans)
{
    public object Description => new { Mode, PlanId, RecordedHidden, count = Plans.Length };

    public static PlanOverlay Resolve(Review log, bool hide, string? planId)
    {
        var recordedHidden = log.State["tool"]?.Flag("hidePlans") == true;
        if (hide) return new("none", null, recordedHidden, []);
        if (planId == null && recordedHidden) return new("recorded", null, true, []);

        var cutoff = log.View["knownUntilUtc"]?.GetValue<DateTime>();
        var eligible = log.State.ArrayOf("plans").Where(p => p.Flag("visible") &&
            (cutoff == null || p["leftUtc"]!.GetValue<DateTime>() < cutoff) &&
            (planId == null || p.Text("id") == planId)).ToArray();
        if (planId != null && eligible.Length != 1)
            throw new InvalidDataException("此时刻未找到唯一的指定模拟计划。请核对 state.plans 的完整 ID，或在下单前用 --hide-plans。");
        return new(planId == null ? "recorded" : "single", planId, recordedHidden, eligible);
    }
}
