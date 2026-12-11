using System.Text.Json;

namespace MarktplaatsNotifier;

// Remembers which listing IDs each round-robin search (Vinted, 2dehands, eBay) has already returned.
// Saved to disk so a restart doesn't start with a "quiet" seeding round per search:
// without it, the first pass over ~100 eBay searches stays silent for ~45 minutes.
public class QuerySeenCache
{
    private const int MaxPerQuery = 2000;
    private const int KeepAfterTrim = 1000;
    private const int PersistPerQuery = 600;

    private readonly object cacheLock = new object();
    private readonly object saveLock = new object();
    private readonly Dictionary<string, (HashSet<string> Set, Queue<string> Order)> perQuery =
        new Dictionary<string, (HashSet<string>, Queue<string>)>(StringComparer.OrdinalIgnoreCase);
    private bool dirty;
    private long version;

    public bool Dirty
    {
        get { lock (cacheLock) { return dirty; } }
    }

    public int QueryCount
    {
        get
        {
            lock (cacheLock)
            {
                return perQuery.Count;
            }
        }
    }

    // First call for a query only remembers the IDs (quiet seed); later calls return the ads not seen before.
    public List<Listing> FilterNew(string query, List<Listing> parsed)
    {
        List<Listing> fresh = new List<Listing>();
        lock (cacheLock)
        {
            if (!perQuery.TryGetValue(query, out var entry))
            {
                entry = (new HashSet<string>(), new Queue<string>());
                foreach (Listing ad in parsed)
                {
                    AddUnlocked(entry, ad.Id);
                }

                // Never mark a query seeded on an empty first pass (otherwise the next real response floods old ads).
                if (entry.Set.Count > 0)
                {
                    perQuery[query] = entry;
                    dirty = true;
                    version++;
                }
                return fresh;
            }

            foreach (Listing ad in parsed)
            {
                if (AddUnlocked(entry, ad.Id))
                {
                    fresh.Add(ad);
                }
            }

            if (entry.Set.Count > MaxPerQuery)
            {
                // Drop the oldest half instead of clearing, so recent ads never come back as "new".
                while (entry.Set.Count > KeepAfterTrim && entry.Order.Count > 0)
                {
                    entry.Set.Remove(entry.Order.Dequeue());
                }
            }

            if (fresh.Count > 0)
            {
                dirty = true;
                version++;
            }
        }

        return fresh;
    }

    public void Save(string path)
    {
        lock (saveLock)
        {
            Dictionary<string, List<string>> snapshot;
            long savedVersion;
            lock (cacheLock)
            {
                snapshot = perQuery.ToDictionary(
                    kv => kv.Key,
                    kv => kv.Value.Order.Skip(Math.Max(0, kv.Value.Order.Count - PersistPerQuery)).ToList(),
                    StringComparer.OrdinalIgnoreCase);
                savedVersion = version;
            }

            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot));
            File.Move(tmp, path, overwrite: true);

            lock (cacheLock)
            {
                if (version == savedVersion)
                {
                    dirty = false;
                }
            }
        }
    }

    // Returns how many searches were restored. Files older than maxAge are ignored (then the old quiet seeding applies),
    // so a long downtime doesn't flood you with hours of old listings.
    public int Load(string path, TimeSpan maxAge)
    {
        if (!File.Exists(path) || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > maxAge)
        {
            return 0;
        }

        Dictionary<string, List<string>>? data =
            JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(path));
        if (data == null)
        {
            return 0;
        }

        lock (cacheLock)
        {
            foreach (var kv in data)
            {
                if (kv.Value == null)
                {
                    continue;
                }

                var entry = (new HashSet<string>(), new Queue<string>());
                foreach (string id in kv.Value)
                {
                    AddUnlocked(entry, id);
                }

                if (entry.Item1.Count > 0)
                {
                    perQuery[kv.Key] = entry;
                }
            }

            return perQuery.Count;
        }
    }

    private static bool AddUnlocked((HashSet<string> Set, Queue<string> Order) entry, string id)
    {
        if (string.IsNullOrEmpty(id) || !entry.Set.Add(id))
        {
            return false;
        }

        entry.Order.Enqueue(id);
        return true;
    }
}
