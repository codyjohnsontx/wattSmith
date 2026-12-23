using System.Buffers.Binary;
using System.Text;
using WattSmith.Core.Timing;
using WattSmith.Ftms.Codec;
using WattSmith.Ftms.Gatt;

namespace WattSmith.Ftms;

public sealed record FakeFtmsOptions
{
    public string Name { get; set; } = "KICKR CORE FAKE";
    public double CadenceRpm { get; set; } = 90;
    public double NotifyIntervalMs { get; set; } = 1000;
    public double ResponseDelayMs { get; set; } = 50;
    public double ConnectDelayMs { get; set; } = 100;
    public double ErgTimeConstantMs { get; set; } = 1500;
    public double FreeRideWatts { get; set; } = 120;
    public SupportedPowerRange PowerRange { get; set; } = new(0, 2000, 1);
    // Refuse Set Target Power with "operation failed" while cadence is 0, as a
    // KICKR CORE 2 does with a stopped flywheel.
    public bool RejectTargetsWhenStopped { get; set; } = true;
    public bool WithFtms { get; set; } = true;
    // Cadence is an optional field of Indoor Bike Data.
    public bool WithCadence { get; set; } = true;
    public bool WithWahooCharacteristic { get; set; } = true;
}

// A software FTMS trainer behind the Bluetooth interface: it speaks the same
// bytes a KICKR CORE does (Indoor Bike Data, Cycling Power Measurement, Control
// Point indications, Fitness Machine Status). Tests drive the trainer layer with
// it, and the app can use it to show its screens without hardware. It is not a
// physiology model. Time comes from the injected clock; events are raised on
// the thread that advances it.
public sealed class FakeFtmsDevice : IBluetoothDevice
{
    private readonly FakeService[] services;
    private readonly FakeCharacteristic indoorBikeData;
    private readonly FakeCharacteristic controlPoint;
    private readonly FakeCharacteristic machineStatus;
    private readonly FakeCharacteristic powerMeasurement;

    // FTMS 4.16.3: a write while a procedure is in progress fails at the ATT
    // layer with "Procedure Already In Progress". Bumped per link so a response
    // timer from a dropped link cannot clear a newer procedure.
    private bool procedureInProgress;
    private int procedureGeneration;

    private double power;
    private int crankRevolutions;
    private int crankEventTime1024;
    private double crankFraction;
    private long? timer;
    private Task? pendingConnect;
    // Bumped per link, so a timer from a dropped link cannot drive a newer one.
    private int linkGeneration;

    public FakeFtmsDevice(IClock clock, FakeFtmsOptions? options = null)
    {
        Clock = clock;
        Options = options is null ? new FakeFtmsOptions() : options with { };
        CadenceRpm = Options.CadenceRpm;

        var readOnly = new CharacteristicProperties(Read: true, false, false, false, false);
        var notify = new CharacteristicProperties(false, false, false, Notify: true, false);
        var range = Options.PowerRange;
        indoorBikeData = new FakeCharacteristic(Characteristics.IndoorBikeData, notify, this);
        machineStatus = new FakeCharacteristic(Characteristics.FitnessMachineStatus, notify, this);
        controlPoint = new FakeCharacteristic(
            Characteristics.FitnessMachineControlPoint,
            new CharacteristicProperties(false, Write: true, false, false, Indicate: true),
            this,
            onWrite: HandleControlWrite);
        powerMeasurement = new FakeCharacteristic(Characteristics.CyclingPowerMeasurement, notify, this);

        var ftms = new FakeService(Services.FitnessMachine,
        [
            // Cadence (bit 1) and power measurement (bit 14); power target (bit 3)
            // and indoor bike simulation (bit 13).
            new FakeCharacteristic(Characteristics.FitnessMachineFeature, readOnly, this,
                onRead: () => [(byte)(Options.WithCadence ? 0x02 : 0), 0x40, 0, 0, 0x08, 0x20, 0, 0]),
            indoorBikeData,
            new FakeCharacteristic(Characteristics.SupportedPowerRange, readOnly, this,
                onRead: () => [.. Le16(range.MinWatts), .. Le16(range.MaxWatts), .. Le16(range.IncrementWatts)]),
            controlPoint,
            machineStatus,
        ]);
        List<FakeCharacteristic> cyclingPower =
        [
            powerMeasurement,
            // Wheel and crank revolution data supported.
            new FakeCharacteristic(Characteristics.CyclingPowerFeature, readOnly, this, onRead: () => [0x0C, 0, 0, 0]),
        ];
        if (Options.WithWahooCharacteristic)
        {
            cyclingPower.Add(new FakeCharacteristic(
                Characteristics.WahooTrainer,
                new CharacteristicProperties(false, Write: true, false, Notify: true, false),
                this,
                onWrite: Writes.Add));
        }
        var cps = new FakeService(Services.CyclingPower, [.. cyclingPower]);
        var info = new FakeService(Services.DeviceInformation,
        [
            new FakeCharacteristic(Characteristics.ManufacturerName, readOnly, this,
                onRead: () => Encoding.UTF8.GetBytes("Wattsmith")),
            new FakeCharacteristic(Characteristics.FirmwareRevision, readOnly, this,
                onRead: () => Encoding.UTF8.GetBytes("fake-1.0")),
        ]);
        services = Options.WithFtms ? [ftms, cps, info] : [cps, info];
    }

