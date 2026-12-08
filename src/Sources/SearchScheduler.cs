namespace MarktplaatsNotifier;

public record FirehoseBucket(string FeedKey, string L1Category, int L2SubCategory, bool IsHotSubCategory)
{
    public bool IsValuableOrBusy(bool hasUrgentRule)
    {
        return IsHotSubCategory ||
               hasUrgentRule ||
               L1Category.Equals("322", StringComparison.OrdinalIgnoreCase) || // Computers en Software (GPUs, CPUs, PCs, MacBooks)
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

public class BlindBucketTracker
{
    public const int MinNormalAdsPerPoll = 3;
    public const int BlindThreshold = 3;

    private sealed class BucketBlindState
    {
        public int ConsecutiveBlindPolls { get; set; }
        public bool IsBlind { get; set; }
        public int LastNormalAds { get; set; }
        public int LastTotalAds { get; set; }
    }

    private readonly object syncLock = new object();
    private readonly Dictionary<string, BucketBlindState> states =
        new Dictionary<string, BucketBlindState>(StringComparer.OrdinalIgnoreCase);

    // Records a firehose poll's normal (non-DAGTOPPER) vs total ad count.
    // Marks a bucket "blind" after 3 consecutive polls with < 3 normal ads (on responses with >= 5 total ads).
    // Automatically un-blinds if a later probe returns >= 3 normal ads.
    public bool RecordBatch(
        string feedKey,
        int normalAdsCount,
        int totalAdsCount,
        out bool newlyMarkedBlind,
        out bool recoveredFromBlind)
    {
        newlyMarkedBlind = false;
        recoveredFromBlind = false;

        if (string.IsNullOrWhiteSpace(feedKey) || totalAdsCount < 5)
        {
            return IsBlind(feedKey);
        }

        lock (syncLock)
        {
            if (!states.TryGetValue(feedKey, out BucketBlindState? st))
            {
                st = new BucketBlindState();
                states[feedKey] = st;
            }

            st.LastNormalAds = normalAdsCount;
            st.LastTotalAds = totalAdsCount;

            if (normalAdsCount < MinNormalAdsPerPoll)
            {
                st.ConsecutiveBlindPolls++;
                if (!st.IsBlind && st.ConsecutiveBlindPolls >= BlindThreshold)
                {
                    st.IsBlind = true;
                    newlyMarkedBlind = true;
                }
            }
            else
            {
                st.ConsecutiveBlindPolls = 0;
                if (st.IsBlind)
                {
                    st.IsBlind = false;
                    recoveredFromBlind = true;
                }
            }

            return st.IsBlind;
        }
    }

    public bool IsBlind(string feedKey)
    {
        if (string.IsNullOrWhiteSpace(feedKey))
        {
            return false;
        }

        lock (syncLock)
        {
            return states.TryGetValue(feedKey, out BucketBlindState? st) && st.IsBlind;
        }
    }

    public HashSet<string> GetBlindFeedKeys()
    {
        lock (syncLock)
        {
            return new HashSet<string>(
                states.Where(kv => kv.Value.IsBlind).Select(kv => kv.Key),
                StringComparer.OrdinalIgnoreCase);
        }
    }

    public List<string> GetBlindSummaries()
    {
        lock (syncLock)
        {
            return states
                .Where(kv => kv.Value.IsBlind)
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => $"{kv.Key} ({kv.Value.LastNormalAds}/{kv.Value.LastTotalAds} normal)")
                .ToList();
        }
    }
}

public class SearchScheduler
{
    private const double StartSeconds = 180;
    private const double MinSeconds = 60;
    private const double MaxSeconds = 900;
    private const double UrgentMaxSeconds = 120;
    private const double SlowStartSeconds = 900;       // 15 min
    private const double SlowMaxSeconds = 3600;        // 60 min
    private const double NightMinSeconds = 600;        // 10 min
    private const double FirehoseBackupMinSeconds = 3600;       // 1h safety sweep
    private const double FirehoseBackupMaxSeconds = 7200;       // 2h safety sweep
    private const double SlowFirehoseBackupMinSeconds = 10800;  // 3h safety sweep for slow tier
    private const double SlowFirehoseBackupMaxSeconds = 14400;  // 4h safety sweep for slow tier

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

    // Staggers ONLY rules actually covered by a healthy (non-blind) L2 subcategory firehose bucket so startup
    // doesn't burst direct keyword queries for searches already watched by a subcategory feed.
    public void EnsureFirehoseBackupScheduled(
        IEnumerable<SearchRule> rules,
        bool fastCategoryMode,
        int hotSubCategoryThreshold = 3,
        IReadOnlySet<string>? blindFeedKeys = null)
    {
        if (!fastCategoryMode)
        {
            return;
        }

        List<SearchRule> ruleList = rules.ToList();
        HashSet<string> coveredFeeds = GetCoveredFeedKeys(ruleList, hotSubCategoryThreshold, blindFeedKeys);

        lock (syncLock)
        {
            int idx = 0;
            foreach (SearchRule rule in ruleList)
            {
                string key = rule.Key;
                if (!IsCoveredByFirehose(rule, coveredFeeds, fastCategoryMode) || nextCheck.ContainsKey(key))
                {
                    continue;
                }

                // Spread initial backup checks across ~10 min to ~55 min so startup doesn't hammer Marktplaats
                double delaySec = ApplyJitter(600 + (idx % 45) * 60);
                nextCheck[key] = DateTime.Now.AddSeconds(delaySec);
                waitSeconds[key] = rule.Slow ? SlowFirehoseBackupMinSeconds : FirehoseBackupMinSeconds;
                idx++;
            }
        }
    }

