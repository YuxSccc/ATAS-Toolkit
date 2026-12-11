using System;
using System.Collections.Generic;
using ATAS.Indicators;
using CrossInstrumentDrawings;
using OFT.Controls.Chart.TimeFrameSelector;
using OFT.Platform.DrawingObjects;
using OFT.Platform.ViewModels.Charting;

namespace AtasZoneAge;

internal sealed class NativeZones
{
    private IChart? _chart;
    private ChartCore? _core;

    // The native drawings are mutable. Capture their values only on ATAS's UI dispatcher.
    internal AgeZone[] Read(IChart chart, DateTime clock)
    {
        if (!ReferenceEquals(chart, _chart))
        {
            _core = (ChartCore)NativeChartAccess.ResolveCore(chart);
            _chart = chart;
        }
        var core = _core!;
        var data = core.Data;
        if (clock <= DateTime.UnixEpoch || data?.Instrument is not { } instrument) return [];
        var objects = data.DrawingObjects.GetAllObjects(instrument);
        var candles = data.Candles;
        var period = core.Parameters?.TimeFrame;
        lock (candles.SyncRoot)
        {
            int count = candles.Count;
            if (count == 0) return [];
            DateTime TimeAt(int i) => candles[i].BeginTime;
            var first = TimeAt(0);
            var last = TimeAt(count - 1);
            int BarAt(DateTime start)
            {
                if (start < first) return int.MinValue;
                // ATAS extrapolates beyond the current candle, but scans backwards for in-history anchors.
                if (start > last) return data.GetPosByTime(start);
                return ZoneLabels.BarAtOrBefore(start, count, TimeAt);
            }
            return Capture(objects, period, BarAt, clock);
        }
    }

    internal static AgeZone[] Capture(IEnumerable<DrawingObject> objects, TimeFrameParameters? period,
        Func<DateTime, int> barAt, DateTime clock)
    {
        var result = new List<AgeZone>();
        foreach (var item in objects)
        {
            if (item is not RectangleObj rect || !rect.ExtendRight || !rect.IsCompleted ||
                !rect.Visible || rect.IsObjectInPanel || rect.IsBroadcastPreview) continue;
            if (rect.IsGlobal)
            {
                if (rect.TimeFrameVisibility is { SelectAll: false } filter && period?.PeriodParameters != null &&
                    !filter.IsVisibleOnTimeFrame(period.Period, period.PeriodParameters)) continue;
            }
            else if (!rect.VisibleOnCurrentTimeFrame) continue;
            var a = rect._firstTime;
            var b = rect._secondTime;
            if (a == default || b == default) continue;
            var start = a <= b ? a : b;
            int bar = rect.ExtendLeft ? int.MinValue : barAt(start);
            result.Add(new AgeZone(start, bar, rect.ExtendLeft, Math.Max(rect.TrueFirstPrice, rect.TrueSecondPrice),
                Math.Min(rect.TrueFirstPrice, rect.TrueSecondPrice), ZoneLabels.Age(start, clock)));
        }
        return result.ToArray();
    }
}
