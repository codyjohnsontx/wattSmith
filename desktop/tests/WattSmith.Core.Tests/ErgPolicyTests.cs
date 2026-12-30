using WattSmith.Core.Ride;
using WattSmith.Core.Workouts;
using static WattSmith.Core.Tests.TestWorkouts;

namespace WattSmith.Core.Tests;

// Ported from src/lib/ride/engine/erg.test.ts, with new tests for the pacing options
// at the end.
public class ErgPolicyTests
{
    private sealed record Write(double AtMs, int Watts);

    // At FTP 200: 60 s at 100 W, then a 600 s ramp 100 -> 160 W, then 60 s at 160 W.
    private static readonly Workout TestWorkout = Workout(
        200,
        Steady("a", 60, 50, WorkoutStepType.Warmup),
        Ramp("b", 600, 50, 80),
        Steady("c", 60, 80));

    private static RideState Start(Workout workout, EngineOptions? options = null) =>
        Start(RideReducer.Create(Timeline.Build(workout, 200), 200, options));

    private static RideState Start(RideState state)
    {
        state = RideReducer.Reduce(state, new TrainerStatusEvent(0, TrainerStatus.Connected));
        return RideReducer.Reduce(state, new CommandEvent(0, RideCommand.Start));
    }

    // Rides the whole workout with a tick every 250 ms and collects the target
    // writes; `extra` events come after the tick at their time.
    private static List<Write> RideWrites(Workout workout, EngineOptions? options = null, params RideEvent[] extra)
    {
        var state = Start(workout, options);
        var writes = new List<Write>();
        void Collect(double atMs) =>
            writes.AddRange(state.TrainerCommands.OfType<SetTargetPowerCommand>().Select(command => new Write(atMs, command.Watts)));

        Collect(0);
        for (double t = 250; state.Status != RideStatus.Finished; t += 250)
        {
            state = RideReducer.Reduce(state, new TickEvent(t));
            Collect(t);
            foreach (var rideEvent in extra.Where(e => e.NowMs == t))
            {
                state = RideReducer.Reduce(state, rideEvent);
                Collect(t);
            }
        }
        return writes;
    }

    private static (RideState State, List<TrainerCommand> Commands) CommandsOver(RideState state, double fromMs, double toMs)
    {
        var commands = new List<TrainerCommand>();
        for (var t = fromMs + 250; t <= toMs; t += 250)
        {
            state = RideReducer.Reduce(state, new TickEvent(t));
            commands.AddRange(state.TrainerCommands);
        }
        return (state, commands);
    }

    private static IEnumerable<double> Gaps(IReadOnlyList<Write> writes) =>
        writes.Zip(writes.Skip(1), (previous, next) => next.AtMs - previous.AtMs);

    [Fact]
    public void WritesRampStepsOf1WNoFasterThanEvery250MsAndNothingExtraOnSteadyBlocks()
    {
        var writes = RideWrites(TestWorkout);
        var rampWrites = writes.Where(w => w.AtMs is > 60_000 and < 660_000).ToList();

        // 100 -> 160 W is 60 one-watt steps; a 10 s re-send never lands on a ramp
        // because each step comes every 10 s and resets that timer.
        Assert.InRange(rampWrites.Count, 59, 61);
        Assert.All(Gaps(writes), gap => Assert.True(gap >= 250));
        Assert.All(rampWrites.Zip(rampWrites.Skip(1)), pair => Assert.InRange(Math.Abs(pair.Second.Watts - pair.First.Watts), 0, 1));
    }

    [Fact]
    public void SendsAnUnchangedTargetAgainEvery10S()
    {
        var steady = RideWrites(TestWorkout).Where(w => w.AtMs < 60_000);
        Assert.Equal([new(0, 100), new(10_000, 100), new(20_000, 100), new(30_000, 100), new(40_000, 100), new(50_000, 100)], steady);
    }

    [Fact]
    public void SwitchesTargetsExactlyAtABoundaryByDefault()
    {
        var writes = RideWrites(TestWorkout, new() { ErgResendMs = 1_000_000 });
        Assert.True(writes.First(w => w.Watts == 160).AtMs <= 660_000);
        // The ramp reaches 100.5 W (rounds to 101) 5 s after it starts.
        Assert.Equal(65_000, writes.First(w => w.Watts == 101).AtMs);
    }

    [Fact]
    public void AppliesLeadTimeToSegmentBoundariesOnly()
    {
        var writes = RideWrites(Workout(200, Steady("a", 60, 50), Steady("b", 60, 100)), new() { ErgLeadTimeMs = 2_000 });
        Assert.Equal(58_000, writes.First(w => w.Watts == 200).AtMs);
    }

    private static RideState StartWithFreeRide()
    {
        var timeline = Timeline.Build(TestWorkout, 200);
        return Start(RideReducer.Create(timeline.SetItem(1, timeline[1] with { ErgEnabled = false }), 200));
    }

