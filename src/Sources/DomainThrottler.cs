namespace MarktplaatsNotifier;

// Scrapling-style per-domain latency-aware AutoThrottle:
// Each site tracks its own EWMA latency, error streak, and cooldown completely independently.
// Speeds up smoothly on fast HTTP 200 responses and proactively backs off when latency spikes before hitting 429/403.
public class DomainThrottler
{
    private sealed class DomainState
    {
        public int MinDelayMs { get; init; }
        public int MaxDelayMs { get; init; }
        public double CurrentDelayMs { get; set; }
        public double EwmaLatencyMs { get; set; }
        public double BaselineLatencyMs { get; set; }
        public int ConsecutiveErrors { get; set; }
        public DateTime CooldownUntilUtc { get; set; } = DateTime.MinValue;
        public long TotalRequests { get; set; }
    }

    private readonly object syncLock = new object();
    private readonly Dictionary<string, DomainState> domains =
        new Dictionary<string, DomainState>(StringComparer.OrdinalIgnoreCase);

    public void Configure(string domain, int minDelayMs, int maxDelayMs, int initialDelayMs = 0)
    {
        int min = Math.Max(200, minDelayMs);
        int max = Math.Max(min, maxDelayMs);
        int init = Math.Clamp(initialDelayMs > 0 ? initialDelayMs : min, min, max);
        lock (syncLock)
        {
            domains[domain] = new DomainState
            {
                MinDelayMs = min,
                MaxDelayMs = max,
                CurrentDelayMs = init
            };
        }
    }

    public void RecordSuccess(string domain, long elapsedMs)
    {
        lock (syncLock)
        {
            DomainState s = GetOrCreateUnlocked(domain);
            s.TotalRequests++;
            s.ConsecutiveErrors = 0;

            double sample = Math.Clamp(elapsedMs, 10, 30000);
            if (s.EwmaLatencyMs <= 0)
            {
                s.EwmaLatencyMs = sample;
                s.BaselineLatencyMs = sample;
            }
            else
            {
                s.EwmaLatencyMs = s.EwmaLatencyMs * 0.8 + sample * 0.2;
                // Slowly adapt baseline both down and up (clamped against sudden spikes) so slower sites never ratchet permanently
                double cappedSample = Math.Min(sample, Math.Max(1500, s.BaselineLatencyMs * 2.0));
                s.BaselineLatencyMs = Math.Max(200, s.BaselineLatencyMs * 0.99 + cappedSample * 0.01);
            }

            // Proactive slowdown if server latency spikes (> 2.5x baseline and > 1500ms)
            if (s.EwmaLatencyMs > Math.Max(1500, s.BaselineLatencyMs * 2.5))
            {
                s.CurrentDelayMs = Math.Min(s.MaxDelayMs, s.CurrentDelayMs * 1.25);
            }
            else
            {
                // Smoothly recover toward MinDelayMs
                s.CurrentDelayMs = Math.Max(s.MinDelayMs, s.CurrentDelayMs * 0.94);
            }
        }
    }

    public void RecordFailure(string domain, int statusCode)
    {
        lock (syncLock)
        {
            DomainState s = GetOrCreateUnlocked(domain);
            s.TotalRequests++;
            s.ConsecutiveErrors++;

            if (statusCode == 429 || statusCode == 403)
            {
                s.CurrentDelayMs = Math.Min(s.MaxDelayMs, s.CurrentDelayMs * 2.0);
                int cooldownMin = Math.Min(30, 3 * s.ConsecutiveErrors);
                s.CooldownUntilUtc = DateTime.UtcNow.AddMinutes(cooldownMin);
            }
            else if (statusCode >= 500)
            {
                s.CurrentDelayMs = Math.Min(s.MaxDelayMs, s.CurrentDelayMs * 1.4);
            }
        }
    }

    public int GetDelayMs(string domain)
    {
        lock (syncLock)
        {
            return (int)Math.Round(GetOrCreateUnlocked(domain).CurrentDelayMs);
        }
    }

    public double GetEwmaLatencyMs(string domain)
    {
        lock (syncLock)
        {
            return Math.Round(GetOrCreateUnlocked(domain).EwmaLatencyMs);
        }
    }

    public bool IsCoolingDown(string domain)
    {
        lock (syncLock)
        {
            return DateTime.UtcNow < GetOrCreateUnlocked(domain).CooldownUntilUtc;
        }
    }

    public List<string> GetStatusWarnings()
    {
        List<string> warnings = new List<string>();
        DateTime now = DateTime.UtcNow;
        lock (syncLock)
        {
            foreach (var (name, s) in domains)
            {
                if (now < s.CooldownUntilUtc)
                {
                    warnings.Add($"{name}: cooldown until {s.CooldownUntilUtc.ToLocalTime():HH:mm}");
                }
                else if (s.EwmaLatencyMs > 2500)
                {
                    warnings.Add($"{name}: slow ({(int)s.EwmaLatencyMs}ms avg, pacing {(int)s.CurrentDelayMs}ms)");
                }
            }
        }
        return warnings;
    }

    private DomainState GetOrCreateUnlocked(string domain)
    {
        if (!domains.TryGetValue(domain, out DomainState? s))
        {
            s = new DomainState { MinDelayMs = 2000, MaxDelayMs = 60000, CurrentDelayMs = 2500 };
            domains[domain] = s;
        }
        return s;
    }
}
