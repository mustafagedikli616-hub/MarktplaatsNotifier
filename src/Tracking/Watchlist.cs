using System.Text.Json;
using System.Text.Json.Serialization;

namespace MarktplaatsNotifier;

public class WatchItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Link { get; set; } = "";
    public double LastPrice { get; set; }
    public double HighestBid { get; set; }
    public int BidCount { get; set; }
    public double TargetPrice { get; set; }
    public string Status { get; set; } = "ACTIVE";
    public DateTime AddedAt { get; set; } = DateTime.Now;
    public DateTime LastCheckedAt { get; set; } = DateTime.MinValue;
    [JsonIgnore]
    public DateTime LastCheckedAtUtc { get; set; } = DateTime.MinValue;
}

public class Watchlist
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true };

    private readonly string filePath;
    private readonly object syncLock = new object();
    private readonly Dictionary<string, WatchItem> items =
        new Dictionary<string, WatchItem>(StringComparer.OrdinalIgnoreCase);

    public List<WatchItem> Items
    {
        get { lock (syncLock) { return items.Values.ToList(); } }
    }

    public int Count
    {
        get { lock (syncLock) { return items.Count; } }
    }

    public Watchlist(string? dataDir = null)
    {
        string dir = dataDir ?? AppFiles.DataDirectory;
        filePath = Path.Combine(dir, "watchlist.json");
    }

    public void Load()
    {
        lock (syncLock)
        {
            items.Clear();
            if (!File.Exists(filePath))
            {
                return;
            }

            try
            {
                List<WatchItem>? loaded = JsonSerializer.Deserialize<List<WatchItem>>(File.ReadAllText(filePath));
                if (loaded != null)
                {
                    foreach (WatchItem item in loaded)
                    {
                        if (!string.IsNullOrWhiteSpace(item.Id))
                        {
                            item.LastCheckedAtUtc = item.LastCheckedAt != DateTime.MinValue
                                ? item.LastCheckedAt.ToUniversalTime()
                                : DateTime.MinValue;
                            items[item.Id] = item;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BotLog.Write($"Couldn't read watchlist.json ({ex.Message}), starting empty.");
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
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        string tempPath = filePath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(items.Values.ToList(), JsonOptions));
        File.Move(tempPath, filePath, overwrite: true);
    }

    public bool Contains(string itemId)
    {
        lock (syncLock) { return items.ContainsKey(itemId); }
    }

    public WatchItem? Get(string itemId)
    {
        lock (syncLock) { return items.GetValueOrDefault(itemId); }
    }

    public WatchItem AddOrUpdate(WatchItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Id))
        {
            throw new ArgumentException("WatchItem.Id cannot be empty.", nameof(item));
        }

        lock (syncLock)
        {
            if (items.TryGetValue(item.Id, out WatchItem? existing))
            {
                if (item.TargetPrice <= 0 && existing.TargetPrice > 0)
                {
                    item.TargetPrice = existing.TargetPrice;
                }
                if (existing.AddedAt != DateTime.MinValue)
                {
                    item.AddedAt = existing.AddedAt;
                }
                if (item.LastCheckedAtUtc == DateTime.MinValue && item.LastCheckedAt != DateTime.MinValue)
                {
                    item.LastCheckedAtUtc = item.LastCheckedAt.ToUniversalTime();
                }
            }
            else if (item.LastCheckedAtUtc == DateTime.MinValue && item.LastCheckedAt != DateTime.MinValue)
            {
                item.LastCheckedAtUtc = item.LastCheckedAt.ToUniversalTime();
            }

            items[item.Id] = item;
            SaveUnlocked();
            return item;
        }
    }

    public bool TryUpdateTargetPrice(string itemId, double targetPrice)
    {
        if (!double.IsFinite(targetPrice) || targetPrice < 0)
        {
            return false;
        }

        lock (syncLock)
        {
            if (!items.TryGetValue(itemId, out WatchItem? existing))
            {
                return false;
            }

            existing.TargetPrice = Math.Round(targetPrice, 2);
            SaveUnlocked();
            return true;
        }
    }

    public bool TryApplyPollUpdate(string itemId, Action<WatchItem> mutator)
    {
        lock (syncLock)
        {
            if (!items.TryGetValue(itemId, out WatchItem? existing))
            {
                return false;
            }

            mutator(existing);
            existing.LastCheckedAt = DateTime.Now;
            existing.LastCheckedAtUtc = DateTime.UtcNow;
            SaveUnlocked();
            return true;
        }
    }

    public bool Remove(string itemId)
    {
        lock (syncLock)
        {
            if (items.Remove(itemId))
            {
                SaveUnlocked();
                return true;
            }

            return false;
        }
    }

    public WatchItem? NextDue(TimeSpan interval)
    {
        lock (syncLock)
        {
            WatchItem? oldest = null;
            DateTime oldestUtc = DateTime.MaxValue;
            DateTime cutoffUtc = DateTime.UtcNow - interval;
            foreach (WatchItem item in items.Values)
            {
                DateTime checkedUtc = item.LastCheckedAtUtc != DateTime.MinValue
                    ? item.LastCheckedAtUtc
                    : (item.LastCheckedAt != DateTime.MinValue ? item.LastCheckedAt.ToUniversalTime() : DateTime.MinValue);
                if (checkedUtc > cutoffUtc)
                {
                    continue;
                }

                if (oldest == null || checkedUtc < oldestUtc)
                {
                    oldest = item;
                    oldestUtc = checkedUtc;
                }
            }

            return oldest;
        }
    }
}
