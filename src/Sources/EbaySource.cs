using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MarktplaatsNotifier;

public class EbayQuotaState
{
    public string QuotaDay { get; set; } = "";
    public int CallsToday { get; set; }
    public int ApiLimit { get; set; }
    public int ApiRemaining { get; set; } = -1;
    public DateTime ApiResetUtc { get; set; } = DateTime.MinValue;
    public DateTime LastSyncedUtc { get; set; } = DateTime.MinValue;
}

public class EbayAuctionReminder
{
    public string UserChatId { get; set; } = "";
    public string ListingId { get; set; } = "";
    public string Title { get; set; } = "";
    public string PriceText { get; set; } = "";
    public string Link { get; set; } = "";
    public string MatchedSearch { get; set; } = "";
    public DateTime EndsAtUtc { get; set; } = DateTime.MinValue;
}

// Polls eBay.de via the official eBay Browse API (Buy It Now + optional Auctions-only mode, shipping to NL).
// Designed for parts/components searches flagged with 'ebay' or 'auction'; shipping cost is counted into ad.Price.
public class EbaySource : IListingSource
{
    public string Name => "eBay.de";
    public bool IsEnabledFor(BotSettings settings) => settings.EnableEbay && IsConfigured;
    public DomainThrottler? Throttler { get; set; }
    public string HealthSummary
    {
        get
        {
            if (!IsConfigured)
            {
                return "unconfigured";
            }

            DateTime blocked;
            lock (stateLock)
            {
                blocked = blockedUntil;
            }
            if (DateTime.Now < blocked)
            {
                return $"paused until {blocked:HH:mm}";
            }
            if (Throttler?.IsCoolingDown(Name) == true)
            {
                return "throttled";
            }
            return $"{CallsToday}/{maxDailyCalls} safe ({SafeCallsRemaining} left)";
        }
    }
    private const string TokenEndpoint = "https://api.ebay.com/identity/v1/oauth2/token";
    private const string SearchEndpoint = "https://api.ebay.com/buy/browse/v1/item_summary/search";
    private const string AnalyticsRateLimitEndpoint = "https://api.ebay.com/developer/analytics/v1_beta/rate_limit?api_name=browse";
    private const string BrowseScope = "https://api.ebay.com/oauth/api_scope";
    // Hard safety cap: leaves a 600-call buffer under eBay's 5,000/day free Browse API limit so we NEVER hit 5,000.
    public const int DefaultMaxDailyCalls = 4400;
    public const int HardApiRemainingFloor = 600;
    public const int DefaultAuctionWindowHours = 6;
    private static readonly TimeZoneInfo EbayQuotaTimeZone = ResolvePacificTimeZone();

    private string clientId;
    private string clientSecret;
    private readonly int maxDailyCalls;
    private readonly object stateLock = new object();
    private readonly SemaphoreSlim tokenRefreshGate = new SemaphoreSlim(1, 1);

    private string accessToken = "";
    private DateTime tokenExpiresAt = DateTime.MinValue;
    private DateTime lastFetch = DateTime.MinValue;
    private DateTime blockedUntil = DateTime.MinValue;
    private DateTime lastQuotaSaveUtc = DateTime.MinValue;
    private int callsSinceQuotaSave = 0;
    private DateOnly callsDate = CurrentEbayQuotaDayUtc(DateTime.UtcNow);
    private int callsToday = 0;
    private int apiLimit = 5000;
    private int apiRemaining = -1;
    private DateTime apiResetUtc = DateTime.MinValue;
    private DateTime lastAnalyticsSyncUtc = DateTime.MinValue;
    private bool quotaCapLogged = false;
    private string quotaFilePath = "";

    private int lastSlotCount = 0;
    private int lastCategorySlotCount = 0;
    private int lastUnmappedSlotCount = 0;

    private readonly Dictionary<string, DateTime> lastCheckPerQuery =
        new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> emptyStreakPerSlot =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, EbayAuctionReminder> auctionReminders =
        new Dictionary<string, EbayAuctionReminder>(StringComparer.OrdinalIgnoreCase);
    // Per-search memory of returned IDs; persisted by Program so restarts don't go quiet.
    public QuerySeenCache Seen { get; } = new QuerySeenCache();

    // Tracks an alerted eBay auction so we can send a second "last-call" alert ~10 min before it ends.
    public void TrackAuctionReminder(string userChatId, Listing ad, DateTime? utcNowOverride = null)
    {
        if (string.IsNullOrWhiteSpace(userChatId) || !ad.IsAuction || ad.AuctionEndsAtUtc == DateTime.MinValue)
        {
            return;
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        // Only queue a ~10 min reminder if the auction still has >12 minutes left when initially alerted
        if (ad.AuctionEndsAtUtc <= utcNow.AddMinutes(12))
        {
            return;
        }

        string key = $"{userChatId}|{ad.Id}";
        lock (stateLock)
        {
            if (auctionReminders.Count > 500)
            {
                List<string> expired = auctionReminders
                    .Where(kv => kv.Value.EndsAtUtc <= utcNow)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (string k in expired)
                {
                    auctionReminders.Remove(k);
                }
            }

            auctionReminders[key] = new EbayAuctionReminder
            {
                UserChatId = userChatId,
                ListingId = ad.Id,
                Title = ad.Title,
                PriceText = ad.PriceText,
                Link = ad.Link,
                MatchedSearch = ad.MatchedSearch,
                EndsAtUtc = ad.AuctionEndsAtUtc
            };
        }
    }

    // Pops any tracked auctions whose ending time is within leadMinutes (default 10 min) and drops expired ones.
    public List<EbayAuctionReminder> PopDueAuctionReminders(DateTime? utcNowOverride = null, int leadMinutes = 10)
    {
        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        List<EbayAuctionReminder> due = new List<EbayAuctionReminder>();
        List<string> toRemove = new List<string>();

        lock (stateLock)
        {
            foreach (var kv in auctionReminders)
            {
                TimeSpan remaining = kv.Value.EndsAtUtc - utcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    toRemove.Add(kv.Key);
                }
                else if (remaining <= TimeSpan.FromMinutes(leadMinutes))
                {
                    due.Add(kv.Value);
                    toRemove.Add(kv.Key);
                }
            }

            foreach (string key in toRemove)
            {
                auctionReminders.Remove(key);
            }
        }

        return due;
    }

    public bool IsConfigured
    {
        get { lock (stateLock) { return clientId != "" && clientSecret != ""; } }
    }

    // Masked App ID for status messages, e.g. "Mustafa-Mar…-PRD-1a2b".
    public string MaskedClientId
    {
        get { lock (stateLock) { return MaskKey(clientId); } }
    }

    public static string MaskKey(string key)
    {
        key = (key ?? "").Trim();
        if (key == "")
        {
            return "(none)";
        }

        return key.Length <= 8 ? new string('•', key.Length) : key.Substring(0, 4) + "…" + key.Substring(key.Length - 4);
    }

    public int CallsToday
    {
        get
        {
            lock (stateLock)
            {
                RolloverDayUnlocked(DateTime.UtcNow);
                return callsToday;
            }
        }
    }

    public int MaxDailyCalls => maxDailyCalls;

    public int SafeCallsRemaining
    {
        get
        {
            lock (stateLock)
            {
                DateTime utcNow = DateTime.UtcNow;
                RolloverDayUnlocked(utcNow);
                int localLeft = Math.Max(0, maxDailyCalls - callsToday);
                if (apiRemaining >= 0 && (apiResetUtc == DateTime.MinValue || utcNow < apiResetUtc))
                {
                    int apiLeft = Math.Max(0, apiRemaining - HardApiRemainingFloor);
                    return Math.Min(localLeft, apiLeft);
                }
                return localLeft;
            }
        }
    }

