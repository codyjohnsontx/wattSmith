using System.Diagnostics;
using WattSmith.Core.Ride;
using WattSmith.Core.Timing;
using WattSmith.Core.Trainers;
using WattSmith.Core.Workouts;
using static WattSmith.Core.Tests.TestWorkouts;

namespace WattSmith.Core.Tests;

// Ported from src/lib/ride/trainer/SimulatedTrainer.test.ts.
public class SimulatedTrainerTests
{
    // At FTP 200: 10 min at 150 W then 10 min at 200 W.
    private static readonly Workout TestWorkout = Workout(200, Steady("a", 600, 75), Steady("b", 600, 100));

    private static async Task<(ManualClock Clock, SimulatedTrainer Trainer, List<TrainerSample> Samples)> ConnectAsync(
        SimulatedTrainerOptions? options = null)
    {
        var clock = new ManualClock();
        var trainer = new SimulatedTrainer(clock, options);
        var samples = new List<TrainerSample>();
        trainer.SampleReceived += (_, e) => samples.Add(e.Sample);
        await trainer.ConnectAsync();
        return (clock, trainer, samples);
    }

    private static async Task<RideHarness> StartRideAsync(Action<SimulatedTrainer>? prepare = null)
    {
        var harness = new RideHarness(TestWorkout, 200);
        prepare?.Invoke(harness.Trainer);
        await harness.StartAsync();
        return harness;
    }

    [Fact]
    public async Task IsDeterministicForASeed()
    {
        async Task<List<TrainerSample>> Run(uint seed)
        {
            var (clock, trainer, samples) = await ConnectAsync(new() { Seed = seed });
            await trainer.SetTargetPowerAsync(200);
            clock.Advance(60_000);
            return samples;
        }

        var first = await Run(7);
        Assert.Equal(60, first.Count);
        // The samples the TypeScript simulator gives for this seed.
        Assert.Equal(
            [(86, 87, 61), (142, 88, 64), (169, 88, 66), (184, 88, 69), (199, 88, 72), (197, 87, 75)],
            first.Take(6).Select(s => (s.Power!.Value, s.Cadence!.Value, s.HeartRate!.Value)));
        Assert.Equal(first, await Run(7));
        Assert.NotEqual(first, await Run(8));
    }

    [Fact]
    public async Task ApproachesAnErgTargetWithAShortLagAndASmallOvershoot()
    {
        var (clock, trainer, samples) = await ConnectAsync(new() { PowerNoise = 0 });
        await trainer.SetTargetPowerAsync(100);
        clock.Advance(30_000);
        await trainer.SetTargetPowerAsync(250);
        clock.Advance(20_000);
        var afterStep = samples.Skip(30).Select(s => s.Power!.Value).ToList();
        Assert.True(afterStep[0] < 250);
        Assert.True(afterStep.Max() > 250);
        Assert.InRange(afterStep[^1], 248, 252);
    }

    [Fact]
    public async Task FollowsCadenceWhenErgIsOff()
    {
        var (clock, trainer, samples) = await ConnectAsync(new() { PowerNoise = 0, FreeRideWatts = 150 });
        await trainer.SetTargetPowerAsync(300);
        await trainer.SetErgEnabledAsync(false);
        clock.Advance(30_000);
        Assert.InRange(samples[^1].Power!.Value, 136, 164);
    }

    [Fact]
    public async Task LagsHeartRateBehindPower()
    {
        var (clock, trainer, samples) = await ConnectAsync(new() { RiderFtp = 250, RestHeartRate = 60, MaxHeartRate = 185 });
        await trainer.SetTargetPowerAsync(250);
        clock.Advance(180_000);
        Assert.True(samples[9].HeartRate < 60 + (185 - 60) * 0.4);
        Assert.True(samples[^1].HeartRate > 175);
    }

