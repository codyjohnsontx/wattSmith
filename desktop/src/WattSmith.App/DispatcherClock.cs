using System.Diagnostics;
using Avalonia.Threading;
using WattSmith.Core.Timing;

namespace WattSmith.App;

// The app's real-time clock. Timer callbacks run on the UI thread, so the
// KICKR check and the fake trainer never run on two threads at once. Safe to
// call from any thread.
public sealed class DispatcherClock : IClock
{
    private readonly Stopwatch stopwatch = Stopwatch.StartNew();
    private readonly Dictionary<long, IDisposable> timers = [];
    // Set but not yet placed on the UI thread, and which of those were cleared.
    private readonly HashSet<long> unplaced = [];
    private readonly HashSet<long> cleared = [];
    private long nextHandle;

    public double NowMs => stopwatch.Elapsed.TotalMilliseconds;

    public long SetTimeout(Action callback, double ms)
    {
        var handle = Interlocked.Increment(ref nextHandle);
        lock (timers) unplaced.Add(handle);
        OnUiThread(() =>
        {
            lock (timers)
            {
                unplaced.Remove(handle);
                if (cleared.Remove(handle)) return;
                timers[handle] = DispatcherTimer.RunOnce(() =>
                {
                    // A clear from another thread may have won the race.
                    lock (timers)
                    {
                        if (!timers.Remove(handle)) return;
                    }
                    callback();
                }, TimeSpan.FromMilliseconds(Math.Max(1, ms)));
            }
        });
        return handle;
    }

    public void ClearTimeout(long handle)
    {
        lock (timers)
        {
            if (timers.Remove(handle, out var timer)) OnUiThread(timer.Dispose);
            // Cleared before its SetTimeout reached the UI thread.
            else if (unplaced.Contains(handle)) cleared.Add(handle);
        }
    }

    private static void OnUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }
}
