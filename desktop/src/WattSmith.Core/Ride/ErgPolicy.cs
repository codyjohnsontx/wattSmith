namespace WattSmith.Core.Ride;

// Decides when to write a target. ERG control itself happens in the trainer
// firmware; the engine only limits how often and when it writes:
// - a change of at least ErgMinDeltaWatts, no sooner than ErgMinIntervalMs after
//   the previous write (ramps become steps of about 1 W, not one write per frame);
// - an unchanged target is sent again every ErgResendMs as a cheap guard;
// - boundaries switch at the boundary, or ErgLeadTimeMs early;
// - optionally, writes within a ramp are spaced further apart, and none are sent
//   just before a boundary (see the pacing options).
public static class ErgPolicy
{
    // The target to write now, or null for none, and the ERG state that follows.
    public static (RideTarget? Target, ErgState Erg) Next(RideState state, double nowMs)
    {
        if (state.Status != RideStatus.Riding || !state.ErgEnabled || state.TrainerStatus != TrainerStatus.Connected)
        {
            return (null, state.Erg);
        }

        var options = state.Options;
        var current = Targets.At(state.Timeline, state.ElapsedMs, state.FtpBiasPercent);
        if (current is null || !current.Segment.ErgEnabled) return (null, state.Erg);

        var lead = options.ErgLeadTimeMs > 0
            ? Targets.At(state.Timeline, state.ElapsedMs + options.ErgLeadTimeMs, state.FtpBiasPercent)
            : null;
        var desired = lead is not null && lead.Segment.Index != current.Segment.Index && lead.Segment.ErgEnabled
            ? lead
            : current;

        if (state.Erg is not { LastSentWatts: { } lastWatts, LastSentAtMs: { } lastAtMs }) return Send(desired, nowMs);

        var sinceLastMs = nowMs - lastAtMs;
        var changed = Math.Abs(desired.Watts - lastWatts) >= options.ErgMinDeltaWatts;
        var erg = changed ? state.Erg : state.Erg with { LastSentSegmentIndex = desired.Segment.Index };

        // The pacing options never hold back the change to a new segment's target.
        if (desired.Segment.Index == erg.LastSentSegmentIndex)
        {
            var leadMs = current.NextSegment is { ErgEnabled: true } ? options.ErgLeadTimeMs : 0;
            var untilChangeMs = current.SecondsLeft * 1000 - leadMs;
            if (current.NextSegment is not null && options.ErgQuietBeforeChangeMs > 0 && untilChangeMs <= options.ErgQuietBeforeChangeMs)
            {
                return (null, erg);
            }
            if (changed && desired.Segment.StartWatts != desired.Segment.EndWatts && sinceLastMs < options.ErgRampMinIntervalMs)
            {
                return (null, erg);
            }
        }

        return (changed && sinceLastMs >= options.ErgMinIntervalMs) || sinceLastMs >= options.ErgResendMs
            ? Send(desired, nowMs)
            : (null, erg);
    }

    private static (RideTarget? Target, ErgState Erg) Send(RideTarget target, double nowMs) =>
        (target, new(target.Watts, nowMs) { LastSentSegmentIndex = target.Segment.Index });
}