    public event EventHandler? Disconnected;

    public IClock Clock { get; }

    public FakeFtmsOptions Options { get; }

    public string Id => "fake-ftms-trainer";

    public string? Name => Options.Name;

    public bool IsConnected { get; private set; }

    public bool PoweredOn { get; private set; } = true;

    // Stops notifications while staying connected (the "connected but silent" case).
    public bool Silent { get; set; }

    // Stops only Indoor Bike Data; Cycling Power keeps flowing.
    public bool SilentIndoorBikeData { get; set; }

    // Another app already controls the trainer: Request Control answers
    // "control not permitted".
    public bool ControlHeldElsewhere { get; set; }

    public double CadenceRpm { get; set; }

    public int? TargetWatts { get; private set; }

    public bool ErgMode { get; private set; }

    public bool HasControl { get; set; }

    // Accepted writes to the control point and the Wahoo characteristic, oldest first.
    public List<byte[]> Writes { get; } = [];

    // Control point writes refused because a procedure was still in progress.
    public List<byte[]> RejectedWrites { get; } = [];

    // An established link is left as it is, and a call while an attempt is
    // pending shares that attempt. Cancelling before the attempt completes
    // abandons it.
    public Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);
        if (IsConnected) return Task.CompletedTask;
        if (pendingConnect is not null) return pendingConnect;

        var connected = new TaskCompletionSource();
        CancellationTokenRegistration registration = default;
        // Clears the pending attempt only if it is still this one.
        void Release()
        {
            if (pendingConnect == connected.Task) pendingConnect = null;
        }
        var handle = Clock.SetTimeout(() =>
        {
            registration.Dispose();
            Release();
            if (!PoweredOn)
            {
                connected.TrySetException(new GattException(GattError.ConnectFailed, "Connection attempt failed."));
                return;
            }
            IsConnected = true;
            HasControl = false;
            linkGeneration += 1;
            ScheduleNotify();
            connected.TrySetResult();
        }, Options.ConnectDelayMs);
        // Published before Register, which runs the callback at once when the
        // token was cancelled in the meantime.
        pendingConnect = connected.Task;
        registration = cancellationToken.Register(() =>
        {
            Clock.ClearTimeout(handle);
            Release();
            connected.TrySetCanceled(cancellationToken);
        });
        return connected.Task;
    }

    public void Disconnect()
    {
        if (!IsConnected) return;
        IsConnected = false;
        OnDisconnected();
    }

    public Task<IGattService> GetPrimaryServiceAsync(Guid uuid, CancellationToken cancellationToken = default) =>
        FakeTask.Run<IGattService>(() =>
        {
            AssertConnected();
            return services.FirstOrDefault(s => s.Uuid == uuid)
                ?? throw new GattException(GattError.NotFound, $"No service {uuid}");
        });

    public Task<IReadOnlyList<IGattService>> GetPrimaryServicesAsync(CancellationToken cancellationToken = default) =>
        FakeTask.Run<IReadOnlyList<IGattService>>(() =>
        {
            AssertConnected();
            return services;
        });

    // The trainer loses power: the link drops and connects fail until PowerOn().
    public void PowerOff()
    {
        PoweredOn = false;
        Disconnect();
    }

    public void PowerOn() => PoweredOn = true;

    // Another app takes control (Fitness Machine Status 0xFF).
    public void TakeControlAway()
    {
        HasControl = false;
        machineStatus.Push([0xFF]);
    }

    internal void AssertConnected()
    {
        if (!IsConnected) throw new GattException(GattError.Disconnected, "GATT server is disconnected.");
    }

    // FreeRideWatts is the power at the configured cadence. A fake that starts
    // stopped scales from 90 rpm instead, so a later cadence gives finite power.
    private double FreeRideReferenceCadenceRpm => Options.CadenceRpm > 0 ? Options.CadenceRpm : 90;

    private static byte[] Le16(int value) => [(byte)(value & 0xFF), (byte)((value >> 8) & 0xFF)];

    private void OnDisconnected()
    {
        linkGeneration += 1;
        procedureInProgress = false;
        procedureGeneration += 1;
        if (timer is { } handle) Clock.ClearTimeout(handle);
        timer = null;
        foreach (var service in services)
        {
            foreach (var characteristic in service.Characteristics) characteristic.Notifying = false;
        }
        HasControl = false;
        Disconnected?.Invoke(this, EventArgs.Empty);
    }

    private void ScheduleNotify()
    {
        var link = linkGeneration;
        timer = Clock.SetTimeout(() =>
        {
            timer = null;
            if (!IsConnected || link != linkGeneration) return;
            Step(Options.NotifyIntervalMs);
            // A notification handler may have dropped or replaced the link.
            if (IsConnected && link == linkGeneration) ScheduleNotify();
        }, Options.NotifyIntervalMs);
    }

    private void Step(double ms)
    {
        var goal = CadenceRpm <= 0
            ? 0
            : ErgMode && TargetWatts is { } target
                ? target
                : Options.FreeRideWatts * Math.Pow(CadenceRpm / FreeRideReferenceCadenceRpm, 2);
        power += (goal - power) * (1 - Math.Exp(-ms / Options.ErgTimeConstantMs));

        if (CadenceRpm > 0)
        {
            crankFraction += CadenceRpm / 60 * (ms / 1000);
            var whole = (int)Math.Floor(crankFraction);
            if (whole > 0)
            {
                crankFraction -= whole;
                crankRevolutions = (crankRevolutions + whole) & 0xFFFF;
                crankEventTime1024 = (crankEventTime1024 + (int)JsMath.Round(whole * 60 * 1024 / CadenceRpm)) & 0xFFFF;
            }
        }
        if (Silent) return;

        var watts = (int)JsMath.Round(power);
        var speed = (int)JsMath.Round(CadenceRpm / 90 * 3000);
        // Flags 0x0044: speed (bit 0 clear), instantaneous cadence, instantaneous
        // power. Without cadence, bit 2 is clear and the field is left out.
        if (!SilentIndoorBikeData)
        {
            indoorBikeData.Push(Options.WithCadence
                ? [0x44, 0x00, .. Le16(speed), .. Le16((int)JsMath.Round(CadenceRpm * 2)), .. Le16(watts)]
                : [0x40, 0x00, .. Le16(speed), .. Le16(watts)]);
        }
        // Flags 0x0020: crank revolution data.
        powerMeasurement.Push([0x20, 0x00, .. Le16(watts), .. Le16(crankRevolutions), .. Le16(crankEventTime1024)]);
    }

    private void Respond(byte opCode, byte result)
    {
        var generation = procedureGeneration;
        Clock.SetTimeout(() =>
        {
            if (generation != procedureGeneration) return;
            procedureInProgress = false;
            controlPoint.Push([ControlOpCode.ResponseCode, opCode, result]);
        }, Options.ResponseDelayMs);
    }

    private void HandleControlWrite(byte[] bytes)
    {
        if (procedureInProgress)
        {
            RejectedWrites.Add(bytes);
            throw new GattException(GattError.ProcedureInProgress, "Procedure Already In Progress");
        }
        procedureInProgress = true;
        Writes.Add(bytes);
        var opCode = bytes.Length > 0 ? bytes[0] : (byte)0xFF;
        if (opCode == ControlOpCode.RequestControl)
        {
            HasControl = !ControlHeldElsewhere;
            Respond(opCode, ControlHeldElsewhere ? ControlResultCode.ControlNotPermitted : ControlResultCode.Success);
            return;
        }
        if (!HasControl)
        {
            Respond(opCode, ControlResultCode.ControlNotPermitted);
            return;
        }
        switch (opCode)
        {
            case ControlOpCode.StartOrResume:
            case ControlOpCode.Reset:
                Respond(opCode, ControlResultCode.Success);
                return;
            case ControlOpCode.SetTargetPower:
                if (bytes.Length != 3)
                {
                    Respond(opCode, ControlResultCode.InvalidParameter);
                    return;
                }
                int watts = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(1));
                if (watts < Options.PowerRange.MinWatts || watts > Options.PowerRange.MaxWatts)
                {
                    Respond(opCode, ControlResultCode.InvalidParameter);
                    return;
                }
                if (Options.RejectTargetsWhenStopped && CadenceRpm <= 0)
                {
                    Respond(opCode, ControlResultCode.OperationFailed);
                    return;
                }
                TargetWatts = watts;
                ErgMode = true;
                Respond(opCode, ControlResultCode.Success);
                machineStatus.Push([0x08, .. Le16(watts)]);
                return;
            case ControlOpCode.SetIndoorBikeSimulation:
                ErgMode = false;
                Respond(opCode, ControlResultCode.Success);
                return;
            default:
                Respond(opCode, ControlResultCode.OpCodeNotSupported);
                return;
        }
    }

    private sealed class FakeService(Guid serviceUuid, FakeCharacteristic[] characteristics) : IGattService
    {
        public Guid Uuid { get; } = serviceUuid;

        public IReadOnlyList<FakeCharacteristic> Characteristics { get; } = characteristics;

        public Task<IGattCharacteristic> GetCharacteristicAsync(Guid uuid, CancellationToken cancellationToken = default) =>
            FakeTask.Run<IGattCharacteristic>(() => Characteristics.FirstOrDefault(c => c.Uuid == uuid)
                ?? throw new GattException(GattError.NotFound, $"No characteristic {uuid}"));

        public Task<IReadOnlyList<IGattCharacteristic>> GetCharacteristicsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<IGattCharacteristic>>(Characteristics);
    }

    private sealed class FakeCharacteristic(
        Guid uuid,
        CharacteristicProperties properties,
        FakeFtmsDevice device,
        Func<byte[]>? onRead = null,
        Action<byte[]>? onWrite = null) : IGattCharacteristic
    {
        public event EventHandler<GattValueChangedEventArgs>? ValueChanged;

        public Guid Uuid { get; } = uuid;

        public CharacteristicProperties Properties { get; } = properties;

        public bool Notifying { get; set; }

        public Task<byte[]> ReadAsync(CancellationToken cancellationToken = default) =>
            FakeTask.Run(() =>
            {
                device.AssertConnected();
                return onRead?.Invoke() ?? [];
            });

        public Task WriteWithResponseAsync(ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default) =>
            FakeTask.Run(() =>
            {
                device.AssertConnected();
                if (Properties.Indicate && !Notifying)
                {
                    throw new GattException(GattError.NotSubscribed,
                        "Client Characteristic Configuration Descriptor Improperly Configured");
                }
                onWrite?.Invoke(value.ToArray());
                return true;
            });

        public Task StartNotificationsAsync(CancellationToken cancellationToken = default) =>
            FakeTask.Run(() =>
            {
                device.AssertConnected();
                Notifying = true;
                return true;
            });

        public Task StopNotificationsAsync(CancellationToken cancellationToken = default)
        {
            Notifying = false;
            return Task.CompletedTask;
        }

        public void Push(byte[] value)
        {
            if (!Notifying || !device.IsConnected) return;
            ValueChanged?.Invoke(this, new GattValueChangedEventArgs(value));
        }
    }

    // Completed tasks, so a fake operation finishes before the caller's next line;
    // a throw becomes a faulted task, as it would from a real adapter.
    private static class FakeTask
    {
        public static Task<T> Run<T>(Func<T> operation)
        {
            try
            {
                return Task.FromResult(operation());
            }
            catch (Exception error)
            {
                return Task.FromException<T>(error);
            }
        }
    }
}
