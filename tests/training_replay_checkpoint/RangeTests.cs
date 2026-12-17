using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Advanced_Time_And_Sales;
using OFT.Controls.Chart;
using OFT.Controls.Chart.TimeFrameSelector;
using OFT.Platform.Core.Models.Chart;
using TrainingPlanExport;
using static Program;

internal sealed partial class ChartFixture
{
    public static async Task VerifyDates(Bar[] bars, string root)
    {
        var original = new TimeFrameParameters
        {
            Period = Advanced_Time_And_Sales.ChartPeriod.TimeFrame, PeriodParameters = new MinuteTimeFrame(),
            CustomDaysCount = 20, LoadCustomDateSetting = true,
            CustomDateSetting = TimeframeCustomDateSettingType.DaysCount,
            CustomStartDate = new DateTime(2000, 1, 1), CustomEndDate = new DateTime(2000, 2, 1)
        };
        var first = new ReviewDates(new(2025, 9, 29), new(2025, 10, 6));
        var next = first with { To = first.To.AddDays(1) };
        var a = ChartDates.WithDates(original, first);
        var b = ChartDates.WithDates(a, next);
        Check(ChartDates.Fixed(a) == first && ChartDates.Fixed(b) == next &&
            a.CustomEndDate == new DateTime(2025, 10, 6) && !a.IgnoreAutoSetDate &&
            a.IsCustomPeriodSet == true && a.LoadCustomDateSetting && a.CustomDateSetting == TimeframeCustomDateSettingType.DaysPeriod &&
            a.Period == original.Period && a.PeriodParameters is MinuteTimeFrame && a.CustomDaysCount == 20,
            "date mode uses inclusive local calendar dates and a cloned chart period");
        Check(ChartDates.Fixed(original) == null && original.CustomStartDate.Year == 2000,
            "rolling mode ignores stale custom dates and original settings are unchanged");

        using var f = new ChartFixture(bars, root);
        void Switch(TimeFrameParameters frame)
        {
            f.View.TimeFrame = frame;
            f.RenderIndicator(f._raster.Context);
            Check(f.Read("_store") != null, "chart range has writable test storage");
        }
        ReplayBook Book() => (ReplayBook)f.Read("_book")!;
        Switch(a);
        f.Press("Start");
        await f.Settle();
        f.Press("Long");
        await f.Settle();
        f.Place(11, 39160);
        await f.Settle();
        var id = Book().Plans.Single().Id;
        var start = Book().CutUtc;
        f.View.BarsWidth += 8;
        f.View.LastVisibleBarNumber++;
        f._indicator.TrainingGroup = "ignored";
        Switch(a);
        Check(Book().Plans.Single().Id == id && Book().CutUtc == start, "zoom and manual group edits preserve the automatic range");
        Switch(b);
        Check(!Book().Active && Book().Plans.Length == 0 && f.Read("_resume") == null &&
            f.Read("_selected") == null && !(f.Read("_undo") as ReplayUndo)!.Available, "one-day change, same candles, new training");
        f.Press("Start");
        await f.Settle();
        f.Press("Next");
        await f.Settle();
        var secondStart = Book().CutUtc;
        Switch(a);
        Check(Book().Plans.Single().Id == id && Book().CutUtc == start, "A restored after switching to B");
        Switch(b);
        Check(Book().Plans.Length == 0 && Book().CutUtc == secondStart && secondStart != start, "B restored without A's plan");
        Switch(ChartDates.WithDates(a, first with { From = first.From.AddDays(1) }));
        Check(!Book().Active && Book().Plans.Length == 0 && Book().CutUtc == null, "changing only the first date is a new training");
        using var reopened = new ChartFixture(bars, root);
        reopened.View.TimeFrame = a;
        reopened.RenderIndicator(reopened._raster.Context);
        Check(((ReplayBook)reopened.Read("_book")!).Plans.Single().Id == id, "reopening the same range finds its book");
        reopened._indicator.RecordingDirectory = Path.Combine(root, "recordings");
        reopened._indicator.ScreenshotSeconds = 0;
        reopened.Press("RecordWithMic");
        await reopened.Settle();
        var recording = (RecordingSession)reopened.Read("_recording")!;
        reopened.View.TimeFrame = b;
        await reopened.Settle();
        await recording.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        using var header = JsonDocument.Parse(File.ReadLines(Path.Combine(recording.DirectoryPath, "events.jsonl")).First());
        var chart = header.RootElement.GetProperty("data").GetProperty("chart");
        Check(reopened.Read("_recording") == null &&
            chart.GetProperty("trainingDates").Deserialize<ReviewDates>(ChartReviewProtocol.Json) == first &&
            chart.GetProperty("group").GetString() == "dates:2025-09-29..2025-10-06",
            "recording keeps the original picker range and stops before switching training");
        reopened._indicator.ReviewChannel = "test" + Guid.NewGuid().ToString("N")[..12];
        reopened._indicator.AllowHistoryChange = true;
        typeof(TrainingReplayIndicator).GetMethod("OnFinishRecalculate", Private)!.Invoke(reopened._indicator, null);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(reopened.Read("_reviewServer") is ChartReviewServer,
            "dedicated history listener can rebind after calculation before any new chart paint");
        await reopened.Settle();
        Check(reopened.Read("_view") == null && reopened.Read("_store") == null &&
            !((ReplayBook)reopened.Read("_book")!).Active && reopened._indicator.CurrentTraining == "专用截图图表",
            "dedicated capture detaches the training book and controls");
        reopened.View.TimeFrame = a;
        await reopened.Settle();
        Check(reopened.Read("_store") == null && ((ReplayBook)reopened.Read("_book")!).Plans.Length == 0,
            "changing history on a dedicated chart does not read simulated plans");
        reopened._indicator.AllowHistoryChange = false;
        reopened._indicator.ReviewChannel = "";
        await reopened.Settle();
        Check(((ReplayBook)reopened.Read("_book")!).Plans.Single().Id == id,
            "disabling the dedicated chart restores the matching training");
    }
}

