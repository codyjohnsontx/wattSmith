namespace WattSmith.Core.Ride;

// What goes into the engine and what comes out. Time enters only through NowMs on
// events, so a ride is a replayable list of events.

public enum TrainerStatus
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
}

public enum RideCommand
{
    Start,
    Pause,
    Resume,
    Skip,
    Back,
    Stop,
    Extend,
    Discard,
}

public enum SampleSource
{
    Trainer,
    PowerMeter,
    HeartRateMonitor,
    Simulator,
}

// Null means the source did not report that value.
public sealed record TrainerSample(
    SampleSource Source,
    double? Power = null,
    double? Cadence = null,
    double? HeartRate = null);

// NowMs is on the monotonic scale of IClock; only differences matter.
public abstract record RideEvent(double NowMs);

public sealed record TickEvent(double NowMs) : RideEvent(NowMs);

public sealed record SampleEvent(double NowMs, TrainerSample Sample) : RideEvent(NowMs);

public sealed record CommandEvent(double NowMs, RideCommand Command) : RideEvent(NowMs);

public sealed record FtpBiasEvent(double NowMs, double Percent) : RideEvent(NowMs);

public sealed record ErgModeEvent(double NowMs, bool Enabled) : RideEvent(NowMs);

public sealed record TrainerStatusEvent(double NowMs, TrainerStatus Status) : RideEvent(NowMs);

// What the engine asks the trainer to do after an event. The driver reads
// RideState.TrainerCommands after every Reduce and carries them out in order.
public abstract record TrainerCommand;

public sealed record SetTargetPowerCommand(int Watts) : TrainerCommand;

public sealed record SetErgModeCommand(bool Enabled) : TrainerCommand;
