namespace MarktplaatsNotifier;

// Single-lane Marktplaats rate controller:
// - Serializes EVERY Marktplaats request (firehose, keyword searches, surveys, watchlist, detail pages)
//   through one lane so two requests can never fire in the same second.
// - Enforces a configurable max request rate (default ~600 req/hr = ~6s spacing).
// - Treats HTTP 403/429 as a hard signal: halves the request rate (doubles delay) for the rest of the day,
//   and only steps back up slowly after >= 3 clean hours on a subsequent day, never above the configured cap.
public class RequestLimiter
{
    public const int DefaultMaxRequestsPerHour = 720; // ~5s between requests
    public const int MaxDelayMs = 120_000;            // 2 min slowest backoff
    public const int CleanHoursBeforeRecovery = 3;
    private const int MinPostCompletionCooldownMs = 500;

    private readonly object statsLock = new object();
    private readonly RequestGate singleLane = new();
    private readonly Queue<DateTime> recentRequests = new Queue<DateTime>();
    private readonly Queue<(DateTime Utc, string Kind)> recentRequestsByKind = new Queue<(DateTime, string)>();
    private readonly Queue<DateTime> recentBonusChecks = new Queue<DateTime>();

    private int maxRequestsPerHour = DefaultMaxRequestsPerHour;
    private int minDelayMs = 5000;
    private int delayMs = 5000;
    private DateOnly statsDate = DateOnly.FromDateTime(DateTime.Now);
    private DateTime pausedUntilUtc = DateTime.MinValue;
    private DateTime lastBlockUtc = DateTime.MinValue;
    private DateOnly lastBlockDay = DateOnly.MinValue;
    private DateTime lastRecoveryStepUtc = DateTime.MinValue;
    private DateTime lastRequestStartedUtc = DateTime.MinValue;
    private DateTime lastRequestCompletedUtc = DateTime.MinValue;
    private int blocksToday;
    private int blocks403Today;

    public RequestLimiter(int maxRequestsPerHour = DefaultMaxRequestsPerHour)
    {
        SetMaxRequestsPerHour(maxRequestsPerHour);
    }

    public int MinDelayMs { get { lock (statsLock) { return minDelayMs; } } }
    public int MaxRequestsPerHourCeiling { get { lock (statsLock) { return maxRequestsPerHour; } } }
    public int DelayMs { get { lock (statsLock) { return delayMs; } } }
    public int CurrentMaxRequestsPerHour { get { lock (statsLock) { return Math.Max(1, (int)Math.Round(3_600_000.0 / Math.Max(1000, delayMs))); } } }
    public DateTime PausedUntil { get { lock (statsLock) { return pausedUntilUtc == DateTime.MinValue ? DateTime.MinValue : pausedUntilUtc.ToLocalTime(); } } }
    public int BlocksToday { get { lock (statsLock) { RolloverDayUnlocked(DateTime.UtcNow); return blocksToday; } } }
    public int Blocks403Today { get { lock (statsLock) { RolloverDayUnlocked(DateTime.UtcNow); return blocks403Today; } } }

    public double RequestsPerMinute
    {
        get
        {
            lock (statsLock)
            {
                PruneRequestsUnlocked(DateTime.UtcNow);
                if (recentRequests.Count == 0)
                {
                    return 0;
                }

                double spanMinutes = Math.Max(1.0, (DateTime.UtcNow - recentRequests.Peek()).TotalMinutes);
                return Math.Round(recentRequests.Count / Math.Min(10.0, spanMinutes), 1);
            }
        }
    }

    public void SetMaxRequestsPerHour(int maxPerHour)
    {
        lock (statsLock)
        {
            int prevMinDelayMs = minDelayMs;
            maxRequestsPerHour = Math.Clamp(maxPerHour, 60, 1200);
            minDelayMs = (int)Math.Ceiling(3_600_000.0 / maxRequestsPerHour);
            if (delayMs < minDelayMs || delayMs <= prevMinDelayMs || lastBlockUtc == DateTime.MinValue)
            {
                delayMs = minDelayMs;
            }
        }
    }

