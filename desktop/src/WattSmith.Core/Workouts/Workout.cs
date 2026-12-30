namespace WattSmith.Core.Workouts;

// The part of the website's workout model (src/lib/workout/types.ts) that riding
// needs. Targets are percentages of FTP; watts appear only once a workout is flattened.

public enum WorkoutStepType
{
    Warmup,
    Cooldown,
    Steady,
    Repeat,
    Recovery,
}

public enum TargetMode
{
    Single,
    Range,
    Ramp,
}

// Which end of a target range is ridden.
public enum RangeStrategy
{
    Low,
    Midpoint,
    High,
}

public sealed record Workout
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = "";

    // The FTP the workout was written at. A ride scales targets to the rider's own.
    public required double Ftp { get; init; }
    public required IReadOnlyList<WorkoutStep> Blocks { get; init; }
    public IReadOnlyList<WorkoutCue> Cues { get; init; } = [];
}

public sealed record WorkoutStep
{
    public required string Id { get; init; }
    public required WorkoutStepType Type { get; init; }
    public required string Label { get; init; }
    public double? DurationSeconds { get; init; }

    // Absent means it follows from which percentages are set; see Flattener.TargetModeOf.
    public TargetMode? TargetMode { get; init; }
    public double? TargetPercentFtp { get; init; }
    public double? StartPercentFtp { get; init; }
    public double? EndPercentFtp { get; init; }
    public double? MinPercentFtp { get; init; }
    public double? MaxPercentFtp { get; init; }

    // Only on repeat steps.
    public int? RepeatCount { get; init; }
    public IReadOnlyList<WorkoutStep> Children { get; init; } = [];
    public IReadOnlyList<WorkoutCue> Cues { get; init; } = [];

    // False marks a free-ride block: the trainer gets no ERG target and the
    // percentage is only a placeholder for charts and exports.
    public bool ErgEnabled { get; init; } = true;
}

// AtSeconds counts from the start of whatever owns the cue: the workout or a step.
public sealed record WorkoutCue(string Id, double AtSeconds, string Text, double DurationSeconds);

// One stretch of a workout with repeats expanded and targets in watts.
public record FlattenedSegment
{
    public required string Id { get; init; }
    public required string ParentStepId { get; init; }
    public required string Label { get; init; }

    // Never Repeat.
    public required WorkoutStepType Type { get; init; }
    public required double StartSeconds { get; init; }
    public required double EndSeconds { get; init; }
    public required double DurationSeconds { get; init; }
    public required double StartPercentFtp { get; init; }
    public required double EndPercentFtp { get; init; }
    public double? MinPercentFtp { get; init; }
    public double? MaxPercentFtp { get; init; }
    public required TargetMode TargetMode { get; init; }

    // Whole watts, except where a ride split a ramp with "extend".
    public required double StartWatts { get; init; }
    public required double EndWatts { get; init; }
    public int? MinWatts { get; init; }
    public int? MaxWatts { get; init; }
    public bool ErgEnabled { get; init; } = true;
}
