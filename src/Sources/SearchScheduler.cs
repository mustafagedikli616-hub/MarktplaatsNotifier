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

public record KeywordFetchSlot(
    string SlotKey,
    string FetchQuery,
    string Category,
    int SubCategory,
    IReadOnlyList<SearchRule> Rules,
    bool Urgent,
    bool Slow,
    bool CoveredByFirehose)
{
    public bool IsGrouped => Rules.Count > 1;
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
        public DateTime MarkedBlindAtUtc { get; set; } = DateTime.MinValue;
        public TimeSpan? AutoExpireAfter { get; set; }
    }

    private readonly object syncLock = new object();
    private readonly Dictionary<string, BucketBlindState> states =
        new Dictionary<string, BucketBlindState>(StringComparer.OrdinalIgnoreCase);

    private static bool ExpireIfDueUnlocked(BucketBlindState st, DateTime utcNow)
    {
        if (st.IsBlind && st.AutoExpireAfter.HasValue && st.MarkedBlindAtUtc != DateTime.MinValue &&
            utcNow - st.MarkedBlindAtUtc >= st.AutoExpireAfter.Value)
        {
            st.IsBlind = false;
            st.ConsecutiveBlindPolls = 0;
            st.MarkedBlindAtUtc = DateTime.MinValue;
            return true;
        }

        return false;
    }

    // Records a firehose or grouped-slot poll's normal (non-DAGTOPPER) vs total ad count.
    // Marks a bucket "blind" after 3 consecutive polls with < 3 normal ads (on responses with >= 5 total ads).
    // Automatically un-blinds if a later probe returns >= 3 normal ads, or when autoExpireAfter elapses (for grouped slots).
    public bool RecordBatch(
        string feedKey,
        int normalAdsCount,
        int totalAdsCount,
        out bool newlyMarkedBlind,
        out bool recoveredFromBlind,
        TimeSpan? autoExpireAfter = null,
        DateTime? utcNowOverride = null)
    {
        newlyMarkedBlind = false;
        recoveredFromBlind = false;
        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;

        if (string.IsNullOrWhiteSpace(feedKey) || totalAdsCount < 5)
        {
            return IsBlind(feedKey, utcNow);
        }

        lock (syncLock)
        {
            if (!states.TryGetValue(feedKey, out BucketBlindState? st))
            {
                st = new BucketBlindState();
                states[feedKey] = st;
            }

            ExpireIfDueUnlocked(st, utcNow);
            st.LastNormalAds = normalAdsCount;
            st.LastTotalAds = totalAdsCount;
            if (autoExpireAfter.HasValue)
            {
                st.AutoExpireAfter = autoExpireAfter;
            }

            if (normalAdsCount < MinNormalAdsPerPoll)
            {
                st.ConsecutiveBlindPolls++;
                if (!st.IsBlind && st.ConsecutiveBlindPolls >= BlindThreshold)
                {
                    st.IsBlind = true;
                    st.MarkedBlindAtUtc = utcNow;
                    newlyMarkedBlind = true;
                }
            }
            else
            {
                st.ConsecutiveBlindPolls = 0;
                if (st.IsBlind)
                {
                    st.IsBlind = false;
                    st.MarkedBlindAtUtc = DateTime.MinValue;
                    recoveredFromBlind = true;
                }
            }

            return st.IsBlind;
        }
    }

    public bool IsBlind(string feedKey, DateTime? utcNowOverride = null)
    {
        if (string.IsNullOrWhiteSpace(feedKey))
        {
            return false;
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (syncLock)
        {
            if (!states.TryGetValue(feedKey, out BucketBlindState? st))
            {
                return false;
            }

            ExpireIfDueUnlocked(st, utcNow);
            return st.IsBlind;
        }
    }

    public HashSet<string> GetBlindFeedKeys(DateTime? utcNowOverride = null)
    {
        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (syncLock)
        {
            HashSet<string> result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in states)
            {
                ExpireIfDueUnlocked(kv.Value, utcNow);
                if (kv.Value.IsBlind)
                {
                    result.Add(kv.Key);
                }
            }
            return result;
        }
    }

    public List<string> GetBlindSummaries(DateTime? utcNowOverride = null)
    {
        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (syncLock)
        {
            foreach (BucketBlindState st in states.Values)
            {
                ExpireIfDueUnlocked(st, utcNow);
            }

            return states
                .Where(kv => kv.Value.IsBlind)
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => $"{kv.Key} ({kv.Value.LastNormalAds}/{kv.Value.LastTotalAds} normal)")
                .ToList();
        }
    }

    // Removes entries whose firehose buckets or grouped slots no longer correspond to any active search rules.
    public int PruneToKeys(IReadOnlySet<string> validKeys)
    {
        lock (syncLock)
        {
            List<string> stale = states.Keys.Where(k => !validKeys.Contains(k)).ToList();
            foreach (string key in stale)
            {
                states.Remove(key);
            }
            return stale.Count;
        }
    }
}

