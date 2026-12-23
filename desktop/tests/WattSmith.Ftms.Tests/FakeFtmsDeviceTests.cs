using WattSmith.Core.Timing;
using WattSmith.Ftms.Codec;
using WattSmith.Ftms.Gatt;

namespace WattSmith.Ftms.Tests;

public class FakeFtmsDeviceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<List<IndoorBikeData>> RecordIndoorBikeData(FakeFtmsDevice device)
    {
        var received = new List<IndoorBikeData>();
        var service = await device.GetPrimaryServiceAsync(Services.FitnessMachine, Token);
        var characteristic = await service.GetCharacteristicAsync(Characteristics.IndoorBikeData, Token);
        characteristic.ValueChanged += (_, e) => received.Add(IndoorBikeData.Decode(e.Value));
        await characteristic.StartNotificationsAsync(Token);
        return received;
    }

    private static async Task Connect(FakeFtmsDevice device, ManualClock clock)
    {
        var connecting = device.ConnectAsync(Token);
        clock.Advance(device.Options.ConnectDelayMs);
        await connecting;
    }

    [Fact]
    public async Task ASecondConnectLeavesTheLinkAsItIs()
    {
        var clock = new ManualClock();
        var device = new FakeFtmsDevice(clock);
        await Connect(device, clock);
        var received = await RecordIndoorBikeData(device);
        device.HasControl = true;

        await device.ConnectAsync(Token);
        clock.Advance(3000);

        Assert.True(device.HasControl);
        Assert.Equal(3, received.Count);
    }

    [Fact]
    public async Task ACancelledConnectNeverEstablishesALink()
    {
        var clock = new ManualClock();
        var device = new FakeFtmsDevice(clock);
        using var cancel = new CancellationTokenSource();
        var connecting = device.ConnectAsync(cancel.Token);
        cancel.Cancel();
        clock.Advance(1000);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        Assert.False(device.IsConnected);

        // A retry starts a fresh attempt rather than reusing the cancelled one.
        await Connect(device, clock);
        Assert.True(device.IsConnected);
    }

    [Fact]
    public async Task ReconnectingFromANotificationHandlerKeepsOneNotificationStream()
    {
        var clock = new ManualClock();
        var device = new FakeFtmsDevice(clock);
        await Connect(device, clock);
        var service = await device.GetPrimaryServiceAsync(Services.FitnessMachine, Token);
        var characteristic = await service.GetCharacteristicAsync(Characteristics.IndoorBikeData, Token);
        var received = 0;
        var dropped = false;
        characteristic.ValueChanged += (_, _) =>
        {
            received += 1;
            if (dropped) return;
            dropped = true;
            device.Disconnect();
        };
        await characteristic.StartNotificationsAsync(Token);
        clock.Advance(1000);
        Assert.Equal(1, received);

        await Connect(device, clock);
        await characteristic.StartNotificationsAsync(Token);
        clock.Advance(3000);

        Assert.Equal(4, received);
    }

    [Fact]
    public async Task StartingStoppedThenPedalingGivesFinitePower()
    {
        var clock = new ManualClock();
        var device = new FakeFtmsDevice(clock, new FakeFtmsOptions { CadenceRpm = 0 });
        await Connect(device, clock);
        var received = await RecordIndoorBikeData(device);

        device.CadenceRpm = 90;
        clock.Advance(10_000);

        Assert.All(received, data => Assert.InRange(data.PowerWatts!.Value, 0, 2000));
        Assert.True(received[^1].PowerWatts > 100);
    }
}
