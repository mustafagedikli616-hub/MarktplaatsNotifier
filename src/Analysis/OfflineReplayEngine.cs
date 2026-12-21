using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

// Sanitized discovery-time decision input saved for offline filter replay (#29).
// Intentionally excludes credentials, chat IDs, webhook URLs, phone numbers, emails, and seller usernames.
public sealed class DecisionSnapshot
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string Id { get; set; } = "";
    public string Source { get; set; } = "Marktplaats";
    public string Route { get; set; } = "";
    public string Title { get; set; } = "";
    public string Snippet { get; set; } = "";
    public int CategoryId { get; set; }
    public string PriceType { get; set; } = "";
    public double Price { get; set; }
    public double OldPrice { get; set; }
    public double EstimatedShipping { get; set; }
    public bool CanShip { get; set; } = true;
    public int DistanceKm { get; set; } = -1;
    public string Condition { get; set; } = "";
    public bool IsBumped { get; set; }
    public bool IsAuction { get; set; }
    public bool IsReserved { get; set; }
    public int SellerYears { get; set; } = -1;
    public int SellerReviewCount { get; set; } = -1;
    public double SellerRating { get; set; } = -1;
    public bool? SellerVerified { get; set; }
    public string SellerType { get; set; } = "";
    public bool HasWebsiteLink { get; set; }
    public int PhotoCount { get; set; }
    public string ConfigVersion { get; set; } = "";
    public string DiscoveryRuleKey { get; set; } = "";
    public string AiVerdict { get; set; } = "";
    public bool? AiMatch { get; set; }
    public string AiReason { get; set; } = "";
    public bool SnippetMayDifferFromDiscovery { get; set; }

    private static readonly Regex EmailRegex = new(@"\b[\w.+-]+@[\w-]+\.[\w.-]+\b", RegexOptions.Compiled);
    private static readonly Regex PhoneRegex = new(@"(?:\+31|0031|06)[\s\-]?\d[\d\s\-]{6,10}\d", RegexOptions.Compiled);

    public static string SanitizeText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string cleaned = EmailRegex.Replace(text, "[redacted]");
        cleaned = PhoneRegex.Replace(cleaned, "[redacted]");
        return cleaned.Length > 800 ? cleaned[..800] : cleaned;
    }

    public static DecisionSnapshot FromListing(
        Listing ad,
        string route,
        string configVersion,
        string discoveryRuleKey = "",
        DateTime? timestampUtcOverride = null)
    {
        return new DecisionSnapshot
        {
            TimestampUtc = timestampUtcOverride ?? DateTime.UtcNow,
            Id = ad.Id ?? "",
            Source = string.IsNullOrWhiteSpace(ad.Source) ? "Marktplaats" : ad.Source,
            Route = route ?? "",
            Title = SanitizeText(ad.Title),
            Snippet = SanitizeText(ad.Description),
            CategoryId = ad.CategoryId,
            PriceType = ad.PriceType ?? "",
            Price = ad.Price,
            OldPrice = ad.OldPrice,
            EstimatedShipping = ad.EstimatedShipping,
            CanShip = ad.CanShip,
            DistanceKm = ad.DistanceKm,
            Condition = ad.Condition ?? "",
            IsBumped = ad.IsBumped,
            IsAuction = ad.IsAuction,
            IsReserved = ad.IsReserved,
            SellerYears = ad.SellerYears,
            SellerReviewCount = ad.SellerReviewCount,
            SellerRating = ad.SellerRating,
            SellerVerified = ad.SellerVerificationKnown ? ad.SellerVerified : null,
            SellerType = ad.SellerType ?? "",
            HasWebsiteLink = ad.HasWebsiteLink,
            PhotoCount = ad.PhotoCount,
            ConfigVersion = configVersion ?? "",
            DiscoveryRuleKey = discoveryRuleKey ?? "",
            AiVerdict = ad.AiVerdict ?? "",
            AiMatch = string.IsNullOrEmpty(ad.AiVerdict)
                ? null
                : !ad.AiVerdict.Equals("MISMATCH", StringComparison.OrdinalIgnoreCase),
            AiReason = SanitizeText(ad.AiReason)
        };
    }

    public Listing ToListing()
    {
        Listing ad = new Listing
        {
            Id = Id,
            Source = string.IsNullOrWhiteSpace(Source) ? "Marktplaats" : Source,
            FoundVia = Route,
            Title = Title,
            Description = Snippet,
            CategoryId = CategoryId,
            PriceType = PriceType,
            Price = Price,
            OldPrice = OldPrice,
            EstimatedShipping = EstimatedShipping,
            CanShip = CanShip,
            DistanceKm = DistanceKm,
            Condition = Condition,
            IsBumped = IsBumped,
            IsAuction = IsAuction,
            IsReserved = IsReserved,
            SellerYears = SellerYears,
            SellerReviewCount = SellerReviewCount,
            SellerRating = SellerRating,
            SellerType = SellerType,
            HasWebsiteLink = HasWebsiteLink,
            PhotoCount = PhotoCount
        };
        if (SellerVerified.HasValue)
        {
            ad.SellerVerified = SellerVerified.Value;
        }
        return ad;
    }

    public List<string> DetectMissingInputs()
    {
        List<string> missing = new List<string>();
        if (string.IsNullOrWhiteSpace(Snippet)) missing.Add("snippet");
        if (!CanShip && DistanceKm < 0) missing.Add("distance");
        if (SellerYears < 0 && SellerReviewCount < 0 && !SellerVerified.HasValue) missing.Add("seller_flags");
        if (string.IsNullOrWhiteSpace(PriceType)) missing.Add("price_type");
        if (SnippetMayDifferFromDiscovery) missing.Add("snippet_may_differ");
        return missing;
    }
}

