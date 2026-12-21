using System.Globalization;
using System.Text.RegularExpressions;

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
    public string DescriptionFingerprint { get; set; } = "";
    public string ConfigSignature { get; set; } = "";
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
                    if (fromTitle?.Family == "lot") savedVariantKey = "";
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
                    if (parts.Length > 13 && !string.IsNullOrWhiteSpace(parts[13]))
                    {
                        entry.DescriptionFingerprint = parts[13].Trim();
                    }
                    if (parts.Length > 14 && !string.IsNullOrWhiteSpace(parts[14]))
                    {
                        entry.ConfigSignature = parts[14].Trim();
                    }
                    else
                    {
                        entry.ConfigSignature = BuildConfigSignature(entry.Title, "");
                    }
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

        bool canUpgrade = info.Family == "lot" || entry.VariantKey == "" ||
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

    public void UpdateDescription(string itemId, string description)
    {
        if (string.IsNullOrEmpty(itemId) || string.IsNullOrWhiteSpace(description))
        {
            return;
        }

        string fp = ComputeDescriptionFingerprint(description);
        lock (listLock)
        {
            if (entries.TryGetValue(itemId, out HistoryEntry? entry))
            {
                if (fp != "" && fp.Length > entry.DescriptionFingerprint.Length)
                {
                    entry.DescriptionFingerprint = fp;
                }
                string mergedCfg = BuildConfigSignature(entry.Title, description);
                if (mergedCfg.Length > entry.ConfigSignature.Length)
                {
                    entry.ConfigSignature = mergedCfg;
                }
            }
        }
    }

    private double RememberUnlocked(Listing ad, string search, bool uncapped)
    {
        DateTime now = DateTime.Now;
        string cleanSearch = Clean(search);
        VariantInfo? adVariant = VariantClassifier.Extract(ad.Title, ExtractBaseQuery(cleanSearch), ad.Description);
        string adCondBand = VariantClassifier.ClassifyConditionBand(ad.Condition, ad.Title, ad.Description);
        string adDescFp = ComputeDescriptionFingerprint(ad.Description);
        string adConfigSig = BuildConfigSignature(ad.Title, ad.Description);
        if (entries.TryGetValue(ad.Id, out HistoryEntry? entry))
        {
            entry.LastSeen = now;
            ApplyOrUpgradeVariant(entry, adVariant);
            if (adDescFp.Length > entry.DescriptionFingerprint.Length)
            {
                entry.DescriptionFingerprint = adDescFp;
            }
            if (adConfigSig.Length > entry.ConfigSignature.Length)
            {
                entry.ConfigSignature = adConfigSig;
            }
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
            PhotoHash = Clean(ad.PhotoHash),
            DescriptionFingerprint = adDescFp,
            ConfigSignature = adConfigSig,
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
        if (HardwareLot.IsLotKey(entry.VariantKey)) return false;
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
    public const int MinListingsForLaptopTypical = 8;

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

        // Unknown/ambiguous Windows laptop variants (e.g. missing CPU class or Latitude/ThinkPad series)
        // never compute a typical price or "% under" against a blended or unknown pool.
        bool isLaptopCategory = category == 339;
        bool isLaptopVariant = targetVariant != null &&
                               targetVariant.Family.Equals("laptop", StringComparison.OrdinalIgnoreCase);
        if (targetVariant?.Family == "lot" ||
            (isLaptopVariant && VariantClassifier.IsAmbiguousKey(targetVariant!.Key)) ||
            (isLaptopCategory && !string.IsNullOrWhiteSpace(listingTitle) && targetVariant == null))
        {
            count = 0;
            return 0;
        }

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
            int requiredVariantSamples = isLaptopVariant ? MinListingsForLaptopTypical : MinListingsForVariantTypical;
            if (prices.Count >= requiredVariantSamples)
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
                if (entry.Price <= 0 || HardwareLot.IsLotKey(entry.VariantKey) || Filters.IsNotForSale(entry.Title))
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

    private static readonly HashSet<string> GenericRepostTitleWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ps5", "ps4", "playstation", "5", "4", "slim", "disc", "disk", "digital", "digitaal", "edition", "pro",
        "xbox", "series", "x", "s", "nintendo", "switch", "oled", "lite", "v1", "v2",
        "rtx", "gtx", "rx", "geforce", "radeon", "nvidia", "amd", "intel", "ryzen", "core", "ti", "xt", "super",
        "macbook", "air", "mini", "imac", "m1", "m2", "m3", "m4", "iphone", "ipad", "airpods", "apple", "samsung", "galaxy",
        "laptop", "pc", "gaming", "game", "monitor", "ssd", "nvme", "ram", "ddr4", "ddr5", "sonos", "makita",
        "gb", "tb", "8gb", "16gb", "32gb", "64gb", "128gb", "256gb", "512gb", "1tb", "2tb", "4tb", "inch", "model", "versie",
        "nieuw", "nieuwe", "gebruikt", "gebruikte", "tweedehands", "zgan", "zo", "goed", "goede", "als", "staat",
        "te", "koop", "met", "en", "in", "de", "het", "een", "voor", "van", "bij", "op", "aan", "of", "uit", "incl", "inclusief",
        "zwart", "zwarte", "wit", "witte", "grijs", "grijze", "zilver", "blauw", "rood", "groen", "space", "grey", "gray", "silver", "black", "white",
        "doos", "ovp", "compleet", "complete", "werkend", "werkende", "prima", "netjes", "nette", "mooie", "super", "top", "zeer", "sealed", "geseald"
    };

    public static string ComputeDescriptionFingerprint(string description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return "";
        }

        string norm = NormalizeTitleForRepost(description);
        if (norm.Length < 30)
        {
            return "";
        }

        string[] words = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 5)
        {
            return "";
        }

        return norm.Length > 160 ? norm.Substring(0, 160).TrimEnd() : norm;
    }

    // Cross-seller title-only reposts require a long, unique title (not generic catalog names like "PS5 Slim" or
    // "PlayStation 5 Disc Edition nieuw in doos") so unrelated sellers listing the same product aren't flagged.
    public static bool IsLongUniqueTitle(string normalizedTitle)
    {
        if (string.IsNullOrWhiteSpace(normalizedTitle) || normalizedTitle.Length < 35)
        {
            return false;
        }

        string[] words = normalizedTitle.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 5)
        {
            return false;
        }

        int uniqueWords = 0;
        HashSet<string> seenUnique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string w in words)
        {
            if (GenericRepostTitleWords.Contains(w))
            {
                continue;
            }
            if (seenUnique.Add(w))
            {
                uniqueWords++;
            }
        }

        return uniqueWords >= 3;
    }

    public static bool DescriptionsMatchForRepost(string fpA, string fpB, bool sameNormalizedTitle)
    {
        if (string.IsNullOrWhiteSpace(fpA) || string.IsNullOrWhiteSpace(fpB))
        {
            return false;
        }

        int minLen = sameNormalizedTitle ? 30 : 45;
        int minWords = sameNormalizedTitle ? 5 : 7;
        if (fpA.Length < minLen || fpB.Length < minLen)
        {
            return false;
        }

        if (fpA.Equals(fpB, StringComparison.Ordinal) ||
            (fpA.Length >= 50 && fpB.StartsWith(fpA, StringComparison.Ordinal)) ||
            (fpB.Length >= 50 && fpA.StartsWith(fpB, StringComparison.Ordinal)))
        {
            return true;
        }

        HashSet<string> tokensA = new HashSet<string>(
            fpA.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 3),
            StringComparer.Ordinal);
        HashSet<string> tokensB = new HashSet<string>(
            fpB.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 3),
            StringComparer.Ordinal);
        if (tokensA.Count < minWords || tokensB.Count < minWords)
        {
            return false;
        }

        int overlap = 0;
        foreach (string tok in tokensA)
        {
            if (tokensB.Contains(tok)) overlap++;
        }

        int union = tokensA.Count + tokensB.Count - overlap;
        return union > 0 && (double)overlap / union >= 0.75;
    }

    public HistoryEntry? FindRepost(Listing ad, out bool matchedByPhoto, out bool crossSeller)
    {
        matchedByPhoto = false;
        crossSeller = false;
        string title = Clean(ad.Title).ToLowerInvariant();
        string normTitle = NormalizeTitleForRepost(ad.Title);
        bool longUniqueTitle = IsLongUniqueTitle(normTitle);
        string seller = Clean(ad.SellerName).ToLowerInvariant();
        string photoHash = ad.PhotoHash;
        string adDescFp = ComputeDescriptionFingerprint(ad.Description);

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
                bool sameCategory = ad.CategoryId == 0 || entry.Category == 0 || entry.Category == ad.CategoryId;

                bool exactTitleSeller = ageHours >= 24 && title != "" && sameSeller &&
                                        entry.Title.ToLowerInvariant() == title;

                // Same photo under a DIFFERENT seller catches same-day scammer reposts immediately;
                // same seller requires >=24h so ordinary listing edits aren't flagged.
                bool photoAgeOk = sameSeller ? ageHours >= 24 : (ageHours >= -1 && ageHours <= 24 * 14);
                bool photoMatch = !exactTitleSeller && photoAgeOk &&
                                  photoHash != "" &&
                                  entry.PhotoHash != "" &&
                                  sameCategory &&
                                  ImageHasher.AreSimilar(photoHash, entry.PhotoHash);

                // Cross-seller reposts within 14 days require a photo match, a copied description match,
                // OR an exact match on a long, unique title (never generic titles like "PS5 Slim" or "RTX 3070").
                bool crossAgeOk = !sameSeller && ageHours >= -1 && ageHours <= 24 * 14 && sameCategory;
                bool sameNormTitle = crossAgeOk && normTitle != "" && NormalizeTitleForRepost(entry.Title) == normTitle;

                bool crossSellerDescMatch = !exactTitleSeller && !photoMatch &&
                                            crossAgeOk &&
                                            adDescFp != "" &&
                                            entry.DescriptionFingerprint != "" &&
                                            DescriptionsMatchForRepost(adDescFp, entry.DescriptionFingerprint, sameNormTitle);

                bool crossSellerTitleMatch = !exactTitleSeller && !photoMatch && !crossSellerDescMatch &&
                                             sameNormTitle && longUniqueTitle;

                if (!exactTitleSeller && !photoMatch && !crossSellerDescMatch && !crossSellerTitleMatch)
                {
                    continue;
                }

                bool isCross = crossSellerTitleMatch || crossSellerDescMatch || (photoMatch && !sameSeller);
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

    public enum RepostKind
    {
        None = 0,
        LikelyRepostSameSeller = 1,
        LikelyRepostCrossSeller = 2,
        GenuinePriceDrop = 3,
        ExpandedOrSecondUnit = 4
    }

    public sealed record RepostAssessment(
        RepostKind Kind,
        HistoryEntry? PreviousEntry,
        bool MatchedByPhoto,
        bool SameSeller,
        string Reason,
        bool ShouldTagSilently);

    private static readonly Regex SecondUnitMarkerRegex = new Regex(
        @"\b(?:2e\s+(?:stuk|exemplaar|unit|machine|laptop|pc)|tweede\s+(?:stuk|exemplaar)|nog\s+(?:een|1|één)|meerdere\s+op\s+voorraad|another\s+one|second\s+unit)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ConfigSpecTokenRegex = new Regex(
        @"\b(?:\d{1,4}\s*(?:gb|tb)|rtx\s*\d{4}(?:\s*(?:ti|super))?|gtx\s*\d{4}(?:\s*(?:ti|super))?|rx\s*\d{4}(?:\s*(?:xt|xtx|m))?|ryzen\s*\d(?:\s*\d{4}[a-z0-9]*)?|i[3579](?:[\s\-]\d{4,5}[a-z]*)?|m[1-5](?:\s+(?:pro|max))?|ddr[45])\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static string BuildConfigSignature(string title, string description)
    {
        string text = string.IsNullOrWhiteSpace(description) ? (title ?? "") : $"{title} {description}";
        List<string> specs = ConfigSpecTokenRegex.Matches(text)
            .Select(m => Regex.Replace(m.Value.ToLowerInvariant(), @"\s+", ""))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();
        return string.Join("|", specs);
    }

    // Structured repost assessment (#34): compares seller, normalized title, model/variant, config specs,
    // lot quantity, price, and photo hash. Same-seller likely reposts get a silent tag (linked to earlier ID),
    // different sellers with only title+price match stay separate, and genuine price drops or expanded/2nd units stay visible.
    public RepostAssessment AssessLikelyRepost(Listing ad)
    {
        string normTitle = NormalizeTitleForRepost(ad.Title);
        string seller = Clean(ad.SellerName).ToLowerInvariant();
        string photoHash = ad.PhotoHash ?? "";
        string adDescFp = ComputeDescriptionFingerprint(ad.Description);
        string adVariantKey = VariantClassifier.Extract(ad.Title, ad.MatchedSearch, ad.Description)?.Key ?? "";
        string adConfig = BuildConfigSignature(ad.Title, ad.Description);
        HardwareLot? adLot = HardwareLot.Detect(ad.Title, ad.Description, ad.PriceType);
        bool explicitSecondUnit = SecondUnitMarkerRegex.IsMatch((ad.Title ?? "") + " " + (ad.Description ?? ""));

        HistoryEntry? bestMatch = null;
        RepostKind bestKind = RepostKind.None;
        bool bestPhoto = false;
        bool bestSameSeller = false;
        string bestReason = "";

        lock (listLock)
        {
            foreach (HistoryEntry entry in entries.Values)
            {
                if (entry.Id.Equals(ad.Id, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                double ageHours = (DateTime.Now - entry.FirstSeen).TotalHours;
                if (ageHours < -1 || ageHours > 24 * 14)
                {
                    continue;
                }

                bool sameCategory = ad.CategoryId == 0 || entry.Category == 0 || entry.Category == ad.CategoryId;
                if (!sameCategory)
                {
                    continue;
                }

                string entrySeller = (entry.Seller ?? "").Trim().ToLowerInvariant();
                bool bothHaveSeller = seller != "" && entrySeller != "";
                bool sameSeller = bothHaveSeller && seller == entrySeller;
                bool differentSeller = bothHaveSeller && seller != entrySeller;

                string entryNorm = NormalizeTitleForRepost(entry.Title);
                bool sameNormTitle = normTitle != "" && entryNorm == normTitle;
                bool photoMatch = photoHash != "" && entry.PhotoHash != "" && ImageHasher.AreSimilar(photoHash, entry.PhotoHash);
                bool descMatch = adDescFp != "" && entry.DescriptionFingerprint != "" &&
                                 DescriptionsMatchForRepost(adDescFp, entry.DescriptionFingerprint, sameNormTitle);

                string entryVariant = !string.IsNullOrEmpty(entry.VariantKey)
                    ? entry.VariantKey
                    : (VariantClassifier.Extract(entry.Title, entry.Search)?.Key ?? "");
                bool sameModel = adVariantKey != "" && entryVariant != "" &&
                                 adVariantKey.Equals(entryVariant, StringComparison.OrdinalIgnoreCase);

                string entryConfig = !string.IsNullOrEmpty(entry.ConfigSignature)
                    ? entry.ConfigSignature
                    : BuildConfigSignature(entry.Title, "");
                bool sameConfig = adConfig == "" || entryConfig == "" || adConfig == entryConfig;

                HardwareLot? entryLot = HardwareLot.Detect(entry.Title);
                bool expandedLot = (adLot != null && entryLot == null) ||
                                   (adLot != null && entryLot != null && adLot.Count > entryLot.Count && entryLot.Count > 0);
                bool changedQuantity = adLot != null && entryLot != null && adLot.Count != entryLot.Count && adLot.Count > 0 && entryLot.Count > 0;

                bool genuinePriceDrop = entry.Price > 0 && ad.Price > 0 && ad.Price <= entry.Price * 0.90;
                bool similarPrice = entry.Price <= 0 || ad.Price <= 0 || Math.Abs(ad.Price - entry.Price) <= Math.Max(5.0, entry.Price * 0.05);

                // Different seller sharing ONLY title + price is a separate ad (never a repost!).
                if (differentSeller)
                {
                    bool crossStrong = photoMatch || descMatch || (sameNormTitle && IsLongUniqueTitle(normTitle));
                    if (!crossStrong)
                    {
                        continue;
                    }
                    if (bestMatch == null || entry.FirstSeen < bestMatch.FirstSeen)
                    {
                        bestMatch = entry;
                        bestKind = RepostKind.LikelyRepostCrossSeller;
                        bestPhoto = photoMatch;
                        bestSameSeller = false;
                        bestReason = photoMatch ? "same photo from different seller" : "copied listing from different seller";
                    }
                    continue;
                }

                // Same seller checks (different specs in description e.g. 16GB/512GB vs 32GB/1TB = separate unit)
                if (sameSeller)
                {
                    bool strongIdentity = (photoMatch && sameConfig) ||
                                          (sameNormTitle && sameConfig) ||
                                          (sameModel && sameConfig && descMatch);
                    if (!strongIdentity)
                    {
                        continue;
                    }

                    if (expandedLot || changedQuantity || explicitSecondUnit)
                    {
                        if (bestMatch == null || bestKind == RepostKind.None)
                        {
                            bestMatch = entry;
                            bestKind = RepostKind.ExpandedOrSecondUnit;
                            bestPhoto = photoMatch;
                            bestSameSeller = true;
                            bestReason = expandedLot || changedQuantity
                                ? "expanded/changed lot quantity"
                                : "second identical unit";
                        }
                        continue;
                    }

                    if (genuinePriceDrop)
                    {
                        bestMatch = entry;
                        bestKind = RepostKind.GenuinePriceDrop;
                        bestPhoto = photoMatch;
                        bestSameSeller = true;
                        bestReason = $"relisted with price drop ({Listing.FormatEuro(entry.Price)} -> {Listing.FormatEuro(ad.Price)})";
                        continue;
                    }

                    if (similarPrice && (photoMatch || sameNormTitle || descMatch))
                    {
                        if (bestMatch == null || bestKind != RepostKind.LikelyRepostSameSeller || entry.FirstSeen < bestMatch.FirstSeen)
                        {
                            bestMatch = entry;
                            bestKind = RepostKind.LikelyRepostSameSeller;
                            bestPhoto = photoMatch;
                            bestSameSeller = true;
                            bestReason = photoMatch
                                ? "same seller, photo & price under new ID"
                                : "same seller, specs & price under new ID";
                        }
                    }
                }
            }
        }

        if (bestMatch == null || bestKind == RepostKind.None)
        {
            return new RepostAssessment(RepostKind.None, null, false, false, "", false);
        }

        bool silentTag = bestKind == RepostKind.LikelyRepostSameSeller;
        return new RepostAssessment(bestKind, bestMatch, bestPhoto, bestSameSeller, bestReason, silentTag);
    }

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
                    Filters.FindSkipWord(entry.Title, "", rule.SkipWords, rule.Query) != "" ||
                    Filters.FindSkipWord(entry.Title, "", globalSkip, rule.Query) != "")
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
                Clean(string.IsNullOrEmpty(entry.ConditionBand) ? VariantClassifier.ConditionUsed : entry.ConditionBand),
                Clean(entry.DescriptionFingerprint),
                Clean(entry.ConfigSignature)));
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
