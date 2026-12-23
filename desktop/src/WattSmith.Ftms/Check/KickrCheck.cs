using System.Globalization;
using System.Text;
using WattSmith.Core.Timing;
using WattSmith.Ftms.Capture;
using WattSmith.Ftms.Codec;
using WattSmith.Ftms.Gatt;

namespace WattSmith.Ftms.Check;

// The one-button hardware check: a fixed script run against a trainer behind
// the Bluetooth interface. Scan, connect, list services, read the power range,
// take control, set 150 W and hold, set 250 W and hold, ask the rider to unplug
// the trainer for 10 s, reconnect without help and re-send 250 W. Every value
// the trainer sends is kept for a byte capture, and the result is a plain-text
// report. Timers and delays come from the injected clock. Events may be raised
// on the adapter's thread. Run it where awaits resume on one thread, such as
// the UI thread: its signals complete inline on the thread that sets them, so
// that tests on a manual clock stay deterministic, and each await then returns
// to the caller's context.
public sealed class KickrCheck
{
    private static readonly double[] ReconnectDelaysMs = [500, 1000, 2000, 4000, 5000];

    private readonly IBluetoothCentral central;
    private readonly IClock clock;
    private readonly Func<DateTimeOffset> wallClock;
    private readonly string userAgent;
    private readonly object gate = new();
    private readonly List<string> log = [];
    private readonly List<string> serviceLines = [];
    private readonly List<(double AtMs, int Watts, double? Cadence)> samples = [];
    private readonly List<(IGattCharacteristic Characteristic, EventHandler<GattValueChangedEventArgs> Handler)> subscriptions = [];
    private readonly CheckStep[] steps;

    private CaptureRecorder recorder;
    private double startedAtMs;
    private DateTimeOffset startedAt;
    private IBluetoothDevice? device;
    private DeviceInformation? deviceInformation;
    private SupportedPowerRange? powerRange;
    private IGattCharacteristic? controlPoint;
    private TaskCompletionSource<ControlPointResponse>? pendingResponse;
    private int pendingOpCode = -1;
    // Completed when the current link drops; replaced on every connect.
    private volatile TaskCompletionSource linkLost = NewSignal();
    private int? latestPower;
    private double? latestCadence;
    private bool ran;

    public KickrCheck(
        IBluetoothCentral central,
        IClock clock,
        KickrCheckOptions? options = null,
        string userAgent = "WattSmith desktop",
        Func<DateTimeOffset>? wallClock = null)
    {
        this.central = central;
        this.clock = clock;
        Options = options ?? new KickrCheckOptions();
        this.userAgent = userAgent;
        this.wallClock = wallClock ?? (() => DateTimeOffset.UtcNow);
        recorder = new CaptureRecorder(clock.NowMs);
        steps =
        [
            new("Scan"),
            new("Connect"),
            new("List services"),
            new("Read the power range"),
            new("Take control"),
            new($"Set {Options.FirstTargetWatts} W and hold"),
            new($"Set {Options.SecondTargetWatts} W and hold"),
            new("Unplug the trainer for 10 s"),
            new("Reconnect by itself"),
            new($"Re-send {Options.SecondTargetWatts} W"),
        ];
    }

    public event EventHandler<CheckStepEventArgs>? StepChanged;

    public event EventHandler<CheckLogEventArgs>? LogAdded;

    public event EventHandler<RiderPromptEventArgs>? PromptChanged;

    public event EventHandler<LiveReadingEventArgs>? LiveReading;

    public KickrCheckOptions Options { get; }

    public IReadOnlyList<CheckStep> Steps => steps;

    // The device under test, once the scan picked one.
    public IBluetoothDevice? Device => device;