    // Immediately pulls searches out of 30-60m firehose backup sleep onto the normal schedule
    // when their subcategory bucket is detected as blind (all DAGTOPPERs).
    public void WakeUpSearches(IEnumerable<string> searchKeys)
    {
        lock (syncLock)
        {
            DateTime now = DateTime.Now;
            foreach (string key in searchKeys)
            {
                nextCheck[key] = now;
                waitSeconds.Remove(key);
            }
        }
    }

    public void Done(
        string search,
        bool foundNew,
        bool urgent,
        bool night,
        bool quiet = false,
        bool coveredByFirehose = false,
        bool slow = false)
    {
        lock (syncLock)
        {
            double thisTime;
            if (coveredByFirehose)
            {
                double wait;
                if (slow && !urgent)
                {
                    if (!waitSeconds.TryGetValue(search, out double prevSlow))
                    {
                        wait = SlowFirehoseBackupMinSeconds;
                    }
                    else
                    {
                        wait = foundNew
                            ? SlowFirehoseBackupMinSeconds
                            : Math.Min(SlowFirehoseBackupMaxSeconds, Math.Max(SlowFirehoseBackupMinSeconds, prevSlow * 1.25));
                    }

                    if (night)
                    {
                        wait = SlowFirehoseBackupMaxSeconds;
                    }
                }
                else
                {
                    double prev = waitSeconds.GetValueOrDefault(search, FirehoseBackupMinSeconds);
                    wait = foundNew || urgent
                        ? FirehoseBackupMinSeconds
                        : Math.Min(FirehoseBackupMaxSeconds, Math.Max(FirehoseBackupMinSeconds, prev * 1.25));
                    if (night)
                    {
                        wait = FirehoseBackupMaxSeconds;
                    }
                }

                waitSeconds[search] = wait;
                thisTime = ApplyJitter(wait);
            }
            else if (slow && !urgent)
            {
                double wait = waitSeconds.GetValueOrDefault(search, SlowStartSeconds);
                if (quiet && !waitSeconds.ContainsKey(search))
                {
                    wait = SlowStartSeconds;
                }
                else if (foundNew)
                {
                    wait = Math.Max(SlowStartSeconds, wait * 0.7);
                }
                else
                {
                    wait = Math.Min(SlowMaxSeconds, Math.Max(SlowStartSeconds, wait * 1.4));
                }

                if (night)
                {
                    wait = Math.Max(wait, SlowMaxSeconds);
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

    // Plans Marktplaats L2-only firehose buckets:
    // - L1-only feeds (e.g. all of Computers en Software) are intentionally skipped because Marktplaats fills them with 100% DAGTOPPERs.
    // - Any L2 subcategory with >= hotSubCategoryThreshold searches (e.g. 322/353 GPUs, 322/343 CPUs, 322/322 Laptops)
    //   gets its own dedicated L2 feed ("cat/sub") queried via l2CategoryIds=<subCategory>&limit=30.
    // - Rules without a qualifying L2 subcategory continue running as normal keyword searches.
    public static List<FirehoseBucket> PlanFirehoseBuckets(IEnumerable<SearchRule> allRules, int hotSubCategoryThreshold = 3)
    {
        int threshold = Math.Max(1, hotSubCategoryThreshold);
        return allRules
            .Where(r => r.Category != "" && r.SubCategory > 0)
            .GroupBy(r => (Cat: r.Category, Sub: r.SubCategory))
            .Where(g => g.Count() >= threshold)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key.Cat, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Key.Sub)
            .Select(g => new FirehoseBucket($"{g.Key.Cat}/{g.Key.Sub}", g.Key.Cat, g.Key.Sub, IsHotSubCategory: true))
            .ToList();
    }

    public static HashSet<string> GetCoveredFeedKeys(
        IEnumerable<SearchRule> allRules,
        int hotSubCategoryThreshold = 3,
        IReadOnlySet<string>? blindFeedKeys = null)
    {
        HashSet<string> keys = new HashSet<string>(
            PlanFirehoseBuckets(allRules, hotSubCategoryThreshold).Select(b => b.FeedKey),
            StringComparer.OrdinalIgnoreCase);
        if (blindFeedKeys != null && blindFeedKeys.Count > 0)
        {
            foreach (string blind in blindFeedKeys)
            {
                keys.Remove(blind);
            }
        }
        return keys;
    }

    public static bool IsCoveredByFirehose(SearchRule rule, HashSet<string> coveredFeedKeys, bool fastCategoryMode)
    {
        return fastCategoryMode &&
               rule.Category != "" &&
               rule.SubCategory > 0 &&
               coveredFeedKeys.Contains($"{rule.Category}/{rule.SubCategory}");
    }

    // Smart per-category firehose timing (limit=30, normal non-DAGTOPPER ads only):
    // - Urgent buckets (e.g. GPUs, MacBooks): NO quiet backoff -> ~60s daytime (~45s brisk, 30s overflow) and ~2 min (120s) at night.
    // - Normal buckets: ~60s active, backs off up to 3m (180s) when quiet, 5m (300s) at night.
    // - Slow-only buckets: 3-5m daytime, 8m (480s) at night.
    // - Overflow protection: based strictly on normal (non-DAGTOPPER) ads — if all normal ads (>= 5) are newer than watermark,
    //   check sooner next time.
    public static double ComputeFirehoseWaitSeconds(
        FirehoseBucket bucket,
        bool hasUrgentRule,
        bool isNight,
        bool quietFirstRun,
        int normalNewCount,
        int normalTotalCount,
        double previousWaitSeconds,
        out bool overflowed,
        bool allSlow = false)
    {
        overflowed = !quietFirstRun && normalTotalCount >= 5 && normalNewCount >= normalTotalCount;

        if (hasUrgentRule)
        {
            if (isNight)
            {
                return overflowed ? 60 : 120; // ~2 min at night instead of 5 min
            }

            if (overflowed)
            {
                return 30;
            }

            // No quiet backoff for urgent buckets: stay at ~60s even when quiet (~45s when brisk)
            return normalNewCount >= 5 ? 45 : 60;
        }

        if (allSlow)
        {
            if (isNight)
            {
                return overflowed ? 240 : 480;
            }

            if (overflowed)
            {
                return 90;
            }

            if (quietFirstRun || normalNewCount > 0)
            {
                return 180;
            }

            double prevSlow = previousWaitSeconds > 0 ? previousWaitSeconds : 180;
            return Math.Min(300, Math.Max(180, prevSlow * 1.35));
        }

        bool busy = bucket.IsValuableOrBusy(hasUrgentRule: false);
        double activeSteady = busy ? 60 : 90;
        double quietMax = busy ? 180 : 300;
        double nightBase = busy ? 300 : 480;

        if (overflowed)
        {
            double prev = previousWaitSeconds > 0 ? previousWaitSeconds : (isNight ? nightBase : activeSteady);
            return isNight
                ? Math.Max(120, Math.Min(prev, nightBase) * 0.5)
                : Math.Max(30, Math.Min(prev, activeSteady) * 0.5);
        }

        if (isNight)
        {
            return nightBase;
        }

        if (quietFirstRun)
        {
            return activeSteady;
        }

        if (normalNewCount >= 5)
        {
            return busy ? 45 : 60;
        }

        if (normalNewCount > 0)
        {
            return activeSteady;
        }

        double basePrev = previousWaitSeconds > 0 ? previousWaitSeconds : activeSteady;
        return Math.Min(quietMax, Math.Max(activeSteady, basePrev * 1.4));
    }

    // Estimates daytime Marktplaats requests/hour for budget warnings when adding searches.
    public static int EstimateHourlyMarktplaatsRequests(
        IReadOnlyList<SearchRule> rules,
        bool fastCategoryMode,
        int hotSubCategoryThreshold = 3,
        IReadOnlySet<string>? blindFeedKeys = null)
    {
        if (rules.Count == 0)
        {
            return 0;
        }

        double reqPerHour = 0;
        HashSet<string> coveredFeeds = fastCategoryMode
            ? GetCoveredFeedKeys(rules, hotSubCategoryThreshold, blindFeedKeys)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (fastCategoryMode)
        {
            foreach (FirehoseBucket bucket in PlanFirehoseBuckets(rules, hotSubCategoryThreshold))
            {
                if (blindFeedKeys != null && blindFeedKeys.Contains(bucket.FeedKey))
                {
                    continue;
                }
                List<SearchRule> bucketRules = rules.Where(r => bucket.MatchesRule(r, coveredFeeds)).ToList();
                bool hasUrgent = bucketRules.Any(r => r.Urgent);
                bool allSlow = bucketRules.Count > 0 && bucketRules.All(r => r.Slow && !r.Urgent);
                double avgSec = hasUrgent ? 60.0 : (allSlow ? 240.0 : 100.0);
                reqPerHour += 3600.0 / avgSec;
            }
        }

        foreach (SearchRule rule in rules)
        {
            bool covered = IsCoveredByFirehose(rule, coveredFeeds, fastCategoryMode);
            if (covered)
            {
                reqPerHour += rule.Slow && !rule.Urgent ? 0.3 : 0.75; // 1-2h (or 3-4h slow) safety sweep
            }
            else if (rule.Urgent)
            {
                reqPerHour += 30.0; // ~2m cadence
            }
            else if (rule.Slow)
            {
                reqPerHour += 2.0;  // ~30m avg cadence
            }
            else
            {
                reqPerHour += 8.0;  // ~7.5m avg cadence
            }
        }

        return (int)Math.Round(reqPerHour);
    }
}
