using CoreBluetooth;
using Foundation;
using WattSmith.Ftms.Gatt;

namespace WattSmith.Bluetooth.Mac;

// One peripheral. State below is touched only on the central's queue; the
// public methods hop onto it.
internal sealed class MacBluetoothDevice : CBPeripheralDelegate, IBluetoothDevice
{
    private readonly MacBluetoothCentral central;
    private readonly CBPeripheral peripheral;
    private readonly Dictionary<CBService, MacGattService> services = [];
    private TaskCompletionSource? pendingConnect;
    private TaskCompletionSource<IReadOnlyList<IGattService>>? pendingServices;
    private IReadOnlyList<IGattService>? discovered;
    private volatile bool connected;
    private volatile string? name;

    public MacBluetoothDevice(MacBluetoothCentral central, CBPeripheral peripheral, string id)
    {
        this.central = central;
        this.peripheral = peripheral;
        Id = id;
        peripheral.Delegate = this;
    }

    public event EventHandler? Disconnected;

    // The per-computer identifier macOS assigned this peripheral.
    public string Id { get; }

    public string? Name => name;

    public bool IsConnected => connected;

    internal CBPeripheral Peripheral => peripheral;

    internal MacBluetoothCentral Central => central;

    internal void UpdateName(string? value)
    {
        if (!string.IsNullOrEmpty(value)) name = value;
    }

    // CoreBluetooth never times out a connect request, so the caller's token
    // is what ends one; cancelling also cancels the request.
    public Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var attempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        central.Queue.DispatchAsync(() =>
        {
            if (connected)
            {
                attempt.TrySetResult();
                return;
            }
            if (pendingConnect is { } shared)
            {
                shared.Task.ContinueWith(t => Relay(t, attempt), TaskScheduler.Default);
                return;
            }
            pendingConnect = attempt;
            central.Manager.ConnectPeripheral(peripheral);
        });
        var registration = cancellationToken.Register(() => central.Queue.DispatchAsync(() =>
        {
            if (connected || !attempt.TrySetCanceled(cancellationToken)) return;
            if (pendingConnect == attempt) pendingConnect = null;
            central.Manager.CancelPeripheralConnection(peripheral);
        }));
        attempt.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        return attempt.Task;
    }

    public void Disconnect() => central.Queue.DispatchAsync(() =>
    {
        if (connected || pendingConnect is not null) central.Manager.CancelPeripheralConnection(peripheral);
    });

    public async Task<IGattService> GetPrimaryServiceAsync(Guid uuid, CancellationToken cancellationToken = default)
    {
        var all = await GetPrimaryServicesAsync(cancellationToken);
        return all.FirstOrDefault(s => s.Uuid == uuid)
            ?? throw new GattException(GattError.NotFound, $"No service {BluetoothUuids.Describe(uuid)}.");
    }

    // Discovered once per connection.
    public Task<IReadOnlyList<IGattService>> GetPrimaryServicesAsync(CancellationToken cancellationToken = default) =>
        central.OnQueue(() =>
        {
            if (!connected) throw new GattException(GattError.Disconnected, "The trainer is not connected.");
            if (discovered is not null) return Task.FromResult(discovered);
            if (pendingServices is null)
            {
                pendingServices = new TaskCompletionSource<IReadOnlyList<IGattService>>(TaskCreationOptions.RunContinuationsAsynchronously);
                peripheral.DiscoverServices((CBUUID[]?)null);
            }
            return pendingServices.Task;
        }).Unwrap().WaitAsync(cancellationToken);

    internal void OnConnected()
    {
        connected = true;
        services.Clear();
        discovered = null;
        var attempt = pendingConnect;
        pendingConnect = null;
        attempt?.TrySetResult();
    }

    internal void OnConnectFailed(NSError? error)
    {
        var attempt = pendingConnect;
        pendingConnect = null;
        attempt?.TrySetException(new GattException(GattError.ConnectFailed,
            error?.LocalizedDescription ?? "The connection attempt failed."));
    }

    internal void OnDisconnected(NSError? error)
    {
        var wasConnected = connected;
        connected = false;
        var reason = new GattException(GattError.Disconnected, error?.LocalizedDescription ?? "The link dropped.");
        pendingServices?.TrySetException(reason);
        pendingServices = null;
        discovered = null;
        foreach (var service in services.Values) service.Fail(reason);
        services.Clear();
        OnConnectFailed(error);
        if (wasConnected) Disconnected?.Invoke(this, EventArgs.Empty);
    }

    public override void DiscoveredService(CBPeripheral p, NSError? error)
    {
        var pending = pendingServices;
        pendingServices = null;
        if (pending is null) return;
        if (error is not null)
        {
            pending.TrySetException(Errors.ToGatt(error));
            return;
        }
        var list = new List<IGattService>();
        foreach (var service in p.Services ?? [])
        {
            if (!services.TryGetValue(service, out var wrapper))
            {
                wrapper = new MacGattService(this, service);
                services[service] = wrapper;
            }
            list.Add(wrapper);
        }
        discovered = list;
        pending.TrySetResult(list);
    }

    public override void DiscoveredCharacteristics(CBPeripheral p, CBService service, NSError? error) =>
        services.GetValueOrDefault(service)?.OnCharacteristicsDiscovered(error);

    public override void UpdatedCharacterteristicValue(CBPeripheral p, CBCharacteristic characteristic, NSError? error) =>
        FindCharacteristic(characteristic)?.OnValueUpdated(error);

    public override void WroteCharacteristicValue(CBPeripheral p, CBCharacteristic characteristic, NSError? error) =>
        FindCharacteristic(characteristic)?.OnWritten(error);

    public override void UpdatedNotificationState(CBPeripheral p, CBCharacteristic characteristic, NSError? error) =>
        FindCharacteristic(characteristic)?.OnNotificationStateUpdated(error);

    internal void AssertConnected()
    {
        if (!connected) throw new GattException(GattError.Disconnected, "The trainer is not connected.");
    }

    private MacGattCharacteristic? FindCharacteristic(CBCharacteristic characteristic) =>
        characteristic.Service is { } service ? services.GetValueOrDefault(service)?.Find(characteristic) : null;

    private static void Relay(Task from, TaskCompletionSource to)
    {
        if (from.IsCanceled) to.TrySetCanceled();
        else if (from.Exception is { } error) to.TrySetException(error.InnerExceptions);
        else to.TrySetResult();
    }
}

