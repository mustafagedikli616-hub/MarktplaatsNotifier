using System.Text.Json;

namespace MarktplaatsNotifier;

public sealed class ListingLifecycleRecord
{
    public string ListingId { get; set; } = "";
    public string Source { get; set; } = "Marktplaats";
    public int CategoryId { get; set; }

    public DateTime FirstDiscoveredUtc { get; set; } = DateTime.MinValue;
    public string DiscoveryRuleKey { get; set; } = "";
    public string DiscoveryRoute { get; set; } = "";
    public double DiscoveryPrice { get; set; }
    public string DiscoveryConfigVersion { get; set; } = "";

    public DateTime FirstSkippedUtc { get; set; } = DateTime.MinValue;
    public string FirstSkipRuleKey { get; set; } = "";
    public string FirstSkipReason { get; set; } = "";
    public double FirstSkipPrice { get; set; }
    public string FirstSkipRoute { get; set; } = "";
    public string FirstSkipConfigVersion { get; set; } = "";

    public DateTime FirstEligibleMatchUtc { get; set; } = DateTime.MinValue;
    public string FirstEligibleRuleKey { get; set; } = "";
    public double FirstEligiblePrice { get; set; }
    public string FirstEligibleRoute { get; set; } = "";
    public string FirstEligibleConfigVersion { get; set; } = "";

    public DateTime SentUtc { get; set; } = DateTime.MinValue;
    public string SentRuleKey { get; set; } = "";
    public double SentPrice { get; set; }
    public string SentRoute { get; set; } = "";
    public string SentConfigVersion { get; set; } = "";
    public string CrossCategoryAlternateRule { get; set; } = "";

    public List<string> MatchedRuleKeys { get; set; } = new List<string>();
    public int SendCount { get; set; }
    public int PriceDropSendCount { get; set; }
    public int RetrySendCount { get; set; }

    public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;

    public bool HadPriorSkipBeforeSend =>
        FirstSkippedUtc != DateTime.MinValue &&
        (SentUtc == DateTime.MinValue || FirstSkippedUtc <= SentUtc);

    public double? SkipToSendMinutes =>
        FirstSkippedUtc != DateTime.MinValue && SentUtc != DateTime.MinValue && SentUtc >= FirstSkippedUtc
            ? Math.Round((SentUtc - FirstSkippedUtc).TotalMinutes, 1)
            : null;

    public double? DiscoveryToSendMinutes =>
        FirstDiscoveredUtc != DateTime.MinValue && SentUtc != DateTime.MinValue && SentUtc >= FirstDiscoveredUtc
            ? Math.Round((SentUtc - FirstDiscoveredUtc).TotalMinutes, 1)
            : null;
}

