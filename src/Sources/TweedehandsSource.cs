using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace MarktplaatsNotifier;

// Polls 2dehands.be (Belgium's Marktplaats sibling, same JSON API) in slow round-robin across active searches.
public class TweedehandsSource : IListingSource
{
    public string Name => "2dehands.be";
    public bool IsEnabledFor(BotSettings settings) => settings.EnableTweedehands;
    public string HealthSummary
    {
        get
        {
            DateTime untilUtc;
            lock (stateLock)
            {
                untilUtc = blockedUntilUtc;
            }
            return DateTime.UtcNow < untilUtc
                ? $"paused until {untilUtc.ToLocalTime():HH:mm}"
                : (Throttler?.IsCoolingDown(Name) == true ? "throttled" : "OK");
        }
    }

    public ParserHealthMonitor? Health { get; set; }
    public DomainThrottler? Throttler { get; set; }
    private static readonly string[] AllowedComponentTokens =
    {
        "rtx", "gtx", "rx ", "radeon", "geforce", "videokaart", "gpu",
        "ryzen", "5800x3d", "5700x", "5600", "7800x3d", "9800x3d",
        "i5-", "i7-", "i9-", "core i5", "core i7", "core i9", "cpu", "processor",
        "ddr4", "ddr5", "ram"
    };

    private static readonly string[] ExcludedBulkyTokens =
    {
        "monitor", "pc", "desktop", "behuizing", "kast", "tv", "ultrawide",
        "odyssey", "ultragear", "laptop", "ps5", "ps4", "xbox", "switch", "voeding"
    };

    private readonly object stateLock = new object();
    private DateTime lastFetchUtc = DateTime.MinValue;
    private DateTime blockedUntilUtc = DateTime.MinValue;
    private readonly Dictionary<string, DateTime> lastCheckPerQueryUtc = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
    // Per-search memory of returned IDs; persisted by Program so restarts don't go quiet.
    public QuerySeenCache Seen { get; } = new QuerySeenCache();

