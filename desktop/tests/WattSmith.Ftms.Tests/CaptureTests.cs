using WattSmith.Core.Timing;
using WattSmith.Ftms.Capture;
using WattSmith.Ftms.Codec;
using WattSmith.Ftms.Gatt;

namespace WattSmith.Ftms.Tests;

// Ported from capture.test.ts on the fm/ws-pr4-bluetooth branch.
public class CaptureTests
{
    [Fact]
    public void NamesFilesSoTheRecordedCaptureTestPicksThemUp()
    {
        foreach (var firmware in new[] { "4.2.1", "4.2.1 (build 7)", null })
        {
            Assert.Matches(CaptureFile.FileNamePattern, CaptureFile.FileName(firmware));
        }
        Assert.Equal("kickr-core-4.2.1_build_7_.json", CaptureFile.FileName("4.2.1 (build 7)"));
        Assert.Equal("kickr-core-unknown.json", CaptureFile.FileName(null));
        // A browser's duplicate-download suffix still matches.
        Assert.Matches(CaptureFile.FileNamePattern, "kickr-core-4.2.1 (1).json");
    }

    // The TypeScript test records through the trainer layer, which arrives in a
    // later step; this one records the same reads, indications and
    // notifications straight from the fake trainer through the Bluetooth interface.
    [Fact]
    public async Task RecordsWhatATrainerSendsIntoAFileTheTestsCanDecode()
    {
        var clock = new ManualClock();
        var device = new FakeFtmsDevice(clock, new FakeFtmsOptions { WithWahooCharacteristic = false });
        var recorder = new CaptureRecorder(clock.NowMs);

        var connecting = device.ConnectAsync(TestContext.Current.CancellationToken);
        clock.Advance(100);
        await connecting;

        var ftms = await device.GetPrimaryServiceAsync(Services.FitnessMachine, TestContext.Current.CancellationToken);
        var cps = await device.GetPrimaryServiceAsync(Services.CyclingPower, TestContext.Current.CancellationToken);
        async Task<IGattCharacteristic> Get(IGattService service, Guid uuid) =>
            await service.GetCharacteristicAsync(uuid, TestContext.Current.CancellationToken);

        foreach (var (service, uuid, name) in new[]
        {
            (ftms, Characteristics.FitnessMachineFeature, CharacteristicName.FitnessMachineFeature),
            (ftms, Characteristics.SupportedPowerRange, CharacteristicName.SupportedPowerRange),
            (cps, Characteristics.CyclingPowerFeature, CharacteristicName.CyclingPowerFeature),
        })
        {
            recorder.Add(name, await (await Get(service, uuid)).ReadAsync(TestContext.Current.CancellationToken), clock.NowMs);
        }
        foreach (var (service, uuid, name) in new[]
        {
            (ftms, Characteristics.FitnessMachineControlPoint, CharacteristicName.ControlPointResponse),
            (ftms, Characteristics.IndoorBikeData, CharacteristicName.IndoorBikeData),
            (cps, Characteristics.CyclingPowerMeasurement, CharacteristicName.CyclingPowerMeasurement),
        })
        {
            var characteristic = await Get(service, uuid);
            characteristic.ValueChanged += (_, e) => recorder.Add(name, e.Value, clock.NowMs);
            await characteristic.StartNotificationsAsync(TestContext.Current.CancellationToken);
        }

        var controlPoint = await Get(ftms, Characteristics.FitnessMachineControlPoint);
        await controlPoint.WriteWithResponseAsync(ControlPointCommands.RequestControl(), TestContext.Current.CancellationToken);
        clock.Advance(100);
        await controlPoint.WriteWithResponseAsync(ControlPointCommands.StartOrResume(), TestContext.Current.CancellationToken);
        clock.Advance(3000);

        var json = recorder.ToFile(device.Name, new DeviceInformation { Firmware = "fake-1.0" }, "2026-09-27T00:00:00.000Z", "test").ToJson();
        var capture = CaptureFile.Parse(json);
        Assert.Equal(
            new HashSet<string>
            {
                CharacteristicName.FitnessMachineFeature,
                CharacteristicName.SupportedPowerRange,
                CharacteristicName.CyclingPowerFeature,
                CharacteristicName.ControlPointResponse,
                CharacteristicName.IndoorBikeData,
                CharacteristicName.CyclingPowerMeasurement,
            },
            capture.Notifications.Select(n => n.Characteristic).ToHashSet());
        foreach (var notification in capture.Notifications)
        {
            CharacteristicDecoders.Decode(notification.Characteristic, Hex.FromHex(notification.Hex));
        }
        Assert.Equal("KICKR CORE FAKE", capture.Device);
        Assert.Equal("fake-1.0", capture.DeviceInformation?.Firmware);
    }

    [Fact]
    public void RejectsCapturesTheRecorderWouldNotWrite()
    {
        var empty = Assert.Throws<FormatException>(() => CaptureFile.Parse("""{ "notifications": [] }"""));
        Assert.Contains("no notifications", empty.Message);
        var malformed = Assert.Throws<FormatException>(() => CaptureFile.Parse(
            """{ "notifications": [{ "characteristic": "wahooTrainer", "hex": "01", "tMs": 0 }] }"""));
        Assert.Contains("malformed", malformed.Message);
    }
}
