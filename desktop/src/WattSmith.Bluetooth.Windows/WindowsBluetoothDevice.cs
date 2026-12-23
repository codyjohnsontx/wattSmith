using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using WattSmith.Ftms.Gatt;
using GattValueChangedEventArgs = WattSmith.Ftms.Gatt.GattValueChangedEventArgs;

namespace WattSmith.Bluetooth.Windows;

internal sealed class WindowsBluetoothDevice(ulong address) : IBluetoothDevice
{
    private readonly object gate = new();
    private BluetoothLEDevice? device;
    private GattSession? session;
    private IReadOnlyList<WindowsGattService>? services;
    private bool connected;
    private volatile string? name;

    public event EventHandler? Disconnected;

    // The Bluetooth address, as 12 hex digits.
    public string Id { get; } = address.ToString("X12", CultureInfo.InvariantCulture);

    public string? Name => name;

    public bool IsConnected
    {
        get
        {
            lock (gate) return connected;
        }
    }

    internal void UpdateName(string? value)
    {
        if (!string.IsNullOrEmpty(value)) name = value;
    }

    // Listing services uncached is what makes Windows connect.
    public Task ConnectAsync(CancellationToken cancellationToken = default) => WinRtErrors.Translate("Connecting", async () =>
    {
        if (IsConnected) return;
        var opened = device ?? await OpenAsync(cancellationToken);
        var result = await opened.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask(cancellationToken);
        if (result.Status != GattCommunicationStatus.Success)
        {
            throw new GattException(GattError.ConnectFailed, $"Listing services failed: {Describe(result.Status, result.ProtocolError)}.");
        }
        ReplaceServices(result.Services.Select(s => new WindowsGattService(s)).ToList());
        lock (gate) connected = opened.ConnectionStatus == BluetoothConnectionStatus.Connected;
        if (!IsConnected) throw new GattException(GattError.ConnectFailed, "Windows listed the services but reports no link.");
    });

    // Opens the device and a GATT session that asks Windows to keep the link up.
    private async Task<BluetoothLEDevice> OpenAsync(CancellationToken cancellationToken)
    {
        var opened = await BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask(cancellationToken)
            ?? throw new GattException(GattError.ConnectFailed, "Windows could not find the trainer.");
        try
        {
            var opening = await GattSession.FromDeviceIdAsync(opened.BluetoothDeviceId).AsTask(cancellationToken);
            opening.MaintainConnection = true;
            UpdateName(opened.Name);
            opened.ConnectionStatusChanged += OnConnectionStatusChanged;
            lock (gate)
            {
                device = opened;
                session = opening;
            }
            return opened;
        }
        catch
        {
            opened.Dispose();
            throw;
        }
    }

    public void Disconnect()
    {
        BluetoothLEDevice? closing;
        GattSession? closingSession;
        bool wasConnected;
        lock (gate)
        {
            closing = device;
            closingSession = session;
            wasConnected = connected;
            device = null;
            session = null;
            connected = false;
        }
        if (closing is not null) closing.ConnectionStatusChanged -= OnConnectionStatusChanged;
        // Windows closes the link once nothing holds the device open, and each
        // listed service holds it too.
        ReplaceServices(null);
        if (closingSession is not null)
        {
            closingSession.MaintainConnection = false;
            closingSession.Dispose();
        }
        closing?.Dispose();
        if (wasConnected) Disconnected?.Invoke(this, EventArgs.Empty);
    }

    public async Task<IGattService> GetPrimaryServiceAsync(Guid uuid, CancellationToken cancellationToken = default)
    {
        var all = await GetPrimaryServicesAsync(cancellationToken);
        return all.FirstOrDefault(s => s.Uuid == uuid)
            ?? throw new GattException(GattError.NotFound, $"No service {BluetoothUuids.Describe(uuid)}.");
    }

    public Task<IReadOnlyList<IGattService>> GetPrimaryServicesAsync(CancellationToken cancellationToken = default) =>
        WinRtErrors.Translate<IReadOnlyList<IGattService>>("Listing services", async () =>
        {
            BluetoothLEDevice? opened;
            lock (gate)
            {
                if (!connected) throw new GattException(GattError.Disconnected, "The trainer is not connected.");
                if (services is not null) return services;
                opened = device;
            }
            var result = await opened!.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask(cancellationToken);
            Check(result.Status, result.ProtocolError, "Listing services");
            var list = result.Services.Select(s => new WindowsGattService(s)).ToList();
            ReplaceServices(list);
            return list;
        });

    private void ReplaceServices(IReadOnlyList<WindowsGattService>? next)
    {
        IReadOnlyList<WindowsGattService>? old;
        lock (gate)
        {
            old = services;
            services = next;
        }
        foreach (var service in old ?? []) service.Dispose();
    }

