namespace MarktplaatsNotifier;

public record FirehoseBucket(string FeedKey, string L1Category, int L2SubCategory, bool IsHotSubCategory)
{
    public bool IsValuableOrBusy(bool hasUrgentRule)
    {
        return IsHotSubCategory ||
               hasUrgentRule ||
               L1Category.Equals("322", StringComparison.OrdinalIgnoreCase) || // Computers en Software (GPUs, CPUs, PCs)
               L1Category.Equals("356", StringComparison.OrdinalIgnoreCase);   // Spelcomputers en Games (Consoles)
    }

    public bool MatchesRule(SearchRule rule, HashSet<string> hotFeedKeys)
    {
        if (!rule.Category.Equals(L1Category, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (L2SubCategory > 0)
        {
            return rule.SubCategory == L2SubCategory;
        }

        return rule.SubCategory == 0 || !hotFeedKeys.Contains($"{rule.Category}/{rule.SubCategory}");
    }
}

public class SearchScheduler
{
    private const double StartSeconds = 180;
    private const double MinSeconds = 60;
    private const double MaxSeconds = 900;
    private const double UrgentMaxSeconds = 120;
    private const double NightMinSeconds = 600;
    private const double FirehoseBackupMinSeconds = 1800; // 30 min safety sweep (firehose handles real-time alerts)
    private const double FirehoseBackupMaxSeconds = 3600; // 60 min safety sweep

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

                // Spread initial backup checks across ~10 min to ~55 min so 150 searches don't hammer Marktplaats after restart
                double delaySec = ApplyJitter(600 + (idx % 45) * 60);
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

    // Plans Marktplaats firehose buckets:
    // - Any L2 subcategory with >= hotSubCategoryThreshold rules gets its own dedicated L2 firehose ("cat/sub")
    //   so busy subcategories (GPUs, CPUs, monitors) never scroll off the top-100 L1 page.
    // - Remaining rules in an L1 category share the L1 bucket ("cat").
    // - If all rules in an L1 category are covered by hot L2 buckets, the L1 bucket is skipped entirely.
    public static List<FirehoseBucket> PlanFirehoseBuckets(IEnumerable<SearchRule> allRules, int hotSubCategoryThreshold = 3)
    {
        List<FirehoseBucket> buckets = new List<FirehoseBucket>();
        int threshold = Math.Max(1, hotSubCategoryThreshold);

        foreach (var l1Group in allRules
            .Where(r => r.Category != "")
            .GroupBy(r => r.Category, StringComparer.OrdinalIgnoreCase))
        {
            string l1 = l1Group.Key;
            List<SearchRule> rulesInL1 = l1Group.ToList();

            var hotSubs = rulesInL1
                .Where(r => r.SubCategory > 0)
                .GroupBy(r => r.SubCategory)
                .Where(g => g.Count() >= threshold)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key)
                .ToList();

            HashSet<int> hotSubSet = new HashSet<int>();
            foreach (var subGroup in hotSubs)
            {
                hotSubSet.Add(subGroup.Key);
                buckets.Add(new FirehoseBucket($"{l1}/{subGroup.Key}", l1, subGroup.Key, IsHotSubCategory: true));
            }

            bool hasRemaining = rulesInL1.Any(r => r.SubCategory == 0 || !hotSubSet.Contains(r.SubCategory));
            if (hasRemaining)
            {
                buckets.Add(new FirehoseBucket(l1, l1, 0, IsHotSubCategory: false));
            }
        }

        return buckets;
    }

    // Smart per-category firehose timing:
    // - Valuable/busy categories (GPUs, CPUs, PCs, Consoles, or urgent buckets): 30-45s active, backing off up to 3m when quiet
    // - Quieter categories: 60-90s active, backing off up to 5m when quiet
    // - Overflow protection: if all ~100 ads in the feed are new, cut wait time in half (down to 25s) to stop missing listings
    // - Nighttime: much slower (5-8 min)
    public static double ComputeFirehoseWaitSeconds(
        FirehoseBucket bucket,
        bool hasUrgentRule,
        bool isNight,
        bool quietFirstRun,
        int newCount,
        int totalCount,
        double previousWaitSeconds,
        out bool overflowed)
    {
        bool hot = bucket.IsValuableOrBusy(hasUrgentRule);
        double activeFast = hot ? 30 : 60;
        double activeSteady = hot ? 45 : 90;
        double quietMax = hot ? 180 : 300;
        double nightBase = hot ? 300 : 480;

        overflowed = !quietFirstRun && totalCount >= 95 && newCount >= totalCount;
        if (overflowed)
        {
            double prev = previousWaitSeconds > 0 ? previousWaitSeconds : (isNight ? nightBase : activeSteady);
            return isNight
                ? Math.Max(120, Math.Min(prev, nightBase) * 0.5)
                : Math.Max(25, Math.Min(prev, activeSteady) * 0.5);
        }

        if (isNight)
        {
            return nightBase;
        }

        if (quietFirstRun)
        {
            return activeSteady;
        }

        if (newCount >= 5)
        {
            return activeFast;
        }

        if (newCount > 0)
        {
            return activeSteady;
        }

        double basePrev = previousWaitSeconds > 0 ? previousWaitSeconds : activeSteady;
        return Math.Min(quietMax, Math.Max(activeSteady, basePrev * 1.4));
    }
}
