using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using WattSmith.Core.Timing;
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

    [AvaloniaFact]
    public void TheMainWindowOpensTheKickrCheck()
    {
        var window = new MainWindow();
        window.Show();

        var button = Find<Button>(window, "KickrCheckButton");

        Assert.Equal("KICKR check", button.Content);
        Assert.True(button.IsEffectivelyEnabled);
    }

    [AvaloniaFact]
    public void WithoutABluetoothAdapterOnlyTheFakeTrainerIsOffered()
    {
        var window = new KickrCheckWindow(null, new ManualClock(), folder, "none in this build");
        window.Show();

        var fake = Find<CheckBox>(window, "UseFakeTrainerCheckBox");

        Assert.True(fake.IsChecked);
        Assert.False(fake.IsEnabled);
        Assert.Equal("Run KICKR check", Find<Button>(window, "RunButton").Content);
    }

    [AvaloniaFact]
    public void OneButtonRunsTheWholeScriptOnTheFakeTrainerAndSavesTheFiles()
    {
        var clock = new ManualClock();
        var window = new KickrCheckWindow(null, clock, folder, "none in this build",
            now: () => new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        window.Show();
        var run = Find<Button>(window, "RunButton");

        run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Stop", run.Content);
        for (var tick = 0; window.SavedFolder is null; tick++)
        {
            Assert.True(tick < 100_000, "The check did not finish.");
            clock.Advance(100);
            Dispatcher.UIThread.RunJobs();
        }

        Assert.Equal("Run KICKR check", run.Content);
        Assert.StartsWith("Check passed.", Find<TextBlock>(window, "ResultText").Text);
        Assert.True(Find<Button>(window, "OpenFolderButton").IsVisible);
        var steps = Find<StackPanel>(window, "StepsPanel").Children.OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Equal(10, steps.Count);
        Assert.StartsWith("10. Re-send 250 W: passed", steps[9]);

        var report = File.ReadAllText(Path.Combine(window.SavedFolder, KickrCheckFiles.ReportFileName));
        Assert.Contains("Result: passed", report);
        Assert.Contains("fake trainer", report);
        var capture = CaptureFile.Parse(File.ReadAllText(Path.Combine(window.SavedFolder, "kickr-core-fake-1.0.json")));
        Assert.NotEmpty(capture.Notifications);
    }
}
