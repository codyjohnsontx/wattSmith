using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Radios;
using WattSmith.Ftms.Gatt;

namespace WattSmith.Bluetooth.Windows;

// IBluetoothCentral on the Windows Bluetooth LE API. Not verified on hardware:
// it compiles and is type-checked in CI, but no Windows computer has run it
// against a trainer yet. It never pairs, as Microsoft advises for devices that
// work without pairing.
public sealed class WindowsBluetoothCentral : IBluetoothCentral
{
    private const double FindByScanMs = 10_000;

    private readonly object gate = new();
    // Keyed by Bluetooth address, so a device keeps one wrapper.
    private readonly Dictionary<ulong, WindowsBluetoothDevice> devices = [];

    // Windows has no permission prompt to wait for: Bluetooth is ready when the
    // default adapter supports Bluetooth LE and its radio is on.
    public async Task WaitReadyAsync(CancellationToken cancellationToken = default)
    {
        string? problem;
        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(cancellationToken);
            if (adapter is null)
            {
                problem = "This computer has no Bluetooth adapter.";
            }
            else if (!adapter.IsLowEnergySupported)
            {
                problem = "This computer's Bluetooth adapter does not support Bluetooth Low Energy.";
            }
            else
            {
                var radio = await adapter.GetRadioAsync().AsTask(cancellationToken);
                problem = radio?.State == RadioState.On
                    ? null
                    : "Bluetooth is off. Turn it on in Settings > Bluetooth & devices.";
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            problem = $"Windows could not report the Bluetooth state: {error.Message}";
        }
        if (problem is not null) throw new GattException(GattError.Unavailable, problem);
    }

    public async IAsyncEnumerable<IBluetoothDevice> ScanAsync(
        IReadOnlyList<Guid>? serviceFilter,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateUnbounded<IBluetoothDevice>();
        var reported = new HashSet<ulong>();
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };

        void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs e)
        {
            var device = DeviceFor(e.BluetoothAddress);
            device.UpdateName(e.Advertisement.LocalName);
            // With active scanning the name can come in a scan response that
            // lists no services, so the filter is checked per packet and a
            // device is reported once any of its packets matched.
            var matches = serviceFilter is not { Count: > 0 } || e.Advertisement.ServiceUuids.Any(serviceFilter.Contains);
            bool first;
            lock (gate) first = matches && reported.Add(e.BluetoothAddress);
            if (first) channel.Writer.TryWrite(device);
        }

        void OnStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs e)
        {
            if (e.Error == BluetoothError.Success)
            {
                channel.Writer.TryComplete();
                return;
            }
            channel.Writer.TryComplete(new GattException(GattError.Unavailable, e.Error switch
            {
                BluetoothError.RadioNotAvailable => "Bluetooth is off or this computer has no Bluetooth radio.",
                BluetoothError.DisabledByPolicy or BluetoothError.DisabledByUser =>
                    "Bluetooth is turned off for apps. Check Settings > Privacy & security > Radios.",
                _ => $"The Bluetooth scan stopped: {e.Error}.",
            }));
        }

        watcher.Received += OnReceived;
        watcher.Stopped += OnStopped;
        try
        {
            watcher.Start();
        }
        catch (Exception error)
        {
            throw new GattException(GattError.Unavailable, $"The Bluetooth scan did not start: {error.Message}");
        }
        try
        {
            while (true)
            {
                IBluetoothDevice device;
                try
                {
                    if (!await channel.Reader.WaitToReadAsync(cancellationToken)) yield break;
                    if (!channel.Reader.TryRead(out var next)) continue;
                    device = next;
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
            watcher.Received -= OnReceived;
            watcher.Stopped -= OnStopped;
            watcher.Stop();
        }
    }

    // FromBluetoothAddressAsync finds a device only when it is paired or in the
    // system cache, so when it finds nothing this scans for up to 10 s first.
    public async Task<IBluetoothDevice?> FindKnownDeviceAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!ulong.TryParse(id, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var address)) return null;
        using (var known = await WinRtErrors.Translate("Finding the trainer",
            () => BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask(cancellationToken)))
        {
            if (known is not null)
            {
                var device = DeviceFor(address);
                device.UpdateName(known.Name);
                return device;
            }
        }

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

    private WindowsBluetoothDevice DeviceFor(ulong address)
    {
        lock (gate)
        {
            if (!devices.TryGetValue(address, out var device))
            {
                device = new WindowsBluetoothDevice(address);
                devices[address] = device;
            }
            return device;
        }
    }
}
