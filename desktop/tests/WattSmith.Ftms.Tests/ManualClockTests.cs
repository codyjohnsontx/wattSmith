using WattSmith.Core.Timing;

namespace WattSmith.Ftms.Tests;

public class ManualClockTests
{
    [Fact]
    public void FiresDueTimersInOrderIncludingOneDueExactlyAtTheTarget()
    {
        var clock = new ManualClock();
        var fired = new List<(string Name, double At)>();
        clock.SetTimeout(() => fired.Add(("b", clock.NowMs)), 10);
        clock.SetTimeout(() => fired.Add(("a", clock.NowMs)), 5);
        clock.SetTimeout(() => fired.Add(("late", clock.NowMs)), 11);
        clock.Advance(10);
        Assert.Equal([("a", 5.0), ("b", 10.0)], fired);
        Assert.Equal(10, clock.NowMs);
    }

    [Fact]
    public void NeverMovesBackward()
    {
        var clock = new ManualClock();
        clock.SetTimeout(() => clock.Advance(20), 5);
        clock.Advance(10);
        Assert.Equal(25, clock.NowMs);
        Assert.Throws<ArgumentOutOfRangeException>(() => clock.Advance(-1));
    }
}