// Appends sanitized discovery-time decision snapshots to <dataDir>/replay/yyyy-MM-dd.jsonl.
public static class DecisionSnapshotStore
{
    private static readonly object WriteLock = new object();
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = false };
    private static string folder = "";

    public static void Init(string dataDir, int keepDays = 14)
    {
        lock (WriteLock)
        {
            folder = Path.Combine(dataDir, "replay");
            Directory.CreateDirectory(folder);
            CleanupUnlocked(keepDays);
        }
    }

    public static void Record(DecisionSnapshot snapshot)
    {
        if (string.IsNullOrEmpty(folder) || string.IsNullOrWhiteSpace(snapshot.Id))
        {
            return;
        }

        try
        {
            string line = JsonSerializer.Serialize(snapshot, JsonOptions);
            lock (WriteLock)
            {
                if (string.IsNullOrEmpty(folder)) return;
                string file = Path.Combine(folder, $"{DateTime.Now:yyyy-MM-dd}.jsonl");
                File.AppendAllText(file, line + "\n");
            }
        }
        catch (Exception ex)
        {
            BotLog.Write($"Replay snapshot write failed: {ex.Message}");
        }
    }

    public static List<DecisionSnapshot> LoadFromFile(string path)
    {
        List<DecisionSnapshot> result = new List<DecisionSnapshot>();
        if (!File.Exists(path)) return result;

        foreach (string raw in File.ReadLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            try
            {
                DecisionSnapshot? snap = JsonSerializer.Deserialize<DecisionSnapshot>(raw);
                if (snap != null && !string.IsNullOrWhiteSpace(snap.Id))
                {
                    result.Add(snap);
                }
            }
            catch
            {
            }
        }
        return result;
    }

    public static List<DecisionSnapshot> LoadRecent(string dataDir, int days = 7)
    {
        List<DecisionSnapshot> result = new List<DecisionSnapshot>();
        string dir = Path.Combine(dataDir, "replay");
        if (!Directory.Exists(dir)) return result;

        DateTime baseDate = DateTime.Now.Date;
        for (int i = Math.Clamp(days, 1, 60) - 1; i >= 0; i--)
        {
            string file = Path.Combine(dir, $"{baseDate.AddDays(-i):yyyy-MM-dd}.jsonl");
            if (File.Exists(file))
            {
                result.AddRange(LoadFromFile(file));
            }
        }
        return result;
    }

    private static void CleanupUnlocked(int keepDays)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
        try
        {
            DateTime cutoff = DateTime.Now.Date.AddDays(-keepDays);
            foreach (string file in Directory.GetFiles(folder, "*.jsonl"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (DateTime.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime day) &&
                    day < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch
        {
        }
    }
}

public sealed class ReplayOptions
{
    public int PickupKm { get; set; } = 25;
    public int MinSavingEuros { get; set; } = 40;
    public bool SkipHighDescriptionPrice { get; set; } = true;
    public bool SkipLikelyBusinesses { get; set; } = true;
    public bool AiAutoSkip { get; set; } = false;
    public string[] GlobalSkipWords { get; set; } = Array.Empty<string>();
    public ProductCatalog? Catalog { get; set; }
    public ListingHistory? ReadOnlyHistory { get; set; }
    public SoldTracker? ReadOnlySoldTracker { get; set; }
    public Func<SearchRule, int>? GetEffectiveMax { get; set; }
}

public sealed record ReplayRuleDecision(
    string ListingId,
    DateTime TimestampUtc,
    bool Alerted,
    string WinningRuleKey,
    string MatchedVia,
    string MatchedAlias,
    string CrossCategoryAlternateRule,
    string FirstRejectionReason,
    string FirstRejectionRuleKey,
    IReadOnlyList<string> MissingInputs,
    bool FarPickupRescue);

public sealed record ReplayDeltaItem(
    string ListingId,
    string Title,
    double Price,
    string OldRuleOrReason,
    string NewRuleOrReason,
    double? EarlierMinutes = null);

public sealed record ReplayReport(
    int TotalSnapshots,
    int UniqueListingIds,
    double DaysCovered,
    int OldAlertCount,
    int NewAlertCount,
    double OldAlertsPerDay,
    double NewAlertsPerDay,
    double ExtraAlertsPerDay,
    int UnknownInputSnapshotCount,
    IReadOnlyList<ReplayDeltaItem> Gained,
    IReadOnlyList<ReplayDeltaItem> Lost,
    IReadOnlyList<ReplayDeltaItem> EarlierMatches,
    IReadOnlyList<ReplayDeltaItem> ChangedRejections,
    IReadOnlyDictionary<string, ReplayRuleDecision> OldById,
    IReadOnlyDictionary<string, ReplayRuleDecision> NewById)
{
    public string FormatSummary()
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine($"Offline Replay: {TotalSnapshots} snapshots ({UniqueListingIds} unique IDs across {DaysCovered.ToString("0.0", CultureInfo.InvariantCulture)}d)");
        sb.AppendLine($"Alerts: {OldAlertCount} ({OldAlertsPerDay.ToString("0.0", CultureInfo.InvariantCulture)}/d) -> {NewAlertCount} ({NewAlertsPerDay.ToString("0.0", CultureInfo.InvariantCulture)}/d) | delta {ExtraAlertsPerDay.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture)}/d");
        sb.AppendLine($"Gained: {Gained.Count} | Lost: {Lost.Count} | Earlier: {EarlierMatches.Count} | Changed rejection: {ChangedRejections.Count} | Unknown inputs: {UnknownInputSnapshotCount}");
        foreach (ReplayDeltaItem g in Gained.Take(15))
        {
            sb.AppendLine($"  + {g.ListingId} {Listing.FormatEuro(g.Price)} {g.Title} [{g.NewRuleOrReason}] (was: {g.OldRuleOrReason})");
        }
        foreach (ReplayDeltaItem l in Lost.Take(15))
        {
            sb.AppendLine($"  - {l.ListingId} {Listing.FormatEuro(l.Price)} {l.Title} [lost from {l.OldRuleOrReason} -> {l.NewRuleOrReason}]");
        }
        foreach (ReplayDeltaItem e in EarlierMatches.Take(10))
        {
            string mins = e.EarlierMinutes.HasValue ? e.EarlierMinutes.Value.ToString("0.0", CultureInfo.InvariantCulture) : "0.0";
            sb.AppendLine($"  << {e.ListingId} earlier by {mins}m ({e.OldRuleOrReason} -> {e.NewRuleOrReason})");
        }
        return sb.ToString().TrimEnd();
    }
}

