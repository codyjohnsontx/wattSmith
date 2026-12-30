using System.Collections.Immutable;
using WattSmith.Core.Ride;
using WattSmith.Core.Timing;
using WattSmith.Core.Trainers;
using WattSmith.Core.Workouts;

namespace WattSmith.Core.Tests;

internal sealed record TargetWrite(double AtMs, int Watts, Task<TargetPowerResult> Result);

// Wires a SimulatedTrainer to the reducer the way the ride screen will, on a
// ManualClock so whole rides run instantly.
internal sealed class RideHarness
{
    private const double TickMs = 250;

    public RideHarness(
        Workout workout,
        double ftp,
        Func<RideSegment, RideSegment>? mapSegment = null,
        SimulatedTrainerOptions? trainerOptions = null)
    {
        Trainer = new(Clock, (trainerOptions ?? new()) with { RiderFtp = ftp });
        State = RideReducer.Create([.. Timeline.Build(workout, ftp).Select(mapSegment ?? (segment => segment))], ftp);
        Trainer.SampleReceived += (_, e) => Dispatch(new SampleEvent(e.TimestampMs, e.Sample));
        Trainer.StatusChanged += (_, status) => Dispatch(new TrainerStatusEvent(Clock.NowMs, status));
    }

    public ManualClock Clock { get; } = new();

    public SimulatedTrainer Trainer { get; }

    public RideState State { get; private set; }

    public List<TargetWrite> Writes { get; } = [];

    // Every ERG mode change sent to the trainer.
    public List<bool> ErgModes { get; } = [];

    public async Task StartAsync()
    {
        await Trainer.ConnectAsync();
        Command(RideCommand.Start);
        ScheduleTick();
    }

    public void Command(RideCommand command) => Dispatch(new CommandEvent(Clock.NowMs, command));

    public void Advance(double ms) => Clock.Advance(ms);

    public void Dispatch(RideEvent rideEvent)
    {
        State = RideReducer.Reduce(State, rideEvent);
        foreach (var command in State.TrainerCommands)
        {
            switch (command)
            {
                case SetTargetPowerCommand target:
                    Writes.Add(new(Clock.NowMs, target.Watts, Trainer.SetTargetPowerAsync(target.Watts)));
                    break;
                case SetErgModeCommand mode:
                    ErgModes.Add(mode.Enabled);
                    _ = Trainer.SetErgEnabledAsync(mode.Enabled);
                    break;
            }
        }
    }

    private void ScheduleTick() => Clock.SetTimeout(
        () =>
        {
            Dispatch(new TickEvent(Clock.NowMs));
            ScheduleTick();
        },
        TickMs);
}
