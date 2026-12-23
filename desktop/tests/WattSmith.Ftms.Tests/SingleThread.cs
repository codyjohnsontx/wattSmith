using System.Collections.Concurrent;

namespace WattSmith.Ftms.Tests;

// Runs async code with every continuation on the calling thread, so a test that
// moves a ManualClock never races the code under test.
internal static class SingleThread
{
    public static T Run<T>(Func<Task<T>> body)
    {
        var previous = SynchronizationContext.Current;
        var context = new PumpContext();
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var task = body();
            task.ContinueWith(_ => context.Complete(), TaskScheduler.Default);
            context.RunUntilComplete();
            return task.GetAwaiter().GetResult();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    // Completes once every continuation queued so far, and every one they
    // queue in turn, has run. Call it from inside Run.
    public static Task WhenIdle()
    {
        var context = SynchronizationContext.Current as PumpContext
            ?? throw new InvalidOperationException("WhenIdle runs only inside SingleThread.Run.");
        var idle = new TaskCompletionSource();
        void Check(object? state)
        {
            if (context.Pending == 0) idle.SetResult();
            else context.Post(Check, null);
        }
        context.Post(Check, null);
        return idle.Task;
    }

    private sealed class PumpContext : SynchronizationContext
    {
        public int Pending => queue.Count;

        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> queue = [];

        public override void Post(SendOrPostCallback d, object? state)
        {
            // Work posted after the body finished has nobody waiting for it.
            try
            {
                queue.Add((d, state));
            }
            catch (InvalidOperationException) when (queue.IsAddingCompleted)
            {
            }
        }

        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

        public void Complete() => queue.CompleteAdding();

        public void RunUntilComplete()
        {
            foreach (var (callback, state) in queue.GetConsumingEnumerable()) callback(state);
        }
    }
}
