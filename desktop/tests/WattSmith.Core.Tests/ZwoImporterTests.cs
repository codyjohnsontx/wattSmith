using System.Text;
using WattSmith.Core.Formats;
using WattSmith.Core.Workouts;
using static WattSmith.Core.Tests.Importing;

namespace WattSmith.Core.Tests;

// Ported from src/lib/ride/formats/zwo.test.ts.
public class ZwoImporterTests
{
    public static TheoryData<string> Files => [.. ZwoFiles];

    private static ImportResult.Imported Load(string fileName) => ImportOk(Bytes("import-fixtures", "zwo", fileName), fileName);

    // What a block asks for: a single target as (percent, percent), else its two ends.
    private static (double?, double?) Target(WorkoutStep step) => step.TargetMode switch
    {
        TargetMode.Single => (step.TargetPercentFtp, step.TargetPercentFtp),
        TargetMode.Ramp => (step.StartPercentFtp, step.EndPercentFtp),
        _ => (step.MinPercentFtp, step.MaxPercentFtp),
    };

    [Fact]
    public void HasAboutTenRealWorldStyleFiles() => Assert.True(ZwoFiles.Count >= 10);

    [Theory]
    [MemberData(nameof(Files))]
    public void ImportsEveryFixtureIntoAValidWorkout(string fileName)
    {
        var result = Load(fileName);
        Assert.Equal(WorkoutFileFormat.Zwo, result.Format);
        Assert.Empty(Errors(result.Workout));
        Assert.NotEmpty(result.Workout.Blocks);
    }

