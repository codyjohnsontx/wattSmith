using WattSmith.Core.Formats;
using WattSmith.Core.Workouts;
using static WattSmith.Core.Tests.Importing;

namespace WattSmith.Core.Tests;

// Ported from src/lib/ride/formats/erg.test.ts, plus a comparison of the writers with the
// website's committed exports.
public class CourseImporterTests
{
    private const string Percent = "[COURSE HEADER]\nMINUTES PERCENT\n[END COURSE HEADER]\n";

    public static TheoryData<string> Files => [.. ExportFiles];

    // Every committed export names the workout and range strategy it was written from.
    private static (Workout Workout, RangeStrategy Strategy) SourceOf(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        foreach (var workout in Fixtures.ExportWorkouts)
        {
            var start = CourseWriter.FileNameFor(workout).ToLowerInvariant();
            if (name == start) return (workout, RangeStrategy.Midpoint);
            foreach (var strategy in Enum.GetValues<RangeStrategy>())
            {
                if (name == $"{start}_{strategy.ToString().ToLowerInvariant()}") return (workout, strategy);
            }
        }
        throw new InvalidOperationException($"No export workout matches {fileName}");
    }

    // The timeline a file holds: .mrc rows carry whole percentages, .erg rows watts.
    private static List<(double, double, double, double)> TimelineOf(Workout workout, bool watts, RangeStrategy strategy = RangeStrategy.Midpoint) =>
    [
        .. Flattener.Flatten(workout, strategy).Select(s => watts
            ? (s.StartSeconds, s.EndSeconds, s.StartWatts, s.EndWatts)
            : (s.StartSeconds, s.EndSeconds, JsMath.Round(s.StartPercentFtp), JsMath.Round(s.EndPercentFtp))),
    ];

    private static IEnumerable<(double, string, double)> CuesOf(Workout workout) =>
        Cues.Collect(workout).Select(cue => (cue.AtSeconds, cue.Text, cue.DurationSeconds));

    [Fact]
    public void CoversEveryCommittedExport() => Assert.Equal(18, ExportFiles.Count);