// Pure offline replay engine (#29): evaluates saved DecisionSnapshots against old & new rules
// without making any network requests, sending any messages, or mutating any production state.
public static class OfflineReplayEngine
{
    public static ReplayReport Compare(
        IReadOnlyList<DecisionSnapshot> snapshots,
        IReadOnlyList<SearchRule> oldRules,
        IReadOnlyList<SearchRule> newRules,
        ReplayOptions? options = null)
    {
        ReplayOptions opts = options ?? new ReplayOptions();
        List<DecisionSnapshot> ordered = snapshots
            .Where(s => !string.IsNullOrWhiteSpace(s.Id))
            .OrderBy(s => s.TimestampUtc)
            .ThenBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Price)
            .ToList();

        Dictionary<string, ReplayRuleDecision> oldDecisions = EvaluateAll(ordered, oldRules, opts);
        Dictionary<string, ReplayRuleDecision> newDecisions = EvaluateAll(ordered, newRules, opts);

        Dictionary<string, DecisionSnapshot> firstSnapById = new Dictionary<string, DecisionSnapshot>(StringComparer.OrdinalIgnoreCase);
        int unknownInputs = 0;
        foreach (DecisionSnapshot snap in ordered)
        {
            firstSnapById.TryAdd(snap.Id, snap);
            if (snap.DetectMissingInputs().Count > 0)
            {
                unknownInputs++;
            }
        }