    // Only check expensive, small, robust components (GPUs, CPUs, RAM) on 2dehands.be
    public static bool IsEligibleRule(SearchRule rule)
    {
        if (rule.MaxPrice < 40)
        {
            return false;
        }

        string q = " " + rule.Query.ToLowerInvariant() + " ";
        foreach (string bulky in ExcludedBulkyTokens)
        {
            if (q.Contains(" " + bulky + " ", StringComparison.Ordinal) ||
                q.Contains(bulky, StringComparison.Ordinal) && bulky.Length >= 4)
            {
                return false;
            }
        }

        foreach (string token in AllowedComponentTokens)
        {
            if (token == "ram")
            {
                if (q.Contains(" ram ", StringComparison.Ordinal)) return true;
                continue;
            }
            if (q.Contains(token, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // Stricter price cap for cross-border Belgian listings (15% buffer for shipping & risk)
    public static int StrictMaxPrice(int ruleMaxPrice)
    {
        if (ruleMaxPrice <= 0)
        {
            return 0;
        }

        return Math.Max(1, (int)Math.Floor(ruleMaxPrice * 0.85));
    }

    public async Task<(string Query, List<Listing> NewAds)> FetchNextDueAsync(
        HttpClient client,
        IReadOnlyList<SearchRule> rules,
        TimeSpan minGlobalGap,
        TimeSpan perQueryInterval)
    {
        List<Listing> empty = new List<Listing>();
        TimeSpan effectiveGap = Throttler != null
            ? TimeSpan.FromMilliseconds(Math.Max(minGlobalGap.TotalMilliseconds, Throttler.GetDelayMs(Name)))
            : minGlobalGap;

        SearchRule? picked;
        lock (stateLock)
        {
            DateTime nowUtc = DateTime.UtcNow;
            if (rules.Count == 0 || nowUtc < blockedUntilUtc || Throttler?.IsCoolingDown(Name) == true || nowUtc - lastFetchUtc < effectiveGap)
            {
                return ("", empty);
            }

            picked = PickDueRuleUnlocked(rules, perQueryInterval, nowUtc);
            if (picked == null)
            {
                return ("", empty);
            }

            lastFetchUtc = nowUtc;
            lastCheckPerQueryUtc[picked.Query] = nowUtc;
        }

        string url =
            $"https://www.2dehands.be/lrp/api/search?query={Uri.EscapeDataString(picked.Query)}&limit=20&sortBy=SORT_INDEX&sortOrder=DECREASING";

        try
        {
            Stopwatch sw = Stopwatch.StartNew();
            using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.2dehands.be/");

            using HttpResponseMessage resp = await client.SendAsync(req);
            sw.Stop();
            if (resp.StatusCode == HttpStatusCode.Forbidden || resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                Throttler?.RecordFailure(Name, (int)resp.StatusCode);
                lock (stateLock)
                {
                    blockedUntilUtc = DateTime.UtcNow.AddMinutes(30);
                }
                BotLog.Write($"2dehands.be returned {(int)resp.StatusCode}: pausing 2dehands checks for 30 min.");
                return (picked.Query, empty);
            }

            if (!resp.IsSuccessStatusCode)
            {
                Throttler?.RecordFailure(Name, (int)resp.StatusCode);
                return (picked.Query, empty);
            }

            Throttler?.RecordSuccess(Name, sw.ElapsedMilliseconds);
            string json = await resp.Content.ReadAsStringAsync();
            List<Listing> parsed = ParseJson(json);
            Health?.RecordParse(Name, (int)resp.StatusCode, json.Length, parsed.Count, json);
            return (picked.Query, FilterNewForQuery(picked.Query, parsed));
        }
        catch (Exception ex)
        {
            BotLog.Write($"2dehands.be fetch failed ({picked.Query}): {ex.Message}");
            return (picked.Query, empty);
        }
    }

    public static List<Listing> ParseJson(string json)
    {
        List<Listing> ads = new List<Listing>();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("listings", out JsonElement listingsEl) ||
                listingsEl.ValueKind != JsonValueKind.Array)
            {
                return ads;
            }

            foreach (JsonElement item in listingsEl.EnumerateArray())
            {
                try
                {
                    Listing ad = Listing.FromJson(item);
                    if (string.IsNullOrWhiteSpace(ad.Id) || string.IsNullOrWhiteSpace(ad.Title))
                    {
                        continue;
                    }

                    // Skip sponsored / commercial "a..." ads (same convention as Marktplaats)
                    if (ad.Id.StartsWith("a", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    ad.Id = "2dh-" + ad.Id;
                    ad.Source = "2dehands.be";
                    if (!string.IsNullOrWhiteSpace(ad.Link) && !ad.Link.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    {
                        ad.Link = ad.Link.StartsWith("/", StringComparison.Ordinal)
                            ? "https://www.2dehands.be" + ad.Link
                            : "https://www.2dehands.be/" + ad.Link;
                    }
                    if (string.IsNullOrWhiteSpace(ad.City) ||
                        ad.City.Equals("Onbekend", StringComparison.OrdinalIgnoreCase))
                    {
                        ad.City = "België (BE)";
                    }
                    else if (!ad.City.EndsWith("(BE)", StringComparison.OrdinalIgnoreCase))
                    {
                        ad.City += " (BE)";
                    }

                    ads.Add(ad);
                }
                catch
                {
                    // Skip single malformed listing without discarding the rest of the batch
                }
            }
        }
        catch (Exception ex)
        {
            BotLog.Write($"Couldn't parse 2dehands.be JSON: {ex.Message}");
        }

        return ads;
    }

    private SearchRule? PickDueRuleUnlocked(IReadOnlyList<SearchRule> rules, TimeSpan perQueryInterval, DateTime nowUtc)
    {
        SearchRule? best = null;
        DateTime oldest = DateTime.MaxValue;

        foreach (SearchRule rule in rules)
        {
            DateTime last = lastCheckPerQueryUtc.GetValueOrDefault(rule.Query, DateTime.MinValue);
            TimeSpan wait = rule.Urgent ? TimeSpan.FromSeconds(Math.Max(90, perQueryInterval.TotalSeconds / 2)) : perQueryInterval;
            if (nowUtc - last >= wait && last < oldest)
            {
                oldest = last;
                best = rule;
            }
        }

        return best;
    }

    private List<Listing> FilterNewForQuery(string query, List<Listing> parsed) => Seen.FilterNew(query, parsed);
}
