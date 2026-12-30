using WattSmith.Core.Ride;
using WattSmith.Core.Workouts;
using static WattSmith.Core.Tests.TestWorkouts;

namespace WattSmith.Core.Tests;

// Ported from src/lib/ride/engine/reducer.test.ts.
public class RideReducerTests
{
    // At FTP 200: 0-60 s 100 W, 60-120 s ramp 100 -> 200 W, 120-180 s 300 W.
    private static readonly Workout TestWorkout = Workout(
        250,
        Steady("Easy", 60, 50, WorkoutStepType.Warmup),
        Ramp("Ramp", 60, 50, 100),
        Steady("Hard", 60, 150));

    private static RideState Initial(EngineOptions? options = null) =>
        RideReducer.Create(Timeline.Build(TestWorkout, 200), 200, options);

    private static RideState Run(RideState state, params IEnumerable<RideEvent> events) => events.Aggregate(state, RideReducer.Reduce);

    private static TrainerStatusEvent Status(double nowMs, TrainerStatus status) => new(nowMs, status);

    private static CommandEvent Command(double nowMs, RideCommand command) => new(nowMs, command);

    private static SampleEvent Cadence(double nowMs, double rpm) =>
        new(nowMs, new(SampleSource.Trainer, Power: rpm > 0 ? 150 : 0, Cadence: rpm));

    private static SampleEvent Power(double nowMs, double watts) => new(nowMs, new(SampleSource.Trainer, Power: watts));

    // Ticks every 250 ms from fromMs (exclusive) through toMs.
    private static IEnumerable<RideEvent> Ticks(double fromMs, double toMs)
    {
        for (var t = fromMs + 250; t <= toMs; t += 250) yield return new TickEvent(t);
    }

    private static RideState Ready(EngineOptions? options = null) => Run(Initial(options), Status(0, TrainerStatus.Connected));

    private static RideState Riding(EngineOptions? options = null) => Run(Ready(options), Command(0, RideCommand.Start));

    private static RideState Paused() => Run(Riding(), [.. Ticks(0, 10_000), Command(10_000, RideCommand.Pause)]);

    private static RideState Stopped() => Run(Riding(), Command(1, RideCommand.Stop));

    private sealed record Transition(Func<RideState> From, IEnumerable<RideEvent> Events, RideStatus To, Action<RideState>? Check = null);

    private static Action<RideState> PausedBy(PauseReason reason) => state => Assert.Equal(reason, state.PauseReason);

