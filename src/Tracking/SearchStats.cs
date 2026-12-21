using System.Text;
using System.Text.Json;

namespace MarktplaatsNotifier;

public class SearchStatEntry
{
    public string Query { get; set; } = "";
    public int Checks { get; set; }
    public int FoundNew { get; set; }
    public int Sent { get; set; }
    public int FilteredOut { get; set; }
    public double TotalSentPrice { get; set; }
    public int SentWithPriceCount { get; set; }
    public DateTime FirstTrackedAt { get; set; } = DateTime.MinValue;
    public DateTime LastMatchAt { get; set; } = DateTime.MinValue;
    public DateTime LastSentAt { get; set; } = DateTime.MinValue;
}

public record QuietSearchInfo(SearchRule Rule, SearchStatEntry Stat, int SilentDays, bool NeverSent);

public class SearchStats
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true };

    private readonly string filePath;
    private readonly object syncLock = new object();
    private readonly Dictionary<string, SearchStatEntry> stats =
        new Dictionary<string, SearchStatEntry>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(DateTime RecordedAtUtc, double DelayMin)>> speedSamplesBySource =
        new Dictionary<string, List<(DateTime, double)>>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(DateTime RecordedAtUtc, double DelayMin)>> speedSamplesByPath =
        new Dictionary<string, List<(DateTime, double)>>(StringComparer.OrdinalIgnoreCase);
    private DateOnly categoryHealthDate = DateOnly.FromDateTime(DateTime.Now);
    private readonly Dictionary<string, (int Overflows, int Blinds)> categoryHealthToday =
        new Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase);
    private DateTime lastSaveUtc = DateTime.UtcNow;

    public SearchStats(string? dataDir = null)
    {
        string dir = dataDir ?? AppFiles.DataDirectory;
        filePath = Path.Combine(dir, "stats.json");
    }

    public void Load()
    {
        lock (syncLock)
        {
            stats.Clear();
            if (!File.Exists(filePath))
            {
                return;
            }

            try
            {
                List<SearchStatEntry>? loaded = JsonSerializer.Deserialize<List<SearchStatEntry>>(File.ReadAllText(filePath));
                if (loaded != null)
                {
                    foreach (SearchStatEntry entry in loaded)
                    {
                        if (!string.IsNullOrWhiteSpace(entry.Query))
                        {
                            if (entry.FirstTrackedAt == DateTime.MinValue)
                            {
                                entry.FirstTrackedAt = entry.LastSentAt != DateTime.MinValue
                                    ? entry.LastSentAt
                                    : (entry.LastMatchAt != DateTime.MinValue ? entry.LastMatchAt : DateTime.Now);
                            }
                            stats[entry.Query] = entry;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BotLog.Write($"Couldn't read stats.json ({ex.Message}), starting fresh.");
            }
        }
    }

    public void Save()
    {
        lock (syncLock)
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string tempPath = filePath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(stats.Values.ToList(), JsonOptions));
            File.Move(tempPath, filePath, overwrite: true);
            lastSaveUtc = DateTime.UtcNow;
        }
    }

    public void SaveIfNeeded()
    {
        bool shouldSave;
        lock (syncLock)
        {
            shouldSave = DateTime.UtcNow - lastSaveUtc >= TimeSpan.FromMinutes(10);
        }

        if (shouldSave)
        {
            Save();
        }
    }

    public void RecordCheck(string query, DateTime? checkedAtOverride = null)
    {
        lock (syncLock)
        {
            SearchStatEntry entry = GetOrCreateUnlocked(query);
            entry.Checks++;
            if (checkedAtOverride.HasValue &&
                (entry.FirstTrackedAt == DateTime.MinValue || checkedAtOverride.Value < entry.FirstTrackedAt))
            {
                entry.FirstTrackedAt = checkedAtOverride.Value;
            }
        }
    }

    public void RecordNew(string query)
    {
        lock (syncLock)
        {
            SearchStatEntry entry = GetOrCreateUnlocked(query);
            entry.FoundNew++;
            entry.LastMatchAt = DateTime.Now;
        }
    }

    public void RecordSent(string query, double price, DateTime? sentAtOverride = null)
    {
        lock (syncLock)
        {
            DateTime when = sentAtOverride ?? DateTime.Now;
            SearchStatEntry entry = GetOrCreateUnlocked(query);
            entry.Sent++;
            entry.LastMatchAt = when;
            entry.LastSentAt = when;
            if (entry.FirstTrackedAt == DateTime.MinValue || when < entry.FirstTrackedAt)
            {
                entry.FirstTrackedAt = when;
            }
            if (price > 0)
            {
                entry.TotalSentPrice += price;
                entry.SentWithPriceCount++;
            }
        }
    }

    public void RecordFiltered(string query)
    {
        lock (syncLock) { GetOrCreateUnlocked(query).FilteredOut++; }
    }

    public void Remove(string query)
    {
        lock (syncLock) { stats.Remove(query); }
    }

    // Returns each tracked rule key's FirstTrackedAt timestamp in UTC for attribution & new-vs-quiet reporting.
    public Dictionary<string, DateTime> GetRuleFirstTrackedUtcMap()
    {
        Dictionary<string, DateTime> map = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        lock (syncLock)
        {
            foreach (var kv in stats)
            {
                if (kv.Value.FirstTrackedAt != DateTime.MinValue)
                {
                    DateTime utc = kv.Value.FirstTrackedAt.Kind == DateTimeKind.Utc
                        ? kv.Value.FirstTrackedAt
                        : kv.Value.FirstTrackedAt.ToUniversalTime();
                    map[kv.Key] = utc;
                }
            }
        }
        return map;
    }

    public void RecordAlertSpeed(string source, double delayMinutes, DateTime? recordedAtUtc = null)
    {
        if (string.IsNullOrWhiteSpace(source) || delayMinutes < 0 || delayMinutes > 1440)
        {
            return;
        }

        lock (syncLock)
        {
            if (!speedSamplesBySource.TryGetValue(source, out var list))
            {
                list = new List<(DateTime, double)>();
                speedSamplesBySource[source] = list;
            }

            list.Add((recordedAtUtc ?? DateTime.UtcNow, Math.Round(delayMinutes, 1)));
            if (list.Count > 400)
            {
                list.RemoveRange(0, list.Count - 400);
            }
        }
    }

    public Dictionary<string, (double MedianMin, int Samples)> GetSourceSpeedMedians()
    {
        Dictionary<string, (double, int)> res = new Dictionary<string, (double, int)>(StringComparer.OrdinalIgnoreCase);
        lock (syncLock)
        {
            foreach (var kv in speedSamplesBySource)
            {
                if (kv.Value.Count == 0)
                {
                    continue;
                }

                List<double> sorted = kv.Value.Select(s => s.DelayMin).OrderBy(x => x).ToList();
                res[kv.Key] = (sorted[sorted.Count / 2], sorted.Count);
            }
        }

        return res;
    }

    // Returns median alert age per source restricted to recent alerts (e.g. last 2 hours for /status).
    public Dictionary<string, (double MedianMin, int Samples)> GetRecentSourceSpeedMedians(TimeSpan window, DateTime? nowUtcOverride = null)
    {
        return GetRecentSpeedMediansFrom(speedSamplesBySource, window, nowUtcOverride);
    }

    public void RecordPathSpeed(string foundVia, double delayMinutes, DateTime? recordedAtUtc = null)
    {
        if (string.IsNullOrWhiteSpace(foundVia) || delayMinutes < 0 || delayMinutes > 1440)
        {
            return;
        }

        lock (syncLock)
        {
            if (!speedSamplesByPath.TryGetValue(foundVia, out var list))
            {
                list = new List<(DateTime, double)>();
                speedSamplesByPath[foundVia] = list;
            }

            list.Add((recordedAtUtc ?? DateTime.UtcNow, Math.Round(delayMinutes, 1)));
            if (list.Count > 400)
            {
                list.RemoveRange(0, list.Count - 400);
            }
        }
    }

    public Dictionary<string, (double MedianMin, int Samples)> GetPathSpeedMedians()
    {
        Dictionary<string, (double, int)> res = new Dictionary<string, (double, int)>(StringComparer.OrdinalIgnoreCase);
        lock (syncLock)
        {
            foreach (var kv in speedSamplesByPath)
            {
                if (kv.Value.Count == 0)
                {
                    continue;
                }

                List<double> sorted = kv.Value.Select(s => s.DelayMin).OrderBy(x => x).ToList();
                res[kv.Key] = (sorted[sorted.Count / 2], sorted.Count);
            }
        }

        return res;
    }

    public Dictionary<string, (double MedianMin, int Samples)> GetRecentPathSpeedMedians(TimeSpan window, DateTime? nowUtcOverride = null)
    {
        return GetRecentSpeedMediansFrom(speedSamplesByPath, window, nowUtcOverride);
    }

    private Dictionary<string, (double MedianMin, int Samples)> GetRecentSpeedMediansFrom(
        Dictionary<string, List<(DateTime RecordedAtUtc, double DelayMin)>> store,
        TimeSpan window,
        DateTime? nowUtcOverride)
    {
        Dictionary<string, (double, int)> res = new Dictionary<string, (double, int)>(StringComparer.OrdinalIgnoreCase);
        DateTime cutoffUtc = (nowUtcOverride ?? DateTime.UtcNow) - window;
        lock (syncLock)
        {
            foreach (var kv in store)
            {
                List<double> recent = kv.Value
                    .Where(s => s.RecordedAtUtc >= cutoffUtc)
                    .Select(s => s.DelayMin)
                    .OrderBy(x => x)
                    .ToList();
                if (recent.Count == 0)
                {
                    continue;
                }

                res[kv.Key] = (recent[recent.Count / 2], recent.Count);
            }
        }

        return res;
    }

    private void RolloverCategoryHealthUnlocked(DateTime nowLocal)
    {
        DateOnly today = DateOnly.FromDateTime(nowLocal);
        if (today != categoryHealthDate)
        {
            categoryHealthDate = today;
            categoryHealthToday.Clear();
        }
    }

    public void RecordCategoryOverflow(string feedKey, DateTime? nowLocalOverride = null)
    {
        if (string.IsNullOrWhiteSpace(feedKey))
        {
            return;
        }

        DateTime nowLocal = nowLocalOverride ?? DateTime.Now;
        lock (syncLock)
        {
            RolloverCategoryHealthUnlocked(nowLocal);
            (int Overflows, int Blinds) cur = categoryHealthToday.GetValueOrDefault(feedKey);
            categoryHealthToday[feedKey] = (cur.Overflows + 1, cur.Blinds);
        }
    }

    public void RecordCategoryBlind(string feedKey, DateTime? nowLocalOverride = null)
    {
        if (string.IsNullOrWhiteSpace(feedKey))
        {
            return;
        }

        DateTime nowLocal = nowLocalOverride ?? DateTime.Now;
        lock (syncLock)
        {
            RolloverCategoryHealthUnlocked(nowLocal);
            (int Overflows, int Blinds) cur = categoryHealthToday.GetValueOrDefault(feedKey);
            categoryHealthToday[feedKey] = (cur.Overflows, cur.Blinds + 1);
        }
    }

    public Dictionary<string, (int Overflows, int Blinds)> GetTodayCategoryHealth(DateTime? nowLocalOverride = null)
    {
        DateTime nowLocal = nowLocalOverride ?? DateTime.Now;
        lock (syncLock)
        {
            RolloverCategoryHealthUnlocked(nowLocal);
            return new Dictionary<string, (int Overflows, int Blinds)>(categoryHealthToday, StringComparer.OrdinalIgnoreCase);
        }
    }

    // Finds active searches with no Telegram alert in at least silentDays (default 14 days) for /searchstats cleanup.
    public List<QuietSearchInfo> GetQuietSearches(IReadOnlyList<SearchRule> activeRules, int silentDays = 14, DateTime? nowOverride = null)
    {
        DateTime now = nowOverride ?? DateTime.Now;
        List<QuietSearchInfo> quiet = new List<QuietSearchInfo>();

        // Only allow legacy query-only fallback when no other active rule shares that base query (prevents cross-category bleed)
        Dictionary<string, int> queryCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (SearchRule r in activeRules)
        {
            queryCounts[r.Query] = queryCounts.GetValueOrDefault(r.Query, 0) + 1;
        }

        lock (syncLock)
        {
            foreach (SearchRule rule in activeRules)
            {
                SearchStatEntry entry;
                if (stats.TryGetValue(rule.Key, out SearchStatEntry? exact))
                {
                    entry = exact;
                }
                else if (queryCounts.GetValueOrDefault(rule.Query, 0) == 1 &&
                         stats.TryGetValue(rule.Query, out SearchStatEntry? legacy))
                {
                    entry = legacy;
                }
                else
                {
                    entry = new SearchStatEntry { Query = rule.Key };
                }

                if (entry.LastSentAt != DateTime.MinValue)
                {
                    int days = Math.Max(0, (int)(now - entry.LastSentAt).TotalDays);
                    if (days >= silentDays)
                    {
                        quiet.Add(new QuietSearchInfo(rule, entry, days, NeverSent: false));
                    }
                    continue;
                }

                if (entry.Sent == 0)
                {
                    DateTime trackedSince = entry.FirstTrackedAt != DateTime.MinValue
                        ? entry.FirstTrackedAt
                        : entry.LastMatchAt;
                    if (trackedSince != DateTime.MinValue)
                    {
                        int daysTracked = Math.Max(0, (int)(now - trackedSince).TotalDays);
                        if (daysTracked >= silentDays)
                        {
                            quiet.Add(new QuietSearchInfo(rule, entry, daysTracked, NeverSent: true));
                        }
                    }
                    else if (entry.Checks >= 10)
                    {
                        quiet.Add(new QuietSearchInfo(rule, entry, -1, NeverSent: true));
                    }
                    continue;
                }

                // Legacy stats.json entry where Sent > 0 existed before LastSentAt was added: use LastMatchAt fallback.
                if (entry.LastMatchAt != DateTime.MinValue)
                {
                    int days = Math.Max(0, (int)(now - entry.LastMatchAt).TotalDays);
                    if (days >= silentDays)
                    {
                        quiet.Add(new QuietSearchInfo(rule, entry, days, NeverSent: false));
                    }
                }
            }
        }

        return quiet
            .OrderByDescending(q => q.NeverSent)
            .ThenByDescending(q => q.SilentDays)
            .ThenByDescending(q => q.Stat.Checks)
            .ThenBy(q => q.Rule.Query, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public SearchStatEntry? GetFor(string query)
    {
        lock (syncLock)
        {
            if (stats.TryGetValue(query, out SearchStatEntry? exact))
            {
                return exact;
            }

            if (query.Contains('|'))
            {
                string baseQ = query.Substring(0, query.IndexOf('|'));
                return stats.GetValueOrDefault(baseQ);
            }

            return null;
        }
    }

    public string BuildReport(IEnumerable<string> activeSearches)
    {
        HashSet<string> active = new HashSet<string>(activeSearches, StringComparer.OrdinalIgnoreCase);
        List<SearchStatEntry> activeStats;
        lock (syncLock)
        {
            activeStats = active
                .Select(q => stats.TryGetValue(q, out SearchStatEntry? e) ? e : new SearchStatEntry { Query = q })
                .ToList();
        }

        if (activeStats.Count == 0)
        {
            return "📊 No searches yet.";
        }

        StringBuilder sb = new StringBuilder();
        sb.AppendLine($"📊 Search stats ({activeStats.Count} searches)\n");

        List<SearchStatEntry> top = activeStats
            .Where(s => s.Sent > 0)
            .OrderByDescending(s => s.Sent)
            .Take(8)
            .ToList();

        if (top.Count > 0)
        {
            sb.AppendLine("🏆 Most sent:");
            foreach (SearchStatEntry s in top)
            {
                string avg = s.SentWithPriceCount > 0
                    ? $" · avg {Listing.FormatEuro(s.TotalSentPrice / s.SentWithPriceCount)}"
                    : "";
                sb.AppendLine($"• {s.Query}: {s.Sent} sent{avg}");
            }
            sb.AppendLine();
        }

        List<SearchStatEntry> noisy = activeStats
            .Where(s => s.FilteredOut >= 5 && s.FilteredOut > s.Sent * 3)
            .OrderByDescending(s => s.FilteredOut)
            .Take(6)
            .ToList();

        if (noisy.Count > 0)
        {
            sb.AppendLine("📢 Most skipped:");
            foreach (SearchStatEntry s in noisy)
            {
                sb.AppendLine($"• {s.Query}: {s.FilteredOut} skipped vs {s.Sent} sent");
            }
            sb.AppendLine();
        }

        DateTime deadCutoff = DateTime.Now.AddDays(-14);
        List<SearchStatEntry> dead = activeStats
            .Where(s => s.Checks >= 5 && (
                s.LastSentAt != DateTime.MinValue
                    ? s.LastSentAt < deadCutoff
                    : (s.Sent == 0
                        ? s.FirstTrackedAt != DateTime.MinValue && s.FirstTrackedAt <= deadCutoff
                        : (s.LastMatchAt != DateTime.MinValue && s.LastMatchAt < deadCutoff))))
            .OrderByDescending(s => s.Checks)
            .Take(8)
            .ToList();

        if (dead.Count > 0)
        {
            sb.AppendLine("💤 No alerts in 14+ days (send /searchstats to prune):");
            foreach (SearchStatEntry s in dead)
            {
                sb.AppendLine($"• {s.Query} ({s.Checks} checks, {s.Sent} sent)");
            }
        }
        else if (top.Count == 0 && noisy.Count == 0)
        {
            sb.AppendLine("Not enough data yet. Check back after the bot runs for a bit.");
        }

        Dictionary<string, (double MedianMin, int Samples)> speeds = GetSourceSpeedMedians();
        if (speeds.Count > 0)
        {
            sb.AppendLine("\n⚡ Median alert speed (post → Telegram):");
            foreach (var kv in speeds.OrderBy(k => k.Value.MedianMin))
            {
                sb.AppendLine($"• {kv.Key}: {kv.Value.MedianMin:0.0} min ({kv.Value.Samples} alerts)");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private SearchStatEntry GetOrCreateUnlocked(string query)
    {
        if (!stats.TryGetValue(query, out SearchStatEntry? entry))
        {
            entry = new SearchStatEntry
            {
                Query = query,
                FirstTrackedAt = DateTime.Now
            };
            stats[query] = entry;
        }

        return entry;
    }
}