    [Fact]
    public void TurnsTrainerErgOffEnteringFreeRideAndBackOnWithTheTargetLeavingIt()
    {
        var state = StartWithFreeRide();
        Assert.Equal([new SetTargetPowerCommand(100)], state.TrainerCommands);

        state = RideReducer.Reduce(state, new CommandEvent(0, RideCommand.Skip));
        Assert.Equal([new SetErgModeCommand(false)], state.TrainerCommands);
        Assert.False(state.TrainerErgMode);
        Assert.True(state.ErgEnabled);

        var inside = CommandsOver(state, 0, 30_000);
        Assert.Empty(inside.Commands);

        state = RideReducer.Reduce(inside.State, new CommandEvent(30_000, RideCommand.Skip));
        Assert.Equal([new SetErgModeCommand(true), new SetTargetPowerCommand(160)], state.TrainerCommands);
    }

    [Fact]
    public void SwitchesModesAtAFreeRideBoundaryReachedByRiding()
    {
        var (_, commands) = CommandsOver(StartWithFreeRide(), 0, 61_000);
        Assert.Equal([new SetErgModeCommand(false)], commands.OfType<SetErgModeCommand>());
    }

    [Fact]
    public void EntersErgForThePauseTargetInFreeRideAndLeavesItAgainOnResume()
    {
        var state = RideReducer.Reduce(StartWithFreeRide(), new CommandEvent(0, RideCommand.Skip));
        state = RideReducer.Reduce(state, new CommandEvent(0, RideCommand.Pause));
        Assert.Equal([new SetErgModeCommand(true), new SetTargetPowerCommand(50)], state.TrainerCommands);
        state = RideReducer.Reduce(state, new CommandEvent(1_000, RideCommand.Resume));
        Assert.Equal([new SetErgModeCommand(false)], state.TrainerCommands);
    }

    [Fact]
    public void RecordsNoTargetInsideFreeRide()
    {
        var state = RideReducer.Reduce(StartWithFreeRide(), new CommandEvent(0, RideCommand.Skip));
        var (after, _) = CommandsOver(state, 0, 3_000);
        Assert.Equal(3, after.Recorder.Rows.Count);
        Assert.All(after.Recorder.Rows, row => Assert.Equal((null, false), (row.TargetWatts, row.ErgEnabled)));
    }

    [Fact]
    public void MarksAWorkoutStepWithErgOffAsAFreeRideSegment()
    {
        var blocks = TestWorkout.Blocks.Select(b => b.Id == "b" ? b with { ErgEnabled = false } : b).ToList();
        Assert.Equal([true, false, true], Timeline.Build(TestWorkout with { Blocks = blocks }, 200).Select(s => s.ErgEnabled));
        Assert.Equal([true, true, true], Timeline.Build(TestWorkout, 200).Select(s => s.ErgEnabled));
    }

    // Pacing options. At FTP 200: 20 s at 100 W, a 20 s ramp 100 -> 200 W (5 W each
    // second), 20 s at 120 W.
    private static readonly Workout FastRamp = Workout(200, Steady("a", 20, 50), Ramp("b", 20, 50, 100), Steady("c", 20, 60));

    [Fact]
    public void PacingIsOffByDefault()
    {
        Assert.Equal((0, 0), (new EngineOptions().ErgRampMinIntervalMs, new EngineOptions().ErgQuietBeforeChangeMs));
        Assert.Equal(250, Gaps([.. RideWrites(FastRamp).Where(w => w.AtMs is > 20_000 and < 40_000)]).Min());
    }

    [Theory]
    [InlineData(1_000)]
    [InlineData(2_000)]
    public void SpacesRampWritesButSendsAStepAtOnce(double rampIntervalMs)
    {
        // No re-send, so the ramp's first write is its first change of target.
        var writes = RideWrites(FastRamp, new() { ErgRampMinIntervalMs = rampIntervalMs, ErgResendMs = 1_000_000 });
        var ramp = writes.Where(w => w.AtMs is > 20_000 and < 40_000).ToList();
        Assert.Equal(20_250, ramp[0].AtMs);
        Assert.All(Gaps(ramp), gap => Assert.Equal(rampIntervalMs, gap));
        // Each write carries the ramp's target at that moment, not a delayed one.
        Assert.All(ramp, w => Assert.Equal((int)JsMath.Round(100 + (w.AtMs - 20_000) / 200), w.Watts));
        Assert.Contains(new Write(40_000, 120), writes);
    }

    [Fact]
    public void AReSendDoesNotCutTheRampIntervalShort()
    {
        var writes = RideWrites(FastRamp, new() { ErgRampMinIntervalMs = 3_000, ErgResendMs = 1_000 });
        var ramp = writes.Where(w => w.AtMs is > 20_000 and < 40_000).ToList();
        Assert.True(ramp.Count > 1);
        Assert.All(Gaps(ramp), gap => Assert.Equal(3_000, gap));
    }