public class SearchScheduler
{
    public const int DefaultHotSubCategoryThreshold = 2;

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

    private const int UrgentSlotsPerNormalSlot = 2;
    private const int NormalSlotsPerSlowSlot = 5;

    private readonly object syncLock = new object();
    private readonly Dictionary<string, DateTime> nextCheckUtc =
        new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> waitSeconds =
        new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
    private int urgentStreak;
    private int normalStreak;

    public string NextDue(IEnumerable<string> searches)
    {
        lock (syncLock)
        {
            string best = "";
            DateTime bestTime = DateTime.MaxValue;

            foreach (string search in searches)
            {
                DateTime due = nextCheckUtc.GetValueOrDefault(search, DateTime.MinValue);
                if (due < bestTime)
                {
                    best = search;
                    bestTime = due;
                }
            }

            if (best != "" && bestTime <= DateTime.UtcNow)
            {
                return best;
            }

            return "";
        }
    }

    // Tier-prioritized slot picker: Urgent jumps the queue (2 Urgent : 1 Normal so Normal never starves),
    // and Slow runs when no Urgent/Normal is due (or 1 Slow after 5 Normal slots).
    public KeywordFetchSlot? NextDueSlot(IReadOnlyList<KeywordFetchSlot> slots)
    {
        if (slots.Count == 0)
        {
            return null;
        }

        DateTime nowUtc = DateTime.UtcNow;
        KeywordFetchSlot? bestUrgent = null;
        KeywordFetchSlot? bestNormal = null;
        KeywordFetchSlot? bestSlow = null;
        DateTime oldestUrgent = DateTime.MaxValue;
        DateTime oldestNormal = DateTime.MaxValue;
        DateTime oldestSlow = DateTime.MaxValue;

        lock (syncLock)
        {
            foreach (KeywordFetchSlot slot in slots)
            {
                DateTime due = nextCheckUtc.GetValueOrDefault(slot.SlotKey, DateTime.MinValue);
                if (due > nowUtc)
                {
                    continue;
                }

                if (slot.Urgent)
                {
                    if (due < oldestUrgent)
                    {
                        oldestUrgent = due;
                        bestUrgent = slot;
                    }
                }
                else if (slot.Slow)
                {
                    if (due < oldestSlow)
                    {
                        oldestSlow = due;
                        bestSlow = slot;
                    }
                }
                else if (due < oldestNormal)
                {
                    oldestNormal = due;
                    bestNormal = slot;
                }
            }

            KeywordFetchSlot? bestNonUrgent = bestNormal != null && (bestSlow == null || normalStreak < NormalSlotsPerSlowSlot)
                ? bestNormal
                : (bestSlow ?? bestNormal);

            if (bestUrgent != null && (bestNonUrgent == null || urgentStreak < UrgentSlotsPerNormalSlot))
            {
                urgentStreak++;
                return bestUrgent;
            }

            if (bestNonUrgent != null)
            {
                urgentStreak = 0;
                if (bestNonUrgent == bestSlow)
                {
                    normalStreak = 0;
                }
                else
                {
                    normalStreak++;
                }
                return bestNonUrgent;
            }

            return null;
        }
    }

