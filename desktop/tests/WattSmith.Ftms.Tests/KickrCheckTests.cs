using WattSmith.Core.Timing;
using WattSmith.Ftms.Capture;
using WattSmith.Ftms.Check;
using WattSmith.Ftms.Codec;
using WattSmith.Ftms.Gatt;

namespace WattSmith.Ftms.Tests;

public class KickrCheckTests
{
    private sealed class Harness
    {
        public Harness(FakeFtmsOptions? trainerOptions = null, KickrCheckOptions? options = null)
        {
            Clock = new ManualClock();
            Trainer = new FakeFtmsDevice(Clock, trainerOptions);
            Central = FakeBluetoothCentral.WithTrainer(Clock, Trainer);
            Check = new KickrCheck(Central, Clock, options, "WattSmith tests",
                () => new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
            Rider = new FakeRider(Check, Trainer, Clock);
            Check.PromptChanged += (_, e) => Prompts.Add(e.Prompt);
            Check.LogAdded += (_, e) => Log.Add(e.Line);
        }

        public ManualClock Clock { get; }
        public FakeFtmsDevice Trainer { get; }
        public FakeBluetoothCentral Central { get; }
        public KickrCheck Check { get; }
        public FakeRider Rider { get; }
        public List<RiderPrompt> Prompts { get; } = [];
        public List<string> Log { get; } = [];

        // Runs the check on one thread, moving the clock 100 ms at a time.
        // Action runs each time the clock moves, for tests that change the fake mid-run.
        public KickrCheckResult Run(Action<Harness>? eachTick = null, CancellationTokenSource? stop = null) =>
            SingleThread.Run(async () =>
            {
                var run = Check.RunAsync(stop?.Token ?? TestContext.Current.CancellationToken);
                for (var tick = 0; !run.IsCompleted; tick++)
                {
                    Assert.True(tick < 100_000, "The check did not finish.");
                    // Let the check react to everything so far before time moves on.
                    await SingleThread.WhenIdle();
                    if (run.IsCompleted) break;
                    Clock.Advance(100);
                    eachTick?.Invoke(this);
                }
                return await run;
            });
    }

    private static string Step(KickrCheckResult result, int index) =>
        $"{result.Steps[index].Title}: {result.Steps[index].Status} {result.Steps[index].Detail}";

    [Fact]
    public void TheWholeScriptPassesOnTheFakeTrainer()
    {
        var h = new Harness();

        var result = h.Run();

        Assert.True(result.Passed, result.Report);
        Assert.All(result.Steps, s => Assert.Equal(CheckStatus.Passed, s.Status));
        Assert.Contains("0 to 2000 W in 1 W steps", result.Steps[3].Detail);
        Assert.Contains("Picked \"KICKR CORE FAKE\"", result.Steps[0].Detail);
    }

    [Fact]
    public void ItReconnectsAfterTheUnplugAndSends250WattsAgain()
    {
        var h = new Harness();

        var result = h.Run();

        Assert.Contains(RiderPrompt.Unplug, h.Prompts);
        Assert.Contains(RiderPrompt.PlugIn, h.Prompts);
        Assert.Contains("Reconnected", result.Steps[8].Detail);
        Assert.Equal(CheckStatus.Passed, result.Steps[9].Status);

        // Request Control, Start, 150 W, 250 W; after the reconnect Request
        // Control, Start and 250 W again; then the Reset that releases the trainer.
        var writes = h.Trainer.Writes.Select(w => Hex.ToHex(w)).ToList();
        Assert.Equal(["00", "07", "05 96 00", "05 fa 00", "00", "07", "05 fa 00", "01"], writes);
        Assert.Equal(250, h.Trainer.TargetWatts);
        Assert.False(h.Trainer.IsConnected);
        // The rider was not plugged back in at once, so at least one attempt failed.
        Assert.Contains(h.Log, line => line.Contains("Reconnect attempt 1 failed", StringComparison.Ordinal));
    }

    [Fact]
    public void TheCaptureRoundTripsThroughTheCaptureFormat()
    {
        var h = new Harness();

        var result = h.Run();

        var capture = CaptureFile.Parse(Assert.IsType<CaptureFile>(result.Capture).ToJson());
        Assert.Equal("KICKR CORE FAKE", capture.Device);
        Assert.Equal("fake-1.0", capture.DeviceInformation?.Firmware);
        Assert.Equal("WattSmith tests", capture.UserAgent);
        Assert.Equal("2026-12-22T12:00:00.000Z", capture.RecordedAt);
        var names = capture.Notifications.Select(n => n.Characteristic).ToHashSet();
        Assert.Superset(new HashSet<string>
        {
            CharacteristicName.IndoorBikeData,
            CharacteristicName.CyclingPowerMeasurement,
            CharacteristicName.CyclingPowerFeature,
            CharacteristicName.FitnessMachineFeature,
            CharacteristicName.SupportedPowerRange,
            CharacteristicName.ControlPointResponse,
            CharacteristicName.FitnessMachineStatus,
        }, names);
        foreach (var n in capture.Notifications) CharacteristicDecoders.Decode(n.Characteristic, Hex.FromHex(n.Hex));
        Assert.Equal("kickr-core-fake-1.0.json", CaptureFile.FileName(capture.DeviceInformation?.Firmware));
    }