    public int ApiRemaining
    {
        get { lock (stateLock) { RolloverDayUnlocked(DateTime.UtcNow); return apiRemaining; } }
    }

    public int ApiLimit
    {
        get { lock (stateLock) { return apiLimit; } }
    }

    public DateTime ResetAtUtc
    {
        get
        {
            lock (stateLock)
            {
                DateTime utcNow = DateTime.UtcNow;
                RolloverDayUnlocked(utcNow);
                return apiResetUtc > utcNow ? apiResetUtc : NextEbayResetUtc(utcNow);
            }
        }
    }

    public int LastSlotCount { get { lock (stateLock) { return lastSlotCount; } } }
    public int LastCategorySlotCount { get { lock (stateLock) { return lastCategorySlotCount; } } }
    public int LastUnmappedSlotCount { get { lock (stateLock) { return lastUnmappedSlotCount; } } }

    public EbaySource(string clientId, string clientSecret, int maxDailyCalls = DefaultMaxDailyCalls)
    {
        this.clientId = (clientId ?? "").Trim();
        this.clientSecret = (clientSecret ?? "").Trim();
        this.maxDailyCalls = Math.Clamp(maxDailyCalls, 100, DefaultMaxDailyCalls);
    }

    // eBay Browse API daily quotas reset at midnight US Pacific Time (America/Los_Angeles = 08:00 UTC PST / 07:00 UTC PDT).
    public static DateOnly CurrentEbayQuotaDayUtc(DateTime utcNow)
    {
        DateTime utc = utcNow.Kind == DateTimeKind.Utc ? utcNow : utcNow.ToUniversalTime();
        DateTime pacific = TimeZoneInfo.ConvertTimeFromUtc(utc, EbayQuotaTimeZone);
        return DateOnly.FromDateTime(pacific);
    }

    public static DateTime NextEbayResetUtc(DateTime utcNow)
    {
        DateTime utc = utcNow.Kind == DateTimeKind.Utc ? utcNow : utcNow.ToUniversalTime();
        DateTime pacific = TimeZoneInfo.ConvertTimeFromUtc(utc, EbayQuotaTimeZone);
        DateTime nextMidnightLocal = pacific.Date.AddDays(1);
        return TimeZoneInfo.ConvertTimeToUtc(nextMidnightLocal, EbayQuotaTimeZone);
    }

    public void LoadQuota(string path)
    {
        lock (stateLock)
        {
            quotaFilePath = path;
            if (!File.Exists(path))
            {
                return;
            }

            try
            {
                EbayQuotaState? saved = JsonSerializer.Deserialize<EbayQuotaState>(File.ReadAllText(path));
                if (saved == null)
                {
                    return;
                }

                DateTime utcNow = DateTime.UtcNow;
                DateOnly currentDay = CurrentEbayQuotaDayUtc(utcNow);
                if (DateOnly.TryParse(saved.QuotaDay, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly savedDay) &&
                    savedDay == currentDay)
                {
                    callsDate = savedDay;
                    callsToday = Math.Max(0, saved.CallsToday);
                    if (saved.ApiLimit > 0) apiLimit = saved.ApiLimit;
                    if (saved.ApiResetUtc > utcNow && saved.ApiRemaining >= 0)
                    {
                        apiRemaining = saved.ApiRemaining;
                        apiResetUtc = saved.ApiResetUtc;
                        lastAnalyticsSyncUtc = saved.LastSyncedUtc;
                    }
                    BotLog.Write($"Restored eBay quota state: {callsToday}/{maxDailyCalls} safe cap (resets {ResetAtUtc.ToLocalTime():HH:mm}).");
                }
            }
            catch (Exception ex)
            {
                BotLog.Write($"Couldn't read ebay_quota.json: {ex.Message}");
            }
        }
    }

