using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

namespace TrainingPlanExport;

public static class NativePositionReader
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal static object ChartCore(object chart)
    {
        object? core = null;
        for (var type = chart.GetType(); type != null && core == null; type = type.BaseType)
        {
            var field = type.GetFields(Flags | BindingFlags.DeclaredOnly)
                .FirstOrDefault(x => x.FieldType.FullName == "OFT.Platform.ViewModels.Charting.ChartCore");
            core = field?.GetValue(chart);
        }
        core ??= Get(chart, "ChartCore");
        return core ?? throw new NotSupportedException("无法读取本版本 ATAS 图表对象。");
    }

    internal static IEnumerable ChartObjects(object data)
    {
        var collection = Get(data, "DrawingObjects") ?? throw new MissingMemberException("ChartData.DrawingObjects");
        var instrument = Get(data, "Instrument") ?? throw new MissingMemberException("ChartData.Instrument");
        var method = collection.GetType().GetMethods(Flags).SingleOrDefault(x => x.Name == "GetAllObjects" &&
            x.GetParameters().Length == 1 && x.GetParameters()[0].ParameterType.IsInstanceOfType(instrument))
            ?? throw new MissingMethodException("GetAllObjects(instrument)");
        return method.Invoke(collection, new[] { instrument }) as IEnumerable
            ?? throw new InvalidOperationException("无法枚举绘图对象。");
    }

    public static IReadOnlyList<TrainingPlan> Capture(object chart)
    {
        var data = Get(ChartCore(chart), "Data") ?? throw new MissingMemberException("ChartCore.Data");
        var objects = ChartObjects(data).Cast<object>().ToArray();
        var plans = new Dictionary<string, TrainingPlan>(StringComparer.Ordinal);
        foreach (var obj in objects)
        {
            if (obj.GetType().FullName != "OFT.Platform.DrawingObjects.DrawingPosition") continue;
            if (Get(obj, "IsCompleted") is not true || Get(obj, "IsObjectInPanel") is true) continue;
            var id = Get(obj, "Id") as string;
            if (string.IsNullOrEmpty(id)) throw new InvalidOperationException("多空头寸缺少对象ID。");
            if (Get(obj, "LongPosition") is not bool isLong || Get(obj, "FirstTime") is not DateTime left ||
                Get(obj, "SecondTime") is not DateTime right)
                throw new InvalidOperationException("无法读取多空方向或时间锚点：" + id);
            decimal Price(string name) => Convert.ToDecimal(Get(obj, name) ?? throw new MissingMemberException(name), CultureInfo.InvariantCulture);
            var top = Price("TrueFirstPrice");
            var entry = Price("TrueSecondPrice");
            var bottom = Price("TrueThirdPrice");
            plans[id] = new TrainingPlan(id, isLong, DateTime.SpecifyKind(left, DateTimeKind.Utc), DateTime.SpecifyKind(right, DateTimeKind.Utc),
                entry, isLong ? bottom : top, isLong ? top : bottom, Get(obj, "Selected") is true, Get(obj, "Visible") is not false);
        }
        return Array.AsReadOnly(plans.Values.ToArray());
    }

    internal static object? Get(object instance, string name)
    {
        for (var type = instance.GetType(); type != null; type = type.BaseType)
        {
            var property = type.GetProperty(name, Flags | BindingFlags.DeclaredOnly);
            if (property != null && property.GetIndexParameters().Length == 0) return property.GetValue(instance);
            var field = type.GetField(name, Flags | BindingFlags.DeclaredOnly);
            if (field != null) return field.GetValue(instance);
        }
        return null;
    }
}
