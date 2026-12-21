using System.Text.Json;

namespace MarktplaatsNotifier;

public class SoldRecord
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string SearchKey { get; set; } = "";
    public int CategoryId { get; set; }
    public double Price { get; set; }
    public int MinutesOnline { get; set; }
    public bool WasAlerted { get; set; }
    public bool Uncapped { get; set; }
    public bool EligibleForAlert { get; set; }
    public string VariantKey { get; set; } = "";
    public string ConditionBand { get; set; } = VariantClassifier.ConditionUsed;
    public DateTime SoldAt { get; set; } = DateTime.Now;
}

// Tracks recent listings per category/search and detects those that disappear within 60 minutes
// while still above the oldest ID on the page ("probably sold"), feeding auto-pricing & weekly stats.
public class SoldTracker
{
    private const int KeepDays = 30;
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true };

    private sealed class TrackedAd
    {
        public string Id { get; set; } = "";
        public long NumericId { get; set; }
        public string Title { get; set; } = "";
        public string SearchKey { get; set; } = "";
        public int CategoryId { get; set; }
        public double Price { get; set; }
        public bool Uncapped { get; set; }
        public bool EligibleForAlert { get; set; }
        public string VariantKey { get; set; } = "";
        public string ConditionBand { get; set; } = VariantClassifier.ConditionUsed;
        public DateTime FirstSeen { get; set; }
        public DateTime LastSeen { get; set; }
    }

    private readonly string filePath;
    private readonly object syncLock = new object();
    private readonly Dictionary<string, Dictionary<string, TrackedAd>> activeWindows =
        new Dictionary<string, Dictionary<string, TrackedAd>>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SoldRecord> soldRecords =
        new Dictionary<string, SoldRecord>(StringComparer.OrdinalIgnoreCase);

    public SoldTracker(string? dataDir = null)
    {
        string dir = dataDir ?? AppFiles.DataDirectory;
        filePath = Path.Combine(dir, "sold_prices.json");
    }

    public int Count
    {
        get { lock (syncLock) { return soldRecords.Count; } }
    }

    public void Load()
    {
        lock (syncLock)
        {
            soldRecords.Clear();
            if (!File.Exists(filePath))
            {
                return;
            }

            try
            {
                List<SoldRecord>? loaded = JsonSerializer.Deserialize<List<SoldRecord>>(File.ReadAllText(filePath));
                if (loaded != null)
                {
                    DateTime cutoff = DateTime.Now.AddDays(-KeepDays);
                    foreach (SoldRecord rec in loaded)
                    {
                        if (!string.IsNullOrWhiteSpace(rec.Id) && rec.SoldAt >= cutoff)
                        {
                            if (HardwareLot.Detect(rec.Title) is { } lot)
                            {
                                rec.VariantKey = lot.Variant.Key;
                            }
                            else if (string.IsNullOrEmpty(rec.VariantKey) && !string.IsNullOrEmpty(rec.Title))
                            {
                                string baseQ = rec.SearchKey.Contains('|')
                                    ? rec.SearchKey.Substring(0, rec.SearchKey.IndexOf('|'))
                                    : rec.SearchKey;
                                rec.VariantKey = VariantClassifier.Extract(rec.Title, baseQ)?.Key ?? "";
                            }
                            if (string.IsNullOrEmpty(rec.ConditionBand))
                            {
                                rec.ConditionBand = VariantClassifier.ClassifyConditionBand("", rec.Title);
                            }
                            soldRecords[rec.Id] = rec;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BotLog.Write($"Couldn't read sold_prices.json ({ex.Message}), starting fresh.");
            }
        }
    }

    public void Save()
    {
        lock (syncLock)
        {
            SaveUnlocked();
        }
    }

    private void SaveUnlocked()
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        DateTime cutoff = DateTime.Now.AddDays(-KeepDays);
        List<string> expired = soldRecords.Where(kv => kv.Value.SoldAt < cutoff).Select(kv => kv.Key).ToList();
        foreach (string id in expired)
        {
            soldRecords.Remove(id);
        }
        List<SoldRecord> keep = soldRecords.Values.ToList();
        string tmp = filePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(keep, JsonOptions));
        File.Move(tmp, filePath, overwrite: true);
    }

    // Observes a fresh page of Marktplaats listings for a scope (e.g. "cat:322" or "search:rtx 3070|322").
    // Listings that disappear while their numeric ID is STILL newer than the oldest non-bumped ID on the page
    // didn't scroll off page 1 — they were removed/sold.
    public List<SoldRecord> ObserveBatch(
        string scopeKey,
        IReadOnlyList<Listing> ads,
        Func<Listing, string>? resolveSearchKey = null,
        Func<string, bool>? wasAlertedCheck = null,
        DateTime? nowOverride = null,
        bool uncapped = false,
        Func<Listing, string, bool>? isEligibleForAlert = null)
    {
        List<SoldRecord> newlySold = new List<SoldRecord>();
        if (ads.Count < 3)
        {
            return newlySold;
        }

        DateTime now = nowOverride ?? DateTime.Now;
        HashSet<string> currentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long minNumericId = long.MaxValue;
        int nonBumpedNumericCount = 0;

        foreach (Listing ad in ads)
        {
            if (ad.IsBumped)
            {
                continue;
            }

            if (ad.Id.Length > 1 && ad.Id[0] == 'm' && long.TryParse(ad.Id.AsSpan(1), out long numId))
            {
                currentIds.Add(ad.Id);
                nonBumpedNumericCount++;
                if (numId < minNumericId)
                {
                    minNumericId = numId;
                }
            }
        }

        if (minNumericId == long.MaxValue || nonBumpedNumericCount < 3)
        {
            return newlySold;
        }

        bool changed = false;
        lock (syncLock)
        {
            // Prune stale idle windows (>2h without any tracked activity) so removed scopes don't leak memory
            DateTime windowStaleCutoff = now.AddHours(-2);
            List<string> staleScopes = activeWindows
                .Where(kv => !kv.Key.Equals(scopeKey, StringComparison.OrdinalIgnoreCase) &&
                             (kv.Value.Count == 0 || kv.Value.Values.All(t => t.LastSeen < windowStaleCutoff)))
                .Select(kv => kv.Key)
                .ToList();
            foreach (string staleKey in staleScopes)
            {
                activeWindows.Remove(staleKey);
            }

            if (!activeWindows.TryGetValue(scopeKey, out Dictionary<string, TrackedAd>? window))
            {
                window = new Dictionary<string, TrackedAd>(StringComparer.OrdinalIgnoreCase);
                activeWindows[scopeKey] = window;
            }

            List<string> toRemove = new List<string>();
            foreach (var kv in window)
            {
                TrackedAd tracked = kv.Value;
                if (currentIds.Contains(tracked.Id))
                {
                    continue;
                }

                double ageMinutes = (now - tracked.FirstSeen).TotalMinutes;
                if (ageMinutes > 60)
                {
                    toRemove.Add(kv.Key);
                    continue;
                }

                // Still above the page's bottom ID -> vanished instead of scrolling off!
                if (tracked.NumericId > minNumericId && ageMinutes >= 1)
                {
                    toRemove.Add(kv.Key);
                    if (tracked.Price >= 15 && !soldRecords.ContainsKey(tracked.Id))
                    {
                        int mins = Math.Max(1, (int)Math.Round(ageMinutes));
                        SoldRecord rec = new SoldRecord
                        {
                            Id = tracked.Id,
                            Title = tracked.Title,
                            SearchKey = tracked.SearchKey,
                            CategoryId = tracked.CategoryId,
                            Price = tracked.Price,
                            MinutesOnline = mins,
                            WasAlerted = wasAlertedCheck?.Invoke(tracked.Id) ?? false,
                            Uncapped = tracked.Uncapped,
                            EligibleForAlert = tracked.EligibleForAlert,
                            VariantKey = tracked.VariantKey,
                            ConditionBand = tracked.ConditionBand,
                            SoldAt = now
                        };
                        soldRecords[rec.Id] = rec;
                        newlySold.Add(rec);
                        changed = true;
                    }
                }
                else if (tracked.NumericId <= minNumericId)
                {
                    // Scrolled off the bottom of page 1 naturally
                    toRemove.Add(kv.Key);
                }
            }

            foreach (string id in toRemove)
            {
                window.Remove(id);
            }

            foreach (Listing ad in ads)
            {
                if (ad.IsBumped || ad.Price <= 0 || ad.Id.Length <= 1 || ad.Id[0] != 'm' || !long.TryParse(ad.Id.AsSpan(1), out long numId))
                {
                    continue;
                }

                // Skip ads known to be older than 60m so old deleted ads never look like <60m fast sales
                if (ad.PostedAt != DateTime.MinValue && (now - ad.PostedAt).TotalMinutes > 60)
                {
                    continue;
                }

                if (Filters.IsNotForSale(ad.Title))
                {
                    continue;
                }

                if (window.TryGetValue(ad.Id, out TrackedAd? existing))
                {
                    existing.LastSeen = now;
                    existing.Price = ad.Price;
                    if (uncapped)
                    {
                        existing.Uncapped = true;
                    }
                    if (isEligibleForAlert != null)
                    {
                        existing.EligibleForAlert = isEligibleForAlert(ad, existing.SearchKey);
                    }
                    existing.ConditionBand = VariantClassifier.ClassifyConditionBand(ad.Condition, ad.Title, ad.Description);
                    if (VariantClassifier.IsAmbiguousKey(existing.VariantKey) && !string.IsNullOrEmpty(ad.Description))
                    {
                        string exBase = existing.SearchKey.Contains('|')
                            ? existing.SearchKey.Substring(0, existing.SearchKey.IndexOf('|'))
                            : existing.SearchKey;
                        string newKey = VariantClassifier.Extract(ad.Title, exBase, ad.Description)?.Key ?? "";
                        if (!VariantClassifier.IsAmbiguousKey(newKey))
                        {
                            existing.VariantKey = newKey;
                        }
                    }
                }
                else
                {
                    string sKey = resolveSearchKey?.Invoke(ad) ?? "";
                    if (sKey != "")
                    {
                        string baseQ = sKey.Contains('|') ? sKey.Substring(0, sKey.IndexOf('|')) : sKey;
                        if (Filters.FindAccessoryWord(ad.Title, baseQ) != "")
                        {
                            continue;
                        }

                        window[ad.Id] = new TrackedAd
                        {
                            Id = ad.Id,
                            NumericId = numId,
                            Title = ad.Title,
                            SearchKey = sKey,
                            CategoryId = ad.CategoryId,
                            Price = ad.Price,
                            Uncapped = uncapped,
                            EligibleForAlert = isEligibleForAlert?.Invoke(ad, sKey) ?? false,
                            VariantKey = VariantClassifier.Extract(ad.Title, baseQ, ad.Description)?.Key ?? "",
                            ConditionBand = VariantClassifier.ClassifyConditionBand(ad.Condition, ad.Title, ad.Description),
                            FirstSeen = ad.PostedAt != DateTime.MinValue && (now - ad.PostedAt).TotalMinutes is >= 0 and <= 60
                                ? ad.PostedAt
                                : now,
                            LastSeen = now
                        };
                    }
                }
            }

            if (changed)
            {
                SaveUnlocked();
            }
        }

        foreach (SoldRecord rec in newlySold)
        {
            EventLog.Write("probably_sold", new
            {
                id = rec.Id,
                search = rec.SearchKey,
                category = rec.CategoryId,
                title = rec.Title,
                price = rec.Price,
                minutesOnline = rec.MinutesOnline,
                wasAlerted = rec.WasAlerted
            });
        }

        return newlySold;
    }

    public List<double> GetRecentSoldPrices(
        string searchKey,
        int subCategory = 0,
        int days = 30,
        bool uncappedOnly = false,
        string? variantKey = null,
        string? conditionBand = null)
    {
        string baseQuery = searchKey.Contains('|')
            ? searchKey.Substring(0, searchKey.IndexOf('|'))
            : searchKey;
        DateTime cutoff = DateTime.Now.AddDays(-days);

        lock (syncLock)
        {
            List<double> prices = new List<double>();
            foreach (SoldRecord rec in soldRecords.Values)
            {
                if (HardwareLot.IsLotKey(rec.VariantKey)) continue;
                if (rec.SoldAt < cutoff || rec.Price < 15)
                {
                    continue;
                }

                if (uncappedOnly && !rec.Uncapped)
                {
                    continue;
                }

                if (subCategory > 0 && rec.CategoryId != subCategory)
                {
                    continue;
                }

                bool match = rec.SearchKey.Equals(searchKey, StringComparison.OrdinalIgnoreCase) ||
                             rec.SearchKey.Equals(baseQuery, StringComparison.OrdinalIgnoreCase);
                if (!match)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(variantKey) &&
                    !rec.VariantKey.Equals(variantKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(conditionBand))
                {
                    string recBand = string.IsNullOrEmpty(rec.ConditionBand) ? VariantClassifier.ConditionUsed : rec.ConditionBand;
                    if (!recBand.Equals(conditionBand, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                prices.Add(rec.Price);
            }

            return prices;
        }
    }

    // Returns recent sold prices matching an exact (variantKey, conditionBand) across all searches,
    // along with the newest SoldAt timestamp for ProductCatalog & offline /price.
    public List<double> GetRecentSoldPricesByVariant(
        string variantKey,
        string conditionBand,
        out DateTime latestSoldAt,
        int days = 30,
        bool uncappedOnly = false)
    {
        latestSoldAt = DateTime.MinValue;
        List<double> prices = new List<double>();
        if (string.IsNullOrWhiteSpace(variantKey))
        {
            return prices;
        }

        string targetBand = string.IsNullOrWhiteSpace(conditionBand)
            ? VariantClassifier.ConditionUsed
            : conditionBand;
        DateTime cutoff = DateTime.Now.AddDays(-days);

        lock (syncLock)
        {
            foreach (SoldRecord rec in soldRecords.Values)
            {
                if (HardwareLot.IsLotKey(rec.VariantKey)) continue;
                if (rec.SoldAt < cutoff || rec.Price < 15)
                {
                    continue;
                }

                if (uncappedOnly && !rec.Uncapped)
                {
                    continue;
                }

                if (!rec.VariantKey.Equals(variantKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string recBand = string.IsNullOrEmpty(rec.ConditionBand) ? VariantClassifier.ConditionUsed : rec.ConditionBand;
                if (!recBand.Equals(targetBand, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                prices.Add(rec.Price);
                if (rec.SoldAt > latestSoldAt)
                {
                    latestSoldAt = rec.SoldAt;
                }
            }
        }

        return prices;
    }

    public List<SoldRecord> GetRecentFastSales(int days = 7, int maxMinutes = 60)
    {
        DateTime cutoff = DateTime.Now.AddDays(-days);
        lock (syncLock)
        {
            return soldRecords.Values
                .Where(r => r.SoldAt >= cutoff && r.MinutesOnline <= maxMinutes)
                .OrderBy(r => r.MinutesOnline)
                .ToList();
        }
    }

    // Returns only fast sales the bot actually SHOULD have alerted (title matched, <= max, no accessory/skip-word/DAGTOPPER)
    // so weekly missed-deals reports never get drowned by overpriced listings or accessories.
    public List<SoldRecord> GetMissedEligibleFastSales(int days = 7, int maxMinutes = 60)
    {
        DateTime cutoff = DateTime.Now.AddDays(-days);
        lock (syncLock)
        {
            return soldRecords.Values
                .Where(r => r.SoldAt >= cutoff && r.MinutesOnline <= maxMinutes && r.EligibleForAlert && !r.WasAlerted)
                .OrderBy(r => r.MinutesOnline)
                .ToList();
        }
    }

    // Returns a liquidity cue for alerts based on how quickly similar listings disappear ("Fast mover" vs "Slow mover").
    // When variantKey is supplied (or strictVariant is true), restricts stats strictly to the matching variant bucket
    // and returns empty for unknown/ambiguous strict variants.
    public string GetLiquidityNote(
        string searchKey,
        int categoryId,
        int historySampleCount,
        int days = 30,
        string? variantKey = null,
        bool strictVariant = false)
    {
        if (strictVariant && (string.IsNullOrEmpty(variantKey) || VariantClassifier.IsAmbiguousKey(variantKey)))
        {
            return "";
        }

        string baseQuery = searchKey.Contains('|')
            ? searchKey.Substring(0, searchKey.IndexOf('|'))
            : searchKey;
        DateTime cutoff = DateTime.Now.AddDays(-days);

        List<int> minutesCat = new List<int>();
        List<int> minutesUntyped = new List<int>();
        lock (syncLock)
        {
            foreach (SoldRecord rec in soldRecords.Values)
            {
                if (HardwareLot.IsLotKey(rec.VariantKey)) continue;
                if (rec.SoldAt < cutoff || rec.MinutesOnline <= 0 || rec.MinutesOnline > 60)
                {
                    continue;
                }

                string recBase = rec.SearchKey.Contains('|')
                    ? rec.SearchKey.Substring(0, rec.SearchKey.IndexOf('|'))
                    : rec.SearchKey;
                if (!rec.SearchKey.Equals(searchKey, StringComparison.OrdinalIgnoreCase) &&
                    !recBase.Equals(baseQuery, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(variantKey) &&
                    !rec.VariantKey.Equals(variantKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (categoryId > 0)
                {
                    if (rec.CategoryId == categoryId)
                    {
                        minutesCat.Add(rec.MinutesOnline);
                    }
                    else if (rec.CategoryId == 0)
                    {
                        minutesUntyped.Add(rec.MinutesOnline);
                    }
                }
                else
                {
                    minutesUntyped.Add(rec.MinutesOnline);
                }
            }
        }

        List<int> picked = categoryId > 0
            ? (minutesCat.Count >= 3 ? minutesCat : minutesCat.Concat(minutesUntyped).ToList())
            : minutesUntyped;
        if (picked.Count >= 3)
        {
            picked.Sort();
            int medianMin = picked[picked.Count / 2];
            if (medianMin <= 35)
            {
                return $"🔥 Fast mover (median {medianMin}m to sell, {picked.Count} tracked)";
            }

            return $"⚡ Active demand (median {medianMin}m to sell, {picked.Count} tracked)";
        }

        if (picked.Count == 0 && historySampleCount >= 12)
        {
            return $"🐢 Slow mover (0 fast sales in {historySampleCount} tracked — room to lowball)";
        }

        return "";
    }
}
