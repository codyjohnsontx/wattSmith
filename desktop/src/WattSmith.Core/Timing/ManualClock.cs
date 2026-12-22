namespace WattSmith.Core.Timing;

// A clock that only moves when told to; timers fire in due order.
public sealed class ManualClock(double startMs = 0) : IClock
{
    private readonly Dictionary<long, (double At, Action Callback)> timers = [];
    private long nextHandle = 1;

    public double NowMs { get; private set; } = startMs;

    public long SetTimeout(Action callback, double ms)
    {
        var handle = nextHandle++;
        timers[handle] = (NowMs + Math.Max(0, ms), callback);
        return handle;
    }

    public void ClearTimeout(long handle) => timers.Remove(handle);

    // Moves time forward by ms, firing due timers in order. A callback may call
    // Advance again; time never moves backward.
    public void Advance(double ms)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ms);
        var target = NowMs + ms;
        while (true)
        {
            long? dueHandle = null;
            var dueAt = double.PositiveInfinity;
            foreach (var (handle, timer) in timers)
            {
                // Ties go to the timer set first, as handles only grow.
                if (timer.At <= target && (timer.At < dueAt || (timer.At == dueAt && handle < dueHandle)))
                {
                    dueAt = timer.At;
                    dueHandle = handle;
                }
            }
            if (dueHandle is not { } due) break;
            var callback = timers[due].Callback;
            timers.Remove(due);
            NowMs = dueAt;
            callback();
        }
        NowMs = Math.Max(NowMs, target);
    }
}