// Tracks per-user, per-listing lifecycle milestones (#28 & #36):
// first discovery, first skip, first eligible match, and successful send with rule, price, route,
// rejection reason, and configuration version so delays after rejection are cleanly separated from feed misses.
public class ListingLifecycleTracker
{
    public static readonly TimeSpan RetentionWindow = TimeSpan.FromHours(72);
    public const int MaxEntries = 8000;

    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = false };

    private readonly string filePath;
    private readonly object syncLock = new object();
    private readonly Dictionary<string, ListingLifecycleRecord> records =
        new Dictionary<string, ListingLifecycleRecord>(StringComparer.OrdinalIgnoreCase);
    private DateTime lastSaveUtc = DateTime.UtcNow;
    private bool dirty;

    public ListingLifecycleTracker(string? dataDir = null)
    {
        string dir = dataDir ?? AppFiles.DataDirectory;
        filePath = Path.Combine(dir, "lifecycle.json");
    }

    public int Count
    {
        get { lock (syncLock) { return records.Count; } }
    }

    public void Load()
    {
        lock (syncLock)
        {
            records.Clear();
            dirty = false;
            if (!File.Exists(filePath))
            {
                return;
            }

            try
            {
                List<ListingLifecycleRecord>? loaded = JsonSerializer.Deserialize<List<ListingLifecycleRecord>>(File.ReadAllText(filePath));
                if (loaded != null)
                {
                    DateTime cutoff = DateTime.UtcNow - RetentionWindow;
                    foreach (ListingLifecycleRecord rec in loaded)
                    {
                        if (!string.IsNullOrWhiteSpace(rec.ListingId) && rec.LastUpdatedUtc >= cutoff)
                        {
                            records[rec.ListingId] = rec;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BotLog.Write($"Couldn't read lifecycle.json ({ex.Message}), starting fresh.");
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

    public void SaveIfNeeded()
    {
        bool shouldSave;
        lock (syncLock)
        {
            shouldSave = dirty && DateTime.UtcNow - lastSaveUtc >= TimeSpan.FromMinutes(5);
        }
        if (shouldSave)
        {
            Save();
        }
    }

    private void SaveUnlocked()
    {
        PruneUnlocked(DateTime.UtcNow);
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        string tempPath = filePath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(records.Values.ToList(), JsonOptions));
        File.Move(tempPath, filePath, overwrite: true);
        lastSaveUtc = DateTime.UtcNow;
        dirty = false;
    }

    private void PruneUnlocked(DateTime utcNow)
    {
        DateTime cutoff = utcNow - RetentionWindow;
        List<string>? expired = null;
        foreach (var kv in records)
        {
            if (kv.Value.LastUpdatedUtc < cutoff)
            {
                expired ??= new List<string>();
                expired.Add(kv.Key);
            }
        }
        if (expired != null)
        {
            foreach (string key in expired)
            {
                records.Remove(key);
            }
        }

        if (records.Count > MaxEntries)
        {
            int removeCount = records.Count - MaxEntries;
            foreach (string oldestKey in records.OrderBy(kv => kv.Value.LastUpdatedUtc).Take(removeCount).Select(kv => kv.Key).ToList())
            {
                records.Remove(oldestKey);
            }
        }
    }

    private ListingLifecycleRecord GetOrCreateUnlocked(Listing ad, DateTime utcNow)
    {
        if (!records.TryGetValue(ad.Id, out ListingLifecycleRecord? rec))
        {
            rec = new ListingLifecycleRecord
            {
                ListingId = ad.Id,
                Source = ad.Source,
                CategoryId = ad.CategoryId,
                LastUpdatedUtc = utcNow
            };
            records[ad.Id] = rec;
        }
        else if (rec.CategoryId == 0 && ad.CategoryId > 0)
        {
            rec.CategoryId = ad.CategoryId;
        }
        return rec;
    }

    private static void AddRuleUnique(List<string> list, string? ruleKey)
    {
        if (string.IsNullOrWhiteSpace(ruleKey)) return;
        if (!list.Contains(ruleKey, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(ruleKey);
        }
    }

    public ListingLifecycleRecord RecordDiscovery(
        Listing ad,
        string ruleKey,
        string route,
        string configVersion,
        IEnumerable<string>? matchedRuleKeys = null,
        DateTime? utcNowOverride = null)
    {
        if (string.IsNullOrWhiteSpace(ad.Id))
        {
            return new ListingLifecycleRecord();
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (syncLock)
        {
            ListingLifecycleRecord rec = GetOrCreateUnlocked(ad, utcNow);
            if (rec.FirstDiscoveredUtc == DateTime.MinValue)
            {
                rec.FirstDiscoveredUtc = utcNow;
                rec.DiscoveryRuleKey = ruleKey ?? "";
                rec.DiscoveryRoute = route ?? "";
                rec.DiscoveryPrice = ad.Price;
                rec.DiscoveryConfigVersion = configVersion ?? "";
            }
            AddRuleUnique(rec.MatchedRuleKeys, ruleKey);
            if (matchedRuleKeys != null)
            {
                foreach (string mk in matchedRuleKeys)
                {
                    AddRuleUnique(rec.MatchedRuleKeys, mk);
                }
            }
            rec.LastUpdatedUtc = utcNow;
            dirty = true;
            return CloneRecord(rec);
        }
    }

    public ListingLifecycleRecord RecordSkip(
        Listing ad,
        string ruleKey,
        string route,
        string reason,
        string configVersion,
        DateTime? utcNowOverride = null)
    {
        if (string.IsNullOrWhiteSpace(ad.Id))
        {
            return new ListingLifecycleRecord();
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (syncLock)
        {
            ListingLifecycleRecord rec = GetOrCreateUnlocked(ad, utcNow);
            if (rec.FirstDiscoveredUtc == DateTime.MinValue)
            {
                rec.FirstDiscoveredUtc = utcNow;
                rec.DiscoveryRuleKey = ruleKey ?? "";
                rec.DiscoveryRoute = route ?? "";
                rec.DiscoveryPrice = ad.Price;
                rec.DiscoveryConfigVersion = configVersion ?? "";
            }
            if (rec.FirstSkippedUtc == DateTime.MinValue)
            {
                rec.FirstSkippedUtc = utcNow;
                rec.FirstSkipRuleKey = ruleKey ?? "";
                rec.FirstSkipReason = reason ?? "";
                rec.FirstSkipPrice = ad.Price;
                rec.FirstSkipRoute = route ?? "";
                rec.FirstSkipConfigVersion = configVersion ?? "";
            }
            AddRuleUnique(rec.MatchedRuleKeys, ruleKey);
            rec.LastUpdatedUtc = utcNow;
            dirty = true;
            return CloneRecord(rec);
        }
    }

    public ListingLifecycleRecord RecordEligibleMatch(
        Listing ad,
        string ruleKey,
        string route,
        string configVersion,
        IEnumerable<string>? matchedRuleKeys = null,
        DateTime? utcNowOverride = null)
    {
        if (string.IsNullOrWhiteSpace(ad.Id))
        {
            return new ListingLifecycleRecord();
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (syncLock)
        {
            ListingLifecycleRecord rec = GetOrCreateUnlocked(ad, utcNow);
            if (rec.FirstDiscoveredUtc == DateTime.MinValue)
            {
                rec.FirstDiscoveredUtc = utcNow;
                rec.DiscoveryRuleKey = ruleKey ?? "";
                rec.DiscoveryRoute = route ?? "";
                rec.DiscoveryPrice = ad.Price;
                rec.DiscoveryConfigVersion = configVersion ?? "";
            }
            if (rec.FirstEligibleMatchUtc == DateTime.MinValue)
            {
                rec.FirstEligibleMatchUtc = utcNow;
                rec.FirstEligibleRuleKey = ruleKey ?? "";
                rec.FirstEligiblePrice = ad.Price;
                rec.FirstEligibleRoute = route ?? "";
                rec.FirstEligibleConfigVersion = configVersion ?? "";
            }
            AddRuleUnique(rec.MatchedRuleKeys, ruleKey);
            if (matchedRuleKeys != null)
            {
                foreach (string mk in matchedRuleKeys)
                {
                    AddRuleUnique(rec.MatchedRuleKeys, mk);
                }
            }
            rec.LastUpdatedUtc = utcNow;
            dirty = true;
            return CloneRecord(rec);
        }
    }

    public ListingLifecycleRecord RecordSent(
        Listing ad,
        string ruleKey,
        string route,
        string configVersion,
        string forcedAlert = "",
        bool isRetry = false,
        DateTime? utcNowOverride = null)
    {
        if (string.IsNullOrWhiteSpace(ad.Id))
        {
            return new ListingLifecycleRecord();
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (syncLock)
        {
            ListingLifecycleRecord rec = GetOrCreateUnlocked(ad, utcNow);
            if (rec.FirstDiscoveredUtc == DateTime.MinValue)
            {
                rec.FirstDiscoveredUtc = utcNow;
                rec.DiscoveryRuleKey = ruleKey ?? "";
                rec.DiscoveryRoute = route ?? "";
                rec.DiscoveryPrice = ad.Price;
                rec.DiscoveryConfigVersion = configVersion ?? "";
            }
            if (rec.FirstEligibleMatchUtc == DateTime.MinValue)
            {
                rec.FirstEligibleMatchUtc = utcNow;
                rec.FirstEligibleRuleKey = ruleKey ?? "";
                rec.FirstEligiblePrice = ad.Price;
                rec.FirstEligibleRoute = route ?? "";
                rec.FirstEligibleConfigVersion = configVersion ?? "";
            }
            if (rec.SentUtc == DateTime.MinValue)
            {
                rec.SentUtc = utcNow;
                rec.SentRuleKey = ruleKey ?? "";
                rec.SentPrice = ad.Price;
                rec.SentRoute = route ?? "";
                rec.SentConfigVersion = configVersion ?? "";
            }
            if (!string.IsNullOrEmpty(ad.CrossCategoryAlternateRule))
            {
                rec.CrossCategoryAlternateRule = ad.CrossCategoryAlternateRule;
            }
            AddRuleUnique(rec.MatchedRuleKeys, ruleKey);
            foreach (string mk in ad.MatchedRuleKeys)
            {
                AddRuleUnique(rec.MatchedRuleKeys, mk);
            }
            rec.SendCount++;
            if (forcedAlert.Equals("PRICE DROP", StringComparison.OrdinalIgnoreCase))
            {
                rec.PriceDropSendCount++;
            }
            if (isRetry)
            {
                rec.RetrySendCount++;
            }
            rec.LastUpdatedUtc = utcNow;
            dirty = true;
            return CloneRecord(rec);
        }
    }

    public ListingLifecycleRecord? Get(string listingId)
    {
        if (string.IsNullOrWhiteSpace(listingId)) return null;
        lock (syncLock)
        {
            return records.TryGetValue(listingId, out ListingLifecycleRecord? rec) ? CloneRecord(rec) : null;
        }
    }

    private static ListingLifecycleRecord CloneRecord(ListingLifecycleRecord rec)
    {
        return new ListingLifecycleRecord
        {
            ListingId = rec.ListingId,
            Source = rec.Source,
            CategoryId = rec.CategoryId,
            FirstDiscoveredUtc = rec.FirstDiscoveredUtc,
            DiscoveryRuleKey = rec.DiscoveryRuleKey,
            DiscoveryRoute = rec.DiscoveryRoute,
            DiscoveryPrice = rec.DiscoveryPrice,
            DiscoveryConfigVersion = rec.DiscoveryConfigVersion,
            FirstSkippedUtc = rec.FirstSkippedUtc,
            FirstSkipRuleKey = rec.FirstSkipRuleKey,
            FirstSkipReason = rec.FirstSkipReason,
            FirstSkipPrice = rec.FirstSkipPrice,
            FirstSkipRoute = rec.FirstSkipRoute,
            FirstSkipConfigVersion = rec.FirstSkipConfigVersion,
            FirstEligibleMatchUtc = rec.FirstEligibleMatchUtc,
            FirstEligibleRuleKey = rec.FirstEligibleRuleKey,
            FirstEligiblePrice = rec.FirstEligiblePrice,
            FirstEligibleRoute = rec.FirstEligibleRoute,
            FirstEligibleConfigVersion = rec.FirstEligibleConfigVersion,
            SentUtc = rec.SentUtc,
            SentRuleKey = rec.SentRuleKey,
            SentPrice = rec.SentPrice,
            SentRoute = rec.SentRoute,
            SentConfigVersion = rec.SentConfigVersion,
            CrossCategoryAlternateRule = rec.CrossCategoryAlternateRule,
            MatchedRuleKeys = new List<string>(rec.MatchedRuleKeys),
            SendCount = rec.SendCount,
            PriceDropSendCount = rec.PriceDropSendCount,
            RetrySendCount = rec.RetrySendCount,
            LastUpdatedUtc = rec.LastUpdatedUtc
        };
    }
}
