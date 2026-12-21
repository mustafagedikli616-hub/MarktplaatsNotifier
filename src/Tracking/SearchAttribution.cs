using System.Text.Json;

namespace MarktplaatsNotifier;

public sealed class ListingAttributionRecord
{
    public string UserKey { get; set; } = "";
    public string Source { get; set; } = "Marktplaats";
    public string ListingId { get; set; } = "";
    public string DiscoveryRuleKey { get; set; } = "";
    public List<string> MatchingRuleKeys { get; set; } = new List<string>();
    public string WinningAlertRuleKey { get; set; } = "";
    public string ConfigVersion { get; set; } = "";

    public int FirstAlertCount { get; set; }
    public int PriceDropAlertCount { get; set; }
    public int RetryAlertCount { get; set; }

    public int? LinkedPurchaseItemId { get; set; }
    public double RealisedProfitEuros { get; set; }
    public bool SaleBooked { get; set; }

    public DateTime FirstSeenUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed record RuleAttributionSummary(
    string RuleKey,
    int DiscoveredCount,
    int MatchedCount,
    int FirstAlerts,
    int PriceDrops,
    int Retries,
    int PurchasesCount,
    double RealisedProfitEuros,
    bool IsRecentlyAdded,
    bool HasNoSendsAndOld);

// Clean per-(user, source, listingId) search attribution (#36):
// keeps discovery rule, matching rules, winning alert rule, and purchase link strictly separate;
// separates first alerts, price drops, and retries; counts realised profit once per purchase;
// never books probably_sold as a sale; and separates recently added rules from older silent rules.
public class SearchAttributionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = false };
    private const int MaxRecords = 10000;

    private readonly string filePath;
    private readonly object syncLock = new object();
    private readonly Dictionary<string, ListingAttributionRecord> records =
        new Dictionary<string, ListingAttributionRecord>(StringComparer.OrdinalIgnoreCase);
    private bool dirty;
    private DateTime lastSaveUtc = DateTime.UtcNow;

    public SearchAttributionStore(string? dataDir = null)
    {
        string dir = dataDir ?? AppFiles.DataDirectory;
        filePath = Path.Combine(dir, "attribution.json");
    }

    private static string CompositeKey(string userKey, string source, string listingId) =>
        $"{(userKey ?? "").Trim()}|{(source ?? "Marktplaats").Trim()}|{(listingId ?? "").Trim()}";

    public void Load()
    {
        lock (syncLock)
        {
            records.Clear();
            dirty = false;
            if (!File.Exists(filePath)) return;
            try
            {
                List<ListingAttributionRecord>? loaded = JsonSerializer.Deserialize<List<ListingAttributionRecord>>(File.ReadAllText(filePath));
                if (loaded != null)
                {
                    foreach (ListingAttributionRecord r in loaded)
                    {
                        if (!string.IsNullOrWhiteSpace(r.ListingId))
                        {
                            records[CompositeKey(r.UserKey, r.Source, r.ListingId)] = r;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BotLog.Write($"Couldn't read attribution.json ({ex.Message}), starting empty.");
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
        bool need;
        lock (syncLock)
        {
            need = dirty && DateTime.UtcNow - lastSaveUtc >= TimeSpan.FromMinutes(5);
        }
        if (need) Save();
    }

    private void SaveUnlocked()
    {
        if (records.Count > MaxRecords)
        {
            int remove = records.Count - MaxRecords;
            foreach (string oldKey in records.OrderBy(kv => kv.Value.LastUpdatedUtc).Take(remove).Select(kv => kv.Key).ToList())
            {
                records.Remove(oldKey);
            }
        }
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = filePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(records.Values.ToList(), JsonOptions));
        File.Move(tmp, filePath, overwrite: true);
        dirty = false;
        lastSaveUtc = DateTime.UtcNow;
    }

    private ListingAttributionRecord GetOrCreateUnlocked(string userKey, string source, string listingId, DateTime utcNow)
    {
        string key = CompositeKey(userKey, source, listingId);
        if (!records.TryGetValue(key, out ListingAttributionRecord? rec))
        {
            rec = new ListingAttributionRecord
            {
                UserKey = userKey ?? "",
                Source = string.IsNullOrWhiteSpace(source) ? "Marktplaats" : source,
                ListingId = listingId ?? "",
                FirstSeenUtc = utcNow,
                LastUpdatedUtc = utcNow
            };
            records[key] = rec;
        }
        return rec;
    }

    private static void AddUnique(List<string> list, string? ruleKey)
    {
        if (string.IsNullOrWhiteSpace(ruleKey)) return;
        if (!list.Contains(ruleKey, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(ruleKey);
        }
    }

    public void RecordDiscovery(
        string userKey,
        string source,
        string listingId,
        string discoveryRuleKey,
        IEnumerable<string>? matchingRuleKeys = null,
        string configVersion = "",
        DateTime? utcNowOverride = null)
    {
        if (string.IsNullOrWhiteSpace(listingId)) return;
        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (syncLock)
        {
            ListingAttributionRecord rec = GetOrCreateUnlocked(userKey, source, listingId, utcNow);
            if (string.IsNullOrEmpty(rec.DiscoveryRuleKey) && !string.IsNullOrWhiteSpace(discoveryRuleKey))
            {
                rec.DiscoveryRuleKey = discoveryRuleKey;
            }
            AddUnique(rec.MatchingRuleKeys, discoveryRuleKey);
            if (matchingRuleKeys != null)
            {
                foreach (string mk in matchingRuleKeys) AddUnique(rec.MatchingRuleKeys, mk);
            }
            if (!string.IsNullOrEmpty(configVersion) && string.IsNullOrEmpty(rec.ConfigVersion))
            {
                rec.ConfigVersion = configVersion;
            }
            rec.LastUpdatedUtc = utcNow;
            dirty = true;
        }
    }

    public void RecordAlertSent(
        string userKey,
        string source,
        string listingId,
        string winningRuleKey,
        IEnumerable<string>? matchingRuleKeys = null,
        string forcedAlert = "",
        bool isRetry = false,
        string configVersion = "",
        DateTime? utcNowOverride = null)
    {
        if (string.IsNullOrWhiteSpace(listingId)) return;
        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (syncLock)
        {
            ListingAttributionRecord rec = GetOrCreateUnlocked(userKey, source, listingId, utcNow);
            AddUnique(rec.MatchingRuleKeys, winningRuleKey);
            if (matchingRuleKeys != null)
            {
                foreach (string mk in matchingRuleKeys) AddUnique(rec.MatchingRuleKeys, mk);
            }
            if (!string.IsNullOrEmpty(configVersion))
            {
                rec.ConfigVersion = configVersion;
            }

            if (isRetry)
            {
                rec.RetryAlertCount++;
                if (string.IsNullOrEmpty(rec.WinningAlertRuleKey))
                {
                    rec.WinningAlertRuleKey = winningRuleKey ?? "";
                }
            }
            else if (forcedAlert.Equals("PRICE DROP", StringComparison.OrdinalIgnoreCase))
            {
                rec.PriceDropAlertCount++;
                if (string.IsNullOrEmpty(rec.WinningAlertRuleKey))
                {
                    rec.WinningAlertRuleKey = winningRuleKey ?? "";
                }
            }
            else
            {
                // First alert is counted at most once per (user, source, listingId).
                if (rec.FirstAlertCount == 0)
                {
                    rec.FirstAlertCount = 1;
                    rec.WinningAlertRuleKey = winningRuleKey ?? "";
                }
            }
            rec.LastUpdatedUtc = utcNow;
            dirty = true;
        }
    }

    // Links a realised inventory purchase & sale profit to the winning alert rule ONCE (never double-counted across matching rules).
    public void LinkPurchaseAndProfit(string userKey, string source, string listingId, int purchaseItemId, double realisedProfitEuros, bool isRealisedSale)
    {
        if (string.IsNullOrWhiteSpace(listingId)) return;
        lock (syncLock)
        {
            ListingAttributionRecord rec = GetOrCreateUnlocked(userKey, source, listingId, DateTime.UtcNow);
            rec.LinkedPurchaseItemId = purchaseItemId;
            if (isRealisedSale)
            {
                rec.RealisedProfitEuros = Math.Round(realisedProfitEuros, 2);
                rec.SaleBooked = true;
            }
            rec.LastUpdatedUtc = DateTime.UtcNow;
            dirty = true;
        }
    }

    // Explicitly ignores probably_sold events so market disappearances never book a sale or profit (#36).
    public void ObserveProbablySold(string userKey, string source, string listingId)
    {
        // Intentionally does NOT set SaleBooked or RealisedProfitEuros.
    }

    public ListingAttributionRecord? Get(string userKey, string source, string listingId)
    {
        lock (syncLock)
        {
            return records.TryGetValue(CompositeKey(userKey, source, listingId), out ListingAttributionRecord? r) ? r : null;
        }
    }

    public List<RuleAttributionSummary> BuildRuleReport(
        IReadOnlyList<SearchRule> activeRules,
        IReadOnlyDictionary<string, DateTime>? ruleFirstTrackedUtc = null,
        InventoryLedger? ledger = null,
        int recentRuleDays = 7,
        DateTime? utcNowOverride = null)
    {
        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        List<ListingAttributionRecord> snapshot;
        lock (syncLock)
        {
            snapshot = records.Values.ToList();
        }

        // Pull realised profits from ledger items linked to listings/rules (count each purchase ONCE!)
        Dictionary<string, (int Purchases, double Profit)> profitByRule = new(StringComparer.OrdinalIgnoreCase);
        HashSet<int> countedPurchases = new HashSet<int>();

        foreach (ListingAttributionRecord r in snapshot)
        {
            if (r.SaleBooked && r.LinkedPurchaseItemId.HasValue && countedPurchases.Add(r.LinkedPurchaseItemId.Value))
            {
                string ownerRule = !string.IsNullOrEmpty(r.WinningAlertRuleKey) ? r.WinningAlertRuleKey : r.DiscoveryRuleKey;
                if (ownerRule != "")
                {
                    var cur = profitByRule.GetValueOrDefault(ownerRule);
                    profitByRule[ownerRule] = (cur.Purchases + 1, Math.Round(cur.Profit + r.RealisedProfitEuros, 2));
                }
            }
        }

        if (ledger != null)
        {
            foreach (InventoryItem item in ledger.GetAllItems())
            {
                if (item.Status != InventoryStatus.Sold || countedPurchases.Contains(item.Id)) continue;
                string ownerRule = item.RuleKey;
                if (string.IsNullOrEmpty(ownerRule) && !string.IsNullOrEmpty(item.ListingId))
                {
                    ListingAttributionRecord? attr = snapshot.FirstOrDefault(r =>
                        r.ListingId.Equals(item.ListingId, StringComparison.OrdinalIgnoreCase));
                    ownerRule = attr != null && !string.IsNullOrEmpty(attr.WinningAlertRuleKey)
                        ? attr.WinningAlertRuleKey
                        : (attr?.DiscoveryRuleKey ?? "");
                }
                if (ownerRule != "" && countedPurchases.Add(item.Id))
                {
                    var cur = profitByRule.GetValueOrDefault(ownerRule);
                    profitByRule[ownerRule] = (cur.Purchases + 1, Math.Round(cur.Profit + item.RealisedProfit, 2));
                }
            }
        }

        List<RuleAttributionSummary> report = new List<RuleAttributionSummary>();
        foreach (SearchRule rule in activeRules)
        {
            int discovered = snapshot.Count(r => r.DiscoveryRuleKey.Equals(rule.Key, StringComparison.OrdinalIgnoreCase));
            int matched = snapshot.Count(r => r.MatchingRuleKeys.Contains(rule.Key, StringComparer.OrdinalIgnoreCase));
            int firstAlerts = snapshot.Where(r => r.WinningAlertRuleKey.Equals(rule.Key, StringComparison.OrdinalIgnoreCase)).Sum(r => r.FirstAlertCount);
            int priceDrops = snapshot.Where(r => r.WinningAlertRuleKey.Equals(rule.Key, StringComparison.OrdinalIgnoreCase)).Sum(r => r.PriceDropAlertCount);
            int retries = snapshot.Where(r => r.WinningAlertRuleKey.Equals(rule.Key, StringComparison.OrdinalIgnoreCase)).Sum(r => r.RetryAlertCount);
            var (purchases, profit) = profitByRule.GetValueOrDefault(rule.Key);

            bool isRecent = true;
            if (ruleFirstTrackedUtc != null && ruleFirstTrackedUtc.TryGetValue(rule.Key, out DateTime firstTracked) && firstTracked != DateTime.MinValue)
            {
                isRecent = (utcNow - firstTracked).TotalDays < recentRuleDays;
            }

            report.Add(new RuleAttributionSummary(
                RuleKey: rule.Key,
                DiscoveredCount: discovered,
                MatchedCount: matched,
                FirstAlerts: firstAlerts,
                PriceDrops: priceDrops,
                Retries: retries,
                PurchasesCount: purchases,
                RealisedProfitEuros: profit,
                IsRecentlyAdded: isRecent,
                HasNoSendsAndOld: !isRecent && firstAlerts == 0));
        }

        return report;
    }
}