    // Runs the script once. Never throws for a trainer problem: a failed step
    // ends the run, and the result says which step and why.
    public async Task<KickrCheckResult> RunAsync(CancellationToken cancellationToken = default)
    {
        if (ran) throw new InvalidOperationException("A KickrCheck runs once.");
        ran = true;
        startedAtMs = clock.NowMs;
        startedAt = wallClock();
        recorder = new CaptureRecorder(startedAtMs);
        Log($"KICKR check started. Show every nearby device: {(Options.ShowEveryDevice ? "on" : "off")}.");
        try
        {
            await RunStepsAsync(cancellationToken);
            Log("KICKR check finished.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            EndRun(CheckStatus.Skipped, "Stopped before this step finished.");
            Log("Stopped by the rider.");
        }
        catch (CheckFailedException error)
        {
            EndRun(CheckStatus.Failed, error.Message);
        }
        catch (GattException error)
        {
            EndRun(CheckStatus.Failed, $"Bluetooth error: {error.Message}");
        }
        catch (Exception error)
        {
            EndRun(CheckStatus.Failed, $"Unexpected error: {error.Message}");
            Log($"Unexpected error: {error}");
        }
        finally
        {
            await ReleaseAsync();
            Prompt(RiderPrompt.None, "");
        }
        return new KickrCheckResult(steps, BuildReport(), BuildCapture());
    }

    private async Task RunStepsAsync(CancellationToken ct)
    {
        await RunStep(0, () => ScanAsync(ct));
        await RunStep(1, () => ConnectAsync(ct));
        await RunStep(2, () => ListServicesAsync(ct));
        await RunStep(3, () => ReadPowerRangeAsync(ct));
        await RunStep(4, () => TakeControlAsync(ct));
        await RunStep(5, () => SetAndHoldAsync(Options.FirstTargetWatts, Options.HoldMs, ct));
        await RunStep(6, () => SetAndHoldAsync(Options.SecondTargetWatts, Options.HoldMs, ct));
        var droppedAt = 0.0;
        await RunStep(7, async () =>
        {
            var (status, detail, at) = await UnplugAsync(ct);
            droppedAt = at;
            return (status, detail);
        });
        await RunStep(8, () => ReconnectAsync(droppedAt, ct));
        await RunStep(9, () => SetAndHoldAsync(Options.SecondTargetWatts, Options.ReconnectHoldMs, ct));
    }

    private async Task RunStep(int index, Func<Task<(CheckStatus Status, string Detail)>> body)
    {
        var step = steps[index];
        SetStep(step, CheckStatus.Running, "");
        Log($"Step {index + 1}: {step.Title}.");
        var (status, detail) = await body();
        SetStep(step, status, detail);
        Log($"{step.Title}: {Describe(status)}. {detail}");
    }

    // Marks the running step with the outcome and every later step skipped.
    private void EndRun(CheckStatus status, string detail)
    {
        foreach (var step in steps)
        {
            if (step.Status == CheckStatus.Running)
            {
                SetStep(step, status, detail);
                Log($"{step.Title}: {Describe(status)}. {detail}");
            }
            else if (step.Status == CheckStatus.Pending)
            {
                SetStep(step, CheckStatus.Skipped, "Not run.");
            }
        }
    }

    private async Task<(CheckStatus, string)> ScanAsync(CancellationToken ct)
    {
        await central.WaitReadyAsync(ct);
        IReadOnlyList<Guid>? filter = Options.ShowEveryDevice ? null : [Services.FitnessMachine];
        var windowMs = Options.ShowEveryDevice ? Options.ShowEveryDeviceScanMs : Options.ScanTimeoutMs;
        Log(Options.ShowEveryDevice
            ? $"Listing every nearby device for {Seconds(windowMs)} s."
            : $"Looking for a trainer that advertises the Fitness Machine service, for up to {Seconds(windowMs)} s.");
        var seen = new List<IBluetoothDevice>();
        using (var scan = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var timer = clock.SetTimeout(scan.Cancel, windowMs);
            try
            {
                await foreach (var found in central.ScanAsync(filter, scan.Token))
                {
                    if (seen.Any(d => d.Id == found.Id)) continue;
                    seen.Add(found);
                    ShowOnly($"Found {DescribeDevice(found)}.");
                    if (!Options.ShowEveryDevice) break;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The scan window ended.
            }
            finally
            {
                clock.ClearTimeout(timer);
            }
        }
        ct.ThrowIfCancellationRequested();

        device = Options.ShowEveryDevice
            ? seen.FirstOrDefault(d => d.Name?.Contains(Options.TrainerNameHint, StringComparison.OrdinalIgnoreCase) == true)
            : seen.FirstOrDefault();
        if (device is null)
        {
            // Bluetooth may have been switched off during the scan.
            await central.WaitReadyAsync(ct);
            throw new CheckFailedException(Options.ShowEveryDevice
                ? $"No device named \"{Options.TrainerNameHint}\" among the {seen.Count} nearby device(s) seen. " +
                    "Is the trainer plugged in and not connected to another app?"
                : $"No trainer advertising the Fitness Machine service within {Seconds(windowMs)} s. " +
                    "Is the trainer plugged in and not connected to another app? Try again with \"Show every nearby device\".");
        }
        var detail = $"Picked {DescribeDevice(device)}.";
        return Options.ShowEveryDevice ? (CheckStatus.Passed, $"{seen.Count} device(s) seen. {detail}") : (CheckStatus.Passed, detail);
    }

    private async Task<(CheckStatus, string)> ConnectAsync(CancellationToken ct)
    {
        var trainer = device!;
        var began = clock.NowMs;
        await ConnectOnceAsync(trainer, Options.ConnectTimeoutMs, ct);
        return (CheckStatus.Passed, $"Connected in {Seconds(clock.NowMs - began)} s.");
    }

    private async Task ConnectOnceAsync(IBluetoothDevice trainer, double timeoutMs, CancellationToken ct)
    {
        trainer.Disconnected -= OnDisconnected;
        trainer.Disconnected += OnDisconnected;
        linkLost = NewSignal();
        lock (gate)
        {
            latestPower = null;
            latestCadence = null;
        }
        await Timed(token => trainer.ConnectAsync(token), timeoutMs,
            $"The trainer did not connect within {Seconds(timeoutMs)} s.", ct);
        if (!trainer.IsConnected) throw new CheckFailedException("The connection attempt ended without a link.");
    }

    private async Task<(CheckStatus, string)> ListServicesAsync(CancellationToken ct)
    {
        var trainer = device!;
        var services = await trainer.GetPrimaryServicesAsync(ct);
        var characteristicCount = 0;
        lock (gate) serviceLines.Clear();
        foreach (var service in services)
        {
            var characteristics = await service.GetCharacteristicsAsync(ct);
            characteristicCount += characteristics.Count;
            var lines = new List<string> { BluetoothUuids.Describe(service.Uuid) };
            lines.AddRange(characteristics.Select(c => $"  {BluetoothUuids.Describe(c.Uuid)}: {DescribeProperties(c.Properties)}"));
            lock (gate) serviceLines.AddRange(lines);
            foreach (var line in lines) Log(line);
        }

        var information = services.FirstOrDefault(s => s.Uuid == Services.DeviceInformation);
        if (information is not null)
        {
            var characteristics = await information.GetCharacteristicsAsync(ct);
            async Task<string?> ReadText(Guid uuid)
            {
                var characteristic = characteristics.FirstOrDefault(c => c.Uuid == uuid);
                if (characteristic is null) return null;
                try
                {
                    var bytes = await characteristic.ReadAsync(ct);
                    return Encoding.UTF8.GetString(bytes).TrimEnd('\0').Trim();
                }
                catch (GattException error)
                {
                    Log($"Could not read {BluetoothUuids.Describe(uuid)}: {error.Message}");
                    return null;
                }
            }
            deviceInformation = new DeviceInformation
            {
                Manufacturer = await ReadText(Characteristics.ManufacturerName),
                Model = await ReadText(Characteristics.ModelNumber),
                Firmware = await ReadText(Characteristics.FirmwareRevision),
                Hardware = await ReadText(Characteristics.HardwareRevision),
                Software = await ReadText(Characteristics.SoftwareRevision),
            };
            Log($"Device information: manufacturer {deviceInformation.Manufacturer ?? "-"}, model {deviceInformation.Model ?? "-"}, " +
                $"firmware {deviceInformation.Firmware ?? "-"}, hardware {deviceInformation.Hardware ?? "-"}, software {deviceInformation.Software ?? "-"}.");
        }

        if (!services.Any(s => s.Uuid == Services.FitnessMachine))
        {
            throw new CheckFailedException("The trainer has no Fitness Machine service (0x1826), so it cannot be set to a target power.");
        }
        var detail = $"{services.Count} service(s), {characteristicCount} characteristic(s).";
        return information is null
            ? (CheckStatus.Warning, detail + " No Device Information service, so the firmware version is unknown.")
            : (CheckStatus.Passed, detail + $" Firmware {deviceInformation?.Firmware ?? "unknown"}.");
    }

    private async Task<(CheckStatus, string)> ReadPowerRangeAsync(CancellationToken ct)
    {
        var ftms = await device!.GetPrimaryServiceAsync(Services.FitnessMachine, ct);
        var characteristics = await ftms.GetCharacteristicsAsync(ct);
        var status = CheckStatus.Passed;
        var notes = new List<string>();

        var featureCharacteristic = characteristics.FirstOrDefault(c => c.Uuid == Characteristics.FitnessMachineFeature);
        if (featureCharacteristic is not null)
        {
            var bytes = await featureCharacteristic.ReadAsync(ct);
            Record(CharacteristicName.FitnessMachineFeature, bytes);
            try
            {
                var feature = FitnessMachineFeature.Decode(bytes);
                Log($"Fitness Machine Feature {Hex.ToHex(bytes)}: power measurement {YesNo(feature.Machine.PowerMeasurement)}, " +
                    $"cadence {YesNo(feature.Machine.Cadence)}, power target {YesNo(feature.Target.Power)}, " +
                    $"simulation {YesNo(feature.Target.IndoorBikeSimulation)}.");
                if (!feature.Target.Power)
                {
                    status = CheckStatus.Warning;
                    notes.Add("The trainer does not list power targets as supported.");
                }
            }
            catch (CodecException error)
            {
                Log($"Fitness Machine Feature {Hex.ToHex(bytes)} did not decode: {error.Message}");
            }
        }

        await ReadForCaptureAsync(Services.CyclingPower, Characteristics.CyclingPowerFeature, CharacteristicName.CyclingPowerFeature, ct);

        var rangeCharacteristic = characteristics.FirstOrDefault(c => c.Uuid == Characteristics.SupportedPowerRange)
            ?? throw new CheckFailedException("The trainer has no Supported Power Range characteristic (0x2AD8).");
        var rangeBytes = await rangeCharacteristic.ReadAsync(ct);
        Record(CharacteristicName.SupportedPowerRange, rangeBytes);
        try
        {
            powerRange = SupportedPowerRange.Decode(rangeBytes);
        }
        catch (CodecException error)
        {
            throw new CheckFailedException($"Supported Power Range {Hex.ToHex(rangeBytes)} did not decode: {error.Message}");
        }
        Log($"Supported Power Range {Hex.ToHex(rangeBytes)}.");
        foreach (var watts in new[] { Options.FirstTargetWatts, Options.SecondTargetWatts })
        {
            if (watts < powerRange.MinWatts || watts > powerRange.MaxWatts)
            {
                throw new CheckFailedException($"{watts} W is outside the trainer's range of {DescribeRange(powerRange)}.");
            }
        }
        notes.Insert(0, $"{DescribeRange(powerRange)}.");
        return (status, string.Join(' ', notes));
    }

    // Reads a value only for the capture; a missing service or characteristic is logged, not a failure.
    private async Task ReadForCaptureAsync(Guid serviceUuid, Guid characteristicUuid, string name, CancellationToken ct)
    {
        try
        {
            var service = await device!.GetPrimaryServiceAsync(serviceUuid, ct);
            var characteristic = await service.GetCharacteristicAsync(characteristicUuid, ct);
            var bytes = await characteristic.ReadAsync(ct);
            Record(name, bytes);
            Log($"{BluetoothUuids.Describe(characteristicUuid)}: {Hex.ToHex(bytes)} ({bytes.Length} byte(s)).");
        }
        catch (GattException error)
        {
            Log($"Could not read {BluetoothUuids.Describe(characteristicUuid)}: {error.Message}");
        }
    }

    private async Task<(CheckStatus, string)> TakeControlAsync(CancellationToken ct)
    {
        await SubscribeAsync(ct);
        var detail = await RequestControlAndStartAsync(ct);
        return (CheckStatus.Passed, detail);
    }

    // Turns on every notification the check records, and indications on the control point.
    private async Task SubscribeAsync(CancellationToken ct)
    {
        Unsubscribe();
        var trainer = device!;
        var ftms = await trainer.GetPrimaryServiceAsync(Services.FitnessMachine, ct);
        var characteristics = await ftms.GetCharacteristicsAsync(ct);
        controlPoint = characteristics.FirstOrDefault(c => c.Uuid == Characteristics.FitnessMachineControlPoint)
            ?? throw new CheckFailedException("The trainer has no Fitness Machine Control Point (0x2AD9).");

        var wanted = new List<IGattCharacteristic> { controlPoint };
        wanted.AddRange(characteristics.Where(c =>
            c.Uuid == Characteristics.IndoorBikeData || c.Uuid == Characteristics.FitnessMachineStatus));
        try
        {
            var cyclingPower = await trainer.GetPrimaryServiceAsync(Services.CyclingPower, ct);
            wanted.AddRange((await cyclingPower.GetCharacteristicsAsync(ct))
                .Where(c => c.Uuid == Characteristics.CyclingPowerMeasurement));
        }
        catch (GattException error) when (error.Error == GattError.NotFound)
        {
            Log("No Cycling Power service; recording Fitness Machine data only.");
        }

        foreach (var characteristic in wanted)
        {
            var uuid = characteristic.Uuid;
            EventHandler<GattValueChangedEventArgs> handler = (_, e) => OnValue(uuid, e.Value);
            characteristic.ValueChanged += handler;
            lock (gate) subscriptions.Add((characteristic, handler));
            await characteristic.StartNotificationsAsync(ct);
            Log($"Subscribed to {BluetoothUuids.Describe(uuid)}.");
        }
    }

    private void Unsubscribe()
    {
        List<(IGattCharacteristic Characteristic, EventHandler<GattValueChangedEventArgs> Handler)> old;
        lock (gate)
        {
            old = [.. subscriptions];
            subscriptions.Clear();
        }
        foreach (var (characteristic, handler) in old) characteristic.ValueChanged -= handler;
    }

    private async Task<string> RequestControlAndStartAsync(CancellationToken ct)
    {
        var (control, controlMs) = await SendControlAsync(ControlPointCommands.RequestControl(), ct);
        if (control.Result != ControlResult.Success)
        {
            throw new CheckFailedException(
                $"The trainer refused control ({DescribeResult(control)}). Close every other app that may be connected to it, " +
                "such as Zwift or the Wahoo app, and run the check again.");
        }
        var (start, startMs) = await SendControlAsync(ControlPointCommands.StartOrResume(), ct);
        if (start.Result != ControlResult.Success) Log($"Start or Resume answered {DescribeResult(start)}; carrying on.");
        return $"Control granted in {Ms(controlMs)} ms; Start or Resume answered {DescribeResult(start)} in {Ms(startMs)} ms.";
    }

    private async Task<(CheckStatus, string)> SetAndHoldAsync(int watts, double holdMs, CancellationToken ct)
    {
        var notes = new List<string>();
        if (!await WaitForPedalingAsync(ct)) notes.Add("No pedaling seen before the target was sent.");

        var (responseMs, attempts) = await SetTargetAsync(watts, ct);
        var acceptedAt = clock.NowMs;
        notes.Insert(0, attempts > 1
            ? $"Accepted on attempt {attempts}, {Ms(responseMs)} ms after the last write."
            : $"Accepted in {Ms(responseMs)} ms.");
        Prompt(RiderPrompt.KeepPedaling, $"Keep a steady 85 to 90 rpm. Holding {watts} W for {Seconds(holdMs)} s.");

        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var hold = Delay(holdMs, stop.Token);
            var lost = linkLost.Task;
            var first = await Task.WhenAny(hold, lost);
            stop.Cancel();
            if (first == lost) throw new CheckFailedException($"The link dropped during the {watts} W hold.");
            await hold;
        }
        Prompt(RiderPrompt.None, "");

        var (status, judgement) = Judge(watts, acceptedAt, clock.NowMs);
        notes.Add(judgement);
        if (responseMs > Options.SlowResponseMs)
        {
            status = CheckStatus.Warning;
            notes.Add($"The answer took longer than {Ms(Options.SlowResponseMs)} ms.");
        }
        return (status, string.Join(' ', notes));
    }

    // Returns false when the rider did not start pedaling in time.
    private async Task<bool> WaitForPedalingAsync(CancellationToken ct)
    {
        if (IsPedaling) return true;
        Prompt(RiderPrompt.Pedal, "Start pedaling at a steady 85 to 90 rpm.");
        var deadline = clock.NowMs + Options.PedalTimeoutMs;
        while (!IsPedaling && clock.NowMs < deadline)
        {
            // No readings arrive on a dropped link, so waiting longer cannot help.
            if (linkLost.Task.IsCompleted)
            {
                throw new CheckFailedException("The link dropped while waiting for the rider to pedal.");
            }
            await Delay(250, ct);
        }
        return IsPedaling;
    }

    // Cadence is optional in Indoor Bike Data. A trainer that does not send it
    // counts as pedaled when it reports power.
    private bool IsPedaling
    {
        get
        {
            lock (gate) return (latestCadence ?? latestPower) > 0;
        }
    }

    // Sends Set Target Power until the trainer accepts it. A trainer with a
    // stopped flywheel answers "operation failed", so that answer is retried
    // while the rider is asked to pedal.
    private async Task<(double ResponseMs, int Attempts)> SetTargetAsync(int watts, CancellationToken ct)
    {
        var deadline = clock.NowMs + Options.PedalTimeoutMs;
        var regained = false;
        for (var attempt = 1; ; attempt++)
        {
            var (response, ms) = await SendControlAsync(ControlPointCommands.SetTargetPower(watts), ct);
            if (response.Result == ControlResult.Success) return (ms, attempt);
            if (response.Result == ControlResult.ControlNotPermitted)
            {
                // Win control back once, as the trainer layer does.
                if (regained)
                {
                    throw new CheckFailedException(
                        "Control was lost again after the trainer granted it back. Close every other app that may be connected to it, " +
                        "such as Zwift or the Wahoo app, and run the check again.");
                }
                regained = true;
                Log("The trainer says control was lost; asking for it again.");
                var (control, _) = await SendControlAsync(ControlPointCommands.RequestControl(), ct);
                if (control.Result != ControlResult.Success)
                {
                    throw new CheckFailedException($"Control was lost and not granted again ({DescribeResult(control)}).");
                }
                continue;
            }
            if (response.Result != ControlResult.OperationFailed)
            {
                throw new CheckFailedException($"The trainer refused {watts} W ({DescribeResult(response)}).");
            }
            if (clock.NowMs >= deadline)
            {
                throw new CheckFailedException(
                    $"The trainer kept refusing {watts} W ({DescribeResult(response)}) for {Seconds(Options.PedalTimeoutMs)} s. " +
                    "It refuses targets while the flywheel is stopped, so pedal while the check runs.");
            }
            Prompt(RiderPrompt.Pedal, $"Pedal to spin the flywheel up. The trainer refused {watts} W while stopped.");
            await Delay(Options.PedalRetryMs, ct);
        }
    }

    private async Task<(CheckStatus, string, double DroppedAtMs)> UnplugAsync(CancellationToken ct)
    {
        var lost = linkLost.Task;
        var askedAt = clock.NowMs;
        Prompt(RiderPrompt.Unplug,
            "Unplug the trainer's power cable now. Leave it unplugged for 10 s, then plug it back in. Keep the app open.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeout = Delay(Options.UnplugTimeoutMs, stop.Token);
        var first = await Task.WhenAny(lost, timeout);
        stop.Cancel();
        if (first != lost)
        {
            await timeout;
            throw new CheckFailedException(
                $"The link did not drop within {Seconds(Options.UnplugTimeoutMs)} s of the prompt. Was the trainer unplugged?");
        }
        var droppedAt = clock.NowMs;
        Prompt(RiderPrompt.PlugIn, "The link dropped. Wait 10 s, then plug the trainer back in.");
        return (CheckStatus.Passed, $"The link dropped {Seconds(droppedAt - askedAt)} s after the prompt.", droppedAt);
    }

    private async Task<(CheckStatus, string)> ReconnectAsync(double droppedAtMs, CancellationToken ct)
    {
        var trainer = device!;
        var id = trainer.Id;
        var lastError = "";
        string? errorAfterConnecting = null;
        var plugIn = clock.SetTimeout(
            () => Prompt(RiderPrompt.PlugIn, "Plug the trainer back in now. The app reconnects by itself."),
            Math.Max(0, droppedAtMs + Options.OutageMs - clock.NowMs));
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var remaining = droppedAtMs + Options.ReconnectTimeoutMs - clock.NowMs;
                if (remaining <= 0)
                {
                    throw new CheckFailedException(errorAfterConnecting is not null
                        ? $"Reconnected, but could not take control again within {Seconds(Options.ReconnectTimeoutMs)} s of the drop " +
                            $"({attempt - 1} attempt(s)). Last error: {errorAfterConnecting}"
                        : $"Did not reconnect within {Seconds(Options.ReconnectTimeoutMs)} s of the drop ({attempt - 1} attempt(s)). " +
                            $"Last error: {lastError}");
                }
                var attemptMs = Math.Min(Options.ReconnectAttemptMs, remaining);
                var connected = false;
                string? tooLate = null;
                try
                {
                    var found = await Timed(token => central.FindKnownDeviceAsync(id, token), attemptMs,
                        "Finding the trainer timed out.", ct);
                    if (found is null)
                    {
                        lastError = "The trainer is not in range.";
                        Log($"Reconnect attempt {attempt}: the trainer is not in range yet.");
                    }
                    else
                    {
                        if (!ReferenceEquals(found, trainer))
                        {
                            trainer.Disconnected -= OnDisconnected;
                            trainer = found;
                            device = found;
                        }
                        await ConnectOnceAsync(trainer, attemptMs, ct);
                        connected = true;
                        var reconnectedAt = clock.NowMs;
                        Log($"Reconnect attempt {attempt}: connected.");
                        Prompt(RiderPrompt.None, "");
                        await SubscribeAsync(ct);
                        var control = await RequestControlAndStartAsync(ct);
                        // Taking control again counts toward the limit too.
                        var tookMs = clock.NowMs - droppedAtMs;
                        if (tookMs <= Options.ReconnectTimeoutMs)
                        {
                            return (CheckStatus.Passed,
                                $"Reconnected {Seconds(reconnectedAt - droppedAtMs)} s after the drop, on attempt {attempt}. {control}");
                        }
                        tooLate = $"Reconnected and took control again, but only {Seconds(tookMs)} s after the drop, " +
                            $"past the {Seconds(Options.ReconnectTimeoutMs)} s limit.";
                    }
                }
                catch (Exception error) when (error is GattException or CheckFailedException && !ct.IsCancellationRequested)
                {
                    lastError = error.Message;
                    if (connected) errorAfterConnecting = error.Message;
                    Log($"Reconnect attempt {attempt} failed: {error.Message}");
                }
                if (tooLate is not null) throw new CheckFailedException(tooLate);
                var wait = ReconnectDelaysMs[Math.Min(attempt - 1, ReconnectDelaysMs.Length - 1)];
                await Delay(wait, ct);
            }
        }
        finally
        {
            clock.ClearTimeout(plugIn);
        }
    }