internal static class RangeTests
{
    public static async Task VerifyPipe(string tool)
    {
        var channel = "test" + Guid.NewGuid().ToString("N")[..12];
        var previous = new System.IO.Pipes.NamedPipeServerStream(ChartReviewProtocol.Pipe(channel),
            System.IO.Pipes.PipeDirection.InOut, 1);
        var id = Guid.NewGuid();
        var dates = new ReviewDates(new(2025, 9, 29), new(2025, 10, 6));
        HistoryStatus state = new(id, "test", "GC", "COMEX", "TimeFrame", "M5", 300, null,
            null, null, 0, false, false, "disabled", null, "");
        int applied = 0, polls = 0;
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ChartReviewServer Connect() => new(channel, Dispatcher.CurrentDispatcher, (_, _) =>
            throw new InvalidOperationException("Unexpected screenshot"), (command, _) =>
        {
            if (command.Operation == "range-status")
            {
                if (applied > 0 && ++polls >= 2)
                    state = state with { Loading = false, Bars = 1656,
                        FirstUtc = new DateTime(2025, 9, 28, 22, 0, 0, DateTimeKind.Utc),
                        LastUtc = new DateTime(2025, 10, 6, 20, 55, 0, DateTimeKind.Utc) };
                return new(state);
            }
            if (command.ChartId != id || command.Dates != dates) throw new InvalidOperationException("Wrong panel or dates");
            return new(state, () =>
            {
                ++applied;
                state = state with { Dates = dates, Loading = true };
                accepted.TrySetResult();
            });
        });
        async Task<(int Code, string Output)> Call(params string[] args)
        {
            using var cli = new Process
            {
                StartInfo = new ProcessStartInfo("dotnet")
                {
                    ArgumentList = { tool, "--atas", channel },
                    UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true, RedirectStandardError = true
                }
            };
            foreach (var a in args) cli.StartInfo.ArgumentList.Add(a);
            cli.Start();
            var stdout = cli.StandardOutput.ReadToEndAsync();
            var stderr = cli.StandardError.ReadToEndAsync();
            await cli.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12));
            return (cli.ExitCode, (await stdout) + (await stderr));
        }
        Task<(int Code, string Output)> loading;
        using (var server = Connect())
        {
            try
            {
                for (int i = 0; i < 25 && !server.Notice.Contains("上一实例"); ++i) await Task.Delay(30);
                Check(server.Notice.Contains("上一实例"), "new listener respects a busy channel during reload");
            }
            finally { previous.Dispose(); }
            var status = await Call("--range-status");
            Check(status.Code == 0 && status.Output.Contains("disabled") && applied == 0, "range query has no loading side effects");
            Check((await Call("--load-range", "2025-09-29", "2025-10-06")).Code != 0 && applied == 0, "ordinary screenshot channel refuses date changes");
            state = state with { Dedicated = true, Blocked = null };
            Check((await Call("--load-range", "2025-10-07", "2025-10-06")).Code != 0 && applied == 0, "invalid dates cannot trigger a load");
            loading = Call("--load-range", "2025-09-29", "2025-10-06");
            await accepted.Task.WaitAsync(TimeSpan.FromSeconds(4));
        }
        // ATAS can destroy the indicator after acknowledging a date change.
        // Leave the endpoint offline for longer than one client connection timeout.
        await Task.Delay(3200);
        using var reloaded = Connect();
        var result = await loading;
        if (result.Code != 0) throw new InvalidOperationException(result.Output);
        var final = JsonSerializer.Deserialize<HistoryStatus>(result.Output, ChartReviewProtocol.Json)!;
        Check(final.Dates == dates && final.Bars == 1656 && applied == 1 && polls >= 3,
            "a recreated listener confirms stable candles after disconnection with only one load request");
    }
}