    public void LogRequest(string kind = "other")
    {
        lock (statsLock)
        {
            DateTime nowUtc = DateTime.UtcNow;
            RolloverDayUnlocked(nowUtc);
            recentRequests.Enqueue(nowUtc);
            PruneRequestsUnlocked(nowUtc);
            string normalizedKind = string.IsNullOrWhiteSpace(kind) ? "other" : kind.Trim().ToLowerInvariant();
            recentRequestsByKind.Enqueue((nowUtc, normalizedKind));
            PruneRequestsByKindUnlocked(nowUtc);
        }
    }

    public Dictionary<string, int> GetHourlyBreakdown(DateTime? utcNowOverride = null)
    {
        Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        lock (statsLock)
        {
            DateTime nowUtc = utcNowOverride ?? DateTime.UtcNow;
            PruneRequestsByKindUnlocked(nowUtc);
            foreach (var (_, k) in recentRequestsByKind)
            {
                counts[k] = counts.GetValueOrDefault(k, 0) + 1;
            }
        }
        return counts;
    }

    private void PruneRequestsByKindUnlocked(DateTime nowUtc)
    {
        DateTime cutoff = nowUtc.AddHours(-1);
        while (recentRequestsByKind.Count > 0 && recentRequestsByKind.Peek().Utc < cutoff)
        {
            recentRequestsByKind.Dequeue();
        }
    }

    // Rolling 1-hour cap on speculative detail-page fetches for ads priced between max and 1.5x max
    // (checking for hidden valuable bonuses in the full description) so alert latency stays low.
    public bool HasBonusPageBudget(int maxPerHour = 20, DateTime? utcNowOverride = null)
    {
        lock (statsLock)
        {
            DateTime nowUtc = utcNowOverride ?? DateTime.UtcNow;
            PruneBonusChecksUnlocked(nowUtc);
            return recentBonusChecks.Count < maxPerHour;
        }
    }

    public bool TryConsumeBonusPageBudget(int maxPerHour = 20, DateTime? utcNowOverride = null)
    {
        lock (statsLock)
        {
            DateTime nowUtc = utcNowOverride ?? DateTime.UtcNow;
            PruneBonusChecksUnlocked(nowUtc);
            if (recentBonusChecks.Count >= maxPerHour)
            {
                return false;
            }

            recentBonusChecks.Enqueue(nowUtc);
            return true;
        }
    }

    private void PruneBonusChecksUnlocked(DateTime nowUtc)
    {
        DateTime cutoff = nowUtc.AddHours(-1);
        while (recentBonusChecks.Count > 0 && recentBonusChecks.Peek() < cutoff)
        {
            recentBonusChecks.Dequeue();
        }
    }

    public void LogBlock(int statusCode = 403)
    {
        lock (statsLock)
        {
            RolloverDayUnlocked(DateTime.UtcNow);
            blocksToday++;
            if (statusCode == 403)
            {
                blocks403Today++;
            }
        }
    }

    // Adds centered ±15% jitter around max(DelayMs, extraMinDelayMs) so average throughput matches
    // the configured req/hr ceiling instead of skewing +0..+15% slower, with a safe >=1s floor.
    public int NextDelayWithJitterMs(int extraMinDelayMs = 0)
    {
        int currentDelay;
        lock (statsLock)
        {
            currentDelay = delayMs;
        }

        int target = Math.Max(currentDelay, Math.Max(0, extraMinDelayMs));
        int spread = Math.Max(1, target * 15 / 100);
        int jitter = Random.Shared.Next(-spread, spread + 1);
        return Math.Max(1000, target + jitter);
    }

    // Single Marktplaats request lane: acquires exclusive access (strictly 1 request in flight),
    // paces from when the previous request started (so HTTP latency doesn't silently eat ~80 req/hr),
    // and still keeps a short cooldown after completion if the previous request hung unusually long.
    public async Task<IDisposable> AcquireSingleLaneAsync(int extraMinDelayMs = 0, CancellationToken ct = default, bool optional = false)
    {
        await singleLane.WaitAsync(optional, ct);
        try
        {
            DateTime lastStart;
            DateTime lastDone;
            lock (statsLock)
            {
                lastStart = lastRequestStartedUtc;
                lastDone = lastRequestCompletedUtc;
            }

            DateTime nowUtc = DateTime.UtcNow;
            TimeSpan wait = TimeSpan.Zero;
            if (lastStart != DateTime.MinValue)
            {
                int gapMs = NextDelayWithJitterMs(extraMinDelayMs);
                TimeSpan startWait = TimeSpan.FromMilliseconds(gapMs) - (nowUtc - lastStart);
                if (startWait > wait)
                {
                    wait = startWait;
                }
            }
            if (lastDone != DateTime.MinValue)
            {
                TimeSpan doneWait = TimeSpan.FromMilliseconds(MinPostCompletionCooldownMs) - (nowUtc - lastDone);
                if (doneWait > wait)
                {
                    wait = doneWait;
                }
            }

            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, ct);
            }

