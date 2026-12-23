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

    [Theory]
    [InlineData("KICKR", true)]
    [InlineData("Not nearby", false)]
    public void OtherNearbyDevicesAreShownButNotSaved(string trainerNameHint, bool picksTheTrainer)
    {
        var h = new Harness(options: new KickrCheckOptions { ShowEveryDevice = true, TrainerNameHint = trainerNameHint });
        var root = Path.Combine(Path.GetTempPath(), "wattsmith-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            var result = h.Run();
            var saved = KickrCheckFiles.Save(result, root);

            Assert.Contains(h.Log, line => line.Contains("Headphones", StringComparison.Ordinal)
                && line.Contains("fake-headphones", StringComparison.Ordinal));
            var report = File.ReadAllText(saved.ReportPath);
            Assert.Contains(picksTheTrainer ? "2 device(s) seen" : "2 nearby device(s) seen", report);
            Assert.Equal(picksTheTrainer, report.Contains("KICKR CORE FAKE", StringComparison.Ordinal));
            Assert.Equal(picksTheTrainer, report.Contains(h.Trainer.Id, StringComparison.Ordinal));
            Assert.Equal(picksTheTrainer, saved.CapturePath is not null);
            if (saved.CapturePath is { } capturePath)
            {
                Assert.Equal("KICKR CORE FAKE", CaptureFile.Parse(File.ReadAllText(capturePath)).Device);
            }
            foreach (var file in Directory.GetFiles(root))
            {
                Assert.DoesNotContain("headphones", File.ReadAllText(file), StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AStoppedFlywheelIsRetriedUntilTheRiderPedals()
    {
        var h = new Harness(new FakeFtmsOptions { CadenceRpm = 0 });
        var asked = false;

        var result = h.Run(eachTick: x =>
        {
            // The rider starts only after the check stopped waiting and sent the target.
            if (!asked && x.Prompts.Contains(RiderPrompt.Pedal))
            {
                asked = true;
                x.Clock.SetTimeout(() => x.Trainer.CadenceRpm = 90, x.Check.Options.PedalTimeoutMs + 5_000);
            }
        });

        Assert.True(result.Passed, Step(result, 5));
        Assert.Contains("Accepted on attempt", result.Steps[5].Detail);
        Assert.True(h.Trainer.Writes.Count(w => Hex.ToHex(w) == "05 96 00") > 1);
    }

    [Fact]
    public void ATrainerThatSendsNoCadenceCanStillPass()
    {
        var h = new Harness(new FakeFtmsOptions { WithCadence = false });

        var result = h.Run();

        Assert.True(result.Passed, result.Report);
        foreach (var hold in new[] { 5, 6, 9 })
        {
            Assert.Contains("cadence not reported", result.Steps[hold].Detail);
            Assert.DoesNotContain("No pedaling seen", result.Steps[hold].Detail);
        }
    }

    [Fact]
    public void WithoutCadenceARiderWhoHasNotStartedIsStillAskedToPedal()
    {
        var h = new Harness(new FakeFtmsOptions { WithCadence = false, CadenceRpm = 0 });
        var asked = false;

        var result = h.Run(eachTick: x =>
        {
            if (!asked && x.Prompts.Contains(RiderPrompt.Pedal))
            {
                asked = true;
                x.Clock.SetTimeout(() => x.Trainer.CadenceRpm = 90, 5_000);
            }
        });

        Assert.True(result.Passed, result.Report);
        Assert.Single(h.Trainer.Writes, w => Hex.ToHex(w) == "05 96 00");
    }

    [Fact]
    public void AfterTheReconnectTheRiderIsAskedToPedalBeforeTheTargetIsSent()
    {
        var h = new Harness();
        var back = false;

        var result = h.Run(eachTick: x =>
        {
            // The rider gets off to pull the cable, and pedals again 5 s after
            // being asked to.
            if (!x.Trainer.PoweredOn) x.Trainer.CadenceRpm = 0;
            if (!back && x.Prompts.Contains(RiderPrompt.PlugIn) && x.Prompts[^1] == RiderPrompt.Pedal)
            {
                back = true;
                x.Clock.SetTimeout(() => x.Trainer.CadenceRpm = 90, 5_000);
            }
        });

        Assert.True(result.Passed, result.Report);
        Assert.True(back);
        // One 250 W write after the reconnect: none was sent to a stopped flywheel.
        Assert.Equal(["00", "07", "05 96 00", "05 fa 00", "00", "07", "05 fa 00", "01"],
            h.Trainer.Writes.Select(w => Hex.ToHex(w)).ToList());
    }

    [Fact]
    public void LostControlIsWonBackOnceWithoutAskingTheRiderToPedal()
    {
        var h = new Harness();
        var taken = false;
        h.Check.LogAdded += (_, e) =>
        {
            if (taken || !e.Line.Contains("Write Set Target Power: 05 fa 00", StringComparison.Ordinal)) return;
            taken = true;
            h.Trainer.HasControl = false;
        };

        var result = h.Run();

        Assert.True(result.Passed, result.Report);
        Assert.Contains("Accepted on attempt 2", result.Steps[6].Detail);
        Assert.Equal(["00", "07", "05 96 00", "05 fa 00", "00", "05 fa 00"],
            h.Trainer.Writes.Take(6).Select(w => Hex.ToHex(w)).ToList());
        var untilUnplug = h.Prompts.SkipWhile(p => p != RiderPrompt.KeepPedaling).TakeWhile(p => p != RiderPrompt.Unplug);
        Assert.DoesNotContain(RiderPrompt.Pedal, untilUnplug);
    }

    [Fact]
    public void ControlLostAgainFailsWithTheRightCause()
    {
        var h = new Harness();
        h.Check.LogAdded += (_, e) =>
        {
            if (e.Line.Contains("Write Set Target Power: 05 fa 00", StringComparison.Ordinal)) h.Trainer.HasControl = false;
        };

        var result = h.Run();

        Assert.Equal(CheckStatus.Failed, result.Steps[6].Status);
        Assert.Contains("Control was lost again", result.Steps[6].Detail);
        Assert.DoesNotContain("flywheel", result.Steps[6].Detail);
        Assert.Equal(2, h.Trainer.Writes.Count(w => Hex.ToHex(w) == "05 fa 00"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BluetoothThatIsOffIsReportedHoweverLongReadinessTakes(bool showEveryDevice)
    {
        var h = new Harness(options: new KickrCheckOptions { ShowEveryDevice = showEveryDevice });
        var ready = new TaskCompletionSource();
        h.Central.Ready = ready.Task;
        // Longer than either scan window.
        h.Clock.SetTimeout(() => ready.SetException(new GattException(GattError.Unavailable, "Bluetooth is off.")), 40_000);

        var result = h.Run();

        Assert.Equal(CheckStatus.Failed, result.Steps[0].Status);
        Assert.Contains("Bluetooth is off.", result.Steps[0].Detail);
    }

    [Fact]
    public void ASlowPermissionAnswerDoesNotUseUpTheScan()
    {
        var h = new Harness(options: new KickrCheckOptions { ShowEveryDevice = true });
        var ready = new TaskCompletionSource();
        h.Central.Ready = ready.Task;
        h.Clock.SetTimeout(ready.SetResult, 40_000);

        var result = h.Run();

        Assert.True(result.Passed, result.Report);
    }

    [Fact]
    public void AnAdapterErrorWhileReleasingStillGivesAReport()
    {
        var clock = new ManualClock();
        var trainer = new FakeFtmsDevice(clock);
        var central = new FakeBluetoothCentral(clock,
            [new FakeAdvertisement(new ThrowsOnDisconnect(trainer), [Services.FitnessMachine])]);
        var check = new KickrCheck(central, clock);
        _ = new FakeRider(check, trainer, clock);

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

        Assert.True(result.Passed, result.Report);
        Assert.NotNull(result.Capture);
        Assert.Contains("Disconnecting failed: The radio went away.", result.Report);
    }

    // A trainer whose adapter fails with an exception of its own on Disconnect.
    private sealed class ThrowsOnDisconnect(FakeFtmsDevice inner) : IBluetoothDevice
    {
        public event EventHandler? Disconnected
        {
            add => inner.Disconnected += value;
            remove => inner.Disconnected -= value;
        }

        public string Id => inner.Id;

        public string? Name => inner.Name;

        public bool IsConnected => inner.IsConnected;

        public Task ConnectAsync(CancellationToken cancellationToken = default) => inner.ConnectAsync(cancellationToken);

        public void Disconnect() => throw new InvalidOperationException("The radio went away.");

        public Task<IGattService> GetPrimaryServiceAsync(Guid uuid, CancellationToken cancellationToken = default) =>
            inner.GetPrimaryServiceAsync(uuid, cancellationToken);

        public Task<IReadOnlyList<IGattService>> GetPrimaryServicesAsync(CancellationToken cancellationToken = default) =>
            inner.GetPrimaryServicesAsync(cancellationToken);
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
    public void ALinkThatDropsWhileWaitingForPedalingFailsAtOnce()
    {
        var h = new Harness(new FakeFtmsOptions { CadenceRpm = 0 });
        double? droppedAt = null;

        var result = h.Run(eachTick: x =>
        {
            if (droppedAt is null && x.Prompts.Contains(RiderPrompt.Pedal))
            {
                droppedAt = x.Clock.NowMs;
                x.Trainer.PowerOff();
            }
        });

        Assert.Equal(CheckStatus.Failed, result.Steps[5].Status);
        Assert.Contains("The link dropped while waiting for the rider to pedal", result.Steps[5].Detail);
        // It fails within a poll, not after the 60 s pedal wait.
        Assert.True(h.Clock.NowMs - droppedAt < 10_000, $"Failed {h.Clock.NowMs - droppedAt} ms after the drop.");
    }

    [Fact]
    public void SettlingIsJudgedOnAFullThreeSecondWindow()
    {
        // A trainer that reaches the target within its first reading.
        var h = new Harness(new FakeFtmsOptions { ErgTimeConstantMs = 1 });

        var result = h.Run();

        var detail = result.Steps[5].Detail;
        var match = System.Text.RegularExpressions.Regex.Match(detail, @"within 15 W of 150 W after ([0-9.]+) s");
        Assert.True(match.Success, detail);
        Assert.True(double.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) >= 3.0, detail);
    }

    [Fact]
    public void TakingControlBackAfterTheLimitFailsTheReconnect()
    {
        // Slow answers make the commands after the reconnect run past the limit.
        var h = new Harness(new FakeFtmsOptions { ResponseDelayMs = 2_500 },
            new KickrCheckOptions { ReconnectTimeoutMs = 15_000 });

        var result = h.Run();

        Assert.Equal(CheckStatus.Failed, result.Steps[8].Status);
        Assert.Contains("past the 15.0 s limit", result.Steps[8].Detail);
        Assert.Equal(CheckStatus.Skipped, result.Steps[9].Status);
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
    public void ControlTakenByAnotherAppDuringTheOutageIsNamedAsTheCause()
    {
        var h = new Harness(options: new KickrCheckOptions { ReconnectTimeoutMs = 30_000 });

        var result = h.Run(eachTick: x =>
        {
            if (!x.Trainer.PoweredOn) x.Trainer.ControlHeldElsewhere = true;
        });

        Assert.Equal(CheckStatus.Failed, result.Steps[8].Status);
        Assert.Contains("Reconnected, but could not take control again", result.Steps[8].Detail);
        Assert.Contains("control not permitted", result.Steps[8].Detail);
        Assert.DoesNotContain("Did not reconnect", result.Steps[8].Detail);
        Assert.Equal(CheckStatus.Skipped, result.Steps[9].Status);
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
        Assert.False(result.Passed);
        Assert.Contains("\nResult: Completed with warnings\n", result.Report);
        Assert.Contains($"\nWarning: Set 150 W and hold: {result.Steps[5].Detail}\n", result.Report);
        Assert.Contains($"\nWarning: Set 250 W and hold: {result.Steps[6].Detail}\n", result.Report);
    }

    [Fact]
    public void StoppingWhileACommandAwaitsItsAnswerStillResetsTheTrainer()
    {
        var h = new Harness();
        using var stop = new CancellationTokenSource();
        h.Check.LogAdded += (_, e) =>
        {
            // The fake answers 50 ms after the write, and refuses other writes until then.
            if (e.Line.Contains("Write Set Target Power: 05 fa 00", StringComparison.Ordinal)) h.Clock.SetTimeout(stop.Cancel, 20);
        };

        var result = h.Run(stop: stop);

        Assert.Equal(CheckStatus.Skipped, result.Steps[6].Status);
        Assert.Empty(h.Trainer.RejectedWrites);
        Assert.Equal(["00", "07", "05 96 00", "05 fa 00", "01"], h.Trainer.Writes.Select(w => Hex.ToHex(w)).ToList());
        Assert.False(h.Trainer.IsConnected);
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
