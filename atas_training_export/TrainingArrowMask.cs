using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

namespace TrainingPlanExport;

/// <summary>
/// ATAS 8.0.15.306 draws an extra outcome fill and the dashed arrow only when the
/// position's transient overlay start has a value. Only that paint marker is masked.
/// The separate result price and exit time are used by OnNewTicks and must stay intact.
/// </summary>
internal sealed class TrainingArrowMask : IDisposable
{
    // A metadata token is meaningful only inside this exact build. Do not infer a field
    // from its type or order on an untested release (there are two DateTime? fields).
    private static readonly Guid SupportedCore = new("a86c3034-66bf-462a-58a5-f3d299bf7739");
    private const int OverlayStartToken = 0x040033b7;
    private readonly object _core;
    private readonly object _data;
    private readonly EventInfo _changed;
    private readonly Type _position;
    private readonly FieldInfo _marker;
    private readonly List<object> _positions = new();
    private readonly Dictionary<object, Saved> _masked = new(ReferenceEqualityComparer.Instance);
    private int _dirty = 1;
    private long _nextRefresh;
    private readonly record struct Geometry(DateTime Left, DateTime Right, decimal Entry);
    private readonly record struct Saved(Geometry Geometry, DateTime Marker);

    public object Chart { get; }

    public TrainingArrowMask(object chart)
    {
        Chart = chart;
        _core = NativePositionReader.ChartCore(chart);
        _data = NativePositionReader.Get(_core, "Data") ?? throw new MissingMemberException("ChartCore.Data");
        var module = _data.GetType().Module;
        if (module.ModuleVersionId != SupportedCore || module.Assembly.GetName().Name != "OFT.Platform.Core")
            throw new NotSupportedException("ATAS 绘图版本未经验证。");
        _position = module.GetType("OFT.Platform.DrawingObjects.DrawingPosition", true)!;
        _marker = module.ResolveField(OverlayStartToken) ?? throw new MissingFieldException();
        if (_marker.DeclaringType != _position || !_marker.IsPrivate || _marker.IsStatic || _marker.IsInitOnly ||
            _marker.FieldType != typeof(DateTime?))
            throw new NotSupportedException("无法确认 ATAS 结果箭头字段。");
        _changed = _data.GetType().GetEvent("DrawingObjectsStateChanged")
            ?? throw new MissingMemberException("ChartData.DrawingObjectsStateChanged");
        _changed.AddEventHandler(_data, new EventHandler(OnObjectsChanged));
    }

    private void OnObjectsChanged(object? sender, EventArgs args) => Invalidate();
    public void Invalidate() => Interlocked.Exchange(ref _dirty, 1);

    // Called from Final, immediately before ATAS draws the foreground drawing objects.
    // Re-read the object list on edits, with a slow fallback for workspace/history reloads.
    public void Apply()
    {
        long now = Environment.TickCount64;
        if (Interlocked.Exchange(ref _dirty, 0) != 0 || now >= _nextRefresh)
        {
            RefreshPositions();
            _nextRefresh = now + 1000;
        }
        foreach (var position in _positions)
        {
            // ATAS rebuilds the marker while creating or dragging a drawing.
            if (_marker.GetValue(position) is not DateTime marker) continue;
            _masked[position] = new Saved(ReadGeometry(position), marker);
            _marker.SetValue(position, null);
        }
    }

    private void RefreshPositions()
    {
        var current = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var item in NativePositionReader.ChartObjects(_data))
        {
            if (item?.GetType() != _position || NativePositionReader.Get(item, "IsGlobal") is not false ||
                NativePositionReader.Get(item, "IsObjectInPanel") is not false ||
                !ReferenceEquals(NativePositionReader.Get(item, "ChartCore"), _core)) continue;
            current.Add(item);
        }
        foreach (var prior in _positions)
            if (!current.Contains(prior) && _masked.Remove(prior, out var saved)) Restore(prior, saved);
        _positions.Clear();
        _positions.AddRange(current);
    }

    private static Geometry ReadGeometry(object item) => new(
        (DateTime)NativePositionReader.Get(item, "FirstTime")!,
        (DateTime)NativePositionReader.Get(item, "SecondTime")!,
        (decimal)NativePositionReader.Get(item, "TrueSecondPrice")!);

    private void Restore(object position, Saved saved)
    {
        // Never reinsert a stale arrow after a drag or overwrite a newer ATAS result.
        if (_marker.GetValue(position) == null && ReadGeometry(position) == saved.Geometry)
            _marker.SetValue(position, saved.Marker);
    }

    public void Dispose()
    {
        _changed.RemoveEventHandler(_data, new EventHandler(OnObjectsChanged));
        foreach (var pair in _masked) Restore(pair.Key, pair.Value);
        _masked.Clear();
        _positions.Clear();
    }
}
