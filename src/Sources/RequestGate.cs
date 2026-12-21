namespace MarktplaatsNotifier;

// One active lease. Prefer fresh searches and required checks over optional
// enrichment, but grant a background turn after two foreground turns.
public sealed class RequestGate
{
    private readonly object sync = new();
    private readonly Queue<TaskCompletionSource> foreground = new();
    private readonly Queue<TaskCompletionSource> background = new();
    private int consecutiveForeground;
    private bool busy;

    public async Task WaitAsync(bool optional, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        TaskCompletionSource waiter;
        lock (sync)
        {
            if (!busy)
            {
                busy = true;
                consecutiveForeground = 0;
                return;
            }
            waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            (optional ? background : foreground).Enqueue(waiter);
        }
        using var reg = cancellation.Register(() => waiter.TrySetCanceled(cancellation));
        await waiter.Task;
    }

    public void Release()
    {
        lock (sync)
        {
            while (foreground.Count > 0 || background.Count > 0)
            {
                bool optional = foreground.Count == 0 || (background.Count > 0 && consecutiveForeground >= 2);
                var waiter = (optional ? background : foreground).Dequeue();
                if (waiter.TrySetResult())
                {
                    consecutiveForeground = optional ? 0 : Math.Min(2, consecutiveForeground + 1);
                    return;
                }
            }
            busy = false;
        }
    }
}
