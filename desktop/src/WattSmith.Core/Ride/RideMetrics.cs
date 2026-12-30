using System.Collections.Immutable;

namespace WattSmith.Core.Ride;

public sealed record SegmentComparison(int SegmentIndex, int PlannedWatts, int ActualWatts, int SampleCount);

public sealed record DisplayPower(int? ThreeSecond, int? TenSecond, double? Instant);

public static class RideMetrics
{
    private const double MaxWindowMs = 10_000;

    public static ImmutableList<PowerPoint> PushPower(ImmutableList<PowerPoint> points, PowerPoint point) =>
        points.Add(point).RemoveAll(p => point.AtRideMs - p.AtRideMs >= MaxWindowMs);

    // Mean of samples received in the last windowMs of ride time.
    public static int? RollingPower(ImmutableList<PowerPoint> points, double atRideMs, double windowMs)
    {
        var inWindow = points.FindAll(p => atRideMs - p.AtRideMs < windowMs && p.AtRideMs <= atRideMs);
        return inWindow.IsEmpty ? null : (int)JsMath.Round(inWindow.Sum(p => p.Watts) / inWindow.Count);
    }

    public static ImmutableSortedDictionary<int, SegmentStats> AddSegmentSample(
        ImmutableSortedDictionary<int, SegmentStats> stats,
        int segmentIndex,
        double power,
        double target)
    {
        var current = stats.GetValueOrDefault(segmentIndex) ?? new(0, 0, 0);
        return stats.SetItem(
            segmentIndex,
            new(current.SampleCount + 1, current.PowerSum + power, current.TargetSum + target));
    }

    public static ImmutableSortedDictionary<int, SegmentStats> RemapSegmentStats(
        ImmutableSortedDictionary<int, SegmentStats> stats,
        Func<int, int> remap) =>
        stats.ToImmutableSortedDictionary(entry => remap(entry.Key), entry => entry.Value);

    // Planned vs actual per segment: plain means over the samples in the segment.
    public static IReadOnlyList<SegmentComparison> SegmentComparisons(RideState state) =>
    [
        .. state.SegmentStats.Select(entry => new SegmentComparison(
            entry.Key,
            (int)JsMath.Round(entry.Value.TargetSum / entry.Value.SampleCount),
            (int)JsMath.Round(entry.Value.PowerSum / entry.Value.SampleCount),
            entry.Value.SampleCount)),
    ];

    public static DisplayPower DisplayPower(RideState state) => new(
        RollingPower(state.RecentPower, state.RideMs, 3_000),
        RollingPower(state.RecentPower, state.RideMs, 10_000),
        state.RecentPower.IsEmpty ? null : state.RecentPower[^1].Watts);
}
