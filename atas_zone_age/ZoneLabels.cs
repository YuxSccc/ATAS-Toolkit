using System;
using System.Collections.Generic;
using System.Drawing;

namespace AtasZoneAge;

internal readonly record struct AgeZone(DateTime Start, int StartBar, bool ExtendLeft, decimal High, decimal Low, string Text);
internal readonly record struct LabelCandidate(string Text, int Y, Size Size, DateTime Start);
internal readonly record struct PlacedLabel(string Text, Point Location);

internal static class ZoneLabels
{
    internal static string Age(DateTime start, DateTime clock)
    {
        // Both values use ATAS's UTC tick axis. Persisted anchors can have Kind=Unspecified.
        var elapsed = clock - start;
        var length = elapsed.Duration();
        var past = elapsed >= TimeSpan.Zero;
        var suffix = past ? "前" : "后";
        if (length.Days > 0) return $"{length.Days}天{suffix}";
        if (length.Hours > 0)
            return length.Minutes == 0 ? $"{length.Hours}小时{suffix}" : $"{length.Hours}小时{length.Minutes}分{suffix}";
        return length.Minutes > 0 ? $"{length.Minutes}分钟{suffix}" : past ? "刚刚" : "即将";
    }

    // ATAS selects the last candle starting at or before the anchor, including equal tick/range-bar times.
    internal static int BarAtOrBefore(DateTime start, int count, Func<int, DateTime> timeAt)
    {
        int lo = 0, hi = count - 1;
        while (lo < hi)
        {
            int mid = lo + (hi - lo + 1) / 2;
            if (timeAt(mid) <= start) lo = mid;
            else hi = mid - 1;
        }
        return lo;
    }

    internal static int? LabelY(Rectangle pane, int upperY, int lowerY, int textHeight)
    {
        int top = Math.Min(upperY, lowerY), bottom = Math.Max(upperY, lowerY);
        if (textHeight <= 0 || pane.Height < textHeight || bottom < pane.Top || top >= pane.Bottom) return null;
        return (int)Math.Max(pane.Top, (long)top - textHeight - 2);
    }

    // Keep each label at its own price. Neighbouring levels share extra columns only when they collide.
    internal static List<PlacedLabel> Arrange(Rectangle pane, List<LabelCandidate> candidates)
    {
        var output = new List<PlacedLabel>(candidates.Count);
        if (candidates.Count == 0) return output;
        candidates.Sort((a,b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : b.Start.CompareTo(a.Start));
        const int rightPadding = 4, gap = 3;
        int widest = 0;
        foreach (var item in candidates) widest = Math.Max(widest, item.Size.Width);
        int stride = widest + gap;
        var bottoms = new List<int>();
        foreach (var item in candidates)
        {
            int col = 0;
            while (col < bottoms.Count && bottoms[col] + 1 > item.Y) col++;
            int x = pane.Right - rightPadding - col * stride - item.Size.Width;
            if (x < pane.Left) continue;
            int bottom = item.Y + item.Size.Height;
            if (col == bottoms.Count) bottoms.Add(bottom);
            else bottoms[col] = bottom;
            output.Add(new PlacedLabel(item.Text, new Point(x, item.Y)));
        }
        return output;
    }
}