    private static readonly Dictionary<string, Transition> Transitions = new()
    {
        ["idle stays idle while connecting"] = new(() => Initial(), [Status(0, TrainerStatus.Connecting)], RideStatus.Idle),
        ["idle -> ready on trainer connected"] = new(() => Initial(), [Status(0, TrainerStatus.Connected)], RideStatus.Ready),
        ["ready -> idle when the trainer drops"] = new(() => Ready(), [Status(5, TrainerStatus.Disconnected)], RideStatus.Idle),
        ["ready -> riding on start"] = new(() => Ready(), [Command(0, RideCommand.Start)], RideStatus.Riding),
        ["idle ignores start"] = new(() => Initial(), [Command(0, RideCommand.Start)], RideStatus.Idle),
        ["ready ignores pause"] = new(() => Ready(), [Command(0, RideCommand.Pause)], RideStatus.Ready),
        ["riding -> paused on pause"] = new(() => Riding(), [Command(1_000, RideCommand.Pause)], RideStatus.Paused, PausedBy(PauseReason.Manual)),
        ["riding ignores resume"] = new(() => Riding(), [Command(1_000, RideCommand.Resume)], RideStatus.Riding),
        ["paused -> riding on resume"] = new(Paused, [Command(12_000, RideCommand.Resume)], RideStatus.Riding),
        ["paused stays paused on resume while the trainer is away"] = new(
            Paused,
            [Status(11_000, TrainerStatus.Reconnecting), Command(12_000, RideCommand.Resume)],
            RideStatus.Paused),
        ["riding -> paused when the trainer reconnects"] = new(
            () => Riding(),
            [Status(1_000, TrainerStatus.Reconnecting)],
            RideStatus.Paused,
            PausedBy(PauseReason.Trainer)),
        ["trainer pause -> riding when the trainer is back"] = new(
            () => Riding(),
            [Status(1_000, TrainerStatus.Reconnecting), Status(4_000, TrainerStatus.Connected)],
            RideStatus.Riding),
        ["manual pause survives a reconnect and re-sends the pause target"] = new(
            Paused,
            [Status(11_000, TrainerStatus.Reconnecting), Status(12_000, TrainerStatus.Connected)],
            RideStatus.Paused,
            state => Assert.Equal([new SetTargetPowerCommand(50)], state.TrainerCommands)),
        ["pausing a trainer-paused ride makes it manual"] = new(
            () => Riding(),
            [Status(1_000, TrainerStatus.Reconnecting), Command(2_000, RideCommand.Pause), Status(3_000, TrainerStatus.Connected)],
            RideStatus.Paused,
            PausedBy(PauseReason.Manual)),
        ["stays riding before AutoPauseAfterMs of zero cadence"] = new(
            () => Riding(),
            [Cadence(1_000, 0), .. Ticks(1_000, 5_750)],
            RideStatus.Riding),
        ["auto-pause fires at AutoPauseAfterMs"] = new(
            () => Riding(),
            [Cadence(1_000, 0), .. Ticks(1_000, 6_000)],
            RideStatus.Paused,
            PausedBy(PauseReason.AutoPause)),
        ["auto-pause -> riding on the first pedal stroke"] = new(
            () => Riding(),
            [Cadence(1_000, 0), .. Ticks(1_000, 6_000), Cadence(7_000, 60)],
            RideStatus.Riding),
        ["auto-pause without AutoResume waits for resume"] = new(
            () => Riding(new() { AutoResume = false }),
            [Cadence(1_000, 0), .. Ticks(1_000, 6_000), Cadence(7_000, 60)],
            RideStatus.Paused),
        ["manual pause ignores pedaling"] = new(Paused, [Cadence(11_000, 90)], RideStatus.Paused),
        ["no auto-pause when the trainer reports no cadence"] = new(
            () => Riding(),
            [Power(1_000, 0), .. Ticks(1_000, 20_000)],
            RideStatus.Riding),
        ["no auto-pause when disabled"] = new(
            () => Riding(new() { AutoPause = false }),
            [Cadence(1_000, 0), .. Ticks(1_000, 20_000)],
            RideStatus.Riding),
        ["riding -> finished at the end of the timeline"] = new(
            () => Riding(),
            Ticks(0, 180_000),
            RideStatus.Finished,
            state => Assert.Equal(180_000, state.ElapsedMs)),
        ["riding -> finished on stop"] = new(() => Riding(), [Command(3_000, RideCommand.Stop)], RideStatus.Finished),
        ["paused -> finished on stop"] = new(Paused, [Command(11_000, RideCommand.Stop)], RideStatus.Finished),
        ["skip in the last segment finishes"] = new(
            () => Riding(),
            [Command(0, RideCommand.Skip), Command(0, RideCommand.Skip), Command(0, RideCommand.Skip)],
            RideStatus.Finished),
        ["finished ignores resume"] = new(Stopped, [Command(2, RideCommand.Resume)], RideStatus.Finished),
        ["idle -> aborted on discard"] = new(() => Initial(), [Command(0, RideCommand.Discard)], RideStatus.Aborted),
        ["ready -> aborted on discard"] = new(() => Ready(), [Command(0, RideCommand.Discard)], RideStatus.Aborted),
        ["riding -> aborted on discard"] = new(() => Riding(), [Command(1_000, RideCommand.Discard)], RideStatus.Aborted),
        ["paused -> aborted on discard"] = new(Paused, [Command(11_000, RideCommand.Discard)], RideStatus.Aborted),
        ["finished -> aborted on discard"] = new(Stopped, [Command(2, RideCommand.Discard)], RideStatus.Aborted),
        ["aborted ignores everything"] = new(
            () => Run(Riding(), Command(1, RideCommand.Discard)),
            [Status(2, TrainerStatus.Connected), Command(3, RideCommand.Start), Command(4, RideCommand.Resume), new TickEvent(5_000)],
            RideStatus.Aborted),
    };

    public static TheoryData<string> TransitionNames => [.. Transitions.Keys];

    [Theory]
    [MemberData(nameof(TransitionNames))]
    public void MovesBetweenStatuses(string name)
    {
        var transition = Transitions[name];
        var state = Run(transition.From(), transition.Events);
        Assert.Equal(transition.To, state.Status);
        transition.Check?.Invoke(state);
    }

    [Fact]
    public void AccumulatesElapsedTimeFromTickDeltasOnlyWhileRiding()
    {
        var state = Run(Riding(), Ticks(0, 10_000));
        Assert.Equal(10_000, state.ElapsedMs);
        state = Run(state, [Command(10_000, RideCommand.Pause), .. Ticks(10_000, 40_000), Command(40_000, RideCommand.Resume)]);
        Assert.Equal(10_000, state.ElapsedMs);
        Assert.Equal(40_000, state.RideMs);
        state = Run(state, Ticks(40_000, 45_000));
        Assert.Equal(15_000, state.ElapsedMs);
    }

