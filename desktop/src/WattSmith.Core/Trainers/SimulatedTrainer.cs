using WattSmith.Core.Ride;
using WattSmith.Core.Timing;

namespace WattSmith.Core.Trainers;

public sealed record SimulatedTrainerOptions
{
    public uint Seed { get; init; } = 1;
    public double RiderFtp { get; init; } = 250;
    public double CadenceSetpoint { get; init; } = 88;
    public double RestHeartRate { get; init; } = 60;
    public double MaxHeartRate { get; init; } = 185;
    public double HeartRateTimeConstantS { get; init; } = 30;
    public double ErgTimeConstantS { get; init; } = 2;

    // Uniform power noise as a fraction of power.
    public double PowerNoise { get; init; } = 0.03;

    // Overshoot on a step increase, as a fraction of the step, capped.
    public double OvershootFraction { get; init; } = 0.1;
    public double MaxOvershootWatts { get; init; } = 15;

    // Power at the cadence set point with ERG off.
    public double FreeRideWatts { get; init; } = 150;
    public PowerRange PowerRange { get; init; } = new(0, 2000, 1);
    public double SampleIntervalMs { get; init; } = 1000;
    public double ControlTimeoutMs { get; init; } = 1000;
}

// A deterministic software trainer: time comes from the injected clock and noise
// from a seeded generator, so a ride can be repeated exactly. It is a model of a
// rider in ERG mode, not of any real trainer. Events are raised on the thread that
// drives the clock.
public sealed class SimulatedTrainer : ITrainer
{
    private const double OvershootPeakS = 3;

    private readonly SimulatedTrainerOptions options;
    private readonly IClock clock;
    private uint randomState;

    private double connectedAtMs;
    private long? sampleTimer;
    private long? reconnectTimer;

    // Rider and flywheel model.
    private double cadence;
    private double cadenceSetpoint;
    private double basePower;
    private double overshootWatts;
    private double secondsSinceStep = double.PositiveInfinity;
    private double heartRate;
    private bool ergEnabled = true;

    // Control point: one outstanding write, newest queued write wins.
    private bool writeInFlight;
    private QueuedWrite? queuedWrite;

    // Bumped on every link loss; responses from an older link are dropped.
    private int linkGeneration;

    // Failure injection.
    private double? dropAtMs;
    private double? dropDownForMs;
    private double responseDelayMs;
    private int? rejectAboveWatts;

    public SimulatedTrainer(IClock clock, SimulatedTrainerOptions? options = null)
    {
        this.clock = clock;
        this.options = options ?? new();
        randomState = this.options.Seed;
        cadence = cadenceSetpoint = this.options.CadenceSetpoint;
        heartRate = this.options.RestHeartRate;
        Capabilities = new(Power: true, Cadence: true, HeartRate: true, TargetPower: true, this.options.PowerRange);
    }

    public event EventHandler<TimedTrainerSample>? SampleReceived;

    public event EventHandler<TrainerStatus>? StatusChanged;

    public event EventHandler<string>? Disconnected;

    public TrainerStatus Status { get; private set; } = TrainerStatus.Disconnected;

    public TrainerCapabilities Capabilities { get; private set; }

    // The target the trainer holds, or null before the first one.
    public int? TargetWatts { get; private set; }

    // Connecting while connected does nothing, and connecting during an automatic
    // reconnect takes over from it instead of racing it.
    public Task ConnectAsync()
    {
        if (Status == TrainerStatus.Connected) return Task.CompletedTask;
        ClearTimer(ref reconnectTimer);
        SetStatus(TrainerStatus.Connecting);
        // A status handler may have disconnected.
        if (Status == TrainerStatus.Connecting) Establish();
        return Task.CompletedTask;
    }

    public Task DisconnectAsync()
    {
        ClearTimer(ref sampleTimer);
        ClearTimer(ref reconnectTimer);
        LoseLink();
        SetStatus(TrainerStatus.Disconnected);
        Disconnected?.Invoke(this, "requested");
        return Task.CompletedTask;
    }