    [Fact]
    public void ANewRampStartsAtOnceEvenRightAfterAWriteInTheRampBefore()
    {
        var workout = Workout(200, Ramp("a", 10, 50, 100), Ramp("b", 10, 60, 90));
        // Writes in the first ramp fall at 0, 3, 6 and 9 s.
        var writes = RideWrites(workout, new() { ErgRampMinIntervalMs = 3_000 });
        Assert.Contains(new Write(9_000, 190), writes);
        Assert.Contains(new Write(10_000, 120), writes);
    }

    [Fact]
    public void KeepsTheOrdinaryIntervalWhenItIsLongerThanTheRampInterval()
    {
        var options = new EngineOptions { ErgMinIntervalMs = 3_000, ErgRampMinIntervalMs = 1_000 };
        Assert.All(Gaps([.. RideWrites(FastRamp, options).Where(w => w.AtMs < 60_000)]), gap => Assert.True(gap >= 3_000));
    }

    [Fact]
    public void SendsNothingInTheQuietTimeBeforeAnIntervalChange()
    {
        // Without the quiet time the ramp writes to its end, and a re-send falls at
        // 19 s in the first block.
        var options = new EngineOptions { ErgResendMs = 9_500 };
        Assert.Contains(RideWrites(FastRamp, options), w => w.AtMs is 19_000);
        Assert.Contains(RideWrites(FastRamp, options), w => w.AtMs is >= 38_000 and < 40_000);

        var writes = RideWrites(FastRamp, options with { ErgQuietBeforeChangeMs = 2_000 });
        Assert.DoesNotContain(writes, w => w.AtMs is >= 18_000 and < 20_000 or >= 38_000 and < 40_000);
        Assert.Contains(new Write(40_000, 120), writes);
        // The end of the workout is no interval change.
        Assert.Contains(writes, w => w.AtMs is >= 58_000 and < 60_000);
    }

    [Fact]
    public void ABiasChangeInTheQuietTimeWaitsInABlockThatBeganAtTheSameWatts()
    {
        var workout = Workout(200, Steady("a", 13, 50), Steady("b", 8, 50), Steady("c", 10, 75));
        var writes = RideWrites(workout, new() { ErgQuietBeforeChangeMs = 2_000 }, new FtpBiasEvent(20_000, 110));
        Assert.Equal([new(0, 100), new(10_000, 100), new(21_000, 165)], writes.Where(w => w.AtMs <= 21_000));
    }

    [Fact]
    public void ARampThatBeginsAtTheLastTargetWaitsForTheRampIntervalAfterAReSend()
    {
        // Re-sends fall at 9.75 and 19.5 s, the second one just before the ramp.
        var writes = RideWrites(FastRamp, new() { ErgRampMinIntervalMs = 3_000, ErgResendMs = 9_750 });
        Assert.Equal([new(19_500, 100), new(22_500, 113)], writes.Where(w => w.AtMs is >= 19_500 and <= 22_500));
    }

    [Fact]
    public void ASegmentShorterThanTheQuietTimeStillGetsItsTarget()
    {
        var workout = Workout(200, Steady("a", 10, 50), Steady("b", 1, 150), Steady("c", 10, 60));
        var writes = RideWrites(workout, new() { ErgQuietBeforeChangeMs = 2_000 });
        Assert.Equal([new(0, 100), new(10_000, 300), new(11_000, 120)], writes.Where(w => w.AtMs < 21_000));
    }

    [Fact]
    public void ResumingInTheQuietTimeSendsTheTargetAtOnce()
    {
        var writes = RideWrites(
            FastRamp,
            new() { ErgQuietBeforeChangeMs = 2_000 },
            new CommandEvent(19_000, RideCommand.Pause),
            new CommandEvent(20_000, RideCommand.Resume));
        Assert.Contains(new Write(20_000, 100), writes);
    }

    [Fact]
    public void TheQuietTimeEndsWithAnEarlyTargetWhenLeadTimeIsSet()
    {
        var writes = RideWrites(FastRamp, new() { ErgLeadTimeMs = 1_000, ErgQuietBeforeChangeMs = 2_000 });
        Assert.DoesNotContain(writes, w => w.AtMs is >= 37_000 and < 39_000);
        Assert.Contains(new Write(39_000, 120), writes);
    }

    [Fact]
    public void LeadTimeDoesNotMoveTheQuietTimeBeforeAFreeRide()
    {
        var workout = Workout(200, Steady("a", 20, 50), Ramp("b", 20, 50, 100), FreeRide("c", 20));
        var writes = RideWrites(workout, new() { ErgLeadTimeMs = 2_000, ErgQuietBeforeChangeMs = 2_000 });
        Assert.Equal(new Write(37_750, 189), writes.Last(w => w.AtMs < 40_000));
    }
}
