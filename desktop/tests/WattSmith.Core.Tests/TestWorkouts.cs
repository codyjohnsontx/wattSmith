using WattSmith.Core.Workouts;

namespace WattSmith.Core.Tests;

internal static class TestWorkouts
{
    public static Workout Workout(double ftp, params WorkoutStep[] blocks) =>
        new() { Id = "test", Name = "Test", Ftp = ftp, Blocks = blocks };

    public static WorkoutStep Steady(string id, double seconds, double percent, WorkoutStepType type = WorkoutStepType.Steady) => new()
    {
        Id = id,
        Type = type,
        Label = id,
        TargetMode = TargetMode.Single,
        DurationSeconds = seconds,
        TargetPercentFtp = percent,
    };

    public static WorkoutStep Ramp(string id, double seconds, double startPercent, double endPercent, WorkoutStepType type = WorkoutStepType.Steady) => new()
    {
        Id = id,
        Type = type,
        Label = id,
        TargetMode = TargetMode.Ramp,
        DurationSeconds = seconds,
        StartPercentFtp = startPercent,
        EndPercentFtp = endPercent,
    };

    public static WorkoutStep FreeRide(string id, double seconds) => Steady(id, seconds, 60) with { ErgEnabled = false };

    public static WorkoutStep Repeat(string id, int count, params WorkoutStep[] children) => new()
    {
        Id = id,
        Type = WorkoutStepType.Repeat,
        Label = id,
        RepeatCount = count,
        Children = children,
    };
}
