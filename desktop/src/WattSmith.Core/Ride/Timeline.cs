using System.Collections.Immutable;
using WattSmith.Core.Workouts;

namespace WattSmith.Core.Ride;

public static class Timeline
{
    // The flattened workout rescaled to the rider's current FTP. The workout's
    // percentages are the source of truth; Workout.Ftp is only the FTP it was
    // written at.
    public static ImmutableList<RideSegment> Build(
        Workout workout,
        double ftp,
        RangeStrategy rangeStrategy = RangeStrategy.Midpoint) =>
        [.. Flattener.Flatten(workout with { Ftp = ftp }, rangeStrategy).Select((segment, index) => new RideSegment(segment, index))];

    public static double DurationMs(ImmutableList<RideSegment> timeline) =>
        timeline.IsEmpty ? 0 : timeline[^1].EndSeconds * 1000;

    // Unbiased target at `seconds` into the ride, linear on ramps.
    public static double WattsAt(RideSegment segment, double seconds) =>
        Interpolate(segment, segment.StartWatts, segment.EndWatts, seconds);

    // The segment with StartSeconds <= t < EndSeconds, or -1.
    public static int FindSegmentIndex(ImmutableList<RideSegment> timeline, double elapsedMs)
    {
        var seconds = elapsedMs / 1000;
        var low = 0;
        var high = timeline.Count - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            var segment = timeline[middle];
            if (seconds < segment.StartSeconds) high = middle - 1;
            else if (seconds >= segment.EndSeconds) low = middle + 1;
            else return middle;
        }
        return -1;
    }

    // Adds durationMs at the current target by splitting the segment under
    // elapsedMs into [head][extension][rest]; later segments move back.
    public static ImmutableList<RideSegment> Extend(ImmutableList<RideSegment> timeline, double elapsedMs, double durationMs)
    {
        var at = elapsedMs / 1000;
        var extra = durationMs / 1000;
        var index = FindSegmentIndex(timeline, elapsedMs);
        if (index == -1 || extra <= 0) return timeline;

        var current = timeline[index];
        var watts = WattsAt(current, at);
        var percent = Interpolate(current, current.StartPercentFtp, current.EndPercentFtp, at);
        var idSuffix = (long)JsMath.Round(at);

        var next = timeline.GetRange(0, index);
        if (at > current.StartSeconds)
        {
            next = next.Add(current with
            {
                EndSeconds = at,
                DurationSeconds = at - current.StartSeconds,
                EndPercentFtp = percent,
                EndWatts = watts,
            });
        }
        next = next.Add(current with
        {
            Id = $"{current.Id}-extend-{idSuffix}",
            Label = $"{current.Label} (extended)",
            TargetMode = current.TargetMode == TargetMode.Ramp ? TargetMode.Single : current.TargetMode,
            StartSeconds = at,
            EndSeconds = at + extra,
            DurationSeconds = extra,
            StartPercentFtp = percent,
            EndPercentFtp = percent,
            StartWatts = watts,
            EndWatts = watts,
            Synthetic = true,
        });
        next = next.Add(current with
        {
            Id = $"{current.Id}-rest-{idSuffix}",
            StartSeconds = at + extra,
            EndSeconds = current.EndSeconds + extra,
            DurationSeconds = current.EndSeconds - at,
            StartPercentFtp = percent,
            StartWatts = watts,
        });
        next = next.AddRange(timeline.Skip(index + 1).Select(segment => segment with
        {
            StartSeconds = segment.StartSeconds + extra,
            EndSeconds = segment.EndSeconds + extra,
        }));
        return [.. next.Select((segment, i) => segment with { Index = i })];
    }

    private static double Interpolate(RideSegment segment, double start, double end, double seconds)
    {
        if (segment.DurationSeconds <= 0 || start == end) return start;
        // Multiply before dividing so whole-second positions give exact halves,
        // the same arithmetic a reader of the exported .erg points would use.
        return start + (end - start) * (seconds - segment.StartSeconds) / segment.DurationSeconds;
    }
}
