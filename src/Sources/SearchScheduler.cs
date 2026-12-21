namespace MarktplaatsNotifier;

public record FirehoseBucket(
    string FeedKey,
    string L1Category,
    int L2SubCategory,
    bool IsHotSubCategory,
    int MaxRulePriceEuros = int.MaxValue,
    int MinRulePriceEuros = 0)
{
    public const string HighBandSuffix = "#hi";

    public bool IsHighBand => MinRulePriceEuros > 0;

    public bool IsValuableOrBusy(bool hasUrgentRule)
    {
        return IsHotSubCategory ||
               hasUrgentRule ||
               L1Category.Equals("322", StringComparison.OrdinalIgnoreCase) || // Computers en Software (GPUs, CPUs, PCs, MacBooks)
               L1Category.Equals("356", StringComparison.OrdinalIgnoreCase);   // Spelcomputers en Games (Consoles)
    }

    public bool MatchesRule(SearchRule rule, HashSet<string>? hotFeedKeys, int effectiveMaxPrice = -1)
    {
        if (!rule.Category.Equals(L1Category, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int ruleMax = effectiveMaxPrice >= 0 ? Math.Max(rule.MaxPrice, effectiveMaxPrice) : rule.MaxPrice;
        if (MinRulePriceEuros > 0 && ruleMax <= MinRulePriceEuros)
        {
            return false;
        }
        if (MaxRulePriceEuros < int.MaxValue && ruleMax > MaxRulePriceEuros)
        {
            return false;
        }

        if (L2SubCategory > 0)
        {
            return rule.SubCategory == L2SubCategory;
        }

        return rule.SubCategory == 0 ||
               hotFeedKeys == null ||
               !hotFeedKeys.Contains($"{rule.Category}/{rule.SubCategory}");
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

public sealed record FirehosePageOutcome(
    int PageNumber,
    int TotalAds,
    int NormalTotal,
    int NormalNew,
    long HighestNumericId,
    bool BottomIsOld);

public sealed record FirehoseCatchUpSummary(
    long NewWatermark,
    bool Page1Overflowed,
    bool CatchUpIncomplete,
    int Page1TotalAds,
    int Page1NormalTotal,
    int Page1NormalNew,
    int PagesFetched,
    bool AbortedDueToPause,
    IReadOnlyList<FirehosePageOutcome> Pages);

public sealed record EvaluatedKeywordAd(
    Listing Ad,
    bool IsOld,
    long NumericId,
    bool HasNumericId);

public sealed record KeywordBatchEvaluation(
    IReadOnlyList<EvaluatedKeywordAd> Items,
    long HighestNumericId,
    int NormalAdsCount,
    bool QuietFirstRun);

public sealed record UserSlotInput(
    string UserId,
    bool IsOwner,
    string Postcode,
    bool FastCategoryMode,
    IReadOnlyList<SearchRule> Rules,
    Func<SearchRule, int>? GetEffectiveMax = null);

public sealed record SharedSlotSubscriber(
    string UserId,
    bool IsOwner,
    string Postcode,
    string OriginalSlotKey,
    bool CoveredByFirehose,
    IReadOnlyList<SearchRule> Rules);

public sealed record SharedKeywordSlot(
    string SlotKey,
    string FetchQuery,
    string Category,
    int SubCategory,
    bool Urgent,
    bool Slow,
    bool CoveredByFirehose,
    bool IsGrouped,
    bool IncludesOwner,
    string RequestPostcode,
    int ApiMaxPriceEuros,
    IReadOnlyList<SharedSlotSubscriber> Subscribers,
    bool IsRepairOnly = false)
{
    public bool IsMergedAcrossUsers => Subscribers
        .Select(s => s.UserId)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Skip(1)
        .Any();
}

public class NonOwnerRequestTracker
{
    private readonly object syncLock = new object();
    private readonly Dictionary<string, Queue<DateTime>> requestsByUser =
        new Dictionary<string, Queue<DateTime>>(StringComparer.OrdinalIgnoreCase);

    public int MaxRequestsPerHour { get; set; }

    public NonOwnerRequestTracker(int maxRequestsPerHour = BotSettings.DefaultNonOwnerMaxRequestsPerHour)
    {
        MaxRequestsPerHour = Math.Max(1, maxRequestsPerHour);
    }

    private void PruneUnlocked(Queue<DateTime> q, DateTime utcNow)
    {
        DateTime cutoff = utcNow.AddHours(-1);
        while (q.Count > 0 && q.Peek() < cutoff)
        {
            q.Dequeue();
        }
    }

    public int GetHourlyCount(string userId, DateTime? utcNowOverride = null)
    {
        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (syncLock)
        {
            if (!requestsByUser.TryGetValue(userId, out Queue<DateTime>? q))
            {
                return 0;
            }
            PruneUnlocked(q, utcNow);
            return q.Count;
        }
    }

    public bool CanMakeRequest(string userId, DateTime? utcNowOverride = null)
    {
        return GetHourlyCount(userId, utcNowOverride) < MaxRequestsPerHour;
    }

    public void RecordRequest(string userId, DateTime? utcNowOverride = null)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return;
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (syncLock)
        {
            if (!requestsByUser.TryGetValue(userId, out Queue<DateTime>? q))
            {
                q = new Queue<DateTime>();
                requestsByUser[userId] = q;
            }
            PruneUnlocked(q, utcNow);
            q.Enqueue(utcNow);
        }
    }
}

public class OwnerPrioritySlotPicker
{
    private const int OwnerTurnsPerNonOwnerTurn = 2;

    private readonly object syncLock = new object();
    private int ownerStreak;
    private int nonOwnerTurnOffset;

    public const double TightBudgetRepairDeferThreshold = 0.85;
    public static readonly TimeSpan MaxDeferredSlotOverdue = TimeSpan.FromMinutes(90);

    // Picks the next due shared slot with 2:1 owner turn priority, per-non-owner hourly request caps,
    // and working-hardware-first priority (repairs/defect & slow run on leftover budget; deferred at >=85% hourly budget usage).
    public SharedKeywordSlot? PickNextDue(
        IReadOnlyList<SharedKeywordSlot> slots,
        Func<SharedKeywordSlot, DateTime> getEarliestDueUtc,
        NonOwnerRequestTracker? nonOwnerLimiter = null,
        DateTime? utcNowOverride = null,
        double budgetUtilization = 0.0)
    {
        if (slots.Count == 0)
        {
            return null;
        }

        DateTime nowUtc = utcNowOverride ?? DateTime.UtcNow;
        bool tightBudget = budgetUtilization >= TightBudgetRepairDeferThreshold;
        List<(SharedKeywordSlot Slot, DateTime Due)> ownerDue = new List<(SharedKeywordSlot, DateTime)>();
        List<(SharedKeywordSlot Slot, DateTime Due)> otherDue = new List<(SharedKeywordSlot, DateTime)>();

        foreach (SharedKeywordSlot slot in slots)
        {
            DateTime due = getEarliestDueUtc(slot);
            if (due > nowUtc)
            {
                continue;
            }

            // Defer repair/slow slots when hourly usage is >=85%, except never-polled slots (so hot-added
            // searches get their initial warm-up check) and slots starved >=90m past due.
            bool neverPolled = due == DateTime.MinValue;
            bool severelyOverdue = !neverPolled && (nowUtc - due) >= MaxDeferredSlotOverdue;
            if (tightBudget && (slot.IsRepairOnly || slot.Slow) && !neverPolled && !severelyOverdue)
            {
                continue;
            }

            if (slot.IncludesOwner)
            {
                ownerDue.Add((slot, due));
            }
            else
            {
                if (nonOwnerLimiter != null &&
                    !slot.Subscribers.Any(sub => nonOwnerLimiter.CanMakeRequest(sub.UserId, nowUtc)))
                {
                    continue;
                }
                otherDue.Add((slot, due));
            }
        }

        if (ownerDue.Count == 0 && otherDue.Count == 0)
        {
            return null;
        }

        static int SlotPriorityRank(SharedKeywordSlot s, DateTime due, DateTime now)
        {
            if (!s.IsRepairOnly && s.Urgent) return 0; // Working urgent hardware first
            // Promote starved direct (uncovered) repair/slow slots right behind urgent so normal slots can't starve them forever.
            if (!s.CoveredByFirehose && (s.IsRepairOnly || s.Slow) &&
                due != DateTime.MinValue && (now - due) >= MaxDeferredSlotOverdue)
            {
                return 1;
            }
            if (!s.IsRepairOnly && !s.Slow) return 2;  // Working normal hardware
            if (s.IsRepairOnly && s.Urgent) return 3;  // Repair urgent
            if (s.IsRepairOnly && !s.Slow) return 4;   // Repair normal
            return 5;                                  // Slow last
        }

        SharedKeywordSlot PickBestByTier(List<(SharedKeywordSlot Slot, DateTime Due)> candidates)
        {
            return candidates
                .OrderBy(c => SlotPriorityRank(c.Slot, c.Due, nowUtc))
                .ThenBy(c => c.Slot.CoveredByFirehose ? 1 : 0) // Direct uncovered searches beat firehose safety sweeps
                .ThenBy(c => c.Due)
                .First().Slot;
        }

        lock (syncLock)
        {
            if (ownerDue.Count > 0 && (otherDue.Count == 0 || ownerStreak < OwnerTurnsPerNonOwnerTurn))
            {
                if (otherDue.Count > 0)
                {
                    ownerStreak++;
                }
                return PickBestByTier(ownerDue);
            }

            if (otherDue.Count > 0)
            {
                ownerStreak = 0;

                // Round-robin across non-owner users so one heavy non-owner can't starve other friends
                List<string> distinctUsers = otherDue
                    .Select(x => x.Slot.Subscribers[0].UserId)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                string targetUser = distinctUsers[nonOwnerTurnOffset % distinctUsers.Count];
                nonOwnerTurnOffset = (nonOwnerTurnOffset + 1) % distinctUsers.Count;

                List<(SharedKeywordSlot Slot, DateTime Due)> userSlots = otherDue
                    .Where(x => x.Slot.Subscribers.Any(s => s.UserId.Equals(targetUser, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                return PickBestByTier(userSlots.Count > 0 ? userSlots : otherDue);
            }

            return PickBestByTier(ownerDue);
        }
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
    private const double FirehoseBackupMinSeconds = 7200;       // 2h safety sweep (healthy bucket)
    private const double FirehoseBackupMaxSeconds = 14400;      // 4h safety sweep (healthy bucket)
    private const double OverflowFirehoseBackupMinSeconds = 900;  // 15 min temporary safety sweep after bucket overflow
    private const double OverflowFirehoseBackupMaxSeconds = 1200; // 20 min temporary safety sweep after bucket overflow
    private const double SlowFirehoseBackupMinSeconds = 14400;  // 4h safety sweep for slow tier
    private const double SlowFirehoseBackupMaxSeconds = 21600;  // 6h safety sweep for slow tier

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

    public DateTime GetNextCheckUtc(string slotKey)
    {
        lock (syncLock)
        {
            return nextCheckUtc.GetValueOrDefault(slotKey, DateTime.MinValue);
        }
    }

    // Staggers ONLY rules actually covered by a healthy (non-blind) L2 subcategory firehose bucket so startup
    // doesn't burst direct keyword queries for searches already watched by a subcategory feed.
    public void EnsureFirehoseBackupScheduled(
        IEnumerable<SearchRule> rules,
        bool fastCategoryMode,
        int hotSubCategoryThreshold = DefaultHotSubCategoryThreshold,
        IReadOnlySet<string>? blindFeedKeys = null,
        Func<SearchRule, int>? getEffectiveMax = null,
        IReadOnlyDictionary<string, FirehoseBucket>? sharedCoveredBuckets = null,
        IReadOnlySet<string>? recentlyOverflowedFeedKeys = null)
    {
        if (!fastCategoryMode)
        {
            return;
        }

        List<SearchRule> ruleList = rules.ToList();
        IReadOnlyDictionary<string, FirehoseBucket> coveredBuckets = sharedCoveredBuckets
            ?? GetCoveredBuckets(ruleList, hotSubCategoryThreshold, blindFeedKeys, getEffectiveMax);

        lock (syncLock)
        {
            DateTime nowUtc = DateTime.UtcNow;
            int idx = 0;
            foreach (SearchRule rule in ruleList)
            {
                string key = rule.Key;
                int effMax = EffectiveRuleMax(rule, getEffectiveMax);
                FirehoseBucket? covering = TryGetCoveringBucket(rule, coveredBuckets, fastCategoryMode, effMax);
                if (covering == null || nextCheckUtc.ContainsKey(key))
                {
                    continue;
                }

                bool overflowedBucket = recentlyOverflowedFeedKeys != null && recentlyOverflowedFeedKeys.Contains(covering.FeedKey);
                if (overflowedBucket && !(rule.Slow && !rule.Urgent))
                {
                    double ovDelay = ApplyJitter(OverflowFirehoseBackupMinSeconds + (idx % 6) * 50);
                    nextCheckUtc[key] = nowUtc.AddSeconds(ovDelay);
                    waitSeconds[key] = OverflowFirehoseBackupMinSeconds;
                }
                else
                {
                    // Spread initial backup checks across ~10 min to ~55 min so startup doesn't hammer Marktplaats
                    double delaySec = ApplyJitter(600 + (idx % 45) * 60);
                    nextCheckUtc[key] = nowUtc.AddSeconds(delaySec);
                    waitSeconds[key] = rule.Slow ? SlowFirehoseBackupMinSeconds : FirehoseBackupMinSeconds;
                }
                idx++;
            }
        }
    }

    // Temporarily pulls ONLY an overflowing bucket's safety re-check slots down to 15-20 min
    // without touching any other bucket's rules.
    public void AccelerateFirehoseBackup(IEnumerable<string> searchKeys, DateTime? utcNowOverride = null)
    {
        DateTime nowUtc = utcNowOverride ?? DateTime.UtcNow;
        lock (syncLock)
        {
            int idx = 0;
            foreach (string key in searchKeys)
            {
                double targetSec = ApplyJitter(OverflowFirehoseBackupMinSeconds + (idx % 6) * 50);
                DateTime capDue = nowUtc.AddSeconds(targetSec);
                if (!nextCheckUtc.TryGetValue(key, out DateTime currentDue) || currentDue > capDue)
                {
                    nextCheckUtc[key] = capDue;
                }
                waitSeconds[key] = OverflowFirehoseBackupMinSeconds;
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
        bool slow = false,
        bool recentlyOverflowedBucket = false)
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
                else if (recentlyOverflowedBucket)
                {
                    // Temporary 15-20 min safety sweep ONLY while this specific bucket overflowed within the last hour
                    double prevOv = waitSeconds.GetValueOrDefault(search, OverflowFirehoseBackupMinSeconds);
                    wait = foundNew || urgent
                        ? OverflowFirehoseBackupMinSeconds
                        : Math.Clamp(prevOv * 1.15, OverflowFirehoseBackupMinSeconds, OverflowFirehoseBackupMaxSeconds);
                    if (night)
                    {
                        wait = OverflowFirehoseBackupMaxSeconds;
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

    public static int EffectiveRuleMax(SearchRule rule, Func<SearchRule, int>? getEffectiveMax = null)
    {
        return getEffectiveMax != null ? Math.Max(rule.MaxPrice, getEffectiveMax(rule)) : rule.MaxPrice;
    }

    // Computes a cheap-band price cap per L2 bucket so a single expensive rule (e.g. €650 RTX laptop)
    // does not raise the whole firehose cap to €650 and cause constant overflows.
    // Uses lower median so outliers cannot inflate the cap; floor is €200.
    public static int ComputeBucketPriceBandCap(IEnumerable<int> effectiveMaxPrices)
    {
        List<int> positive = effectiveMaxPrices.Where(p => p > 0).OrderBy(p => p).ToList();
        if (positive.Count == 0)
        {
            return int.MaxValue;
        }

        int lowerMedian = positive[(positive.Count - 1) / 2];
        long doubled = (long)lowerMedian * 2L;
        return (int)Math.Min(int.MaxValue, Math.Max(200L, doubled));
    }

    // Plans Marktplaats L2-only firehose buckets with price-band splitting:
    // - L1-only feeds are intentionally skipped because Marktplaats fills them with 100% DAGTOPPERs.
    // - For each L2 subcategory, only cheap-band rules (max <= max(€200, 2x lower-median)) stay in the firehose
    //   bucket; expensive outlier rules drop out into direct keyword slots cleanly.
    // - A firehose bucket is created only if >= hotSubCategoryThreshold eligible rules remain.
    public static List<FirehoseBucket> PlanFirehoseBuckets(
        IEnumerable<SearchRule> allRules,
        int hotSubCategoryThreshold = DefaultHotSubCategoryThreshold,
        Func<SearchRule, int>? getEffectiveMax = null)
    {
        return PlanFirehoseBuckets(
            allRules.Select(r => (r, EffectiveRuleMax(r, getEffectiveMax))),
            hotSubCategoryThreshold);
    }

    public static List<FirehoseBucket> PlanFirehoseBuckets(
        IEnumerable<(SearchRule Rule, int EffectiveMax)> allRulesWithMax,
        int hotSubCategoryThreshold = DefaultHotSubCategoryThreshold)
    {
        int threshold = Math.Max(1, hotSubCategoryThreshold);
        List<(FirehoseBucket Bucket, int Count)> built = new List<(FirehoseBucket, int)>();

        foreach (var group in allRulesWithMax
                     .Where(x => x.Rule.Category != "" && x.Rule.SubCategory > 0)
                     .GroupBy(x => (Cat: x.Rule.Category, Sub: x.Rule.SubCategory)))
        {
            List<(SearchRule Rule, int Max)> withMax = group
                .Select(x => (x.Rule, Math.Max(x.Rule.MaxPrice, x.EffectiveMax)))
                .ToList();
            int priceBandCap = ComputeBucketPriceBandCap(withMax.Select(x => x.Max));
            string baseFeedKey = $"{group.Key.Cat}/{group.Key.Sub}";
            int lowCount = withMax.Count(x => x.Max <= priceBandCap);
            if (lowCount >= threshold)
            {
                built.Add((
                    new FirehoseBucket(baseFeedKey, group.Key.Cat, group.Key.Sub, IsHotSubCategory: true, MaxRulePriceEuros: priceBandCap),
                    lowCount));
            }

            if (priceBandCap < int.MaxValue)
            {
                List<(SearchRule Rule, int Max)> highRules = withMax.Where(x => x.Max > priceBandCap).ToList();
                bool hasNonSlowHigh = highRules.Any(x => !x.Rule.Slow || x.Rule.Urgent);
                if (highRules.Count >= threshold && (hasNonSlowHigh || highRules.Count >= 3))
                {
                    int highMax = highRules.Max(x => x.Max);
                    string hiFeedKey = baseFeedKey + FirehoseBucket.HighBandSuffix;
                    built.Add((
                        new FirehoseBucket(hiFeedKey, group.Key.Cat, group.Key.Sub, IsHotSubCategory: true, MaxRulePriceEuros: highMax, MinRulePriceEuros: priceBandCap),
                        highRules.Count));
                }
            }
        }

        return built
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Bucket.L1Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Bucket.L2SubCategory)
            .ThenBy(x => x.Bucket.MinRulePriceEuros)
            .Select(x => x.Bucket)
            .ToList();
    }

    // Returns the API min_price floor (in euros) to request when polling a firehose bucket.
    // Normally a #hi bucket polls from MinRulePriceEuros upward because its low-band sibling
    // matches #hi rules on ads strictly below that floor. When no healthy (non-blind) low-band
    // sibling exists (fewer than 2 cheap rules or the low bucket is blind), drop the floor to 0
    // so #hi rules never miss cheaper ads below the floor.
    public static int GetEffectiveBucketMinPriceEuros(
        FirehoseBucket bucket,
        IReadOnlySet<string>? healthyFeedKeys,
        int? lowApiCapEuros = null)
    {
        if (!bucket.IsHighBand)
        {
            return 0;
        }

        string lowFeedKey = $"{bucket.L1Category}/{bucket.L2SubCategory}";
        if (healthyFeedKeys == null || !healthyFeedKeys.Contains(lowFeedKey)) return 0;
        // A healthy low bucket can have an actual API cap below the planned
        // split. Start the high request at that cap to keep the ranges contiguous.
        return lowApiCapEuros is >= 0
            ? Math.Min(bucket.MinRulePriceEuros, lowApiCapEuros.Value)
            : bucket.MinRulePriceEuros;
    }

    // Returns true when a #hi bucket has no healthy low sibling (and the low feed isn't marked blind),
    // so we also run one focused under-floor page (0..MinRulePriceEuros) to ensure cheaper steals
    // aren't crowded out of the wider 0..MaxRulePriceEuros sweep.
    public static bool ShouldPollUnderFloorPass(
        FirehoseBucket bucket,
        IReadOnlySet<string>? healthyFeedKeys,
        IReadOnlySet<string>? blindFeedKeys = null)
    {
        if (!bucket.IsHighBand || bucket.MinRulePriceEuros <= 0)
        {
            return false;
        }

        string lowFeedKey = $"{bucket.L1Category}/{bucket.L2SubCategory}";
        if (healthyFeedKeys != null && healthyFeedKeys.Contains(lowFeedKey))
        {
            return false;
        }

        if (blindFeedKeys != null && blindFeedKeys.Contains(lowFeedKey))
        {
            return false;
        }

        return true;
    }

    // Single source of truth for healthy (non-blind) firehose buckets including each bucket's price-band cap.
    public static Dictionary<string, FirehoseBucket> GetCoveredBuckets(
        IEnumerable<SearchRule> allRules,
        int hotSubCategoryThreshold = DefaultHotSubCategoryThreshold,
        IReadOnlySet<string>? blindFeedKeys = null,
        Func<SearchRule, int>? getEffectiveMax = null)
    {
        return GetCoveredBuckets(
            allRules.Select(r => (r, EffectiveRuleMax(r, getEffectiveMax))),
            hotSubCategoryThreshold,
            blindFeedKeys);
    }

    public static Dictionary<string, FirehoseBucket> GetCoveredBuckets(
        IEnumerable<(SearchRule Rule, int EffectiveMax)> allRulesWithMax,
        int hotSubCategoryThreshold = DefaultHotSubCategoryThreshold,
        IReadOnlySet<string>? blindFeedKeys = null)
    {
        Dictionary<string, FirehoseBucket> map = new Dictionary<string, FirehoseBucket>(StringComparer.OrdinalIgnoreCase);
        foreach (FirehoseBucket bucket in PlanFirehoseBuckets(allRulesWithMax, hotSubCategoryThreshold))
        {
            if (blindFeedKeys != null && blindFeedKeys.Contains(bucket.FeedKey))
            {
                continue;
            }

            map[bucket.FeedKey] = bucket;
        }
        return map;
    }

    public static HashSet<string> GetCoveredFeedKeys(
        IEnumerable<SearchRule> allRules,
        int hotSubCategoryThreshold = DefaultHotSubCategoryThreshold,
        IReadOnlySet<string>? blindFeedKeys = null,
        Func<SearchRule, int>? getEffectiveMax = null)
    {
        return new HashSet<string>(
            GetCoveredBuckets(allRules, hotSubCategoryThreshold, blindFeedKeys, getEffectiveMax).Keys,
            StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsCoveredByFirehose(SearchRule rule, HashSet<string> coveredFeedKeys, bool fastCategoryMode)
    {
        if (!fastCategoryMode || rule.Category == "" || rule.SubCategory <= 0)
        {
            return false;
        }

        string baseKey = $"{rule.Category}/{rule.SubCategory}";
        return coveredFeedKeys.Contains(baseKey) || coveredFeedKeys.Contains(baseKey + FirehoseBucket.HighBandSuffix);
    }

    // Returns the exact covering firehose bucket (low band or #hi band) for a rule, or null if uncovered.
    public static FirehoseBucket? TryGetCoveringBucket(
        SearchRule rule,
        IReadOnlyDictionary<string, FirehoseBucket> coveredBuckets,
        bool fastCategoryMode,
        int effectiveMaxPrice = -1)
    {
        if (!fastCategoryMode || rule.Category == "" || rule.SubCategory <= 0)
        {
            return null;
        }

        string baseKey = $"{rule.Category}/{rule.SubCategory}";
        if (coveredBuckets.TryGetValue(baseKey, out FirehoseBucket? lowBucket) &&
            lowBucket.MatchesRule(rule, hotFeedKeys: null, effectiveMaxPrice: effectiveMaxPrice))
        {
            return lowBucket;
        }

        string hiKey = baseKey + FirehoseBucket.HighBandSuffix;
        if (coveredBuckets.TryGetValue(hiKey, out FirehoseBucket? hiBucket) &&
            hiBucket.MatchesRule(rule, hotFeedKeys: null, effectiveMaxPrice: effectiveMaxPrice))
        {
            return hiBucket;
        }

        return null;
    }

    // Exact price-band-aware coverage check shared by firehose planning and keyword slot planning
    // so every rule lands in exactly one place (firehose feed OR direct keyword slot).
    public static bool IsCoveredByFirehose(
        SearchRule rule,
        IReadOnlyDictionary<string, FirehoseBucket> coveredBuckets,
        bool fastCategoryMode,
        int effectiveMaxPrice = -1)
    {
        return TryGetCoveringBucket(rule, coveredBuckets, fastCategoryMode, effectiveMaxPrice) != null;
    }

    public static bool IsRepairRule(SearchRule rule)
    {
        return rule.Defect || Filters.QueryHasFaultWords(rule.Query);
    }

    public static bool IsRepairOnlySlot(IEnumerable<SearchRule> rules)
    {
        bool any = false;
        foreach (SearchRule r in rules)
        {
            any = true;
            if (!IsRepairRule(r))
            {
                return false;
            }
        }
        return any;
    }

    // Priority tier for firehose category buckets:
    // 0 = working hardware with Urgent rule, 1 = working hardware normal, 2 = repair/defect-only or slow-only (leftover budget).
    public static int GetBucketPriorityTier(IEnumerable<SearchRule> rules)
    {
        bool hasWorkingUrgent = false;
        bool hasWorkingNonSlow = false;
        foreach (SearchRule r in rules)
        {
            if (!IsRepairRule(r))
            {
                if (r.Urgent) hasWorkingUrgent = true;
                if (!r.Slow || r.Urgent) hasWorkingNonSlow = true;
            }
        }

        if (hasWorkingUrgent) return 0;
        if (hasWorkingNonSlow) return 1;
        return 2;
    }

    // Marktplaats numeric IDs advance ~800k/day; an unseen ad whose ID sits >=1.5M (~2 days) below
    // the current watermark is almost certainly an older (>48h) ad that was pushed back up.
    public const long PushedUpIdGapThreshold = 1_500_000;

    public static bool IsFarBelowWatermark(
        long idNumber,
        bool hasNumericId,
        long currentWatermark,
        long threshold = PushedUpIdGapThreshold)
    {
        return hasNumericId &&
               currentWatermark > threshold &&
               idNumber > 0 &&
               (currentWatermark - idNumber) >= threshold;
    }

    private static bool IsPostedOlderThanWindow(Listing ad, DateTime utcNow)
    {
        if (ad.PostedAtUtc != DateTime.MinValue)
        {
            return utcNow - ad.PostedAtUtc > ProcessedIdStore.DefaultTtl;
        }
        if (ad.PostedAt != DateTime.MinValue)
        {
            return utcNow.ToLocalTime() - ad.PostedAt > ProcessedIdStore.DefaultTtl;
        }
        return false;
    }

    // Executes page 1 and up to maxExtraPages (default 2: offset 30, 60) catch-up pages for a category firehose
    // using ONE shared per-page processor:
    // - Skips DAGTOPPERs on every page and deduplicates ads shifted across pages during the request gap.
    // - "Caught up" is determined by whether the BOTTOM normal ad on the page is <= currentWatermark (or already processed),
    //   so 1 pushed-up old ad near the top + 29 new ads below still correctly triggers catch-up!
    // - Uses the 48h ProcessedIdStore so late-published new ads whose numeric ID is below currentWatermark are STILL caught.
    // - Updates watermark ONLY after all pages finish.
    public static async Task<FirehoseCatchUpSummary> RunFirehoseWithCatchUpAsync(
        Func<int, Task<(List<Listing> Ads, bool SkippedDueToPause)>> fetchPageAsync,
        long currentWatermark,
        Func<Listing, int, bool, Task> onNormalAdAsync,
        Action<List<Listing>, int>? onRawPageFetched = null,
        int pageSize = 30,
        int maxExtraPages = 2,
        ProcessedIdStore? processedIds = null,
        string scopeKey = "",
        DateTime? utcNowOverride = null)
    {
        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        bool useStore = processedIds != null && !string.IsNullOrWhiteSpace(scopeKey);
        bool scopeHadHistory = useStore && processedIds!.HasScopeHistory(scopeKey, utcNow);
        bool quiet = currentWatermark <= 0 && !scopeHadHistory;
        long highestAcrossPages = currentWatermark;
        List<FirehosePageOutcome> outcomes = new List<FirehosePageOutcome>();
        HashSet<string> handledIdsThisRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task<(FirehosePageOutcome Outcome, int RawNormalCount)> ProcessSinglePageAsync(List<Listing> pageAds, int pageNumber)
        {
            long pageHighest = 0;
            int normalTotal = 0;
            int normalNew = 0;
            bool bottomIsOld = false;

            // Filter out DAGTOPPERs on every page so promoted old listings never pollute watermarks or falsely trigger caught-up
            List<Listing> normalAds = new List<Listing>(pageAds.Count);
            foreach (Listing ad in pageAds)
            {
                if (!ad.IsBumped)
                {
                    normalAds.Add(ad);
                }
            }

            int rawNormalCount = normalAds.Count;
            bool[] alreadyProcessedFlags = new bool[rawNormalCount];
            bool[] hasNumFlags = new bool[rawNormalCount];
            long[] numIds = new long[rawNormalCount];
            int lastAlreadyProcessedIdx = -1;
            int lastHigherIdIdx = -1;

            for (int i = 0; i < rawNormalCount; i++)
            {
                Listing ad = normalAds[i];
                long idNumber = 0;
                bool hasNum = ad.Id.Length > 1 && long.TryParse(ad.Id.AsSpan(1), out idNumber);
                hasNumFlags[i] = hasNum;
                numIds[i] = hasNum ? idNumber : 0;

                bool alreadyProcessed = scopeHadHistory && processedIds!.Contains(scopeKey, ad.Id, utcNow);
                alreadyProcessedFlags[i] = alreadyProcessed;
                if (alreadyProcessed)
                {
                    lastAlreadyProcessedIdx = i;
                }
                if (hasNum && idNumber > currentWatermark)
                {
                    lastHigherIdIdx = i;
                }
            }

            int alreadyProcessedBefore = 0;
            for (int i = 0; i < rawNormalCount; i++)
            {
                Listing ad = normalAds[i];
                bool hasNum = hasNumFlags[i];
                long idNumber = numIds[i];
                bool alreadyProcessed = alreadyProcessedFlags[i];

                // Old ads sliding up from page 2 onto the bottom tail after deletions sit strictly below
                // all higher-ID ads and strictly below >=3 already-processed ads on the page.
                bool inSlideUpTail = scopeHadHistory &&
                                     alreadyProcessedBefore >= 3 &&
                                     i > lastAlreadyProcessedIdx &&
                                     i > lastHigherIdIdx;
                if (alreadyProcessed)
                {
                    alreadyProcessedBefore++;
                }

                // Deduplicate ads that shifted from page 1 onto page 2 during the ~6s gap between requests
                if (!string.IsNullOrEmpty(ad.Id) && !handledIdsThisRun.Add(ad.Id))
                {
                    continue;
                }

                normalTotal++;
                if (hasNum)
                {
                    if (idNumber > pageHighest)
                    {
                        pageHighest = idNumber;
                    }
                    if (idNumber > highestAcrossPages)
                    {
                        highestAcrossPages = idNumber;
                    }
                }

                bool isOld;
                if (quiet)
                {
                    isOld = true;
                }
                else if (alreadyProcessed)
                {
                    isOld = true;
                }
                else if (hasNum && idNumber > currentWatermark)
                {
                    isOld = false;
                }
                else if (scopeHadHistory)
                {
                    // Never seen in this scope in the last 48h despite numeric ID <= watermark:
                    // treat as a brand-new late-published ad unless it slid up at the page-2 tail or is >48h old.
                    isOld = inSlideUpTail || IsPostedOlderThanWindow(ad, utcNow);
                }
                else
                {
                    // Cold ProcessedIdStore with restored numeric watermark: use numeric watermark on this 1 warm-up pass
                    isOld = hasNum && idNumber <= currentWatermark;
                }

                // Track the BOTTOM normal ad on this page chronologically for caught-up detection
                bottomIsOld = !quiet && isOld;

                if (!isOld)
                {
                    normalNew++;
                    if (IsFarBelowWatermark(idNumber, hasNum, currentWatermark))
                    {
                        ad.IsPushedUp = true;
                    }
                }

                if (useStore && !string.IsNullOrEmpty(ad.Id))
                {
                    processedIds!.MarkProcessed(scopeKey, ad.Id, utcNow, ad.Price, isOld);
                }

                await onNormalAdAsync(ad, pageNumber, isOld);
            }

            return (new FirehosePageOutcome(pageNumber, pageAds.Count, normalTotal, normalNew, pageHighest, bottomIsOld), rawNormalCount);
        }

        var (page1Ads, page1Paused) = await fetchPageAsync(0);
        if (page1Paused)
        {
            return new FirehoseCatchUpSummary(
                NewWatermark: currentWatermark,
                Page1Overflowed: false,
                CatchUpIncomplete: false,
                Page1TotalAds: 0,
                Page1NormalTotal: 0,
                Page1NormalNew: 0,
                PagesFetched: 0,
                AbortedDueToPause: true,
                Pages: outcomes);
        }

        onRawPageFetched?.Invoke(page1Ads, 1);
        var (p1, _) = await ProcessSinglePageAsync(page1Ads, pageNumber: 1);
        outcomes.Add(p1);

        // Page 1 overflowed only when >= 5 normal ads returned, the bottom normal ad is NOT old,
        // AND at least half of page 1 (>= 5 ads) is actually new — so 1-3 stray new/refreshed ads
        // at the bottom of a page of 20+ already-seen ads still get alerted without wasting catch-up
        // pages or dropping the bucket to a 30s turbo interval (while 1 old pushed-up ad + 29 new still overflows).
        bool page1Overflowed = !quiet &&
                               p1.NormalTotal >= 5 &&
                               !p1.BottomIsOld &&
                               p1.NormalNew >= 5 &&
                               p1.NormalNew * 2 >= p1.NormalTotal;
        bool abortedDueToPause = false;
        bool caughtUp = !page1Overflowed;

        if (page1Overflowed && maxExtraPages > 0)
        {
            for (int extra = 1; extra <= maxExtraPages; extra++)
            {
                int pageNum = extra + 1;
                int offset = extra * Math.Max(1, pageSize);
                var (extraAds, extraPaused) = await fetchPageAsync(offset);
                if (extraPaused)
                {
                    abortedDueToPause = true;
                    break;
                }

                onRawPageFetched?.Invoke(extraAds, pageNum);
                var (outcome, rawNormalCount) = await ProcessSinglePageAsync(extraAds, pageNumber: pageNum);
                outcomes.Add(outcome);

                if (outcome.BottomIsOld || rawNormalCount == 0)
                {
                    caughtUp = true;
                    break;
                }
            }
        }

        // Catch-up is only incomplete when page 1 overflowed AND paging either stopped early due to pause
        // or exhausted all extra pages without the bottom normal ad reaching <= currentWatermark.
        bool catchUpIncomplete = page1Overflowed && (!caughtUp || abortedDueToPause);

        // Only advance the watermark after ALL pages have been processed (never between page 1 and page 2)
        long finalWatermark = abortedDueToPause ? currentWatermark : highestAcrossPages;
        return new FirehoseCatchUpSummary(
            NewWatermark: finalWatermark,
            Page1Overflowed: page1Overflowed,
            CatchUpIncomplete: catchUpIncomplete,
            Page1TotalAds: p1.TotalAds,
            Page1NormalTotal: p1.NormalTotal,
            Page1NormalNew: p1.NormalNew,
            PagesFetched: outcomes.Count,
            AbortedDueToPause: abortedDueToPause,
            Pages: outcomes);
    }

    // Evaluates a keyword / merged slot batch with the same 48h ProcessedIdStore logic as firehose feeds,
    // so late-published ads with numeric IDs below the watermark are detected in keyword slots too.
    public static KeywordBatchEvaluation EvaluateKeywordBatch(
        IReadOnlyList<Listing> ads,
        long currentWatermark,
        ProcessedIdStore? processedIds = null,
        string scopeKey = "",
        DateTime? utcNowOverride = null)
    {
        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        bool useStore = processedIds != null && !string.IsNullOrWhiteSpace(scopeKey);
        bool scopeHadHistory = useStore && processedIds!.HasScopeHistory(scopeKey, utcNow);
        bool quiet = currentWatermark <= 0 && !scopeHadHistory;
        long highest = currentWatermark;
        int normalCount = 0;
        List<EvaluatedKeywordAd> evaluated = new List<EvaluatedKeywordAd>(ads.Count);

        int count = ads.Count;
        bool[] alreadyProcessedFlags = new bool[count];
        bool[] hasNumFlags = new bool[count];
        long[] numIds = new long[count];
        int lastAlreadyProcessedNormalIdx = -1;
        int lastHigherIdNormalIdx = -1;

        for (int i = 0; i < count; i++)
        {
            Listing ad = ads[i];
            long idNumber = 0;
            bool hasNum = ad.Id.Length > 1 && long.TryParse(ad.Id.AsSpan(1), out idNumber);
            hasNumFlags[i] = hasNum;
            numIds[i] = hasNum ? idNumber : 0;

            bool alreadyProcessed = scopeHadHistory && processedIds!.Contains(scopeKey, ad.Id, utcNow);
            alreadyProcessedFlags[i] = alreadyProcessed;

            if (!ad.IsBumped)
            {
                if (alreadyProcessed)
                {
                    lastAlreadyProcessedNormalIdx = i;
                }
                if (hasNum && idNumber > currentWatermark)
                {
                    lastHigherIdNormalIdx = i;
                }
            }
        }

        int alreadyProcessedNormalBefore = 0;
        for (int i = 0; i < count; i++)
        {
            Listing ad = ads[i];
            bool hasNum = hasNumFlags[i];
            long idNumber = numIds[i];
            bool alreadyProcessed = alreadyProcessedFlags[i];

            if (!ad.IsBumped)
            {
                normalCount++;
                if (hasNum && idNumber > highest)
                {
                    highest = idNumber;
                }
            }

            bool inSlideUpTail = !ad.IsBumped &&
                                 scopeHadHistory &&
                                 alreadyProcessedNormalBefore >= 3 &&
                                 i > lastAlreadyProcessedNormalIdx &&
                                 i > lastHigherIdNormalIdx;
            if (!ad.IsBumped && alreadyProcessed)
            {
                alreadyProcessedNormalBefore++;
            }

            bool isOld;
            if (quiet)
            {
                isOld = true;
            }
            else if (alreadyProcessed)
            {
                isOld = true;
            }
            else if (hasNum && idNumber > currentWatermark)
            {
                isOld = false;
            }
            else if (scopeHadHistory && !ad.IsBumped)
            {
                isOld = inSlideUpTail || IsPostedOlderThanWindow(ad, utcNow);
            }
            else
            {
                isOld = hasNum && idNumber <= currentWatermark;
            }

            if (!isOld && !ad.IsBumped && IsFarBelowWatermark(idNumber, hasNum, currentWatermark))
            {
                ad.IsPushedUp = true;
            }

            if (useStore && !string.IsNullOrEmpty(ad.Id))
            {
                processedIds!.MarkProcessed(scopeKey, ad.Id, utcNow, ad.Price);
            }

            evaluated.Add(new EvaluatedKeywordAd(ad, isOld, idNumber, hasNum));
        }

        return new KeywordBatchEvaluation(evaluated, highest, normalCount, quiet);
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
    // - Rules covered by a healthy L2 firehose bucket (matching both L2 and price-band cap) remain individual 1-rule backup slots.
    // - Uncovered rules (including expensive outliers dropped by price-band split and blind-bucket rules) in the same
    //   (Category, SubCategory) that share a distinctive root keyword are collapsed into one shared keyword fetch slot.
    // - If a grouped slot is ever marked blind in blindFeedKeys, it splits back to individual queries automatically.
    public static List<KeywordFetchSlot> PlanKeywordSlots(
        IReadOnlyList<SearchRule> allRules,
        bool fastCategoryMode,
        int hotSubCategoryThreshold = DefaultHotSubCategoryThreshold,
        IReadOnlySet<string>? blindFeedKeys = null,
        Func<SearchRule, int>? getEffectiveMax = null,
        IReadOnlyDictionary<string, FirehoseBucket>? sharedCoveredBuckets = null)
    {
        List<KeywordFetchSlot> slots = new List<KeywordFetchSlot>();
        if (allRules.Count == 0)
        {
            return slots;
        }

        IReadOnlyDictionary<string, FirehoseBucket> coveredBuckets = fastCategoryMode
            ? (sharedCoveredBuckets ?? GetCoveredBuckets(allRules, hotSubCategoryThreshold, blindFeedKeys, getEffectiveMax))
            : new Dictionary<string, FirehoseBucket>(StringComparer.OrdinalIgnoreCase);

        List<SearchRule> uncovered = new List<SearchRule>();
        foreach (SearchRule rule in allRules)
        {
            int effMax = EffectiveRuleMax(rule, getEffectiveMax);
            if (IsCoveredByFirehose(rule, coveredBuckets, fastCategoryMode, effMax))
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

    public static string BuildSharedSlotKey(string fetchQuery, string? category, int subCategory)
    {
        return $"shared:{(fetchQuery ?? "").Trim().ToLowerInvariant()}|{(category ?? "").Trim()}/{subCategory}";
    }

    // Ensures that when a merged slot splits back into a single user's slot, the user picks up from
    // the merged watermark instead of falling back to a stale pre-merge watermark.
    public static long ResolveSplitSafeWatermark(long userWatermark, long mergedWatermark)
    {
        return Math.Max(userWatermark, mergedWatermark);
    }

    // Combines identical Marktplaats keyword fetches across all active users (same FetchQuery + Category + SubCategory)
    // into ONE shared slot using the highest effective max price, fastest tier (Urgent > Normal > Slow), and owner postcode
    // when the owner participates. Each user keeps independent filters, seen list, history, and stats.
    public static List<SharedKeywordSlot> PlanSharedKeywordSlots(
        IReadOnlyList<UserSlotInput> users,
        int hotSubCategoryThreshold = DefaultHotSubCategoryThreshold,
        IReadOnlySet<string>? blindFeedKeys = null,
        IReadOnlyDictionary<string, FirehoseBucket>? sharedCoveredBuckets = null)
    {
        List<SharedKeywordSlot> merged = new List<SharedKeywordSlot>();
        if (users.Count == 0)
        {
            return merged;
        }

        IReadOnlyDictionary<string, FirehoseBucket> coveredBuckets = sharedCoveredBuckets ?? GetCoveredBuckets(
            users.Where(u => u.FastCategoryMode)
                 .SelectMany(u => u.Rules.Select(r => (r, EffectiveRuleMax(r, u.GetEffectiveMax)))),
            hotSubCategoryThreshold,
            blindFeedKeys);

        List<(UserSlotInput User, KeywordFetchSlot Slot)> perUserSlots = new List<(UserSlotInput, KeywordFetchSlot)>();
        foreach (UserSlotInput user in users)
        {
            List<KeywordFetchSlot> userSlots = PlanKeywordSlots(
                user.Rules,
                user.FastCategoryMode,
                hotSubCategoryThreshold,
                blindFeedKeys,
                user.GetEffectiveMax,
                coveredBuckets);
            foreach (KeywordFetchSlot slot in userSlots)
            {
                perUserSlots.Add((user, slot));
            }
        }

        foreach (var group in perUserSlots.GroupBy(x =>
                     $"{x.Slot.FetchQuery.Trim().ToLowerInvariant()}|{(x.Slot.Category ?? "").Trim().ToLowerInvariant()}|{x.Slot.SubCategory}",
                     StringComparer.OrdinalIgnoreCase))
        {
            List<(UserSlotInput User, KeywordFetchSlot Slot)> items = group
                .OrderByDescending(x => x.User.IsOwner)
                .ThenBy(x => x.User.UserId, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var first = items[0];
            bool includesOwner = items.Any(x => x.User.IsOwner);
            bool anyUrgent = items.Any(x => x.Slot.Urgent);
            bool allSlow = !anyUrgent && items.All(x => x.Slot.Slow);
            bool allCovered = items.All(x => x.Slot.CoveredByFirehose);
            bool isGrouped = items.Any(x => x.Slot.IsGrouped);
            string requestPostcode = items.FirstOrDefault(x => x.User.IsOwner && !string.IsNullOrWhiteSpace(x.User.Postcode)).User?.Postcode
                ?? items.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.User.Postcode)).User?.Postcode
                ?? "";

            int apiMaxEuros = ComputeApiMaxPriceEuros(
                items.SelectMany(x => x.Slot.Rules.Select(r => (r, EffectiveRuleMax(r, x.User.GetEffectiveMax)))));

            List<SharedSlotSubscriber> subscribers = items
                .Select(x => new SharedSlotSubscriber(
                    UserId: x.User.UserId,
                    IsOwner: x.User.IsOwner,
                    Postcode: x.User.Postcode,
                    OriginalSlotKey: x.Slot.SlotKey,
                    CoveredByFirehose: x.Slot.CoveredByFirehose,
                    Rules: x.Slot.Rules))
                .ToList();

            string slotKey = subscribers.Count == 1
                ? subscribers[0].OriginalSlotKey
                : BuildSharedSlotKey(first.Slot.FetchQuery, first.Slot.Category, first.Slot.SubCategory);

            bool isRepairOnly = IsRepairOnlySlot(subscribers.SelectMany(s => s.Rules));
            merged.Add(new SharedKeywordSlot(
                SlotKey: slotKey,
                FetchQuery: first.Slot.FetchQuery,
                Category: first.Slot.Category ?? "",
                SubCategory: first.Slot.SubCategory,
                Urgent: anyUrgent,
                Slow: allSlow,
                CoveredByFirehose: allCovered,
                IsGrouped: isGrouped,
                IncludesOwner: includesOwner,
                RequestPostcode: requestPostcode,
                ApiMaxPriceEuros: apiMaxEuros,
                Subscribers: subscribers,
                IsRepairOnly: isRepairOnly));
        }

        return merged;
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

    // Builds Marktplaats's native price-range query parameter. Lower bound defaults to 0 so "Bieden" (€0) ads stay included;
    // high-price firehose buckets pass minEuros = cap to poll only the upper price band.
    public static string BuildPriceRangeQueryParam(int maxEuros, int minEuros = 0)
    {
        if (maxEuros < 0)
        {
            return "";
        }

        int clampedMin = Math.Clamp(minEuros, 0, maxEuros);
        long minCents = (long)clampedMin * 100L;
        long maxCents = (long)maxEuros * 100L;
        return $"&attributeRanges[]=PriceCents:{minCents}:{maxCents}";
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
        bool allSlow = false,
        bool? overflowOverride = null)
    {
        overflowed = overflowOverride ?? (!quietFirstRun && normalTotalCount >= 5 && normalNewCount >= normalTotalCount);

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
        IReadOnlySet<string>? blindFeedKeys = null,
        Func<SearchRule, int>? getEffectiveMax = null)
    {
        if (rules.Count == 0)
        {
            return 0;
        }

        double reqPerHour = 0;
        Dictionary<string, FirehoseBucket> coveredBuckets = fastCategoryMode
            ? GetCoveredBuckets(rules, hotSubCategoryThreshold, blindFeedKeys, getEffectiveMax)
            : new Dictionary<string, FirehoseBucket>(StringComparer.OrdinalIgnoreCase);

        if (fastCategoryMode)
        {
            foreach (FirehoseBucket bucket in coveredBuckets.Values)
            {
                List<SearchRule> bucketRules = rules
                    .Where(r => bucket.MatchesRule(r, hotFeedKeys: null, effectiveMaxPrice: EffectiveRuleMax(r, getEffectiveMax)))
                    .ToList();
                bool hasUrgent = bucketRules.Any(r => r.Urgent);
                bool allSlow = bucketRules.Count > 0 && bucketRules.All(r => r.Slow && !r.Urgent);
                double avgSec = hasUrgent ? 60.0 : (allSlow ? 240.0 : 100.0);
                reqPerHour += 3600.0 / avgSec;
            }
        }

        List<KeywordFetchSlot> keywordSlots = PlanKeywordSlots(rules, fastCategoryMode, hotSubCategoryThreshold, blindFeedKeys, getEffectiveMax, coveredBuckets);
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

    // Expands and orders all matching rules for a listing across a user's search list so overlapping rules
    // (e.g. "macbook air; 250" vs "macbook air m1; 450" on a €390 M1 Air) are all tried and the most specific /
    // accepting rule wins before any skip is recorded.
    public static List<string> OrderCandidateRulesForListing(
        Listing ad,
        IReadOnlyList<SearchRule> userRules,
        IEnumerable<string> seedRuleKeys,
        Func<SearchRule, int>? getEffectiveMax = null,
        Func<string, bool>? isRuleExcluded = null)
    {
        if (userRules.Count == 0)
        {
            return new List<string>();
        }

        Dictionary<string, SearchRule> byKey = new Dictionary<string, SearchRule>(StringComparer.OrdinalIgnoreCase);
        foreach (SearchRule r in userRules)
        {
            byKey[r.Key] = r;
        }

        HashSet<string> candidateKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string seed in seedRuleKeys)
        {
            if (byKey.ContainsKey(seed) && (isRuleExcluded == null || !isRuleExcluded(seed)))
            {
                candidateKeys.Add(seed);
            }
        }

        bool isMarktplaats = ad.Source.Equals("Marktplaats", StringComparison.OrdinalIgnoreCase);
        bool isEbay = ad.Source.Equals("eBay.de", StringComparison.OrdinalIgnoreCase);
        bool isVinted = ad.Source.Equals("Vinted", StringComparison.OrdinalIgnoreCase);
        bool isTweedehands = ad.Source.Equals("2dehands.be", StringComparison.OrdinalIgnoreCase);
        bool isCoolblue = ad.Source.Equals("Coolblue Tweedekans", StringComparison.OrdinalIgnoreCase);

        foreach (SearchRule r in userRules)
        {
            if (candidateKeys.Contains(r.Key))
            {
                continue;
            }
            if (isRuleExcluded != null && isRuleExcluded(r.Key))
            {
                continue;
            }

            if (isEbay && (!r.Ebay || !EbaySource.MatchesRuleModeAndWindow(ad, r)))
            {
                continue;
            }
            if (isVinted && !r.Vinted)
            {
                continue;
            }
            if (isTweedehands && !r.Tweedehands)
            {
                continue;
            }
            if (isCoolblue && !CoolblueSource.IsPriceErrorDeal(ad, EffectiveRuleMax(r, getEffectiveMax)))
            {
                continue;
            }
            bool isCrossCategory = false;
            if (isMarktplaats && r.SubCategory != 0 && ad.CategoryId != 0 && r.SubCategory != ad.CategoryId)
            {
                if (Filters.IsAllowedCrossCategoryMatch(ad, r))
                {
                    isCrossCategory = true;
                }
                else
                {
                    continue;
                }
            }

            bool matches = isMarktplaats
                ? Filters.MatchesListing(r.Query, ad)
                : Filters.MatchesSearch(r.Query, ad);
            if (!matches)
            {
                continue;
            }

            // For cross-category recovery (#27), require the alternate rule's own exclusions & CPU-included check
            // before considering it an eligible alternate candidate.
            if (isCrossCategory &&
                (!Filters.HasCpuIncludedEvidence(ad, r, out _) ||
                 Filters.FindAccessoryWord(ad.Title, r.Query) != ""))
            {
                continue;
            }

            candidateKeys.Add(r.Key);
        }

        static int QueryWordCount(string query) =>
            string.IsNullOrWhiteSpace(query)
                ? 0
                : query.Split(new[] { ' ', '-', '/', ',', '.' }, StringSplitOptions.RemoveEmptyEntries).Length;

        return candidateKeys
            .Select(k => byKey[k])
            .OrderByDescending(r =>
            {
                int effMax = EffectiveRuleMax(r, getEffectiveMax);
                bool underMax = ad.Price <= 0 || effMax <= 0 || ad.Price <= effMax;
                bool aboveMin = ad.Price <= 0 || r.MinPrice <= 0 || ad.Price >= r.MinPrice;
                return underMax && aboveMin ? 1 : 0;
            })
            .ThenByDescending(r =>
            {
                // Prefer direct same-category matches over cross-category alternate rules when both accept.
                return !isMarktplaats || r.SubCategory == 0 || ad.CategoryId == 0 || r.SubCategory == ad.CategoryId ? 1 : 0;
            })
            .ThenByDescending(r => QueryWordCount(r.Query))
            .ThenByDescending(r => EffectiveRuleMax(r, getEffectiveMax))
            .ThenByDescending(r => r.Urgent ? 2 : (r.Slow ? 0 : 1))
            .ThenBy(r => r.Key, StringComparer.OrdinalIgnoreCase)
            .Select(r => r.Key)
            .ToList();
    }

    // Diagnostic snapshot attached to "sent" events and BotLog "safety_miss" lines whenever a safety sweep
    // catches an ad that a covering firehose bucket did not send first.
    public sealed record SafetyMissDiagnostics(
        string BucketKey,
        long? IdVsWatermark,
        bool FirehoseSeen,
        double? FirehoseSeenPrice,
        int BucketCapEuros,
        double? LastOverflowMinAgo,
        double? HoursSincePosted,
        bool? InitiallyOld = null);

    public static SafetyMissDiagnostics BuildSafetyMissDiagnostics(
        Listing ad,
        string bucketKey,
        long bucketWatermark,
        int bucketCapEuros,
        ProcessedIdStore? processedIds,
        DateTime? lastOverflowUtc,
        DateTime? utcNowOverride = null,
        string? fallbackLowBucketKey = null)
    {
        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;

        long? idVsWatermark = null;
        if (bucketWatermark > 0 &&
            !string.IsNullOrEmpty(ad.Id) &&
            ad.Id.Length > 1 &&
            long.TryParse(ad.Id.AsSpan(1), out long numericId))
        {
            idVsWatermark = numericId - bucketWatermark;
        }

        bool firehoseSeen = false;
        double? firehoseSeenPrice = null;
        bool? initiallyOld = null;
        if (processedIds != null && !string.IsNullOrEmpty(ad.Id))
        {
            if (!string.IsNullOrWhiteSpace(bucketKey) &&
                processedIds.TryGetSeenInfo($"cat:{bucketKey}", ad.Id, out _, out double seenP, utcNow))
            {
                firehoseSeen = true;
                firehoseSeenPrice = seenP > 0 ? seenP : null;
                initiallyOld = processedIds.InitiallyOld($"cat:{bucketKey}", ad.Id);
            }
            else if (!string.IsNullOrWhiteSpace(fallbackLowBucketKey) &&
                     processedIds.TryGetSeenInfo($"cat:{fallbackLowBucketKey}", ad.Id, out _, out double lowSeenP, utcNow))
            {
                firehoseSeen = true;
                firehoseSeenPrice = lowSeenP > 0 ? lowSeenP : null;
                initiallyOld = processedIds.InitiallyOld($"cat:{fallbackLowBucketKey}", ad.Id);
            }
        }

        int normalizedCap = bucketCapEuros == int.MaxValue ? -1 : bucketCapEuros;

        double? lastOverflowMinAgo = lastOverflowUtc.HasValue && lastOverflowUtc.Value != DateTime.MinValue
            ? Math.Round(Math.Max(0, (utcNow - lastOverflowUtc.Value).TotalMinutes), 1)
            : null;

        double? hoursSincePosted = null;
        if (ad.PostedAtUtc != DateTime.MinValue)
        {
            hoursSincePosted = Math.Round(Math.Max(0, (utcNow - ad.PostedAtUtc).TotalHours), 1);
        }
        else if (ad.PostedAt != DateTime.MinValue)
        {
            hoursSincePosted = Math.Round(Math.Max(0, (utcNow.ToLocalTime() - ad.PostedAt).TotalHours), 1);
        }

        return new SafetyMissDiagnostics(
            BucketKey: bucketKey ?? "",
            IdVsWatermark: idVsWatermark,
            FirehoseSeen: firehoseSeen,
            FirehoseSeenPrice: firehoseSeenPrice,
            BucketCapEuros: normalizedCap,
            LastOverflowMinAgo: lastOverflowMinAgo,
            HoursSincePosted: hoursSincePosted,
            InitiallyOld: initiallyOld);
    }

    public static bool HasObservedSafetyDrop(Listing ad, SafetyMissDiagnostics diagnostics, int maxPrice) =>
        diagnostics.FirehoseSeen && diagnostics.FirehoseSeenPrice is double previous &&
        ad.OldPrice <= 0 && maxPrice > 0 && previous > maxPrice &&
        ad.Price > 0 && ad.Price <= maxPrice && ad.Price <= previous * 0.90 &&
        ad.PriceType is "FIXED_PRICE" or "FIXED" && !ad.IsAuction;

    // Builds the EventLog "sent" payload. Only adds safety-miss diagnostic fields when safetyDiag is non-null
    // (i.e. foundVia == "safety"); feed, catch-up, keyword, eBay, and Vinted events keep their standard schema.
    public static Dictionary<string, object?> BuildSentEventData(
        string hashedUser,
        Listing ad,
        SearchRule rule,
        string foundVia,
        string alert,
        double delayMin,
        string aiVerdict,
        string aiType,
        SafetyMissDiagnostics? safetyDiag = null,
        string configVersion = "",
        ListingLifecycleRecord? lifecycle = null,
        bool isRetry = false)
    {
        Dictionary<string, object?> data = new Dictionary<string, object?>
        {
            ["user"] = hashedUser,
            ["id"] = ad.Id,
            ["source"] = ad.Source,
            ["foundVia"] = foundVia,
            ["matchedVia"] = ad.MatchedVia,
            ["search"] = rule.Query,
            ["searchKey"] = rule.Key,
            ["title"] = ad.Title,
            ["price"] = ad.Price,
            ["priceType"] = ad.PriceType,
            ["typical"] = ad.TypicalPrice,
            ["typicalCount"] = ad.TypicalCount,
            ["catalogNormal"] = ad.CatalogNormalPrice,
            ["dealGrade"] = ad.DealGrade.ToString(),
            ["pushedUp"] = ad.IsPushedUp,
            ["category"] = ad.CategoryId,
            ["alert"] = alert,
            ["delayMin"] = delayMin >= 0 ? delayMin : -1,
            ["aiVerdict"] = aiVerdict,
            ["aiType"] = aiType,
            ["keyboardEra"] = ad.LaptopKeyboardEra
        };

        if (!string.IsNullOrEmpty(ad.MatchedAlias))
        {
            data["matchedAlias"] = ad.MatchedAlias;
        }
        if (!string.IsNullOrEmpty(configVersion))
        {
            data["configVersion"] = configVersion;
        }
        if (!string.IsNullOrEmpty(ad.CrossCategoryAlternateRule))
        {
            data["crossCategoryFrom"] = ad.CrossCategorySourceId > 0 ? ad.CrossCategorySourceId : ad.CategoryId;
            data["crossCategoryAlternateRule"] = ad.CrossCategoryAlternateRule;
        }
        if (isRetry)
        {
            data["isRetry"] = true;
        }
        if (lifecycle != null)
        {
            if (lifecycle.FirstDiscoveredUtc != DateTime.MinValue)
            {
                data["firstDiscoveredUtc"] = lifecycle.FirstDiscoveredUtc.ToString("o");
                data["discoveryRuleKey"] = lifecycle.DiscoveryRuleKey;
                data["discoveryRoute"] = lifecycle.DiscoveryRoute;
            }
            if (lifecycle.MatchedRuleKeys.Count > 0)
            {
                data["matchedRules"] = lifecycle.MatchedRuleKeys;
            }
            if (lifecycle.HadPriorSkipBeforeSend)
            {
                data["hadPriorSkip"] = true;
                data["firstSkipRuleKey"] = lifecycle.FirstSkipRuleKey;
                data["firstSkipReason"] = lifecycle.FirstSkipReason;
                if (lifecycle.SkipToSendMinutes.HasValue)
                {
                    data["firstSkipToSendMin"] = lifecycle.SkipToSendMinutes.Value;
                }
            }
        }

        if (safetyDiag != null)
        {
            data["idVsWatermark"] = safetyDiag.IdVsWatermark;
            data["firehoseSeen"] = safetyDiag.FirehoseSeen;
            data["firehoseInitiallyOld"] = safetyDiag.InitiallyOld;
            data["firehoseSeenPrice"] = safetyDiag.FirehoseSeenPrice;
            if (ad.OldPrice > 0) data["oldPrice"] = ad.OldPrice;
            data["bucketCapEuros"] = safetyDiag.BucketCapEuros;
            data["lastOverflowMinAgo"] = safetyDiag.LastOverflowMinAgo;
            data["hoursSincePosted"] = safetyDiag.HoursSincePosted;
        }

        return data;
    }

    public static string FormatSafetyMissLogLine(Listing ad, SearchRule rule, SafetyMissDiagnostics diag)
    {
        string wmStr = diag.IdVsWatermark.HasValue ? diag.IdVsWatermark.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "n/a";
        string seenPriceStr = diag.FirehoseSeenPrice.HasValue ? Listing.FormatEuro(diag.FirehoseSeenPrice.Value) : "none";
        string ovStr = diag.LastOverflowMinAgo.HasValue ? $"{diag.LastOverflowMinAgo.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}m" : "none";
        string ageStr = diag.HoursSincePosted.HasValue ? $"{diag.HoursSincePosted.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}h" : "n/a";
        return $"safety_miss bucket={diag.BucketKey} id={ad.Id} search='{rule.Query}' price={Listing.FormatEuro(ad.Price)} " +
               $"idVsWatermark={wmStr} firehoseSeen={diag.FirehoseSeen.ToString().ToLowerInvariant()} " +
               $"firehoseSeenPrice={seenPriceStr} bucketCapEuros={diag.BucketCapEuros} " +
               $"lastOverflowMinAgo={ovStr} hoursSincePosted={ageStr}";
    }
}
