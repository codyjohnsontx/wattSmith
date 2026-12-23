namespace WattSmith.Core.Timing;

// Time and timers come from an injected clock, so tests can run long rides in
// milliseconds with ManualClock while the app passes a real-time clock.
public interface IClock
{
    // Milliseconds on a monotonic scale; only differences are meaningful.
    double NowMs { get; }

    // Calls callback once after ms milliseconds. Returns a handle for ClearTimeout.
    long SetTimeout(Action callback, double ms);

    void ClearTimeout(long handle);
}