    [Fact]
    public void CountsACommandsOwnTimestampNotOnlyTicks()
    {
        var state = Run(Riding(), new TickEvent(1_000), Command(1_400, RideCommand.Pause));
        Assert.Equal(1_400, state.ElapsedMs);
    }

    [Fact]
    public void ClampsAClockGapAndRecordsAWarning()
    {
        var state = Run(Riding(), new TickEvent(1_000), new TickEvent(61_000));
        Assert.Equal(3_000, state.ElapsedMs);
        Assert.Equal(3_000, state.RideMs);
        Assert.Equal([new ClockGap(1_000, 60_000)], state.Warnings);
    }

    [Fact]
    public void IgnoresTicksThatGoBackwards()
    {
        var state = Run(Riding(), new TickEvent(1_000), new TickEvent(2_000), new TickEvent(1_500), new TickEvent(2_500));
        Assert.Equal(2_500, state.ElapsedMs);
    }

    [Fact]
    public void SkipJumpsToTheEndOfTheCurrentSegmentAndRecordsALap()
    {
        var state = Run(Riding(), [.. Ticks(0, 20_000), Command(20_000, RideCommand.Skip)]);
        Assert.Equal(60_000, state.ElapsedMs);
        Assert.Equal([new RideLap(LapReason.Skip, 20_000, 20_000, 60_000)], state.Laps);
        Assert.Equal("Ramp", RideReducer.CurrentTarget(state)?.Segment.Label);
    }

    [Fact]
    public void BackReturnsToTheCurrentSegmentStart()
    {
        var state = Run(Riding(), [Command(0, RideCommand.Skip), .. Ticks(0, 10_000), Command(10_000, RideCommand.Back)]);
        Assert.Equal(60_000, state.ElapsedMs);
    }

    [Fact]
    public void BackWithinThreeSecondsOfASegmentStartGoesToThePreviousSegment()
    {
        var state = Run(Riding(), [Command(0, RideCommand.Skip), .. Ticks(0, 2_000), Command(2_000, RideCommand.Back)]);
        Assert.Equal(0, state.ElapsedMs);
        Assert.Equal([LapReason.Skip, LapReason.Back], state.Laps.Select(lap => lap.Reason));
    }

    [Fact]
    public void BackInTheFirstSegmentStaysInIt()
    {
        var state = Run(Riding(), [.. Ticks(0, 1_000), Command(1_000, RideCommand.Back)]);
        Assert.Equal(0, state.ElapsedMs);
    }

    [Fact]
    public void ExtendAddsAMinuteAtTheCurrentTargetAndShiftsTheRest()
    {
        var state = Run(Riding(), [Command(0, RideCommand.Skip), .. Ticks(0, 30_000), Command(30_000, RideCommand.Extend)]);
        // 30 s into the 100 -> 200 W ramp the target is 150 W.
        Assert.Equal(
            [(0, 60, 100, 100), (60, 90, 100, 150), (90, 150, 150, 150), (150, 180, 150, 200), (180, 240, 300, 300)],
            state.Timeline.Select(s => (s.StartSeconds, s.EndSeconds, s.StartWatts, s.EndWatts)));
        Assert.True(state.Timeline[2].Synthetic);
        Assert.Equal([0, 1, 2, 3, 4], state.Timeline.Select(s => s.Index));
        Assert.Equal(
            [(50, 50), (50, 75), (75, 75), (75, 100), (150, 150)],
            state.Timeline.Select(s => (s.StartPercentFtp, s.EndPercentFtp)));
        Assert.Equal(5, state.Timeline.Select(s => s.Id).Distinct().Count());

        var later = Run(state, Ticks(30_000, 60_000));
        Assert.Equal(120_000, later.ElapsedMs);
        Assert.Equal(150, RideReducer.CurrentTarget(later)?.Watts);
        var end = Run(later, Ticks(60_000, 300_000));
        Assert.Equal(RideStatus.Finished, end.Status);
        Assert.Equal(240_000, end.ElapsedMs);
    }

