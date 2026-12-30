using System.Collections.Immutable;

namespace WattSmith.Core.Ride;

public sealed record RideTarget(int Watts, RideSegment Segment, double SecondsLeft, RideSegment? NextSegment);

public static class Targets
{
    public static int ApplyBias(double watts, int ftpBiasPercent) => (int)JsMath.Round(watts * ftpBiasPercent / 100);

    // Target at a workout position. Returns null past the end of the timeline.
    public static RideTarget? At(ImmutableList<RideSegment> timeline, double elapsedMs, int ftpBiasPercent = 100)
    {
        var index = Timeline.FindSegmentIndex(timeline, elapsedMs);
        if (index == -1) return null;

        var segment = timeline[index];
        return new(
            ApplyBias(Timeline.WattsAt(segment, elapsedMs / 1000), ftpBiasPercent),
            segment,
            segment.EndSeconds - elapsedMs / 1000,
            index + 1 < timeline.Count ? timeline[index + 1] : null);
    }
}
