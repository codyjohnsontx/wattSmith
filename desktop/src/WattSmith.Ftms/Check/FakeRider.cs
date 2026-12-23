using WattSmith.Core.Timing;

namespace WattSmith.Ftms.Check;

// Does what the KICKR check asks of the rider, on a FakeFtmsDevice: when asked
// to unplug, it powers the fake off UnplugAfterMs later and back on after the
// outage. Pedaling is the fake's own cadence. Used by the tests and by the
// app's no-hardware mode.
public sealed class FakeRider
{
    private readonly FakeFtmsDevice trainer;
    private readonly IClock clock;
    private bool unplugged;

    public FakeRider(KickrCheck check, FakeFtmsDevice trainer, IClock clock)
    {
        this.trainer = trainer;
        this.clock = clock;
        OutageMs = check.Options.OutageMs;
        check.PromptChanged += OnPrompt;
    }

    public double UnplugAfterMs { get; set; } = 1_000;

    public double OutageMs { get; set; }

    private void OnPrompt(object? sender, RiderPromptEventArgs e)
    {
        if (e.Prompt != RiderPrompt.Unplug || unplugged) return;
        unplugged = true;
        clock.SetTimeout(() =>
        {
            trainer.PowerOff();
            clock.SetTimeout(trainer.PowerOn, OutageMs);
        }, UnplugAfterMs);
    }
}
