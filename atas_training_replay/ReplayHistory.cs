using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ATAS.Indicators;

namespace TrainingPlanExport;

public sealed partial class TrainingReplayIndicator
{
    private sealed record PendingTicks(CumulativeTradesRequest Request, Session Session, TrainingBar Bar)
    {
        public readonly long Started = Environment.TickCount64;
        public readonly TaskCompletionSource<IEnumerable<CumulativeTrade>?> Reply =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class TapeCache
    {
        private const int MaxPrints = 250_000;
        private int _prints;
        // Repeated +1 clicks on a plan with an unresolved entry must not
        // resubmit the same failed history request every time.
        private readonly Dictionary<TrainingBar, long> _failed = new();
        public readonly Dictionary<TrainingBar, ReplayTape> Items = new();
        private readonly Queue<TrainingBar> _order = new();
        public readonly SemaphoreSlim Gate = new(1, 1);

        public bool RecentlyFailed(TrainingBar bar) =>
            _failed.TryGetValue(bar, out var at) && Environment.TickCount64 - at < 30_000;

        public void MarkFailed(TrainingBar bar)
        {
            if (_failed.Count >= 48) _failed.Remove(_failed.MinBy(pair => pair.Value).Key);
            _failed[bar] = Environment.TickCount64;
        }

        public void Remember(TrainingBar bar, ReplayTape tape)
        {
            _failed.Remove(bar);
            if (tape.Count > MaxPrints) return;
            while (_order.Count >= 48 || _prints + tape.Count > MaxPrints)
            {
                if (Items.Remove(_order.Dequeue(), out var previous)) _prints -= previous.Count;
            }
            _order.Enqueue(bar);
            Items.Add(bar, tape);
            _prints += tape.Count;
        }
    }
    private TapeCache _tapes = new();
    private readonly object _nativeGate = new();
    private PendingTicks? _pending;

    // Called on a worker only, never in OnRender or the ATAS candle calculation.
    private async Task<ReplayTape?> LoadTape(Session session, TapeCache cache, TrainingBar bar, bool preview, CancellationToken token)
    {
        await cache.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (cache.Items.TryGetValue(bar, out var cached)) return cached;
            if (preview && cache.RecentlyFailed(bar)) return null;
            var tape = DailyReplayTicks.Read(session.Level1, session.Instrument, bar, token);
            if (tape == null && session.NativeTicks)
                tape = await ReadAtas(session, bar, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (tape != null) cache.Remember(bar, tape);
            else cache.MarkFailed(bar);
            return tape;
        }
        finally { cache.Gate.Release(); }
    }

    private async Task<ReplayTape?> ReadAtas(Session session, TrainingBar bar, CancellationToken token)
    {
        // A previous consumer may have been cancelled by a rewind. ATAS only
        // frees its single slot when the reply arrives, so wait within the same
        // deadline before submitting a different bar.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        IEnumerable<CumulativeTrade>? result;
        try
        {
            while (true)
            {
                PendingTicks current;
                bool submit = false;
                lock (_nativeGate)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    if (_disposed != 0 || _session != session) throw new OperationCanceledException();
                    if (_pending == null)
                    {
                        _pending = new PendingTicks(new CumulativeTradesRequest(bar.OpenUtc, bar.CloseUtc, 0, 0), session, bar);
                        submit = true;
                    }
                    current = _pending;
                }
                if (submit) _ = Task.Run(() => Submit(current, token));
                else if (Environment.TickCount64 - current.Started >= 10_000) return null;
                result = await current.Reply.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
                if (current.Session == session && current.Bar == bar) break;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        { return null; }
        if (result == null) return null;
        var prints = new List<ReplayPrint>();
        foreach (var group in result)
        {
            token.ThrowIfCancellationRequested();
            if (group.Ticks == null || group.Ticks.Count == 0) continue;
            foreach (var t in group.Ticks)
            {
                var when = t.Time.Kind == DateTimeKind.Local ? t.Time.ToUniversalTime() :
                    DateTime.SpecifyKind(t.Time, DateTimeKind.Utc);
                if (when >= bar.OpenUtc && when < bar.CloseUtc)
                    prints.Add(new ReplayPrint(when, t.Price, t.Volume));
            }
        }
        // Cumulative trades can overlap. Preserve the supplied order for ties.
        return ReplayTape.Verify(bar, prints.OrderBy(p => p.Utc).ToArray(), "atas_tick");
    }

    private void Submit(PendingTicks pending, CancellationToken token)
    {
        try
        {
            if (_disposed != 0 || _session != pending.Session || token.IsCancellationRequested) Complete(pending.Request, null);
            else RequestForCumulativeTrades(pending.Request);
        }
        catch (Exception) { Complete(pending.Request, null); }
    }

    protected override void OnCumulativeTradesResponse(CumulativeTradesRequest request, IEnumerable<CumulativeTrade> trades)
        => Complete(request, trades);

    private void Complete(CumulativeTradesRequest request, IEnumerable<CumulativeTrade>? trades)
    {
        lock (_nativeGate)
        {
            if (_pending == null || !ReferenceEquals(_pending.Request, request)) return;
            _pending.Reply.TrySetResult(trades);
            _pending = null;
        }
    }
}