    [Fact]
    public async Task KeepsOneSampleLoopWhenConnectIsCalledDuringAnAutomaticReconnect()
    {
        var clock = new ManualClock();
        var trainer = new SimulatedTrainer(clock);
        var times = new List<double>();
        trainer.SampleReceived += (_, e) => times.Add(e.TimestampMs);
        trainer.DropConnectionAt(1, 5_000);
        await trainer.ConnectAsync();
        clock.Advance(1_000);
        Assert.Equal(TrainerStatus.Reconnecting, trainer.Status);

        clock.Advance(1_000);
        await trainer.ConnectAsync();
        await trainer.ConnectAsync();
        clock.Advance(10_000);

        Assert.Equal(TrainerStatus.Connected, trainer.Status);
        Assert.Equal([3_000, 4_000, 5_000, 6_000, 7_000, 8_000, 9_000, 10_000, 11_000, 12_000], times);
    }

    [Theory]
    [InlineData(TrainerStatus.Connecting)]
    [InlineData(TrainerStatus.Connected)]
    [InlineData(TrainerStatus.Reconnecting)]
    public async Task StaysDisconnectedWhenAStatusHandlerDisconnects(TrainerStatus on)
    {
        var clock = new ManualClock();
        var trainer = new SimulatedTrainer(clock);
        var samplesAfter = 0;
        trainer.SampleReceived += (_, _) => samplesAfter += trainer.Status == TrainerStatus.Connected ? 0 : 1;
        trainer.StatusChanged += (_, status) =>
        {
            if (status == on) _ = trainer.DisconnectAsync();
        };
        trainer.DropConnectionAt(1, 5_000);
        await trainer.ConnectAsync();
        clock.Advance(20_000);
        Assert.Equal(TrainerStatus.Disconnected, trainer.Status);
        Assert.Equal(0, samplesAfter);
    }

    [Fact]
    public async Task SendsNoMoreSamplesWhenASampleHandlerDisconnects()
    {
        var (clock, trainer, samples) = await ConnectAsync();
        trainer.SampleReceived += (_, _) => _ = trainer.DisconnectAsync();
        clock.Advance(10_000);
        Assert.Single(samples);
    }

    [Fact]
    public void ClampsTargetsToTheReportedPowerRange()
    {
        Assert.Equal(1000, new PowerRange(0, 1000, 1).Clamp(1234));
        Assert.Equal(0, new PowerRange(0, 1000, 1).Clamp(-5));
        Assert.Equal(205, new PowerRange(0, 1000, 5).Clamp(203));
    }

    [Fact]
    public async Task RidesAFreeRideSegmentOnCadenceThenReturnsToTheErgTarget()
    {
        // At FTP 200: 10 s at 100 W, 60 s free ride, 60 s at 200 W.
        var harness = new RideHarness(
            Workout(200, Steady("a", 10, 50), Steady("f", 60, 50), Steady("c", 60, 100)),
            200,
            mapSegment: segment => segment.Index == 1 ? segment with { ErgEnabled = false } : segment,
            trainerOptions: new() { PowerNoise = 0, FreeRideWatts = 150 });
        double power = 0;
        harness.Trainer.SampleReceived += (_, e) => power = e.Sample.Power!.Value;
        await harness.StartAsync();

        harness.Advance(9_000);
        Assert.InRange(power, 95, 105);

        // Deep in free ride the trainer follows cadence (about 150 W), not the old 100 W.
        harness.Advance(60_000);
        Assert.InRange(power, 136, 164);
        Assert.Null(harness.State.Recorder.Rows[^1].TargetWatts);

        // Back in an ERG segment the trainer holds the new target.
        harness.Advance(20_000);
        Assert.Equal(200, harness.Trainer.TargetWatts);
        Assert.InRange(power, 197, 203);
    }