            lock (statsLock)
            {
                lastRequestStartedUtc = DateTime.UtcNow;
            }

            return new LaneLease(this);
        }
        catch
        {
            singleLane.Release();
            throw;
        }
    }

    private void ReleaseSingleLane()
    {
        lock (statsLock)
        {
            lastRequestCompletedUtc = DateTime.UtcNow;
        }
        singleLane.Release();
    }

    private sealed class LaneLease : IDisposable
    {
        private RequestLimiter? owner;
        public LaneLease(RequestLimiter owner) => this.owner = owner;

        public void Dispose()
        {
            RequestLimiter? limiter = Interlocked.Exchange(ref owner, null);
            limiter?.ReleaseSingleLane();
        }
    }

    // Slow recovery after clean hours: never speeds back up on the same day as a 403/429 block,
    // waits at least CleanHoursBeforeRecovery (3h) after the last block, steps down by 15% per clean hour,
    // and never drops below MinDelayMs (never exceeds the user's configured max req/hr).
    public void Success(DateTime? nowOverrideUtc = null)
    {
        lock (statsLock)
        {
            DateTime nowUtc = nowOverrideUtc ?? DateTime.UtcNow;
            RolloverDayUnlocked(nowUtc);

            if (delayMs <= minDelayMs)
            {
                return;
            }

            if (lastBlockUtc != DateTime.MinValue)
            {
                DateOnly currentLocalDay = DateOnly.FromDateTime(nowUtc.ToLocalTime());
                if (currentLocalDay == lastBlockDay)
                {
                    return;
                }

                if (nowUtc - lastBlockUtc < TimeSpan.FromHours(CleanHoursBeforeRecovery))
                {
                    return;
                }
            }

            if (lastRecoveryStepUtc != DateTime.MinValue &&
                nowUtc - lastRecoveryStepUtc < TimeSpan.FromHours(1))
            {
                return;
            }

            delayMs = Math.Max(minDelayMs, (int)Math.Round(delayMs * 0.85));
            lastRecoveryStepUtc = nowUtc;
        }
    }

    // Hard 403/429 signal: pause 5 min and halve request rate (double delay) for the rest of the day.
    public void Blocked(int statusCode = 403, DateTime? nowOverrideUtc = null)
    {
        int newDelay;
        int newReqPerHour;
        int count403;
        lock (statsLock)
        {
            DateTime nowUtc = nowOverrideUtc ?? DateTime.UtcNow;
            RolloverDayUnlocked(nowUtc);
            blocksToday++;
            if (statusCode == 403)
            {
                blocks403Today++;
            }

            delayMs = Math.Min(MaxDelayMs, Math.Max(minDelayMs * 2, delayMs * 2));
            pausedUntilUtc = nowUtc.AddMinutes(5);
            lastBlockUtc = nowUtc;
            lastBlockDay = DateOnly.FromDateTime(nowUtc.ToLocalTime());
            lastRecoveryStepUtc = nowUtc;
            newDelay = delayMs;
            newReqPerHour = Math.Max(1, (int)Math.Round(3_600_000.0 / Math.Max(1000, delayMs)));
            count403 = blocks403Today;
        }

        BotLog.Write($"Blocked ({statusCode}): pausing 5 min, rate halved to ~{newReqPerHour}/h ({newDelay} ms gap) for rest of day ({count403}x 403 today)");
    }

    private void PruneRequestsUnlocked(DateTime nowUtc)
    {
        DateTime cutoff = nowUtc.AddMinutes(-10);
        while (recentRequests.Count > 0 && recentRequests.Peek() < cutoff)
        {
            recentRequests.Dequeue();
        }
    }

    private void RolloverDayUnlocked(DateTime nowUtc)
    {
        DateOnly today = DateOnly.FromDateTime(nowUtc.ToLocalTime());
        if (today != statsDate)
        {
            statsDate = today;
            blocksToday = 0;
            blocks403Today = 0;
        }
    }
}