    [Theory]
    [MemberData(nameof(Files))]
    public void ACommittedExportComesBackAsTheWorkoutItWasWrittenFrom(string fileName)
    {
        var (source, strategy) = SourceOf(fileName);
        var watts = fileName.EndsWith(".erg", StringComparison.Ordinal);
        var (format, workout, warnings) = ImportOk(Bytes("export-fixtures", fileName), fileName, source.Ftp);
        Assert.Equal(watts ? WorkoutFileFormat.Erg : WorkoutFileFormat.Mrc, format);
        Assert.Empty(warnings);
        Assert.Empty(Errors(workout));
        Assert.Equal(source.Ftp, workout.Ftp);
        Assert.Equal(TimelineOf(source, watts, strategy), TimelineOf(workout, watts));
        Assert.Equal(CuesOf(source), CuesOf(workout));
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void WritesTheSameBytesAsTheWebsitesExport(string fileName)
    {
        var (source, strategy) = SourceOf(fileName);
        var written = fileName.EndsWith(".erg", StringComparison.Ordinal) ? CourseWriter.WriteErg(source, strategy) : CourseWriter.WriteMrc(source, strategy);
        // A range export carries its strategy in the file name line.
        written = written.Replace(CourseWriter.FileNameFor(source).ToLowerInvariant() + Path.GetExtension(fileName), fileName);
        Assert.Equal(Fixtures.Read("export-fixtures", fileName).ReplaceLineEndings("\n"), written);
    }

    [Fact]
    public void WritesAnImportedFileAgainByteForByte()
    {
        foreach (var source in Fixtures.ExportWorkouts)
        {
            Workout Renamed(Workout workout) => workout with { Name = source.Name, Description = source.Description };
            var mrc = CourseWriter.WriteMrc(source);
            Assert.Equal(mrc, CourseWriter.WriteMrc(Renamed(ImportOk(mrc, "x.mrc", source.Ftp).Workout)));
            var erg = CourseWriter.WriteErg(source);
            Assert.Equal(erg, CourseWriter.WriteErg(Renamed(ImportOk(erg, "x.erg").Workout)));
        }
    }

    [Fact]
    public void LabelsWarmupRecoveryAndCooldownBlocksFromTheirShape()
    {
        var workout = ImportOk(Bytes("export-fixtures", "fixture_repeats.mrc"), "fixture_repeats.mrc").Workout;
        Assert.Equal(WorkoutStepType.Warmup, workout.Blocks[0].Type);
        Assert.Equal(WorkoutStepType.Cooldown, workout.Blocks[^1].Type);
        Assert.Contains(workout.Blocks, block => block.Type == WorkoutStepType.Recovery);
        Assert.Equal("fixture repeats", workout.Name);
    }

    [Fact]
    public void ReadsATrainerRoadStyleMrcWithCrlfCommentsMixedColumnsAndPercentSigns()
    {
        var (format, workout, warnings) = ImportOk(Bytes("import-fixtures", "course", "threshold_3x10.mrc"), "threshold_3x10.mrc");
        Assert.Equal(WorkoutFileFormat.Mrc, format);
        Assert.Empty(warnings);
        Assert.Equal(7, workout.Blocks.Count);
        var first = workout.Blocks[0];
        Assert.Equal(
            (WorkoutStepType.Warmup, TargetMode.Ramp, 50, 70, 600),
            (first.Type, first.TargetMode, first.StartPercentFtp, first.EndPercentFtp, first.DurationSeconds));
        Assert.Equal((TargetMode.Single, 95), (workout.Blocks[1].TargetMode, workout.Blocks[1].TargetPercentFtp));
        var last = workout.Blocks[^1];
        Assert.Equal((WorkoutStepType.Cooldown, 65, 40), (last.Type, last.StartPercentFtp, last.EndPercentFtp));
        Assert.Equal([600, 1500, 2400], workout.Cues.Select(cue => cue.AtSeconds));
        Assert.Contains("Threshold 3x10", workout.Description);
    }

    [Fact]
    public void ReadsAGoldenCheetahStyleErgWithoutEndMarkersAndShiftsALateStart()
    {
        var (format, workout, warnings) = ImportOk(Bytes("import-fixtures", "course", "endurance_goldencheetah.erg"), "endurance_goldencheetah.erg");
        Assert.Equal((WorkoutFileFormat.Erg, 250), (format, workout.Ftp));
        var first = workout.Blocks[0];
        Assert.Equal((50, 70, 300), (first.StartPercentFtp, first.EndPercentFtp, first.DurationSeconds));
        Assert.Equal(43 * 60, Flattener.Flatten(workout)[^1].EndSeconds);
        Assert.Equal([(240, "Settle into endurance pace", 10), (2100, "Opener one 10", 10), (2250, "Opener two", 10)], CuesOf(workout));
        Assert.Collection(
            warnings,
            warning => Assert.Contains("shifted to start at 0", warning),
            warning => Assert.StartsWith("Line 24: text event has no tab", warning),
            warning => Assert.StartsWith("Line 25: text event has no tab", warning),
            warning => Assert.StartsWith("Line 26: text event has no tab", warning));
        Assert.Empty(Errors(workout));
    }

    [Theory]
    [InlineData("600 Interval 2", 600, "Interval 2")]
    [InlineData("900 Rep 3 of 5", 900, "Rep 3 of 5")]
    public void KeepsTrailingNumbersAsTextInATextRowWithoutTabs(string row, double atSeconds, string text)
    {
        var (_, workout, warnings) = ImportOk($"{Percent}[COURSE DATA]\n0 50\n20 50\n[COURSE TEXT]\n{row}\n", "a.mrc");
        Assert.Equal([(atSeconds, text, 10)], CuesOf(workout));
        Assert.Contains("text event has no tab between its columns", Assert.Single(warnings));
    }

    [Fact]
    public void StillReadsTheDurationColumnOfATabSeparatedTextRow()
    {
        var (_, workout, warnings) = ImportOk($"{Percent}[COURSE DATA]\n0 50\n20 50\n[COURSE TEXT]\n600\tRep 3 of 5\t15\n", "a.mrc");
        Assert.Equal([(600, "Rep 3 of 5", 15)], CuesOf(workout));
        Assert.Empty(warnings);
    }

    [Fact]
    public void ScalesAWattFileWithNoFtpByTheRidersFtpAndSaysSo()
    {
        var (_, workout, warnings) = ImportOk("[COURSE HEADER]\nMINUTES WATTS\n[COURSE DATA]\n0 150\n10 150\n[END COURSE DATA]\n", "a.erg", 300);
        Assert.Equal((300, 50), (workout.Ftp, workout.Blocks[0].TargetPercentFtp));
        Assert.Contains("no FTP; scaled using your FTP of 300 W", warnings[0]);
    }

    [Fact]
    public void FallsBackToTheExtensionForUnitsAndWarns()
    {
        const string text = "[COURSE HEADER]\nFTP = 200\n[END COURSE HEADER]\n[COURSE DATA]\n0 100\n5 100\n[END COURSE DATA]\n";
        var erg = ImportOk(text, "a.erg");
        Assert.Equal(50, erg.Workout.Blocks[0].TargetPercentFtp);
        Assert.Contains("no unit line", erg.Warnings[0]);
        Assert.Equal(100, ImportOk(text, "a.mrc").Workout.Blocks[0].TargetPercentFtp);
    }

    [Fact]
    public void ReadsMinutesFtpAMarkAndLowerCaseSectionNames() =>
        Assert.Equal(
            [60, 80],
            ImportOk("\uFEFF[course header]\nMINUTES FTP\n[course data]\n0 60\n5 60\n5 80\n10 80\n", "a.mrc").Workout.Blocks.Select(block => block.TargetPercentFtp));

    [Fact]
    public void IgnoresStrayBareHeaderLines() =>
        Assert.Single(ImportOk("[COURSE HEADER]\nGENERATED BY\nMINUTES PERCENT\n[COURSE DATA]\n0 50\n5 50\n", "a.mrc").Workout.Blocks);

    [Fact]
    public void KeepsTheLastOfSeveralRowsAtOneMinuteAndWarns()
    {
        var (_, workout, warnings) = ImportOk($"{Percent}[COURSE DATA]\n0 50\n5 50\n5 70\n5 90\n10 90\n", "a.mrc");
        Assert.Equal([50, 90], workout.Blocks.Select(block => block.TargetPercentFtp));
        Assert.Contains(warnings, warning => warning.Contains("middle row was ignored"));
    }

    [Fact]
    public void DropsATrailingUnpairedRowAndWarns()
    {
        var (_, workout, warnings) = ImportOk($"{Percent}[COURSE DATA]\n0 50\n5 50\n5 90\n", "a.mrc");
        Assert.Single(workout.Blocks);
        Assert.Contains(warnings, warning => warning.Contains("no end time"));
    }

    [Fact]
    public void WarnsAboutAbsurdTargetsButKeepsThem()
    {
        var (_, workout, warnings) = ImportOk($"{Percent}[COURSE DATA]\n0 350\n1 350\n", "a.mrc");
        Assert.Equal(350, workout.Blocks[0].TargetPercentFtp);
        Assert.Contains(warnings, warning => warning.Contains("unusually high"));
    }

    [Fact]
    public void WarnsAboutWorkoutsLongerThan8Hours() =>
        Assert.Contains(
            ImportOk($"{Percent}[COURSE DATA]\n0 50\n600 50\n", "a.mrc").Warnings,
            warning => warning.Contains("longer than 8 hours"));

    [Theory]
    [InlineData("", "No [COURSE DATA]")]
    [InlineData("[COURSE DATA]\n0 50\n", "at least two rows")]
    [InlineData("[COURSE DATA]\n0 50\n5 50\n4 60\n", "Line 7: time goes backwards")]
    [InlineData("[COURSE DATA]\n0 50\nfive 50\n", "Line 6: expected")]
    [InlineData("[COURSE DATA]\n5 40 70\n", "Line 5: \"5 40 70\" has more than two columns")]
    [InlineData("[COURSE HEADER]\nKM WATTS\n[COURSE DATA]\n0 50\n5 50\n", "distance-based")]
    [InlineData("[COURSE DATA]\n0 -5\n5 -5\n", "negative target")]
    [InlineData("[COURSE DATA]\n0 50\n1500 50\n", "longer than 24 hours")]
    [InlineData("[COURSE DATA]\n0 50\n0 60\n", "no workout blocks")]
    public void RejectsAnUnusableFileWithAReadableError(string rest, string message) => Assert.Contains(message, ImportError(Percent + rest, "bad.mrc"));
}
