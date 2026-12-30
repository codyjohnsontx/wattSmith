using System.Collections.Immutable;

namespace WattSmith.Core.Ride;

// What a row says about the ride at the start of its second.
public sealed record RecorderSnapshot(int? TargetWatts, int? SegmentIndex, bool ErgEnabled, bool Paused);

public sealed record RecorderRow
{
    // Ride clock second, which includes pauses.
    public required int T { get; init; }
    public int? TargetWatts { get; init; }
    public int? Power { get; init; }
    public int? Cadence { get; init; }
    public int? HeartRate { get; init; }
    public int? SegmentIndex { get; init; }
    public required bool ErgEnabled { get; init; }
    public required bool Paused { get; init; }
}

// The second being recorded.
public sealed record RecorderBucket(int Second, RecorderSnapshot Snapshot)
{
    public double PowerSum { get; init; }
    public int PowerCount { get; init; }
    public double CadenceSum { get; init; }
    public int CadenceCount { get; init; }
    public double HeartRateSum { get; init; }
    public int HeartRateCount { get; init; }
}

public sealed record RecorderState(ImmutableList<RecorderRow> Rows, RecorderBucket? Bucket)
{
    public static RecorderState Empty { get; } = new([], null);
}

// Recorded rows as one list per value, the shape ride analysis reads.
public sealed record ActivityStreams(
    IReadOnlyList<int> Time,
    IReadOnlyList<bool> Moving,
    IReadOnlyList<int?> Watts,
    IReadOnlyList<int?> HeartRate,
    IReadOnlyList<int?> Cadence);

// One row per ride-clock second. Samples arriving within a second are averaged;
// a second with no samples records null rather than a guess.
public static class Recorder
{
    // Moves the recorder to rideMs, closing every second that has fully elapsed.
    public static RecorderState Advance(RecorderState recorder, double rideMs, RecorderSnapshot snapshot)
    {
        var second = (int)Math.Floor(rideMs / 1000);
        if (recorder.Bucket is not { } bucket) return recorder with { Bucket = new(second, snapshot) };
        if (second <= bucket.Second) return recorder;

        var rows = recorder.Rows.Add(Close(bucket));
        // Seconds skipped by a long tick get empty rows so the stream stays 1 Hz.
        for (var skipped = bucket.Second + 1; skipped < second; skipped++)
        {
            rows = rows.Add(Close(new(skipped, bucket.Snapshot)));
        }
        return new(rows, new(second, snapshot));
    }

    public static RecorderState Append(RecorderState recorder, TrainerSample sample)
    {
        if (recorder.Bucket is not { } bucket) return recorder;
        if (sample.Power is { } power)
        {
            bucket = bucket with { PowerSum = bucket.PowerSum + power, PowerCount = bucket.PowerCount + 1 };
        }
        if (sample.Cadence is { } cadence)
        {
            bucket = bucket with { CadenceSum = bucket.CadenceSum + cadence, CadenceCount = bucket.CadenceCount + 1 };
        }
        if (sample.HeartRate is { } heartRate)
        {
            bucket = bucket with { HeartRateSum = bucket.HeartRateSum + heartRate, HeartRateCount = bucket.HeartRateCount + 1 };
        }
        return recorder with { Bucket = bucket };
    }

    public static RecorderState RemapSegmentIndexes(RecorderState recorder, Func<int, int> remap)
    {
        int? Move(int? index) => index is { } i ? remap(i) : null;
        return new(
            recorder.Rows.ConvertAll(row => row with { SegmentIndex = Move(row.SegmentIndex) }),
            recorder.Bucket is { } bucket
                ? bucket with { Snapshot = bucket.Snapshot with { SegmentIndex = Move(bucket.Snapshot.SegmentIndex) } }
                : null);
    }

    // Closes the partial final second, if any time or data landed in it.
    public static RecorderState Complete(RecorderState recorder, double rideMs)
    {
        if (recorder.Bucket is not { } bucket) return recorder;
        var hasData = bucket.PowerCount + bucket.CadenceCount + bucket.HeartRateCount > 0;
        if (rideMs <= bucket.Second * 1000.0 && !hasData) return recorder with { Bucket = null };
        return new(recorder.Rows.Add(Close(bucket)), null);
    }

    public static ActivityStreams ToActivityStreams(IReadOnlyCollection<RecorderRow> rows) => new(
        [.. rows.Select(row => row.T)],
        [.. rows.Select(row => !row.Paused)],
        [.. rows.Select(row => row.Power)],
        [.. rows.Select(row => row.HeartRate)],
        [.. rows.Select(row => row.Cadence)]);

    private static RecorderRow Close(RecorderBucket bucket) => new()
    {
        T = bucket.Second,
        TargetWatts = bucket.Snapshot.TargetWatts,
        Power = Mean(bucket.PowerSum, bucket.PowerCount),
        Cadence = Mean(bucket.CadenceSum, bucket.CadenceCount),
        HeartRate = Mean(bucket.HeartRateSum, bucket.HeartRateCount),
        SegmentIndex = bucket.Snapshot.SegmentIndex,
        ErgEnabled = bucket.Snapshot.ErgEnabled,
        Paused = bucket.Snapshot.Paused,
    };

    private static int? Mean(double sum, int count) => count == 0 ? null : (int)JsMath.Round(sum / count);
}
