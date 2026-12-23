using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using CoreBluetooth;
using CoreFoundation;
using Foundation;
using WattSmith.Ftms.Gatt;

namespace WattSmith.Bluetooth.Mac;

// IBluetoothCentral on CoreBluetooth. Every CoreBluetooth call and callback
// runs on one private serial queue, and all mutable state is touched only
// there. Results complete tasks whose continuations run off that queue, so
// the caller's await returns to its own context.
public sealed class MacBluetoothCentral : CBCentralManagerDelegate, IBluetoothCentral
{
    private const double ReadyTimeoutMs = 10_000;
    private const int ReadyPollMs = 250;
    private const double FindByScanMs = 10_000;

    private readonly DispatchQueue queue = new("com.wattsmith.bluetooth");
    private readonly CBCentralManager manager;
    // Keyed by the peripheral's identifier, so a device keeps one wrapper.
    private readonly Dictionary<string, MacBluetoothDevice> devices = [];
    private Action<MacBluetoothDevice>? onDiscovered;

    public MacBluetoothCentral()
    {
        manager = new CBCentralManager(this, queue);
    }

    internal DispatchQueue Queue => queue;

    internal CBCentralManager Manager => manager;

    // Reads the manager's state on every call, so Bluetooth switched off since
    // the last run is noticed. There is no time limit while the permission
    // prompt is open.
    public async Task WaitReadyAsync(CancellationToken cancellationToken = default)
    {
        var decided = Stopwatch.StartNew();
        while (true)
        {
            var state = await OnQueue(() => manager.State);
            var undecided = CBManager.Authorization == CBManagerAuthorization.NotDetermined;
            if (undecided) decided.Restart();
            switch (state)
            {
                case CBManagerState.PoweredOn:
                    return;
                case CBManagerState.PoweredOff:
                    throw new GattException(GattError.Unavailable, "Bluetooth is off. Turn it on in System Settings > Bluetooth.");
                case CBManagerState.Unsupported:
                    throw new GattException(GattError.Unavailable, "This Mac does not support Bluetooth Low Energy.");
                case CBManagerState.Unauthorized when !undecided:
                    throw new GattException(GattError.Unavailable,
                        "WattSmith may not use Bluetooth. Allow it in System Settings > Privacy & Security > Bluetooth, then run the check again.");
            }
            if (decided.ElapsedMilliseconds >= ReadyTimeoutMs)
            {
                throw new GattException(GattError.Unavailable, $"Bluetooth did not become ready (state {state}).");
            }
            await Task.Delay(ReadyPollMs, cancellationToken);
        }
    }

    public async IAsyncEnumerable<IBluetoothDevice> ScanAsync(
        IReadOnlyList<Guid>? serviceFilter,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await WaitReadyAsync(cancellationToken);
        var channel = Channel.CreateUnbounded<IBluetoothDevice>();
        var reported = new HashSet<string>();
        var filter = serviceFilter is { Count: > 0 } ? serviceFilter.Select(Uuids.ToCb).ToArray() : null;
        queue.DispatchAsync(() =>
        {
            onDiscovered = device =>
            {
                if (reported.Add(device.Id)) channel.Writer.TryWrite(device);
            };
            manager.ScanForPeripherals(filter, new PeripheralScanningOptions { AllowDuplicatesKey = false });
        });
        try
        {
            while (true)
            {
                IBluetoothDevice device;
                try
                {
                    device = await channel.Reader.ReadAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    yield break;
                }
                yield return device;
            }
        }
        finally
        {
            queue.DispatchAsync(() =>
            {
                onDiscovered = null;
                manager.StopScan();
            });
        }
    }

    // Asks the system for the remembered identifier first, as Apple's guide
    // says; when it has no match, scans for up to 10 s for the same identifier.
    public async Task<IBluetoothDevice?> FindKnownDeviceAsync(string id, CancellationToken cancellationToken = default)
    {
        await WaitReadyAsync(cancellationToken);
        if (!Guid.TryParse(id, out _)) return null;
        var known = await OnQueue(() =>
        {
            if (devices.TryGetValue(id, out var cached)) return cached;
            var found = manager.RetrievePeripheralsWithIdentifiers(new NSUuid(id));
            return found.Length > 0 ? DeviceFor(found[0], null) : null;
        });
        if (known is not null) return known;

        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        window.CancelAfter(TimeSpan.FromMilliseconds(FindByScanMs));
        try
        {
            await foreach (var device in ScanAsync(null, window.Token))
            {
                if (device.Id == id) return device;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        cancellationToken.ThrowIfCancellationRequested();
        return null;
    }

    // Switching Bluetooth off, or a reset of the Bluetooth service, may arrive
    // only as a state change with no disconnect callback, and can invalidate
    // the peripherals. Every device is dropped here and found again later.
    // Written from Apple's documentation; not tested on a real Mac.
    public override void UpdatedState(CBCentralManager central)
    {
        var state = central.State;
        if (state == CBManagerState.PoweredOn) return;
        var dropped = devices.Values.ToList();
        devices.Clear();
        foreach (var device in dropped) device.OnDisconnected($"Bluetooth is not available (state {state}).");
    }

    public override void DiscoveredPeripheral(
        CBCentralManager central, CBPeripheral peripheral, NSDictionary advertisementData, NSNumber RSSI)
    {
        var advertisedName = advertisementData[CBAdvertisement.DataLocalNameKey] as NSString;
        onDiscovered?.Invoke(DeviceFor(peripheral, advertisedName?.ToString()));
    }

    public override void ConnectedPeripheral(CBCentralManager central, CBPeripheral peripheral) =>
        Find(peripheral)?.OnConnected();

    public override void FailedToConnectPeripheral(CBCentralManager central, CBPeripheral peripheral, NSError? error) =>
        Find(peripheral)?.OnConnectFailed(error?.LocalizedDescription);

    public override void DisconnectedPeripheral(CBCentralManager central, CBPeripheral peripheral, NSError? error) =>
        Find(peripheral)?.OnDisconnected(error?.LocalizedDescription);

    // Runs on the queue and returns the result to the caller.
    internal Task<T> OnQueue<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.DispatchAsync(() =>
        {
            try
            {
                done.TrySetResult(work());
            }
            catch (Exception error)
            {
                done.TrySetException(error);
            }
        });
        return done.Task;
    }

    private MacBluetoothDevice DeviceFor(CBPeripheral peripheral, string? advertisedName)
    {
        var id = peripheral.Identifier.AsString();
        if (!devices.TryGetValue(id, out var device))
        {
            device = new MacBluetoothDevice(this, peripheral, id);
            devices[id] = device;
        }
        device.UpdateName(advertisedName ?? peripheral.Name);
        return device;
    }

    private MacBluetoothDevice? Find(CBPeripheral peripheral) =>
        devices.GetValueOrDefault(peripheral.Identifier.AsString());
}