    [Fact]
    public async Task ADropWithRecoveryPausesTheRideAndResumesItAtTheSameWorkoutPosition()
    {
        var harness = await StartRideAsync(trainer => trainer.DropConnectionAt(120, 8_000));
        var statuses = new List<TrainerStatus>();
        harness.Trainer.StatusChanged += (_, status) => statuses.Add(status);

        harness.Advance(121_000);
        Assert.Equal((RideStatus.Paused, PauseReason.Trainer), (harness.State.Status, harness.State.PauseReason));
        Assert.Equal(120_000, harness.State.ElapsedMs);

        harness.Advance(5_000);
        Assert.Equal(120_000, harness.State.ElapsedMs);

        harness.Advance(4_000);
        Assert.Equal([TrainerStatus.Reconnecting, TrainerStatus.Connected], statuses);
        Assert.Equal(RideStatus.Riding, harness.State.Status);
        Assert.Equal(150, harness.Trainer.TargetWatts);

        harness.Advance(600_000);
        // Reconnected at 128 s of ride time; the workout resumes from 120 s.
        Assert.Equal(120_000 + (730_000 - 128_000), harness.State.ElapsedMs);
        Assert.Equal(200, harness.Trainer.TargetWatts);
    }

    [Fact]
    public async Task ADropWithoutRecoveryEndsDisconnectedAndRejectsWrites()
    {
        var harness = await StartRideAsync(trainer => trainer.DropConnectionAt(30));
        var reasons = new List<string>();
        harness.Trainer.Disconnected += (_, reason) => reasons.Add(reason);

        harness.Advance(60_000);
        Assert.Equal(TrainerStatus.Disconnected, harness.Trainer.Status);
        Assert.Equal(["link lost"], reasons);
        Assert.Equal(RideStatus.Paused, harness.State.Status);
        Assert.Equal(30_000, harness.State.ElapsedMs);
        Assert.Equal(
            new TargetPowerResult.Rejected(TargetPowerRejection.NotConnected),
            await harness.Trainer.SetTargetPowerAsync(100));
    }

    [Fact]
    public async Task ADelayedResponseHoldsOneWriteInFlightAndLetsTheNewestQueuedWriteWin()
    {
        var (clock, trainer, _) = await ConnectAsync();
        trainer.DelayControlResponse(300);
        var first = trainer.SetTargetPowerAsync(100);
        var second = trainer.SetTargetPowerAsync(110);
        var third = trainer.SetTargetPowerAsync(120);

        Assert.True(second.IsCompleted);
        Assert.Equal(new TargetPowerResult.Superseded(), await second);
        Assert.Null(trainer.TargetWatts);

        clock.Advance(300);
        Assert.True(first.IsCompleted);
        Assert.Equal(new TargetPowerResult.Applied(100, Clamped: false), await first);
        Assert.Equal(100, trainer.TargetWatts);

        clock.Advance(300);
        Assert.True(third.IsCompleted);
        Assert.Equal(new TargetPowerResult.Applied(120, Clamped: false), await third);
        Assert.Equal(120, trainer.TargetWatts);
    }

    [Fact]
    public async Task AWriteInFlightWhenTheLinkDropsNeverLandsAfterTheReconnect()
    {
        var (clock, trainer, _) = await ConnectAsync();
        trainer.DelayControlResponse(800);
        trainer.DropConnectionAt(1, 200);

        clock.Advance(500);
        var first = trainer.SetTargetPowerAsync(300);
        clock.Advance(750);
        Assert.Equal(TrainerStatus.Connected, trainer.Status);
        var second = trainer.SetTargetPowerAsync(150);

        clock.Advance(50);
        Assert.True(first.IsCompleted);
        Assert.Equal(new TargetPowerResult.Rejected(TargetPowerRejection.NotConnected), await first);
        Assert.Null(trainer.TargetWatts);

        clock.Advance(100);
        var third = trainer.SetTargetPowerAsync(160);
        clock.Advance(900);
        Assert.True(second.IsCompleted);
        Assert.Equal(new TargetPowerResult.Applied(150, Clamped: false), await second);
        Assert.Equal(150, trainer.TargetWatts);

        clock.Advance(600);
        Assert.True(third.IsCompleted);
        Assert.Equal(new TargetPowerResult.Applied(160, Clamped: false), await third);
        Assert.Equal(160, trainer.TargetWatts);
    }

