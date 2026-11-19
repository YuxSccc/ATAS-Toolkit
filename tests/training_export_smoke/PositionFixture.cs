using System;

namespace OFT.Platform.DrawingObjects;

public sealed class DrawingPosition
{
    public string Id { get; set; } = "native-position";
    public bool LongPosition { get; set; } = true;
    public bool IsCompleted { get; set; } = true;
    public bool Selected { get; set; }
    public bool Visible { get; set; } = true;
    public bool IsObjectInPanel { get; set; }
    public DateTime FirstTime { get; set; } = new(2026, 11, 7, 9, 0, 0);
    public DateTime SecondTime { get; set; } = new(2026, 11, 7, 9, 20, 0);
    public decimal TrueFirstPrice { get; set; } = 105;
    public decimal TrueSecondPrice { get; set; } = 100;
    public decimal TrueThirdPrice { get; set; } = 95;
}