    // Writes a control point command and waits for its indication. Stopping the
    // check takes effect once the command has ended, within ResponseTimeoutMs:
    // the trainer refuses the releasing Reset while a command is in progress.
    private async Task<(ControlPointResponse Response, double Ms)> SendControlAsync(byte[] command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var characteristic = controlPoint ?? throw new CheckFailedException("Not subscribed to the control point.");
        var opCode = command[0];
        var name = ControlOpCode.Names.TryGetValue(opCode, out var known) ? known : $"op code 0x{opCode:x2}";
        var response = new TaskCompletionSource<ControlPointResponse>();
        lock (gate)
        {
            pendingResponse = response;
            pendingOpCode = opCode;
        }
        var sentAt = clock.NowMs;
        Log($"Write {name}: {Hex.ToHex(command)}.");
        try
        {
            var answer = await Timed(async token =>
            {
                await characteristic.WriteWithResponseAsync(command, token);
                return await response.Task.WaitAsync(token);
            }, Options.ResponseTimeoutMs, $"No answer to {name} within {Ms(Options.ResponseTimeoutMs)} ms.", CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            return (answer, clock.NowMs - sentAt);
        }
        catch (GattException error)
        {
            throw new CheckFailedException($"Writing {name} failed: {error.Message}");
        }
        finally
        {
            lock (gate)
            {
                if (pendingResponse == response)
                {
                    pendingResponse = null;
                    pendingOpCode = -1;
                }
            }
        }
    }

    // Hands the trainer back: a Reset ends ERG, so it does not keep holding the last target.
    private async Task ReleaseAsync()
    {
        var trainer = device;
        if (trainer is null) return;
        if (trainer.IsConnected && controlPoint is not null)
        {
            try
            {
                Log("Releasing the trainer with Reset.");
                await SendControlAsync(ControlPointCommands.Reset(), CancellationToken.None);
            }
            catch (Exception error)
            {
                Log($"Reset failed: {error.Message}");
            }
        }
        Unsubscribe();
        trainer.Disconnected -= OnDisconnected;
        try
        {
            trainer.Disconnect();
        }
        catch (Exception error)
        {
            Log($"Disconnecting failed: {error.Message}");
        }
    }

    private void OnDisconnected(object? sender, EventArgs e)
    {
        Log("The link dropped.");
        linkLost.TrySetResult();
    }

    private void OnValue(Guid uuid, byte[] value)
    {
        var name = CaptureName(uuid);
        if (name is null) return;
        TaskCompletionSource<ControlPointResponse>? answered = null;
        ControlPointResponse? response = null;
        LiveReadingEventArgs? reading = null;
        string? line = null;
        lock (gate)
        {
            recorder.Add(name, value, clock.NowMs);
            try
            {
                switch (name)
                {
                    case CharacteristicName.IndoorBikeData:
                        var data = IndoorBikeData.Decode(value);
                        latestPower = data.PowerWatts ?? latestPower;
                        latestCadence = data.CadenceRpm ?? latestCadence;
                        if (data.PowerWatts is { } watts) samples.Add((clock.NowMs, watts, latestCadence));
                        reading = new LiveReadingEventArgs(latestPower, latestCadence);
                        break;
                    case CharacteristicName.ControlPointResponse:
                        response = ControlPointResponse.Decode(value);
                        line = $"Control point answer {Hex.ToHex(value)}: {DescribeResult(response)}.";
                        if (pendingResponse is not null && response.RequestOpCode == pendingOpCode) answered = pendingResponse;
                        break;
                    case CharacteristicName.FitnessMachineStatus:
                        line = $"Fitness Machine Status {Hex.ToHex(value)}: {FitnessMachineStatus.Decode(value)}.";
                        break;
                }
            }
            catch (CodecException error)
            {
                line = $"{name} {Hex.ToHex(value)} did not decode: {error.Message}";
            }
        }
        if (line is not null) Log(line);
        if (answered is not null) answered.TrySetResult(response!);
        if (reading is not null) LiveReading?.Invoke(this, reading);
    }

    private (CheckStatus, string) Judge(int watts, double fromMs, double toMs)
    {
        List<(double AtMs, int Watts, double? Cadence)> hold;
        lock (gate) hold = samples.Where(s => s.AtMs >= fromMs && s.AtMs <= toMs).ToList();
        var judged = hold.Where(s => s.AtMs >= toMs - Options.JudgeWindowMs).ToList();
        if (judged.Count == 0)
        {
            return (CheckStatus.Warning, "No power readings arrived during the hold.");
        }
        var average = judged.Average(s => s.Watts);
        var cadence = judged.Average(s => s.Cadence);
        var text = $"Last {Seconds(Options.JudgeWindowMs)} s: average {average:0} W (low {judged.Min(s => s.Watts)}, " +
            $"high {judged.Max(s => s.Watts)}){(cadence is { } rpm ? $" at {rpm:0} rpm" : ", cadence not reported")}.";
        var settledAt = SettledAtMs(hold, fromMs, watts, Options.ToleranceWatts);
        text += settledAt is { } at
            ? $" The 3 s average first came within {Options.ToleranceWatts:0} W of {watts} W after {Seconds(at - fromMs)} s."
            : $" The 3 s average never came within {Options.ToleranceWatts:0} W of {watts} W.";
        if (cadence <= 0) return (CheckStatus.Warning, text + " No pedaling seen.");
        return Math.Abs(average - watts) <= Options.ToleranceWatts
            ? (CheckStatus.Passed, text)
            : (CheckStatus.Warning, text + $" Outside {Options.ToleranceWatts:0} W of the target.");
    }

    // The first time a full 3 s window after the target was accepted averaged
    // within tolerance.
    private static double? SettledAtMs(
        List<(double AtMs, int Watts, double? Cadence)> hold, double acceptedAtMs, int watts, double tolerance)
    {
        foreach (var sample in hold)
        {
            if (sample.AtMs < acceptedAtMs + 3000) continue;
            var window = hold.Where(s => s.AtMs > sample.AtMs - 3000 && s.AtMs <= sample.AtMs).ToList();
            if (Math.Abs(window.Average(s => s.Watts) - watts) <= tolerance) return sample.AtMs;
        }
        return null;
    }

    private void Record(string name, byte[] value)
    {
        lock (gate) recorder.Add(name, value, clock.NowMs);
    }

    private CaptureFile? BuildCapture()
    {
        lock (gate)
        {
            if (recorder.Notifications.Count == 0) return null;
            return recorder.ToFile(device?.Name, deviceInformation,
                startedAt.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture), userAgent);
        }
    }