internal sealed class MacGattService(MacBluetoothDevice device, CBService service) : IGattService
{
    private readonly Dictionary<CBCharacteristic, MacGattCharacteristic> characteristics = [];
    private TaskCompletionSource<IReadOnlyList<IGattCharacteristic>>? pending;
    private IReadOnlyList<IGattCharacteristic>? discovered;

    public Guid Uuid { get; } = Uuids.FromCb(service.UUID);

    public async Task<IGattCharacteristic> GetCharacteristicAsync(Guid uuid, CancellationToken cancellationToken = default)
    {
        var all = await GetCharacteristicsAsync(cancellationToken);
        return all.FirstOrDefault(c => c.Uuid == uuid)
            ?? throw new GattException(GattError.NotFound, $"No characteristic {BluetoothUuids.Describe(uuid)}.");
    }

    public Task<IReadOnlyList<IGattCharacteristic>> GetCharacteristicsAsync(CancellationToken cancellationToken = default) =>
        device.Central.OnQueue(() =>
        {
            device.AssertConnected();
            if (discovered is not null) return Task.FromResult(discovered);
            if (pending is null)
            {
                pending = new TaskCompletionSource<IReadOnlyList<IGattCharacteristic>>(TaskCreationOptions.RunContinuationsAsynchronously);
                device.Peripheral.DiscoverCharacteristics((CBUUID[]?)null, service);
            }
            return pending.Task;
        }).Unwrap().WaitAsync(cancellationToken);

    internal MacGattCharacteristic? Find(CBCharacteristic characteristic) => characteristics.GetValueOrDefault(characteristic);

    internal void OnCharacteristicsDiscovered(NSError? error)
    {
        var waiting = pending;
        pending = null;
        if (waiting is null) return;
        if (error is not null)
        {
            waiting.TrySetException(Errors.ToGatt(error));
            return;
        }
        var list = new List<IGattCharacteristic>();
        foreach (var characteristic in service.Characteristics ?? [])
        {
            if (!characteristics.TryGetValue(characteristic, out var wrapper))
            {
                wrapper = new MacGattCharacteristic(device, characteristic);
                characteristics[characteristic] = wrapper;
            }
            list.Add(wrapper);
        }
        discovered = list;
        waiting.TrySetResult(list);
    }

    internal void Fail(GattException reason)
    {
        pending?.TrySetException(reason);
        pending = null;
        foreach (var characteristic in characteristics.Values) characteristic.Fail(reason);
    }
}

internal sealed class MacGattCharacteristic(MacBluetoothDevice device, CBCharacteristic characteristic) : IGattCharacteristic
{
    private TaskCompletionSource<byte[]>? pendingRead;
    private TaskCompletionSource? pendingWrite;
    private TaskCompletionSource? pendingNotify;

    public event EventHandler<GattValueChangedEventArgs>? ValueChanged;

    public Guid Uuid { get; } = Uuids.FromCb(characteristic.UUID);

    public CharacteristicProperties Properties { get; } = new(
        characteristic.Properties.HasFlag(CBCharacteristicProperties.Read),
        characteristic.Properties.HasFlag(CBCharacteristicProperties.Write),
        characteristic.Properties.HasFlag(CBCharacteristicProperties.WriteWithoutResponse),
        characteristic.Properties.HasFlag(CBCharacteristicProperties.Notify),
        characteristic.Properties.HasFlag(CBCharacteristicProperties.Indicate));

