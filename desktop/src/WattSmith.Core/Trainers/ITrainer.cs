using WattSmith.Core.Ride;

namespace WattSmith.Core.Trainers;

// The contract every trainer implements. The engine never sees it: a driver forwards
// trainer events into RideReducer and RideState.TrainerCommands back into these
// methods.
public interface ITrainer
{
    TrainerStatus Status { get; }

    TrainerCapabilities Capabilities { get; }

    event EventHandler<TimedTrainerSample>? SampleReceived;

    event EventHandler<TrainerStatus>? StatusChanged;

    // Raised with the reason when the link is gone and nothing will bring it back
    // by itself.
    event EventHandler<string>? Disconnected;

    Task ConnectAsync();

    Task DisconnectAsync();

    Task<TargetPowerResult> SetTargetPowerAsync(int watts);

    Task SetErgEnabledAsync(bool enabled);
}

// TimestampMs is on the scale of the trainer's IClock.
public sealed record TimedTrainerSample(TrainerSample Sample, double TimestampMs);

public sealed record PowerRange(int MinWatts, int MaxWatts, int IncrementWatts)
{
    // The nearest target the trainer reports it can hold.
    public int Clamp(double watts)
    {
        var step = Math.Max(1, IncrementWatts);
        var stepped = MinWatts + JsMath.Round((watts - MinWatts) / step) * step;
        return (int)Math.Min(MaxWatts, Math.Max(MinWatts, stepped));
    }
}

// A null PowerRange means the trainer does not report one.
public sealed record TrainerCapabilities(
    bool Power,
    bool Cadence,
    bool HeartRate,
    bool TargetPower,
    PowerRange? PowerRange);

public enum TargetPowerRejection
{
    NotConnected,
    NotSupported,
    InvalidParameter,
    OperationFailed,
    ControlNotPermitted,
}

public abstract record TargetPowerResult
{
    private TargetPowerResult()
    {
    }

    public sealed record Applied(int Watts, bool Clamped) : TargetPowerResult;

    // A newer target replaced this one before it was written.
    public sealed record Superseded : TargetPowerResult;

    // The trainer did not answer in time; the next write may proceed.
    public sealed record TimedOut : TargetPowerResult;

    public sealed record Rejected(TargetPowerRejection Reason) : TargetPowerResult;
}