    private string BuildReport()
    {
        var report = new StringBuilder();
        void Line(string text = "") => report.Append(text).Append('\n');
        Line("WattSmith KICKR check report");
        Line($"Result: {CheckOutcome.Describe(steps)}");
        foreach (var warning in CheckOutcome.Warnings(steps)) Line($"Warning: {warning}");
        Line($"Started: {startedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC");
        Line($"App: {userAgent}");
        Line($"Show every nearby device: {(Options.ShowEveryDevice ? "on" : "off")}");
        Line($"Trainer: {(device is null ? "none found" : DescribeDevice(device))}");
        if (deviceInformation is { } info)
        {
            Line($"Manufacturer: {info.Manufacturer ?? "-"}; model: {info.Model ?? "-"}; firmware: {info.Firmware ?? "-"}; " +
                $"hardware: {info.Hardware ?? "-"}; software: {info.Software ?? "-"}");
        }
        if (powerRange is { } range) Line($"Supported power range: {DescribeRange(range)}");
        Line();
        Line("Steps");
        for (var i = 0; i < steps.Length; i++)
        {
            Line($"{i + 1}. {steps[i].Title}: {Describe(steps[i].Status)}");
            if (steps[i].Detail.Length > 0) Line($"   {steps[i].Detail}");
        }
        lock (gate)
        {
            if (serviceLines.Count > 0)
            {
                Line();
                Line("Services and characteristics");
                foreach (var line in serviceLines) Line(line);
            }
            Line();
            Line("Log");
            foreach (var line in log) Line(line);
        }
        return report.ToString();
    }