    [Fact]
    public async Task AResponseBeyondTheTimeoutReportsATimeoutButTheTrainerStillAppliesTheTarget()
    {
        var (clock, trainer, _) = await ConnectAsync(new() { ControlTimeoutMs = 1_000 });
        trainer.DelayControlResponse(1_500);
        var write = trainer.SetTargetPowerAsync(180);

        clock.Advance(1_000);
        Assert.True(write.IsCompleted);
        Assert.Equal(new TargetPowerResult.TimedOut(), await write);
        Assert.Null(trainer.TargetWatts);

        clock.Advance(500);
        Assert.Equal(180, trainer.TargetWatts);
    }

    [Fact]
    public async Task ARejectedTargetIsClampedToTheReportedRangeAndRetriedOnce()
    {
        var (_, trainer, _) = await ConnectAsync();
        trainer.RejectTargetsAbove(250);
        Assert.Equal(250, trainer.Capabilities.PowerRange?.MaxWatts);
        Assert.Equal(new TargetPowerResult.Applied(250, Clamped: true), await trainer.SetTargetPowerAsync(300));
        Assert.Equal(new TargetPowerResult.Applied(240, Clamped: false), await trainer.SetTargetPowerAsync(240));
        Assert.Equal(240, trainer.TargetWatts);
    }

    [Fact]
    public async Task ABiasedRideIsCappedAtTheTrainersLimit()
    {
        var harness = await StartRideAsync(trainer => trainer.RejectTargetsAbove(250));
        harness.Dispatch(new FtpBiasEvent(0, 150));
        harness.Advance(700_000);
        Assert.Equal(250, harness.Trainer.TargetWatts);
        Assert.Equal(300, harness.Writes[^1].Watts);
        Assert.Equal(new TargetPowerResult.Applied(250, Clamped: true), await harness.Writes[^1].Result);
    }

    [Fact]
    public async Task AutoPausesWhenTheRiderStopsPedalingAndResumesOnTheFirstStroke()
    {
        var harness = await StartRideAsync();
        harness.Advance(60_000);
        harness.Trainer.SetCadence(0);
        harness.Advance(10_000);
        Assert.Equal((RideStatus.Paused, PauseReason.AutoPause), (harness.State.Status, harness.State.PauseReason));
        Assert.InRange(harness.State.ElapsedMs, 65_000, 67_000);
        harness.Trainer.SetCadence(90);
        harness.Advance(3_000);
        Assert.Equal(RideStatus.Riding, harness.State.Status);
    }

    [Fact]
    public async Task WithoutCadenceARideDoesNotAutoPauseEvenWhenTheRiderStops()
    {
        var harness = await StartRideAsync(trainer => trainer.OmitCadence());
        harness.Advance(10_000);
        harness.Trainer.SetCadence(0);
        harness.Advance(30_000);
        Assert.Equal(RideStatus.Riding, harness.State.Status);
        Assert.False(harness.Trainer.Capabilities.Cadence);
        Assert.All(harness.State.Recorder.Rows.Skip(1), row => Assert.True(row is { Cadence: null, Power: not null }));
    }

    [Fact]
    public async Task WithoutHeartRateRowsHoldNullAndTheRideGoesOn()
    {
        var harness = await StartRideAsync(trainer => trainer.OmitHeartRate());
        harness.Advance(30_000);
        Assert.Equal(RideStatus.Riding, harness.State.Status);
        Assert.All(harness.State.Recorder.Rows, row => Assert.Null(row.HeartRate));
        Assert.All(harness.State.Recorder.Rows.Skip(1), row => Assert.NotNull(row.Cadence));
    }

    [Fact]
    public async Task RunsAFullHourLongRideQuickly()
    {
        var harness = new RideHarness(Workout(200, Steady("x", 3600, 70)), 200);
        var started = Stopwatch.GetTimestamp();
        await harness.StartAsync();
        harness.Advance(3_601_000);
        Assert.Equal(RideStatus.Finished, harness.State.Status);
        Assert.Equal(3600, harness.State.Recorder.Rows.Count);
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5));
    }
}
