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

    private readonly record struct ProcessedEntry(DateTime SeenAtUtc, double Price, bool? InitiallyOld);

    private readonly string? filePath;
    private readonly object syncLock = new object();
    private readonly Dictionary<string, Dictionary<string, ProcessedEntry>> scopes =
        new Dictionary<string, Dictionary<string, ProcessedEntry>>(StringComparer.OrdinalIgnoreCase);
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
            if (!scopes.TryGetValue(scopeKey, out Dictionary<string, ProcessedEntry>? map))
            {
                return false;
            }

            PruneScopeUnlocked(map, utcNow);
            return map.Count > 0;
        }
    }

    public bool Contains(string scopeKey, string adId, DateTime? utcNowOverride = null)
    {
        return TryGetSeenInfo(scopeKey, adId, out _, out _, utcNowOverride);
    }

    public bool TryGetSeenInfo(
        string scopeKey,
        string adId,
        out DateTime seenAtUtc,
        out double seenPrice,
        DateTime? utcNowOverride = null)
    {
        seenAtUtc = DateTime.MinValue;
        seenPrice = 0;
        if (string.IsNullOrWhiteSpace(scopeKey) || string.IsNullOrWhiteSpace(adId))
        {
            return false;
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (syncLock)
        {
            if (!scopes.TryGetValue(scopeKey, out Dictionary<string, ProcessedEntry>? map) ||
                !map.TryGetValue(adId, out ProcessedEntry entry))
            {
                return false;
            }

            if (utcNow - entry.SeenAtUtc > DefaultTtl)
            {
                map.Remove(adId);
                return false;
            }

            seenAtUtc = entry.SeenAtUtc;
            seenPrice = entry.Price;
            return true;
        }
    }

    public bool? InitiallyOld(string scopeKey, string adId)
    {
        lock (syncLock)
        {
            return scopes.TryGetValue(scopeKey, out var map) && map.TryGetValue(adId, out var entry)
                ? entry.InitiallyOld : null;
        }
    }

    public void MarkProcessed(string scopeKey, string adId, DateTime? utcNowOverride = null, double price = 0, bool? isOld = null)
    {
        if (string.IsNullOrWhiteSpace(scopeKey) || string.IsNullOrWhiteSpace(adId))
        {
            return;
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (syncLock)
        {
            if (!scopes.TryGetValue(scopeKey, out Dictionary<string, ProcessedEntry>? map))
            {
                map = new Dictionary<string, ProcessedEntry>(StringComparer.OrdinalIgnoreCase);
                scopes[scopeKey] = map;
            }

            bool known = map.TryGetValue(adId, out ProcessedEntry prev) && utcNow - prev.SeenAtUtc <= DefaultTtl;
            double effectivePrice = price > 0 ? price : (known ? prev.Price : 0);
            // Subsequent polls always label the same ID old. Preserve its first decision.
            map[adId] = new ProcessedEntry(utcNow, effectivePrice, known ? prev.InitiallyOld : isOld);
            if (map.Count > MaxIdsPerScope)
            {
                PruneScopeUnlocked(map, utcNow);
                if (map.Count > MaxIdsPerScope)
                {
                    foreach (string oldest in map.OrderBy(kv => kv.Value.SeenAtUtc).Take(map.Count - MaxIdsPerScope + 100).Select(kv => kv.Key).ToList())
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
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(filePath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            DateTime utcNow = DateTime.UtcNow;
            lock (syncLock)
            {
                scopes.Clear();
                foreach (JsonProperty scopeProp in doc.RootElement.EnumerateObject())
                {
                    if (string.IsNullOrWhiteSpace(scopeProp.Name) || scopeProp.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    Dictionary<string, ProcessedEntry> clean = new Dictionary<string, ProcessedEntry>(StringComparer.OrdinalIgnoreCase);
                    foreach (JsonProperty entryProp in scopeProp.Value.EnumerateObject())
                    {
                        if (string.IsNullOrWhiteSpace(entryProp.Name))
                        {
                            continue;
                        }

                        DateTime parsedUtc = DateTime.MinValue;
                        double parsedPrice = 0;
                        bool? initiallyOld = null;

                        if (entryProp.Value.ValueKind == JsonValueKind.String &&
                            entryProp.Value.TryGetDateTime(out DateTime legacyDt))
                        {
                            parsedUtc = legacyDt.Kind == DateTimeKind.Utc ? legacyDt : legacyDt.ToUniversalTime();
                        }
                        else if (entryProp.Value.ValueKind == JsonValueKind.Object)
                        {
                            if (entryProp.Value.TryGetProperty("t", out JsonElement tEl) &&
                                tEl.ValueKind == JsonValueKind.String &&
                                tEl.TryGetDateTime(out DateTime objDt))
                            {
                                parsedUtc = objDt.Kind == DateTimeKind.Utc ? objDt : objDt.ToUniversalTime();
                            }
                            if (entryProp.Value.TryGetProperty("old", out var old) &&
                                old.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            {
                                initiallyOld = old.GetBoolean();
                            }
                            if (entryProp.Value.TryGetProperty("p", out JsonElement pEl) &&
                                pEl.ValueKind == JsonValueKind.Number &&
                                pEl.TryGetDouble(out double pVal) && pVal > 0)
                            {
                                parsedPrice = pVal;
                            }
                        }

                        if (parsedUtc != DateTime.MinValue && utcNow - parsedUtc <= DefaultTtl)
                        {
                            clean[entryProp.Name] = new ProcessedEntry(parsedUtc, parsedPrice, initiallyOld);
                        }
                    }

                    if (clean.Count > 0)
                    {
                        scopes[scopeProp.Name] = clean;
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

        Dictionary<string, Dictionary<string, object>> wire =
            new Dictionary<string, Dictionary<string, object>>(scopes.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var scopeKv in scopes)
        {
            Dictionary<string, object> scopeWire = new Dictionary<string, object>(scopeKv.Value.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var entryKv in scopeKv.Value)
            {
                scopeWire[entryKv.Key] = entryKv.Value.Price > 0 || entryKv.Value.InitiallyOld.HasValue
                    ? new { t = entryKv.Value.SeenAtUtc, p = entryKv.Value.Price, old = entryKv.Value.InitiallyOld }
                    : entryKv.Value.SeenAtUtc;
            }
            wire[scopeKv.Key] = scopeWire;
        }

        string tmp = filePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(wire));
        File.Move(tmp, filePath, overwrite: true);
        lastSaveUtc = utcNow;
    }

    private static void PruneScopeUnlocked(Dictionary<string, ProcessedEntry> map, DateTime utcNow)
    {
        DateTime cutoff = utcNow - DefaultTtl;
        List<string>? expired = null;
        foreach (var kv in map)
        {
            if (kv.Value.SeenAtUtc < cutoff)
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
