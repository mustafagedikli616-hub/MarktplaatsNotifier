using System.Text.Json;

namespace MarktplaatsNotifier;

public class AutoPriceEntry
{
    public int EffectiveMaxPrice { get; set; }
    public int BaseMaxPrice { get; set; }
    public double MedianPrice { get; set; }
    public int SampleCount { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

// Stores auto-tuned max prices separately in auto_prices.json so searches.txt stays completely owned by the user.
public class AutoPriceStore
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true };

    private readonly string filePath;
    private readonly object syncLock = new object();
    private Dictionary<string, AutoPriceEntry> overrides =
        new Dictionary<string, AutoPriceEntry>(StringComparer.OrdinalIgnoreCase);

    public AutoPriceStore(string? dataDir = null)
    {
        string dir = dataDir ?? AppFiles.DataDirectory;
        filePath = Path.Combine(dir, "auto_prices.json");
    }

    public void Load()
    {
        lock (syncLock)
        {
            overrides.Clear();
            if (!File.Exists(filePath))
            {
                return;
            }

            try
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, AutoPriceEntry>>(File.ReadAllText(filePath));
                if (loaded != null)
                {
                    overrides = new Dictionary<string, AutoPriceEntry>(loaded, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (Exception ex)
            {
                BotLog.Write($"Couldn't read auto_prices.json ({ex.Message}), starting empty.");
            }
        }
    }

    public int GetEffectiveMaxPrice(SearchRule rule)
    {
        if (rule.Locked || rule.MaxPrice <= 0)
        {
            return rule.MaxPrice;
        }

        lock (syncLock)
        {
            if (overrides.TryGetValue(rule.Key, out AutoPriceEntry? entry) && entry.EffectiveMaxPrice > 0)
            {
                // If the user manually edited the rule's MaxPrice in searches.txt or UI, ignore stale override
                if (entry.BaseMaxPrice > 0 && entry.BaseMaxPrice != rule.MaxPrice)
                {
                    return rule.MaxPrice;
                }

                return rule.MinPrice > 0 ? Math.Max(rule.MinPrice, entry.EffectiveMaxPrice) : entry.EffectiveMaxPrice;
            }

            return rule.MaxPrice;
        }
    }

    public AutoPriceEntry? GetOverride(string ruleKey)
    {
        lock (syncLock)
        {
            return overrides.GetValueOrDefault(ruleKey);
        }
    }

    public Dictionary<string, AutoPriceEntry> Snapshot()
    {
        lock (syncLock)
        {
            return new Dictionary<string, AutoPriceEntry>(overrides, StringComparer.OrdinalIgnoreCase);
        }
    }

    public void SetOverride(string ruleKey, int newMax, int baseMax, double median, int sampleCount)
    {
        if (string.IsNullOrWhiteSpace(ruleKey) || newMax <= 0)
        {
            return;
        }

        lock (syncLock)
        {
            overrides[ruleKey] = new AutoPriceEntry
            {
                EffectiveMaxPrice = newMax,
                BaseMaxPrice = baseMax,
                MedianPrice = Math.Round(median, 2),
                SampleCount = sampleCount,
                UpdatedAt = DateTime.Now
            };
            SaveUnlocked();
        }
    }

    public bool RemoveOverride(string ruleKey)
    {
        lock (syncLock)
        {
            if (overrides.Remove(ruleKey))
            {
                SaveUnlocked();
                return true;
            }

            return false;
        }
    }

    private void SaveUnlocked()
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = filePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(overrides, JsonOptions));
        File.Move(tmp, filePath, overwrite: true);
    }
}
