using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TrainingPlanExport;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var passed = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException("FAILED: " + name);
            passed++;
            Console.WriteLine("PASS: " + name);
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var t = new DateTime(2026, 11, 7, 9, 0, 0, DateTimeKind.Utc);
        var context = new ExportContext("GCZ6", "TimeFrame", "M1", 0.1m, 8, 0, t);
        var plans = new[] { new TrainingPlan("p1", true, t, t.AddMinutes(1), 4200, 4195, 4210, true, true) };
        var dialog = new TrainingExportDialog(context, plans, Array.Empty<TrainingWindow>(), t, t.AddHours(1), false, false);
        var root = (FrameworkElement)dialog.Content;
        root.Measure(new Size(844, 524));
        root.Arrange(new Rect(0, 0, 844, 524));
        root.UpdateLayout();
        app.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        var controls = Descendants(root).ToArray();
        var grid = controls.OfType<DataGrid>().Single();
        var range = grid.Items.Cast<RangeRow>().Single();
        Check(range.Start == "2026-11-07 17:00:00" && range.End == "2026-11-07 18:00:00", "dialog converts UTC ranges to chart timezone");
        Check(grid.Columns.Count == 3 && grid.ActualHeight >= 100, "range grid has editable label/start/end and usable height");
        var cellValues = Descendants(grid).OfType<TextBlock>().Select(x => x.Text).ToArray();
        Check(cellValues.Contains(range.Start) && cellValues.Contains(range.End), "WPF bindings display range values");
        var add = controls.OfType<Button>().Single(x => Equals(x.Content, "添加区间"));
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(grid.Items.Count == 2 && ((RangeRow)grid.Items[1]).Start == "2026-11-07 18:00:01", "new inclusive interval starts after previous boundary");
        grid.SelectedIndex = 1;
        controls.OfType<Button>().Single(x => Equals(x.Content, "删除选中区间")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(grid.Items.Count == 1, "remove interval does not remove chart drawings");
        Check(controls.OfType<CheckBox>().Count() == 2 && controls.OfType<TextBox>().Any(x => x.Text == "0"), "selection/visibility filters and zero entry correction available");
        if (args.Length > 0)
        {
            var bitmap = new RenderTargetBitmap(844, 524, 96, 96, PixelFormats.Pbgra32);
            var background = new DrawingVisual();
            using (var dc = background.RenderOpen()) dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 844, 524));
            bitmap.Render(background);
            bitmap.Render(root);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(args[0]);
            png.Save(output);
            Console.WriteLine("Dialog layout saved: " + args[0]);
        }
        dialog.Close();
        app.Shutdown();
        Console.WriteLine($"{passed} training-export UI checks passed.");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