    // One operation of each kind at a time: the trainer layer never overlaps
    // them, and CoreBluetooth's callbacks do not say which request they answer.
    public Task<byte[]> ReadAsync(CancellationToken cancellationToken = default)
    {
        var done = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        Begin(error => done.TrySetException(error), () =>
        {
            if (pendingRead is not null) throw Busy("read");
            pendingRead = done;
            device.Peripheral.ReadValue(characteristic);
        });
        return done.Task.WaitAsync(cancellationToken);
    }

    public Task WriteWithResponseAsync(ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default)
    {
        var data = NSData.FromArray(value.ToArray());
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Begin(error => done.TrySetException(error), () =>
        {
            if (pendingWrite is not null) throw Busy("write");
            pendingWrite = done;
            device.Peripheral.WriteValue(data, characteristic, CBCharacteristicWriteType.WithResponse);
        });
        return done.Task.WaitAsync(cancellationToken);
    }

    // One call covers notifications and indications.
    public Task StartNotificationsAsync(CancellationToken cancellationToken = default)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Begin(error => done.TrySetException(error), () =>
        {
            if (characteristic.IsNotifying)
            {
                done.TrySetResult();
                return;
            }
            if (pendingNotify is not null) throw Busy("subscription");
            pendingNotify = done;
            device.Peripheral.SetNotifyValue(true, characteristic);
        });
        return done.Task.WaitAsync(cancellationToken);
    }

    public Task StopNotificationsAsync(CancellationToken cancellationToken = default) =>
        device.Central.OnQueue(() =>
        {
            if (device.IsConnected) device.Peripheral.SetNotifyValue(false, characteristic);
            return true;
        }).WaitAsync(cancellationToken);

    internal void OnValueUpdated(NSError? error)
    {
        var read = pendingRead;
        if (read is not null)
        {
            pendingRead = null;
            if (error is not null) read.TrySetException(Errors.ToGatt(error));
            else read.TrySetResult(characteristic.Value?.ToArray() ?? []);
            return;
        }
        if (error is null) ValueChanged?.Invoke(this, new GattValueChangedEventArgs(characteristic.Value?.ToArray() ?? []));
    }

    internal void OnWritten(NSError? error)
    {
        var waiting = pendingWrite;
        pendingWrite = null;
        Finish(waiting, error);
    }

    internal void OnNotificationStateUpdated(NSError? error)
    {
        var waiting = pendingNotify;
        pendingNotify = null;
        Finish(waiting, error);
    }

    internal void Fail(GattException reason)
    {
        pendingRead?.TrySetException(reason);
        pendingWrite?.TrySetException(reason);
        pendingNotify?.TrySetException(reason);
        pendingRead = null;
        pendingWrite = null;
        pendingNotify = null;
    }

    private static void Finish(TaskCompletionSource? waiting, NSError? error)
    {
        if (waiting is null) return;
        if (error is not null) waiting.TrySetException(Errors.ToGatt(error));
        else waiting.TrySetResult();
    }

    private static GattException Busy(string what) =>
        new(GattError.Failed, $"A {what} on this characteristic is already in progress.");

    private void Begin(Action<GattException> fail, Action operation) => device.Central.Queue.DispatchAsync(() =>
    {
        try
        {
            device.AssertConnected();
            operation();
        }
        catch (GattException error)
        {
            fail(error);
        }
    });
}

internal static class Uuids
{
    public static CBUUID ToCb(Guid uuid) => CBUUID.FromString(uuid.ToString("D"));

    // CoreBluetooth prints assigned numbers in their short form ("1826").
    public static Guid FromCb(CBUUID uuid)
    {
        var text = uuid.Uuid;
        return text.Length switch
        {
            4 => BluetoothUuids.FromShort(Convert.ToUInt16(text, 16)),
            8 => Guid.Parse(text + "-0000-1000-8000-00805f9b34fb"),
            _ => Guid.Parse(text),
        };
    }
}

internal static class Errors
{
    // ATT error codes from the Core Specification Supplement, part B.
    private const long CccdImproperlyConfigured = 0xFD;
    private const long ProcedureAlreadyInProgress = 0xFE;

    public static GattException ToGatt(NSError error)
    {
        var message = error.LocalizedDescription;
        if (error.Domain == "CBATTErrorDomain")
        {
            if (error.Code == CccdImproperlyConfigured) return new GattException(GattError.NotSubscribed, message);
            if (error.Code == ProcedureAlreadyInProgress) return new GattException(GattError.ProcedureInProgress, message);
        }
        if (error.Domain == "CBErrorDomain" &&
            (error.Code == (long)CBError.NotConnected || error.Code == (long)CBError.PeripheralDisconnected))
        {
            return new GattException(GattError.Disconnected, message);
        }
        return new GattException(GattError.Failed, message);
    }
}