    [Theory]
    [InlineData("<warmup")]
    [InlineData("<cooldown")]
    [InlineData("<steadystate")]
    [InlineData("<intervalst")]
    [InlineData("<ramp")]
    [InlineData("<freeride")]
    [InlineData("<textevent")]
    public void TheFixturesCoverEverySupportedElement(string element) =>
        Assert.Contains(ZwoFiles, file => Fixtures.Read("import-fixtures", "zwo", file).Contains(element, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void MapsWarmupSteadyStateAndCooldownWithTextEvents()
    {
        var (_, workout, warnings) = Load("sweet_spot_2x20.zwo");
        Assert.Equal("Sweet Spot 2x20", workout.Name);
        Assert.Contains("Author: Wattsmith", workout.Description);
        Assert.Contains("Tags: SWEETSPOT, FTP BUILDER", workout.Description);
        Assert.Equal(
            [
                (WorkoutStepType.Warmup, TargetMode.Ramp),
                (WorkoutStepType.Steady, TargetMode.Single),
                (WorkoutStepType.Steady, TargetMode.Single),
                (WorkoutStepType.Steady, TargetMode.Single),
                (WorkoutStepType.Cooldown, TargetMode.Ramp),
            ],
            workout.Blocks.Select(block => (block.Type, block.TargetMode!.Value)));
        Assert.Equal((600, (45, 75)), (workout.Blocks[0].DurationSeconds, Target(workout.Blocks[0])));
        Assert.Equal((1200, (90, 90)), (workout.Blocks[1].DurationSeconds, Target(workout.Blocks[1])));
        Assert.Equal((65, 40), Target(workout.Blocks[4]));
        Assert.Equal(
            [
                (10, "Easy spin to start", 10),
                (540, "First effort in one minute", 10),
                (600, "Settle in at sweet spot", 10),
                (1200, "Halfway through the first block", 10),
                (3240, "One minute left", 15),
            ],
            Cues.Collect(workout).Select(cue => (cue.AtSeconds, cue.Text, cue.DurationSeconds)));
        Assert.Equal(["Unsupported attributes ignored: pace, Cadence."], warnings);
    }

    [Fact]
    public void MapsIntervalsToARepeatWithOnAndOffChildrenAndCuesInEveryRepetition()
    {
        var workout = Load("vo2_5x3.zwo").Workout;
        var intervals = workout.Blocks[1];
        Assert.Equal((WorkoutStepType.Repeat, 5), (intervals.Type, intervals.RepeatCount));
        Assert.Equal(
            [(WorkoutStepType.Steady, "On", 180, (115, 115)), (WorkoutStepType.Recovery, "Off", 180, (50, 50))],
            intervals.Children.Select(child => (child.Type, child.Label, child.DurationSeconds!.Value, Target(child))));
        var cues = Cues.Collect(workout);
        Assert.Equal([480, 840, 1200, 1560, 1920], cues.Where(cue => cue.Text == "Go! Hold it smooth").Select(cue => cue.AtSeconds));
        Assert.Equal(480 + 190, cues.First(cue => cue.Text == "Recover and breathe").AtSeconds);
        Assert.Equal(480 + 5 * 360 + 420, Flattener.Flatten(workout)[^1].EndSeconds);
    }

    [Fact]
    public void MapsRampBlocksInBothDirections()
    {
        var blocks = Load("ramp_test.zwo").Workout.Blocks;
        Assert.Equal((WorkoutStepType.Steady, "Ramp", TargetMode.Ramp, (60, 80)), (blocks[1].Type, blocks[1].Label, blocks[1].TargetMode, Target(blocks[1])));
        Assert.Equal((TargetMode.Ramp, (100, 55)), (blocks[4].TargetMode, Target(blocks[4])));
    }

    [Fact]
    public void MapsFreeRideAndMaxEffortToFreeRideBlocksWithNoErgTarget()
    {
        var (_, workout, warnings) = Load("group_ride_freeride.zwo");
        var free = workout.Blocks.Skip(1).ToList();
        Assert.Equal(["Free ride", "Max effort", "Free ride"], free.Select(block => block.Label));
        Assert.All(free, block => Assert.Equal((TargetMode.Single, (60, 60), false), (block.TargetMode, Target(block), block.ErgEnabled)));
        Assert.Equal(3, Flattener.Flatten(workout).Count(segment => !segment.ErgEnabled));
        Assert.Equal(3, warnings.Count(warning => warning.Contains("no ERG target")));
        Assert.Equal("Unsupported attributes ignored: FlatRoad.", warnings[^1]);
        var cue = Cues.Collect(workout)[0];
        Assert.Equal((630, "Ride how you feel"), (cue.AtSeconds, cue.Text));
    }

    [Fact]
    public void TurnsRampedOnAndOffPowerIntoRampChildren()
    {
        var children = Load("over_unders.zwo").Workout.Blocks[1].Children;
        Assert.Equal(
            [(TargetMode.Ramp, (95, 105)), (TargetMode.Single, (110, 110))],
            children.Select(child => (child.TargetMode!.Value, Target(child))));
    }

    [Fact]
    public void ReadsAHandEditedFileWithAMarkCommentsBareAmpersandsAndCaseVariants()
    {
        var (_, workout, warnings) = Load("hand_edited.zwo");
        Assert.Equal("Tempo & Torque", workout.Name);
        Assert.Equal((WorkoutStepType.Warmup, 600), (workout.Blocks[0].Type, workout.Blocks[0].DurationSeconds));
        Assert.Equal([null, 82, 78, 105, null], workout.Blocks.Select(block => block.TargetPercentFtp));
        Assert.Equal(["Big gear, low cadence", "Surge!"], Cues.Collect(workout).Select(cue => cue.Text));
        Assert.Contains("The file has unescaped & characters; they were read as text.", warnings);
    }

    [Fact]
    public void MapsZoneNumbersToTheMidpointOfTheMatchingZone()
    {
        var (_, workout, warnings) = Load("zone_intervals.zwo");
        Assert.Equal([113, 48], workout.Blocks[1].Children.Select(child => child.TargetPercentFtp));
        Assert.Equal(65, workout.Blocks[2].TargetPercentFtp);
        Assert.Equal(3, warnings.Count(warning => warning.Contains("Zwift zone")));
        Assert.Contains("ftpOverride (250 W", warnings[^1]);
    }

    [Fact]
    public void MapsSteadyStatePowerRangesToRangeTargets()
    {
        var block = Load("tempo_range.zwo").Workout.Blocks[1];
        Assert.Equal((TargetMode.Range, (76, 87)), (block.TargetMode, Target(block)));
    }

    [Fact]
    public void NeverSortsWarmupOrCooldownPower()
    {
        var workout = Load("reverse_ramps.zwo").Workout;
        Assert.Equal((WorkoutStepType.Warmup, (80, 55)), (workout.Blocks[0].Type, Target(workout.Blocks[0])));
        Assert.Equal((WorkoutStepType.Cooldown, (40, 65)), (workout.Blocks[2].Type, Target(workout.Blocks[2])));
        Assert.Equal([(0, "Welcome, this one starts hard"), (1490, "Done")], workout.Cues.Select(cue => (cue.AtSeconds, cue.Text)));
    }

    [Fact]
    public void SurvivesAwkwardButLegalContentWithAWarningForEachFix()
    {
        var (_, workout, warnings) = Load("rough_edges.zwo");
        Assert.Equal(
            [WorkoutStepType.Warmup, WorkoutStepType.Repeat, WorkoutStepType.Steady, WorkoutStepType.Steady, WorkoutStepType.Cooldown],
            workout.Blocks.Select(block => block.Type));
        Assert.Equal(1, workout.Blocks[1].RepeatCount);
        Assert.Equal(0, workout.Blocks[2].TargetPercentFtp);
        Assert.Equal(
            [
                "The file has 2 <workout> sections; imported the first.",
                "<SteadyState> block 2 has no duration and was skipped.",
                "<IntervalsT> block 3 repeats 0 times; imported as 1.",
                "<IntervalsT> block 4 (on) has no duration and was skipped.",
            ],
            warnings);
    }

    [Fact]
    public void RoundsFractionalDurations() =>
        Assert.Equal(600, ImportZwo("<SteadyState Duration=\"599.5\" Power=\"0.7\"/>").Workout.Blocks[0].DurationSeconds);

    [Fact]
    public void UsesTheFileNameWhenTheWorkoutHasNoName() =>
        Assert.Equal("my ride", ImportOk(Zwo("<SteadyState Duration=\"60\" Power=\"0.7\"/>", ""), "my_ride.zwo").Workout.Name);

    [Fact]
    public void KeepsASteadyStateWithEqualPowerLowAndPowerHighAsASingleTarget()
    {
        var block = ImportZwo("<SteadyState Duration=\"60\" PowerLow=\"0.7\" PowerHigh=\"0.7\"/>").Workout.Blocks[0];
        Assert.Equal((TargetMode.Single, (70, 70)), (block.TargetMode, Target(block)));
    }

    [Theory]
    [InlineData("SteadyState")]
    [InlineData("SolidState")]
    public void PrefersPowerOverAPowerLowAndPowerHighPairAndWarns(string tag)
    {
        var (_, workout, warnings) = ImportZwo($"<{tag} Duration=\"300\" Power=\"0.9\" PowerLow=\"0.5\" PowerHigh=\"0.5\"/>");
        Assert.Equal((TargetMode.Single, (90, 90)), (workout.Blocks[0].TargetMode, Target(workout.Blocks[0])));
        Assert.Contains($"<{tag}> block 1 has both Power and PowerLow/PowerHigh; used Power and ignored the pair.", warnings);
    }

    // An unknown element, a steady block with a misspelled power attribute, a ramp with no
    // power, and intervals whose on part has none.
    [Theory]
    [InlineData("<Mystery Duration=\"120\"/>", "<Mystery> block 1: unsupported element, skipped.")]
    [InlineData("<SteadyState Duration=\"300\" Powr=\"0.8\"/>", "<SteadyState> block 1 has no power target; the block was skipped.")]
    [InlineData("<Warmup Duration=\"300\"/>", "<Warmup> block 1 has no power target; the block was skipped.")]
    [InlineData(
        "<IntervalsT Repeat=\"3\" OnDuration=\"60\" OffDuration=\"60\" OnPowr=\"1.1\" OffPower=\"0.5\"/>",
        "<IntervalsT> block 1 (on) has no power target; the block was skipped.")]
    public void SkipsABlockItCannotReadAndWarns(string unreadable, string expected)
    {
        var (_, workout, warnings) = ImportZwo($"{unreadable}<SteadyState Duration=\"60\" Power=\"0.7\"/>");
        var block = Assert.Single(workout.Blocks);
        Assert.Equal((WorkoutStepType.Steady, 60, (70, 70), true), (block.Type, block.DurationSeconds, Target(block), block.ErgEnabled));
        Assert.Contains(expected, warnings);
    }

    [Fact]
    public void DropsTheOffPartOfIntervalsWhoseOffPowerIsUnreadable()
    {
        var (_, workout, warnings) = ImportZwo(
            "<IntervalsT Repeat=\"3\" OnDuration=\"60\" OffDuration=\"60\" OnPower=\"1.1\" OffPowr=\"0.5\">"
            + "<textevent timeoffset=\"10\" message=\"Go\"/><textevent timeoffset=\"90\" message=\"Spin\"/><textevent timeoffset=\"150\" message=\"Again\"/>"
            + "</IntervalsT>");
        var repeat = workout.Blocks[0];
        Assert.Equal((WorkoutStepType.Repeat, 3), (repeat.Type, repeat.RepeatCount));
        Assert.Empty(repeat.Cues);
        var on = Assert.Single(repeat.Children);
        Assert.Equal(("On", 60, (110, 110), true), (on.Label, on.DurationSeconds, Target(on), on.ErgEnabled));
        Assert.Equal([(10, "Go"), (70, "Go"), (130, "Go")], Cues.Collect(workout).Select(cue => (cue.AtSeconds, cue.Text)));
        Assert.Contains("<IntervalsT> block 1 text event at 90 s was timed against the dropped off part; skipped.", warnings);
        Assert.Contains("<IntervalsT> block 1 text event at 150 s was timed against the dropped off part; skipped.", warnings);
        Assert.Contains("<IntervalsT> block 1 (off) has no power target; the off part was dropped.", warnings);
    }

    public static TheoryData<string, string> Unusable => new()
    {
        { "hello <workout_file", "not valid XML" },
        { "<workout_file><workout><SteadyState Duration='60' Power='0.7'></workout></workout_file>", "not valid XML" },
        { "<workout_file_x/>", "Expected a <workout_file>" },
        { "<workout_file><sportType>run</sportType><workout><SteadyState Duration='60' pace='1'/></workout></workout_file>", "bike workouts only" },
        { "<workout_file><durationType>distance</durationType><workout><SteadyState Duration='600' Power='0.5'/></workout></workout_file>", "time-based" },
        { "<workout_file><name>x</name></workout_file>", "no <workout> section" },
        { Zwo("<textevent timeoffset='0' message='hi'/>"), "no workout blocks" },
        { Zwo("<SteadyState Duration=\"60\" Power=\"-0.5\"/>"), "negative power" },
        { Zwo("<IntervalsT Repeat=\"100000\" OnDuration=\"1\" OffDuration=\"1\" OnPower=\"1\" OffPower=\"0.5\"/>"), "at most 500" },
        { Zwo(string.Concat(Enumerable.Repeat("<IntervalsT Repeat=\"500\" OnDuration=\"1\" OffDuration=\"1\" OnPower=\"1\" OffPower=\"0.5\"/>", 6))), "imports at most 5000" },
        { "<?xml version=\"1.0\"?><!DOCTYPE lolz [<!ENTITY lol \"lol\">]><workout_file><name>&lol;</name></workout_file>", "DOCTYPE" },
        { "<!DOCTYPE x [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]><workout_file><name>&xxe;</name></workout_file>", "DOCTYPE" },
        { $"<workout_file>{string.Concat(Enumerable.Repeat("<a>", 100))}{string.Concat(Enumerable.Repeat("</a>", 100))}</workout_file>", "not valid XML" },
    };

    [Theory]
    [MemberData(nameof(Unusable))]
    public void RejectsAnUnusableFileWithAReadableError(string text, string message) => Assert.Contains(message, ImportError(text, "bad.zwo"));
}
