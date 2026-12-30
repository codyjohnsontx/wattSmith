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
    // The target to write now, or null for none.
    public static RideTarget? TargetToSend(RideState state, double nowMs)
    {
        if (state.Status != RideStatus.Riding || !state.ErgEnabled || state.TrainerStatus != TrainerStatus.Connected)
        {
            return null;
        }

        var options = state.Options;
        var current = Targets.At(state.Timeline, state.ElapsedMs, state.FtpBiasPercent);
        if (current is null || !current.Segment.ErgEnabled) return null;

        var lead = options.ErgLeadTimeMs > 0
            ? Targets.At(state.Timeline, state.ElapsedMs + options.ErgLeadTimeMs, state.FtpBiasPercent)
            : null;
        var desired = lead is not null && lead.Segment.Index != current.Segment.Index && lead.Segment.ErgEnabled
            ? lead
            : current;

        if (state.Erg is not { LastSentWatts: { } lastWatts, LastSentAtMs: { } lastAtMs }) return desired;

        var sinceLastMs = nowMs - lastAtMs;
        var changed = Math.Abs(desired.Watts - lastWatts) >= options.ErgMinDeltaWatts;
        var minIntervalMs = options.ErgMinIntervalMs;

        // The pacing options never hold back the change to a new segment's target.
        if (!changed || desired.Segment.Index == state.Erg.LastSentSegmentIndex)
        {
            var leadMs = current.NextSegment is { ErgEnabled: true } ? options.ErgLeadTimeMs : 0;
            var untilChangeMs = current.SecondsLeft * 1000 - leadMs;
            if (current.NextSegment is not null && options.ErgQuietBeforeChangeMs > 0 && untilChangeMs <= options.ErgQuietBeforeChangeMs)
            {
                return null;
            }
            if (desired.Segment.StartWatts != desired.Segment.EndWatts)
            {
                minIntervalMs = Math.Max(minIntervalMs, options.ErgRampMinIntervalMs);
            }
        }

        return (changed && sinceLastMs >= minIntervalMs) || sinceLastMs >= options.ErgResendMs ? desired : null;
    }
}
