using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Text.Json.Nodes;

internal static class ReviewChart
{
    private static readonly Color Ink = Color.FromArgb(30, 50, 72), Blue = Color.FromArgb(33, 98, 167),
        Red = Color.FromArgb(177, 58, 57), Green = Color.FromArgb(0, 127, 108);
    private static DateTime Time(string value) => DateTime.Parse(value, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    public static void Draw(Review log, PlanOverlay overlay, string file)
    {
        var state = log.State;
        var v = log.View;
        var chart = log.Session["chart"]!;
        int w = checked((int)v.Num("width")), h = checked((int)v.Num("height"));
        if (w is < 16 or > 12000 || h is < 16 or > 12000 || (long)w*h > 32_000_000)
            throw new InvalidDataException("Invalid viewport.");
        using var image = new Bitmap(w + 108, h + 108);
        using var g = Graphics.FromImage(image);
        using var font = new Font("Microsoft YaHei", 13, FontStyle.Regular, GraphicsUnit.Pixel);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.FromArgb(244, 246, 249));
        const int top = 43;
        int bottom = h + top, first = (int)v.Num("first"), last = (int)v.Num("lastKnown");
        var plot = new Rectangle(0, top, w, h);
        double stride = v.Num("barWidth") + v.Num("spacing"), high = v.Num("top"), low = v.Num("bottom");
        double period = chart.Num("periodSeconds"), tick = chart.Num("tickSize");
        if (high <= low || stride <= 0 || period <= 0 || tick <= 0 || last - (long)first > 100000)
            throw new InvalidDataException("Invalid chart scale.");
        var open = Time(v.Text("firstUtc"));
        int X(double index) => (int)Math.Clamp(Math.Round(v.Num("firstX") - v.Num("x") + (index-first)*stride), -1e6, 1e6);
        int Y(double price) => top + (int)Math.Clamp(Math.Round((high-price)/(high-low)*(h-1)), -1e6, 1e6);
        int Anchor(string value)
        {
            var t = Time(value);
            return X(log.Anchors.TryGetValue(t, out int bar) ? bar : first + (t-open).TotalSeconds / period);
        }
        void Fill(Color color, int x, int y, int width, int height)
        {
            using var brush = new SolidBrush(color);
            g.FillRectangle(brush, x, y, Math.Max(1, width), Math.Max(1, height));
        }
        void Label(string text, int x, int y, Color color)
        {
            using var brush = new SolidBrush(color);
            g.DrawString(text, font, brush, x, y);
        }
        void Line(Color color, int x1, int y1, int x2, int y2, int width = 1, bool dashed = false)
        {
            using var pen = new Pen(color, Math.Clamp(width, 1, 8));
            if (dashed) pen.DashStyle = DashStyle.Dash;
            g.DrawLine(pen, x1, y1, x2, y2);
        }
        string known = Time(v.Text("knownUntilUtc")).AddHours(8).ToString("yyyy-MM-dd HH:mm:ss");
        Fill(Ink, 0, 0, image.Width, top);
        Label($"{chart.Text("instrument")}   {chart.Text("timeFrame")}      已揭示至 {known} 北京时间", 12, 11, Color.White);
        Label($"离线重建    ·    片段 {log.Segment}    ·    {TimeSpan.FromMilliseconds(log.LastMs):hh\\:mm\\:ss\\.fff}", Math.Max(440,w-193), 11, Color.White);
        double unit = tick * Math.Max(1, Math.Ceiling((high-low) * 55 / (h*tick)));
        for (int i = 0; i < 250; ++i)
        {
            double price = Math.Floor(high/unit)*unit - i*unit;
            if (price < low) break;
            var y = Y(price);
            Line(Color.FromArgb(221,227,234), 0,y,w,y);
            Label(price.ToString("0.########"),w+9,y-10,Ink);
        }
        int missing = 0, lastLabel = -75;
        for (int n = first; n <= last; ++n)
        {
            if (!log.Bars.TryGetValue(n, out var b)) { missing++; continue; }
            int x = X(n);
            if (x - lastLabel >= 74 && x >= 20 && x < w-20)
            {
                Label(Time(b.Text("openUtc")).AddHours(8).ToString("HH:mm:ss"), x-27,bottom+4,Ink);
                lastLabel = x;
            }
            g.SetClip(plot);
            var color = b.Num("open") > b.Num("close") ? Red : Blue;
            int y1 = Y(b.Num("open")), y2 = Y(b.Num("close"));
            int half = Math.Max(1, (int)(stride * .44));
            int center = stride < 26 ? x : x - half;
            Line(color, center, Y(b.Num("high")), center, Y(b.Num("low")));
            int body = Math.Clamp(half, 1, 6);
            Fill(color, center-body/2, Math.Min(y1,y2),body,Math.Abs(y2-y1));
            var rows = b.ArrayOf("levels").ToArray();
            if (stride >= 26 && rows.Length > 0)
            {
                int cell = Math.Max(1, (int)Math.Round(tick / (high-low) * (h-1)));
                var max = Math.Max(1, rows.Max(r => Math.Max(r.Num("bid"), r.Num("ask"))));
                foreach (var l in rows)
                {
                    var y = Y(l.Num("price")) - cell/2;
                    int bid = (int)Math.Max(1,l.Num("bid") / max * (half-4));
                    if (l.Num("bid") > 0) Fill(Red,x-bid-1,y,bid,cell-1);
                    if (l.Num("ask") > 0) Fill(Blue,x+1,y,(int)(l.Num("ask") / max * (half-4)),cell-1);
                }
            }
            g.ResetClip();
        }
        if (missing > 0) log.Findings.Add($"{missing} visible bars unavailable at the requested time.");
        g.SetClip(plot);
        if (v["maskX"] != null)
        {
            int mask = (int)(v.Num("maskX") - v.Num("x"));
            Fill(Color.FromArgb(244,246,249),mask,top,w-mask,h);
            Line(Color.DarkGoldenrod,mask,top,mask,bottom);
        }
        void Bracket(int a, int b, double entry, double target, double stop, bool cancelled, int alpha = 46, string? result = null)
        {
            int middle = Y(entry);
            foreach (var (price, color) in new[] { (target,Green), (stop,Red) })
            {
                if (result == "TP" && price == stop || result == "SL" && price == target) continue;
                int y = Y(price);
                if (alpha > 0) Fill(Color.FromArgb(alpha,color),a,Math.Min(y,middle),b-a,Math.Abs(middle-y));
                Line(color,a,y,b,y,1,cancelled);
                Label($"{Math.Abs(price-entry)/tick:0.##} ticks",Math.Min(b+4,w-95),y-18,color);
            }
            Line(Blue,a,middle,b,middle,2,cancelled);
        }
        foreach (var d in state.ArrayOf("drawings"))
        {
            if (!d.Flag("visible") || !d.Flag("onTimeFrame") || d.Flag("inPanel")) continue;
            string kind = d.Text("kind");
            int x1 = d["start"] == null ? 0 : Anchor(d.Text("start"));
            int x2 = d["end"] == null ? w : Anchor(d.Text("end"));
            int y1 = d["first"] == null ? top : Y(d.Num("first"));
            int y2 = d["second"] == null ? bottom : Y(d.Num("second"));
            int a = d.Flag("left") ? 0 : Math.Min(x1,x2), b = d.Flag("right") ? w : Math.Max(x1,x2);
            int width = Math.Clamp((int)d.Num("width"), 1, 8);
            var color = Color.FromArgb((int)d.Num("argb"));
            switch(kind)
            {
                case "Horizontal": case "HorizontalRay": Line(color,x1,y1,w,y1,width); break;
                case "Vertical": Line(color,x1,top,x1,bottom,width); break;
                case "Trend":
                    if (x1 != x2 && d.Flag("right"))
                    {
                        double slope = (y2 - y1) / (double)(x2 - x1);
                        int endX = x2 > x1 ? w : 0;
                        var startX = d.Flag("left") ? w - endX : x1;
                        int Project(int x) => (int)Math.Clamp(y1+slope*(x-x1),-1e6,1e6);
                        Line(color,startX,Project(startX),endX,Project(endX),width);
                    }
                    else Line(color,x1,y1,x2,y2,width);
                    break;
                case "Rectangle": case "HighlightY": case "HighlightX":
                    var fill = d["fillArgb"] == null ? color : Color.FromArgb((int)d.Num("fillArgb"));
                    Fill(Color.FromArgb(Math.Clamp((int)(2.55*d.Num("areaOpacity")),0,255),fill),a,Math.Min(y1,y2),b-a,Math.Abs(y2-y1));
                    Line(color,a,y1,b,y1,width);
                    Line(color,a,y2,b,y2,width);
                    Line(color,a,y1,a,y2,width);
                    Line(color,b,y1,b,y2,width);
                    break;
                case "FiboRetracement":
                    foreach (var level in d.ArrayOf("levels").Where(l => l.Flag("show")))
                    {
                        int y = Y(level.Num("price"));
                        var ink = Color.FromArgb((int)level.Num("argb"));
                        Line(ink,a,y,b,y,(int)level.Num("width"));
                        if (level.Flag("showText")) Label($"{level.Num("percentage"):0.##}% {level.Text("text")}",a+6,y-20,ink);
                    }
                    break;
                case "Label": Label(d.Text("text"), (int)(d.Num("pixelX")-v.Num("x")),top+(int)(d.Num("pixelY")-v.Num("y")),color); break;
                case "DrawingPosition":
                    if (overlay.Mode == "recorded")
                        Bracket(a,b,d.Num("entryPrice"),d.Num("first"),d.Num("second"),false);
                    break;
            }
        }
        foreach (var plan in overlay.Plans)
        {
            var p = state["tool"]?["preview"] is JsonObject preview && preview.Text("id") == plan.Text("id") ? preview : plan;
            int x = Anchor(p.Text("leftUtc"));
            int right = Math.Max(x+6,Anchor(p.Text("rightUtc")));
            bool cancelled = p["cancelledUtc"] != null;
            var key = cancelled ? "cancelled" : plan.Flag("selected") ? "focus" : "normal";
            int alpha = state["tool"]?["fillAlpha"]?[key]?.GetValue<int>() ?? (cancelled ? 12 : 46);
            Bracket(x,right,p.Num("entryPrice"),p.Num("targetPrice"),p.Num("stopPrice"),cancelled,Math.Clamp(alpha,0,255),
                ChartReviewClient.ResultSide(state, p));
        }
        if (state["pointer"] is JsonObject pointer && pointer.Text("target") == "chart")
        {
            int x = (int)(pointer.Num("x") - v.Num("x")), y = top + (int)(pointer.Num("y") - v.Num("y"));
            Line(Ink,0,y,w,y,1,true);
            Line(Ink,x,top,x,bottom,1,true);
            Fill(Ink,x-3,y-3,7,7);
            Fill(Ink,Math.Max(0,x-60),Math.Max(top,y-27),142,22);
            Label($"{Time(pointer.Text("barUtc")).AddHours(8):HH:mm:ss}   {pointer.Num("price"):0.########}",
                Math.Max(2,x-57),Math.Max(top,y-26),Color.White);
        }
        g.ResetClip();
        var status = overlay.Mode switch
        {
            "none" => "已隐藏计划",
            "single" => "仅显示指定计划",
            _ when overlay.RecordedHidden => "录制时已隐藏模拟计划",
            _ => $"模拟状态   {state["tool"]?.Text("message")}"
        };
        Label($"{status}        仅重建已记录的主图形状与行情，不含外部指标图层", 10,bottom+34,Ink);
        using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
        image.Save(output,ImageFormat.Png);
    }
}