    private void Log(string text)
    {
        var line = Stamped(text);
        lock (gate) log.Add(line);
        LogAdded?.Invoke(this, new CheckLogEventArgs(line));
    }

    // For the screen only: other people's device names stay out of the report.
    private void ShowOnly(string text) => LogAdded?.Invoke(this, new CheckLogEventArgs(Stamped(text)));

    private string Stamped(string text) => $"[{Seconds(clock.NowMs - startedAtMs),7} s] {text}";

    private void Prompt(RiderPrompt prompt, string text) =>
        PromptChanged?.Invoke(this, new RiderPromptEventArgs(prompt, text));

    private void SetStep(CheckStep step, CheckStatus status, string detail)
    {
        step.Status = status;
        step.Detail = detail;
        StepChanged?.Invoke(this, new CheckStepEventArgs(step));
    }

    // Runs an operation that honors cancellation, cancelling it after ms.
    private async Task<T> Timed<T>(Func<CancellationToken, Task<T>> operation, double ms, string message, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timedOut = false;
        var handle = clock.SetTimeout(() =>
        {
            timedOut = true;
            timeout.Cancel();
        }, ms);
        try
        {
            return await operation(timeout.Token);
        }
        catch (OperationCanceledException) when (timedOut && !ct.IsCancellationRequested)
        {
            throw new CheckFailedException(message);
        }
        finally
        {
            clock.ClearTimeout(handle);
        }
    }

