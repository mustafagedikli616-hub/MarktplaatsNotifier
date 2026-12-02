namespace MarktplaatsNotifier;

public class SearchScheduler
{
    private const double StartSeconds = 180;
    private const double MinSeconds = 60;
    private const double MaxSeconds = 900;
    private const double UrgentMaxSeconds = 120;
    private const double NightMinSeconds = 600;
    private const double FirehoseBackupMinSeconds = 900;  // 15 min
    private const double FirehoseBackupMaxSeconds = 1800; // 30 min

    private readonly object syncLock = new object();
    private readonly Dictionary<string, DateTime> nextCheck =
        new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> waitSeconds =
        new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

    public string NextDue(IEnumerable<string> searches)
    {
        lock (syncLock)
        {
            string best = "";
            DateTime bestTime = DateTime.MaxValue;

            foreach (string search in searches)
            {
                DateTime due = nextCheck.GetValueOrDefault(search, DateTime.MinValue);
                if (due < bestTime)
                {
                    best = search;
                    bestTime = due;
                }
            }

            if (best != "" && bestTime <= DateTime.Now)
            {
                return best;
            }

            return "";
        }
    }

    // Staggers firehose-covered searches so startup doesn't burst direct queries for categories already watched by the firehose
    public void EnsureFirehoseBackupScheduled(IEnumerable<SearchRule> rules, bool fastCategoryMode)
    {
        if (!fastCategoryMode)
        {
            return;
        }

        lock (syncLock)
        {
            int idx = 0;
            foreach (SearchRule rule in rules)
            {
                string key = rule.Key;
                if (rule.Category == "" || nextCheck.ContainsKey(key))
                {
                    continue;
                }

                // Spread initial backup checks between ~4 min and ~22 min with jitter
                double delaySec = ApplyJitter(240 + (idx % 24) * 45);
                nextCheck[key] = DateTime.Now.AddSeconds(delaySec);
                waitSeconds[key] = FirehoseBackupMinSeconds;
                idx++;
            }
        }
    }

    public void Done(
        string search,
        bool foundNew,
        bool urgent,
        bool night,
        bool quiet = false,
        bool coveredByFirehose = false)
    {
        lock (syncLock)
        {
            double thisTime;
            if (coveredByFirehose)
            {
                // Firehose already catches new ads in this category; run direct search only as a 15-30 min backup
                double prev = waitSeconds.GetValueOrDefault(search, FirehoseBackupMinSeconds);
                double wait = foundNew || urgent
                    ? FirehoseBackupMinSeconds
                    : Math.Min(FirehoseBackupMaxSeconds, Math.Max(FirehoseBackupMinSeconds, prev * 1.25));
                if (night)
                {
                    wait = FirehoseBackupMaxSeconds;
                }

                waitSeconds[search] = wait;
                thisTime = ApplyJitter(wait);
            }
            else
            {
                double wait;
                if (quiet && !waitSeconds.ContainsKey(search))
                {
                    wait = StartSeconds;
                }
                else
                {
                    wait = waitSeconds.GetValueOrDefault(search, StartSeconds);
                    if (foundNew)
                    {
                        wait = Math.Max(MinSeconds, wait / 2);
                    }
                    else
                    {
                        wait = Math.Min(MaxSeconds, wait * 1.5);
                    }
                }

                if (urgent)
                {
                    wait = Math.Min(wait, UrgentMaxSeconds);
                }

                waitSeconds[search] = wait;

                thisTime = wait;
                if (night && !urgent)
                {
                    thisTime = Math.Max(wait, NightMinSeconds);
                }

                thisTime = ApplyJitter(thisTime);
            }

            nextCheck[search] = DateTime.Now.AddSeconds(thisTime);
        }
    }

    public int SecondsUntil(string search)
    {
        lock (syncLock)
        {
            DateTime due = nextCheck.GetValueOrDefault(search, DateTime.MinValue);
            return Math.Max(0, (int)(due - DateTime.Now).TotalSeconds);
        }
    }

    public void Remove(string search)
    {
        lock (syncLock)
        {
            nextCheck.Remove(search);
            waitSeconds.Remove(search);
        }
    }

    // ±20% random jitter so polling never fires on a rigid robotic cadence
    public static double ApplyJitter(double seconds)
    {
        double factor = 0.8 + Random.Shared.NextDouble() * 0.4;
        return Math.Max(1.0, seconds * factor);
    }
}
