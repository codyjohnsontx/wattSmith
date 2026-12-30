namespace WattSmith.Core.Workouts;

// Expands repeats into a chronological list of segments with targets in watts.
public static class Flattener
{
    public static IReadOnlyList<FlattenedSegment> Flatten(
        Workout workout,
        RangeStrategy rangeStrategy = RangeStrategy.Midpoint)
    {
        var segments = new List<FlattenedSegment>();
        double cursor = 0;
        foreach (var block in workout.Blocks)
        {
            cursor = FlattenStep(block, workout.Ftp, cursor, block.Id, rangeStrategy, segments);
        }
        return segments;
    }

    public static TargetMode TargetModeOf(WorkoutStep step)
    {
        if (step.TargetMode is { } mode) return mode;
        if (step.StartPercentFtp is not null || step.EndPercentFtp is not null) return TargetMode.Ramp;
        if (step.MinPercentFtp is not null || step.MaxPercentFtp is not null) return TargetMode.Range;
        return TargetMode.Single;
    }

    // How often a repeat step runs, and how long any other step lasts, for steps that
    // validation would reject as well.
    internal static int RepeatCountOf(WorkoutStep step) => Math.Max(1, step.RepeatCount ?? 1);

    internal static double DurationOf(WorkoutStep step) => Math.Max(1, JsMath.Round(step.DurationSeconds ?? 1));

    // Appends the step's segments and returns where the next step starts.
    private static double FlattenStep(
        WorkoutStep step,
        double ftp,
        double startSeconds,
        string path,
        RangeStrategy rangeStrategy,
        List<FlattenedSegment> segments)
    {
        if (step.Type == WorkoutStepType.Repeat)
        {
            var cursor = startSeconds;
            for (var repeat = 1; repeat <= RepeatCountOf(step); repeat++)
            {
                foreach (var child in step.Children)
                {
                    cursor = FlattenStep(child, ftp, cursor, $"{path}-{repeat}-{child.Id}", rangeStrategy, segments);
                }
            }
            return cursor;
        }

        var durationSeconds = DurationOf(step);
        var mode = TargetModeOf(step);
        var (start, end, min, max) = PercentsOf(step, mode, rangeStrategy);
        segments.Add(new FlattenedSegment
        {
            Id = path,
            ParentStepId = step.Id,
            Label = step.Label,
            Type = step.Type,
            StartSeconds = startSeconds,
            EndSeconds = startSeconds + durationSeconds,
            DurationSeconds = durationSeconds,
            StartPercentFtp = start,
            EndPercentFtp = end,
            MinPercentFtp = min,
            MaxPercentFtp = max,
            TargetMode = mode,
            StartWatts = WorkoutMath.PercentToWatts(ftp, start),
            EndWatts = WorkoutMath.PercentToWatts(ftp, end),
            MinWatts = min is { } minPercent ? WorkoutMath.PercentToWatts(ftp, minPercent) : null,
            MaxWatts = max is { } maxPercent ? WorkoutMath.PercentToWatts(ftp, maxPercent) : null,
            ErgEnabled = step.ErgEnabled,
        });
        return startSeconds + durationSeconds;
    }

    private static (double Start, double End, double? Min, double? Max) PercentsOf(
        WorkoutStep step,
        TargetMode mode,
        RangeStrategy rangeStrategy)
    {
        switch (mode)
        {
            case TargetMode.Range:
                var target = RangeTarget(step, rangeStrategy);
                return (target, target, step.MinPercentFtp ?? target, step.MaxPercentFtp ?? target);
            case TargetMode.Ramp:
                var fallback = step.TargetPercentFtp ?? step.StartPercentFtp ?? step.EndPercentFtp ?? 0;
                return (step.StartPercentFtp ?? fallback, step.EndPercentFtp ?? fallback, null, null);
            default:
                var percent = step.TargetPercentFtp ?? 0;
                return (percent, percent, null, null);
        }
    }

    private static double RangeTarget(WorkoutStep step, RangeStrategy strategy)
    {
        var min = step.MinPercentFtp ?? step.TargetPercentFtp ?? 0;
        var max = step.MaxPercentFtp ?? step.TargetPercentFtp ?? min;
        return strategy switch
        {
            RangeStrategy.Low => min,
            RangeStrategy.High => max,
            _ => (min + max) / 2,
        };
    }
}
