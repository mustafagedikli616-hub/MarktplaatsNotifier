using System.Text.Json;

namespace MarktplaatsNotifier;

// Tracks processed listing IDs per feed/slot for 48 hours so:
// 1. Late-published ads whose numeric ID is below the watermark are still detected as new.
// 2. Ads staying on page 1 have their TTL refreshed so they never re-trigger.
// 3. Ads that briefly re-appear after deletions within 48h are skipped cleanly.
public class ProcessedIdStore
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(48);
    public const int MaxIdsPerScope = 6000;

    private readonly string? filePath;
    private readonly object syncLock = new object();
    private readonly Dictionary<string, Dictionary<string, DateTime>> scopes =
        new Dictionary<string, Dictionary<string, DateTime>>(StringComparer.OrdinalIgnoreCase);
    private DateTime lastSaveUtc = DateTime.UtcNow;

    public ProcessedIdStore(string? dataDir = null)
    {
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            filePath = Path.Combine(dataDir, "processed_ids.json");
        }
    }

    public bool HasScopeHistory(string scopeKey, DateTime? utcNowOverride = null)
    {
        if (string.IsNullOrWhiteSpace(scopeKey))
        {
            return false;
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (syncLock)
        {
            if (!scopes.TryGetValue(scopeKey, out Dictionary<string, DateTime>? map))
            {
                return false;
            }

            PruneScopeUnlocked(map, utcNow);
            return map.Count > 0;
        }
    }

    public bool Contains(string scopeKey, string adId, DateTime? utcNowOverride = null)
    {
        if (string.IsNullOrWhiteSpace(scopeKey) || string.IsNullOrWhiteSpace(adId))
        {
            return false;
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (syncLock)
        {
            if (!scopes.TryGetValue(scopeKey, out Dictionary<string, DateTime>? map) ||
                !map.TryGetValue(adId, out DateTime seenAtUtc))
            {
                return false;
            }

            if (utcNow - seenAtUtc > DefaultTtl)
            {
                map.Remove(adId);
                return false;
            }

            return true;
        }
    }

    public void MarkProcessed(string scopeKey, string adId, DateTime? utcNowOverride = null)
    {
        if (string.IsNullOrWhiteSpace(scopeKey) || string.IsNullOrWhiteSpace(adId))
        {
            return;
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (syncLock)
        {
            if (!scopes.TryGetValue(scopeKey, out Dictionary<string, DateTime>? map))
            {
                map = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
                scopes[scopeKey] = map;
            }

            map[adId] = utcNow;
            if (map.Count > MaxIdsPerScope)
            {
                PruneScopeUnlocked(map, utcNow);
                if (map.Count > MaxIdsPerScope)
                {
                    foreach (string oldest in map.OrderBy(kv => kv.Value).Take(map.Count - MaxIdsPerScope + 100).Select(kv => kv.Key).ToList())
                    {
                        map.Remove(oldest);
                    }
                }
            }
        }
    }

    public void Load()
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return;
        }

        try
        {
            Dictionary<string, Dictionary<string, DateTime>>? loaded =
                JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, DateTime>>>(File.ReadAllText(filePath));
            if (loaded == null)
            {
                return;
            }

            DateTime utcNow = DateTime.UtcNow;
            lock (syncLock)
            {
                scopes.Clear();
                foreach (var kv in loaded)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null)
                    {
                        continue;
                    }

                    Dictionary<string, DateTime> clean = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
                    foreach (var entry in kv.Value)
                    {
                        DateTime utc = entry.Value.Kind == DateTimeKind.Utc
                            ? entry.Value
                            : entry.Value.ToUniversalTime();
                        if (!string.IsNullOrWhiteSpace(entry.Key) && utcNow - utc <= DefaultTtl)
                        {
                            clean[entry.Key] = utc;
                        }
                    }

                    if (clean.Count > 0)
                    {
                        scopes[kv.Key] = clean;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            BotLog.Write($"Couldn't read processed_ids.json ({ex.Message}), starting fresh.");
        }
    }

    public void SaveIfNeeded()
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        lock (syncLock)
        {
            if (DateTime.UtcNow - lastSaveUtc < TimeSpan.FromMinutes(5))
            {
                return;
            }

            SaveUnlocked();
        }
    }

    public void Save()
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        lock (syncLock)
        {
            SaveUnlocked();
        }
    }

    private void SaveUnlocked()
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        DateTime utcNow = DateTime.UtcNow;
        List<string> emptyScopes = new List<string>();
        foreach (var kv in scopes)
        {
            PruneScopeUnlocked(kv.Value, utcNow);
            if (kv.Value.Count == 0)
            {
                emptyScopes.Add(kv.Key);
            }
        }
        foreach (string k in emptyScopes)
        {
            scopes.Remove(k);
        }

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tmp = filePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(scopes));
        File.Move(tmp, filePath, overwrite: true);
        lastSaveUtc = utcNow;
    }

    private static void PruneScopeUnlocked(Dictionary<string, DateTime> map, DateTime utcNow)
    {
        DateTime cutoff = utcNow - DefaultTtl;
        List<string>? expired = null;
        foreach (var kv in map)
        {
            if (kv.Value < cutoff)
            {
                expired ??= new List<string>();
                expired.Add(kv.Key);
            }
        }
        if (expired != null)
        {
            foreach (string id in expired)
            {
                map.Remove(id);
            }
        }
    }
}