        double daysCovered = 1.0;
        if (ordered.Count >= 2)
        {
            double span = (ordered[^1].TimestampUtc - ordered[0].TimestampUtc).TotalDays;
            daysCovered = Math.Max(1.0, Math.Round(span, 2));
        }

        List<ReplayDeltaItem> gained = new List<ReplayDeltaItem>();
        List<ReplayDeltaItem> lost = new List<ReplayDeltaItem>();
        List<ReplayDeltaItem> earlier = new List<ReplayDeltaItem>();
        List<ReplayDeltaItem> changedRejections = new List<ReplayDeltaItem>();

        foreach (string id in firstSnapById.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            DecisionSnapshot snap = firstSnapById[id];
            ReplayRuleDecision oldDec = oldDecisions[id];
            ReplayRuleDecision newDec = newDecisions[id];

            if (!oldDec.Alerted && newDec.Alerted)
            {
                string oldDesc = string.IsNullOrEmpty(oldDec.FirstRejectionReason)
                    ? "no matching rule"
                    : (string.IsNullOrEmpty(oldDec.FirstRejectionRuleKey)
                        ? oldDec.FirstRejectionReason
                        : $"{oldDec.FirstRejectionRuleKey}: {oldDec.FirstRejectionReason}");
                gained.Add(new ReplayDeltaItem(
                    id, snap.Title, snap.Price,
                    oldDesc,
                    newDec.WinningRuleKey));
            }
            else if (oldDec.Alerted && !newDec.Alerted)
            {
                string newDesc = string.IsNullOrEmpty(newDec.FirstRejectionReason)
                    ? "no matching rule"
                    : (string.IsNullOrEmpty(newDec.FirstRejectionRuleKey)
                        ? newDec.FirstRejectionReason
                        : $"{newDec.FirstRejectionRuleKey}: {newDec.FirstRejectionReason}");
                lost.Add(new ReplayDeltaItem(
                    id, snap.Title, snap.Price,
                    oldDec.WinningRuleKey,
                    newDesc));
            }
            else if (oldDec.Alerted && newDec.Alerted && newDec.TimestampUtc < oldDec.TimestampUtc)
            {
                double earlierMin = Math.Round((oldDec.TimestampUtc - newDec.TimestampUtc).TotalMinutes, 1);
                earlier.Add(new ReplayDeltaItem(
                    id, snap.Title, snap.Price,
                    oldDec.WinningRuleKey,
                    newDec.WinningRuleKey,
                    earlierMin));
            }
            else if (!oldDec.Alerted && !newDec.Alerted &&
                     !string.Equals(oldDec.FirstRejectionReason, newDec.FirstRejectionReason, StringComparison.Ordinal))
            {
                changedRejections.Add(new ReplayDeltaItem(
                    id, snap.Title, snap.Price,
                    string.IsNullOrEmpty(oldDec.FirstRejectionReason) ? "no matching rule" : oldDec.FirstRejectionReason,
                    string.IsNullOrEmpty(newDec.FirstRejectionReason) ? "no matching rule" : newDec.FirstRejectionReason));
            }
        }

        int oldAlerts = oldDecisions.Values.Count(d => d.Alerted);
        int newAlerts = newDecisions.Values.Count(d => d.Alerted);
        double oldPerDay = Math.Round(oldAlerts / daysCovered, 2);
        double newPerDay = Math.Round(newAlerts / daysCovered, 2);
        double extraPerDay = Math.Round((newAlerts - oldAlerts) / daysCovered, 2);

