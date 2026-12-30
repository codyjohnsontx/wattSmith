using System.Globalization;
using WattSmith.Core.Ride;
using WattSmith.Core.Trainers;
using WattSmith.Core.Workouts;
using static WattSmith.Core.Tests.TestWorkouts;

namespace WattSmith.Core.Tests;

// Whole rides on the simulated trainer, ported from src/lib/ride/scriptedRide.test.ts
// and freeRide.test.ts.
public class WholeRideTests
{
    private const int RideSeconds = 30 * 60;

    // Ties the ride to the verified export path: a 30-minute ride must hold, every
    // second, the target a third-party app interpolates from the workout's .erg file.
    [Theory]
    [InlineData("fixture-repeats", "fixture_repeats.erg")]
    [InlineData("fixture-ramps", "fixture_ramps.erg")]
    public async Task EngineAndTrainerTargetsEqualTheErgFileEverySecond(string id, string ergFile)
    {
        var workout = Fixtures.ExportWorkouts.Single(fixture => fixture.Id == id);
        var points = CourseFile.ReadPoints(ergFile);
        var harness = new RideHarness(workout, workout.Ftp);
        await harness.StartAsync();

        for (var second = 0; second < RideSeconds; second++)
        {
            if (second > 0) harness.Advance(1_000);
            var expected = ErgTargetAt(points, second);
            Assert.Equal(
                (second * 1_000, expected, expected),
                (harness.State.ElapsedMs, RideReducer.CurrentTarget(harness.State)?.Watts, harness.Trainer.TargetWatts));
        }
        Assert.Equal(RideStatus.Riding, harness.State.Status);

        harness.Command(RideCommand.Stop);
        var rows = harness.State.Recorder.Rows;
        Assert.Equal(RideSeconds, rows.Count);
        Assert.All(rows, row => Assert.Equal(ErgTargetAt(points, row.T), row.TargetWatts));

        // The simulator samples at 1 Hz from 1 s in, so second 0 is empty.
        var streams = Recorder.ToActivityStreams(rows);
        Assert.DoesNotContain(null, streams.Watts.Skip(1));
        Assert.DoesNotContain(null, streams.HeartRate.Skip(1));

        // ERG on the simulator holds the plan: mean error under 5 % of target.
        var meanError = rows.Skip(1).Average(row => Math.Abs((double)(row.Power - row.TargetWatts)!) / row.TargetWatts!.Value);
        Assert.True(meanError < 0.05, $"mean error {meanError.ToString(CultureInfo.InvariantCulture)}");
    }

    // Points come in start/end pairs per segment; a boundary second belongs to the
    // segment that starts there.
    private static int? ErgTargetAt(IReadOnlyList<CoursePoint> points, double seconds)
    {
        for (var i = 0; i < points.Count; i += 2)
        {
            var (start, end) = (points[i], points[i + 1]);
            if (seconds >= start.Seconds && seconds < end.Seconds)
            {
                return (int)JsMath.Round(
                    start.Value + (end.Value - start.Value) * (seconds - start.Seconds) / (end.Seconds - start.Seconds));
            }
        }
        return null;
    }

    private static (RideHarness Harness, Func<double, double> PowerAt) RideFreely(Workout workout)
    {
        var harness = new RideHarness(workout, 200, trainerOptions: new() { PowerNoise = 0, FreeRideWatts = 400 });
        var samples = new Dictionary<double, double>();
        harness.Trainer.SampleReceived += (_, e) => samples[e.TimestampMs] = e.Sample.Power!.Value;
        return (harness, ms => samples[ms]);
    }

    [Fact]
    public async Task LetsTheRiderRideFreeAfterTheWarmupInsteadOfHoldingItsLastTarget()
    {
        // The blocks of docs/import-fixtures/zwo/group_ride_freeride.zwo.
        var (harness, powerAt) = RideFreely(Workout(
            200,
            Ramp("warmup", 600, 50, 70, WorkoutStepType.Warmup),
            FreeRide("free ride", 1800),
            FreeRide("max effort", 20),
            FreeRide("free ride 2", 600)));
        await harness.StartAsync();

        harness.Advance(599_000);
        Assert.Equal(140, harness.Trainer.TargetWatts);
        Assert.Empty(harness.ErgModes);

        harness.Advance(3_020_000 - 599_000 - 1_000);
        Assert.Equal(RideStatus.Riding, harness.State.Status);
        Assert.Equal([false], harness.ErgModes);
        Assert.DoesNotContain(harness.Writes, write => write.AtMs >= 600_000);
        Assert.All([630_000, 1_500_000, 2_410_000, 3_000_000], ms => Assert.InRange(powerAt(ms), 361, 439));
    }

    [Fact]
    public async Task ReleasesAMaxEffortAfterIntervalsAndRestoresErgForTheNextBlock()
    {
        var (harness, powerAt) = RideFreely(Workout(
            200,
            Repeat("intervals", 2, Steady("on", 60, 115)),
            FreeRide("max effort", 30),
            Steady("steady", 120, 60)));
        await harness.StartAsync();

        harness.Advance(119_000);
        Assert.Equal(230, harness.Trainer.TargetWatts);
        Assert.InRange(powerAt(119_000), 226, 234);

        harness.Advance(29_000);
        Assert.Equal([false], harness.ErgModes);
        Assert.InRange(powerAt(148_000), 361, 439);

        harness.Advance(40_000);
        Assert.Equal([false, true], harness.ErgModes);
        Assert.Equal(120, harness.Trainer.TargetWatts);
        Assert.InRange(powerAt(188_000), 116, 124);
    }
}