    [Fact]
    public void TheReportListsEveryStepServicesAndTheLog()
    {
        var h = new Harness();

        var result = h.Run();

        Assert.StartsWith("WattSmith KICKR check report\nResult: passed\n", result.Report, StringComparison.Ordinal);
        Assert.Contains("1. Scan: passed", result.Report);
        Assert.Contains("10. Re-send 250 W: passed", result.Report);
        Assert.Contains("fitnessMachine (0x1826)", result.Report);
        Assert.Contains("  fitnessMachineControlPoint (0x2AD9): write, indicate", result.Report);
        Assert.Contains("Supported power range: 0 to 2000 W in 1 W steps", result.Report);
        Assert.Contains("Write Set Target Power: 05 fa 00.", result.Report);
    }

    [Fact]
    public void ShowEveryDeviceListsTheOtherDeviceAndStillPicksTheTrainer()
    {
        var h = new Harness(options: new KickrCheckOptions { ShowEveryDevice = true });

        var result = h.Run();

        Assert.True(result.Passed);
        Assert.Contains("2 device(s) seen", result.Steps[0].Detail);
        Assert.Contains(h.Log, line => line.Contains("Found \"Headphones\"", StringComparison.Ordinal));
    }

    [Fact]
    public void AStoppedFlywheelIsRetriedUntilTheRiderPedals()
    {
        var h = new Harness(new FakeFtmsOptions { CadenceRpm = 0 });
        var asked = false;

        var result = h.Run(eachTick: x =>
        {
            // The rider starts pedaling 5 s after being asked.
            if (!asked && x.Prompts.Contains(RiderPrompt.Pedal))
            {
                asked = true;
                x.Clock.SetTimeout(() => x.Trainer.CadenceRpm = 90, 5_000);
            }
        });

        Assert.True(result.Passed, Step(result, 5));
        Assert.Contains(RiderPrompt.Pedal, h.Prompts);
    }

    [Fact]
    public void ATrainerThatNeverDropsTheLinkFailsTheUnplugStepAndSkipsTheRest()
    {
        var h = new Harness(options: new KickrCheckOptions { UnplugTimeoutMs = 5_000 });
        h.Rider.UnplugAfterMs = double.MaxValue;

        var result = h.Run();

        Assert.False(result.Passed);
        Assert.Equal(CheckStatus.Failed, result.Steps[7].Status);
        Assert.Contains("did not drop", result.Steps[7].Detail);
        Assert.Equal(CheckStatus.Skipped, result.Steps[8].Status);
        Assert.Equal(CheckStatus.Skipped, result.Steps[9].Status);
        Assert.Contains("01", h.Trainer.Writes.Select(w => Hex.ToHex(w)).Last());
    }

    [Fact]
    public void ATrainerThatNeverComesBackFailsTheReconnect()
    {
        var h = new Harness(options: new KickrCheckOptions { ReconnectTimeoutMs = 30_000 });
        h.Rider.OutageMs = double.MaxValue;

        var result = h.Run();

        Assert.Equal(CheckStatus.Failed, result.Steps[8].Status);
        Assert.Contains("Did not reconnect within 30.0 s", result.Steps[8].Detail);
        Assert.NotNull(result.Capture);
    }

    [Fact]
    public void ControlHeldByAnotherAppFailsTakeControl()
    {
        var h = new Harness();
        h.Trainer.ControlHeldElsewhere = true;

        var result = h.Run();

        Assert.Equal(CheckStatus.Failed, result.Steps[4].Status);
        Assert.Contains("control not permitted", result.Steps[4].Detail);
        Assert.Equal(CheckStatus.Skipped, result.Steps[5].Status);
    }

    [Fact]
    public void NoTrainerInRangeFailsTheScan()
    {
        var clock = new ManualClock();
        var check = new KickrCheck(new FakeBluetoothCentral(clock, []), clock, new KickrCheckOptions { ScanTimeoutMs = 2_000 });

        var result = SingleThread.Run(async () =>
        {
            var run = check.RunAsync(TestContext.Current.CancellationToken);
            while (!run.IsCompleted)
            {
                await SingleThread.WhenIdle();
                if (!run.IsCompleted) clock.Advance(100);
            }
            return await run;
        });

        Assert.Equal(CheckStatus.Failed, result.Steps[0].Status);
        Assert.Contains("No trainer advertising the Fitness Machine service", result.Steps[0].Detail);
        Assert.Null(result.Capture);
    }

    [Fact]
    public void PowerThatDoesNotFollowTheTargetIsAWarning()
    {
        // A trainer that stays at its free-ride power: never reaches the targets.
        var h = new Harness(new FakeFtmsOptions { ErgTimeConstantMs = 10_000_000 });

        var result = h.Run();

        Assert.Equal(CheckStatus.Warning, result.Steps[5].Status);
        Assert.Contains("Outside 15 W of the target", result.Steps[5].Detail);
        Assert.True(result.Passed);
    }

    [Fact]
    public void StoppingTheCheckSkipsTheRemainingStepsAndReleasesTheTrainer()
    {
        var h = new Harness();
        using var stop = new CancellationTokenSource();

        var result = h.Run(eachTick: x =>
        {
            if (x.Check.Steps[5].Status == CheckStatus.Running && x.Prompts.Contains(RiderPrompt.KeepPedaling)) stop.Cancel();
        }, stop);

        Assert.False(result.Passed);
        Assert.Equal(CheckStatus.Skipped, result.Steps[5].Status);
        Assert.Equal("01", Hex.ToHex(h.Trainer.Writes[^1]));
        Assert.False(h.Trainer.IsConnected);
    }
}
