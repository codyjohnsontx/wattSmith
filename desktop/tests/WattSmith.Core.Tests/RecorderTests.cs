using WattSmith.Core.Ride;
using WattSmith.Core.Workouts;
using static WattSmith.Core.Tests.TestWorkouts;

namespace WattSmith.Core.Tests;

// Ported from src/lib/ride/engine/recorder.test.ts.
public class RecorderTests
{
    private static readonly RecorderSnapshot Snap = new(200, 0, ErgEnabled: true, Paused: false);

    private static readonly RecorderState FirstSecond = Recorder.Advance(RecorderState.Empty, 0, Snap);

    private static TrainerSample Power(double watts) => new(SampleSource.Trainer, Power: watts);

    [Fact]
    public void AveragesBurstySamplesWithinASecondAndLeavesSilentSecondsNull()
    {
        var recorder = FirstSecond;
        foreach (var power in new[] { 200, 210, 220, 230 })
        {
            recorder = Recorder.Append(recorder, new(SampleSource.Trainer, Power: power, Cadence: 90));
        }
        recorder = Recorder.Advance(recorder, 1_000, Snap);
        recorder = Recorder.Advance(recorder, 2_000, Snap);
        recorder = Recorder.Append(recorder, new(SampleSource.HeartRateMonitor, HeartRate: 141));
        recorder = Recorder.Append(recorder, new(SampleSource.HeartRateMonitor, HeartRate: 142));
        recorder = Recorder.Advance(recorder, 3_000, Snap);

        Assert.Equal(
            [(0, 215, 90, null), (1, null, null, null), (2, null, null, 142)],
            recorder.Rows.Select(row => (row.T, row.Power, row.Cadence, row.HeartRate)));
    }

    [Fact]
    public void FillsSecondsSkippedByALongTickWithEmptyRows()
    {
        var recorder = Recorder.Append(FirstSecond, Power(180));
        recorder = Recorder.Advance(recorder, 3_500, Snap);
        Assert.Equal([(0, 180), (1, null), (2, null)], recorder.Rows.Select(row => (row.T, row.Power)));
        Assert.Equal(3, recorder.Bucket?.Second);
    }

    [Fact]
    public void IgnoresSamplesBeforeTheFirstSecondOpens() =>
        Assert.Equal(RecorderState.Empty, Recorder.Append(RecorderState.Empty, Power(100)));

    [Fact]
    public void ClosesAPartialFinalSecondOnlyIfItHoldsTimeOrData()
    {
        var recorder = Recorder.Advance(FirstSecond, 2_000, Snap);
        Assert.Equal(2, Recorder.Complete(recorder, 2_000).Rows.Count);
        Assert.Equal(3, Recorder.Complete(recorder, 2_400).Rows.Count);
        Assert.Equal(3, Recorder.Complete(Recorder.Append(recorder, Power(1)), 2_000).Rows.Count);
    }

    [Fact]
    public void MapsRowsToTheActivityAnalysisStreamShape()
    {
        var streams = Recorder.ToActivityStreams(
        [
            new() { T = 0, TargetWatts = 100, Power = 98, Cadence = 90, HeartRate = 120, SegmentIndex = 0, ErgEnabled = true, Paused = false },
            new() { T = 1, TargetWatts = 100, SegmentIndex = 0, ErgEnabled = true, Paused = true },
        ]);
        Assert.Equal([0, 1], streams.Time);
        Assert.Equal([true, false], streams.Moving);
        Assert.Equal([98, null], streams.Watts);
        Assert.Equal([120, null], streams.HeartRate);
        Assert.Equal([90, null], streams.Cadence);
    }

    private static RideState Ride(IEnumerable<RideEvent> events)
    {
        // At FTP 200: 10 s at 100 W, then 10 s at 200 W.
        var workout = Workout(200, Steady("a", 10, 50), Steady("b", 10, 100));
        RideEvent[] start = [new TrainerStatusEvent(0, TrainerStatus.Connected), new CommandEvent(0, RideCommand.Start)];
        return start.Concat(events).Aggregate(RideReducer.Create(Timeline.Build(workout, 200), 200), RideReducer.Reduce);
    }