    private Task Timed(Func<CancellationToken, Task> operation, double ms, string message, CancellationToken ct) =>
        Timed(async token =>
        {
            await operation(token);
            return true;
        }, ms, message, ct);

    private Task Delay(double ms, CancellationToken ct)
    {
        var done = new TaskCompletionSource();
        var handle = clock.SetTimeout(() => done.TrySetResult(), ms);
        if (ct.CanBeCanceled)
        {
            var registration = ct.Register(() =>
            {
                clock.ClearTimeout(handle);
                done.TrySetCanceled(ct);
            });
            done.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        }
        return done.Task;
    }

    private static TaskCompletionSource NewSignal() => new();

    private static string? CaptureName(Guid uuid)
    {
        if (uuid == Characteristics.IndoorBikeData) return CharacteristicName.IndoorBikeData;
        if (uuid == Characteristics.CyclingPowerMeasurement) return CharacteristicName.CyclingPowerMeasurement;
        if (uuid == Characteristics.FitnessMachineStatus) return CharacteristicName.FitnessMachineStatus;
        if (uuid == Characteristics.FitnessMachineControlPoint) return CharacteristicName.ControlPointResponse;
        return null;
    }

    private static string DescribeDevice(IBluetoothDevice d) => $"\"{d.Name ?? "(no name)"}\" (id {d.Id})";