    // With MaintainConnection Windows reconnects by itself when the trainer
    // returns; the next ConnectAsync then finds the link up and lists services again.
    private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        if (sender.ConnectionStatus == BluetoothConnectionStatus.Connected) return;
        bool dropped;
        lock (gate)
        {
            dropped = connected;
            connected = false;
        }
        ReplaceServices(null);
        if (dropped) Disconnected?.Invoke(this, EventArgs.Empty);
    }

    internal static void Check(GattCommunicationStatus status, byte? protocolError, string what)
    {
        if (status == GattCommunicationStatus.Success) return;
        var message = $"{what} failed: {Describe(status, protocolError)}.";
        throw status switch
        {
            GattCommunicationStatus.Unreachable => new GattException(GattError.Disconnected, message),
            GattCommunicationStatus.ProtocolError when protocolError == 0xFD => new GattException(GattError.NotSubscribed, message),
            GattCommunicationStatus.ProtocolError when protocolError == 0xFE => new GattException(GattError.ProcedureInProgress, message),
            _ => new GattException(GattError.Failed, message),
        };
    }

    private static string Describe(GattCommunicationStatus status, byte? protocolError) =>
        protocolError is { } code ? $"{status} (ATT error 0x{code:X2})" : status.ToString();
}

internal sealed class WindowsGattService(GattDeviceService service) : IGattService, IDisposable
{
    private IReadOnlyList<IGattCharacteristic>? characteristics;

    public Guid Uuid { get; } = service.Uuid;

    public void Dispose() => service.Dispose();

    public async Task<IGattCharacteristic> GetCharacteristicAsync(Guid uuid, CancellationToken cancellationToken = default)
    {
        var all = await GetCharacteristicsAsync(cancellationToken);
        return all.FirstOrDefault(c => c.Uuid == uuid)
            ?? throw new GattException(GattError.NotFound, $"No characteristic {BluetoothUuids.Describe(uuid)}.");
    }

    public Task<IReadOnlyList<IGattCharacteristic>> GetCharacteristicsAsync(CancellationToken cancellationToken = default) =>
        WinRtErrors.Translate<IReadOnlyList<IGattCharacteristic>>("Listing characteristics", async () =>
        {
            if (characteristics is { } cached) return cached;
            var result = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(cancellationToken);
            WindowsBluetoothDevice.Check(result.Status, result.ProtocolError, "Listing characteristics");
            var list = result.Characteristics.Select(c => (IGattCharacteristic)new WindowsGattCharacteristic(c)).ToList();
            characteristics = list;
            return list;
        });
}

internal sealed class WindowsGattCharacteristic : IGattCharacteristic
{
    private readonly GattCharacteristic characteristic;

    public WindowsGattCharacteristic(GattCharacteristic characteristic)
    {
        this.characteristic = characteristic;
        Uuid = characteristic.Uuid;
        var p = characteristic.CharacteristicProperties;
        Properties = new CharacteristicProperties(
            p.HasFlag(GattCharacteristicProperties.Read),
            p.HasFlag(GattCharacteristicProperties.Write),
            p.HasFlag(GattCharacteristicProperties.WriteWithoutResponse),
            p.HasFlag(GattCharacteristicProperties.Notify),
            p.HasFlag(GattCharacteristicProperties.Indicate));
        characteristic.ValueChanged += (_, e) =>
            ValueChanged?.Invoke(this, new GattValueChangedEventArgs(e.CharacteristicValue.ToArray()));
    }

    public event EventHandler<GattValueChangedEventArgs>? ValueChanged;

    public Guid Uuid { get; }

    public CharacteristicProperties Properties { get; }

    public Task<byte[]> ReadAsync(CancellationToken cancellationToken = default) => WinRtErrors.Translate("Read", async () =>
    {
        var result = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(cancellationToken);
        WindowsBluetoothDevice.Check(result.Status, result.ProtocolError, "Read");
        return result.Value.ToArray();
    });

    public Task WriteWithResponseAsync(ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default) =>
        WinRtErrors.Translate("Write", async () =>
        {
            var result = await characteristic
                .WriteValueWithResultAsync(value.ToArray().AsBuffer(), GattWriteOption.WriteWithResponse)
                .AsTask(cancellationToken);
            WindowsBluetoothDevice.Check(result.Status, result.ProtocolError, "Write");
        });

    // Notifications where the characteristic offers them, indications otherwise
    // (the Fitness Machine Control Point only indicates).
    public Task StartNotificationsAsync(CancellationToken cancellationToken = default) =>
        WriteConfigurationAsync(Properties.Notify
            ? GattClientCharacteristicConfigurationDescriptorValue.Notify
            : GattClientCharacteristicConfigurationDescriptorValue.Indicate, cancellationToken);

    public Task StopNotificationsAsync(CancellationToken cancellationToken = default) =>
        WriteConfigurationAsync(GattClientCharacteristicConfigurationDescriptorValue.None, cancellationToken);

    private Task WriteConfigurationAsync(GattClientCharacteristicConfigurationDescriptorValue value, CancellationToken cancellationToken) =>
        WinRtErrors.Translate("Subscribing", async () =>
        {
            var result = await characteristic
                .WriteClientCharacteristicConfigurationDescriptorWithResultAsync(value)
                .AsTask(cancellationToken);
            WindowsBluetoothDevice.Check(result.Status, result.ProtocolError, "Subscribing");
        });
}

// Windows reports a closed device or a switched-off radio as a COMException or
// an ObjectDisposedException. Callers of the Bluetooth interface expect GattException.
internal static class WinRtErrors
{
    public static async Task<T> Translate<T>(string what, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception error) when (error is not (OperationCanceledException or GattException))
        {
            throw new GattException(GattError.Failed, $"{what} failed: {error.Message}");
        }
    }

    public static Task Translate(string what, Func<Task> call) => Translate(what, async () =>
    {
        await call();
        return true;
    });
}
