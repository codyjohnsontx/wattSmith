namespace WattSmith.Core.Workouts;

public static class Cues
{
    // Every cue of the workout in time order, counted from the workout start. A cue
    // on a step inside a repeat comes once per repetition.
    public static IReadOnlyList<WorkoutCue> Collect(Workout workout)
    {
        var cues = new List<WorkoutCue>(workout.Cues);
        double cursor = 0;
        foreach (var block in workout.Blocks)
        {
            CollectStep(block, cursor, cues);
            cursor += StepDuration(block);
        }
        // OrderBy is stable, so cues at the same time keep their order.
        return [.. cues.OrderBy(cue => cue.AtSeconds)];
    }

    private static double StepDuration(WorkoutStep step) =>
        step.Type == WorkoutStepType.Repeat
            ? step.Children.Sum(StepDuration) * Flattener.RepeatCountOf(step)
            : Flattener.DurationOf(step);

    private static void CollectStep(WorkoutStep step, double startSeconds, List<WorkoutCue> cues)
    {
        cues.AddRange(step.Cues.Select(cue => cue with { AtSeconds = startSeconds + cue.AtSeconds }));
        if (step.Type != WorkoutStepType.Repeat) return;

        var cursor = startSeconds;
        for (var repeat = 0; repeat < Flattener.RepeatCountOf(step); repeat++)
        {
            foreach (var child in step.Children)
            {
                CollectStep(child, cursor, cues);
                cursor += StepDuration(child);
            }
        }
    }
}
