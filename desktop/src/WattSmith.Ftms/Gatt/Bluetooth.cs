namespace WattSmith.Ftms.Gatt;

// The slice of a Bluetooth Low Energy stack the trainer layer uses. Each
// operating system gets one thin adapter behind these interfaces, and tests
// drive the layer with FakeFtmsDevice.

public readonly record struct CharacteristicProperties(
    bool Read,
    bool Write,
    bool WriteWithoutResponse,
    bool Notify,
    bool Indicate);

public sealed class GattValueChangedEventArgs(byte[] value) : EventArgs
{
    public byte[] Value { get; } = value;
}

public interface IGattCharacteristic
{
    Guid Uuid { get; }

    CharacteristicProperties Properties { get; }

    // Raised for every notification or indication once StartNotificationsAsync succeeded.
    event EventHandler<GattValueChangedEventArgs>? ValueChanged;

    Task<byte[]> ReadAsync(CancellationToken cancellationToken = default);

    Task WriteWithResponseAsync(ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default);

    // Turns on notifications, or indications for a characteristic that only
    // indicates (such as the Fitness Machine Control Point).
    Task StartNotificationsAsync(CancellationToken cancellationToken = default);

    Task StopNotificationsAsync(CancellationToken cancellationToken = default);
}

public interface IGattService
{
    Guid Uuid { get; }

    // Throws GattException with GattError.NotFound when the service lacks it.
    Task<IGattCharacteristic> GetCharacteristicAsync(Guid uuid, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<IGattCharacteristic>> GetCharacteristicsAsync(CancellationToken cancellationToken = default);
}

public interface IBluetoothDevice
{
    // Stable on this computer, so the app can reconnect without a scan picker.
    // A per-computer identifier on macOS, the Bluetooth address on Windows.
    string Id { get; }

    string? Name { get; }

    bool IsConnected { get; }

    // Raised when an established link drops, whatever the cause.
    event EventHandler? Disconnected;

    Task ConnectAsync(CancellationToken cancellationToken = default);

    void Disconnect();

    // Throws GattException with GattError.NotFound when the device lacks it.
    Task<IGattService> GetPrimaryServiceAsync(Guid uuid, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<IGattService>> GetPrimaryServicesAsync(CancellationToken cancellationToken = default);
}

public interface IBluetoothCentral
{
    // Completes when Bluetooth can be used, waiting while the user answers a
    // permission prompt. Throws GattException with GattError.Unavailable when
    // Bluetooth is off or not allowed.
    Task WaitReadyAsync(CancellationToken cancellationToken = default);

    // Nearby devices advertising any of serviceFilter, as they are found, until
    // cancelled. A null or empty filter lists every nearby device.
    IAsyncEnumerable<IBluetoothDevice> ScanAsync(
        IReadOnlyList<Guid>? serviceFilter,
        CancellationToken cancellationToken = default);

    // A device remembered by its Id from an earlier connection, or null when it
    // cannot be found.
    Task<IBluetoothDevice?> FindKnownDeviceAsync(string id, CancellationToken cancellationToken = default);
}

public enum GattError
{
    // The link is down, or the operation needs a connection.
    Disconnected,
    ConnectFailed,
    NotFound,
    // A write to an indicating characteristic before indications were turned on.
    NotSubscribed,
    // FTMS 4.16.3: a control point write while a procedure is in progress.
    ProcedureInProgress,
    // Bluetooth is off, missing, or the app has no permission to use it.
    Unavailable,
    // Any other error the operating system reported.
    Failed,
}

public sealed class GattException(GattError error, string message) : Exception(message)
{
    public GattError Error { get; } = error;
}