    [Fact]
    public void WritesOneRowPerRideSecondWithTargetSegmentAndPauseFlags()
    {
        var events = new List<RideEvent>();
        for (var t = 0; t < 25_000; t += 250)
        {
            events.Add(new TickEvent(t + 250));
            if (t % 1_000 == 500) events.Add(new SampleEvent(t + 250, Power(t < 10_000 ? 100 : 200)));
            if (t + 250 == 3_000) events.Add(new CommandEvent(3_000, RideCommand.Pause));
            if (t + 250 == 8_000) events.Add(new CommandEvent(8_000, RideCommand.Resume));
        }
        var state = Ride(events);

        Assert.Equal(RideStatus.Finished, state.Status);
        var rows = state.Recorder.Rows;
        Assert.Equal(Enumerable.Range(0, 25), rows.Select(row => row.T));
        // The pause at 3.0 s and the resume at 8.0 s land on row starts.
        Assert.Equal(Enumerable.Range(0, 25).Select(i => i is >= 3 and < 8), rows.Select(row => row.Paused));
        Assert.Equal(200, rows[15].TargetWatts);
        Assert.Equal(1, rows[15].SegmentIndex);
        Assert.All(rows, row => Assert.NotNull(row.Power));
    }

    // Ticks every 250 ms up to toMs, with `extra` events after the tick at their time.
    private static IEnumerable<RideEvent> Script(double toMs, params RideEvent[] extra)
    {
        for (double t = 250; t <= toMs; t += 250)
        {
            yield return new TickEvent(t);
            foreach (var rideEvent in extra.Where(e => e.NowMs == t)) yield return rideEvent;
        }
    }

    [Fact]
    public void RecordsAPauseOnASecondBoundaryInThatSecond()
    {
        var state = Ride(Script(8_000, new CommandEvent(3_000, RideCommand.Pause), new CommandEvent(8_000, RideCommand.Stop)));
        var streams = Recorder.ToActivityStreams(state.Recorder.Rows);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], streams.Time);
        Assert.Equal([true, true, true, false, false, false, false, false], streams.Moving);
    }

    [Fact]
    public void RecordsAPauseInsideASecondFromTheNextRow()
    {
        var state = Ride(Script(5_000, new CommandEvent(2_500, RideCommand.Pause)));
        Assert.Equal([false, false, false, true, true], state.Recorder.Rows.Select(row => row.Paused));
    }

    [Fact]
    public void RecordsASkipOnASecondBoundaryInThatSecond()
    {
        var state = Ride(Script(5_000, new CommandEvent(3_000, RideCommand.Skip)));
        Assert.Equal(
            [(0, 100), (0, 100), (0, 100), (1, 200), (1, 200)],
            state.Recorder.Rows.Select(row => (row.SegmentIndex, row.TargetWatts)));
    }

    [Fact]
    public void RecordsABackOnASecondBoundaryInThatSecond()
    {
        var state = Ride(Script(15_000, new CommandEvent(12_000, RideCommand.Back)));
        // Back at 12 s is 2 s into segment B, so it returns to segment A at 0 s.
        Assert.Equal(
            [(1, 200), (1, 200), (0, 100), (0, 100), (0, 100)],
            state.Recorder.Rows.Skip(10).Take(5).Select(row => (row.SegmentIndex, row.TargetWatts)));
    }

    [Fact]
    public void RecordsAnFtpBiasChangeOnASecondBoundaryInThatSecond()
    {
        var state = Ride(Script(4_000, new FtpBiasEvent(2_000, 110)));
        Assert.Equal([100, 100, 110, 110], state.Recorder.Rows.Select(row => row.TargetWatts));
    }

    [Fact]
    public void Tracks3SAnd10SPowerAndPlannedVsActualPerSegment()
    {
        var events = new List<RideEvent>();
        for (var t = 1_000; t <= 12_000; t += 1_000)
        {
            events.Add(new TickEvent(t));
            events.Add(new SampleEvent(t, Power(t <= 10_000 ? 90 : 210)));
        }
        var state = Ride(events);
        Assert.Equal(new DisplayPower(170, 114, 210), RideMetrics.DisplayPower(state));
        Assert.Equal([new(0, 100, 90, 9), new(1, 200, 170, 3)], RideMetrics.SegmentComparisons(state));
    }
}
