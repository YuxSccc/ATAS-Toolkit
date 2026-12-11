using System.Drawing;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Advanced_Time_And_Sales;
using AtasZoneAge;
using OFT.Controls.Chart;
using OFT.Controls.Chart.TimeFrameSelector;
using OFT.Platform.Core.Models.Chart;
using OFT.Platform.DrawingObjects;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var sdk = Environment.GetEnvironmentVariable("ATAS_HOME") ?? @"D:\ATAS Platform";
            var path = Path.Combine(sdk, name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };
        Run();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run()
    {
        var now = new DateTime(2026, 12, 11, 4, 15, 0, DateTimeKind.Utc);
        var anchor = DateTime.SpecifyKind(now.AddHours(-2).AddMinutes(-14), DateTimeKind.Unspecified);
        var period = new TimeFrameParameters { Period = ChartPeriod.TimeFrame, PeriodParameters = new MinuteTimeFrame() };
        RectangleObj Zone() => new() { Visible = true, ExtendRight = true, IsGlobal = false,
            IsUnderCursor = false, AutoSetSecondPos = false, VisibleOnCurrentTimeFrame = true,
            _firstTime = anchor, _secondTime = anchor, TrueFirstPrice = 0, TrueSecondPrice = -2 };
        var local = Zone();
        var global = Zone(); global.IsGlobal = true; global.VisibleOnCurrentTimeFrame = false;
        global._secondTime = anchor.AddDays(-3); global.ExtendLeft = true;
        var wrongPeriod = Zone(); wrongPeriod.IsGlobal = true;
        wrongPeriod.TimeFrameVisibility = new TimeFrameVisibilitySettings { SelectAll = false };
        var wrongLocal = Zone(); wrongLocal.VisibleOnCurrentTimeFrame = false;
        var invalid = Zone(); invalid._firstTime = default;
        var hidden = Zone(); hidden.Visible = false;
        var unfinished = Zone(); unfinished.AutoSetSecondPos = true;
        var fixedEnd = Zone(); fixedEnd.ExtendRight = false;
        var inPanel = Zone(); inPanel.IsObjectInPanel = true;
        var preview = Zone(); preview.IsBroadcastPreview = true;
        var objects = new DrawingObject[] { invalid, wrongPeriod, wrongLocal, hidden, unfinished, fixedEnd, inPanel,
                                            preview, new TrendLine(), local, global };
        var zones = NativeZones.Capture(objects, period, _ => 12, now);
        Check(zones.Length == 2, $"only visible completed right-extended native rectangles survive (accepted {zones.Length})");
        Check(zones[0].Start == anchor && zones[0].StartBar == 12 && zones[0].High == 0 && zones[0].Low == -2
              && zones[0].Text == "2小时14分前", "single-bar, unspecified UTC and nonpositive prices");
        Check(zones[1].Start == global._secondTime && zones[1].ExtendLeft && zones[1].Text == "3天前",
              "right-to-left global rectangle uses earlier anchor");
        local._firstTime = now.AddDays(-20);
        Check(NativeZones.Capture([local],null,_=>int.MinValue,now)[0].Text=="20天前", "drag before loaded history");
        local.Visible = false;
        Check(NativeZones.Capture([local],null,_=>0,now).Length==0, "hidden rectangle removed on next read");
        Check(ZoneLabels.Age(now.AddSeconds(-55),now)=="刚刚" && ZoneLabels.Age(anchor,anchor.AddMinutes(8))=="8分钟前" &&
              ZoneLabels.Age(now.AddHours(1),now)=="1小时后", "relative to supplied live or replay clock");

        DateTime[] times=[anchor, anchor, now, now];
        Check(ZoneLabels.BarAtOrBefore(anchor,4,i=>times[i])==1 &&
              ZoneLabels.BarAtOrBefore(now.AddSeconds(-1),4,i=>times[i])==1 &&
              ZoneLabels.BarAtOrBefore(now,4,i=>times[i])==3, "ties use the final matching range bar");
        int lookups=0;
        Check(ZoneLabels.BarAtOrBefore(anchor.AddSeconds(12345),1_000_000,i=>{lookups++; return anchor.AddSeconds(i);})==12345
              && lookups<=21, "long histories use logarithmic anchor lookups");
        var area=new Rectangle(40,20,240,120);
        Check(ZoneLabels.LabelY(area,50,90,12)==36 && ZoneLabels.LabelY(area,-200,40,12)==20 &&
              ZoneLabels.LabelY(area,-200,10,12)==null && ZoneLabels.LabelY(area,150,185,12)==null, "clip to price pane");
        List<LabelCandidate> candidates = [new("old",36,new Size(36,12),anchor),new("new",36,new Size(33,12),now),
                                          new("third",80,new Size(26,12),anchor)];
        var placed=ZoneLabels.Arrange(area,candidates);
        Check(placed[0].Text=="new" && placed[0].Location==new Point(area.Right-4-33,36) &&
              placed[1].Location.X+36 < placed[0].Location.X && placed[1].Location.Y==36 &&
              placed[2].Location.X==area.Right-4-26, "labels keep their price and share additional columns only on overlap");
        using var indicator = new RectangleAgeIndicator();
        Check(indicator.FontSize==9,"ATAS can construct the installed indicator type with its default small font");
    }

    private static void Check(bool condition,string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Console.WriteLine("PASS "+name);
    }
}