    public Task SetErgEnabledAsync(bool enabled)
    {
        ergEnabled = enabled;
        return Task.CompletedTask;
    }

    public Task<TargetPowerResult> SetTargetPowerAsync(int watts)
    {
        // Continuations run later, so none can call back in while a write settles.
        var completion = new TaskCompletionSource<TargetPowerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Status != TrainerStatus.Connected)
        {
            completion.SetResult(new TargetPowerResult.Rejected(TargetPowerRejection.NotConnected));
        }
        else if (writeInFlight)
        {
            queuedWrite?.Completion.SetResult(new TargetPowerResult.Superseded());
            queuedWrite = new(watts, completion);
        }
        else
        {
            Write(watts, completion);
        }
        return completion.Task;
    }

    // Rider behavior: 0 stops pedaling.
    public void SetCadence(double rpm)
    {
        cadenceSetpoint = rpm;
        if (rpm == 0) cadence = 0;
    }

    // Drops the link `seconds` after connecting. With downForMs the trainer
    // reconnects by itself; without it the link stays down.
    public void DropConnectionAt(double seconds, double? downForMs = null)
    {
        dropAtMs = seconds * 1000;
        dropDownForMs = downForMs;
    }

    public void DelayControlResponse(double ms) => responseDelayMs = ms;

    // The control point answers "invalid parameter" above `watts`, and the reported
    // power range shrinks to match.
    public void RejectTargetsAbove(int watts)
    {
        rejectAboveWatts = watts;
        var range = options.PowerRange;
        Capabilities = Capabilities with { PowerRange = range with { MaxWatts = Math.Min(range.MaxWatts, watts) } };
    }

    public void OmitCadence() => Capabilities = Capabilities with { Cadence = false };

    public void OmitHeartRate() => Capabilities = Capabilities with { HeartRate = false };

    private void SetStatus(TrainerStatus status)
    {
        if (status == Status) return;
        Status = status;
        StatusChanged?.Invoke(this, status);
    }

    private void ClearTimer(ref long? timer)
    {
        if (timer is { } handle) clock.ClearTimeout(handle);
        timer = null;
    }

    private void Establish()
    {
        connectedAtMs = clock.NowMs;
        SetStatus(TrainerStatus.Connected);
        ScheduleSample();
    }

    // At most one sample loop runs at a time, and none once a handler has disconnected.
    private void ScheduleSample()
    {
        if (Status == TrainerStatus.Connected) sampleTimer ??= clock.SetTimeout(Step, options.SampleIntervalMs);
    }

    private void Step()
    {
        sampleTimer = null;
        if (dropAtMs is { } dropAt && clock.NowMs - connectedAtMs >= dropAt)
        {
            Drop();
            return;
        }

        UpdateModel(options.SampleIntervalMs / 1000);
        var sample = new TrainerSample(
            SampleSource.Simulator,
            Power: JsMath.Round(CurrentPower()),
            Cadence: Capabilities.Cadence ? JsMath.Round(cadence) : null,
            HeartRate: Capabilities.HeartRate ? JsMath.Round(heartRate) : null);
        SampleReceived?.Invoke(this, new(sample, clock.NowMs));
        ScheduleSample();
    }

    private void LoseLink()
    {
        linkGeneration++;
        writeInFlight = false;
        queuedWrite?.Completion.SetResult(new TargetPowerResult.Rejected(TargetPowerRejection.NotConnected));
        queuedWrite = null;
    }

    private void Drop()
    {
        dropAtMs = null;
        LoseLink();
        if (dropDownForMs is not { } downForMs)
        {
            SetStatus(TrainerStatus.Disconnected);
            Disconnected?.Invoke(this, "link lost");
            return;
        }

        SetStatus(TrainerStatus.Reconnecting);
        if (Status != TrainerStatus.Reconnecting) return;
        reconnectTimer = clock.SetTimeout(
            () =>
            {
                reconnectTimer = null;
                Establish();
            },
            downForMs);
    }

    private double CurrentPower()
    {
        if (cadence <= 0) return 0;
        var noise = 1 + (NextRandom() * 2 - 1) * options.PowerNoise;
        // A bump that peaks OvershootPeakS after a step increase, then fades.
        var s = secondsSinceStep / OvershootPeakS;
        var bump = double.IsFinite(s) ? overshootWatts * s * Math.Exp(1 - s) : 0;
        return Math.Max(0, (basePower + bump) * noise);
    }

    private void UpdateModel(double dt)
    {
        if (cadenceSetpoint > 0)
        {
            var drift = (NextRandom() * 2 - 1) * 1.5;
            cadence += (cadenceSetpoint - cadence) * 0.2 + drift;
        }
        else
        {
            cadence = 0;
        }

        var goal = ergEnabled && TargetWatts is { } target
            ? target
            : options.FreeRideWatts * Math.Pow(cadence / options.CadenceSetpoint, 2);
        basePower += (goal - basePower) * (1 - Math.Exp(-dt / options.ErgTimeConstantS));
        secondsSinceStep += dt;

        var power = cadence > 0 ? basePower : 0;
        var intensity = Math.Clamp(power / options.RiderFtp, 0, 1.2);
        var heartRateGoal = Math.Min(
            options.MaxHeartRate,
            options.RestHeartRate + (options.MaxHeartRate - options.RestHeartRate) * Math.Pow(intensity, 0.9));
        heartRate += (heartRateGoal - heartRate) * (1 - Math.Exp(-dt / options.HeartRateTimeConstantS));
    }

    private void ApplyTarget(int watts)
    {
        var step = watts - (TargetWatts ?? basePower);
        if (step > 0)
        {
            overshootWatts = Math.Min(options.MaxOvershootWatts, step * options.OvershootFraction);
            secondsSinceStep = 0;
        }
        TargetWatts = watts;
    }

    // Models the FTMS control point: the response arrives after the injected delay; a
    // missing response times out; "invalid parameter" triggers one retry clamped to
    // the reported power range.
    private void Write(int watts, TaskCompletionSource<TargetPowerResult> completion, bool isRetry = false)
    {
        writeInFlight = true;
        var generation = linkGeneration;
        var settled = false;
        long timeout = 0;
        timeout = clock.SetTimeout(() => Settle(new TargetPowerResult.TimedOut()), options.ControlTimeoutMs);

        if (responseDelayMs <= 0) Respond();
        else clock.SetTimeout(Respond, responseDelayMs);

        void Settle(TargetPowerResult result)
        {
            if (settled) return;
            settled = true;
            clock.ClearTimeout(timeout);
            completion.SetResult(result);
            if (generation != linkGeneration) return;
            writeInFlight = false;
            var queued = queuedWrite;
            queuedWrite = null;
            if (queued is not null && Status == TrainerStatus.Connected) Write(queued.Watts, queued.Completion);
        }

        void Respond()
        {
            if (Status != TrainerStatus.Connected || generation != linkGeneration)
            {
                Settle(new TargetPowerResult.Rejected(TargetPowerRejection.NotConnected));
                return;
            }
            if (watts > rejectAboveWatts)
            {
                var clamped = Capabilities.PowerRange?.Clamp(watts) ?? watts;
                if (isRetry || settled || clamped == watts)
                {
                    Settle(new TargetPowerResult.Rejected(TargetPowerRejection.InvalidParameter));
                    return;
                }
                clock.ClearTimeout(timeout);
                settled = true;
                Write(clamped, completion, isRetry: true);
                return;
            }
            // A late response still changes the trainer, like real hardware.
            ApplyTarget(watts);
            Settle(new TargetPowerResult.Applied(watts, Clamped: isRetry));
        }
    }

    // mulberry32: small, fast, and identical on every platform and in the original.
    private double NextRandom()
    {
        unchecked
        {
            randomState += 0x6d2b79f5;
            var t = randomState;
            t = (t ^ (t >> 15)) * (t | 1);
            t ^= t + (t ^ (t >> 7)) * (t | 61);
            return (t ^ (t >> 14)) / 4294967296.0;
        }
    }

    private sealed record QueuedWrite(int Watts, TaskCompletionSource<TargetPowerResult> Completion);
}
