namespace MarktplaatsNotifier;

public class RequestLimiter
{
    private const int MinDelayMs = 2000;
    private const int MaxDelayMs = 60000;

    private readonly object statsLock = new object();
    private readonly Queue<DateTime> recentRequests = new Queue<DateTime>();
    private DateOnly statsDate = DateOnly.FromDateTime(DateTime.Now);
    private DateTime calmUntil = DateTime.MinValue;
    private int delayMs = 2500;
    private DateTime pausedUntil = DateTime.MinValue;
    private int blocksToday;
    private int blocks403Today;

    public int DelayMs { get { lock (statsLock) { return delayMs; } } }
    public DateTime PausedUntil { get { lock (statsLock) { return pausedUntil; } } }
    public int BlocksToday { get { lock (statsLock) { RolloverDayUnlocked(); return blocksToday; } } }
    public int Blocks403Today { get { lock (statsLock) { RolloverDayUnlocked(); return blocks403Today; } } }

    public double RequestsPerMinute
    {
        get
        {
            lock (statsLock)
            {
                PruneRequestsUnlocked();
                if (recentRequests.Count == 0)
                {
                    return 0;
                }

                double spanMinutes = Math.Max(1.0, (DateTime.Now - recentRequests.Peek()).TotalMinutes);
                return Math.Round(recentRequests.Count / Math.Min(10.0, spanMinutes), 1);
            }
        }
    }

    public void LogRequest()
    {
        lock (statsLock)
        {
            RolloverDayUnlocked();
            recentRequests.Enqueue(DateTime.Now);
            PruneRequestsUnlocked();
        }
    }

    public void LogBlock(int statusCode = 403)
    {
        lock (statsLock)
        {
            RolloverDayUnlocked();
            blocksToday++;
            if (statusCode == 403)
            {
                blocks403Today++;
            }
        }
    }

    // Adds ±20% jitter so requests don't fire on an exact robotic cadence
    public int NextDelayWithJitterMs()
    {
        int currentDelay = DelayMs;
        int jitter = Random.Shared.Next(-currentDelay / 5, (currentDelay / 5) + 1);
        return Math.Max(MinDelayMs, currentDelay + jitter);
    }

    public void Success()
    {
        lock (statsLock)
        {
            if (DateTime.Now < calmUntil)
            {
                return;
            }

            delayMs = Math.Max(MinDelayMs, (int)(delayMs * 0.97));
        }
    }

    public void Blocked(int statusCode = 403)
    {
        int newDelay;
        int count403;
        lock (statsLock)
        {
            RolloverDayUnlocked();
            blocksToday++;
            if (statusCode == 403)
            {
                blocks403Today++;
            }

            delayMs = Math.Min(MaxDelayMs, delayMs * 2);
            pausedUntil = DateTime.Now.AddMinutes(3);
            calmUntil = DateTime.Now.AddMinutes(15);
            newDelay = delayMs;
            count403 = blocks403Today;
        }

        BotLog.Write($"Blocked ({statusCode}): pausing 3 min, then {newDelay} ms between requests ({count403}x 403 today)");
    }

    private void PruneRequestsUnlocked()
    {
        DateTime cutoff = DateTime.Now.AddMinutes(-10);
        while (recentRequests.Count > 0 && recentRequests.Peek() < cutoff)
        {
            recentRequests.Dequeue();
        }
    }

    private void RolloverDayUnlocked()
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        if (today != statsDate)
        {
            statsDate = today;
            blocksToday = 0;
            blocks403Today = 0;
        }
    }
}
