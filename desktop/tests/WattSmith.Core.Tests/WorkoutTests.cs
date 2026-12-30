using WattSmith.Core.Workouts;
using static WattSmith.Core.Tests.TestWorkouts;

namespace WattSmith.Core.Tests;

// Ported from the flatten and validation parts of src/lib/workout/workout.test.ts,
// plus a comparison of the flattener with the committed exports.
public class WorkoutTests
{
    [Theory]
    [InlineData(164, 120, 197)]
    [InlineData(164, 50, 82)]
    [InlineData(200, 120, 240)]
    // A half rounds up, as in JavaScript.
    [InlineData(150, 75, 113)]
    [InlineData(100, 86.5, 87)]
    public void CalculatesWattsFromFtpPercentages(double ftp, double percent, int watts) =>
        Assert.Equal(watts, WorkoutMath.PercentToWatts(ftp, percent));

    [Fact]
    public void FlattensNestedRepeatBlocksChronologically()
    {
        var segments = Flattener.Flatten(Workout(
            200,
            Steady("warmup", 60, 50),
            Repeat("set", 2, Repeat("inner", 3, Steady("on", 30, 120), Steady("off", 15, 50)), Steady("rest", 60, 40))));

        Assert.Equal(1 + 2 * (3 * 2 + 1), segments.Count);
        Assert.Equal(["warmup", "set-1-inner-1-on", "set-1-inner-1-off", "set-1-inner-2-on"], segments.Take(4).Select(s => s.Id));
        Assert.Equal("set-2-rest", segments[^1].Id);
        Assert.Equal(60 + 2 * (3 * 45 + 60), segments[^1].EndSeconds);
        Assert.All(segments.Zip(segments.Skip(1)), pair => Assert.Equal(pair.First.EndSeconds, pair.Second.StartSeconds));
    }

    public static TheoryData<string, RangeStrategy, string> Exports => new()
    {
        { "fixture-steady", RangeStrategy.Midpoint, "fixture_steady_blocks" },
        { "fixture-ramps", RangeStrategy.Midpoint, "fixture_ramps" },
        { "fixture-ranges", RangeStrategy.Low, "fixture_ranges_low" },
        { "fixture-ranges", RangeStrategy.Midpoint, "fixture_ranges_midpoint" },
        { "fixture-ranges", RangeStrategy.High, "fixture_ranges_high" },
        { "fixture-repeats", RangeStrategy.Midpoint, "fixture_repeats" },
        { "fixture-cues", RangeStrategy.Midpoint, "fixture_cues" },
        { "fixture-long", RangeStrategy.Midpoint, "fixture_long_ride" },
        { "fixture-special-name", RangeStrategy.Midpoint, "fixture_cafe_cremeux_1_60" },
    };

    [Theory]
    [MemberData(nameof(Exports))]
    public void FlattensToTheRowsAndCuesOfTheWebsitesExports(string id, RangeStrategy strategy, string file)
    {
        var workout = Fixtures.ExportWorkouts.Single(fixture => fixture.Id == id);
        var segments = Flattener.Flatten(workout, strategy);
        Assert.Equal(
            segments.SelectMany(s => new CoursePoint[] { new(s.StartSeconds, s.StartWatts), new(s.EndSeconds, s.EndWatts) }),
            CourseFile.ReadPoints($"{file}.erg"));
        Assert.Equal(
            segments.SelectMany(s => new CoursePoint[]
            {
                new(s.StartSeconds, JsMath.Round(s.StartPercentFtp)),
                new(s.EndSeconds, JsMath.Round(s.EndPercentFtp)),
            }),
            CourseFile.ReadPoints($"{file}.mrc"));
        Assert.Equal(
            Cues.Collect(workout).Select(cue => (cue.AtSeconds, cue.Text, cue.DurationSeconds)),
            CourseFile.ReadCues($"{file}.erg"));
        Assert.Empty(WorkoutValidator.Validate(workout));
    }

    [Fact]
    public void RepeatsACueInEveryRepetition()
    {
        var cue = new WorkoutCue("c", 5, "Push", 10);
        var workout = Workout(200, Steady("a", 60, 50), Repeat("set", 3, Steady("on", 30, 120) with { Cues = [cue] }, Steady("off", 30, 50)));
        workout = workout with { Cues = [cue with { AtSeconds = 100, Text = "Whole workout" }] };
        Assert.Equal([65, 100, 125, 185], Cues.Collect(workout).Select(c => c.AtSeconds));
    }

    [Theory]
    [InlineData(54.9, "recovery")]
    [InlineData(55, "endurance")]
    [InlineData(75, "endurance")]
    [InlineData(75.5, "tempo")]
    [InlineData(105, "threshold")]
    [InlineData(300, "anaerobic")]
    public void PutsAPercentageInTheFirstZoneItDoesNotExceed(double percent, string zone) =>
        Assert.Equal(zone, Zones.ForPercent(percent).Id);

    [Fact]
    public void RejectsInvalidBlockDurationsAndRepeatCounts()
    {
        Assert.Contains(WorkoutValidator.Validate(Workout(200, Steady("a", 0, 80))), issue => issue.Severity == IssueSeverity.Error);
        Assert.Contains(
            WorkoutValidator.Validate(Workout(200, Repeat("set", 0, Steady("a", 60, 80)))),
            issue => issue is { Id: "set-repeat", Severity: IssueSeverity.Error });
        Assert.Contains(WorkoutValidator.Validate(Workout(200, Repeat("set", 2))), issue => issue.Id == "set-children");
    }

    [Fact]
    public void RejectsInvalidTargetsAndCues()
    {
        var workout = Workout(
            double.NaN,
            Steady("single", 60, -1),
            Ramp("ramp", 60, 50, double.PositiveInfinity),
            new WorkoutStep { Id = "range", Type = WorkoutStepType.Steady, Label = " ", DurationSeconds = 60, MinPercentFtp = 90, MaxPercentFtp = 80 });
        workout = workout with { Cues = [new("c", -1, " ", 0)] };
        Assert.Equal(
            ["workout-c-cue-start", "workout-c-cue-duration", "workout-c-cue-text", "workout-ftp", "single-target", "ramp-ramp", "range-label", "range-range"],
            WorkoutValidator.Validate(workout).Select(issue => issue.Id));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void RejectsAnFtpThatIsNoPositiveNumber(double ftp) =>
        Assert.Contains(WorkoutValidator.Validate(Workout(ftp, Steady("a", 60, 80))), issue => issue.Id == "workout-ftp");

    [Fact]
    public void LeavesWorkoutLevelIssuesWithoutAStepId()
    {
        var issues = WorkoutValidator.Validate(Workout(200) with { Name = "" });
        Assert.Equal(["workout-name", "workout-blocks"], issues.Select(issue => issue.Id));
        Assert.All(issues, issue => Assert.Null(issue.StepId));
    }

    [Fact]
    public void GroupsStepIssuesByStepIdIncludingRepeatChildren()
    {
        var issues = WorkoutValidator.Validate(Workout(200, Steady("invalid", 0, 80), Repeat("set", 2, Steady("child", 0, 80))));
        Assert.Equal([("invalid-duration", "invalid"), ("child-duration", "child")], issues.Select(issue => (issue.Id, issue.StepId!)));
    }
}
