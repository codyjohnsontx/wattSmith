namespace WattSmith.Core.Workouts;

public enum IssueSeverity
{
    Error,
    Warning,
}

// StepId is null for an issue with the workout itself.
public sealed record WorkoutIssue(string Id, IssueSeverity Severity, string Message, string? StepId = null);

public static class WorkoutValidator
{
    public static IReadOnlyList<WorkoutIssue> Validate(Workout workout)
    {
        var issues = new List<WorkoutIssue>();
        ValidateCues(workout.Cues, "workout", "Workout", null, issues);

        if (string.IsNullOrWhiteSpace(workout.Name))
        {
            issues.Add(new("workout-name", IssueSeverity.Error, "Workout needs a name."));
        }
        if (!double.IsFinite(workout.Ftp) || workout.Ftp <= 0)
        {
            issues.Add(new("workout-ftp", IssueSeverity.Error, "FTP must be greater than zero."));
        }
        if (workout.Blocks.Count == 0)
        {
            issues.Add(new("workout-blocks", IssueSeverity.Error, "Workout needs at least one block."));
        }

        foreach (var block in workout.Blocks) ValidateStep(block, block.Label, issues);
        return issues;
    }

    private static void ValidateCues(
        IReadOnlyList<WorkoutCue> cues,
        string ownerId,
        string ownerLabel,
        string? stepId,
        List<WorkoutIssue> issues)
    {
        foreach (var cue in cues)
        {
            var id = $"{ownerId}-{(cue.Id.Length > 0 ? cue.Id : "cue")}";
            if (!IsNumberFromZero(cue.AtSeconds))
            {
                issues.Add(new($"{id}-cue-start", IssueSeverity.Error, $"{ownerLabel} has a cue with an invalid start time.", stepId));
            }
            if (!double.IsFinite(cue.DurationSeconds) || cue.DurationSeconds <= 0)
            {
                issues.Add(new($"{id}-cue-duration", IssueSeverity.Error, $"{ownerLabel} has a cue with an invalid duration.", stepId));
            }
            if (string.IsNullOrWhiteSpace(cue.Text))
            {
                issues.Add(new($"{id}-cue-text", IssueSeverity.Error, $"{ownerLabel} has a cue without text.", stepId));
            }
        }
    }

    private static void ValidateStep(WorkoutStep step, string path, List<WorkoutIssue> issues)
    {
        var label = step.Label.Length > 0 ? step.Label : path;
        void Error(string id, string problem) =>
            issues.Add(new($"{step.Id}-{id}", IssueSeverity.Error, $"{label} {problem}", step.Id));

        ValidateCues(step.Cues, step.Id, label, step.Id, issues);
        if (string.IsNullOrWhiteSpace(step.Label))
        {
            issues.Add(new($"{step.Id}-label", IssueSeverity.Warning, "A block is missing a label.", step.Id));
        }

        if (step.Type == WorkoutStepType.Repeat)
        {
            if (step.RepeatCount is null or < 1) Error("repeat", "needs at least one repeat.");
            if (step.Children.Count == 0) Error("children", "needs at least one child interval.");
            foreach (var child in step.Children) ValidateStep(child, $"{label} child", issues);
            return;
        }

        if (step.DurationSeconds is not { } duration || !double.IsFinite(duration) || duration <= 0)
        {
            Error("duration", "needs a duration greater than zero.");
        }

        switch (Flattener.TargetModeOf(step))
        {
            case TargetMode.Single when !IsNumberFromZero(step.TargetPercentFtp):
                Error("target", "needs a valid FTP percentage target.");
                break;
            case TargetMode.Ramp when !IsNumberFromZero(step.StartPercentFtp) || !IsNumberFromZero(step.EndPercentFtp):
                Error("ramp", "needs valid ramp start and end percentages.");
                break;
            case TargetMode.Range when !IsNumberFromZero(step.MinPercentFtp) || !IsNumberFromZero(step.MaxPercentFtp) || step.MaxPercentFtp < step.MinPercentFtp:
                Error("range", "needs a valid target range.");
                break;
        }
    }

    private static bool IsNumberFromZero(double? value) => value is { } number && double.IsFinite(number) && number >= 0;
}