    // Staggers ONLY rules actually covered by a healthy (non-blind) L2 subcategory firehose bucket so startup
    // doesn't burst direct keyword queries for searches already watched by a subcategory feed.
    public void EnsureFirehoseBackupScheduled(
        IEnumerable<SearchRule> rules,
        bool fastCategoryMode,
        int hotSubCategoryThreshold = DefaultHotSubCategoryThreshold,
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
            DateTime nowUtc = DateTime.UtcNow;
            int idx = 0;
            foreach (SearchRule rule in ruleList)
            {
                string key = rule.Key;
                if (!IsCoveredByFirehose(rule, coveredFeeds, fastCategoryMode) || nextCheckUtc.ContainsKey(key))
                {
                    continue;
                }

                // Spread initial backup checks across ~10 min to ~55 min so startup doesn't hammer Marktplaats
                double delaySec = ApplyJitter(600 + (idx % 45) * 60);
                nextCheckUtc[key] = nowUtc.AddSeconds(delaySec);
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
            DateTime nowUtc = DateTime.UtcNow;
            foreach (string key in searchKeys)
            {
                nextCheckUtc[key] = nowUtc;
                waitSeconds.Remove(key);
            }
        }
    }

    // Wakes a rule's own schedule slot AND any grouped slot in its (Category, SubCategory) so tier edits take effect immediately.
    public void WakeUpRuleAndGroups(SearchRule rule)
    {
        lock (syncLock)
        {
            DateTime nowUtc = DateTime.UtcNow;
            nextCheckUtc[rule.Key] = nowUtc;
            waitSeconds.Remove(rule.Key);

            string groupPrefix = $"grp:{rule.Category}/{rule.SubCategory}:";
            List<string> groupKeys = nextCheckUtc.Keys
                .Where(k => k.StartsWith(groupPrefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (string gk in groupKeys)
            {
                nextCheckUtc[gk] = nowUtc;
                waitSeconds.Remove(gk);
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
                    wait = Math.Clamp(wait * 0.7, SlowStartSeconds, SlowMaxSeconds);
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
                        wait = Math.Clamp(wait / 2, MinSeconds, MaxSeconds);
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

            nextCheckUtc[search] = DateTime.UtcNow.AddSeconds(thisTime);
        }
    }

    public int SecondsUntil(string search)
    {
        lock (syncLock)
        {
            DateTime due = nextCheckUtc.GetValueOrDefault(search, DateTime.MinValue);
            return Math.Max(0, (int)(due - DateTime.UtcNow).TotalSeconds);
        }
    }

    public void Remove(string search)
    {
        lock (syncLock)
        {
            nextCheckUtc.Remove(search);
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
    public static List<FirehoseBucket> PlanFirehoseBuckets(IEnumerable<SearchRule> allRules, int hotSubCategoryThreshold = DefaultHotSubCategoryThreshold)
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
        int hotSubCategoryThreshold = DefaultHotSubCategoryThreshold,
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

    private static readonly char[] RootWordSeparators = { ' ', '-', '_', '/', ',', '.', '(', ')', '+', '&' };

    private static readonly HashSet<string> GenericGroupingStopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "defect", "defecte", "kapot", "kapotte", "stuk", "broken", "faulty", "geen", "beeld",
        "gaat", "niet", "aan", "zonder", "voet", "met", "voor", "van", "een", "the", "and",
        "pro", "max", "mini", "plus", "ultra", "lite", "slim", "disc", "digital", "edition",
        "gaming", "game", "pc", "tv", "auto", "fiets", "set", "combi", "bundel", "goed",
        "nieuw", "los", "alleen", "parts", "onderdelen", "scherm", "barst", "stickdrift",
        "drift", "wit", "zwart", "grijs", "zilver", "blauw", "rood", "inch", "oled", "qled",
        "led", "ips", "core", "intel", "amd", "sony", "apple", "samsung", "dell", "asus",
        "msi", "acer", "philips", "series", "super", "ti", "xt", "xtx", "ddr", "ram", "gpu", "cpu"
    };

    private static List<string> ExtractRootCandidates(string query)
    {
        string[] raw = (query ?? "").Trim().ToLowerInvariant().Split(RootWordSeparators, StringSplitOptions.RemoveEmptyEntries);
        List<string> candidates = new List<string>();
        foreach (string tok in raw)
        {
            if (tok.Length < 3 || !char.IsLetter(tok[0]) || GenericGroupingStopWords.Contains(tok))
            {
                continue;
            }
            if (!candidates.Contains(tok, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(tok);
            }
        }
        return candidates;
    }

    // Plans Marktplaats keyword fetch slots:
    // - Rules covered by a healthy L2 firehose bucket remain individual 1-rule backup slots (1-2h / 3-4h slow).
    // - Uncovered rules (including blind-bucket rules like Monitors/PS5) in the same (Category, SubCategory)
    //   that share a distinctive root keyword (e.g. "ps5", "monitor", "rtx", "ddr4", "ryzen") are collapsed into
    //   a single shared keyword fetch slot (same safe limit=30 browser URL, far fewer requests/cycle).
    // - If a grouped slot is ever marked blind in blindFeedKeys, it splits back to individual queries automatically.
    public static List<KeywordFetchSlot> PlanKeywordSlots(
        IReadOnlyList<SearchRule> allRules,
        bool fastCategoryMode,
        int hotSubCategoryThreshold = DefaultHotSubCategoryThreshold,
        IReadOnlySet<string>? blindFeedKeys = null)
    {
        List<KeywordFetchSlot> slots = new List<KeywordFetchSlot>();
        if (allRules.Count == 0)
        {
            return slots;
        }

        HashSet<string> coveredFeeds = fastCategoryMode
            ? GetCoveredFeedKeys(allRules, hotSubCategoryThreshold, blindFeedKeys)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        List<SearchRule> uncovered = new List<SearchRule>();
        foreach (SearchRule rule in allRules)
        {
            if (IsCoveredByFirehose(rule, coveredFeeds, fastCategoryMode))
            {
                slots.Add(new KeywordFetchSlot(
                    SlotKey: rule.Key,
                    FetchQuery: rule.Query,
                    Category: rule.Category,
                    SubCategory: rule.SubCategory,
                    Rules: new[] { rule },
                    Urgent: rule.Urgent,
                    Slow: rule.Slow && !rule.Urgent,
                    CoveredByFirehose: true));
            }
            else
            {
                uncovered.Add(rule);
            }
        }

        foreach (var catGroup in uncovered.GroupBy(r => (Cat: (r.Category ?? "").Trim().ToLowerInvariant(), Sub: r.SubCategory)))
        {
            List<SearchRule> remaining = catGroup.ToList();
            string cat = remaining[0].Category;
            int sub = remaining[0].SubCategory;

            while (remaining.Count >= 2)
            {
                Dictionary<string, List<SearchRule>> tokenToRules = new Dictionary<string, List<SearchRule>>(StringComparer.OrdinalIgnoreCase);
                foreach (SearchRule r in remaining)
                {
                    foreach (string tok in ExtractRootCandidates(r.Query))
                    {
                        string candidateKey = $"grp:{cat}/{sub}:{tok}";
                        if (blindFeedKeys != null && blindFeedKeys.Contains(candidateKey))
                        {
                            continue;
                        }

                        if (!tokenToRules.TryGetValue(tok, out List<SearchRule>? list))
                        {
                            list = new List<SearchRule>();
                            tokenToRules[tok] = list;
                        }
                        list.Add(r);
                    }
                }

                var best = tokenToRules
                    .Where(kv => kv.Value.Count >= 2)
                    .OrderByDescending(kv => kv.Value.Count)
                    .ThenByDescending(kv => kv.Key.Length)
                    .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();

                if (string.IsNullOrEmpty(best.Key))
                {
                    break;
                }

                List<SearchRule> chunk = best.Value
                    .OrderByDescending(r => r.Urgent)
                    .ThenBy(r => r.Slow)
                    .ToList();

                bool anyUrgent = chunk.Any(r => r.Urgent);
                bool allSlow = !anyUrgent && chunk.All(r => r.Slow);
                string slotKey = $"grp:{cat}/{sub}:{best.Key}";
                slots.Add(new KeywordFetchSlot(
                    SlotKey: slotKey,
                    FetchQuery: best.Key,
                    Category: cat,
                    SubCategory: sub,
                    Rules: chunk,
                    Urgent: anyUrgent,
                    Slow: allSlow,
                    CoveredByFirehose: false));

                HashSet<string> usedKeys = new HashSet<string>(chunk.Select(r => r.Key), StringComparer.OrdinalIgnoreCase);
                remaining.RemoveAll(r => usedKeys.Contains(r.Key));
            }

            foreach (SearchRule solo in remaining)
            {
                slots.Add(new KeywordFetchSlot(
                    SlotKey: solo.Key,
                    FetchQuery: solo.Query,
                    Category: solo.Category,
                    SubCategory: solo.SubCategory,
                    Rules: new[] { solo },
                    Urgent: solo.Urgent,
                    Slow: solo.Slow && !solo.Urgent,
                    CoveredByFirehose: false));
            }
        }

        return slots;
    }

    private static readonly string[] GpuBonusHeadroomMarkers =
    {
        "rtx", "gtx", "rx 5", "rx 6", "rx 7", "rx 9", "radeon", "geforce", "videokaart", "arc a", "arc b"
    };

    // Gives 1.5x PriceCents API headroom ONLY where a valuable hardware bundle bonus is actually possible
    // (CPU, motherboard, and GPU searches). Whole PCs (gaming pc), MacBooks/laptops, monitors, consoles,
    // phones, and cars use their exact 1.0x max so shop DAGTOPPERs above max are filtered out cleanly.
    public static bool UsesHardwareBonusHeadroom(SearchRule rule)
    {
        if (rule.IsCarRule || rule.SubCategory is 339 or 325 or 328 or 336)
        {
            return false;
        }

        if (Filters.CanHaveHiddenValuableBonus(rule))
        {
            return true;
        }

        string qLower = (rule.Query ?? "").ToLowerInvariant();
        if (qLower == "" || Filters.IsWholeComputerQuery(qLower))
        {
            return false;
        }

        if (rule.SubCategory == 353)
        {
            return true;
        }

        foreach (string kw in GpuBonusHeadroomMarkers)
        {
            if (qLower.Contains(kw, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // Computes the highest API max price (in whole euros) for a firehose bucket or keyword slot,
    // using 1.5x max on hardware rules for bundle bonuses and 1.0x max on non-hardware (e.g. consoles, cars).
    public static int ComputeApiMaxPriceEuros(IEnumerable<(SearchRule Rule, int EffectiveMax)> rulesWithMax)
    {
        int best = -1;
        foreach (var (rule, effMax) in rulesWithMax)
        {
            int baseMax = Math.Max(rule.MaxPrice, effMax);
            int allowed = baseMax > 0 && UsesHardwareBonusHeadroom(rule)
                ? (int)Math.Ceiling(baseMax * 1.5)
                : baseMax;
            if (allowed > best)
            {
                best = allowed;
            }
        }
        return best;
    }

    // Builds Marktplaats's native price-cap query parameter with lower bound 0 so "Bieden" (€0) ads stay included.
    public static string BuildPriceRangeQueryParam(int maxEuros)
    {
        if (maxEuros < 0)
        {
            return "";
        }

        long cents = (long)maxEuros * 100L;
        return $"&attributeRanges[]=PriceCents:0:{cents}";
    }

    // Smart per-category firehose timing (limit=30, normal non-DAGTOPPER ads only):
    // - Urgent buckets (e.g. GPUs, MacBooks): active ~45-60s, gentle quiet backoff 60s -> 80s -> 100s -> 120s
    //   when 0 new ads arrive (snaps right back to 45-60s on first new ad), ~2 min (120s) at night.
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

            if (normalNewCount >= 5)
            {
                return 45;
            }

            if (quietFirstRun || normalNewCount > 0)
            {
                return 60;
            }

            // Gentle quiet backoff on urgent buckets (60 -> 80 -> 100 -> 120s) so quiet subcategories
            // don't starve uncovered keyword searches; snaps back to 45-60s as soon as a new ad lands.
            double prevUrg = previousWaitSeconds > 0 ? previousWaitSeconds : 60;
            return Math.Min(120, Math.Max(60, prevUrg + 20));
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
        int hotSubCategoryThreshold = DefaultHotSubCategoryThreshold,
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

        List<KeywordFetchSlot> keywordSlots = PlanKeywordSlots(rules, fastCategoryMode, hotSubCategoryThreshold, blindFeedKeys);
        foreach (KeywordFetchSlot slot in keywordSlots)
        {
            if (slot.CoveredByFirehose)
            {
                reqPerHour += slot.Slow && !slot.Urgent ? 0.3 : 0.75; // 1-2h (or 3-4h slow) safety sweep
            }
            else if (slot.Urgent)
            {
                reqPerHour += 24.0; // ~2.5m cadence
            }
            else if (slot.Slow)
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