    [Fact]
    public void KeepsRecordedSegmentIndexesOnTheirSegmentsAfterAnExtendRenumbersThem()
    {
        var state = Run(
            Riding(),
            [
                Command(0, RideCommand.Skip),
                Command(0, RideCommand.Skip),
                .. Ticks(0, 2_000),
                Power(2_000, 150),
                Command(2_000, RideCommand.Back),
                .. Ticks(2_000, 22_000),
                Power(22_000, 150),
                Command(22_000, RideCommand.Extend),
                .. Ticks(22_000, 23_000),
            ]);
        Assert.Equal(["Easy", "Ramp", "Ramp (extended)", "Ramp", "Hard"], state.Timeline.Select(s => s.Label));
        Assert.Equal([(1, 133), (4, 300)], RideMetrics.SegmentComparisons(state).Select(c => (c.SegmentIndex, c.PlannedWatts)));
        // Row 2 starts at the back command, so it already belongs to the Ramp.
        Assert.Equal([4, 1, 1], state.Recorder.Rows.Skip(1).Take(3).Select(row => row.SegmentIndex));
        Assert.Equal(
            [(LapReason.Skip, 0, 60_000), (LapReason.Skip, 60_000, 180_000), (LapReason.Back, 182_000, 60_000)],
            state.Laps.Select(lap => (lap.Reason, lap.FromElapsedMs, lap.ToElapsedMs)));
    }

    [Fact]
    public void BiasScalesEveryTargetAndIsHeldTo50To150Percent()
    {
        var state = Run(Riding(), new FtpBiasEvent(0, 110));
        Assert.Equal(110, RideReducer.CurrentTarget(state)?.Watts);
        state = Run(state, new FtpBiasEvent(0, 400));
        Assert.Equal(150, state.FtpBiasPercent);
        state = Run(state, new FtpBiasEvent(0, 10));
        Assert.Equal(50, state.FtpBiasPercent);
        state = Run(state, new FtpBiasEvent(0, 97.4));
        Assert.Equal(97, state.FtpBiasPercent);
        Assert.Equal(97, RideReducer.CurrentTarget(state)?.Watts);
    }

    [Fact]
    public void SendsTheBiasedTargetToTheTrainer()
    {
        var state = Run(Riding(), [.. Ticks(0, 1_000), new FtpBiasEvent(1_000, 120)]);
        Assert.Equal([new SetTargetPowerCommand(120)], state.TrainerCommands);
    }

    [Fact]
    public void IgnoresANonNumericBias()
    {
        var state = Run(Riding(), new FtpBiasEvent(0, double.NaN));
        Assert.Equal(100, state.FtpBiasPercent);
    }

    [Fact]
    public void SendsTheFirstTargetOnStartAndThePauseTargetOnPause()
    {
        var state = Riding();
        Assert.Equal([new SetTargetPowerCommand(100)], state.TrainerCommands);
        state = Run(state, Command(500, RideCommand.Pause));
        Assert.Equal([new SetTargetPowerCommand(50)], state.TrainerCommands);
        state = Run(state, Command(1_000, RideCommand.Resume));
        Assert.Equal([new SetTargetPowerCommand(100)], state.TrainerCommands);
    }

    [Fact]
    public void TogglesErgModeAndStopsSendingTargetsWhileItIsOff()
    {
        var state = Run(Riding(), new ErgModeEvent(0, false));
        Assert.Equal([new SetErgModeCommand(false)], state.TrainerCommands);
        state = Run(state, [Command(0, RideCommand.Skip), .. Ticks(0, 30_000)]);
        Assert.Empty(state.TrainerCommands);
        state = Run(state, new ErgModeEvent(30_000, true));
        Assert.Equal([new SetErgModeCommand(true), new SetTargetPowerCommand(150)], state.TrainerCommands);
    }

    [Fact]
    public void SendsThePauseTargetWhenErgIsTurnedBackOnDuringAPause()
    {
        var state = Run(
            Riding(),
            Command(0, RideCommand.Skip),
            Command(0, RideCommand.Skip),
            new ErgModeEvent(0, false),
            Command(1_000, RideCommand.Pause),
            new ErgModeEvent(2_000, true));
        Assert.Equal([new SetErgModeCommand(true), new SetTargetPowerCommand(50)], state.TrainerCommands);
    }

    [Fact]
    public void ReleasesTheTrainerToThePauseTargetOnFinishAndDiscard()
    {
        Assert.Equal([new SetTargetPowerCommand(50)], Run(Riding(), Command(1_000, RideCommand.Stop)).TrainerCommands);
        Assert.Equal([new SetTargetPowerCommand(50)], Run(Riding(), Command(1_000, RideCommand.Discard)).TrainerCommands);
    }

    [Fact]
    public void DoesNotCommandADisconnectedTrainer()
    {
        var state = Run(Riding(), Status(1_000, TrainerStatus.Reconnecting));
        Assert.Empty(state.TrainerCommands);
    }

    [Fact]
    public void SendsTheTargetAgainWhenTheTrainerComesBack()
    {
        var state = Run(Riding(), Status(1_000, TrainerStatus.Reconnecting), Status(4_000, TrainerStatus.Connected));
        Assert.Equal([new SetTargetPowerCommand(100)], state.TrainerCommands);
    }
}
