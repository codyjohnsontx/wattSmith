using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using WattSmith.Core.Timing;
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
    // A finished run whose files are not on disk yet.
    private (KickrCheckResult Result, string Folder)? unsaved;
    // Set after a close was refused because of an unsaved run; the next close
    // discards it, unless another save is tried first.
    private bool discardUnsaved;
    // The window to close once a run that was interrupted by closing has ended.
    private Window? closeAfterRun;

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
            RunButton.IsEnabled = false;
            ShowEveryDeviceCheckBox.IsEnabled = false;
            BluetoothText.Text += " This build has no Bluetooth adapter, so the check cannot run.";
        }
    }

    // The run in progress, or the last one.
    public KickrCheck? CurrentCheck { get; private set; }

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
        var closing = closeAfterRun;
        closeAfterRun = null;
        if (unsaved is null) closing?.Close();
    }

    // Closing during a run stops the script first, so the trainer is released
    // and the files are saved. A cancelled close of the main window or the app
    // is finished by closing the main window.
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (running is not null)
        {
            e.Cancel = true;
            closeAfterRun = e.CloseReason == WindowCloseReason.WindowClosing ? closeAfterRun ?? this : Owner as Window ?? this;
            ResultText.Text = "Stopping the check and releasing the trainer.";
            Dispatcher.UIThread.Post(() => running?.Cancel());
        }
        else if (unsaved is not null && !discardUnsaved)
        {
            // A finished run whose files could not be saved: try once more, and
            // keep the window open unless the rider closes it a second time.
            SaveFiles();
            if (unsaved is not null)
            {
                e.Cancel = true;
                discardUnsaved = true;
                ResultText.Text += " Close the window again to discard this run.";
            }
        }
        base.OnClosing(e);
    }

    private async Task RunCheckAsync()
    {
        if (createCentral is null) return;
        SaveFiles();
        if (unsaved is not null) return;
        string folder;
        try
        {
            folder = KickrCheckFiles.CreateFolder(checksFolder, now());
        }
        catch (Exception ex)
        {
            ResultText.Text = $"The check did not start, because its files cannot be saved in {checksFolder}: {ex.Message}";
            return;
        }

        var runOptions = options with { ShowEveryDevice = ShowEveryDeviceCheckBox.IsChecked == true };
        // One adapter per window: on the Mac it owns the system Bluetooth manager.
        central ??= createCentral();
        var check = new KickrCheck(central, clock, runOptions, UserAgent(), now);
        CurrentCheck = check;
        check.StepChanged += (_, _) => OnUi(() => ShowSteps(check));
        check.LogAdded += (_, args) => OnUi(() => AppendLog(args.Line));
        check.PromptChanged += (_, args) => OnUi(() => ShowPrompt(args.Text));
        check.LiveReading += (_, args) => OnUi(() => LiveText.Text = DescribeReading(args));

        running = new CancellationTokenSource();
        RunButton.Content = "Stop";
        ShowEveryDeviceCheckBox.IsEnabled = false;
        OpenFolderButton.IsVisible = false;
        SaveAgainButton.IsVisible = false;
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
            ShowPrompt("");
        }
        ShowSteps(check);

        unsaved = (result, folder);
        SaveFiles();
    }

    private void OnSaveAgainClick(object? sender, RoutedEventArgs e) => SaveFiles();

    private void SaveFiles()
    {
        if (unsaved is not { } run) return;
        var outcome = DescribeOutcome(run.Result);
        try
        {
            var saved = KickrCheckFiles.Save(run.Result, run.Folder);
            unsaved = null;
            discardUnsaved = false;
            SavedFolder = saved.Folder;
            ResultText.Text = outcome + (saved.CapturePath is null
                ? $"The report is saved in {saved.Folder} (no bytes were recorded, so there is no capture)."
                : $"The report and the byte capture are saved in {saved.Folder}.");
        }
        catch (Exception ex)
        {
            // The discard warning is replaced below, so the next close must try
            // to save again before it can discard.
            discardUnsaved = false;
            ResultText.Text = $"{outcome}The run finished, but its files could not be saved in {run.Folder}: {ex.Message} " +
                "Keep this window open and click \"Save the files again\".";
        }
        SaveAgainButton.IsVisible = unsaved is not null;
        OpenFolderButton.IsVisible = unsaved is null;
    }

    private async void OnOpenFolderClick(object? sender, RoutedEventArgs e)
    {
        if (SavedFolder is null) return;
        try
        {
            if (!await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(SavedFolder)))
            {
                ResultText.Text = $"Could not open the folder. It is {SavedFolder}.";
            }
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

    private string UserAgent()
    {
        var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "unknown";
        return $"WattSmith desktop {version} ({RuntimeInformation.OSDescription}; {bluetoothDescription})";
    }

    private static string DescribeOutcome(KickrCheckResult result)
    {
        var warnings = string.Concat(CheckOutcome.Warnings(result.Steps).Select(w => $"Warning: {w}\n"));
        var headline = $"Result: {CheckOutcome.Describe(result.Steps)}.";
        return warnings.Length == 0 ? headline + " " : $"{headline}\n{warnings}";
    }

    private static string DescribeReading(LiveReadingEventArgs reading) =>
        string.Create(CultureInfo.InvariantCulture,
            $"Power {(reading.PowerWatts is { } w ? $"{w} W" : "-")}, cadence {(reading.CadenceRpm is { } c ? $"{c:0} rpm" : "-")}");

    private static string Describe(CheckStatus status) => status switch
    {
        CheckStatus.Running => "running",
        CheckStatus.Passed => "passed",
        CheckStatus.Warning => "completed with a warning",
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
