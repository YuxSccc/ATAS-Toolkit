using System;
using System.Linq;
using System.Reflection;

namespace CrossInstrumentDrawings;

internal static class NativeChartAccess
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
        | BindingFlags.DeclaredOnly;
    private const string CoreType = "OFT.Platform.ViewModels.Charting.ChartCore";

    internal static object ResolveCore(object chart)
    {
        if (chart.GetType().FullName == CoreType) return chart;
        if (Get(chart, "ChartCore") is { } direct) return direct;
        // Classic's ChartCoordinates stores the core in a field whose name changes between builds.
        for (var type = chart.GetType(); type != null; type = type.BaseType)
        {
            var field = type.GetFields(Members).FirstOrDefault(x => x.FieldType.FullName == CoreType);
            if (field?.GetValue(chart) is { } core) return core;
        }
        throw new NotSupportedException("Unsupported chart adapter: " + chart.GetType().FullName);
    }

    internal static object? Get(object obj, string name)
    {
        for (var type = obj.GetType(); type != null; type = type.BaseType)
        {
            var property = type.GetProperty(name, Members);
            if (property != null && property.GetIndexParameters().Length == 0) return property.GetValue(obj);
            var field = type.GetField(name, Members);
            if (field != null) return field.GetValue(obj);
        }
        return null;
    }
}
