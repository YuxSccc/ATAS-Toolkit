using System;
using System.Collections.Generic;
using System.Linq;

namespace TrainingPlanExport;

internal sealed record ChartView(int X, int Y, int Width, int Height, decimal Top, decimal Bottom,
    int First, DateTime FirstUtc, int FirstX, int Last, int LastKnown, DateTime? KnownUntilUtc, int Cut,
    int? MaskX, decimal BarWidth, decimal Spacing, string Mode, string FootprintContent, string FootprintVisual,
    string FootprintColors, decimal DpiX, decimal DpiY);
internal sealed record RecordedPointer(int X, int Y, string Target, DateTime? BarUtc, decimal? Price,
    DateTime? KnownUntilUtc);
internal sealed record RecordedTool(string? Selected, string Tool, bool Folded, string? Drag,
    TrainingPlan? Preview, string? Status, string Message, int PlanWidth, int ProfitTicks, int RiskTicks);
internal sealed record RecordedRow(decimal Price, decimal Bid, decimal Ask, decimal Volume);
internal sealed record RecordedBar(int Index, DateTime OpenUtc, decimal Open, decimal High, decimal Low,
    decimal Close, decimal Volume, RecordedRow[]? Levels);
internal sealed record ChartSnapshot(ChartView View, RecordedTool Tool, RecordedPointer? Pointer,
    TrainingPlan[] Plans, RecordedShape[]? Drawings, RecordedIndicator[]? Indicators, string[] Warnings);

// Deltas always contain absolute values. A checkpoint comes from a fresh observation.
// Compare before applying corrections. Never rewrite a previous event.
internal sealed class RecordingState(RecordingSession output)
{
    private ChartSnapshot? _last;
    public RecordedPointer? Pointer { get; private set; }
    public RecordedPointer? LastChartPoint { get; private set; }
    public DateTime? Cut => _last?.View.KnownUntilUtc;

    public void UpdateInteraction(ChartView view, RecordedTool tool, TrainingPlan[] plans)
    {
        if (_last != null) Observe(view, tool, plans, new ObjectSample(null, null, _last.Warnings), null);
    }

    public void Move(RecordedPointer current, string kind, string? button = null)
    {
        if (!output.Running || kind == "move" && Pointer == current) return;
        if (output.Emit("pointer", new { kind, button, pointer = current }))
        {
            Pointer = current;
            if (current.Target == "chart") LastChartPoint = current;
        }
    }

    public void ClearFocus() => LastChartPoint = null;

    private static void Changes<T>(RecordingSession writer, string topic, T[]? old, T[] current, Func<T,string> key)
    {
        var before = (old ?? []).ToDictionary(key, StringComparer.Ordinal);
        var after = current.ToDictionary(key, StringComparer.Ordinal);
        var upsert = current.Where(x => !before.TryGetValue(key(x), out var prior) ||
            !EqualityComparer<T>.Default.Equals(prior, x)).ToArray();
        var removed = before.Keys.Where(id => !after.ContainsKey(id)).ToArray();
        writer.Emit(topic, new { upsert, removed, order = current.Select(key).ToArray() });
    }

    public void Observe(ChartView view, RecordedTool tool, TrainingPlan[] plans, ObjectSample sample, string? reason)
    {
        var old = _last;
        bool resuming = reason == "resume";
        // An unavailable collection on resume must not silently carry over a pre-pause observation.
        var shapes = resuming ? sample.Shapes : sample.Shapes ?? old?.Drawings;
        var indicators = resuming ? sample.Indicators : sample.Indicators ?? old?.Indicators;
        var now = new ChartSnapshot(view, tool, resuming ? null : Pointer, plans, shapes, indicators, sample.Warnings);
        bool viewChanged = old?.View != view;
        bool toolsChanged = old?.Tool != tool;
        bool plansChanged = old == null || !plans.SequenceEqual(old.Plans);
        bool shapesChanged = shapes != null && !ReferenceEquals(old?.Drawings, shapes);
        bool inventoryChanged = indicators != null && (old?.Indicators == null || !old.Indicators.SequenceEqual(indicators));
        bool warningsChanged = old == null || !old.Warnings.SequenceEqual(sample.Warnings);
        if (reason != null)
        {
            var changed = new List<string>();
            if (viewChanged) changed.Add("view");
            if (toolsChanged) changed.Add("tool");
            if (plansChanged) changed.Add("plans");
            if (shapesChanged) changed.Add("drawings");
            if (inventoryChanged) changed.Add("indicators");
            if (warningsChanged) changed.Add("warnings");
            // On resume or rewind a difference is expected. A periodic mismatch merits inspection.
            var comparison = new { reason, changed, inspect = reason == "periodic" && changed.Count != 0 };
            var checkpoint = new { reason, state = now };
            if (resuming)
            {
                // We know the result of a pause, not the sequence of interactions during the gap.
                if (!output.Resume(comparison, checkpoint)) return;
                Pointer = LastChartPoint = null;
            }
            else
            {
                if (old != null) output.Emit("comparison", comparison);
                if (reason != "periodic" && old != null) PublishDeltas();
                output.Emit("checkpoint", checkpoint);
            }
        }
        else PublishDeltas();
        _last = now;

        void PublishDeltas()
        {
            if (viewChanged) output.Emit("view", view);
            if (toolsChanged) output.Emit("tool", tool);
            if (plansChanged) Changes(output, "plans", old?.Plans, plans, p => p.Id);
            if (shapesChanged) Changes(output, "drawings", old?.Drawings, shapes!, d => d.Id);
            if (inventoryChanged) output.Emit("indicators", indicators!);
            if (warningsChanged) output.Emit("warnings", sample.Warnings);
        }
    }
}
