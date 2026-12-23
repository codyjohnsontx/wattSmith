using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using WattSmith.Core.Timing;
using WattSmith.Ftms;
using WattSmith.Ftms.Capture;
using WattSmith.Ftms.Check;
using Xunit;

namespace WattSmith.App.Tests;

public sealed class KickrCheckWindowTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "wattsmith-check-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    private static T Find<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private KickrCheckWindow WindowFor(FakeFtmsDevice trainer, ManualClock clock) =>
        new(() => FakeBluetoothCentral.WithTrainer(clock, trainer), clock, folder, "fake trainer",
            now: () => new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));

    private static void AdvanceUntil(ManualClock clock, Func<bool> done)
    {
        for (var tick = 0; !done(); tick++)
        {
            Assert.True(tick < 100_000, "The check did not get there.");
            clock.Advance(100);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void TheMainWindowOpensTheKickrCheck()
    {
        var window = new MainWindow();
        window.Show();

        var button = Find<Button>(window, "KickrCheckButton");

        Assert.Equal("KICKR check", button.Content);
        Assert.True(button.IsEffectivelyEnabled);
        Click(button);
        var check = Assert.IsType<KickrCheckWindow>(Assert.Single(window.OwnedWindows));
        Assert.True(check.IsVisible);

        // A second click shows the same window.
        Click(button);
        Assert.Same(check, Assert.Single(window.OwnedWindows));
        window.Close();
    }

    [AvaloniaFact]
    public void WithoutABluetoothAdapterTheCheckCannotRun()
    {
        var window = new KickrCheckWindow(null, new ManualClock(), folder, "none in this build");
        window.Show();
        var run = Find<Button>(window, "RunButton");

        Assert.False(run.IsEffectivelyEnabled);
        Assert.Contains("no Bluetooth adapter", Find<TextBlock>(window, "BluetoothText").Text);
        Click(run);
        Assert.Null(window.CurrentCheck);
        Assert.False(Directory.Exists(folder));
    }

    [AvaloniaFact]
    public void OneButtonRunsTheWholeScriptOnTheFakeTrainerAndSavesTheFiles()
    {
        var clock = new ManualClock();
        var trainer = new FakeFtmsDevice(clock);
        var window = WindowFor(trainer, clock);
        window.Show();
        var run = Find<Button>(window, "RunButton");

        Click(run);
        Assert.Equal("Stop", run.Content);
        _ = new FakeRider(window.CurrentCheck!, trainer, clock);
        AdvanceUntil(clock, () => window.SavedFolder is not null);

        Assert.Equal("Run KICKR check", run.Content);
        Assert.StartsWith("Result: passed.", Find<TextBlock>(window, "ResultText").Text);
        Assert.True(Find<Button>(window, "OpenFolderButton").IsVisible);
        var steps = Find<StackPanel>(window, "StepsPanel").Children.OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Equal(10, steps.Count);
        Assert.StartsWith("10. Re-send 250 W: passed", steps[9]);

        var report = File.ReadAllText(Path.Combine(window.SavedFolder!, KickrCheckFiles.ReportFileName));
        Assert.Contains("Result: passed", report);
        Assert.Contains("fake trainer", report);
        var capture = CaptureFile.Parse(File.ReadAllText(Path.Combine(window.SavedFolder!, "kickr-core-fake-1.0.json")));
        Assert.NotEmpty(capture.Notifications);
    }

    [AvaloniaFact]
    public void AHoldThatMissesItsTargetIsNamedOnScreen()
    {
        var clock = new ManualClock();
        var trainer = new FakeFtmsDevice(clock, new FakeFtmsOptions { ErgTimeConstantMs = 10_000_000 });
        var window = WindowFor(trainer, clock);
        window.Show();

        Click(Find<Button>(window, "RunButton"));
        _ = new FakeRider(window.CurrentCheck!, trainer, clock);
        AdvanceUntil(clock, () => window.SavedFolder is not null);

        var text = Find<TextBlock>(window, "ResultText").Text;
        Assert.StartsWith("Result: Completed with warnings.", text);
        Assert.Contains("Warning: Set 150 W and hold", text);
        Assert.Contains("Warning: Set 250 W and hold", text);
        Assert.DoesNotContain("passed", text);
    }

    [AvaloniaFact]
    public void AFolderThatCannotBeWrittenStopsTheCheckBeforeItStarts()
    {
        var clock = new ManualClock();
        var blocker = Path.GetTempFileName();
        try
        {
            var trainer = new FakeFtmsDevice(clock);
            var window = new KickrCheckWindow(() => FakeBluetoothCentral.WithTrainer(clock, trainer), clock,
                Path.Combine(blocker, "checks"), "fake trainer");
            window.Show();

            Click(Find<Button>(window, "RunButton"));

            Assert.Null(window.CurrentCheck);
            Assert.StartsWith("The check did not start", Find<TextBlock>(window, "ResultText").Text);
        }
        finally
        {
            File.Delete(blocker);
        }
    }

    [AvaloniaTheory]
    [InlineData("SaveAgainButton")]
    [InlineData("RunButton")]
    public void AFailedSaveKeepsTheRunUntilItIsSaved(string buttonThatSaves)
    {
        var clock = new ManualClock();
        var trainer = new FakeFtmsDevice(clock);
        var window = WindowFor(trainer, clock);
        window.Show();
        var run = Find<Button>(window, "RunButton");
        Click(run);
        _ = new FakeRider(window.CurrentCheck!, trainer, clock);

        // A file where the checks folder was, so nothing can be written there.
        Directory.Delete(folder, recursive: true);
        File.WriteAllText(folder, "");
        try
        {
            AdvanceUntil(clock, () => Equals(run.Content, "Run KICKR check"));
            Assert.Null(window.SavedFolder);
            var text = Find<TextBlock>(window, "ResultText").Text;
            Assert.StartsWith("Result: passed.", text);
            Assert.Contains("could not be saved", text);

            // Another run does not start while this one cannot be saved.
            var finished = window.CurrentCheck;
            Click(run);
            Assert.Same(finished, window.CurrentCheck);
            Assert.True(Find<Button>(window, "SaveAgainButton").IsVisible);
            Assert.Contains("could not be saved", Find<TextBlock>(window, "ResultText").Text);
        }
        finally
        {
            File.Delete(folder);
        }

        Click(Find<Button>(window, buttonThatSaves));

        Assert.NotNull(window.SavedFolder);
        Assert.True(File.Exists(Path.Combine(window.SavedFolder!, "kickr-core-fake-1.0.json")));
    }

    [AvaloniaFact]
    public void ClosingWithAnUnsavedRunAsksForASecondClose()
    {
        var clock = new ManualClock();
        var trainer = new FakeFtmsDevice(clock);
        var window = WindowFor(trainer, clock);
        window.Show();
        var run = Find<Button>(window, "RunButton");
        var closed = false;
        window.Closed += (_, _) => closed = true;
        Click(run);
        _ = new FakeRider(window.CurrentCheck!, trainer, clock);

        // A file where the checks folder was, so nothing can be written there.
        Directory.Delete(folder, recursive: true);
        File.WriteAllText(folder, "");
        try
        {
            AdvanceUntil(clock, () => Equals(run.Content, "Run KICKR check"));
            Assert.Null(window.SavedFolder);

            window.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.False(closed);
            Assert.Contains("Close the window again to discard this run", Find<TextBlock>(window, "ResultText").Text);

            window.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.True(closed);
        }
        finally
        {
            File.Delete(folder);
        }
    }

    [AvaloniaFact]
    public void AFailedSaveAgainAfterARefusedCloseStillAsksBeforeDiscarding()
    {
        var clock = new ManualClock();
        var trainer = new FakeFtmsDevice(clock);
        var window = WindowFor(trainer, clock);
        window.Show();
        var run = Find<Button>(window, "RunButton");
        var closed = false;
        window.Closed += (_, _) => closed = true;
        Click(run);
        _ = new FakeRider(window.CurrentCheck!, trainer, clock);

        Directory.Delete(folder, recursive: true);
        File.WriteAllText(folder, "");
        try
        {
            AdvanceUntil(clock, () => Equals(run.Content, "Run KICKR check"));

            window.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.False(closed);

            // The rider tries "Save the files again", and it fails again.
            Click(Find<Button>(window, "SaveAgainButton"));
            Assert.Null(window.SavedFolder);

            // The next close is refused again and warns once more.
            window.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.False(closed);
            Assert.Contains("Close the window again to discard this run", Find<TextBlock>(window, "ResultText").Text);
        }
        finally
        {
            File.Delete(folder);
        }
        window.Close();
        Dispatcher.UIThread.RunJobs();
        // That close tried to save again (the run's folder is gone with the old
        // checks folder, so it failed) and then let the rider discard it.
        Assert.True(closed);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosingDuringARunReleasesTheTrainerFirst(bool closeMainWindow)
    {
        var clock = new ManualClock();
        var trainer = new FakeFtmsDevice(clock);
        var main = new MainWindow();
        main.Show();
        var window = WindowFor(trainer, clock);
        window.Show(main);
        var closed = false;
        window.Closed += (_, _) => closed = true;
        var mainClosed = false;
        main.Closed += (_, _) => mainClosed = true;
        Click(Find<Button>(window, "RunButton"));
        AdvanceUntil(clock, () => trainer.TargetWatts == 150);

        if (closeMainWindow) main.Close();
        else window.Close();
        Assert.False(closed);
        AdvanceUntil(clock, () => closed);

        Assert.Equal(closeMainWindow, mainClosed);
        // Reset is op code 0x01 (FTMS 4.16.1).
        Assert.Equal(new byte[] { 0x01 }, trainer.Writes[^1]);
        Assert.False(trainer.IsConnected);
        Assert.NotNull(window.SavedFolder);
    }
}
