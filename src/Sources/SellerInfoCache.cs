namespace MarktplaatsNotifier;

public sealed record CachedSellerProfile(
    int SellerYears,
    double SellerRating,
    int SellerReviewCount,
    string SellerType,
    bool SellerVerified,
    bool SellerVerificationKnown,
    DateTime CachedAtUtc);

// Caches Marktplaats seller profile data (active years, rating, review count, account type, verification)
// per seller for 24 hours so repeated listings from the same seller do not burn detail-page requests.
public class SellerInfoCache
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(24);
    private const int MaxEntries = 5000;

    private readonly object syncLock = new object();
    private readonly Dictionary<string, CachedSellerProfile> cache =
        new Dictionary<string, CachedSellerProfile>(StringComparer.OrdinalIgnoreCase);

    public int Count
    {
        get { lock (syncLock) { return cache.Count; } }
    }

    private static string NormalizeSellerKey(string sellerName)
    {
        string clean = (sellerName ?? "").Trim();
        if (clean.Length < 2 ||
            clean.Equals("Onbekend", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("Marktplaats", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        return clean.ToLowerInvariant();
    }

    public bool TryApply(Listing ad, DateTime? utcNowOverride = null)
    {
        string key = NormalizeSellerKey(ad.SellerName);
        if (key == "")
        {
            return false;
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        CachedSellerProfile? profile;
        lock (syncLock)
        {
            if (!cache.TryGetValue(key, out profile))
            {
                return false;
            }

            if (utcNow - profile.CachedAtUtc > DefaultTtl)
            {
                cache.Remove(key);
                return false;
            }
        }

        if (ad.SellerYears < 0 && profile.SellerYears >= 0)
        {
            ad.SellerYears = profile.SellerYears;
        }
        if (ad.SellerRating < 0 && profile.SellerRating >= 0)
        {
            ad.SellerRating = profile.SellerRating;
        }
        if (ad.SellerReviewCount < 0 && profile.SellerReviewCount >= 0)
        {
            ad.SellerReviewCount = profile.SellerReviewCount;
        }
        if (ad.SellerType == "" && profile.SellerType != "")
        {
            ad.SellerType = profile.SellerType;
        }
        if (!ad.SellerVerificationKnown && profile.SellerVerificationKnown)
        {
            ad.SellerVerified = profile.SellerVerified;
        }

        ad.SellerProfileCached = true;
        return true;
    }

    public void Store(Listing ad, DateTime? utcNowOverride = null)
    {
        string key = NormalizeSellerKey(ad.SellerName);
        if (key == "")
        {
            return;
        }

        // Only cache when we actually obtained profile details (not empty placeholders)
        bool hasUsefulInfo = ad.SellerYears >= 0 ||
                             ad.SellerReviewCount >= 0 ||
                             ad.SellerRating >= 0 ||
                             ad.SellerType != "" ||
                             ad.SellerVerificationKnown;
        if (!hasUsefulInfo)
        {
            return;
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (syncLock)
        {
            if (cache.Count >= MaxEntries)
            {
                DateTime cutoff = utcNow - DefaultTtl;
                List<string> expired = cache.Where(kv => kv.Value.CachedAtUtc < cutoff).Select(kv => kv.Key).ToList();
                foreach (string k in expired)
                {
                    cache.Remove(k);
                }

                if (cache.Count >= MaxEntries)
                {
                    foreach (string k in cache.OrderBy(kv => kv.Value.CachedAtUtc).Take(MaxEntries / 4).Select(kv => kv.Key).ToList())
                    {
                        cache.Remove(k);
                    }
                }
            }

            // Merge with existing fresh entry so partial updates don't wipe known review/years fields
            if (cache.TryGetValue(key, out CachedSellerProfile? existing) && utcNow - existing.CachedAtUtc <= DefaultTtl)
            {
                cache[key] = new CachedSellerProfile(
                    SellerYears: ad.SellerYears >= 0 ? ad.SellerYears : existing.SellerYears,
                    SellerRating: ad.SellerRating >= 0 ? ad.SellerRating : existing.SellerRating,
                    SellerReviewCount: ad.SellerReviewCount >= 0 ? ad.SellerReviewCount : existing.SellerReviewCount,
                    SellerType: ad.SellerType != "" ? ad.SellerType : existing.SellerType,
                    SellerVerified: ad.SellerVerificationKnown ? ad.SellerVerified : existing.SellerVerified,
                    SellerVerificationKnown: ad.SellerVerificationKnown || existing.SellerVerificationKnown,
                    CachedAtUtc: utcNow);
            }
            else
            {
                cache[key] = new CachedSellerProfile(
                    SellerYears: ad.SellerYears,
                    SellerRating: ad.SellerRating,
                    SellerReviewCount: ad.SellerReviewCount,
                    SellerType: ad.SellerType,
                    SellerVerified: ad.SellerVerified,
                    SellerVerificationKnown: ad.SellerVerificationKnown,
                    CachedAtUtc: utcNow);
            }
        }
    }

    // Marktplaats search API already returns descriptions up to ~250 chars; truncated snippets end in "..." or "…".
    public static bool DescriptionLooksTruncated(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return true;
        }

        string trimmed = description.TrimEnd();
        return trimmed.EndsWith("...", StringComparison.Ordinal) ||
               trimmed.EndsWith('…') ||
               trimmed.Length >= 245;
    }

    // Decides whether a Marktplaats listing that ALREADY passed all cheap filters actually needs a detail-page fetch.
    // Skips detail requests when seller info is cached (<24h), price is already fixed (>0), description is complete,
    // and no speculative bonus or missing car metadata requires scraping the full listing HTML.
    public static bool NeedsDetailFetch(Listing ad, SearchRule rule, bool sellerCached, bool isSpeculativeBonusCheck)
    {
        if (ad.PageDetailsLoaded || !ad.Source.Equals("Marktplaats", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (isSpeculativeBonusCheck)
        {
            return true;
        }

        // Bieden / MIN_BID listings need the page to read current bids or MIN_BID priceCents
        if (ad.Price <= 0 && ad.PriceType != "FREE")
        {
            return true;
        }

        // Cars missing plate or core attributes benefit from full page details
        if ((rule.IsCarRule || ad.CategoryId == 91) &&
            (ad.LicensePlate == "" || ad.CarYear <= 0 || ad.CarMileageKm < 0))
        {
            return true;
        }

        // Truncated description may hide skip words or fault details (especially on defect rules)
        if (DescriptionLooksTruncated(ad.Description) && (rule.Defect || rule.SkipWords.Length > 0))
        {
            return true;
        }

        // If seller profile is NOT cached yet, fetch once and cache for 24 hours
        return !sellerCached;
    }
}
