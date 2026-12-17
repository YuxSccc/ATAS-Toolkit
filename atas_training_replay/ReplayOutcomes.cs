using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace TrainingPlanExport;

public sealed partial class TrainingReplayIndicator
{
    // Each snapshot belongs to one immutable book and one history generation.
    // A rewind can reuse a verified outcome only after the entire exit bar is
    // revealed again. A tick timestamp alone is not enough to pass that check.
    private sealed class OutcomeBatch(ReplayBook book, TapeCache cache, DateTime first, DateTime end,
        OutcomeBatch? previous)
    {
        private readonly Dictionary<string, TrainingResult> _closed = new(StringComparer.Ordinal);
        // Keep already closed trades steady during a forward step. A rewind or
        // an edit must first revalidate each entry against the new snapshot.
        public IReadOnlyDictionary<string, string> Sides { get; private set; } =
            previous != null && previous.CanCarry(book, cache, first, end) ? previous.Sides : new Dictionary<string, string>();
        private bool CanCarry(ReplayBook current, TapeCache generation, DateTime from, DateTime until) =>
            ReferenceEquals(book.Plans, current.Plans) && end <= until && SameHistory(generation, from);
        public bool IsFor(ReplayBook current, TapeCache generation, DateTime until) =>
            ReferenceEquals(book, current) && ReferenceEquals(cache, generation) && end == until;

        public bool SameHistory(TapeCache generation, DateTime from) => ReferenceEquals(cache, generation) && first == from;
        public bool Knows(TrainingPlan plan) => _closed.ContainsKey(plan.Id);

        public void Reuse(OutcomeBatch previous, TrainingPlan[] plans)
        {
            Merge(plans.Select(p => previous._closed.TryGetValue(p.Id, out var old) && old.Plan == p ? old : null)
                .OfType<TrainingResult>());
        }

        // Called on the dispatcher. Never mutate a dictionary already handed
        // to a render callback or an asynchronous recording writer.
        public void Merge(IEnumerable<TrainingResult> rows)
        {
            bool changed = false;
            foreach (var row in rows)
            {
                if (!row.CountsForStatistics || row.ObservedUntilUtc > end || row.ExitUtc is not { } exit ||
                    exit > end || row.Plan.LeftUtc < first || row.Plan.CancelledUtc != null) continue;
                var plan = row.Plan with { Selected = false };
                if (!_closed.TryGetValue(plan.Id, out var prior) || prior.Status != row.Status) changed = true;
                _closed[plan.Id] = row with { Plan = plan };
            }
            if (changed) Sides = _closed.ToDictionary(kv => kv.Key, kv => kv.Value.Status.ToString(), StringComparer.Ordinal);
        }
    }

    private volatile OutcomeBatch? _outcomes;
    private CancellationTokenSource? _outcomeWork;

    private void StopOutcomeLookup()
    {
        Interlocked.Exchange(ref _outcomeWork, null)?.Cancel();
        if (!ShowResultsOnly || HidePlans) _outcomes = null;
    }

    private IReadOnlyDictionary<string, string>? VisibleOutcomes()
    {
        int last = _book.Active ? _cut : _last;
        return ShowResultsOnly && !HidePlans && last >= 0 && last < CurrentBar && _outcomes is { } state &&
            state.IsFor(_book, _tapes, EndAt(last)) ? state.Sides : null;
    }

    private void ScheduleOutcomes()
    {
        if (!ShowResultsOnly || HidePlans || _book.Plans.Length == 0)
        {
            if (_outcomeWork != null) StopOutcomeLookup();
            _outcomes = null;
            return;
        }
        var book = _book;
        int last = book.Active ? _cut : _last;
        if (_session is not { } session || last < 0 || last >= CurrentBar ||
            Application.Current?.Dispatcher is not { } dispatcher) return;
        var cache = _tapes;
        var end = EndAt(last);
        var first = StartAt(0);
        var previous = _outcomes;
        if (book.Active && end > book.CutUtc || previous != null && previous.IsFor(book, cache, end)
            && previous.SameHistory(cache, first)) return;

        StopOutcomeLookup();
        var state = new OutcomeBatch(book, cache, first, end, previous);
        _outcomes = state;
        var work = new CancellationTokenSource();
        _outcomeWork = work;
        var token = work.Token;
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (_disposed != 0 || _reset != 0 || !ShowResultsOnly || HidePlans || !ReferenceEquals(state, _outcomes) ||
                !state.IsFor(_book, _tapes, end) || last >= CurrentBar || EndAt(last) != end || StartAt(0) != first)
                throw new OperationCanceledException();
        }

        dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(async () =>
        {
            try
            {
                Check();
                var plans = book.Revealed(end, session.Period, null)
                    .Where(p => p.Visible && p.CancelledUtc == null && p.LeftUtc >= first).ToArray();
                if (previous != null && previous.SameHistory(cache, first)) state.Reuse(previous, plans);
                var pending = plans.Where(p => !state.Knows(p) && p.LeftUtc + session.Period < end).ToArray();
                if (pending.Length == 0) return;

                // Read only revealed candles, in small dispatcher slices. No
                // file, network, or full-history evaluation runs in OnRender.
                var start = FindAnchor(pending.Min(p => p.LeftUtc));
                if (start < 0) start = 0;
                var bars = new List<TrainingBar>(last - start + 1);
                for (int i = start; i <= last; i++)
                {
                    if (i != start && (i - start) % 512 == 0)
                    {
                        await Dispatcher.Yield(DispatcherPriority.Background);
                        Check();
                    }
                    bars.Add(ReadTrainingBar(i, session));
                }
                TrainingWindow[] windows = [TrainingWindow.AllLoaded(bars)];
                // Do not keep straightforward exits waiting on an unrelated
                // ambiguous trade. A null resolver result leaves BOTH sides.
                var preliminary = await Task.Run(() => TrainingAnalysis.Run(pending, bars, windows,
                    TrainingAnalysis.DecisionCloseOffset, session.Tick, false, false,
                    static (_, _, _) => null), token);
                Check();
                state.Merge(preliminary.Rows);
                var conflicts = preliminary.Rows.Where(r => r.Status is TradeStatus.AMBIGUOUS_ENTRY or TradeStatus.AMBIGUOUS_BOTH)
                    .Select(r => r.Plan).ToArray();
                if (conflicts.Length == 0) return;
                RedrawChart();
                var report = await Task.Run(() => new ReplayAnalysis().RunAsync(conflicts, bars, windows,
                    TrainingAnalysis.DecisionCloseOffset, session.Tick, false, false,
                    (bar, ct) => LoadTape(session, cache, bar, true, ct), token), token);
                Check();
                state.Merge(report.Rows);
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (ReferenceEquals(state, _outcomes) && !token.IsCancellationRequested)
                    _error = "核对模拟计划失败，未确认的计划保留两侧。 " + error.GetBaseException().Message;
            }
            finally
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref _outcomeWork, null, work), work) && _disposed == 0)
                    RedrawChart();
                work.Dispose();
            }
        }));
    }
}
