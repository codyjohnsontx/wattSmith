using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using WattSmith.Core.Timing;
using WattSmith.Ftms;
using WattSmith.Ftms.Check;
using WattSmith.Ftms.Gatt;

namespace WattSmith.App;

public partial class KickrCheckWindow : Window
{
    private readonly Func<IBluetoothCentral>? createCentral;
    private readonly IClock clock;
    private readonly string checksFolder;
    private readonly string bluetoothDescription;
    private readonly KickrCheckOptions options;
    private readonly Func<DateTimeOffset> now;
    private IBluetoothCentral? central;
    private CancellationTokenSource? running;

    public KickrCheckWindow()
        : this(AppServices.CreateBluetoothCentral, new DispatcherClock(), AppServices.ChecksFolder, AppServices.BluetoothDescription)
    {
    }

    public KickrCheckWindow(
        Func<IBluetoothCentral>? createCentral,
        IClock clock,
        string checksFolder,
        string bluetoothDescription,
        KickrCheckOptions? options = null,
        Func<DateTimeOffset>? now = null)
    {
        this.createCentral = createCentral;
        this.clock = clock;
        this.checksFolder = checksFolder;
        this.bluetoothDescription = bluetoothDescription;
        this.options = options ?? new KickrCheckOptions();
        this.now = now ?? (() => DateTimeOffset.UtcNow);
        InitializeComponent();

        BluetoothText.Text = $"Bluetooth: {bluetoothDescription}.";
        if (createCentral is null)
        {
            UseFakeTrainerCheckBox.IsChecked = true;
            UseFakeTrainerCheckBox.IsEnabled = false;
            BluetoothText.Text += " This build has no Bluetooth adapter, so only the fake trainer is available.";
        }
    }

    // The folder of the last saved report, once a run finished.
    public string? SavedFolder { get; private set; }

    private async void OnRunClick(object? sender, RoutedEventArgs e)
    {
        if (running is not null)
        {
            running.Cancel();
            return;
        }
        try
        {
            await RunCheckAsync();
        }
        catch (Exception ex)
        {
            // An exception must not escape an async void handler, or it can close the app.
            ResultText.Text = $"The check could not run: {ex.Message}";
        }
    }

    private async Task RunCheckAsync()
    {
        var runOptions = options with { ShowEveryDevice = ShowEveryDeviceCheckBox.IsChecked == true };
        FakeFtmsDevice? fake = null;
        IBluetoothCentral target;
        if (UseFakeTrainerCheckBox.IsChecked == true)
        {
            fake = new FakeFtmsDevice(clock);
            target = FakeBluetoothCentral.WithTrainer(clock, fake);
        }
        else
        {
            // One adapter per window: on the Mac it owns the system Bluetooth manager.
            target = central ??= createCentral!();
        }

        var check = new KickrCheck(target, clock, runOptions, UserAgent(fake is not null), now);
        if (fake is not null) _ = new FakeRider(check, fake, clock);
        check.StepChanged += (_, _) => OnUi(() => ShowSteps(check));
        check.LogAdded += (_, args) => OnUi(() => AppendLog(args.Line));
        check.PromptChanged += (_, args) => OnUi(() => ShowPrompt(args.Text));
        check.LiveReading += (_, args) => OnUi(() => LiveText.Text = DescribeReading(args));

        running = new CancellationTokenSource();
        RunButton.Content = "Stop";
        ShowEveryDeviceCheckBox.IsEnabled = false;
        UseFakeTrainerCheckBox.IsEnabled = false;
        OpenFolderButton.IsVisible = false;
        LogBox.Text = "";
        ResultText.Text = "Running.";
        LiveText.Text = "Power -, cadence -";
        ShowSteps(check);

        KickrCheckResult result;
        try
        {
            result = await check.RunAsync(running.Token);
        }
        finally
        {
            running.Dispose();
            running = null;
            RunButton.Content = "Run KICKR check";
            ShowEveryDeviceCheckBox.IsEnabled = true;
            UseFakeTrainerCheckBox.IsEnabled = createCentral is not null;
            ShowPrompt("");
        }
        ShowSteps(check);

        var saved = KickrCheckFiles.Save(result, checksFolder, now());
        SavedFolder = saved.Folder;
        var files = saved.CapturePath is null
            ? $"The report is saved in {saved.Folder} (no bytes were recorded, so there is no capture)."
            : $"The report and the byte capture are saved in {saved.Folder}.";
        ResultText.Text = (result.Passed ? "Check passed. " : "Check not passed. ") + files;
        OpenFolderButton.IsVisible = true;
    }

    private async void OnOpenFolderClick(object? sender, RoutedEventArgs e)
    {
        if (SavedFolder is null) return;
        try
        {
            await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(SavedFolder));
        }
        catch (Exception ex)
        {
            ResultText.Text = $"Could not open the folder: {ex.Message}. It is {SavedFolder}.";
        }
    }

    private void ShowSteps(KickrCheck check)
    {
        StepsPanel.Children.Clear();
        for (var i = 0; i < check.Steps.Count; i++)
        {
            var step = check.Steps[i];
            var text = $"{i + 1}. {step.Title}: {Describe(step.Status)}";
            if (step.Detail.Length > 0) text += $"\n    {step.Detail}";
            StepsPanel.Children.Add(new TextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        }
    }

    private void ShowPrompt(string text)
    {
        PromptText.Text = text;
        PromptBorder.IsVisible = text.Length > 0;
    }

    private void AppendLog(string line)
    {
        LogBox.Text += line + "\n";
        LogBox.CaretIndex = LogBox.Text.Length;
    }

    private string UserAgent(bool fake)
    {
        var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "unknown";
        var bluetooth = fake ? "fake trainer" : bluetoothDescription;
        return $"WattSmith desktop {version} ({RuntimeInformation.OSDescription}; {bluetooth})";
    }

    private static string DescribeReading(LiveReadingEventArgs reading) =>
        string.Create(CultureInfo.InvariantCulture,
            $"Power {(reading.PowerWatts is { } w ? $"{w} W" : "-")}, cadence {(reading.CadenceRpm is { } c ? $"{c:0} rpm" : "-")}");

    private static string Describe(CheckStatus status) => status switch
    {
        CheckStatus.Running => "running",
        CheckStatus.Passed => "passed",
        CheckStatus.Warning => "passed with a warning",
        CheckStatus.Failed => "failed",
        CheckStatus.Skipped => "skipped",
        _ => "waiting",
    };

    // Check events can arrive on the Bluetooth adapter's thread.
    private static void OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }
}
