namespace WattSmith.Core.Ride;

// The defaults are those of the TypeScript engine; the golden replays run with them,
// except where a replay sets its own options.
public sealed record EngineOptions
{
    // Tick deltas above this are clamped and reported as a clock gap.
    public double MaxTickGapMs { get; init; } = 2_000;

    // Target sent while paused; 0 W makes several trainers hold no load.
    public int PauseTargetWatts { get; init; } = 50;
    public bool AutoPause { get; init; } = true;
    public double AutoPauseAfterMs { get; init; } = 5_000;

    // Resume an auto-paused ride on the first pedal stroke.
    public bool AutoResume { get; init; } = true;

    // Shortest time between two target writes, on any segment.
    public double ErgMinIntervalMs { get; init; } = 250;
    public int ErgMinDeltaWatts { get; init; } = 1;
    public double ErgResendMs { get; init; } = 10_000;

    // Send the next segment's target this early to hide trainer lag.
    public double ErgLeadTimeMs { get; init; }

    // Pacing, off by default. Which values feel right is to be settled on a real
    // trainer; 1000 to 2000 for the first and 2000 for the second are the starting
    // points to try. Neither holds back a segment's first target, or the target sent
    // on start, resume, skip, back or a returning trainer.

    // Shortest time between two target writes within one ramp, when longer than
    // ErgMinIntervalMs. A bias change made on a ramp waits for it too.
    public double ErgRampMinIntervalMs { get; init; }

    // No writes for this long before the next segment's target is due (its start, or
    // ErgLeadTimeMs earlier), so the trainer has settled when that target arrives. A
    // free-ride segment has no target, so its start counts.
    public double ErgQuietBeforeChangeMs { get; init; }

    // Back within this long of a segment start goes to the previous segment.
    public double BackThresholdMs { get; init; } = 3_000;
    public double ExtendMs { get; init; } = 60_000;
    public int MinBiasPercent { get; init; } = 50;
    public int MaxBiasPercent { get; init; } = 150;
}
