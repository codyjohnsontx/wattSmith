using WattSmith.Ftms.Capture;

namespace WattSmith.Ftms.Check;

public enum CheckStatus
{
    Pending,
    Running,
    Passed,
    // The step finished, but a number is outside what a working trainer shows.
    Warning,
    Failed,
    // Not run, because an earlier step failed or the check was stopped.
    Skipped,
}

public sealed class CheckStep(string title)
{
    public string Title { get; } = title;

    public CheckStatus Status { get; internal set; } = CheckStatus.Pending;

    public string Detail { get; internal set; } = "";
}

// What the check is asking the rider to do right now.
public enum RiderPrompt
{
    None,
    Pedal,
    KeepPedaling,
    Unplug,
    PlugIn,
}

public sealed class RiderPromptEventArgs(RiderPrompt prompt, string text) : EventArgs
{
    public RiderPrompt Prompt { get; } = prompt;

    public string Text { get; } = text;
}

public sealed class CheckStepEventArgs(CheckStep step) : EventArgs
{
    public CheckStep Step { get; } = step;
}

public sealed class CheckLogEventArgs(string line) : EventArgs
{
    public string Line { get; } = line;
}

// The latest Indoor Bike Data reading.
public sealed class LiveReadingEventArgs(int? powerWatts, double? cadenceRpm) : EventArgs
{
    public int? PowerWatts { get; } = powerWatts;

    public double? CadenceRpm { get; } = cadenceRpm;
}

public sealed record KickrCheckOptions
{
    // Scan with no service filter, for trainers that advertise oddly; the
    // trainer is then picked by TrainerNameHint.
    public bool ShowEveryDevice { get; init; }
    public string TrainerNameHint { get; init; } = "KICKR";
    // Filtered scan: how long to look for a trainer.
    public double ScanTimeoutMs { get; init; } = 30_000;
    // Show-everything scan: how long to list devices before picking one.
    public double ShowEveryDeviceScanMs { get; init; } = 10_000;
    public double ConnectTimeoutMs { get; init; } = 20_000;
    public double ResponseTimeoutMs { get; init; } = 3_000;
    // An answer slower than this is reported as a warning.
    public double SlowResponseMs { get; init; } = 1_000;
    // How long to wait for the rider to start pedaling.
    public double PedalTimeoutMs { get; init; } = 60_000;
    public double PedalRetryMs { get; init; } = 2_000;
    public double HoldMs { get; init; } = 30_000;
    // The hold is judged on its last part, after the trainer has settled.
    public double JudgeWindowMs { get; init; } = 10_000;
    public double ToleranceWatts { get; init; } = 15;
    public int FirstTargetWatts { get; init; } = 150;
    public int SecondTargetWatts { get; init; } = 250;
    public double UnplugTimeoutMs { get; init; } = 120_000;
    // How long the rider is asked to leave the trainer unplugged.
    public double OutageMs { get; init; } = 10_000;
    public double ReconnectTimeoutMs { get; init; } = 120_000;
    public double ReconnectAttemptMs { get; init; } = 10_000;
    public double ReconnectHoldMs { get; init; } = 20_000;
}

// The headline of a run. Only a run with no warnings and no failures passed.
public static class CheckOutcome
{
    public static string Describe(IReadOnlyList<CheckStep> steps)
    {
        if (steps.All(s => s.Status == CheckStatus.Passed)) return "passed";
        return steps.All(s => s.Status is CheckStatus.Passed or CheckStatus.Warning) ? "Completed with warnings" : "not passed";
    }

    public static IEnumerable<string> Warnings(IReadOnlyList<CheckStep> steps) =>
        steps.Where(s => s.Status == CheckStatus.Warning).Select(s => $"{s.Title}: {s.Detail}");
}

public sealed record KickrCheckResult(
    IReadOnlyList<CheckStep> Steps,
    string Report,
    // Null when nothing was recorded.
    CaptureFile? Capture)
{
    public bool Passed => Steps.All(s => s.Status == CheckStatus.Passed);
}

internal sealed class CheckFailedException(string message) : Exception(message);
