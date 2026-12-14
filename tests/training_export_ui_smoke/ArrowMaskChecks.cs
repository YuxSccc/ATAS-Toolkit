using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using TrainingPlanExport;

// Exercise the exact SDK member layout offline. No live chart, workspace or trade connection.
internal static class ArrowMaskChecks
{
    public static void Run(Action<bool, string> check)
    {
        var rejected = false;
        try
        {
            using var unknown = new TrainingArrowMask(new { ChartCore = new { Data = new object() } });
        }
        catch (NotSupportedException) { rejected = true; }
        check(rejected, "an unverified chart build is rejected before accessing its private fields");
        var sdk = Environment.GetEnvironmentVariable("ATAS_HOME") ?? @"D:\ATAS Platform";
        var path = Path.Combine(sdk, "OFT.Platform.Core.dll");
        if (!File.Exists(path)) { Console.WriteLine("SKIP: no local ATAS Core"); return; }
        var runtime = AssemblyLoadContext.Default;
        Assembly? Resolve(AssemblyLoadContext loader, AssemblyName name)
        {
            var file = Path.Combine(sdk, name.Name + ".dll");
            return File.Exists(file) ? loader.LoadFromAssemblyPath(file) : null;
        }
        runtime.Resolving += Resolve;
        try
        {
            var module = runtime.LoadFromAssemblyPath(path).ManifestModule;
            if (module.ModuleVersionId != new Guid("a86c3034-66bf-462a-58a5-f3d299bf7739"))
            {
                Console.WriteLine("SKIP: this ATAS build requires a separate arrow compatibility check");
                return;
            }
            Exercise(module, check);
        }
        finally { runtime.Resolving -= Resolve; }
    }

    private static void Exercise(Module module, Action<bool, string> check)
    {
        object New(string name)
        {
            var item = RuntimeHelpers.GetUninitializedObject(module.GetType("OFT.Platform." + name, true)!);
            GC.SuppressFinalize(item);
            return item;
        }
        FieldInfo Field(int token) => module.ResolveField(token)!;
        var core = New("ViewModels.Charting.ChartCore");
        var data = New("ViewModels.Charting.ChartData");
        var objects = New("DrawingObjects.DrawingObjectsCollection");
        var instrument = New("Models.Instrument");
        Field(0x0400485a).SetValue(core, data);
        Field(0x04004909).SetValue(data, objects);
        Field(0x04004911).SetValue(data, instrument);
        var storeField = Field(0x04003395);
        var store = (DrawingStore)DispatchProxy.Create(storeField.FieldType, typeof(DrawingStore));
        storeField.SetValue(objects, store);
        var marker = Field(0x040033b7);
        var exit = Field(0x040033aa);
        var price = Field(0x040033ab);
        var entry = Field(0x040033c1);
        var at = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        object Position(object owner, bool global = false)
        {
            var p = New("DrawingObjects.DrawingPosition");
            Field(0x04003353).SetValue(p, owner);
            Field(0x04003372).SetValue(p, global);
            Field(0x040033a3).SetValue(p, at);
            Field(0x040033a4).SetValue(p, at.AddMinutes(30));
            entry.SetValue(p, 3908m);
            price.SetValue(p, 3902m);
            exit.SetValue(p, at.AddMinutes(10));
            marker.SetValue(p, at);
            return p;
        }
        var local = Position(core);
        var global = Position(core, true);
        var foreign = Position(New("ViewModels.Charting.ChartCore"));
        var extra = Position(core);
        void Publish(params object[] items)
        {
            var snapshot = Array.CreateInstance(module.GetType("OFT.Platform.DrawingObjects.DrawingObject", true)!, items.Length);
            Array.Copy(items, snapshot, items.Length);
            store.Items = snapshot;
            data.GetType().GetMethod("RaiseUpdateDrawingObjectsState")!.Invoke(data, null);
        }
        var chart = new { ChartCore = core };
        Publish(local, global, foreign);
        using (var mask = new TrainingArrowMask(chart))
        {
            mask.Apply();
            check(marker.GetValue(local) is null && Equals(marker.GetValue(global), at) && Equals(marker.GetValue(foreign), at),
                "native overlay hidden only for local training positions");
            check(Equals(entry.GetValue(local), 3908m) && Equals(price.GetValue(local), 3902m) &&
                Equals(exit.GetValue(local), at.AddMinutes(10)), "entry, result price and exit tick state remain unchanged");
            marker.SetValue(local, at.AddMinutes(1));
            mask.Apply();
            check(marker.GetValue(local) is null, "a recomputed native overlay is hidden again");
            Publish(local, extra);
            mask.Apply();
            check(marker.GetValue(extra) is null, "a newly drawn position is picked up on the next frame");
            Publish(local);
            mask.Apply();
            check(Equals(marker.GetValue(extra), at), "removed drawing recovers its overlay for undo");
        }
        check(Equals(marker.GetValue(local), at.AddMinutes(1)), "disable restores the latest valid marker");
        Publish(local, extra);
        using (var mask = new TrainingArrowMask(chart))
        {
            mask.Apply();
            entry.SetValue(local, 3905m);
            marker.SetValue(extra, at.AddMinutes(2));
        }
        check(marker.GetValue(local) == null && Equals(marker.GetValue(extra), at.AddMinutes(2)),
            "disable never restores a stale marker after a drag or overwrites a fresh result");
    }
}

public class DrawingStore : DispatchProxy
{
    public Array? Items;
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name == "Get"
        ? Items : throw new NotSupportedException(targetMethod?.Name);
}
