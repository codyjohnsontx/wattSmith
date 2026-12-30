using System.Collections.Immutable;
using WattSmith.Core.Workouts;

namespace WattSmith.Core.Ride;

public enum RideStatus
{
    Idle,
    Ready,
    Riding,
    Paused,
    Finished,
    Aborted,
}

public enum PauseReason
{
    Manual,
    Trainer,
    AutoPause,
}

public enum LapReason
{
    Skip,
    Back,
}

// A flattened segment at its place in the ride. Its ErgEnabled is false for free
// ride: the engine sends no target while inside one.
public sealed record RideSegment : FlattenedSegment
{
    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public RideSegment(FlattenedSegment segment, int index)
        : base(segment) => Index = index;

    public int Index { get; init; }

    // True for a segment the rider added mid-ride with "extend".
    public bool Synthetic { get; init; }
}

// A tick came later than EngineOptions.MaxTickGapMs after the one before it.
public sealed record ClockGap(double AtRideMs, double GapMs);

public sealed record RideLap(LapReason Reason, double AtRideMs, double FromElapsedMs, double ToElapsedMs);

public sealed record PowerPoint(double AtRideMs, double Watts);

public sealed record SegmentStats(int SampleCount, double PowerSum, double TargetSum);

// The last target written since the start, a resume or a reconnect. Null fields mean
// the next target goes out at once.
public sealed record ErgState(int? LastSentWatts = null, double? LastSentAtMs = null)
{
    // The latest segment that target was right for, written or not; only the pacing options read it.
    public int? LastSentSegmentIndex { get; init; }
}

// Immutable: RideReducer.Reduce returns the next state.
public sealed record RideState
{
    public RideStatus Status { get; init; } = RideStatus.Idle;
    public required EngineOptions Options { get; init; }

    // The executed timeline: starts as the workout and grows with "extend".
    public required ImmutableList<RideSegment> Timeline { get; init; }
    public required double Ftp { get; init; }
    public int FtpBiasPercent { get; init; } = 100;

    // The rider's ERG preference for the whole ride.
    public bool ErgEnabled { get; init; } = true;

    // The mode last commanded to the trainer: off inside free-ride segments even when
    // the rider's preference is on. Assumed on until first commanded.
    public bool TrainerErgMode { get; init; } = true;
    public TrainerStatus TrainerStatus { get; init; } = TrainerStatus.Disconnected;
    public PauseReason? PauseReason { get; init; }

    // Workout position; advances only while riding.
    public double ElapsedMs { get; init; }

    // Ride clock since start; advances while riding or paused.
    public double RideMs { get; init; }
    public double? LastTickMs { get; init; }
    public double? ZeroCadenceSinceMs { get; init; }
    public ImmutableList<PowerPoint> RecentPower { get; init; } = [];
    public ImmutableSortedDictionary<int, SegmentStats> SegmentStats { get; init; } =
        ImmutableSortedDictionary<int, SegmentStats>.Empty;
    public RecorderState Recorder { get; init; } = RecorderState.Empty;
    public ErgState Erg { get; init; } = new();
    public ImmutableList<ClockGap> Warnings { get; init; } = [];
    public ImmutableList<RideLap> Laps { get; init; } = [];

    // Commands produced by the most recent event only.
    public ImmutableList<TrainerCommand> TrainerCommands { get; init; } = [];
}