    public void SaveQuota(string? path = null)
    {
        EbayQuotaState snapshot;
        string targetPath;
        lock (stateLock)
        {
            targetPath = !string.IsNullOrEmpty(path) ? path : quotaFilePath;
            if (string.IsNullOrEmpty(targetPath))
            {
                return;
            }

            DateTime utcNow = DateTime.UtcNow;
            RolloverDayUnlocked(utcNow);
            snapshot = new EbayQuotaState
            {
                QuotaDay = callsDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                CallsToday = callsToday,
                ApiLimit = apiLimit,
                ApiRemaining = apiRemaining,
                ApiResetUtc = apiResetUtc,
                LastSyncedUtc = lastAnalyticsSyncUtc
            };
        }

        try
        {
            string? dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string tmp = targetPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot));
            File.Move(tmp, targetPath, overwrite: true);
        }
        catch
        {
        }
    }

    // Queries eBay's Developer Analytics API (separate quota from Browse API) to sync the real remaining count & reset timestamp.
    public async Task<bool> SyncRateLimitAsync(HttpClient client, bool force = false)
    {
        if (!IsConfigured)
        {
            return false;
        }

        lock (stateLock)
        {
            if (!force && DateTime.UtcNow - lastAnalyticsSyncUtc < TimeSpan.FromMinutes(30))
            {
                return false;
            }
        }

        try
        {
            string? token = await GetAccessTokenAsync(client);
            if (string.IsNullOrEmpty(token))
            {
                return false;
            }

            using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Get, AnalyticsRateLimitEndpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");

            using HttpResponseMessage resp = await client.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
            {
                lock (stateLock)
                {
                    lastAnalyticsSyncUtc = DateTime.UtcNow;
                }
                return false;
            }

            string json = await resp.Content.ReadAsStringAsync();
            if (!ParseAnalyticsRateLimitJson(json, out int limit, out int remaining, out DateTime resetUtc))
            {
                lock (stateLock)
                {
                    lastAnalyticsSyncUtc = DateTime.UtcNow;
                }
                return false;
            }

            lock (stateLock)
            {
                DateTime utcNow = DateTime.UtcNow;
                RolloverDayUnlocked(utcNow);
                apiLimit = limit;
                apiRemaining = remaining;
                apiResetUtc = resetUtc;
                lastAnalyticsSyncUtc = utcNow;
                int usedOnEbay = Math.Max(0, limit - remaining);
                if (usedOnEbay > callsToday)
                {
                    callsToday = usedOnEbay;
                }
            }

            SaveQuota();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool ParseAnalyticsRateLimitJson(string json, out int limit, out int remaining, out DateTime resetUtc)
    {
        limit = 0;
        remaining = -1;
        resetUtc = DateTime.MinValue;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("rateLimits", out JsonElement rateLimits) ||
                rateLimits.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            int bestRemaining = int.MaxValue;
            int bestLimit = 0;
            DateTime bestReset = DateTime.MinValue;

            foreach (JsonElement api in rateLimits.EnumerateArray())
            {
                string apiName = ReadStr(api, "apiName");
                if (apiName != "" && !apiName.Contains("browse", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!api.TryGetProperty("resources", out JsonElement resources) ||
                    resources.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (JsonElement res in resources.EnumerateArray())
                {
                    if (!res.TryGetProperty("rates", out JsonElement rates) ||
                        rates.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (JsonElement rate in rates.EnumerateArray())
                    {
                        if (!rate.TryGetProperty("limit", out JsonElement limEl) || !limEl.TryGetInt32(out int lim) || lim <= 0)
                        {
                            continue;
                        }
                        if (!rate.TryGetProperty("remaining", out JsonElement remEl) || !remEl.TryGetInt32(out int rem) || rem < 0)
                        {
                            continue;
                        }

                        DateTime parsedReset = DateTime.MinValue;
                        string resetStr = ReadStr(rate, "reset");
                        if (resetStr != "" &&
                            DateTimeOffset.TryParse(resetStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset dto))
                        {
                            parsedReset = dto.UtcDateTime;
                        }

                        // Prefer the strictest daily quota bucket (lowest remaining)
                        if (rem < bestRemaining)
                        {
                            bestRemaining = rem;
                            bestLimit = lim;
                            bestReset = parsedReset;
                        }
                    }
                }
            }

            if (bestLimit > 0 && bestRemaining < int.MaxValue)
            {
                limit = bestLimit;
                remaining = bestRemaining;
                resetUtc = bestReset;
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    // Smart day/night + dynamic budget glide pacing:
    // Daytime (16h): 16s = max 3,600 calls · Nighttime (8h): 60s = max 480 calls -> ~4,080/day total (well under 5,000!).
    // If safe calls remaining drops low relative to hours left until reset, smoothly slows down so eBay never runs dry early.
    public static int GetNightHours(BotSettings settings)
    {
        if (!settings.QuietNightsEnabled || settings.NightStartHour == settings.NightEndHour)
        {
            return 0;
        }

        return (settings.NightEndHour - settings.NightStartHour + 24) % 24;
    }

    // Computes a sustainable daytime polling gap from the configured night window so total planned calls/day
    // stay around ~4,100 (well under the 4,400 safe cap and 5,000 hard eBay limit) even if night hours are shortened or disabled.
    public double RecommendedDaytimeGapSeconds(BotSettings settings)
    {
        int nightHours = GetNightHours(settings);
        int dayHours = Math.Max(1, 24 - nightHours);
        double targetDaily = Math.Min(maxDailyCalls, 4100);
        double nightCalls = nightHours * (3600.0 / 60.0);
        double remainingDayCalls = Math.Max(100.0, targetDaily - nightCalls);
        double gapSec = Math.Ceiling((dayHours * 3600.0) / remainingDayCalls);
        return Math.Clamp(gapSec, 15.0, 60.0);
    }

    public TimeSpan RecommendedGlobalGap(BotSettings settings, DateTime? utcNowOverride = null)
    {
        bool night = Filters.IsNight(settings);
        double baseSec = night ? 60.0 : RecommendedDaytimeGapSeconds(settings);

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        int safeLeft;
        DateTime resetUtc;
        lock (stateLock)
        {
            RolloverDayUnlocked(utcNow);
            int localLeft = Math.Max(0, maxDailyCalls - callsToday);
            safeLeft = apiRemaining >= 0 && (apiResetUtc == DateTime.MinValue || utcNow < apiResetUtc)
                ? Math.Min(localLeft, Math.Max(0, apiRemaining - HardApiRemainingFloor))
                : localLeft;
            resetUtc = apiResetUtc > utcNow ? apiResetUtc : NextEbayResetUtc(utcNow);
        }

        if (safeLeft <= 0)
        {
            return TimeSpan.FromMinutes(5);
        }

        double secondsLeft = Math.Max(60.0, (resetUtc - utcNow).TotalSeconds);
        // Only engage glide pacing if continuing at baseSec would risk finishing the safe budget before reset
        if (safeLeft < 700 || (secondsLeft / baseSec) > safeLeft * 1.05)
        {
            double glideSec = Math.Clamp(secondsLeft / safeLeft, baseSec, 180.0);
            return TimeSpan.FromSeconds(Math.Ceiling(glideSec));
        }

        return TimeSpan.FromSeconds(baseSec);
    }

    public string FormatStatusSummary(BotSettings settings)
    {
        int slots;
        int unmapped;
        int used;
        int safeLeft;
        int liveRem;
        int liveLim;
        DateTime resetLocal;
        lock (stateLock)
        {
            DateTime utcNow = DateTime.UtcNow;
            RolloverDayUnlocked(utcNow);
            slots = lastSlotCount;
            unmapped = lastUnmappedSlotCount;
            used = callsToday;
            liveRem = apiRemaining;
            liveLim = apiLimit;
            int localLeft = Math.Max(0, maxDailyCalls - callsToday);
            safeLeft = apiRemaining >= 0 && (apiResetUtc == DateTime.MinValue || utcNow < apiResetUtc)
                ? Math.Min(localLeft, Math.Max(0, apiRemaining - HardApiRemainingFloor))
                : localLeft;
            DateTime rUtc = apiResetUtc > utcNow ? apiResetUtc : NextEbayResetUtc(utcNow);
            resetLocal = rUtc.ToLocalTime();
        }

        TimeSpan gap = RecommendedGlobalGap(settings);
        string slotPart = slots > 0
            ? $"{slots} slots (~{slots * gap.TotalSeconds / 60.0:0.0}m cycle" + (unmapped > 0 ? $", {unmapped} unmapped" : "") + ") · "
            : "";
        string quotaPart = liveRem >= 0
            ? $"{used}/{maxDailyCalls} safe ({liveRem}/{liveLim} left on eBay, resets {resetLocal:HH:mm})"
            : $"{used}/{maxDailyCalls} safe ({safeLeft} buffer left, resets {resetLocal:HH:mm})";
        return $"🇩🇪 eBay.de: {slotPart}{quotaPart}";
    }

    // Loads EBAY_CLIENT_ID and EBAY_CLIENT_SECRET from environment variables or secrets.txt
    // (supports KEY=VALUE lines anywhere in secrets.txt, or positional lines 5 & 6).
    public static (string ClientId, string ClientSecret) LoadCredentials(string secretsPath)
    {
        string envId = (Environment.GetEnvironmentVariable("EBAY_CLIENT_ID") ?? "").Trim();
        string envSecret = (Environment.GetEnvironmentVariable("EBAY_CLIENT_SECRET") ?? "").Trim();
        if (envId != "" && envSecret != "")
        {
            return (envId, envSecret);
        }

        if (!File.Exists(secretsPath))
        {
            return ("", "");
        }

        try
        {
            string[] lines = File.ReadAllLines(secretsPath);
            string fileId = "";
            string fileSecret = "";
            List<string> positionalExtras = new List<string>();

            for (int i = 4; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line == "" || line.StartsWith('#'))
                {
                    continue;
                }

                if (line.StartsWith("EBAY_CLIENT_ID=", StringComparison.OrdinalIgnoreCase))
                {
                    fileId = line.Substring("EBAY_CLIENT_ID=".Length).Trim();
                }
                else if (line.StartsWith("EBAY_CLIENT_SECRET=", StringComparison.OrdinalIgnoreCase))
                {
                    fileSecret = line.Substring("EBAY_CLIENT_SECRET=".Length).Trim();
                }
                else if (!line.Contains('='))
                {
                    positionalExtras.Add(line);
                }
            }

            if (fileId == "" && fileSecret == "" && positionalExtras.Count >= 2)
            {
                fileId = positionalExtras[0];
                fileSecret = positionalExtras[1];
            }

            return (envId != "" ? envId : fileId, envSecret != "" ? envSecret : fileSecret);
        }
        catch
        {
            return ("", "");
        }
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

        DateTime blockedSnapshot;
        DateTime lastFetchSnapshot;
        lock (stateLock)
        {
            blockedSnapshot = blockedUntil;
            lastFetchSnapshot = lastFetch;
        }

        if (!IsConfigured || rules.Count == 0 || DateTime.Now < blockedSnapshot ||
            Throttler?.IsCoolingDown(Name) == true || DateTime.Now - lastFetchSnapshot < effectiveGap)
        {
            return ("", empty);
        }

        List<SearchRule> slots = BuildFetchSlots(rules);
        int catSlots = slots.Count(s => TryGetSlotCategory(s.Query, out _) || TryGetAuctionSlotCategory(s.Query, out _));
        int unmappedSlots = slots.Count - catSlots;
        bool quotaBlocked = false;
        bool shouldLogCap = false;
        DateTime resetLocalForLog = DateTime.Now;
        int usedForLog = 0;

        lock (stateLock)
        {
            lastSlotCount = slots.Count;
            lastCategorySlotCount = catSlots;
            lastUnmappedSlotCount = unmappedSlots;

            DateTime utcNow = DateTime.UtcNow;
            RolloverDayUnlocked(utcNow);
            bool hitLocalCap = callsToday >= maxDailyCalls;
            bool hitApiFloor = apiRemaining >= 0 && (apiResetUtc == DateTime.MinValue || utcNow < apiResetUtc) && apiRemaining <= HardApiRemainingFloor;
            if (hitLocalCap || hitApiFloor)
            {
                quotaBlocked = true;
                if (!quotaCapLogged)
                {
                    quotaCapLogged = true;
                    shouldLogCap = true;
                    usedForLog = callsToday;
                    DateTime rUtc = apiResetUtc > utcNow ? apiResetUtc : NextEbayResetUtc(utcNow);
                    resetLocalForLog = rUtc.ToLocalTime();
                }
            }
        }

        if (quotaBlocked)
        {
            if (shouldLogCap)
            {
                BotLog.Write($"eBay.de safety cap reached ({usedForLog}/{maxDailyCalls}, 600-call buffer protected) — pausing until eBay reset at {resetLocalForLog:HH:mm}.");
            }
            return ("", empty);
        }

        SearchRule? picked = PickDueRule(slots, perQueryInterval);
        if (picked == null)
        {
            return ("", empty);
        }

        lock (stateLock)
        {
            lastFetch = DateTime.Now;
            lastCheckPerQuery[picked.Query] = DateTime.Now;
        }

        // Periodically sync real remaining quota & reset time from eBay Developer Analytics API (every 30 min, separate quota)
        await SyncRateLimitAsync(client, force: false);
        if (SafeCallsRemaining <= 0)
        {
            return ("", empty);
        }

        try
        {
            string? token = await GetAccessTokenAsync(client);
            if (string.IsNullOrEmpty(token))
            {
                return (picked.Query, empty);
            }

            string url = BuildSearchRequestUrl(picked);

            using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.TryAddWithoutValidation("X-EBAY-C-MARKETPLACE-ID", "EBAY_DE");
            req.Headers.TryAddWithoutValidation("Accept", "application/json");

            long reqStart = Environment.TickCount64;
            using HttpResponseMessage resp = await client.SendAsync(req);
            long elapsedMs = Environment.TickCount64 - reqStart;

            bool shouldSaveQuota = false;
            lock (stateLock)
            {
                DateTime utcNow = DateTime.UtcNow;
                RolloverDayUnlocked(utcNow);
                callsToday++;
                if (apiRemaining > 0)
                {
                    apiRemaining--;
                }
                callsSinceQuotaSave++;
                if (callsSinceQuotaSave >= 10 || utcNow - lastQuotaSaveUtc >= TimeSpan.FromSeconds(60))
                {
                    callsSinceQuotaSave = 0;
                    lastQuotaSaveUtc = utcNow;
                    shouldSaveQuota = true;
                }
            }
            if (shouldSaveQuota)
            {
                SaveQuota();
            }

            EventLog.Write("request", new
            {
                source = "eBay.de",
                kind = picked.EbayAuction ? "auction_search" : "search",
                status = (int)resp.StatusCode,
                ms = elapsedMs
            });

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                lock (stateLock)
                {
                    accessToken = "";
                    tokenExpiresAt = DateTime.MinValue;
                }
                BotLog.Write("eBay.de OAuth token rejected (401); will refresh on next check.");
                return (picked.Query, empty);
            }

            if (resp.StatusCode == HttpStatusCode.TooManyRequests || resp.StatusCode == HttpStatusCode.Forbidden)
            {
                Throttler?.RecordFailure(Name, (int)resp.StatusCode);
                lock (stateLock)
                {
                    blockedUntil = DateTime.Now.AddMinutes(30);
                }
                BotLog.Write($"eBay.de returned {(int)resp.StatusCode}: pausing eBay checks for 30 min.");
                return (picked.Query, empty);
            }

            if (!resp.IsSuccessStatusCode)
            {
                Throttler?.RecordFailure(Name, (int)resp.StatusCode);
                return (picked.Query, empty);
            }

            Throttler?.RecordSuccess(Name, elapsedMs);
            string json = await resp.Content.ReadAsStringAsync();
            List<Listing> parsed = ParseBrowseJson(json)
                .Where(ad => IsEuCountry(ad.CountryCode))
                .ToList();
            List<Listing> fresh = FilterNewForQuery(picked.Query, parsed);
            RecordSlotActivity(picked.Query, fresh.Count > 0);
            return (picked.Query, fresh);
        }
        catch (Exception ex)
        {
            BotLog.Write($"eBay.de fetch failed ({picked.Query}): {ex.Message}");
            return (picked.Query, empty);
        }
    }

    public static string BuildSearchRequestUrl(SearchRule picked, DateTime? utcNowOverride = null)
    {
        if (picked.EbayAuction)
        {
            int windowHours = picked.EbayAuctionHours > 0 ? picked.EbayAuctionHours : DefaultAuctionWindowHours;
            DateTime cutoffUtc = (utcNowOverride ?? DateTime.UtcNow).AddHours(windowHours);
            string endRange = $"[..{cutoffUtc:yyyy-MM-ddTHH:mm:ssZ}]";
            string filter = $"buyingOptions:{{AUCTION}},deliveryCountry:NL,itemEndDate:{endRange}";
            if (picked.MaxPrice > 0)
            {
                filter += $",price:[..{picked.MaxPrice}],priceCurrency:EUR";
            }

            if (TryGetAuctionSlotCategory(picked.Query, out string aucCat))
            {
                return $"{SearchEndpoint}?category_ids={aucCat}&filter={Uri.EscapeDataString(filter)}&sort=endingSoonest&limit=200";
            }

            string aucQuery = TryGetAuctionSlotQuery(picked.Query, out string stripped) ? stripped : picked.Query;
            return $"{SearchEndpoint}?q={Uri.EscapeDataString(aucQuery)}&filter={Uri.EscapeDataString(filter)}&sort=endingSoonest&limit=20";
        }

        string binFilter = "buyingOptions:{FIXED_PRICE},deliveryCountry:NL";
        if (picked.MaxPrice > 0)
        {
            binFilter += $",price:[..{picked.MaxPrice}],priceCurrency:EUR";
        }

        if (TryGetSlotCategory(picked.Query, out string slotCategory))
        {
            // Category firehose: the newest 200 listings of the whole category in one call,
            // matched to your searches afterwards. One call covers every search in that category.
            return $"{SearchEndpoint}?category_ids={slotCategory}&filter={Uri.EscapeDataString(binFilter)}&sort=newlyListed&limit=200";
        }

        return $"{SearchEndpoint}?q={Uri.EscapeDataString(picked.Query)}&filter={Uri.EscapeDataString(binFilter)}&sort=newlyListed&limit=20";
    }

    public static List<Listing> ParseBrowseJson(string json)
    {
        List<Listing> ads = new List<Listing>();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("itemSummaries", out JsonElement summaries) ||
                summaries.ValueKind != JsonValueKind.Array)
            {
                return ads;
            }

            foreach (JsonElement item in summaries.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string rawId = ReadStr(item, "itemId");
                string title = ReadStr(item, "title");
                string webUrl = ReadStr(item, "itemWebUrl");
                if (rawId == "" || title == "" || webUrl == "")
                {
                    continue;
                }

                bool hasAuctionOption = false;
                if (item.TryGetProperty("buyingOptions", out JsonElement buyOpts) && buyOpts.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement bo in buyOpts.EnumerateArray())
                    {
                        if (bo.ValueKind == JsonValueKind.String &&
                            string.Equals(bo.GetString(), "AUCTION", StringComparison.OrdinalIgnoreCase))
                        {
                            hasAuctionOption = true;
                            break;
                        }
                    }
                }

                bool hasCurrentBid = TryReadMoneyEur(item, "currentBidPrice", out double currentBidPrice) && currentBidPrice > 0;
                bool isAuction = hasAuctionOption || hasCurrentBid;

                double itemPrice;
                if (isAuction && hasCurrentBid)
                {
                    itemPrice = currentBidPrice;
                }
                else if (!TryReadMoneyEur(item, "price", out itemPrice) || itemPrice <= 0)
                {
                    continue;
                }

                int bidCount = 0;
                if (item.TryGetProperty("bidCount", out JsonElement bcEl) &&
                    bcEl.ValueKind == JsonValueKind.Number && bcEl.TryGetInt32(out int parsedBids) && parsedBids > 0)
                {
                    bidCount = parsedBids;
                }

                DateTime auctionEndsAtUtc = DateTime.MinValue;
                string endStr = ReadStr(item, "itemEndDate");
                if (endStr != "" &&
                    DateTimeOffset.TryParse(endStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset endDto))
                {
                    auctionEndsAtUtc = endDto.UtcDateTime;
                }

                double shippingCost = 0;
                bool hasShippingInfo = false;
                if (item.TryGetProperty("shippingOptions", out JsonElement shipOpts) &&
                    shipOpts.ValueKind == JsonValueKind.Array && shipOpts.GetArrayLength() > 0)
                {
                    double cheapestShip = double.MaxValue;
                    foreach (JsonElement opt in shipOpts.EnumerateArray())
                    {
                        if (opt.TryGetProperty("shippingCost", out JsonElement scEl) &&
                            TryReadMoneyEurElement(scEl, out double sc))
                        {
                            hasShippingInfo = true;
                            if (sc < cheapestShip)
                            {
                                cheapestShip = sc;
                            }
                        }
                        else if (ReadStr(opt, "shippingCostType").Equals("FREE", StringComparison.OrdinalIgnoreCase))
                        {
                            hasShippingInfo = true;
                            cheapestShip = 0;
                        }
                    }

                    if (cheapestShip < double.MaxValue)
                    {
                        shippingCost = cheapestShip;
                    }
                }

                double totalPrice = Math.Round(itemPrice + shippingCost, 2);
                string priceText;
                if (isAuction)
                {
                    priceText = shippingCost > 0
                        ? $"{Listing.FormatEuro(totalPrice)} (bod {Listing.FormatEuro(itemPrice)} + {Listing.FormatEuro(shippingCost)} verz.)"
                        : (hasShippingInfo ? $"{Listing.FormatEuro(itemPrice)} (bod, gratis verz.)" : $"{Listing.FormatEuro(itemPrice)} (bod)");
                }
                else
                {
                    priceText = shippingCost > 0
                        ? $"{Listing.FormatEuro(totalPrice)} ({Listing.FormatEuro(itemPrice)} + {Listing.FormatEuro(shippingCost)} verz.)"
                        : (hasShippingInfo ? $"{Listing.FormatEuro(itemPrice)} (gratis verz.)" : Listing.FormatEuro(itemPrice));
                }

                string photo = "";
                if (item.TryGetProperty("image", out JsonElement imgEl) && imgEl.ValueKind == JsonValueKind.Object)
                {
                    photo = ReadStr(imgEl, "imageUrl");
                }

                const string sellerName = "eBay seller";
                double sellerRating = -1;
                int sellerReviews = -1;
                if (item.TryGetProperty("seller", out JsonElement sellerEl) && sellerEl.ValueKind == JsonValueKind.Object)
                {
                    // Seller username is deliberately NOT stored: the eBay keyset is exempt from
                    // Marketplace Account Deletion because the bot keeps no eBay user data.
                    // Only the anonymous feedback numbers below are used.
                    if (sellerEl.TryGetProperty("feedbackScore", out JsonElement fsEl) &&
                        fsEl.ValueKind == JsonValueKind.Number && fsEl.TryGetInt32(out int fs))
                    {
                        sellerReviews = fs;
                    }
                    if (double.TryParse(ReadStr(sellerEl, "feedbackPercentage"), NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                    {
                        sellerRating = Math.Round(pct / 20.0, 1); // 0-100% mapped to 0-5.0 scale
                    }
                }

                string city = "Deutschland (DE)";
                string country = "DE";
                if (item.TryGetProperty("itemLocation", out JsonElement locEl) && locEl.ValueKind == JsonValueKind.Object)
                {
                    string c = ReadStr(locEl, "city");
                    string cc = ReadStr(locEl, "country");
                    if (cc != "") country = cc.ToUpperInvariant();
                    city = c != "" ? $"{c} ({country})" : country;
                }

                DateTime postedAt = DateTime.MinValue;
                string createdStr = ReadStr(item, "itemCreationDate");
                if (createdStr != "" &&
                    DateTimeOffset.TryParse(createdStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset dto))
                {
                    postedAt = dto.LocalDateTime;
                }

                string condition = ReadStr(item, "condition");
                // Clean short stable ID (eBay REST IDs look like "v1|123456789012|0")
                string cleanId = rawId.Contains('|') ? rawId.Split('|')[1] : rawId;

                string kindLabel = isAuction ? "eBay.de Auction" : "eBay.de Buy It Now";
                ads.Add(new Listing
                {
                    Id = "ebay-" + cleanId,
                    Source = "eBay.de",
                    Title = title,
                    Description = condition != "" ? $"{kindLabel} · {condition}" : kindLabel,
                    Price = totalPrice,
                    EstimatedShipping = shippingCost,
                    PriceType = isAuction ? "AUCTION" : "FIXED",
                    PriceText = priceText,
                    IsAuction = isAuction,
                    AuctionEndsAtUtc = auctionEndsAtUtc,
                    BidCount = bidCount,
                    HighestBid = isAuction ? itemPrice : 0,
                    Condition = condition,
                    City = city,
                    CountryCode = country,
                    Delivery = shippingCost > 0
                        ? $"Verzenden naar NL ({Listing.FormatEuro(shippingCost)})"
                        : "Verzenden naar NL",
                    CanShip = true,
                    SellerName = sellerName,
                    SellerRating = sellerRating,
                    SellerReviewCount = sellerReviews,
                    SellerType = "CONSUMER",
                    Photo = photo,
                    PhotoCount = photo != "" ? 1 : 0,
                    PostedAt = postedAt,
                    Date = createdStr,
                    Link = webUrl
                });
            }
        }
        catch (Exception ex)
        {
            BotLog.Write($"Couldn't parse eBay.de JSON: {ex.Message}");
        }

        return ads;
    }

    private async Task<string?> GetAccessTokenAsync(HttpClient client)
    {
        lock (stateLock)
        {
            if (accessToken != "" && DateTime.UtcNow < tokenExpiresAt)
            {
                return accessToken;
            }
        }

        await tokenRefreshGate.WaitAsync();
        try
        {
            string idSnapshot;
            string secretSnapshot;
            lock (stateLock)
            {
                if (accessToken != "" && DateTime.UtcNow < tokenExpiresAt)
                {
                    return accessToken;
                }
                idSnapshot = clientId;
                secretSnapshot = clientSecret;
            }

            if (idSnapshot == "" || secretSnapshot == "")
            {
                return null;
            }

            string basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{idSnapshot}:{secretSnapshot}"));
            using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["scope"] = BrowseScope
            });

            using HttpResponseMessage resp = await client.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
            {
                BotLog.Write($"eBay OAuth token request failed ({(int)resp.StatusCode}).");
                lock (stateLock)
                {
                    blockedUntil = DateTime.Now.AddMinutes(15);
                }
                return null;
            }

            string json = await resp.Content.ReadAsStringAsync();
            using JsonDocument doc = JsonDocument.Parse(json);
            string tok = ReadStr(doc.RootElement, "access_token");
            int expiresIn = doc.RootElement.TryGetProperty("expires_in", out JsonElement expEl) &&
                            expEl.ValueKind == JsonValueKind.Number && expEl.TryGetInt32(out int secs)
                ? secs
                : 7200;

            if (tok == "")
            {
                return null;
            }

            lock (stateLock)
            {
                accessToken = tok;
                tokenExpiresAt = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 120));
            }
            return tok;
        }
        finally
        {
            tokenRefreshGate.Release();
        }
    }

    // Swap keys at runtime (from Telegram /ebaykeys) without a restart.
    public void UpdateCredentials(string newClientId, string newClientSecret)
    {
        lock (stateLock)
        {
            clientId = (newClientId ?? "").Trim();
            clientSecret = (newClientSecret ?? "").Trim();
            accessToken = "";
            tokenExpiresAt = DateTime.MinValue;
            blockedUntil = DateTime.MinValue;
            apiRemaining = -1;
            apiResetUtc = DateTime.MinValue;
            lastAnalyticsSyncUtc = DateTime.MinValue;
            quotaCapLogged = false;
        }
    }

    // Asks eBay for an OAuth token with the given keys, without touching the live keys.
    public static async Task<(bool Ok, string Error)> TestCredentialsAsync(HttpClient client, string testClientId, string testClientSecret)
    {
        try
        {
            string basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{testClientId.Trim()}:{testClientSecret.Trim()}"));
            using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["scope"] = BrowseScope
            });

            using HttpResponseMessage resp = await client.SendAsync(req);
            if (resp.IsSuccessStatusCode)
            {
                return (true, "");
            }

            string body = await resp.Content.ReadAsStringAsync();
            string reason = "";
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                reason = ReadStr(doc.RootElement, "error_description");
                if (reason == "") reason = ReadStr(doc.RootElement, "error");
            }
            catch (JsonException)
            {
            }

            return (false, $"HTTP {(int)resp.StatusCode}{(reason != "" ? ": " + reason : "")}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    // Writes EBAY_CLIENT_ID / EBAY_CLIENT_SECRET into secrets.txt (line 5 onward), keeping lines 1-4 and any other extras.
    public static void SaveCredentials(string secretsPath, string newClientId, string newClientSecret)
    {
        List<string> lines = File.Exists(secretsPath) ? File.ReadAllLines(secretsPath).ToList() : new List<string>();
        while (lines.Count < 4)
        {
            lines.Add("");
        }

        List<string> result = lines.Take(4).ToList();
        for (int i = 4; i < lines.Count; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.StartsWith("EBAY_CLIENT_ID=", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("EBAY_CLIENT_SECRET=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(lines[i]);
        }

        // Drop old positional key lines (lines without '=') so they can't shadow the new ones.
        result = result.Take(4).Concat(result.Skip(4).Where(l => l.Trim() == "" || l.TrimStart().StartsWith('#') || l.Contains('='))).ToList();

        if (newClientId.Trim() != "" && newClientSecret.Trim() != "")
        {
            result.Add("EBAY_CLIENT_ID=" + newClientId.Trim());
            result.Add("EBAY_CLIENT_SECRET=" + newClientSecret.Trim());
        }

        string temp = secretsPath + ".tmp";
        File.WriteAllLines(temp, result);
        File.Move(temp, secretsPath, overwrite: true);
    }

    // EU only: anything from outside (GB, CH, US, CN, ...) means import VAT + handling fees on top.
    private static readonly HashSet<string> EuCountries = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "AT", "BE", "BG", "HR", "CY", "CZ", "DK", "EE", "FI", "FR", "DE", "GR", "HU", "IE",
        "IT", "LV", "LT", "LU", "MT", "NL", "PL", "PT", "RO", "SK", "SI", "ES", "SE"
    };

    public static bool IsEuCountry(string countryCode) => EuCountries.Contains((countryCode ?? "").Trim());

    // Marktplaats subcategory -> eBay.de category (same IDs as the eBay.de browse pages, e.g. ebay.de/b/.../27386).
    // eBay has no category per search otherwise, so "nintendo ds" would also return games.
    private static readonly Dictionary<int, string> EbayCategoryBySubCategory = new Dictionary<int, string>
    {
        [353] = "27386",   // Videokaarten -> Grafik-/Videokarten
        [343] = "164",     // Processors -> CPUs/Prozessoren
        [331] = "170083",  // Werkgeheugen -> Arbeitsspeicher (RAM)
        [344] = "170083",  // Laptop-geheugen (SO-DIMM) -> Arbeitsspeicher (RAM)
        [333] = "175669",  // SSD -> Solid State Drives (SSD)
        [3019] = "42017",  // Voedingen -> Netzteile
        [328] = "179",     // Desktop-pc's (incl. mini PCs) -> PC Desktops & All-in-Ones
        [2954] = "139971", // PlayStation 5 -> Konsolen
        [2955] = "139971", // Xbox Series -> Konsolen
        [2894] = "139971", // PlayStation 4 -> Konsolen
        [2896] = "139971", // Xbox One -> Konsolen
        [1655] = "139971", // Nintendo DS -> Konsolen
        [346] = "139971",  // Game Boy -> Konsolen
        [2801] = "117042"  // Controllers -> Gaming-Controller
    };

    private static readonly Dictionary<string, string> EbayCategoryByCategory = new Dictionary<string, string>
    {
        ["356"] = "139971", // Spelcomputers (no subcategory, e.g. "nintendo switch") -> Konsolen
        ["820"] = "9355"    // Telecommunicatie -> Handys & Smartphones
    };

    // Keyword fallback for searches without a mapped Marktplaats subcategory (e.g. "rtx 4070;300;322;;ebay")
    // so they share existing eBay.de category firehose slots instead of burning individual per-query slots.
    private static readonly (string CategoryId, string[] Keywords)[] KeywordCategoryHints =
    {
        ("27386", new[] { "rtx ", "gtx ", "rx 5", "rx 6", "rx 7", "rx 9", "radeon", "geforce", "videokaart", "gpu", "arc a", "arc b" }),
        ("164", new[] { "ryzen", "core i3", "core i5", "core i7", "core i9", "core ultra", "5600x", "5700x", "5800x", "5900x", "5950x", "7600x", "7700x", "7800x3d", "7950x", "9800x3d", "12400", "12600", "12700", "12900", "13600", "13700", "13900", "14600", "14700", "14900", "processor" }),
        ("170083", new[] { "ddr3", "ddr4", "ddr5", "sodimm", "so-dimm", "werkgeheugen" }),
        ("175669", new[] { "nvme", "m.2", "ssd" }),
        ("1244", new[] { "moederbord", "mainboard", "motherboard", "b450", "b550", "b650", "x570", "x670", "z690", "z790", "am4", "am5", "lga1700" }),
        ("42017", new[] { "voeding", "psu", "rm750", "rm850", "rm1000" }),
        ("80053", new[] { "monitor", "odyssey", "ultragear", "ultrawide", "oled 27", "oled 32", "oled 34" }),
        ("177", new[] { "laptop", "macbook", "thinkpad", "elitebook", "probook", "xps 13", "xps 15", "zenbook" }),
        ("179", new[] { "lenovo tiny", "elitedesk", "optiplex", "prodesk", "nuc", "mac mini", "mini pc", "game pc" }),
        ("9355", new[] { "iphone", "galaxy s2", "galaxy a5", "galaxy a3", "pixel 7", "pixel 8", "pixel 9", "oneplus" }),
        ("171485", new[] { "ipad", "galaxy tab" }),
        ("112529", new[] { "koptelefoon", "airpods", "wh-1000", "wf-1000", "bose qc" }),
        ("42014", new[] { "behuizing", "pc case" }),
        ("131486", new[] { "noctua", "aio ", "waterkoeling", "cpu koeler" }),
        ("56083", new[] { "hdd", "harde schijf", "ironwolf", "wd red" }),
        ("117042", new[] { "dualsense", "joycon", "joy-con", "pro controller", "elite controller" }),
        ("139971", new[] { "ps5", "ps4", "playstation", "xbox", "nintendo switch", "switch lite", "switch oled", "steam deck", "gameboy", "game boy", "nintendo ds", "3ds", "wii u" })
    };

    public static string EbayCategoryFor(SearchRule rule)
    {
        if (rule.SubCategory > 0 && EbayCategoryBySubCategory.TryGetValue(rule.SubCategory, out string? bySub))
        {
            return bySub;
        }

        if (rule.SubCategory <= 0 && EbayCategoryByCategory.TryGetValue(rule.Category ?? "", out string? byCat))
        {
            return byCat;
        }

        return InferEbayCategoryFromQuery(rule.Query);
    }

    public static string InferEbayCategoryFromQuery(string query)
    {
        string q = (query ?? "").Trim().ToLowerInvariant();
        if (q == "")
        {
            return "";
        }

        foreach (var (catId, keywords) in KeywordCategoryHints)
        {
            foreach (string kw in keywords)
            {
                if (q.Contains(kw, StringComparison.Ordinal))
                {
                    return catId;
                }
            }
        }

        return "";
    }

    public const string CategorySlotPrefix = "ebaycat:";
    public const string AuctionCategorySlotPrefix = "ebayauccat:";
    public const string AuctionSlotPrefix = "ebayauc:";

    // Turns your eBay searches into fetch "slots": one per eBay category (all GPU searches share one call,
    // all CPU searches another, ...) plus one per search that has no eBay category (e.g. epyc).
    // Buy It Now and Auctions-only rules get separate slots so each uses its own buyingOptions/sort filter.
    public static List<SearchRule> BuildFetchSlots(IReadOnlyList<SearchRule> rules)
    {
        List<SearchRule> slots = new List<SearchRule>();

        void AddSlotsForMode(IEnumerable<SearchRule> modeRules, bool isAuction)
        {
            string catPrefix = isAuction ? AuctionCategorySlotPrefix : CategorySlotPrefix;
            string queryPrefix = isAuction ? AuctionSlotPrefix : "";

            foreach (var group in modeRules.GroupBy(EbayCategoryFor))
            {
                if (group.Key == "")
                {
                    foreach (var qGroup in group.GroupBy(r => r.Query, StringComparer.OrdinalIgnoreCase))
                    {
                        bool anyUnlim = qGroup.Any(r => r.MaxPrice <= 0);
                        int maxP = anyUnlim ? 0 : (int)Math.Ceiling(qGroup.Max(r => r.MaxPrice) * 1.5);
                        bool slotUrgent = qGroup.Any(r => r.Urgent);
                        int auctionHrs = isAuction
                            ? qGroup.Max(r => r.EbayAuctionHours > 0 ? r.EbayAuctionHours : DefaultAuctionWindowHours)
                            : 0;
                        slots.Add(new SearchRule
                        {
                            Query = queryPrefix + qGroup.First().Query,
                            MaxPrice = maxP,
                            Urgent = slotUrgent,
                            Slow = !slotUrgent && qGroup.All(r => r.Slow),
                            Ebay = true,
                            EbayAuction = isAuction,
                            EbayAuctionHours = auctionHrs
                        });
                    }
                    continue;
                }

                // Price cap for the whole category: the highest max of its searches, +50% headroom for
                // auto-pricing. Each alert is still checked against its own search's max price afterwards.
                bool anyUnlimited = group.Any(r => r.MaxPrice <= 0);
                int maxPrice = anyUnlimited ? 0 : (int)Math.Ceiling(group.Max(r => r.MaxPrice) * 1.5);
                bool catUrgent = group.Any(r => r.Urgent);
                int catAuctionHrs = isAuction
                    ? group.Max(r => r.EbayAuctionHours > 0 ? r.EbayAuctionHours : DefaultAuctionWindowHours)
                    : 0;
                slots.Add(new SearchRule
                {
                    Query = catPrefix + group.Key,
                    MaxPrice = maxPrice,
                    Urgent = catUrgent,
                    Slow = !catUrgent && group.All(r => r.Slow),
                    Ebay = true,
                    EbayAuction = isAuction,
                    EbayAuctionHours = catAuctionHrs
                });
            }
        }

        AddSlotsForMode(rules.Where(r => !r.EbayAuction), isAuction: false);
        AddSlotsForMode(rules.Where(r => r.EbayAuction), isAuction: true);
        return slots;
    }

    public static bool TryGetSlotCategory(string slotQuery, out string category)
    {
        if (slotQuery.StartsWith(CategorySlotPrefix, StringComparison.Ordinal))
        {
            category = slotQuery.Substring(CategorySlotPrefix.Length);
            return true;
        }

        category = "";
        return false;
    }

    public static bool TryGetAuctionSlotCategory(string slotQuery, out string category)
    {
        if (slotQuery.StartsWith(AuctionCategorySlotPrefix, StringComparison.Ordinal))
        {
            category = slotQuery.Substring(AuctionCategorySlotPrefix.Length);
            return true;
        }

        category = "";
        return false;
    }

    public static bool TryGetAuctionSlotQuery(string slotQuery, out string query)
    {
        if (slotQuery.StartsWith(AuctionSlotPrefix, StringComparison.Ordinal))
        {
            query = slotQuery.Substring(AuctionSlotPrefix.Length);
            return true;
        }

        query = "";
        return false;
    }

    // Does an ad fetched for this slot belong to this search?
    public static bool SlotCoversRule(string slotQuery, SearchRule rule)
    {
        if (TryGetAuctionSlotCategory(slotQuery, out string aucCat))
        {
            return rule.EbayAuction && EbayCategoryFor(rule) == aucCat;
        }

        if (TryGetAuctionSlotQuery(slotQuery, out string aucQ))
        {
            return rule.EbayAuction && string.Equals(rule.Query, aucQ, StringComparison.OrdinalIgnoreCase);
        }

        if (rule.EbayAuction)
        {
            return false;
        }

        return TryGetSlotCategory(slotQuery, out string category)
            ? EbayCategoryFor(rule) == category
            : string.Equals(rule.Query, slotQuery, StringComparison.OrdinalIgnoreCase);
    }

    // Urgent searches jump the queue: up to 2 of every 3 eBay calls go to due urgent searches,
    // so they're checked every few minutes instead of waiting their turn behind ~100 normal ones.
    // Every 3rd call still goes to the normal searches so those never starve.
    private const int UrgentCallsPerNormalCall = 2;
    private int urgentStreak;

    // Adaptive dead-category backoff: quiet slots with repeated 0-new-item polls back off gently
    // (up to 4 min normal / 2 min urgent) so hot slots (GPUs, CPUs, Consoles) get polled every ~45-60s
    // within the exact same daily quota.
    public void RecordSlotActivity(string slotQuery, bool hadNewItems)
    {
        lock (stateLock)
        {
            if (hadNewItems)
            {
                emptyStreakPerSlot[slotQuery] = 0;
            }
            else
            {
                int prev = emptyStreakPerSlot.GetValueOrDefault(slotQuery, 0);
                emptyStreakPerSlot[slotQuery] = Math.Min(6, prev + 1);
            }
        }
    }

    public TimeSpan GetAdaptiveSlotInterval(SearchRule rule, TimeSpan baseInterval)
    {
        int streak;
        lock (stateLock)
        {
            streak = emptyStreakPerSlot.GetValueOrDefault(rule.Query, 0);
        }

        double baseSec = rule.Urgent
            ? Math.Max(30.0, baseInterval.TotalSeconds / 2.0)
            : (rule.Slow
                ? Math.Max(180.0, baseInterval.TotalSeconds * 3.0)
                : Math.Max(45.0, baseInterval.TotalSeconds));
        double maxSec = rule.Urgent ? 120.0 : (rule.Slow ? 600.0 : 240.0);
        double mult = streak <= 1 ? 1.0 : Math.Min(4.0, 1.0 + (streak - 1) * 0.65);
        return TimeSpan.FromSeconds(Math.Min(maxSec, baseSec * mult));
    }

    private SearchRule? PickDueRule(IReadOnlyList<SearchRule> rules, TimeSpan perQueryInterval)
    {
        DateTime now = DateTime.Now;
        SearchRule? bestUrgent = null;
        SearchRule? bestNormal = null;
        SearchRule? bestSlow = null;
        DateTime oldestUrgent = DateTime.MaxValue;
        DateTime oldestNormal = DateTime.MaxValue;
        DateTime oldestSlow = DateTime.MaxValue;

        lock (stateLock)
        {
            foreach (SearchRule rule in rules)
            {
                DateTime last = lastCheckPerQuery.GetValueOrDefault(rule.Query, DateTime.MinValue);
                TimeSpan slotWait = GetAdaptiveSlotIntervalUnlocked(rule, perQueryInterval);
                if (now - last < slotWait)
                {
                    continue;
                }

                if (rule.Urgent)
                {
                    if (last < oldestUrgent)
                    {
                        oldestUrgent = last;
                        bestUrgent = rule;
                    }
                }
                else if (rule.Slow)
                {
                    if (last < oldestSlow)
                    {
                        oldestSlow = last;
                        bestSlow = rule;
                    }
                }
                else if (last < oldestNormal)
                {
                    oldestNormal = last;
                    bestNormal = rule;
                }
            }

            SearchRule? bestNonUrgent = bestNormal ?? bestSlow;
            if (bestUrgent != null && (bestNonUrgent == null || urgentStreak < UrgentCallsPerNormalCall))
            {
                urgentStreak++;
                return bestUrgent;
            }

            if (bestNonUrgent != null)
            {
                urgentStreak = 0;
                return bestNonUrgent;
            }

            return null;
        }
    }

    private TimeSpan GetAdaptiveSlotIntervalUnlocked(SearchRule rule, TimeSpan baseInterval)
    {
        int streak = emptyStreakPerSlot.GetValueOrDefault(rule.Query, 0);
        double baseSec = rule.Urgent
            ? Math.Max(30.0, baseInterval.TotalSeconds / 2.0)
            : (rule.Slow
                ? Math.Max(180.0, baseInterval.TotalSeconds * 3.0)
                : Math.Max(45.0, baseInterval.TotalSeconds));
        double maxSec = rule.Urgent ? 120.0 : (rule.Slow ? 600.0 : 240.0);
        double mult = streak <= 1 ? 1.0 : Math.Min(4.0, 1.0 + (streak - 1) * 0.65);
        return TimeSpan.FromSeconds(Math.Min(maxSec, baseSec * mult));
    }

    // Test hook: which search would be fetched next, marking it as checked now.
    public string PickNextQueryForTest(IReadOnlyList<SearchRule> rules, TimeSpan perQueryInterval)
    {
        SearchRule? picked = PickDueRule(rules, perQueryInterval);
        if (picked == null)
        {
            return "";
        }

        lock (stateLock)
        {
            lastCheckPerQuery[picked.Query] = DateTime.Now;
        }
        return picked.Query;
    }

    private List<Listing> FilterNewForQuery(string query, List<Listing> parsed) => Seen.FilterNew(query, parsed);

    private void RolloverDayUnlocked(DateTime utcNow)
    {
        DateOnly today = CurrentEbayQuotaDayUtc(utcNow);
        bool resetByApi = apiResetUtc != DateTime.MinValue && utcNow >= apiResetUtc;
        if (today != callsDate || resetByApi)
        {
            callsDate = today;
            callsToday = 0;
            quotaCapLogged = false;
            if (resetByApi)
            {
                apiRemaining = -1;
                apiResetUtc = DateTime.MinValue;
            }
        }
    }

    private static TimeZoneInfo ResolvePacificTimeZone()
    {
        foreach (string id in new[] { "America/Los_Angeles", "Pacific Standard Time" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch
            {
            }
        }

        return TimeZoneInfo.CreateCustomTimeZone("PST", TimeSpan.FromHours(-8), "Pacific Standard Time", "PST");
    }

    private static string ReadStr(JsonElement obj, string prop)
    {
        return obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? "").Trim()
            : "";
    }

    private static bool TryReadMoneyEur(JsonElement parent, string prop, out double value)
    {
        value = 0;
        if (!parent.TryGetProperty(prop, out JsonElement el) || el.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        return TryReadMoneyEurElement(el, out value);
    }

    private static bool TryReadMoneyEurElement(JsonElement el, out double value)
    {
        value = 0;
        string currency = ReadStr(el, "currency");
        if (currency != "" && !currency.Equals("EUR", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!el.TryGetProperty("value", out JsonElement valEl))
        {
            return false;
        }

        if (valEl.ValueKind == JsonValueKind.Number && valEl.TryGetDouble(out double d))
        {
            value = Math.Max(0, d);
            return true;
        }

        if (valEl.ValueKind == JsonValueKind.String &&
            double.TryParse(valEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double s))
        {
            value = Math.Max(0, s);
            return true;
        }

        return false;
    }
}