        return new ReplayReport(
            TotalSnapshots: ordered.Count,
            UniqueListingIds: firstSnapById.Count,
            DaysCovered: daysCovered,
            OldAlertCount: oldAlerts,
            NewAlertCount: newAlerts,
            OldAlertsPerDay: oldPerDay,
            NewAlertsPerDay: newPerDay,
            ExtraAlertsPerDay: extraPerDay,
            UnknownInputSnapshotCount: unknownInputs,
            Gained: gained,
            Lost: lost,
            EarlierMatches: earlier,
            ChangedRejections: changedRejections,
            OldById: oldDecisions,
            NewById: newDecisions);
    }

    public static ReplayRuleDecision EvaluateSingleSnapshot(
        DecisionSnapshot snapshot,
        IReadOnlyList<SearchRule> rules,
        ReplayOptions? options = null)
    {
        ReplayOptions opts = options ?? new ReplayOptions();
        Listing ad = snapshot.ToListing();
        List<string> missingInputs = snapshot.DetectMissingInputs();
        Dictionary<string, SearchRule> byKey = rules
            .GroupBy(r => r.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        List<string> candidates = SearchScheduler.OrderCandidateRulesForListing(
            ad,
            rules,
            seedRuleKeys: Array.Empty<string>(),
            getEffectiveMax: opts.GetEffectiveMax);

        string firstRejectReason = "";
        string firstRejectRule = "";

        foreach (string key in candidates)
        {
            if (!byKey.TryGetValue(key, out SearchRule? rule)) continue;

            if (EvaluateRuleOnSnapshot(snapshot, ad.Clone(), rule, opts, out string matchedVia, out string matchedAlias, out string crossAlt, out string rejectReason, out bool farPickupRescue))
            {
                return new ReplayRuleDecision(
                    ListingId: snapshot.Id,
                    TimestampUtc: snapshot.TimestampUtc,
                    Alerted: true,
                    WinningRuleKey: rule.Key,
                    MatchedVia: matchedVia,
                    MatchedAlias: matchedAlias,
                    CrossCategoryAlternateRule: crossAlt,
                    FirstRejectionReason: "",
                    FirstRejectionRuleKey: "",
                    MissingInputs: missingInputs,
                    FarPickupRescue: farPickupRescue);
            }

            if (firstRejectReason == "")
            {
                firstRejectReason = rejectReason;
                firstRejectRule = rule.Key;
            }
        }

        if (firstRejectReason == "")
        {
            firstRejectReason = "No matching rule";
        }

        return new ReplayRuleDecision(
            ListingId: snapshot.Id,
            TimestampUtc: snapshot.TimestampUtc,
            Alerted: false,
            WinningRuleKey: "",
            MatchedVia: "",
            MatchedAlias: "",
            CrossCategoryAlternateRule: "",
            FirstRejectionReason: firstRejectReason,
            FirstRejectionRuleKey: firstRejectRule,
            MissingInputs: missingInputs,
            FarPickupRescue: false);
    }

    private static Dictionary<string, ReplayRuleDecision> EvaluateAll(
        IReadOnlyList<DecisionSnapshot> orderedSnapshots,
        IReadOnlyList<SearchRule> rules,
        ReplayOptions opts)
    {
        Dictionary<string, ReplayRuleDecision> byId = new Dictionary<string, ReplayRuleDecision>(StringComparer.OrdinalIgnoreCase);

        foreach (DecisionSnapshot snap in orderedSnapshots)
        {
            if (byId.TryGetValue(snap.Id, out ReplayRuleDecision? existing) && existing.Alerted)
            {
                // Already alerted on an earlier snapshot (price drops only re-trigger on >=10% drop)
                if (!(snap.OldPrice > 0 && snap.Price > 0 && snap.Price <= snap.OldPrice * 0.90))
                {
                    continue;
                }
            }

            ReplayRuleDecision dec = EvaluateSingleSnapshot(snap, rules, opts);
            if (!byId.TryGetValue(snap.Id, out ReplayRuleDecision? prev))
            {
                byId[snap.Id] = dec;
            }
            else if (!prev.Alerted && dec.Alerted)
            {
                byId[snap.Id] = dec;
            }
        }

        return byId;
    }

    private static bool EvaluateRuleOnSnapshot(
        DecisionSnapshot snap,
        Listing ad,
        SearchRule rule,
        ReplayOptions opts,
        out string matchedVia,
        out string matchedAlias,
        out string crossAlt,
        out string rejectReason,
        out bool farPickupRescue)
    {
        matchedVia = "";
        matchedAlias = "";
        crossAlt = "";
        rejectReason = "";
        farPickupRescue = false;

        bool isMarktplaats = ad.Source.Equals("Marktplaats", StringComparison.OrdinalIgnoreCase);
        int effectiveMax = opts.GetEffectiveMax != null ? opts.GetEffectiveMax(rule) : rule.MaxPrice;

        if (ad.IsReserved)
        {
            rejectReason = "Already Gereserveerd";
            return false;
        }

        if (isMarktplaats && rule.SubCategory != 0 && ad.CategoryId != 0 && ad.CategoryId != rule.SubCategory)
        {
            if (Filters.IsAllowedCrossCategoryMatch(ad, rule))
            {
                crossAlt = rule.Key;
            }
            else
            {
                rejectReason = $"Wrong subcategory ({ad.CategoryId})";
                return false;
            }
        }

        if (Filters.IsNotForSale(ad.Title))
        {
            rejectReason = "Not for sale (gezocht/reparatie/inkoop)";
            return false;
        }

        if (isMarktplaats)
        {
            if (!Filters.MatchesListing(rule.Query, ad, out matchedVia, out matchedAlias))
            {
                rejectReason = "Title missing core search words";
                return false;
            }
        }
        else if (!Filters.MatchesSearch(rule.Query, ad, out matchedAlias))
        {
            rejectReason = "Title/snippet doesn't match search";
            return false;
        }
        else
        {
            matchedVia = "search";
        }

        if (Filters.IsIncompleteRx6600M(ad, rule))
        {
            rejectReason = "Incomplete mobile RX 6600M (not complete PCIe card)";
            return false;
        }

        if (!Filters.HasCpuIncludedEvidence(ad, rule, out string cpuReason))
        {
            rejectReason = cpuReason;
            return false;
        }

        string emptyBox = Filters.FindEmptyBoxPhrase(ad.Title, ad.Description, recordHit: false);
        if (emptyBox != "")
        {
            rejectReason = $"Empty box: {emptyBox}";
            return false;
        }

        string accessory = Filters.FindAccessoryWord(ad.Title, rule.Query);
        if (accessory != "")
        {
            rejectReason = $"Accessory skip: {accessory}";
            return false;
        }

        string badWord = Filters.FindSkipWord(ad.Title, ad.Description, rule.SkipWords, rule.Query);
        if (badWord == "" && opts.GlobalSkipWords.Length > 0)
        {
            badWord = Filters.FindSkipWord(ad.Title, ad.Description, opts.GlobalSkipWords, rule.Query);
        }
        if (badWord != "")
        {
            rejectReason = $"Skip word: {badWord}";
            return false;
        }

        string carSkip = Filters.CheckCarFilters(ad, rule);
        if (carSkip != "")
        {
            rejectReason = carSkip;
            return false;
        }

        bool allowBonusBoost = false;
        HardwareLot? detectedLot = HardwareLot.Detect(ad.Title, ad.Description, ad.PriceType);
        if (!rule.IsCarRule && !(detectedLot?.SuppressesLotBonus ?? false))
        {
            ad.BonusInfo = Filters.FindBundleBonus(ad.Title + "\n" + ad.Description, rule.Query, out allowBonusBoost, rule.Category, ad.CategoryId > 0 ? ad.CategoryId : rule.SubCategory);
        }
        int priceLimit = (allowBonusBoost && effectiveMax > 0)
            ? (int)Math.Ceiling(effectiveMax * 1.5)
            : effectiveMax;

        if (effectiveMax > 0 && ad.Price > priceLimit)
        {
            rejectReason = $"Over max price ({Listing.FormatEuro(ad.Price)} > €{priceLimit})";
            return false;
        }

        if (rule.MinPrice > 0 && ad.Price > 0 && ad.Price < rule.MinPrice)
        {
            rejectReason = $"Under min price ({Listing.FormatEuro(ad.Price)} < €{rule.MinPrice})";
            return false;
        }

        if (ad.Price == 0 && ad.PriceType != "FREE")
        {
            ad.MentionedPrice = Filters.ExtractMentionedPrice(ad.Title + "\n" + ad.Description);
            if (!rule.Bieden)
            {
                if (ad.MentionedPrice <= 0)
                {
                    if (ad.PriceType != "MIN_BID")
                    {
                        rejectReason = "Bieden with no price (add 'bieden' flag to allow)";
                        return false;
                    }
                }
                else if (effectiveMax > 0 && ad.MentionedPrice > priceLimit)
                {
                    rejectReason = $"Bieden mentions {Listing.FormatEuro(ad.MentionedPrice)} > max €{priceLimit}";
                    return false;
                }
                else if (rule.MinPrice > 0 && ad.MentionedPrice < rule.MinPrice)
                {
                    rejectReason = $"Bieden mentions {Listing.FormatEuro(ad.MentionedPrice)} < min €{rule.MinPrice}";
                    return false;
                }
            }
            else if (ad.MentionedPrice > 0 && opts.SkipHighDescriptionPrice && effectiveMax > 0 && ad.MentionedPrice > priceLimit * 1.35)
            {
                rejectReason = $"Description mentions {Listing.FormatEuro(ad.MentionedPrice)}";
                return false;
            }
        }

        string oldCpu = Filters.FindOldCpu(ad, rule.Query);
        if (oldCpu != "")
        {
            rejectReason = $"Old CPU: {oldCpu}";
            return false;
        }

        if (ad.SellerType.Equals("TRADER", StringComparison.OrdinalIgnoreCase))
        {
            rejectReason = "Business account (TRADER)";
            return false;
        }

        bool isRetailOutlet = ad.Source.Equals("Coolblue Tweedekans", StringComparison.OrdinalIgnoreCase);
        if (!isRetailOutlet && opts.SkipLikelyBusinesses && BusinessFilter.Score(ad) >= 2)
        {
            rejectReason = "Likely business (BusinessFilter)";
            return false;
        }

        CatalogPriceResolution? catalogPrice = opts.Catalog?.ResolveForListing(ad, rule, opts.ReadOnlyHistory, opts.ReadOnlySoldTracker);
        if (catalogPrice != null)
        {
            ad.CatalogNormalPrice = catalogPrice.NormalPrice;
            ad.CatalogProductName = catalogPrice.ProductName;
            ad.CatalogSampleCount = catalogPrice.SampleCount;
            ad.CatalogIsFallback = catalogPrice.IsFallback;
            ad.TypicalPrice = catalogPrice.NormalPrice;
            ad.TypicalCount = catalogPrice.IsFallback ? 5 : catalogPrice.SampleCount;
            ad.DealGrade = DealGrader.Evaluate(ad, rule, catalogPrice.NormalPrice).Grade;

            if (!DealGrader.PassesMinimumSaving(ad, rule, catalogPrice.NormalPrice, opts.MinSavingEuros, out string minSavingSkip))
            {
                rejectReason = minSavingSkip;
                return false;
            }
        }

        if (rule.Defect)
        {
            string faultWord = Filters.FindFaultWord(ad);
            bool cheapUnstated = ad.Price >= 15 && ad.TypicalPrice > 0 && ad.TypicalCount >= 8 && ad.Price <= ad.TypicalPrice * 0.4;
            if (faultWord == "" && !cheapUnstated)
            {
                rejectReason = "Doesn't look broken (defect flag)";
                return false;
            }
        }

        int effectiveMaxKm = rule.MaxKm > 0 ? rule.MaxKm : opts.PickupKm;
        bool isNearby = ad.DistanceKm >= 0 && ad.DistanceKm <= effectiveMaxKm;
        bool isFarPickupOnly = !ad.CanShip && !isNearby;
        if (isFarPickupOnly)
        {
            if (ad.DistanceKm < 0)
            {
                // Distance input missing: keep conservative unless clearly pickup-rescue eligible with known distance
                rejectReason = "Pickup only (unknown distance)";
                return false;
            }
            if (!Filters.ShouldAllowFarPickupOnly(ad, rule, "", out string farNotice))
            {
                rejectReason = $"Pickup only ({ad.DistanceKm} km > {effectiveMaxKm} km)";
                return false;
            }
            ad.FarPickupNotice = farNotice;
            farPickupRescue = true;
        }

        if (snap.AiMatch == false)
        {
            rejectReason = $"AI mismatch: {snap.AiReason}";
            return false;
        }
        if (opts.AiAutoSkip && snap.AiVerdict.Equals("SKIP", StringComparison.OrdinalIgnoreCase))
        {
            rejectReason = $"AI SKIP: {snap.AiReason}";
            return false;
        }

        return true;
    }
}
