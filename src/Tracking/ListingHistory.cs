using System.Globalization;

namespace MarktplaatsNotifier;

// One listing the bot has seen in the search results
public class HistoryEntry
{
    public string Id { get; set; } = "";
    public string Search { get; set; } = "";
    public int Category { get; set; } = 0;
    public double Price { get; set; } = 0;
    public DateTime FirstSeen { get; set; }
    public DateTime LastSeen { get; set; }
    public string Title { get; set; } = "";
    public string Seller { get; set; } = "";
    public string PhotoHash { get; set; } = "";
    public string VariantKey { get; set; } = "";
    public string VariantLabel { get; set; } = "";
    public bool VariantStrict { get; set; } = false;
    public string ConditionBand { get; set; } = VariantClassifier.ConditionUsed;
    // True only when observed from an uncapped source (uncapped market survey or uncapped category firehose)
    // so auto-pricing MarketMedian can never drift downward from capped search results.
    public bool Uncapped { get; set; } = false;
    public DateTime LastUncappedSeen { get; set; } = DateTime.MinValue;
    public HashSet<string> UncappedSearches { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    // In-memory tracking for pending price drops so a drop rejected by one search
    // (e.g. still above its max price) isn't lost for another overlapping search.
    public double PendingDropFrom { get; set; } = 0;
    public double LastAlertedPrice { get; set; } = 0;
    public HashSet<string> CheckedDropSearches { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}

// Remembers every listing the bot sees (for 30 days), saved in history.txt.
// Used for: price drops, typical price, repost detection, and stale listing sniping.
public class ListingHistory
{
    private const int KeepDays = 30;
    private const int MinListingsForTypical = 8;

    private readonly string filePath;
    private readonly Dictionary<string, HistoryEntry> entries = new Dictionary<string, HistoryEntry>();
    private DateTime lastSaveUtc = DateTime.UtcNow;
    private readonly object listLock = new object();

    public ListingHistory(string? dataDir = null)
    {
        string dir = dataDir ?? AppFiles.DataDirectory;
        filePath = Path.Combine(dir, "history.txt");
    }

    public int Count
    {
        get
        {
            lock (listLock)
            {
                return entries.Count;
            }
        }
    }

    public HistoryEntry? GetById(string itemId)
    {
        lock (listLock)
        {
            return entries.GetValueOrDefault(itemId);
        }
    }

    public void Load()
    {
        if (!File.Exists(filePath))
        {
            return;
        }

        lock (listLock)
        {
            entries.Clear();
            foreach (string line in File.ReadAllLines(filePath))
            {
                // id;search;category;price;first seen;last seen;seller;title
                string[] parts = line.Split(';');
                if (parts.Length < 8)
                {
                    continue;
                }

                try
                {
                    bool isUncapped = parts.Length > 9 && parts[9] == "1";
                    DateTime lastSeen = DateTime.Parse(parts[5], CultureInfo.InvariantCulture);
                    DateTime lastUncapped = DateTime.MinValue;
                    if (parts.Length > 10 && !string.IsNullOrWhiteSpace(parts[10]) &&
                        DateTime.TryParse(parts[10], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsedUncapped))
                    {
                        lastUncapped = parsedUncapped;
                    }
                    else if (isUncapped)
                    {
                        lastUncapped = lastSeen;
                    }

                    HistoryEntry entry = new HistoryEntry
                    {
                        Id = parts[0],
                        Search = parts[1],
                        Category = int.Parse(parts[2], CultureInfo.InvariantCulture),
                        Price = double.Parse(parts[3], CultureInfo.InvariantCulture),
                        FirstSeen = DateTime.Parse(parts[4], CultureInfo.InvariantCulture),
                        LastSeen = lastSeen,
                        Seller = parts[6],
                        Title = parts[7],
                        PhotoHash = parts.Length > 8 ? parts[8] : "",
                        Uncapped = isUncapped,
                        LastUncappedSeen = lastUncapped
                    };
                    string savedVariantKey = parts.Length > 11 ? parts[11].Trim() : "";
                    VariantInfo? fromTitle = VariantClassifier.Extract(entry.Title, ExtractBaseQuery(entry.Search));
                    if (savedVariantKey != "" && !VariantClassifier.IsAmbiguousKey(savedVariantKey))
                    {
                        entry.VariantKey = savedVariantKey;
                        if (fromTitle != null && fromTitle.Key.Equals(savedVariantKey, StringComparison.OrdinalIgnoreCase))
                        {
                            entry.VariantLabel = fromTitle.Label;
                            entry.VariantStrict = fromTitle.StrictIsolation;
                        }
                        else
                        {
                            var (lbl, strict) = VariantClassifier.DescribeKey(savedVariantKey);
                            entry.VariantLabel = lbl;
                            entry.VariantStrict = strict;
                        }
                    }
                    else if (fromTitle != null)
                    {
                        entry.VariantKey = fromTitle.Key;
                        entry.VariantLabel = fromTitle.Label;
                        entry.VariantStrict = fromTitle.StrictIsolation;
                    }
                    string savedCondBand = parts.Length > 12 ? parts[12].Trim().ToLowerInvariant() : "";
                    entry.ConditionBand = savedCondBand is VariantClassifier.ConditionNew or VariantClassifier.ConditionUsed
                        ? savedCondBand
                        : VariantClassifier.ClassifyConditionBand("", entry.Title);
                    if (isUncapped && !string.IsNullOrWhiteSpace(entry.Search))
                    {
                        entry.UncappedSearches.Add(entry.Search);
                    }
                    entries[entry.Id] = entry;
                }
                catch
                {
                }
            }

            BotLog.Write($"History: remembered {entries.Count} listings.");
        }
    }

    public double Remember(Listing ad, string search, bool uncapped = false)
    {
        lock (listLock)
        {
            return RememberUnlocked(ad, search, uncapped);
        }
    }

    private static string ExtractBaseQuery(string searchKeyOrQuery)
    {
        int pipe = searchKeyOrQuery.IndexOf('|');
        return pipe >= 0 ? searchKeyOrQuery.Substring(0, pipe) : searchKeyOrQuery;
    }

    private static void ApplyOrUpgradeVariant(HistoryEntry entry, VariantInfo? info)
    {
        if (info == null)
        {
            return;
        }

        bool canUpgrade = entry.VariantKey == "" ||
                          (VariantClassifier.IsAmbiguousKey(entry.VariantKey) && !VariantClassifier.IsAmbiguousKey(info.Key));
        if (canUpgrade)
        {
            entry.VariantKey = info.Key;
            entry.VariantLabel = info.Label;
            entry.VariantStrict = info.StrictIsolation;
        }
    }

    public void UpdateVariant(string itemId, VariantInfo? info)
    {
        if (string.IsNullOrEmpty(itemId) || info == null)
        {
            return;
        }

        lock (listLock)
        {
            if (entries.TryGetValue(itemId, out HistoryEntry? entry))
            {
                ApplyOrUpgradeVariant(entry, info);
            }
        }
    }

    private double RememberUnlocked(Listing ad, string search, bool uncapped)
    {
        DateTime now = DateTime.Now;
        string cleanSearch = Clean(search);
        VariantInfo? adVariant = VariantClassifier.Extract(ad.Title, ExtractBaseQuery(cleanSearch), ad.Description);
        string adCondBand = VariantClassifier.ClassifyConditionBand(ad.Condition, ad.Title, ad.Description);
        if (entries.TryGetValue(ad.Id, out HistoryEntry? entry))
        {
            entry.LastSeen = now;
            ApplyOrUpgradeVariant(entry, adVariant);
            if (!string.IsNullOrEmpty(ad.Condition) || adCondBand == VariantClassifier.ConditionNew)
            {
                entry.ConditionBand = adCondBand;
            }
            if (uncapped)
            {
                entry.Uncapped = true;
                entry.LastUncappedSeen = now;
                if (cleanSearch != "")
                {
                    entry.UncappedSearches.Add(cleanSearch);
                }
            }

            if (ad.Price > 0)
            {
                if (entry.Price > 0 && ad.Price < entry.Price)
                {
                    if (entry.PendingDropFrom <= 0)
                    {
                        entry.PendingDropFrom = entry.LastAlertedPrice > 0 ? entry.LastAlertedPrice : entry.Price;
                    }

                    entry.Price = ad.Price;
                    entry.CheckedDropSearches.Clear();
                }
                else if (ad.Price > entry.Price)
                {
                    entry.Price = ad.Price;
                    entry.PendingDropFrom = 0;
                    entry.CheckedDropSearches.Clear();
                }
            }

            // Only surface genuine price drops of at least 10%
            if (entry.PendingDropFrom > 0 && ad.Price > 0 &&
                ad.Price <= entry.PendingDropFrom * 0.90 &&
                !entry.CheckedDropSearches.Contains(search))
            {
                return entry.PendingDropFrom;
            }

            return 0;
        }

        HistoryEntry newEntry = new HistoryEntry
        {
            Id = ad.Id,
            Search = cleanSearch,
            Category = ad.CategoryId,
            Price = ad.Price,
            FirstSeen = now,
            LastSeen = now,
            Seller = Clean(ad.SellerName),
            Title = Clean(ad.Title),
            ConditionBand = adCondBand,
            Uncapped = uncapped,
            LastUncappedSeen = uncapped ? now : DateTime.MinValue
        };
        ApplyOrUpgradeVariant(newEntry, adVariant);
        if (uncapped && cleanSearch != "")
        {
            newEntry.UncappedSearches.Add(cleanSearch);
        }
        entries[ad.Id] = newEntry;
        return 0;
    }

    public void MarkPriceDropChecked(string itemId, string search)
    {
        lock (listLock)
        {
            if (entries.TryGetValue(itemId, out HistoryEntry? entry))
            {
                entry.CheckedDropSearches.Add(search);
            }
        }
    }

    public void MarkPriceAlerted(string itemId, double alertedPrice = 0)
    {
        lock (listLock)
        {
            if (entries.TryGetValue(itemId, out HistoryEntry? entry))
            {
                if (alertedPrice > 0 && entry.Price <= 0)
                {
                    entry.Price = alertedPrice;
                }
                entry.LastAlertedPrice = alertedPrice > 0 ? alertedPrice : entry.Price;
                entry.PendingDropFrom = 0;
                entry.CheckedDropSearches.Clear();
            }
        }
    }

    private static bool EntryMatchesSearch(HistoryEntry entry, string searchKeyOrQuery, string baseQuery, int l2Category, bool includeUncappedSearches)
    {
        if (entry.Search.Equals(searchKeyOrQuery, StringComparison.OrdinalIgnoreCase) ||
            entry.Search.Equals(baseQuery, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (includeUncappedSearches &&
            (entry.UncappedSearches.Contains(searchKeyOrQuery) || entry.UncappedSearches.Contains(baseQuery)))
        {
            return true;
        }

        // L1->L2 migration match: entry was logged under "query|322" (without subcat) in the matching L2 category
        if (l2Category > 0 && entry.Category == l2Category)
        {
            string entryBase = entry.Search.Contains('|')
                ? entry.Search.Substring(0, entry.Search.IndexOf('|'))
                : entry.Search;
            if (entryBase.Equals(baseQuery, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private const int MinListingsForVariantTypical = 5;

    // Computes median typical price per search + category ID (matches both composite searchKey and legacy query-only history entries)
    public double TypicalPrice(string searchKeyOrQuery, int category, out int count, IEnumerable<double>? extraPrices = null)
    {
        return TypicalPrice(searchKeyOrQuery, category, out count, extraPrices, listingTitle: null, listingDescription: null, out _);
    }

    // Variant- & condition-aware TypicalPrice: splits multi-tier product pools (e.g. MacBook Intel Air vs M1/M2/M3 Pro,
    // Switch Lite vs OLED, PS5 Digital vs Disc vs Slim vs Pro, iPhone/GPU/RAM models) AND separates new/sealed from used.
    public double TypicalPrice(
        string searchKeyOrQuery,
        int category,
        out int count,
        IEnumerable<double>? extraPrices,
        string? listingTitle,
        string? listingDescription,
        out string variantLabel,
        string? listingCondition = null)
    {
        variantLabel = "";
        if (category <= 0)
        {
            count = 0;
            return 0;
        }

        string baseQuery = searchKeyOrQuery.Contains('|')
            ? searchKeyOrQuery.Substring(0, searchKeyOrQuery.IndexOf('|'))
            : searchKeyOrQuery;

        VariantInfo? targetVariant = !string.IsNullOrWhiteSpace(listingTitle)
            ? VariantClassifier.Extract(listingTitle, baseQuery, listingDescription ?? "")
            : null;

        string targetConditionBand = (!string.IsNullOrWhiteSpace(listingTitle) || !string.IsNullOrWhiteSpace(listingCondition))
            ? VariantClassifier.ClassifyConditionBand(listingCondition, listingTitle, listingDescription)
            : (VariantClassifier.QueryWantsNewCondition(baseQuery) ? VariantClassifier.ConditionNew : VariantClassifier.ConditionUsed);

        List<double> prices = new List<double>();
        List<double> fallbackAllPrices = new List<double>();
        lock (listLock)
        {
            foreach (HistoryEntry entry in entries.Values)
            {
                string entryBand = string.IsNullOrEmpty(entry.ConditionBand) ? VariantClassifier.ConditionUsed : entry.ConditionBand;
                if (entry.Category == category &&
                    entryBand.Equals(targetConditionBand, StringComparison.OrdinalIgnoreCase) &&
                    EntryMatchesSearch(entry, searchKeyOrQuery, baseQuery, category, includeUncappedSearches: true) &&
                    entry.Price >= 15 &&
                    !Filters.IsNotForSale(entry.Title) &&
                    Filters.FindAccessoryWord(entry.Title, baseQuery) == "")
                {
                    if (targetVariant != null)
                    {
                        if (entry.VariantKey.Equals(targetVariant.Key, StringComparison.OrdinalIgnoreCase))
                        {
                            prices.Add(entry.Price);
                        }
                        else if (!targetVariant.StrictIsolation)
                        {
                            fallbackAllPrices.Add(entry.Price);
                        }
                    }
                    else
                    {
                        prices.Add(entry.Price);
                    }
                }
            }
        }

        if (extraPrices != null)
        {
            foreach (double p in extraPrices)
            {
                if (p >= 15)
                {
                    prices.Add(p);
                }
            }
        }

        if (targetVariant != null)
        {
            if (prices.Count >= MinListingsForVariantTypical)
            {
                variantLabel = targetConditionBand == VariantClassifier.ConditionNew
                    ? $"{targetVariant.Label} · nieuw/sealed"
                    : targetVariant.Label;
                count = prices.Count;
                prices.Sort();
                return prices[count / 2];
            }

            // Strict variants (e.g. Intel MacBook Air vs M-series, Switch Lite vs OLED, PS5 Digital vs Disc/Slim) NEVER fall back to mixed pool!
            if (targetVariant.StrictIsolation)
            {
                count = prices.Count;
                return 0;
            }

            // Non-strict variant fallback (e.g. generic "PS5" without disc/digital tag)
            prices.AddRange(fallbackAllPrices);
        }

        count = prices.Count;
        if (count < MinListingsForTypical)
        {
            return 0;
        }

        if (targetConditionBand == VariantClassifier.ConditionNew)
        {
            variantLabel = "nieuw/sealed";
        }
        prices.Sort();
        return prices[count / 2];
    }

    // Detects when an uncapped search spans 2+ strict variants with strongly diverging medians (e.g. "macbook" mixing Intel €180 & M2 €700)
    // so auto-pricing doesn't compute a nonsensical blended median.
    public bool HasMixedStrictVariants(string searchKeyOrQuery, int l2Category, out string summary)
    {
        summary = "";
        string baseQuery = searchKeyOrQuery.Contains('|')
            ? searchKeyOrQuery.Substring(0, searchKeyOrQuery.IndexOf('|'))
            : searchKeyOrQuery;

        // If the query itself targets a specific concrete variant (e.g. "ps5 digital", "macbook air m1"),
        // MarketMedian already isolates that exact variant so the pool is not mixed.
        VariantInfo? queryVariant = VariantClassifier.Extract(baseQuery, baseQuery);
        if (queryVariant != null && !VariantClassifier.IsAmbiguousKey(queryVariant.Key))
        {
            return false;
        }

        string targetCondition = VariantClassifier.QueryWantsNewCondition(baseQuery)
            ? VariantClassifier.ConditionNew
            : VariantClassifier.ConditionUsed;

        Dictionary<string, (string Label, List<double> Prices)> byVariant =
            new Dictionary<string, (string, List<double>)>(StringComparer.OrdinalIgnoreCase);

        lock (listLock)
        {
            foreach (HistoryEntry entry in entries.Values)
            {
                if (!entry.Uncapped || entry.Price < 15)
                {
                    continue;
                }

                string entryBand = string.IsNullOrEmpty(entry.ConditionBand) ? VariantClassifier.ConditionUsed : entry.ConditionBand;
                if (!entryBand.Equals(targetCondition, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!EntryMatchesSearch(entry, searchKeyOrQuery, baseQuery, l2Category, includeUncappedSearches: true))
                {
                    continue;
                }

                if (l2Category > 0 && entry.Category != l2Category)
                {
                    continue;
                }

                if (Filters.IsNotForSale(entry.Title) || Filters.FindAccessoryWord(entry.Title, baseQuery) != "")
                {
                    continue;
                }

                if (entry.VariantKey == "" || !entry.VariantStrict)
                {
                    continue;
                }

                if (!byVariant.TryGetValue(entry.VariantKey, out var bucket))
                {
                    string lbl = entry.VariantLabel != "" ? entry.VariantLabel : entry.VariantKey;
                    bucket = (lbl, new List<double>());
                    byVariant[entry.VariantKey] = bucket;
                }
                bucket.Prices.Add(entry.Price);
            }
        }

        List<(string Label, double Median, int Count)> significant = new List<(string, double, int)>();
        foreach (var kv in byVariant)
        {
            if (kv.Value.Prices.Count >= 3)
            {
                kv.Value.Prices.Sort();
                double med = kv.Value.Prices[kv.Value.Prices.Count / 2];
                significant.Add((kv.Value.Label, med, kv.Value.Prices.Count));
            }
        }

        if (significant.Count < 2)
        {
            return false;
        }

        double minMed = significant.Min(x => x.Median);
        double maxMed = significant.Max(x => x.Median);
        if (minMed > 0 && maxMed >= minMed * 1.40)
        {
            summary = string.Join(" vs ", significant.OrderBy(x => x.Median).Take(3)
                .Select(x => $"{x.Label} ~{Listing.FormatEuro(x.Median)}"));
            return true;
        }

        return false;
    }

    // Detects if an identical/near-identical photo hash is reused across 2+ distinct other listings with different titles
    // (a strong signal of a reused manufacturer/webshop stock photo).
    public int CountStockPhotoReuse(string photoHash, string excludeId, string currentTitle)
    {
        if (string.IsNullOrEmpty(photoHash))
        {
            return 0;
        }

        string currentNorm = NormalizeTitleForRepost(currentTitle);
        HashSet<string> distinctTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (listLock)
        {
            foreach (HistoryEntry entry in entries.Values)
            {
                if (entry.Id.Equals(excludeId, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(entry.PhotoHash))
                {
                    continue;
                }

                if (!ImageHasher.AreSimilar(photoHash, entry.PhotoHash, maxHammingDistance: 4))
                {
                    continue;
                }

                string entryNorm = NormalizeTitleForRepost(entry.Title);
                if (entryNorm != "" && !entryNorm.Equals(currentNorm, StringComparison.OrdinalIgnoreCase))
                {
                    distinctTitles.Add(entryNorm);
                }
            }
        }

        return distinctTitles.Count;
    }

    // Returns uncapped sample count and newest LastUncappedSeen timestamp for a search so uncapped market surveys
    // can prioritize under-sampled searches first and skip recently refreshed ones across restarts without capped polls masking staleness.
    public void GetUncappedSurveyStats(string searchKeyOrQuery, int l2Category, out int count, out DateTime newestSeen)
    {
        string baseQuery = searchKeyOrQuery.Contains('|')
            ? searchKeyOrQuery.Substring(0, searchKeyOrQuery.IndexOf('|'))
            : searchKeyOrQuery;

        int samples = 0;
        DateTime latest = DateTime.MinValue;
        lock (listLock)
        {
            foreach (HistoryEntry entry in entries.Values)
            {
                if (!entry.Uncapped)
                {
                    continue;
                }

                if (!EntryMatchesSearch(entry, searchKeyOrQuery, baseQuery, l2Category, includeUncappedSearches: true) ||
                    entry.Price < 15)
                {
                    continue;
                }

                if (l2Category > 0 && entry.Category != l2Category)
                {
                    continue;
                }

                if (Filters.IsNotForSale(entry.Title) || Filters.FindAccessoryWord(entry.Title, baseQuery) != "")
                {
                    continue;
                }

                samples++;
                DateTime seen = entry.LastUncappedSeen != DateTime.MinValue ? entry.LastUncappedSeen : entry.LastSeen;
                if (seen > latest)
                {
                    latest = seen;
                }
            }
        }

        count = samples;
        newestSeen = latest;
    }

    // Computes uncapped market median across all prices for a search, comparing like with like:
    // - isolates condition band ("used" by default, or "new" when query explicitly asks for nieuw/sealed/bnib)
    // - isolates model variant when the search query itself specifies one (e.g. "ps5 digital", "ps5 slim disc")
    public double MarketMedian(
        string searchKeyOrQuery,
        int l2Category,
        int minSamples,
        out int count,
        IEnumerable<double>? extraSoldPrices = null,
        string? conditionBand = null,
        string? variantKey = null)
    {
        string baseQuery = searchKeyOrQuery.Contains('|')
            ? searchKeyOrQuery.Substring(0, searchKeyOrQuery.IndexOf('|'))
            : searchKeyOrQuery;

        string targetCondition = !string.IsNullOrWhiteSpace(conditionBand)
            ? conditionBand
            : (VariantClassifier.QueryWantsNewCondition(baseQuery) ? VariantClassifier.ConditionNew : VariantClassifier.ConditionUsed);

        string targetVariantKey = variantKey ?? "";
        if (targetVariantKey == "")
        {
            VariantInfo? queryVariant = VariantClassifier.Extract(baseQuery, baseQuery);
            if (queryVariant != null && !VariantClassifier.IsAmbiguousKey(queryVariant.Key))
            {
                targetVariantKey = queryVariant.Key;
            }
        }

        List<double> prices = new List<double>();
        lock (listLock)
        {
            foreach (HistoryEntry entry in entries.Values)
            {
                if (!entry.Uncapped)
                {
                    continue;
                }

                string entryBand = string.IsNullOrEmpty(entry.ConditionBand) ? VariantClassifier.ConditionUsed : entry.ConditionBand;
                if (!entryBand.Equals(targetCondition, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (targetVariantKey != "" &&
                    !entry.VariantKey.Equals(targetVariantKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!EntryMatchesSearch(entry, searchKeyOrQuery, baseQuery, l2Category, includeUncappedSearches: true) ||
                    entry.Price < 15)
                {
                    continue;
                }

                if (l2Category > 0 && entry.Category != l2Category)
                {
                    continue;
                }

                if (Filters.IsNotForSale(entry.Title) || Filters.FindAccessoryWord(entry.Title, baseQuery) != "")
                {
                    continue;
                }

                prices.Add(entry.Price);
            }
        }

        if (extraSoldPrices != null)
        {
            foreach (double sp in extraSoldPrices)
            {
                if (sp >= 15)
                {
                    prices.Add(sp);
                }
            }
        }

        count = prices.Count;
        if (count < minSamples)
        {
            return 0;
        }

        prices.Sort();
        return prices[count / 2];
    }

    public void SetPhotoHash(string itemId, string photoHash)
    {
        if (string.IsNullOrEmpty(photoHash))
        {
            return;
        }

        lock (listLock)
        {
            if (entries.TryGetValue(itemId, out HistoryEntry? entry))
            {
                entry.PhotoHash = photoHash;
            }
        }
    }

    // Returns stored prices matching an exact (variantKey, conditionBand) across all searches,
    // separating uncapped samples so ProductCatalog & offline /price use data without downward drift.
    public void GetPricesByVariant(
        string variantKey,
        string conditionBand,
        out List<double> uncappedPrices,
        out List<double> allPrices,
        out DateTime latestSeen)
    {
        uncappedPrices = new List<double>();
        allPrices = new List<double>();
        latestSeen = DateTime.MinValue;
        if (string.IsNullOrWhiteSpace(variantKey))
        {
            return;
        }

        string targetBand = string.IsNullOrWhiteSpace(conditionBand)
            ? VariantClassifier.ConditionUsed
            : conditionBand;

        lock (listLock)
        {
            foreach (HistoryEntry entry in entries.Values)
            {
                if (entry.Price < 15 || Filters.IsNotForSale(entry.Title))
                {
                    continue;
                }

                if (!entry.VariantKey.Equals(variantKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string entryBand = string.IsNullOrEmpty(entry.ConditionBand)
                    ? VariantClassifier.ConditionUsed
                    : entry.ConditionBand;
                if (!entryBand.Equals(targetBand, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string baseQ = ExtractBaseQuery(entry.Search);
                if (Filters.FindAccessoryWord(entry.Title, baseQ) != "")
                {
                    continue;
                }

                allPrices.Add(entry.Price);
                if (entry.Uncapped)
                {
                    uncappedPrices.Add(entry.Price);
                }
                if (entry.LastSeen > latestSeen)
                {
                    latestSeen = entry.LastSeen;
                }
            }
        }
    }

    public List<double> GetPricesForQuery(string query, out DateTime latestSeen)
    {
        List<double> prices = new List<double>();
        latestSeen = DateTime.MinValue;
        string lower = query.Trim().ToLowerInvariant();
        if (lower == "")
        {
            return prices;
        }

        lock (listLock)
        {
            foreach (HistoryEntry entry in entries.Values)
            {
                if (entry.Price <= 0 || Filters.IsNotForSale(entry.Title))
                {
                    continue;
                }

                string entryBase = entry.Search.Contains('|')
                    ? entry.Search.Substring(0, entry.Search.IndexOf('|'))
                    : entry.Search;
                if (entry.Search.Equals(lower, StringComparison.OrdinalIgnoreCase) ||
                    entryBase.Equals(lower, StringComparison.OrdinalIgnoreCase) ||
                    entry.Title.ToLowerInvariant().Contains(lower, StringComparison.Ordinal))
                {
                    prices.Add(entry.Price);
                    if (entry.LastSeen > latestSeen)
                    {
                        latestSeen = entry.LastSeen;
                    }
                }
            }
        }

        return prices;
    }

    public List<double> GetPricesForQuery(string query) => GetPricesForQuery(query, out _);

    public static string NormalizeTitleForRepost(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return "";
        }

        System.Text.StringBuilder sb = new System.Text.StringBuilder(title.Length);
        bool prevSpace = true;
        foreach (char c in title.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
                prevSpace = false;
            }
            else if (!prevSpace)
            {
                sb.Append(' ');
                prevSpace = true;
            }
        }

        return sb.ToString().Trim();
    }

    public HistoryEntry? FindRepost(Listing ad, out bool matchedByPhoto, out bool crossSeller)
    {
        matchedByPhoto = false;
        crossSeller = false;
        string title = Clean(ad.Title).ToLowerInvariant();
        string normTitle = NormalizeTitleForRepost(ad.Title);
        bool eligibleForCrossSeller = normTitle.Length >= 8 && normTitle.Split(' ').Length >= 2;
        string seller = Clean(ad.SellerName).ToLowerInvariant();
        string photoHash = ad.PhotoHash;

        HistoryEntry? oldest = null;
        bool oldestByPhoto = false;
        bool oldestCrossSeller = false;

        lock (listLock)
        {
            foreach (HistoryEntry entry in entries.Values)
            {
                if (entry.Id == ad.Id)
                {
                    continue;
                }

                double ageHours = (DateTime.Now - entry.FirstSeen).TotalHours;
                bool sameSeller = seller != "" && entry.Seller.ToLowerInvariant() == seller;

                bool exactTitleSeller = ageHours >= 24 && title != "" && sameSeller &&
                                        entry.Title.ToLowerInvariant() == title;

                // Same photo under a DIFFERENT seller catches same-day scammer reposts immediately;
                // same seller requires >=24h so ordinary listing edits aren't flagged.
                bool photoAgeOk = sameSeller ? ageHours >= 24 : (ageHours >= -1 && ageHours <= 24 * 14);
                bool photoMatch = !exactTitleSeller && photoAgeOk &&
                                  photoHash != "" &&
                                  entry.PhotoHash != "" &&
                                  (ad.CategoryId == 0 || entry.Category == 0 || entry.Category == ad.CategoryId) &&
                                  ImageHasher.AreSimilar(photoHash, entry.PhotoHash);

                // Cross-seller normalized title repost within 14 days (catches fast delete-and-repost scammers;
                // requires !sameSeller so same-seller edits within 24h are never mislabeled as cross-seller reposts)
                bool crossSellerTitleMatch = !exactTitleSeller && !photoMatch &&
                                             !sameSeller &&
                                             eligibleForCrossSeller &&
                                             ageHours >= -1 && ageHours <= 24 * 14 &&
                                             (ad.CategoryId == 0 || entry.Category == 0 || entry.Category == ad.CategoryId) &&
                                             NormalizeTitleForRepost(entry.Title) == normTitle;

                if (!exactTitleSeller && !photoMatch && !crossSellerTitleMatch)
                {
                    continue;
                }

                bool isCross = crossSellerTitleMatch || (photoMatch && !sameSeller);
                if (oldest == null || entry.FirstSeen < oldest.FirstSeen)
                {
                    oldest = entry;
                    oldestByPhoto = photoMatch;
                    oldestCrossSeller = isCross;
                }
            }
        }

        matchedByPhoto = oldestByPhoto;
        crossSeller = oldestCrossSeller;
        return oldest;
    }

    public HistoryEntry? FindRepost(Listing ad, out bool matchedByPhoto) => FindRepost(ad, out matchedByPhoto, out _);

    public HistoryEntry? FindRepost(Listing ad) => FindRepost(ad, out _, out _);

    // Finds still-active listings sitting unsold for at least minDays, slightly above maxPrice (prime negotiation targets).
    public List<(HistoryEntry Entry, int MaxPrice, int DaysOld)> FindStaleListings(
        SearchList searchList, Blocklist blocklist, int minDays = 7, double maxOverBudgetRatio = 1.35, AutoPriceStore? autoPrices = null)
    {
        List<(HistoryEntry Entry, int MaxPrice, int DaysOld)> results = new List<(HistoryEntry, int, int)>();
        DateTime now = DateTime.Now;
        string[] globalSkip = blocklist.GetGlobalSkipWordsArray();

        lock (listLock)
        {
            foreach (HistoryEntry entry in entries.Values)
            {
                if (entry.Price <= 0)
                {
                    continue;
                }

                // Only Marktplaats listing IDs (e.g. "m2189123456") can be linked/watched via link.marktplaats.nl
                if (!entry.Id.StartsWith("m", StringComparison.OrdinalIgnoreCase) || entry.Id.Contains('-'))
                {
                    continue;
                }

                if ((now - entry.LastSeen).TotalDays > 3)
                {
                    continue;
                }

                int daysOld = (int)(now - entry.FirstSeen).TotalDays;
                if (daysOld < minDays)
                {
                    continue;
                }

                if (!searchList.TryGetRule(entry.Search, out SearchRule? rule) || rule == null)
                {
                    continue;
                }

                if (rule.SubCategory > 0 && entry.Category > 0 && entry.Category != rule.SubCategory)
                {
                    continue;
                }

                int effectiveMax = autoPrices?.GetEffectiveMaxPrice(rule) ?? rule.MaxPrice;
                if (effectiveMax <= 0 || entry.Price <= effectiveMax || entry.Price > effectiveMax * maxOverBudgetRatio)
                {
                    continue;
                }

                if (blocklist.IsSellerBlocked(entry.Seller))
                {
                    continue;
                }

                if (Filters.IsNotForSale(entry.Title) ||
                    Filters.FindAccessoryWord(entry.Title, rule.Query) != "" ||
                    Filters.FindBadFault(entry.Title, rule.SkipWords) != "" ||
                    Filters.FindBadFault(entry.Title, globalSkip) != "")
                {
                    continue;
                }

                results.Add((entry, effectiveMax, daysOld));
            }
        }

        return results
            .OrderByDescending(x => x.DaysOld)
            .ThenBy(x => x.Entry.Price / x.MaxPrice)
            .Take(12)
            .ToList();
    }

    public void SaveIfNeeded()
    {
        lock (listLock)
        {
            if (DateTime.UtcNow - lastSaveUtc < TimeSpan.FromMinutes(10))
            {
                return;
            }

            SaveUnlocked();
        }
    }

    public void Save()
    {
        lock (listLock)
        {
            SaveUnlocked();
        }
    }

    private void SaveUnlocked()
    {
        List<string> lines = new List<string>();
        List<string> tooOld = new List<string>();

        foreach (HistoryEntry entry in entries.Values)
        {
            if ((DateTime.Now - entry.LastSeen).TotalDays > KeepDays)
            {
                tooOld.Add(entry.Id);
                continue;
            }

            lines.Add(string.Join(";",
                Clean(entry.Id),
                Clean(entry.Search),
                entry.Category.ToString(CultureInfo.InvariantCulture),
                entry.Price.ToString(CultureInfo.InvariantCulture),
                entry.FirstSeen.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                entry.LastSeen.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                Clean(entry.Seller),
                Clean(entry.Title),
                Clean(entry.PhotoHash),
                entry.Uncapped ? "1" : "0",
                entry.LastUncappedSeen != DateTime.MinValue
                    ? entry.LastUncappedSeen.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                    : "",
                Clean(entry.VariantKey),
                Clean(string.IsNullOrEmpty(entry.ConditionBand) ? VariantClassifier.ConditionUsed : entry.ConditionBand)));
        }

        foreach (string id in tooOld)
        {
            entries.Remove(id);
        }

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tempPath = filePath + ".tmp";
        File.WriteAllLines(tempPath, lines);
        File.Move(tempPath, filePath, overwrite: true);
        lastSaveUtc = DateTime.UtcNow;
    }

    private static string Clean(string text)
    {
        return text.Replace(";", ",").Replace("\n", " ").Replace("\r", " ").Trim();
    }
}