    private static string DescribeRange(SupportedPowerRange r) =>
        $"{r.MinWatts} to {r.MaxWatts} W in {r.IncrementWatts} W steps";

    private static string DescribeResult(ControlPointResponse r) => r.Result switch
    {
        ControlResult.Success => "success",
        ControlResult.OpCodeNotSupported => "op code not supported",
        ControlResult.InvalidParameter => "invalid parameter",
        ControlResult.OperationFailed => "operation failed",
        ControlResult.ControlNotPermitted => "control not permitted",
        _ => $"result code 0x{r.ResultCode:x2}",
    };

    private static string DescribeProperties(CharacteristicProperties p)
    {
        var names = new List<string>();
        if (p.Read) names.Add("read");
        if (p.Write) names.Add("write");
        if (p.WriteWithoutResponse) names.Add("write without response");
        if (p.Notify) names.Add("notify");
        if (p.Indicate) names.Add("indicate");
        return names.Count == 0 ? "no properties" : string.Join(", ", names);
    }

    private static string Describe(CheckStatus status) => status switch
    {
        CheckStatus.Passed => "passed",
        CheckStatus.Warning => "completed with a warning",
        CheckStatus.Failed => "failed",
        CheckStatus.Skipped => "skipped",
        CheckStatus.Running => "running",
        _ => "pending",
    };

    private static string YesNo(bool value) => value ? "yes" : "no";

    private static string Seconds(double ms) => (ms / 1000).ToString("0.0", CultureInfo.InvariantCulture);

    private static string Ms(double ms) => ms.ToString("0", CultureInfo.InvariantCulture);
}
