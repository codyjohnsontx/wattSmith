using System.Runtime.CompilerServices;
using System.Threading.Channels;
using WattSmith.Core.Timing;
using WattSmith.Ftms.Gatt;

namespace WattSmith.Ftms;

// A device a FakeBluetoothCentral advertises, with the services it advertises.
public sealed record FakeAdvertisement(IBluetoothDevice Device, IReadOnlyList<Guid> AdvertisedServices);

// A software Bluetooth central for tests. A scan reports each advertisement once,
// AdvertiseIntervalMs apart in list order, on the injected clock.
public sealed class FakeBluetoothCentral(IClock clock, IReadOnlyList<FakeAdvertisement> advertisements) : IBluetoothCentral
{
    public double AdvertiseIntervalMs { get; set; } = 300;

    // What WaitReadyAsync waits for. Fault it to act as a Mac with Bluetooth off.
    public Task Ready { get; set; } = Task.CompletedTask;

    // A FakeFtmsDevice advertising the Fitness Machine service, next to a
    // device that is not a trainer, as a "show every device" scan would see.
    public static FakeBluetoothCentral WithTrainer(IClock clock, FakeFtmsDevice trainer) =>
        new(clock,
        [
            new FakeAdvertisement(new FakeOtherDevice("fake-headphones", "Headphones"), []),
            new FakeAdvertisement(trainer,
                trainer.Options.WithFtms ? [Services.FitnessMachine, Services.CyclingPower] : [Services.CyclingPower]),
        ]);

    public Task WaitReadyAsync(CancellationToken cancellationToken = default) => Ready.WaitAsync(cancellationToken);

    public async IAsyncEnumerable<IBluetoothDevice> ScanAsync(
        IReadOnlyList<Guid>? serviceFilter,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateUnbounded<IBluetoothDevice>();
        var handles = new List<long>();
        var delay = 0.0;
        foreach (var advertisement in advertisements)
        {
            delay += AdvertiseIntervalMs;
            if (serviceFilter is { Count: > 0 } && !advertisement.AdvertisedServices.Any(serviceFilter.Contains)) continue;
            handles.Add(clock.SetTimeout(() => channel.Writer.TryWrite(advertisement.Device), delay));
        }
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
                    // A scan ends when it is cancelled.
                    yield break;
                }
                yield return device;
            }
        }
        finally
        {
            foreach (var handle in handles) clock.ClearTimeout(handle);
        }
    }

    public Task<IBluetoothDevice?> FindKnownDeviceAsync(string id, CancellationToken cancellationToken = default) =>
        Task.FromResult(advertisements.Select(a => a.Device).FirstOrDefault(d => d.Id == id));
}

// A nearby device that is not a trainer: it never connects.
public sealed class FakeOtherDevice(string id, string? name) : IBluetoothDevice
{
    public string Id { get; } = id;

    public string? Name { get; } = name;

    public bool IsConnected => false;

    public event EventHandler? Disconnected
    {
        add { }
        remove { }
    }

    public Task ConnectAsync(CancellationToken cancellationToken = default) =>
        Task.FromException(new GattException(GattError.ConnectFailed, "Fake device does not accept connections."));

    public void Disconnect()
    {
    }

    public Task<IGattService> GetPrimaryServiceAsync(Guid uuid, CancellationToken cancellationToken = default) =>
        Task.FromException<IGattService>(new GattException(GattError.Disconnected, "Not connected."));

    public Task<IReadOnlyList<IGattService>> GetPrimaryServicesAsync(CancellationToken cancellationToken = default) =>
        Task.FromException<IReadOnlyList<IGattService>>(new GattException(GattError.Disconnected, "Not connected."));
}
