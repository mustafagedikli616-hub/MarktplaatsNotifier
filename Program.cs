using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using MarktplaatsNotifier;

// Offline filter replay CLI (#29): --replay <snapshots.jsonl> <old-searches.txt> <new-searches.txt>
if (args.Length >= 4 && args[0].Equals("--replay", StringComparison.OrdinalIgnoreCase))
{
    List<DecisionSnapshot> snapshots = DecisionSnapshotStore.LoadFromFile(args[1]);
    List<SearchRule> oldRules = SearchList.ParseRulesFromText(File.ReadAllText(args[2]), out _);
    List<SearchRule> newRules = SearchList.ParseRulesFromText(File.ReadAllText(args[3]), out _);
    ReplayOptions replayOpts = new ReplayOptions { Catalog = new ProductCatalog() };
    ReplayReport report = OfflineReplayEngine.Compare(snapshots, oldRules, newRules, replayOpts);
    Console.WriteLine(report.FormatSummary());
    return;
}

bool isHeadless = Console.IsInputRedirected;

AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
{
    Exception error = e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "Unknown unhandled error");
    CrashReporter.RecordCrash(AppFiles.DataDirectory, error, "UnhandledException");
    BotLog.Write("Something went wrong: " + error.Message);
    if (!isHeadless)
    {
        Console.WriteLine("Press Enter to close.");
        Console.ReadLine();
    }
};

TaskScheduler.UnobservedTaskException += (sender, e) =>
{
    // Unobserved task exceptions don't terminate the process; log to crash.log only (no pending restart crash banner).
    CrashReporter.RecordCrash(AppFiles.DataDirectory, e.Exception, "UnobservedTaskException", markPendingRestartAlert: false);
    BotLog.Write("Unobserved task error: " + e.Exception.Message);
    e.SetObserved();
};

void StopWithError(string message)
{
    BotLog.Write(message);
    if (!isHeadless)
    {
        Console.WriteLine("Press Enter to close.");
        Console.ReadLine();
    }

    Environment.Exit(1);
}

SocketsHttpHandler marktplaatsHandler = new SocketsHttpHandler
{
    AutomaticDecompression = DecompressionMethods.All,
    UseCookies = true,
    CookieContainer = new CookieContainer(),
    PooledConnectionLifetime = TimeSpan.FromMinutes(10)
};

HttpClient marktplaatsClient = new HttpClient(marktplaatsHandler)
{
    Timeout = TimeSpan.FromSeconds(25)
};
marktplaatsClient.DefaultRequestHeaders.Add("User-Agent",
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36");
marktplaatsClient.DefaultRequestHeaders.Add("Accept-Language", "nl-NL,nl;q=0.9,en;q=0.8");
marktplaatsClient.DefaultRequestHeaders.Add("Referer", "https://www.marktplaats.nl/");
HttpClient otherSitesClient = new HttpClient(new HttpClientHandler
{
    AutomaticDecompression = DecompressionMethods.All
})
{
    Timeout = TimeSpan.FromSeconds(25)
};
otherSitesClient.DefaultRequestHeaders.Add("User-Agent", "MarktplaatsNotifier/1.0");

// Cookie-free browser-UA client for external sites (Coolblue, Vinted, 2dehands) and image downloads
// so Marktplaats cookies and Referer never leak across sites.
HttpClient browserOtherClient = new HttpClient(new SocketsHttpHandler
{
    AutomaticDecompression = DecompressionMethods.All,
    UseCookies = false,
    PooledConnectionLifetime = TimeSpan.FromMinutes(10)
})
{
    Timeout = TimeSpan.FromSeconds(25)
};
browserOtherClient.DefaultRequestHeaders.Add("User-Agent",
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36");
browserOtherClient.DefaultRequestHeaders.Add("Accept-Language", "nl-NL,nl;q=0.9,en;q=0.8");

// IPv4-first + TCP NoDelay handler for Telegram API so Linux VPS hosts with broken/slow IPv6 routes
// never stall 20-35s on api.telegram.org, and separate poll vs outbound clients never contend.
static SocketsHttpHandler CreateTelegramHandler() => new SocketsHttpHandler
{
    AutomaticDecompression = DecompressionMethods.All,
    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
    ConnectTimeout = TimeSpan.FromSeconds(5),
    ConnectCallback = async (context, cancellationToken) =>
    {
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
        IEnumerable<IPAddress> ordered = addresses.OrderBy(ip => ip.AddressFamily == AddressFamily.InterNetwork ? 0 : 1);
        Exception? lastError = null;
        foreach (IPAddress ip in ordered)
        {
            Socket socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(ip, context.DnsEndPoint.Port, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                socket.Dispose();
                lastError = ex;
            }
        }
        throw lastError ?? new SocketException((int)SocketError.HostNotFound);
    }
};

HttpClient telegramClient = new HttpClient(CreateTelegramHandler())
{
    Timeout = TimeSpan.FromSeconds(15)
};

HttpClient telegramPollClient = new HttpClient(CreateTelegramHandler())
{
    Timeout = TimeSpan.FromSeconds(30)
};

string secretsPath = AppFiles.PathFor("secrets.txt");
long lastUpdateId = 0;

string envToken = (Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN") ?? "").Trim();
string envChatId = (Environment.GetEnvironmentVariable("TELEGRAM_CHAT_ID") ?? "").Trim();
string envPostcode = (Environment.GetEnvironmentVariable("MARKTPLAATS_POSTCODE") ?? "").Trim().ToUpperInvariant().Replace(" ", "");
string envPickupKm = (Environment.GetEnvironmentVariable("MARKTPLAATS_PICKUP_KM") ?? "").Trim();

string token;
string ownerChatId;
string ownerPostcode;
int ownerPickupKm;
bool pickupKmExplicitlyConfigured = false;

if (envToken != "" && envChatId != "" && envPostcode != "" && envPickupKm != "")
{
    token = envToken;
    ownerChatId = envChatId;
    ownerPostcode = envPostcode;
    if (!int.TryParse(envPickupKm, out ownerPickupKm) || ownerPickupKm < 0)
    {
        StopWithError($"MARKTPLAATS_PICKUP_KM (\"{envPickupKm}\") is not a valid whole number (0 or higher).");
    }
    pickupKmExplicitlyConfigured = true;

    if (!File.Exists(secretsPath))
    {
        File.WriteAllLines(secretsPath, new[] { token, ownerChatId, ownerPostcode, ownerPickupKm.ToString(CultureInfo.InvariantCulture) });
    }
}
else
{
    if (!File.Exists(secretsPath))
    {
        if (isHeadless)
        {
            StopWithError(
                "No secrets.txt found and running headless. Mount secrets.txt in the data folder or set TELEGRAM_BOT_TOKEN, TELEGRAM_CHAT_ID, MARKTPLAATS_POSTCODE, and MARKTPLAATS_PICKUP_KM.");
        }

        string newToken = "";
        while (newToken == "")
        {
            Console.Write("Paste your bot token: ");
            string input = (Console.ReadLine() ?? "").Trim();
            if (input == "")
            {
                continue;
            }

            try
            {
                await telegramClient.GetStringAsync($"https://api.telegram.org/bot{input}/getMe");
                newToken = input;
            }
            catch
            {
                Console.WriteLine("That token doesn't work (or there's no internet). Check it and try again.");
            }
        }

        Console.WriteLine("Now open your bot in Telegram and send it any message (like 'hi').");
        Console.WriteLine("Waiting for your message...");

        string newChatId = "";
        while (newChatId == "")
        {
            try
            {
                string updatesJson =
                    await telegramClient.GetStringAsync($"https://api.telegram.org/bot{newToken}/getUpdates");
                using JsonDocument updates = JsonDocument.Parse(updatesJson);

                foreach (JsonElement update in updates.RootElement.GetProperty("result").EnumerateArray())
                {
                    lastUpdateId = update.GetProperty("update_id").GetInt64();
                    if (update.TryGetProperty("message", out JsonElement msg))
                    {
                        newChatId = msg.GetProperty("chat").GetProperty("id").GetInt64().ToString();
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Waiting for Telegram failed ({ex.Message}), retrying...");
            }

            if (newChatId == "")
            {
                await Task.Delay(2000);
            }
        }

        File.WriteAllLines(secretsPath, new[] { newToken, newChatId });
        Console.Clear();
        Console.WriteLine("Setup done! You won't be asked again.");
    }

    string[] secrets = File.ReadAllLines(secretsPath);
    if (secrets.Length < 2)
    {
        StopWithError("secrets.txt is damaged. Delete it and start the app again to redo the setup.");
    }

    token = secrets[0].Trim();
    ownerChatId = secrets[1].Trim();
    if (token == "" || ownerChatId == "")
    {
        StopWithError("secrets.txt has an empty token or chat ID. Delete it and start the app again.");
    }

    if (secrets.Length < 4)
    {
        if (isHeadless)
        {
            StopWithError("secrets.txt is missing postcode/pickup distance (lines 3 and 4).");
        }

        string newPostcode = "";
        while (newPostcode == "")
        {
            Console.Write("Your postcode (like 1234AB): ");
            string input = (Console.ReadLine() ?? "").Trim().ToUpperInvariant().Replace(" ", "");

            if (input.Length == 6 && int.TryParse(input.Substring(0, 4), out _) && char.IsLetter(input[4]) &&
                char.IsLetter(input[5]))
            {
                newPostcode = input;
            }
            else
            {
                Console.WriteLine("That's not a Dutch postcode. Use 4 numbers and 2 letters, like 1234AB.");
            }
        }

        int newPickupKm = -1;
        while (newPickupKm < 0)
        {
            Console.Write("How many km will you travel to pick something up? (Enter = 25, 0 = shipping only): ");
            string input = (Console.ReadLine() ?? "").Trim();
            if (input == "")
            {
                newPickupKm = 25;
            }
            else if (int.TryParse(input, out int km) && km >= 0)
            {
                newPickupKm = km;
            }
            else
            {
                Console.WriteLine("Type a whole number, like 25.");
            }
        }

        pickupKmExplicitlyConfigured = true;
        File.WriteAllLines(secretsPath, new[] { token, ownerChatId, newPostcode, newPickupKm.ToString(CultureInfo.InvariantCulture) });
        secrets = File.ReadAllLines(secretsPath);
    }

    ownerPostcode = secrets[2].Trim().ToUpperInvariant().Replace(" ", "");
    if (!int.TryParse(secrets[3].Trim(), out ownerPickupKm) || ownerPickupKm < 0)
    {
        StopWithError(
            $"Line 4 in secrets.txt (\"{secrets[3].Trim()}\") is not a valid pickup distance. Use a whole number like 25, or delete secrets.txt.");
    }
    pickupKmExplicitlyConfigured = true;
}

RepairHints hints = new RepairHints();
hints.Load();
ProductCatalog productCatalog = new ProductCatalog(AppFiles.DataDirectory);
EventLog.Init(AppFiles.DataDirectory);
DecisionSnapshotStore.Init(AppFiles.DataDirectory, keepDays: 14);
Filters.LoadCustomAliases(AppFiles.DataDirectory);
AdaptiveHtmlExtractor.Init(AppFiles.DataDirectory);
ParserHealthMonitor parserHealth = new ParserHealthMonitor(AppFiles.DataDirectory);
BlindBucketTracker blindBuckets = new BlindBucketTracker();
ProcessedIdStore processedIds = new ProcessedIdStore(AppFiles.DataDirectory);
processedIds.Load();
SellerInfoCache sellerCache = new SellerInfoCache();
NonOwnerRequestTracker nonOwnerReqLimiter = new NonOwnerRequestTracker(BotSettings.DefaultNonOwnerMaxRequestsPerHour);
OwnerPrioritySlotPicker slotPicker = new OwnerPrioritySlotPicker();
DomainThrottler domainThrottler = new DomainThrottler();
domainThrottler.Configure("Marktplaats", minDelayMs: 5000, maxDelayMs: RequestLimiter.MaxDelayMs, initialDelayMs: 5000);
domainThrottler.Configure("eBay.de", minDelayMs: 12000, maxDelayMs: 120000, initialDelayMs: 16000);
domainThrottler.Configure("Vinted", minDelayMs: 18000, maxDelayMs: 120000, initialDelayMs: 25000);
domainThrottler.Configure("Coolblue Tweedekans", minDelayMs: 120000, maxDelayMs: 600000, initialDelayMs: 180000);
domainThrottler.Configure("2dehands.be", minDelayMs: 15000, maxDelayMs: 120000, initialDelayMs: 20000);
domainThrottler.Configure("Tweakers", minDelayMs: 120000, maxDelayMs: 600000, initialDelayMs: 180000);

const int FirehoseBucketThreshold = SearchScheduler.DefaultHotSubCategoryThreshold;
RequestLimiter limiter = new RequestLimiter();
double GetHourlyBudgetUtilization()
{
    int used = limiter.GetHourlyBreakdown().Values.Sum();
    int cap = Math.Max(1, limiter.CurrentMaxRequestsPerHour);
    return used / (double)cap;
}
TweakersSource tweakersSource = new TweakersSource { Health = parserHealth, Throttler = domainThrottler };
TweedehandsSource tweedehandsSource = new TweedehandsSource { Health = parserHealth, Throttler = domainThrottler };
CoolblueSource coolblueSource = new CoolblueSource { Health = parserHealth, Throttler = domainThrottler };
VintedSource vintedSource = new VintedSource { Health = parserHealth, Throttler = domainThrottler };
var (ebayClientId, ebayClientSecret) = EbaySource.LoadCredentials(secretsPath);
EbaySource ebaySource = new EbaySource(ebayClientId, ebayClientSecret) { Throttler = domainThrottler };
long skipDetailsUntilUtcTicks = 0;
bool IsSkippingDetails()
{
    long ticks = Interlocked.Read(ref skipDetailsUntilUtcTicks);
    return ticks > 0 && DateTime.UtcNow.Ticks < ticks;
}
DateTime GetSkipDetailsUntilLocal()
{
    long ticks = Interlocked.Read(ref skipDetailsUntilUtcTicks);
    return ticks > 0 ? new DateTime(ticks, DateTimeKind.Utc).ToLocalTime() : DateTime.MinValue;
}
void PauseDetailsFor(TimeSpan duration)
{
    Interlocked.Exchange(ref skipDetailsUntilUtcTicks, DateTime.UtcNow.Add(duration).Ticks);
}
ConcurrentDictionary<string, RequestGate> tgSendGates = new(StringComparer.Ordinal);
ConcurrentDictionary<string, DateTime> lastTgSendUtc = new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);
DateTime lastWatchFetchUtc = DateTime.MinValue;
DateTime lastUncappedSurveyUtc = DateTime.MinValue;
Dictionary<string, DateTime> lastSurveyPerRuleUtc = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
DateTime startedAt = DateTime.Now;
int errorsInARow = 0;

ConcurrentDictionary<int, string> categoryNames = new ConcurrentDictionary<int, string>();
object searchCacheLock = new object();
Dictionary<string, (DateTime FetchedAtUtc, string Json)> searchCache =
    new Dictionary<string, (DateTime, string)>(StringComparer.OrdinalIgnoreCase);
object watermarkLock = new object();
Dictionary<string, long> newestIdPerCategory = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
Dictionary<string, long> newestIdPerMergedSlot = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
ConcurrentDictionary<string, DateTime> nextCategoryCheckUtc = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
ConcurrentDictionary<string, double> categoryWaitSeconds = new ConcurrentDictionary<string, double>(StringComparer.OrdinalIgnoreCase);
ConcurrentDictionary<string, DateTime> lastOverflowUtcByBucket = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
ConcurrentDictionary<string, DateTime> lastAnyOverflowUtcByBucket = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
ConcurrentDictionary<string, int> lastBucketCapByFeedKey = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

bool IsBucketRecentlyOverflowed(string feedKey)
{
    return !string.IsNullOrWhiteSpace(feedKey) &&
           lastOverflowUtcByBucket.TryGetValue(feedKey, out DateTime lastUtc) &&
           DateTime.UtcNow - lastUtc <= TimeSpan.FromHours(1);
}

HashSet<string> GetRecentlyOverflowedFeedKeys()
{
    DateTime cutoffUtc = DateTime.UtcNow.AddHours(-1);
    HashSet<string> recent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var kv in lastOverflowUtcByBucket)
    {
        if (kv.Value >= cutoffUtc)
        {
            recent.Add(kv.Key);
        }
    }
    return recent;
}

bool settingsFileExistedBeforeInit = File.Exists(Path.Combine(AppFiles.DataDirectory, "settings.json"));

UserSession owner = new UserSession(
    ownerChatId,
    isOwner: true,
    name: "Owner",
    dataDir: AppFiles.DataDirectory,
    token: token,
    postcode: ownerPostcode,
    pickupKm: ownerPickupKm,
    onboardingComplete: true,
    telegramClient: telegramClient,
    marktplaatsClient: browserOtherClient);
owner.Telegram.SetPollClient(telegramPollClient);

if (pickupKmExplicitlyConfigured && !settingsFileExistedBeforeInit)
{
    owner.Settings.PickupKm = ownerPickupKm;
    owner.PickupKm = ownerPickupKm;
    owner.Settings.Save();
}

string ownerLoadError = owner.LoadData();
if (ownerLoadError != "")
{
    StopWithError(ownerLoadError);
}

void ApplyMarktplaatsRateLimit(int maxPerHour)
{
    limiter.SetMaxRequestsPerHour(maxPerHour);
    domainThrottler.Configure("Marktplaats", minDelayMs: limiter.MinDelayMs, maxDelayMs: RequestLimiter.MaxDelayMs, initialDelayMs: limiter.MinDelayMs);
}
ApplyMarktplaatsRateLimit(owner.Settings.MarktplaatsMaxRequestsPerHour);

parserHealth.OnBreakageAlarm = async alarmHtml => await owner.SendNotificationHtmlAsync(alarmHtml);
AdaptiveHtmlExtractor.OnFallbackUsed = async fallbackHtml => await owner.SendNotificationHtmlAsync(fallbackHtml);

string BuildStatusText(UserSession user)
{
    TimeSpan running = DateTime.Now - startedAt;
    var (isPaused, pausedUntil) = user.GetPauseState();
    string state = isPaused
        ? (pausedUntil.HasValue ? $"⏰ snoozed until {pausedUntil.Value:HH:mm}" : "⏸️ paused")
        : "▶️ running";
    string detailsStatus = IsSkippingDetails()
        ? $"\n⚠️ Extra listing details paused until {GetSkipDetailsUntilLocal():HH:mm}"
        : "";
    int effectiveAiLimit = user.AiGrader.GetEffectiveDailyLimit(user.Settings, user.IsOwner);
    string aiStatus = user.Settings.AiEnabled
        ? $"\n🤖 AI: {user.Settings.AiProvider}/{user.Settings.AiModel} ({user.AiGrader.CallsToday}/{effectiveAiLimit} today)"
        : "";
    string keyboardEraStatus = (user.Settings.AiEnabled || user.AiGrader.KeyboardEraChecksToday > 0)
        ? $"\n⌨️ Keyboard era: {user.AiGrader.KeyboardEraChecksToday}/{user.Settings.KeyboardEraDailyLimit} today"
        : "";
    string budgetStatus = user.Settings.IsBudgetActive
        ? $"\n👛 Budget: {Listing.FormatEuro(user.Settings.BudgetEuros)}"
        : "";
    string channelsStatus = $"\n📣 Channels: {user.FormatActiveChannels()}";
    string ebayStatus = ebaySource.IsConfigured && user.Settings.EnableEbay
        ? $"\n{ebaySource.FormatStatusSummary(user.Settings)}"
        : "";
    int pendingDeliveries = user.AlertRetries.Count;
    string retryNote = pendingDeliveries > 0 ? $"\n📬 Awaiting delivery retry · {pendingDeliveries}" : "";
    string pauseNote = DateTime.Now < limiter.PausedUntil
        ? $"\n🛑 Cooling down until {limiter.PausedUntil:HH:mm}"
        : "";
    var speedMedians = user.Stats.GetRecentSourceSpeedMedians(TimeSpan.FromHours(2));
    string alertAgeLine = speedMedians.Count > 0
        ? "\n⏱️ Alert age (last 2h): " + string.Join(" · ", speedMedians
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => $"{kv.Key} {(kv.Value.MedianMin < 1.0 ? "<1m" : $"{kv.Value.MedianMin:0.0}m")} ({kv.Value.Samples})"))
        : "\n⏱️ Alert age (last 2h): no timed alerts yet";
    var pathMedians = user.Stats.GetRecentPathSpeedMedians(TimeSpan.FromHours(2));
    string pathAgeLine = pathMedians.Count > 0
        ? "\n🛣️ Delay by path (2h): " + string.Join(" · ", pathMedians
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => $"{kv.Key} {(kv.Value.MedianMin < 1.0 ? "<1m" : $"{kv.Value.MedianMin:0.0}m")} ({kv.Value.Samples})"))
        : "";
    var todayFeedHealth = owner.Stats.GetTodayCategoryHealth();
    string feedHealthLine = todayFeedHealth.Count > 0
        ? "\n📡 Feed health today: " + string.Join(" · ", todayFeedHealth
            .OrderByDescending(kv => kv.Value.Overflows + kv.Value.Blinds)
            .Take(5)
            .Select(kv => $"{kv.Key} ({kv.Value.Overflows} ov / {kv.Value.Blinds} blind)"))
        : "";
    List<string> degradedSources = parserHealth.GetDegradedSources();
    string parserStatus = degradedSources.Count > 0
        ? $"\n🚨 Parser alarm: {string.Join(", ", degradedSources)}"
        : "";
    PruneStaleBlindBuckets();
    List<string> blindList = blindBuckets.GetBlindSummaries();
    string blindStatus = blindList.Count > 0
        ? $"\n🙈 Blind buckets (keyword mode): {string.Join(", ", blindList)}"
        : "";
    List<string> throttleWarnings = domainThrottler.GetStatusWarnings();
    string throttleStatus = throttleWarnings.Count > 0
        ? $"\n🐢 AutoThrottle: {string.Join(" · ", throttleWarnings)}"
        : "";
    HashSet<string> statusBlindKeys = blindBuckets.GetBlindFeedKeys();
    Dictionary<string, FirehoseBucket> statusCovered = BuildSharedCoveredFirehoseBuckets(statusBlindKeys);
    List<KeywordFetchSlot> statusSlots = SearchScheduler.PlanKeywordSlots(
        user.SearchList.GetRulesSnapshot(),
        user.Settings.FastCategoryMode,
        FirehoseBucketThreshold,
        statusBlindKeys,
        r => user.AutoPrices.GetEffectiveMaxPrice(r),
        statusCovered);
    int directSlots = statusSlots.Count(s => !s.CoveredByFirehose);
    int groupedSlots = statusSlots.Count(s => s.IsGrouped);
    string slotNote = groupedSlots > 0 || user.Settings.FastCategoryMode
        ? $" ({directSlots} direct slots" + (groupedSlots > 0 ? $", {groupedSlots} grouped" : "") + ")"
        : "";
    Dictionary<string, int> reqBreakdown = limiter.GetHourlyBreakdown();
    int fhHr = reqBreakdown.GetValueOrDefault("firehose", 0);
    int kwHr = reqBreakdown.GetValueOrDefault("keyword", 0);
    int detHr = reqBreakdown.GetValueOrDefault("detail", 0);
    int otherHr = reqBreakdown.Where(kv => kv.Key is not ("firehose" or "keyword" or "detail")).Sum(kv => kv.Value);
    string breakdownLine = (fhHr + kwHr + detHr + otherHr) > 0
        ? $"\n📊 Last 1h reqs: firehose {fhHr} · keyword {kwHr} · details {detHr}" + (otherHr > 0 ? $" · other {otherHr}" : "")
        : "";
    return
        $"🤖 Status: {state}\n" +
        $"⏱️ Running for {(int)running.TotalHours} h {running.Minutes} min\n" +
        $"🔎 {user.SearchList.Count} searches{slotNote}, {user.ChecksDone} checks done\n" +
        $"📨 {user.ListingsSent} listings sent · 👀 {user.Watchlist.Count} watched\n" +
        $"📚 {user.History.Count} listings in history · 🚗 pickup ≤ {user.Settings.PickupKm} km\n" +
        $"⚡ {limiter.RequestsPerMinute:0.0} req/min · 🐢 {limiter.DelayMs / 1000.0:0.0}s gap (cap {limiter.CurrentMaxRequestsPerHour}/{limiter.MaxRequestsPerHourCeiling}/h) · 🚫 {limiter.Blocks403Today}x 403 today" +
        breakdownLine +
        alertAgeLine +
        pathAgeLine +
        feedHealthLine +
        retryNote +
        pauseNote +
        channelsStatus +
        budgetStatus +
        aiStatus +
        keyboardEraStatus +
        ebayStatus +
        parserStatus +
        blindStatus +
        throttleStatus +
        detailsStatus;
}

UserManager userManager = null!;

Dictionary<string, FirehoseBucket> BuildSharedCoveredFirehoseBuckets(IReadOnlySet<string>? blindKeys = null)
{
    if (userManager == null)
    {
        return new Dictionary<string, FirehoseBucket>(StringComparer.OrdinalIgnoreCase);
    }

    List<(SearchRule Rule, int EffectiveMax)> allFastWithMax = userManager.AllUsers
        .Where(u => !u.GetPauseState().IsPaused && u.OnboardingComplete && u.Settings.FastCategoryMode)
        .SelectMany(u => u.SearchList.GetRulesSnapshot().Select(r => (r, u.AutoPrices.GetEffectiveMaxPrice(r))))
        .ToList();

    return SearchScheduler.GetCoveredBuckets(allFastWithMax, FirehoseBucketThreshold, blindKeys);
}

void PruneStaleBlindBuckets()
{
    if (userManager == null)
    {
        return;
    }

    List<UserSession> allUsers = userManager.AllUsers.ToList();
    List<(SearchRule Rule, int EffectiveMax)> allFastRules = allUsers
        .Where(u => u.Settings.FastCategoryMode)
        .SelectMany(u => u.SearchList.GetRulesSnapshot().Select(r => (r, u.AutoPrices.GetEffectiveMaxPrice(r))))
        .ToList();

    HashSet<string> validKeys = new HashSet<string>(
        SearchScheduler.PlanFirehoseBuckets(allFastRules, FirehoseBucketThreshold).Select(b => b.FeedKey),
        StringComparer.OrdinalIgnoreCase);

    HashSet<string> blindFirehoseOnly = new HashSet<string>(
        blindBuckets.GetBlindFeedKeys().Where(k => !k.StartsWith("grp:", StringComparison.OrdinalIgnoreCase)),
        StringComparer.OrdinalIgnoreCase);
    Dictionary<string, FirehoseBucket> coveredMap = SearchScheduler.GetCoveredBuckets(allFastRules, FirehoseBucketThreshold, blindFirehoseOnly);

    foreach (UserSession u in allUsers)
    {
        List<KeywordFetchSlot> candidateSlots = SearchScheduler.PlanKeywordSlots(
            u.SearchList.GetRulesSnapshot(),
            u.Settings.FastCategoryMode,
            FirehoseBucketThreshold,
            blindFirehoseOnly,
            r => u.AutoPrices.GetEffectiveMaxPrice(r),
            coveredMap);
        foreach (KeywordFetchSlot s in candidateSlots)
        {
            if (s.IsGrouped)
            {
                validKeys.Add(s.SlotKey);
            }
        }
    }

    blindBuckets.PruneToKeys(validKeys);

    foreach (string k in nextCategoryCheckUtc.Keys)
    {
        if (!validKeys.Contains(k))
        {
            nextCategoryCheckUtc.TryRemove(k, out _);
            categoryWaitSeconds.TryRemove(k, out _);
            lastOverflowUtcByBucket.TryRemove(k, out _);
            lastAnyOverflowUtcByBucket.TryRemove(k, out _);
            lastBucketCapByFeedKey.TryRemove(k, out _);
        }
    }
}

async Task<Listing?> FetchSingleListingForWatch(string url, string itemId)
{
    Listing ad = new Listing { Id = itemId, Link = url };
    var (fetched, notFound, reserved) = await AddPageDetails(ad, alsoParseTitleAndPrice: true);
    if (!fetched || notFound)
    {
        return null;
    }

    ad.IsReserved = reserved;
    return ad;
}

async Task<string> CheckSearchNow(UserSession user, SearchRule rule)
{
    try
    {
        int effectiveMax = user.AutoPrices.GetEffectiveMaxPrice(rule);
        // Omit PriceCents cap in manual live check so we can accurately report the cheapest matching listing even when all are above max
        string url =
            $"https://www.marktplaats.nl/lrp/api/search?query={Uri.EscapeDataString(rule.Query)}&limit=30&sortBy=SORT_INDEX&sortOrder=DECREASING&postcode={Uri.EscapeDataString(user.Postcode)}";
        if (rule.Category != "")
        {
            url += $"&l1CategoryId={rule.Category}";
        }
        if (rule.SubCategory != 0)
        {
            url += $"&l2CategoryIds={rule.SubCategory}";
        }

        string cacheKey = $"{rule.Query.ToLowerInvariant()}|{rule.Category}|{rule.SubCategory}|{user.Postcode}|manual";
        List<Listing> ads = await FetchListings(url, cacheKey, bypassCache: true, requestKind: "manual");
        string[] globalSkip = user.Blocklist.GetGlobalSkipWordsArray();
        int effectiveMaxKm = rule.MaxKm > 0 ? rule.MaxKm : user.Settings.PickupKm;

        List<Listing> matches = new List<Listing>();
        double cheapestOverall = double.MaxValue;

        foreach (Listing ad in ads)
        {
            if (rule.SubCategory != 0 && ad.CategoryId != rule.SubCategory)
            {
                continue;
            }

            if (user.Blocklist.IsSellerBlocked(ad.SellerName) || Filters.IsNotForSale(ad.Title))
            {
                continue;
            }

            if (!Filters.MatchesListing(rule.Query, ad))
            {
                continue;
            }

            if (Filters.FindAccessoryWord(ad.Title, rule.Query) != "")
            {
                continue;
            }

            if (Filters.FindSkipWord(ad.Title, ad.Description, rule.SkipWords, rule.Query) != "" ||
                Filters.FindSkipWord(ad.Title, ad.Description, globalSkip, rule.Query) != "")
            {
                continue;
            }

            if (Filters.CheckCarFilters(ad, rule) != "")
            {
                continue;
            }

            if (Filters.FindOldCpu(ad, rule.Query) != "")
            {
                continue;
            }

            bool isNearby = ad.DistanceKm >= 0 && ad.DistanceKm <= effectiveMaxKm;
            if (!ad.CanShip && !isNearby)
            {
                continue;
            }

            if (rule.Defect && Filters.FindFaultWord(ad) == "")
            {
                continue;
            }

            if (rule.MinPrice > 0 && ad.Price > 0 && ad.Price < rule.MinPrice)
            {
                continue;
            }

            if (ad.Price > 0 && ad.Price < cheapestOverall)
            {
                cheapestOverall = ad.Price;
            }

            if (ad.Price > effectiveMax)
            {
                continue;
            }

            if (ad.Price == 0 && ad.PriceType != "FREE")
            {
                double mentioned = Filters.ExtractMentionedPrice(ad.Title + "\n" + ad.Description);
                if (!rule.Bieden)
                {
                    if (mentioned <= 0 || mentioned > effectiveMax || (rule.MinPrice > 0 && mentioned < rule.MinPrice))
                    {
                        continue;
                    }
                }
                else if (mentioned > 0 && user.Settings.SkipHighDescriptionPrice &&
                         mentioned > effectiveMax * 1.35)
                {
                    continue;
                }
            }

            matches.Add(ad);
        }

        StringBuilder sb = new StringBuilder();
        string maxNote = effectiveMax != rule.MaxPrice ? $"max €{effectiveMax} auto, base €{rule.MaxPrice}" : $"max €{effectiveMax}";
        sb.AppendLine($"⚡ <b>Live check: {WebUtility.HtmlEncode(rule.Query)}</b> ({maxNote})");
        sb.AppendLine($"Checked {ads.Count} listings → <b>{matches.Count}</b> match right now.\n");

        if (matches.Count == 0)
        {
            if (cheapestOverall < double.MaxValue)
            {
                sb.Append($"💡 Cheapest matching listing right now is <b>{Listing.FormatEuro(cheapestOverall)}</b>.");
            }
            else
            {
                sb.Append("💡 No priced listings matched your filters right now.");
            }

            return sb.ToString();
        }

        foreach (Listing ad in matches.Take(4))
        {
            string fullUrl = ad.Link.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? ad.Link
                : "https://www.marktplaats.nl" + ad.Link;
            sb.AppendLine($"• <a href=\"{WebUtility.HtmlEncode(fullUrl)}\">{WebUtility.HtmlEncode(ad.Title)}</a> — {WebUtility.HtmlEncode(ad.PriceText)} ({WebUtility.HtmlEncode(ad.City)})");
        }

        return sb.ToString().TrimEnd();
    }
    catch (Exception ex)
    {
        return $"❌ Live check failed: {WebUtility.HtmlEncode(ex.Message)}";
    }
}

// Strictly offline /price lookup: answers ONLY from ProductCatalog + stored history & sold data (never a live Marktplaats request).
Task<PriceCheckResult> LookupMarketPrice(UserSession user, string query)
{
    return Task.FromResult(PriceLookup.LookupOffline(query, user.History, user.SoldTracker, productCatalog));
}

userManager = new UserManager(
    owner,
    token,
    telegramClient,
    browserOtherClient,
    wireSession: (session,manager) =>
    {
        session.Commands = new CommandHandler(
            session,
            manager,
            categoryNames,
            BuildStatusText,
            FetchSingleListingForWatch,
            CheckSearchNow,
            LookupMarketPrice,
            reloadHints: () => hints.Load(),
            applyEbayKeys: ApplyEbayKeys,
            ebayKeyStatus: BuildEbayKeyStatus);
    });

// Used by the owner's /ebaykeys command: test with eBay first, then save to secrets.txt and swap live.
async Task<(bool Ok, string Message)> ApplyEbayKeys(string newId, string newSecret)
{
    string envNote = (Environment.GetEnvironmentVariable("EBAY_CLIENT_ID") ?? "").Trim() != ""
        ? "⚠️ EBAY_CLIENT_ID is also set as a server environment variable; that one wins after a restart."
        : "";

    if (newId == "" && newSecret == "")
    {
        EbaySource.SaveCredentials(secretsPath, "", "");
        ebaySource.UpdateCredentials("", "");
        BotLog.Write("eBay.de keys cleared via Telegram.");
        return (true, envNote);
    }

    var (ok, error) = await EbaySource.TestCredentialsAsync(browserOtherClient, newId, newSecret);
    if (!ok)
    {
        BotLog.Write($"eBay.de key test failed via Telegram ({error}).");
        return (false, error);
    }

    EbaySource.SaveCredentials(secretsPath, newId, newSecret);
    ebaySource.UpdateCredentials(newId, newSecret);
    _ = ebaySource.SyncRateLimitAsync(browserOtherClient, force: true);
    BotLog.Write($"eBay.de keys updated via Telegram (App ID {EbaySource.MaskKey(newId)}).");
    return (true, envNote);
}

string BuildEbayKeyStatus()
{
    if (!ebaySource.IsConfigured)
    {
        return "Status: ❌ no keys set";
    }

    return $"Status: ✅ keys set (App ID {System.Net.WebUtility.HtmlEncode(ebaySource.MaskedClientId)})\n" +
           $"{System.Net.WebUtility.HtmlEncode(ebaySource.FormatStatusSummary(owner.Settings))}\n" +
           $"eBay.de toggle: {(owner.Settings.EnableEbay ? "ON" : "OFF")} · searches need the <code>ebay</code> flag";
}

userManager.LoadInvitedUsers();

DiscordBotConfig discordBotConfig = DiscordBotConfig.Load(secretsPath);
DiscordBotNotifier? discordBotNotifier = null;
DiscordBotService? discordBotService = null;
int discordAnnouncedOnce = 0;
string? pendingDiscordStartupCrashHtml = null;
if (discordBotConfig.IsConfigured)
{
    discordBotNotifier = new DiscordBotNotifier(
        telegramClient,
        discordBotConfig.BotToken,
        discordBotConfig.ChannelId,
        pingMention: discordBotConfig.PingMention);

    owner.DiscordCommands = new CommandHandler(
        owner,
        userManager,
        categoryNames,
        BuildStatusText,
        FetchSingleListingForWatch,
        CheckSearchNow,
        LookupMarketPrice,
        reloadHints: () => hints.Load(),
        applyEbayKeys: ApplyEbayKeys,
        ebayKeyStatus: BuildEbayKeyStatus,
        transport: discordBotNotifier);

    if (!string.IsNullOrWhiteSpace(discordBotConfig.ChannelId))
    {
        owner.AttachDiscordBot(discordBotNotifier, discordBotConfig.ChannelName);
    }

    discordBotService = new DiscordBotService(
        discordBotConfig,
        discordBotNotifier,
        owner.DiscordCommands,
        onChannelReady: (_, _) =>
        {
            owner.AttachDiscordBot(discordBotNotifier, discordBotConfig.ChannelName);
            if (Interlocked.Exchange(ref discordAnnouncedOnce, 1) == 0)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        string? deferredCrash = Interlocked.Exchange(ref pendingDiscordStartupCrashHtml, null);
                        if (!string.IsNullOrEmpty(deferredCrash))
                        {
                            await discordBotNotifier.SendPlainTextAsync(deferredCrash);
                        }
                        await discordBotNotifier.SendPlainTextAsync(
                            $"✅ Bot online in #{discordBotConfig.ChannelName} ({discordBotConfig.GuildName}), watching {owner.SearchList.Count} searches alongside Telegram. Use /menu or paste a Marktplaats URL to get started.");
                    }
                    catch (Exception ex)
                    {
                        BotLog.Write($"Couldn't send Discord startup banner: {ex.Message}");
                    }
                });
            }
        },
        onConnectionAlert: alertMsg =>
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await owner.Telegram.SendText(alertMsg);
                }
                catch
                {
                }
            });
        });

    BotLog.Write($"Discord bot enabled — targeting guild '{discordBotConfig.GuildName}' → #{discordBotConfig.ChannelName} alongside Telegram.");
}

string watermarkPath = Path.Combine(AppFiles.DataDirectory, "watermarks.json");

// Round-robin sources remember what they've already returned, so a restart catches up instead of going quiet.
(string Name, QuerySeenCache Cache)[] sourceSeenCaches =
{
    ("vinted", vintedSource.Seen),
    ("2dehands", tweedehandsSource.Seen),
    ("ebay", ebaySource.Seen)
};

string SourceSeenPath(string name) => Path.Combine(AppFiles.DataDirectory, $"seen-{name}.json");

DateTime lastWatermarkSaveUtc = DateTime.MinValue;

void LoadWatermarks()
{
    try
    {
        if (!File.Exists(watermarkPath)) return;
        if (DateTime.UtcNow - File.GetLastWriteTimeUtc(watermarkPath) > TimeSpan.FromHours(3))
        {
            BotLog.Write("watermarks.json is older than 3h, starting with a fresh baseline.");
            return;
        }
        WatermarkData? data = JsonSerializer.Deserialize<WatermarkData>(File.ReadAllText(watermarkPath));
        if (data == null) return;
        int restoredCats = 0;
        lock (watermarkLock)
        {
            foreach (var kv in data.Categories)
            {
                if (kv.Value > 0)
                {
                    newestIdPerCategory[kv.Key] = kv.Value;
                    restoredCats++;
                }
            }
            if (data.MergedSlots != null)
            {
                foreach (var kv in data.MergedSlots)
                {
                    if (kv.Value > 0)
                    {
                        newestIdPerMergedSlot[kv.Key] = kv.Value;
                    }
                }
            }
        }
        foreach (UserSession u in userManager.AllUsers)
        {
            if (data.Searches.TryGetValue(u.ChatId.ToString(), out var perSearch))
            {
                List<SearchRule> userRules = u.SearchList.GetRulesSnapshot();
                foreach (var kv in perSearch)
                {
                    if (kv.Value <= 0) continue;

                    if (u.SearchList.ContainsKey(kv.Key) ||
                        kv.Key.StartsWith("grp:", StringComparison.OrdinalIgnoreCase))
                    {
                        u.SetWatermark(kv.Key, kv.Value);
                    }
                    else if (!kv.Key.Contains('|'))
                    {
                        // Auto-migrate legacy query-only watermarks to composite query|category keys on first restart
                        foreach (SearchRule r in userRules)
                        {
                            if (string.Equals(r.Query, kv.Key, StringComparison.OrdinalIgnoreCase))
                            {
                                u.SetWatermark(r.Key, kv.Value);
                            }
                        }
                    }
                }
            }
        }
        BotLog.Write($"Restored watermarks ({restoredCats} categories): catching up on downtime ads.");
    }
    catch (Exception ex)
    {
        BotLog.Write($"Couldn't read watermarks.json: {ex.Message}");
    }
}

void SaveWatermarks(bool force = false)
{
    try
    {
        WatermarkData data;
        lock (watermarkLock)
        {
            if (!force && DateTime.UtcNow - lastWatermarkSaveUtc < TimeSpan.FromMinutes(1)) return;
            lastWatermarkSaveUtc = DateTime.UtcNow;
            data = new WatermarkData
            {
                Categories = newestIdPerCategory
                    .Where(kv => kv.Value > 0)
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase),
                MergedSlots = newestIdPerMergedSlot
                    .Where(kv => kv.Value > 0)
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase)
            };
        }

        foreach (UserSession u in userManager.AllUsers)
        {
            Dictionary<string, long> perSearch = u.SnapshotWatermarks()
                .Where(kv => kv.Value > 0)
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
            if (perSearch.Count > 0)
            {
                data.Searches[u.ChatId.ToString()] = perSearch;
            }
        }

        lock (watermarkLock)
        {
            string tmp = watermarkPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data));
            File.Move(tmp, watermarkPath, overwrite: true);
        }

        SaveSourceSeen(force);
    }
    catch (Exception ex)
    {
        BotLog.Write($"Couldn't save watermarks.json: {ex.Message}");
    }
}

DateTime lastSourceSeenSaveUtc = DateTime.MinValue;

void SaveSourceSeen(bool force)
{
    lock (watermarkLock)
    {
        if (!force && DateTime.UtcNow - lastSourceSeenSaveUtc < TimeSpan.FromMinutes(1))
        {
            return;
        }

        if (!force && !sourceSeenCaches.Any(c => c.Cache.Dirty))
        {
            return;
        }

        lastSourceSeenSaveUtc = DateTime.UtcNow;
    }

    foreach (var (name, cache) in sourceSeenCaches)
    {
        if (!force && !cache.Dirty)
        {
            continue;
        }

        try
        {
            cache.Save(SourceSeenPath(name));
        }
        catch (Exception ex)
        {
            BotLog.Write($"Couldn't save seen-{name}.json: {ex.Message}");
        }
    }
}

LoadWatermarks();

string ebayQuotaPath = Path.Combine(AppFiles.DataDirectory, "ebay_quota.json");
ebaySource.LoadQuota(ebayQuotaPath);

foreach (var (name, cache) in sourceSeenCaches)
{
    try
    {
        int restored = cache.Load(SourceSeenPath(name), TimeSpan.FromHours(3));
        if (restored > 0)
        {
            BotLog.Write($"Restored {name} memory for {restored} searches: catching up on downtime ads.");
        }
    }
    catch (Exception ex)
    {
        BotLog.Write($"Couldn't read seen-{name}.json: {ex.Message}");
    }
}

using WebDashboard webDashboard = new WebDashboard(owner, hints, limiter, startedAt, CheckSearchNow, LookupMarketPrice, ApplyMarktplaatsRateLimit);
webDashboard.Start();
BotLog.OnWrite += () => webDashboard.BroadcastUpdate();

object shutdownSaveLock = new object();
void SaveAllShutdownState()
{
    lock (shutdownSaveLock)
    {
        userManager.SaveAllUsers();
        SaveWatermarks(force: true);
        processedIds.Save();
        ebaySource.SaveQuota(ebayQuotaPath);
        AdaptiveHtmlExtractor.SaveFingerprints();
    }
}

using PosixSignalRegistration ctrlC = PosixSignalRegistration.Create(PosixSignal.SIGINT, _ => SaveAllShutdownState());
using PosixSignalRegistration stop = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => SaveAllShutdownState());
using PosixSignalRegistration hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, _ => SaveAllShutdownState());
AppDomain.CurrentDomain.ProcessExit += (_, _) => SaveAllShutdownState();

try
{
    await owner.Telegram.SetCommands(CommandHandler.GetMenuCommands());
}
catch (Exception ex)
{
    BotLog.Write($"Couldn't set Telegram menu commands at startup: {ex.Message}");
}

if (lastUpdateId == 0)
{
    try
    {
        string pendingJson = await owner.Telegram.GetUpdatesJson(0);
        using JsonDocument pendingDoc = JsonDocument.Parse(pendingJson);
        foreach (JsonElement update in pendingDoc.RootElement.GetProperty("result").EnumerateArray())
        {
            lastUpdateId = update.GetProperty("update_id").GetInt64();
        }
    }
    catch (Exception ex)
    {
        BotLog.Write($"Couldn't fetch pending Telegram updates at startup: {ex.Message}");
    }
}

try
{
    string? pendingCrashHtml = CrashReporter.PeekPendingCrashHtml(AppFiles.DataDirectory);
    if (!string.IsNullOrEmpty(pendingCrashHtml))
    {
        if (discordBotNotifier != null && string.IsNullOrWhiteSpace(discordBotNotifier.ChannelId))
        {
            pendingDiscordStartupCrashHtml = pendingCrashHtml;
        }
        await owner.SendNotificationHtmlAsync(pendingCrashHtml);
        CrashReporter.ClearPendingCrash(AppFiles.DataDirectory);
        BotLog.Write("Sent previous crash alert to notification channels.");
    }
}
catch (Exception ex)
{
    BotLog.Write($"Couldn't send previous crash alert at startup (will retry): {ex.Message}");
}

try
{
    string startupMsg = owner.SearchList.Count == 0
        ? "The bot is running. Send /menu or paste a Marktplaats URL to get started."
        : $"✅ Bot started, watching {owner.SearchList.Count} searches{(userManager.AllUsers.Count > 1 ? $" ({userManager.AllUsers.Count} users)" : "")}. Send /menu for options.";
    if (discordBotNotifier != null && !string.IsNullOrWhiteSpace(discordBotNotifier.ChannelId))
    {
        // Discord Bot channel is already known at startup — send once across all channels and skip duplicate onChannelReady banner
        Interlocked.Exchange(ref discordAnnouncedOnce, 1);
    }
    await owner.SendNotificationHtmlAsync(startupMsg);
}
catch (Exception ex)
{
    BotLog.Write($"Couldn't send startup message: {ex.Message}");
}

// Warn each user on Telegram if any invalid lines in their searches.txt were skipped at startup
foreach (UserSession u in userManager.AllUsers)
{
    try
    {
        List<string> loadWarnings = u.SearchList.ConsumeLoadWarnings();
        if (loadWarnings.Count > 0)
        {
            string joined = string.Join("\n", loadWarnings.Take(10));
            if (loadWarnings.Count > 10)
            {
                joined += $"\n… and {loadWarnings.Count - 10} more.";
            }
            await u.Notifier.SendPlainTextAsync(
                $"⚠️ Skipped {loadWarnings.Count} invalid line(s) in searches.txt (loaded {u.SearchList.Count} valid searches):\n{joined}");
        }
    }
    catch (Exception ex)
    {
        BotLog.Write($"Couldn't send searches.txt warnings to {u.Name}: {ex.Message}");
    }
}

BotLog.Write($"Data folder: {AppFiles.DataDirectory}");
BotLog.Write($"Local time: {DateTime.Now:yyyy-MM-dd HH:mm} ({TimeZoneInfo.Local.Id})");
BotLog.Write($"Watching {owner.SearchList.Count} searches for owner ({userManager.AllUsers.Count} total user(s)).");
if (ebaySource.IsConfigured)
{
    BotLog.Write($"eBay.de Browse API configured (daily cap: {ebaySource.MaxDailyCalls} calls).");
}

async Task<bool> PollTelegramUpdates(int timeoutSeconds = 0)
{
    Stopwatch pollSw = Stopwatch.StartNew();
    try
    {
        string updatesJson = await owner.Telegram.GetUpdatesJson(lastUpdateId + 1, timeoutSeconds);
        using JsonDocument updates = JsonDocument.Parse(updatesJson);
        bool hadUpdates = false;

        foreach (JsonElement update in updates.RootElement.GetProperty("result").EnumerateArray())
        {
            hadUpdates = true;
            lastUpdateId = update.GetProperty("update_id").GetInt64();

            if (update.TryGetProperty("callback_query", out JsonElement callback))
            {
                string callbackId = callback.TryGetProperty("id", out JsonElement cbIdEl) ? cbIdEl.GetString() ?? "" : "";
                string data = callback.TryGetProperty("data", out JsonElement dataEl) ? dataEl.GetString() ?? "" : "";
                if (!callback.TryGetProperty("message", out JsonElement cbMsg))
                {
                    await owner.Telegram.AnswerCallbackQuery(callbackId);
                    continue;
                }

                string fromChat = cbMsg.GetProperty("chat").GetProperty("id").GetInt64().ToString();
                long messageId = cbMsg.GetProperty("message_id").GetInt64();

                UserSession? cbUser = userManager.GetByChatId(fromChat);
                if (cbUser?.Commands != null)
                {
                    await cbUser.Commands.HandleCallback(callbackId, messageId, data);
                }
                else
                {
                    await owner.Telegram.AnswerCallbackQuery(callbackId);
                }

                continue;
            }

            if (!update.TryGetProperty("message", out JsonElement msg))
            {
                continue;
            }

            string msgChatId = msg.GetProperty("chat").GetProperty("id").GetInt64().ToString();
            UserSession? user = userManager.GetByChatId(msgChatId);

            // Handle uploaded .zip backup or searches.txt documents
            if (msg.TryGetProperty("document", out JsonElement docEl) && user?.Commands != null)
            {
                string fileId = docEl.TryGetProperty("file_id", out JsonElement fidEl) ? fidEl.GetString() ?? "" : "";
                string fileName = docEl.TryGetProperty("file_name", out JsonElement fnameEl) ? fnameEl.GetString() ?? "" : "";
                if (fileId != "" && fileName != "")
                {
                    await user.Commands.HandleDocument(fileId, fileName);
                }

                continue;
            }

            if (!msg.TryGetProperty("text", out JsonElement textElement))
            {
                continue;
            }

            string text = (textElement.GetString() ?? "").Trim();
            if (text == "")
            {
                continue;
            }

            long? replyToId = null;
            if (msg.TryGetProperty("reply_to_message", out JsonElement replyEl) &&
                replyEl.TryGetProperty("message_id", out JsonElement replyIdEl) &&
                replyIdEl.ValueKind == JsonValueKind.Number &&
                replyIdEl.TryGetInt64(out long parsedReplyId))
            {
                replyToId = parsedReplyId;
            }

            long incomingMessageId = msg.TryGetProperty("message_id", out JsonElement incomingIdEl) &&
                                     incomingIdEl.ValueKind == JsonValueKind.Number &&
                                     incomingIdEl.TryGetInt64(out long parsedIncomingId)
                ? parsedIncomingId
                : 0;

            if (user?.Commands != null)
            {
                await user.Commands.HandleMessage(text, replyToId, incomingMessageId);
                continue;
            }

            if (text.StartsWith("/join ", StringComparison.OrdinalIgnoreCase))
            {
                string code = text.Substring(6).Trim();
                string displayName = "";
                if (msg.TryGetProperty("from", out JsonElement fromEl) &&
                    fromEl.TryGetProperty("first_name", out JsonElement firstNameEl))
                {
                    displayName = firstNameEl.GetString() ?? "";
                }

                if (userManager.TryRedeemInvite(code, msgChatId, displayName, out UserSession? created, out string joinMsg))
                {
                    await created!.Commands!.StartOnboarding();
                    await owner.Telegram.SendText($"👋 New user joined: {created.Name} ({created.ChatId}).", silent: true);
                }
                else
                {
                    Telegram guestTelegram = new Telegram(telegramClient, token, msgChatId);
                    await guestTelegram.SendText(joinMsg);
                }
            }
            else if (text.Equals("/start", StringComparison.OrdinalIgnoreCase))
            {
                Telegram guestTelegram = new Telegram(telegramClient, token, msgChatId);
                await guestTelegram.SendText("🔒 This is a private Marktplaats bot. Ask the owner for an invite code, then send /join CODE.");
            }
        }

        return hadUpdates;
    }
    catch (TaskCanceledException)
    {
        BotLog.Write($"Telegram getUpdates timed out after {pollSw.Elapsed.TotalSeconds:0.0}s — retrying.");
        return false;
    }
    catch (Exception ex)
    {
        BotLog.Write($"Error while checking commands: {ex}");
        return false;
    }
}

async Task CheckAutoReload()
{
    foreach (UserSession user in userManager.AllUsers)
    {
        try
        {
            if (user.SearchList.ReloadIfChanged(
                    out string reloadError,
                    out List<string> removedKeys,
                    out List<SearchRule> tierChangedRules,
                    out List<SearchRule> addedOrEditedRules))
            {
                if (user.SearchList.LastReloadKeptPrevious)
                {
                    BotLog.Write($"Couldn't reload searches.txt for {user.Name}: {reloadError}");
                    await user.Notifier.SendPlainTextAsync($"⚠️ Couldn't reload searches.txt:\n{reloadError}\n\nKeeping previous searches.");
                }
                else
                {
                    foreach (string key in removedKeys)
                    {
                        user.RemoveWatermark(key);
                        user.ClearRuleWarmupNeeded(key);
                        user.Scheduler.Remove(key);
                        user.Stats.Remove(key);
                        user.AutoPrices.RemoveOverride(key);
                    }
                    foreach (SearchRule changedRule in tierChangedRules)
                    {
                        user.Scheduler.WakeUpRuleAndGroups(changedRule);
                    }
                    // Do 1 silent warm-up pass for every added/edited line so editing searches.txt never re-alerts old ads
                    foreach (SearchRule editedRule in addedOrEditedRules)
                    {
                        user.MarkRuleWarmupNeeded(editedRule.Key);
                        user.Scheduler.WakeUpRuleAndGroups(editedRule);
                    }
                    if (removedKeys.Count > 0)
                    {
                        PruneStaleBlindBuckets();
                    }

                    string warmupNote = addedOrEditedRules.Count > 0
                        ? $" (1 silent warm-up pass for {addedOrEditedRules.Count} new/edited line{(addedOrEditedRules.Count == 1 ? "" : "s")})"
                        : "";
                    if (reloadError != "")
                    {
                        BotLog.Write($"Reloaded searches.txt for {user.Name} ({user.SearchList.Count} valid){warmupNote}, skipped invalid lines: {reloadError}");
                        await user.Notifier.SendPlainTextAsync(
                            $"⚠️ Reloaded searches.txt ({user.SearchList.Count} valid searches){warmupNote}, skipped invalid line(s):\n{reloadError}");
                    }
                    else
                    {
                        string msg = $"🔄 Reloaded searches.txt ({user.SearchList.Count} searches){warmupNote}.";
                        BotLog.Write(msg);
                        await user.Notifier.SendPlainTextAsync(msg, silent: true);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            BotLog.Write($"Auto-reload check failed for {user.Name}: {ex.Message}");
        }
    }

    try
    {
        if (hints.ReloadIfChanged())
        {
            string msg = $"🔄 Reloaded hints.txt ({hints.Count} repair hints).";
            BotLog.Write(msg);
            await owner.Telegram.SendText(msg, silent: true);
        }
    }
    catch (Exception ex)
    {
        BotLog.Write($"Hints auto-reload failed: {ex.Message}");
    }
}

async Task CheckPeriodicTasks()
{
    // Retry any previous crash alert that couldn't be delivered at startup
    try
    {
        string? pendingCrashHtml = CrashReporter.PeekPendingCrashHtml(AppFiles.DataDirectory);
        if (!string.IsNullOrEmpty(pendingCrashHtml))
        {
            await owner.Telegram.SendText(pendingCrashHtml, parseMode: "HTML");
            CrashReporter.ClearPendingCrash(AppFiles.DataDirectory);
            BotLog.Write("Sent deferred previous crash alert to Telegram.");
        }
    }
    catch
    {
    }

    foreach (UserSession user in userManager.AllUsers)
    {
        try
        {
            // Automatically end timed snooze when it expires
            if (user.TryExpireSnooze())
            {
                await user.Notifier.SendPlainTextAsync(
                    user.Settings.IsDutch ? "▶️ Snooze voorbij, zoeken is weer gestart." : "▶️ Snooze over, searching again.",
                    silent: true);
            }

            string? morningDigest = user.Digest.PeekMorningDigestHtml(user.Settings, out DateOnly digestDate, out int digestCount);
            if (morningDigest != null)
            {
                await user.SendNotificationHtmlAsync(morningDigest);
                user.Digest.ConfirmMorningDigestSent(digestDate, digestCount);
                BotLog.Write($"Sent morning digest to {user.Name}.");
            }

            if (user.TuneUp.IsDueNow(user.Settings))
            {
                var (tuneUpHtml, tuneUpMarkup) = await user.TuneUp.BuildSundayTuneUpAsync(
                    user,
                    markWeekSent: false,
                    includeAiAliases: true,
                    allowAutoApply: true);
                await user.SendNotificationHtmlAsync(tuneUpHtml, tuneUpMarkup);
                user.TuneUp.MarkWeekSent();
                BotLog.Write($"Sent weekly Sunday report & tune-up to {user.Name}.");
            }

            if (DateTime.Now - user.LastHeartbeat >= TimeSpan.FromDays(7))
            {
                int checksThisWeek = user.ChecksDone - user.ChecksAtLastHeartbeat;
                await user.Notifier.SendPlainTextAsync(
                    $"💚 Still running ({checksThisWeek} checks this week, {user.SearchList.Count} searches).",
                    silent: true);
                user.ChecksAtLastHeartbeat = user.ChecksDone;
                user.LastHeartbeat = DateTime.Now;
            }
        }
        catch (Exception ex)
        {
            BotLog.Write($"Periodic task error ({user.Name}): {ex.Message}");
        }
    }

    // Send ~10 min last-call alerts for tracked eBay auctions ending soon (peek first, remove only after send succeeds)
    List<EbayAuctionReminder> dueAuctions = ebaySource.PeekDueAuctionReminders(leadMinutes: 10);
    foreach (EbayAuctionReminder rem in dueAuctions)
    {
        UserSession? targetUser = userManager.GetByChatId(rem.UserChatId);
        if (targetUser == null || targetUser.GetPauseState().IsPaused || !targetUser.Settings.EnableEbay)
        {
            ebaySource.RemoveAuctionReminder(rem.UserChatId, rem.ListingId);
            continue;
        }

        try
        {
            int minsLeft = Math.Max(1, (int)Math.Ceiling((rem.EndsAtUtc - DateTime.UtcNow).TotalMinutes));
            DateTime localEnd = rem.EndsAtUtc.ToLocalTime();
            bool dutch = targetUser.Settings.IsDutch;
            string header = dutch
                ? $"⏰ <b>VEILING EINDIGT OVER {minsLeft} MIN!</b>"
                : $"⏰ <b>AUCTION ENDING IN {minsLeft} MIN!</b>";
            string bidLine = dutch
                ? $"💶 Laatst geziene bod: {WebUtility.HtmlEncode(rem.PriceText)} · Eindigt om <b>{localEnd:HH:mm}</b>"
                : $"💶 Last seen bid: {WebUtility.HtmlEncode(rem.PriceText)} · Ends at <b>{localEnd:HH:mm}</b>";
            string msg =
                $"{header}\n\n" +
                $"🔨 <b>{WebUtility.HtmlEncode(rem.Title)}</b>\n" +
                $"{bidLine}\n" +
                $"🔍 via: {WebUtility.HtmlEncode(rem.MatchedSearch)}";
            string markup = Telegram.InlineKeyboard(new[]
            {
                new[] { Telegram.UrlButton(dutch ? "🔗 Open op eBay.de" : "🔗 Open on eBay.de", rem.Link) }
            });
            await targetUser.SendNotificationHtmlAsync(msg, markup, silent: false);
            ebaySource.RemoveAuctionReminder(rem.UserChatId, rem.ListingId);
            BotLog.Write($"Sent 10-min auction reminder ({targetUser.Name}): {rem.Title}");
        }
        catch (Exception ex)
        {
            BotLog.Write($"Couldn't send eBay auction reminder for '{rem.Title}': {ex.Message}");
            if (rem.EndsAtUtc <= DateTime.UtcNow)
            {
                ebaySource.RemoveAuctionReminder(rem.UserChatId, rem.ListingId);
            }
        }
    }
}

async Task<List<Listing>> FetchListings(string url, string cacheKey, bool bypassCache = false, string requestKind = "keyword")
{
    var (ads, _) = await FetchListingsWithStatus(url, cacheKey, bypassCache, requestKind);
    return ads;
}

async Task<(List<Listing> Ads, bool SkippedDueToPause)> FetchListingsWithStatus(
    string url,
    string cacheKey,
    bool bypassCache = false,
    string requestKind = "keyword")
{
    string? cachedJson = null;
    if (!bypassCache)
    {
        lock (searchCacheLock)
        {
            if (searchCache.TryGetValue(cacheKey, out var cached) &&
                DateTime.UtcNow - cached.FetchedAtUtc < TimeSpan.FromSeconds(45))
            {
                cachedJson = cached.Json;
            }
        }
    }

    string json;
    long elapsedMs = 0;
    if (cachedJson != null)
    {
        json = cachedJson;
    }
    else
    {
        if (DateTime.Now < limiter.PausedUntil)
        {
            return (new List<Listing>(), true);
        }

        // Single Marktplaats lane: firehose, searches, surveys, watchlist, and detail pages never overlap
        using (await limiter.AcquireSingleLaneAsync(domainThrottler.GetDelayMs("Marktplaats"), optional: requestKind == "survey"))
        {
            if (DateTime.Now < limiter.PausedUntil)
            {
                return (new List<Listing>(), true);
            }

            using HttpRequestMessage searchReq = new HttpRequestMessage(HttpMethod.Get, url);
            searchReq.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            searchReq.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
            searchReq.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
            searchReq.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");

            limiter.LogRequest(requestKind);
            long reqStart = Environment.TickCount64;
            using HttpResponseMessage searchResp = await marktplaatsClient.SendAsync(searchReq);
            elapsedMs = Environment.TickCount64 - reqStart;
            EventLog.Write("request", new
            {
                source = "Marktplaats",
                kind = requestKind,
                status = (int)searchResp.StatusCode,
                ms = elapsedMs
            });
            if (searchResp.StatusCode == HttpStatusCode.TooManyRequests || searchResp.StatusCode == HttpStatusCode.Forbidden)
            {
                limiter.Blocked((int)searchResp.StatusCode);
                domainThrottler.RecordFailure("Marktplaats", (int)searchResp.StatusCode);
            }
            else if (!searchResp.IsSuccessStatusCode)
            {
                domainThrottler.RecordFailure("Marktplaats", (int)searchResp.StatusCode);
            }
            searchResp.EnsureSuccessStatusCode();
            json = await searchResp.Content.ReadAsStringAsync();
        }
    }

    List<Listing> ads = new List<Listing>();
    try
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("searchCategoryOptions", out JsonElement options) &&
            options.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement option in options.EnumerateArray())
            {
                if (option.TryGetProperty("id", out JsonElement idEl) &&
                    idEl.ValueKind == JsonValueKind.Number &&
                    idEl.TryGetInt32(out int catId))
                {
                    string fullName = option.TryGetProperty("fullName", out JsonElement nameEl)
                        ? nameEl.GetString() ?? ""
                        : "";
                    categoryNames[catId] = fullName;
                }
            }
        }

        if (doc.RootElement.TryGetProperty("listings", out JsonElement listingsEl) &&
            listingsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement listing in listingsEl.EnumerateArray())
            {
                string itemId = listing.TryGetProperty("itemId", out JsonElement itemIdEl)
                    ? itemIdEl.GetString() ?? ""
                    : "";
                if (itemId == "" || itemId.StartsWith("a"))
                {
                    continue;
                }

                try
                {
                    ads.Add(Listing.FromJson(listing));
                }
                catch
                {
                }
            }
        }
    }
    catch (JsonException)
    {
        if (cachedJson == null)
        {
            parserHealth.RecordParse("Marktplaats", 200, json.Length, 0, json);
            domainThrottler.RecordFailure("Marktplaats", 502);
        }
        throw;
    }

    if (cachedJson == null)
    {
        domainThrottler.RecordSuccess("Marktplaats", elapsedMs);
        limiter.Success();
        if (Interlocked.Exchange(ref errorsInARow, 0) >= 5)
        {
            try
            {
                await owner.Telegram.SendText("✅ Back to normal, searches work again.");
            }
            catch
            {
            }
        }

        lock (searchCacheLock)
        {
            DateTime nowUtc = DateTime.UtcNow;
            searchCache[cacheKey] = (nowUtc, json);
            if (searchCache.Count > 200)
            {
                DateTime expireUtc = nowUtc.AddSeconds(-45);
                foreach (string k in searchCache.Where(kv => kv.Value.FetchedAtUtc < expireUtc).Select(kv => kv.Key).ToList())
                {
                    searchCache.Remove(k);
                }
            }
        }

        if (url.Contains("l1CategoryId=", StringComparison.OrdinalIgnoreCase) &&
            !url.Contains("query=", StringComparison.OrdinalIgnoreCase))
        {
            parserHealth.RecordParse("Marktplaats", 200, json.Length, ads.Count, json);
        }
    }

    return (ads, false);
}

static string FindInText(string text, string pattern)
{
    Match match = Regex.Match(text, pattern);
    return match.Success ? match.Groups[1].Value : "";
}

static string ExtractJsonArray(string text, string sectionMarker, string arrayMarker)
{
    int sectionStart = text.IndexOf(sectionMarker, StringComparison.Ordinal);
    if (sectionStart < 0)
    {
        return "";
    }

    int searchLimit = Math.Min(text.Length - sectionStart, 4000);
    int markerStart = text.IndexOf(arrayMarker, sectionStart, searchLimit, StringComparison.Ordinal);
    if (markerStart < 0)
    {
        return "";
    }

    int openBracket = text.IndexOf('[', markerStart + arrayMarker.Length);
    if (openBracket < 0 || openBracket - markerStart > 200)
    {
        return "";
    }

    int depth = 0;
    bool inString = false;
    bool escaped = false;

    for (int i = openBracket; i < text.Length; i++)
    {
        char c = text[i];
        if (inString)
        {
            if (escaped)
            {
                escaped = false;
            }
            else if (c == '\\')
            {
                escaped = true;
            }
            else if (c == '"')
            {
                inString = false;
            }

            continue;
        }

        if (c == '"')
        {
            inString = true;
        }
        else if (c == '[')
        {
            depth++;
        }
        else if (c == ']')
        {
            depth--;
            if (depth == 0)
            {
                return text.Substring(openBracket + 1, i - openBracket - 1);
            }
        }
    }

    return "";
}

static string ExtractDescriptionHtml(string html)
{
    const string marker = "data-collapsable=\"description\"";
    int markerIndex = html.IndexOf(marker, StringComparison.Ordinal);
    if (markerIndex < 0)
    {
        return "";
    }

    int contentStart = html.IndexOf('>', markerIndex + marker.Length);
    if (contentStart < 0)
    {
        return "";
    }

    contentStart++;
    int depth = 1;
    int pos = contentStart;

    while (pos < html.Length && depth > 0)
    {
        int nextOpen = html.IndexOf("<div", pos, StringComparison.OrdinalIgnoreCase);
        int nextClose = html.IndexOf("</div>", pos, StringComparison.OrdinalIgnoreCase);

        if (nextClose < 0)
        {
            return "";
        }

        if (nextOpen >= 0 && nextOpen < nextClose)
        {
            depth++;
            pos = nextOpen + 4;
        }
        else
        {
            depth--;
            if (depth == 0)
            {
                return html.Substring(contentStart, nextClose - contentStart);
            }

            pos = nextClose + 6;
        }
    }

    return "";
}

async Task<(bool Fetched, bool NotFound, bool Reserved)> AddPageDetails(Listing ad, bool alsoParseTitleAndPrice = false, bool optional = false)
{
    if (!alsoParseTitleAndPrice && ad.PageDetailsLoaded)
    {
        return (true, ad.IsNotFound, ad.IsReserved);
    }

    if (IsSkippingDetails() || DateTime.Now < limiter.PausedUntil || ad.Link == "")
    {
        return (false, false, false);
    }

    try
    {
        string html;
        Uri? finalUri;

        // Share the exact same single Marktplaats lane as firehose & keyword searches
        using (await limiter.AcquireSingleLaneAsync(domainThrottler.GetDelayMs("Marktplaats"), optional: optional))
        {
            if (!alsoParseTitleAndPrice && ad.PageDetailsLoaded)
            {
                return (true, ad.IsNotFound, ad.IsReserved);
            }

            if (IsSkippingDetails() || DateTime.Now < limiter.PausedUntil)
            {
                return (false, false, false);
            }

            string pageUrl = ad.Link.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? ad.Link
                : "https://www.marktplaats.nl" + ad.Link;

            using HttpRequestMessage pageReq = new HttpRequestMessage(HttpMethod.Get, pageUrl);
            pageReq.Headers.TryAddWithoutValidation("Accept",
                "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
            pageReq.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
            pageReq.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
            pageReq.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
            pageReq.Headers.TryAddWithoutValidation("Upgrade-Insecure-Requests", "1");

            limiter.LogRequest("detail");
            long reqStart = Environment.TickCount64;
            using HttpResponseMessage response = await marktplaatsClient.SendAsync(pageReq);
            long detailMs = Environment.TickCount64 - reqStart;
            EventLog.Write("request", new
            {
                source = "Marktplaats",
                kind = "detail",
                status = (int)response.StatusCode,
                ms = detailMs
            });
            if (response.StatusCode == HttpStatusCode.NotFound || response.StatusCode == HttpStatusCode.Gone)
            {
                ad.IsNotFound = true;
                ad.PageDetailsLoaded = true;
                return (true, true, false);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests || response.StatusCode == HttpStatusCode.Forbidden)
            {
                PauseDetailsFor(TimeSpan.FromMinutes(30));
                limiter.Blocked((int)response.StatusCode);
                domainThrottler.RecordFailure("Marktplaats", (int)response.StatusCode);
                BotLog.Write($"Listing pages returned {(int)response.StatusCode}: skipping extra info for 30 minutes.");
                return (false, false, false);
            }

            if (!response.IsSuccessStatusCode)
            {
                domainThrottler.RecordFailure("Marktplaats", (int)response.StatusCode);
            }
            response.EnsureSuccessStatusCode();
            domainThrottler.RecordSuccess("Marktplaats", detailMs);
            limiter.Success();
            finalUri = response.RequestMessage?.RequestUri;
            html = await response.Content.ReadAsStringAsync();
        }

        // Marktplaats often 301/302-redirects deleted/sold listings to a category/search page instead of returning 404.
        if (finalUri != null)
        {
            bool isVipPath = finalUri.AbsolutePath.StartsWith("/v/", StringComparison.OrdinalIgnoreCase) ||
                             finalUri.AbsolutePath.StartsWith("/a/", StringComparison.OrdinalIgnoreCase);
            bool idMismatch = !string.IsNullOrEmpty(ad.Id) &&
                              ad.Id.StartsWith("m", StringComparison.OrdinalIgnoreCase) &&
                              !finalUri.AbsolutePath.Contains(ad.Id, StringComparison.OrdinalIgnoreCase) &&
                              !html.Contains($"\"{ad.Id}\"", StringComparison.OrdinalIgnoreCase);
            if (!isVipPath || idMismatch)
            {
                ad.IsNotFound = true;
                ad.PageDetailsLoaded = true;
                return (true, true, false);
            }
        }

        string pagePriceCentsStr = FindInText(html, """priceInfo":\{[^}]*"priceCents":(\d+)""");
        if (pagePriceCentsStr == "")
        {
            pagePriceCentsStr = FindInText(html, """priceCents":(\d+)""");
        }

        if (alsoParseTitleAndPrice)
        {
            if (finalUri != null)
            {
                ad.Link = finalUri.ToString();
            }

            string pageTitle = FindInText(html, """<title>([^<]+)</title>""");
            if (pageTitle != "")
            {
                pageTitle = WebUtility.HtmlDecode(pageTitle).Trim();
                if (pageTitle.StartsWith("≥ ", StringComparison.Ordinal))
                {
                    pageTitle = pageTitle.Substring(2).Trim();
                }
                int mpIdx = pageTitle.LastIndexOf(" - Marktplaats", StringComparison.OrdinalIgnoreCase);
                if (mpIdx > 0)
                {
                    pageTitle = pageTitle.Substring(0, mpIdx).Trim();
                }
                else
                {
                    int mpPipe = pageTitle.LastIndexOf(" | Marktplaats", StringComparison.OrdinalIgnoreCase);
                    if (mpPipe > 0)
                    {
                        pageTitle = pageTitle.Substring(0, mpPipe).Trim();
                    }
                }
                if (pageTitle != "")
                {
                    ad.Title = pageTitle;
                }
            }

            if (long.TryParse(pagePriceCentsStr, out long cents))
            {
                ad.Price = cents / 100.0;
            }
            else
            {
                double ldPrice = AdaptiveHtmlExtractor.ExtractPriceFromJsonLd(html);
                if (ldPrice > 0)
                {
                    ad.Price = ldPrice;
                    ad.UsedFallbackParse = true;
                    ad.FallbackParseNote = "JSON-LD price";
                    AdaptiveHtmlExtractor.NotifyFallbackUsed("Marktplaats", "JSON-LD price");
                }
            }
        }
        else if (ad.Price == 0 && ad.PriceType == "MIN_BID")
        {
            if (long.TryParse(pagePriceCentsStr, out long cents) && cents > 0)
            {
                ad.Price = cents / 100.0;
                ad.PriceText = $"Bieden vanaf {Listing.FormatEuro(ad.Price)}";
            }
            else
            {
                double ldPrice = AdaptiveHtmlExtractor.ExtractPriceFromJsonLd(html);
                if (ldPrice > 0)
                {
                    ad.Price = ldPrice;
                    ad.PriceText = $"Bieden vanaf {Listing.FormatEuro(ad.Price)}";
                    ad.UsedFallbackParse = true;
                    ad.FallbackParseNote = "JSON-LD price";
                    AdaptiveHtmlExtractor.NotifyFallbackUsed("Marktplaats", "JSON-LD price");
                }
            }
        }

        string stats = FindInText(html, """stats":\{([^}]*)\}""");
        string views = FindInText(stats, """viewCount":(\d+)""");
        string saves = FindInText(stats, """favoritedCount":(\d+)""");
        string since = FindInText(stats, """since":"([^"]+)""");
        string years = FindInText(html, """activeYears":(\d+)""");
        string ratingStr = FindInText(html, """averageScore":(\d+(?:\.\d+)?)""");
        string reviewsStr = FindInText(html, """numberOfReviews":(\d+)""");
        ad.SellerType = FindInText(html, """sellerType":"([A-Z_]+)""");

        if (int.TryParse(views, out int parsedViews))
        {
            ad.Views = parsedViews;
        }

        if (int.TryParse(saves, out int parsedSaves))
        {
            ad.Saves = parsedSaves;
        }

        if (since != "" && DateTimeOffset.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.None,
                out DateTimeOffset postedAt))
        {
            ad.PostedAtUtc = postedAt.UtcDateTime;
            ad.PostedAt = postedAt.LocalDateTime;
        }

        if (int.TryParse(years, out int parsedYears))
        {
            ad.SellerYears = parsedYears;
        }

        if (double.TryParse(ratingStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedRating) &&
            parsedRating >= 0 && parsedRating <= 5)
        {
            ad.SellerRating = parsedRating;
        }

        if (int.TryParse(reviewsStr, out int parsedReviews))
        {
            ad.SellerReviewCount = parsedReviews;
        }

        string verifiedStr = FindInText(html, """isVerified":(true|false)""");
        if (verifiedStr.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            ad.SellerVerified = true;
            ad.SellerVerificationKnown = true;
        }
        else if (verifiedStr.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            ad.SellerVerified = false;
            ad.SellerVerificationKnown = true;
        }

        if (Filters.DetectUnavailableOrSoldDetailPage(html, out bool pageReservedFlag, out string unavailableReason))
        {
            BotLog.WriteConsoleOnly($"Detail page unavailable/sold ({unavailableReason}) for '{ad.Title}' ({ad.Id}).");
            ad.IsNotFound = true;
            ad.PageDetailsLoaded = true;
            return (true, true, false);
        }

        string descriptionText = AdaptiveHtmlExtractor.ExtractDescriptionAdaptive(
            "marktplaats",
            html,
            h =>
            {
                string descHtml = ExtractDescriptionHtml(h);
                if (descHtml == "")
                {
                    return "";
                }
                string t = Regex.Replace(descHtml, "<[^>]+>", "\n");
                return WebUtility.HtmlDecode(t).Trim();
            },
            out _);
        if (descriptionText != "")
        {
            ad.Description = descriptionText;
        }

        ad.BidCount = 0;
        ad.HighestBid = 0;
        string bids = ExtractJsonArray(html, "\"bidsInfo\"", "\"bids\"");
        foreach (Match bid in Regex.Matches(bids, """value":(\d+)"""))
        {
            if (long.TryParse(bid.Groups[1].Value, out long bidCents))
            {
                ad.BidCount++;
                double amount = bidCents / 100.0;
                if (amount > ad.HighestBid)
                {
                    ad.HighestBid = amount;
                }
            }
        }

        bool isReserved = pageReservedFlag ||
                          html.Contains("\"reserved\":true", StringComparison.OrdinalIgnoreCase) ||
                          html.Contains("Gereserveerd</span>", StringComparison.OrdinalIgnoreCase);
        ad.IsNotFound = false;
        ad.IsReserved = isReserved;
        ad.PageDetailsLoaded = true;
        sellerCache.Store(ad);
        return (true, false, isReserved);
    }
    catch (Exception ex)
    {
        BotLog.Write($"Couldn't get extra info for '{ad.Title}': {ex.Message}");
        return (false, false, false);
    }
}

async Task CheckNextWatchedListing()
{
    if (IsSkippingDetails() || DateTime.Now < limiter.PausedUntil || DateTime.UtcNow - lastWatchFetchUtc < TimeSpan.FromSeconds(15))
    {
        return;
    }

    foreach (UserSession user in userManager.AllUsers)
    {
        WatchItem? item = user.Watchlist.NextDue(TimeSpan.FromMinutes(5));
        if (item == null)
        {
            continue;
        }

        lastWatchFetchUtc = DateTime.UtcNow;

        string itemId = item.Id;
        string prevTitle = item.Title;
        string prevLink = item.Link;
        string prevStatus = item.Status;
        double prevPrice = item.LastPrice;
        double prevTarget = item.TargetPrice;
        double prevHighestBid = item.HighestBid;

        Listing probe = new Listing { Id = itemId, Title = prevTitle, Link = prevLink };
        var (fetched, notFound, reserved) = await AddPageDetails(probe, alsoParseTitleAndPrice: true, optional: true);

        if (!user.Watchlist.Contains(itemId))
        {
            return;
        }

        if (!fetched)
        {
            user.Watchlist.TryApplyPollUpdate(itemId, _ => { });
            return;
        }

        if (notFound)
        {
            if (user.Watchlist.Remove(itemId))
            {
                try
                {
                    await user.SendNotificationHtmlAsync(
                        $"❌ <b>Watched listing removed or sold:</b>\n{WebUtility.HtmlEncode(prevTitle)}");
                }
                catch (Exception ex)
                {
                    BotLog.Write($"Couldn't send watchlist removal alert: {ex.Message}");
                }
            }
            return;
        }

        string updatedTitle = prevTitle;
        string updatedLink = prevLink;
        bool becameReserved = false;
        bool becameActive = false;
        bool priceDropped = false;
        bool targetHitOnFirstPrice = false;
        bool hitTarget = false;
        bool bidIncreased = false;

        bool stillWatched = user.Watchlist.TryApplyPollUpdate(itemId, w =>
        {
            if (probe.Title != "" && w.Title.StartsWith("Listing m"))
            {
                w.Title = probe.Title;
            }
            if (probe.Link != "")
            {
                w.Link = probe.Link;
            }
            updatedTitle = w.Title;
            updatedLink = w.Link;
            prevTarget = w.TargetPrice;

            if (reserved && w.Status != "RESERVED")
            {
                w.Status = "RESERVED";
                becameReserved = true;
            }
            else if (!reserved && w.Status == "RESERVED")
            {
                w.Status = "ACTIVE";
                becameActive = true;
            }

            if (probe.Price > 0 && w.LastPrice > 0 && probe.Price < w.LastPrice)
            {
                prevPrice = w.LastPrice;
                w.LastPrice = probe.Price;
                priceDropped = true;
                hitTarget = w.TargetPrice > 0 && probe.Price <= w.TargetPrice;
            }
            else if (probe.Price > 0 && w.LastPrice == 0)
            {
                w.LastPrice = probe.Price;
                if (w.TargetPrice > 0 && probe.Price <= w.TargetPrice)
                {
                    targetHitOnFirstPrice = true;
                }
            }

            if (probe.HighestBid > w.HighestBid && probe.HighestBid > 0)
            {
                prevHighestBid = w.HighestBid;
                w.HighestBid = probe.HighestBid;
                w.BidCount = probe.BidCount;
                bidIncreased = true;
            }
        });

        if (!stillWatched)
        {
            return;
        }

        string fullUrl = updatedLink.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? updatedLink
            : "https://www.marktplaats.nl" + updatedLink;
        string buttons = Telegram.ListingButtons(fullUrl, itemId, watching: true, user.Settings.IsDutch);

        if (becameReserved)
        {
            try
            {
                await user.SendNotificationHtmlAsync(
                    $"🔒 <b>Watched listing marked Gereserveerd:</b>\n{WebUtility.HtmlEncode(updatedTitle)}",
                    buttons);
            }
            catch (Exception ex)
            {
                BotLog.Write($"Couldn't send watchlist reserved alert: {ex.Message}");
            }
        }
        else if (becameActive)
        {
            try
            {
                await user.SendNotificationHtmlAsync(
                    $"🔓 <b>Watched listing available again:</b>\n{WebUtility.HtmlEncode(updatedTitle)}",
                    buttons);
            }
            catch (Exception ex)
            {
                BotLog.Write($"Couldn't send watchlist active alert: {ex.Message}");
            }
        }

        if (priceDropped)
        {
            string header = hitTarget ? "🎯 <b>WATCH TARGET HIT!</b>" : "📉 <b>Watched listing price drop!</b>";
            try
            {
                await user.SendNotificationHtmlAsync(
                    $"{header}\n{WebUtility.HtmlEncode(updatedTitle)}\n💶 {Listing.FormatEuro(prevPrice)} → <b>{Listing.FormatEuro(probe.Price)}</b>",
                    buttons);
            }
            catch (Exception ex)
            {
                BotLog.Write($"Couldn't send watchlist price drop alert: {ex.Message}");
            }
        }
        else if (targetHitOnFirstPrice)
        {
            try
            {
                await user.SendNotificationHtmlAsync(
                    $"🎯 <b>WATCH TARGET HIT!</b>\n{WebUtility.HtmlEncode(updatedTitle)}\n💶 Now <b>{Listing.FormatEuro(probe.Price)}</b> (target ≤ {Listing.FormatEuro(prevTarget)})",
                    buttons);
            }
            catch (Exception ex)
            {
                BotLog.Write($"Couldn't send watchlist target alert: {ex.Message}");
            }
        }

        if (bidIncreased)
        {
            string bidLine = prevHighestBid > 0
                ? $"{Listing.FormatEuro(prevHighestBid)} → <b>{Listing.FormatEuro(probe.HighestBid)}</b>"
                : $"<b>{Listing.FormatEuro(probe.HighestBid)}</b>";
            try
            {
                await user.SendNotificationHtmlAsync(
                    $"💰 <b>New highest bid on watched listing:</b>\n{WebUtility.HtmlEncode(updatedTitle)}\n{bidLine} ({probe.BidCount} bids)",
                    buttons);
            }
            catch (Exception ex)
            {
                BotLog.Write($"Couldn't send watchlist bid alert: {ex.Message}");
            }
        }

        return;
    }
}

async Task<ImageAnalysis?> AnalyzeThumbnailAsync(string url)
{
    try
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var response = await browserOtherClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 1024 * 1024) return null;
        await response.Content.LoadIntoBufferAsync(1024 * 1024, timeout.Token);
        byte[] bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
        if (bytes.Length > 0) return ImageHasher.Analyze(bytes);
    }
    catch (Exception)
    {
        // Missing thumbnails must never block a text notification.
    }
    return null;
}

async Task<bool> TrySend(
    UserSession user,
    Listing ad,
    string search,
    string forcedAlert = "",
    List<(string SearchKey, string Query, string Reason, string Category, string? LogLine, double Typical, double Saving, string MatchedVia)>? deferredSkips = null)
{
    if (!user.SearchList.TryGetRule(search, out SearchRule? rule) || rule == null)
    {
        return false;
    }

    int effectiveMax = user.AutoPrices.GetEffectiveMaxPrice(rule);

    // Reset per-evaluation fields so a previous search/user attempt never leaks onto this alert
    ad.MatchedSearch = "";
    ad.MatchedSearchKey = "";
    ad.MatchedAlias = "";
    ad.CrossCategoryAlternateRule = "";
    ad.CrossCategorySourceId = 0;
    ad.MentionedPrice = 0;
    ad.Hint = "";
    ad.HintQuestion = "";
    ad.TypicalPrice = 0;
    ad.TypicalCount = 0;
    ad.TypicalVariantLabel = "";
    ad.CatalogNormalPrice = 0;
    ad.CatalogProductName = "";
    ad.CatalogSampleCount = 0;
    ad.CatalogIsFallback = false;
    ad.DealGrade = DealGrade.None;
    ad.PriceDealGrade = DealGrade.None;
    ad.DealPctUnder = 0;
    ad.DealSavingEuros = 0;
    ad.DealGradeReason = "";
    ad.SellerRiskWarning = "";
    ad.BundleValuationSummary = "";
    ad.LowPriorityAccessory = false;
    ad.LowPriorityReason = "";
    ad.LikelyRepostLinkId = "";
    ad.IsLikelyRepostSilent = false;
    ad.EstimatedRepairCost = 0;
    ad.RepairCostSummary = "";
    ad.BatteryHealthPct = -1;
    ad.BatteryPenalty = 0;
    ad.ComputedMaxBuy = 0;
    ad.IsStockPhoto = false;
    ad.StockPhotoWarning = "";
    ad.RedFlagLine = "";
    ad.LiquidityNote = "";
    ad.RepostInfo = "";
    ad.CrossSellerRepost = false;
    ad.FaultReason = "";
    ad.ScamWarning = "";
    ad.BonusInfo = "";
    ad.FarPickupNotice = "";
    ad.SafetyOldPostNote = "";
    ad.AiVerdict = "";
    ad.AiReason = "";
    ad.AiResale = "";
    ad.AiMaxBid = "";
    ad.AiPlate = "";
    ad.AiOpener = "";
    ad.AiLimitNote = "";
    ad.LaptopKeyboardEra = "";
    ad.LaptopKeyboardCue = "";
    ad.LikelyBusiness = false;
    ad.EstimatedProfit = null;
    ad.OverBudget = false;
    ad.UserBudget = 0;
    ad.RdwInfo = null;
    ad.LicensePlate = "";
    ad.CarYear = 0;
    ad.CarMileageKm = -1;
    ad.CarFuel = "";
    ad.CarGearbox = "";
    if (forcedAlert is not ("PRICE DROP" or "PRICE ERROR"))
    {
        ad.OldPrice = 0;
    }
    ad.PopulateCarFieldsFromAttributes();

    bool Skip(string reason, string category = "other", string? logLine = null)
    {
        double skipTypical = ad.CatalogNormalPrice > 0 ? ad.CatalogNormalPrice : ad.TypicalPrice;
        double skipAsk = Filters.GetEffectiveAskingPrice(ad);
        double skipSaving = skipTypical > 0 && skipAsk > 0 ? Math.Round(skipTypical - skipAsk, 2) : 0;
        if (deferredSkips != null)
        {
            deferredSkips.Add((rule.Key, rule.Query, reason, category, logLine, skipTypical, skipSaving, ad.MatchedVia));
            return false;
        }
        if (!string.IsNullOrEmpty(logLine))
        {
            BotLog.Write(logLine);
        }
        string cfgVer = user.SearchList.ComputeConfigVersion();
        string skipRoute = !string.IsNullOrWhiteSpace(ad.FoundVia) ? ad.FoundVia : ad.Source;
        user.Lifecycle.RecordSkip(ad, rule.Key, skipRoute, reason, cfgVer);
        user.Lifecycle.SaveIfNeeded();
        user.Digest.RecordFilteredOut();
        user.Stats.RecordFiltered(rule.Key);
        user.Feed.RecordSkipped(ad, rule.Query, reason, category);
        EventLog.Write("skipped", new
        {
            user = EventLog.HashUser(user.ChatId),
            id = ad.Id,
            source = ad.Source,
            route = skipRoute,
            search = rule.Query,
            searchKey = rule.Key,
            configVersion = cfgVer,
            title = ad.Title,
            price = ad.Price,
            priceType = ad.PriceType,
            category = ad.CategoryId,
            typical = skipTypical,
            saving = skipSaving,
            matchedVia = ad.MatchedVia,
            matchedAlias = ad.MatchedAlias,
            reason
        });
        return false;
    }

    bool isMarktplaats = ad.Source.Equals("Marktplaats", StringComparison.OrdinalIgnoreCase);
    Task<ImageAnalysis?>? thumbnail = null;
    string[] globalSkip = user.Blocklist.GetGlobalSkipWordsArray();
    string via = "search";
    string matchedAlias = "";
    bool coreMatch = !isMarktplaats || Filters.MatchesListing(rule.Query, ad, out via, out matchedAlias);
    ad.MatchedVia = via;
    ad.MatchedAlias = matchedAlias;

    // Cross-search dedupe by ad ID: never send the same ad twice unless it's a >=10% price drop
    if (forcedAlert != "PRICE DROP" && user.HasSeen(ad.Id))
    {
        return false;
    }
    if (forcedAlert == "PRICE DROP" && (ad.OldPrice <= 0 || ad.Price <= 0 || ad.Price > ad.OldPrice * 0.90))
    {
        return false;
    }

    if (isMarktplaats && rule.SubCategory != 0 && ad.CategoryId != 0 && ad.CategoryId != rule.SubCategory)
    {
        if (Filters.IsAllowedCrossCategoryMatch(ad, rule))
        {
            ad.CrossCategoryAlternateRule = rule.Key;
            ad.CrossCategorySourceId = ad.CategoryId;
        }
        else
        {
            return Skip($"Wrong subcategory ({ad.CategoryId})");
        }
    }

    if (user.Blocklist.IsSellerBlocked(ad.SellerName))
    {
        return Skip($"Blocked seller: {ad.SellerName}", "business", $"Skipped (blocked seller '{ad.SellerName}'): {ad.Title}");
    }

    if (Filters.IsNotForSale(ad.Title))
    {
        return Skip("Not for sale (gezocht/reparatie/inkoop)");
    }

    if (isMarktplaats)
    {
        if (!coreMatch)
        {
            // Log listings in the right category under max that failed ONLY on title words so Sunday tune-up can suggest aliases
            if (ad.Price > 0 && ad.Price <= effectiveMax &&
                (rule.MinPrice <= 0 || ad.Price >= rule.MinPrice) &&
                Filters.FindAccessoryWord(ad.Title, rule.Query) == "" &&
                Filters.FindSkipWord(ad.Title, ad.Description, rule.SkipWords, rule.Query) == "" &&
                Filters.FindSkipWord(ad.Title, ad.Description, globalSkip, rule.Query) == "")
            {
                user.TuneUp.RecordMissedTitle(rule.Key, rule.Query, ad.Title, ad.Price);
            }
            return Skip("Title missing core search words");
        }
    }
    else if (!Filters.MatchesSearch(rule.Query, ad, out string nonMpAlias))
    {
        return Skip("Title/snippet doesn't match search");
    }
    else if (nonMpAlias != "")
    {
        ad.MatchedAlias = nonMpAlias;
    }

    if (Filters.IsIncompleteRx6600M(ad, rule))
    {
        return Skip("Incomplete mobile RX 6600M (not complete PCIe card)", "other");
    }

    if (!Filters.HasCpuIncludedEvidence(ad, rule, out string cpuIncludedReason))
    {
        return Skip(cpuIncludedReason, "other");
    }

    string emptyBoxPhrase = Filters.FindEmptyBoxPhrase(ad.Title, ad.Description);
    if (emptyBoxPhrase != "")
    {
        return Skip($"Empty box: {emptyBoxPhrase}", "skipWord", $"Skipped (empty box '{emptyBoxPhrase}'): {ad.Title}");
    }

    string lowPriorityPhrase = Filters.FindAccessoryOnlyLowPriorityPhrase(ad.Title, rule.Query);
    if (lowPriorityPhrase != "")
    {
        ad.LowPriorityAccessory = true;
        ad.LowPriorityReason = lowPriorityPhrase;
    }

    string accessoryWord = Filters.FindAccessoryWord(ad.Title, rule.Query);
    if (accessoryWord != "")
    {
        return Skip($"Accessory skip: {accessoryWord}", "skipWord", $"Skipped (accessory '{accessoryWord}'): {ad.Title}");
    }

    string badWord = Filters.FindSkipWord(ad.Title, ad.Description, rule.SkipWords, rule.Query);
    if (badWord == "")
    {
        badWord = Filters.FindSkipWord(ad.Title, ad.Description, globalSkip, rule.Query);
    }
    if (badWord != "")
    {
        return Skip($"Skip word: {badWord}", "skipWord", $"Skipped ({badWord}): {ad.Title}");
    }

    string earlyCarSkip = Filters.CheckCarFilters(ad, rule);
    if (earlyCarSkip != "")
    {
        return Skip(earlyCarSkip, "other", $"Skipped ({earlyCarSkip}): {ad.Title}");
    }

    bool earlyBonusBoost = false;
    int bonusSubCat = ad.CategoryId > 0 ? ad.CategoryId : rule.SubCategory;
    HardwareLot? earlyLot = HardwareLot.Detect(ad.Title, ad.Description, ad.PriceType);
    if (!rule.IsCarRule && !(earlyLot?.SuppressesLotBonus ?? false))
    {
        ad.BonusInfo = Filters.FindBundleBonus(ad.Title + "\n" + ad.Description, rule.Query, out earlyBonusBoost, rule.Category, bonusSubCat);
    }
    int bonusMax = effectiveMax > 0 ? (int)Math.Ceiling(effectiveMax * 1.5) : effectiveMax;
    // For CPU/motherboard ads priced between max and 1.5x max, defer the price skip until after
    // AddPageDetails (capped at 20 speculative fetches/hour) so "gratis moederbord" buried lower
    // in the full description is still caught without hurting GPU/alert latency.
    bool isSpeculativeBonusCheck = isMarktplaats && !earlyBonusBoost && effectiveMax > 0 &&
                                   ad.Price > effectiveMax && ad.Price <= bonusMax &&
                                   Filters.CanHaveHiddenValuableBonus(rule) &&
                                   !IsSkippingDetails() &&
                                   limiter.CurrentMaxRequestsPerHour >= 450 &&
                                   limiter.HasBonusPageBudget(20);
    int earlyPriceLimit = (earlyBonusBoost || isSpeculativeBonusCheck) ? bonusMax : effectiveMax;

    if (ad.Price > earlyPriceLimit)
    {
        return Skip($"Over max price ({Listing.FormatEuro(ad.Price)} > €{earlyPriceLimit})", "price");
    }

    if (rule.MinPrice > 0 && ad.Price > 0 && ad.Price < rule.MinPrice)
    {
        return Skip($"Under min price ({Listing.FormatEuro(ad.Price)} < €{rule.MinPrice})", "price");
    }

    // Filter out non-matching "Bieden" listings BEFORE fetching detail pages so we never waste Marktplaats requests
    if (ad.Price == 0 && ad.PriceType != "FREE")
    {
        double earlyMentioned = Filters.ExtractMentionedPrice(ad.Title + "\n" + ad.Description);
        if (earlyMentioned > 0)
        {
            ad.MentionedPrice = earlyMentioned;
        }
        if (!rule.Bieden)
        {
            if (earlyMentioned > 0)
            {
                if (earlyMentioned > earlyPriceLimit)
                {
                    return Skip($"Bieden mentions {Listing.FormatEuro(earlyMentioned)} > max €{earlyPriceLimit}", "price",
                        $"Skipped (snippet mentions {Listing.FormatEuro(earlyMentioned)} > max €{earlyPriceLimit}): {ad.Title}");
                }
                if (rule.MinPrice > 0 && earlyMentioned < rule.MinPrice)
                {
                    return Skip($"Bieden mentions {Listing.FormatEuro(earlyMentioned)} < min €{rule.MinPrice}", "price");
                }
            }
            else if (ad.PriceType != "MIN_BID")
            {
                return Skip("Bieden with no price (add 'bieden' flag to allow)", "price");
            }
        }
        else if (earlyMentioned > 0 &&
                 user.Settings.SkipHighDescriptionPrice &&
                 earlyMentioned > earlyPriceLimit * 1.35)
        {
            return Skip($"Description mentions {Listing.FormatEuro(earlyMentioned)}", "price",
                $"Skipped (snippet mentions {Listing.FormatEuro(earlyMentioned)} > max €{earlyPriceLimit}): {ad.Title}");
        }
    }

    string earlyOldCpu = Filters.FindOldCpu(ad, rule.Query);
    if (earlyOldCpu != "")
    {
        return Skip($"Old CPU: {earlyOldCpu}", "other", $"Skipped (old CPU '{earlyOldCpu}'): {ad.Title}");
    }

    int effectiveMaxKm = rule.MaxKm > 0 ? rule.MaxKm : user.Settings.PickupKm;
    bool isNearby = ad.DistanceKm >= 0 && ad.DistanceKm <= effectiveMaxKm;
    bool isFarPickupOnly = !ad.CanShip && !isNearby;
    double earlyPickupPrice = Filters.GetEffectiveAskingPrice(ad);
    if (isFarPickupOnly && (ad.DistanceKm < 0 || (earlyPickupPrice <= 0 && !ad.PriceType.Equals("MIN_BID", StringComparison.OrdinalIgnoreCase))))
    {
        return Skip($"Pickup only ({ad.DistanceKm} km > {effectiveMaxKm} km)");
    }

    bool isRetailOutlet = ad.Source.Equals("Coolblue Tweedekans", StringComparison.OrdinalIgnoreCase);
    if (!isRetailOutlet && user.Settings.SkipLikelyBusinesses && BusinessFilter.Score(ad) >= 2)
    {
        return Skip("Likely business (BusinessFilter)", "business", $"Skipped (likely business): {ad.Title}");
    }

    bool isVinted = ad.Source.Equals("Vinted", StringComparison.OrdinalIgnoreCase);
    if (isVinted && user.Settings.VintedNlBeOnly)
    {
        if (ad.CountryCode == "")
        {
            string foreignLang = VintedSource.DetectNonNlBeLanguage(ad.Title + " " + ad.Description);
            if (VintedSource.IsDefinitelyNonNlBeLanguage(foreignLang))
            {
                return Skip($"Vinted foreign-language listing ({foreignLang})", "other",
                    $"Skipped (Vinted {foreignLang} pre-filter): {ad.Title}");
            }
            ad.CountryCode = await vintedSource.FetchItemCountryAsync(browserOtherClient, ad.Id, ad.Link);
        }
        if (ad.CountryCode != "" && !VintedSource.IsNlOrBe(ad.CountryCode))
        {
            return Skip($"Vinted seller outside NL/BE ({ad.CountryCode})", "other",
                $"Skipped (Vinted non-NL/BE '{ad.CountryCode}'): {ad.Title}");
        }
        if (ad.CountryCode != "")
        {
            ad.City = ad.CountryCode.Equals("NL", StringComparison.OrdinalIgnoreCase)
                ? "Nederland (Vinted)"
                : "België (Vinted)";
        }
    }

    ad.MatchedSearch = rule.Query;
    ad.MatchedSearchKey = rule.Key;
    ad.CategoryName = categoryNames.GetValueOrDefault(ad.CategoryId, "");
    if (isMarktplaats)
    {
        if (ad.IsReserved)
        {
            return Skip("Already Gereserveerd", "other");
        }

        // Apply 24h cached seller profile before deciding whether a detail-page fetch is even needed
        bool sellerCached = sellerCache.TryApply(ad);
        if (ad.SellerType == "TRADER")
        {
            return Skip("Business account (TRADER)", "business", $"Skipped (business, cached): {ad.Title}");
        }

        // Reject clearly non-broken listings BEFORE detail fetch when the search snippet is already complete
        if (rule.Defect && !SellerInfoCache.DescriptionLooksTruncated(ad.Description) && Filters.FindFaultWord(ad) == "")
        {
            double earlyTypical = 0;
            int earlyTypCount = 0;
            if (ad.Price >= 15 && ad.CategoryId > 0)
            {
                bool earlyIsWinLaptop = Filters.ClassifyProductType(ad, rule) == Filters.ProductCategoryType.WindowsLaptop;
                VariantInfo? earlyVar = VariantClassifier.Extract(ad.Title, rule.Query, ad.Description);
                if (!(earlyIsWinLaptop && (earlyVar == null || VariantClassifier.IsAmbiguousKey(earlyVar.Key))))
                {
                    string earlyBand = VariantClassifier.ClassifyConditionBand(ad.Condition, ad.Title, ad.Description);
                    List<double> earlySold = user.SoldTracker.GetRecentSoldPrices(
                        rule.Key, ad.CategoryId, 30, variantKey: earlyVar?.Key, conditionBand: earlyBand);
                    earlyTypical = user.History.TypicalPrice(
                        rule.Key, ad.CategoryId, out earlyTypCount, earlySold,
                        ad.Title, ad.Description, out _, listingCondition: ad.Condition);
                }
            }
            if (!(ad.Price >= 15 && earlyTypical > 0 && earlyTypCount >= 8 && ad.Price <= earlyTypical * 0.4))
            {
                return Skip("Doesn't look broken (defect flag)", "other", $"Skipped (doesn't look broken, pre-detail): {ad.Title}");
            }
        }

        // Reject low-saving far pickup-only ads BEFORE fetching detail pages (0 wasted requests / AI calls),
        // computing the variant typical price & saving first so high-saving deals (including MIN_BID) survive
        // and skipped events record the computed typical price and saving.
        if (isFarPickupOnly && Filters.GetEffectiveAskingPrice(ad) > 0)
        {
            CatalogPriceResolution? preFarCat = productCatalog.ResolveForListing(ad, rule, user.History, user.SoldTracker);
            double preFarTyp = 0;
            int preFarCnt = 0;
            string preFarLbl = "";
            if (preFarCat == null && ad.CategoryId > 0)
            {
                bool preIsWinLaptop = Filters.ClassifyProductType(ad, rule) == Filters.ProductCategoryType.WindowsLaptop;
                VariantInfo? preVar = VariantClassifier.Extract(ad.Title, rule.Query, ad.Description);
                if (!(preIsWinLaptop && (preVar == null || VariantClassifier.IsAmbiguousKey(preVar.Key))))
                {
                    string preBand = VariantClassifier.ClassifyConditionBand(ad.Condition, ad.Title, ad.Description);
                    List<double> preSold = user.SoldTracker.GetRecentSoldPrices(
                        rule.Key, ad.CategoryId, 30, variantKey: preVar?.Key, conditionBand: preBand);
                    preFarTyp = user.History.TypicalPrice(
                        rule.Key, ad.CategoryId, out preFarCnt, preSold,
                        ad.Title, ad.Description, out preFarLbl, listingCondition: ad.Condition);
                }
            }
            Listing preProbe = new Listing
            {
                Source = ad.Source,
                Title = ad.Title,
                Description = ad.Description,
                CategoryId = ad.CategoryId,
                Price = ad.Price,
                PriceType = ad.PriceType,
                HighestBid = ad.HighestBid,
                MentionedPrice = ad.MentionedPrice,
                DistanceKm = ad.DistanceKm,
                IsAuction = ad.IsAuction,
                UsedFallbackParse = ad.UsedFallbackParse,
                SellerType = ad.SellerType,
                SellerYears = ad.SellerYears,
                SellerReviewCount = ad.SellerReviewCount,
                SellerVerificationKnown = ad.SellerVerificationKnown,
                CatalogNormalPrice = preFarCat?.NormalPrice ?? 0,
                CatalogIsFallback = preFarCat?.IsFallback ?? false,
                CatalogSampleCount = preFarCat?.SampleCount ?? 0,
                TypicalPrice = preFarCat != null ? preFarCat.NormalPrice : preFarTyp,
                TypicalCount = preFarCat != null ? (preFarCat.IsFallback ? Math.Max(preFarCnt, 5) : preFarCat.SampleCount) : preFarCnt,
                TypicalVariantLabel = preFarCat?.ProductName ?? preFarLbl,
                DealGrade = preFarCat != null ? DealGrader.Evaluate(ad, rule, preFarCat.NormalPrice).Grade : DealGrade.None
            };
            if (ad.SellerVerificationKnown)
            {
                preProbe.SellerVerified = ad.SellerVerified;
            }
            if (!Filters.ShouldAllowFarPickupOnly(preProbe, rule, "", out _, out double preResolvedTypical, out _))
            {
                if (preFarCat != null)
                {
                    ad.CatalogNormalPrice = preFarCat.NormalPrice;
                }
                ad.TypicalPrice = preResolvedTypical;
                return Skip($"Pickup only ({ad.DistanceKm} km > {effectiveMaxKm} km)");
            }
        }

        bool needDetails = SellerInfoCache.NeedsDetailFetch(ad, rule, sellerCached, isSpeculativeBonusCheck);
        if (needDetails)
        {
            if (isSpeculativeBonusCheck && !ad.PageDetailsLoaded && !limiter.TryConsumeBonusPageBudget(20))
            {
                return Skip($"Over max price ({Listing.FormatEuro(ad.Price)} > €{effectiveMax})", "price");
            }
            // The thumbnail comes from the image host. Overlap its timeout with
            // the existing detail wait and still check the hash before delivery.
            if (rule.Urgent && ad.Photo != "" && ad.PhotoHash == "")
                thumbnail = AnalyzeThumbnailAsync(ad.Photo);
            bool optionalDetail = !rule.Urgent && (isSpeculativeBonusCheck ||
                !SellerInfoCache.NeedsDetailFetch(ad, rule, sellerCached: true, isSpeculativeBonusCheck: false));
            var (_, pageNotFound, pageReserved) = await AddPageDetails(ad, optional: optionalDetail);
            if (pageNotFound)
            {
                return Skip("Listing already sold/removed", "other");
            }
            if (pageReserved)
            {
                return Skip("Already Gereserveerd", "other");
            }
            if (!string.IsNullOrWhiteSpace(ad.Description))
            {
                user.History.UpdateDescription(ad.Id, ad.Description);
            }
        }
    }

    string lateCarSkip = Filters.CheckCarFilters(ad, rule);
    if (lateCarSkip != "")
    {
        return Skip(lateCarSkip, "other", $"Skipped ({lateCarSkip}): {ad.Title}");
    }

    bool allowBonusBoost = false;
    HardwareLot? lateLot = HardwareLot.Detect(ad.Title, ad.Description, ad.PriceType);
    if (!rule.IsCarRule && !(lateLot?.SuppressesLotBonus ?? false))
    {
        ad.BonusInfo = Filters.FindBundleBonus(ad.Title + "\n" + ad.Description, rule.Query, out allowBonusBoost, rule.Category, ad.CategoryId > 0 ? ad.CategoryId : rule.SubCategory);
    }
    int priceLimit = (allowBonusBoost && effectiveMax > 0)
        ? (int)Math.Ceiling(effectiveMax * 1.5)
        : effectiveMax;

    if (ad.Price > priceLimit)
    {
        return Skip($"Over max price ({Listing.FormatEuro(ad.Price)} > €{priceLimit})", "price",
            $"Skipped (page price {Listing.FormatEuro(ad.Price)} > max €{priceLimit}): {ad.Title}");
    }

    if (rule.MinPrice > 0 && ad.Price > 0 && ad.Price < rule.MinPrice)
    {
        return Skip($"Under min price ({Listing.FormatEuro(ad.Price)} < €{rule.MinPrice})", "price");
    }

    if (ad.HighestBid > priceLimit)
    {
        return Skip($"Highest bid {Listing.FormatEuro(ad.HighestBid)} > max €{priceLimit}", "other",
            $"Skipped (highest bid {Listing.FormatEuro(ad.HighestBid)} > max €{priceLimit}): {ad.Title}");
    }

    // "Bieden" with no price (including MIN_BID with priceCents 0; excludes FREE): only allow when
    // title/description mentions a price <= max, or when the search explicitly has the 'bieden' flag.
    if (ad.Price == 0 && ad.PriceType != "FREE")
    {
        ad.MentionedPrice = Filters.ExtractMentionedPrice(ad.Title + "\n" + ad.Description);
        if (!rule.Bieden)
        {
            if (ad.MentionedPrice <= 0)
            {
                return Skip("Bieden with no price (add 'bieden' flag to allow)", "price");
            }
            if (ad.MentionedPrice > priceLimit)
            {
                return Skip($"Bieden mentions {Listing.FormatEuro(ad.MentionedPrice)} > max €{priceLimit}", "price",
                    $"Skipped (mentions {Listing.FormatEuro(ad.MentionedPrice)} > max €{priceLimit}): {ad.Title}");
            }
            if (rule.MinPrice > 0 && ad.MentionedPrice < rule.MinPrice)
            {
                return Skip($"Bieden mentions {Listing.FormatEuro(ad.MentionedPrice)} < min €{rule.MinPrice}", "price");
            }
        }
        else if (ad.MentionedPrice > 0 &&
                 user.Settings.SkipHighDescriptionPrice &&
                 ad.MentionedPrice > priceLimit * 1.35)
        {
            return Skip($"Description mentions {Listing.FormatEuro(ad.MentionedPrice)}", "price",
                $"Skipped (description mentions {Listing.FormatEuro(ad.MentionedPrice)} > max €{priceLimit}): {ad.Title}");
        }
    }

    // Only check non-accessory skip words against full description (accessory words like "hoes" are title-only!)
    string lateBadWord = Filters.FindSkipWord("", ad.Description, rule.SkipWords, rule.Query);
    if (lateBadWord == "")
    {
        lateBadWord = Filters.FindSkipWord("", ad.Description, globalSkip, rule.Query);
    }
    if (lateBadWord != "")
    {
        return Skip($"Skip word (description): {lateBadWord}", "skipWord",
            $"Skipped ({lateBadWord}, in full description): {ad.Title}");
    }

    if (ad.SellerType == "TRADER")
    {
        return Skip("Business account (TRADER)", "business", $"Skipped (business): {ad.Title}");
    }

    ad.LikelyBusiness = !isRetailOutlet && BusinessFilter.Score(ad) >= 2;
    if (ad.LikelyBusiness && user.Settings.SkipLikelyBusinesses)
    {
        return Skip("Likely business (BusinessFilter)", "business", $"Skipped (likely business): {ad.Title}");
    }

    string fullAdText = ad.Title + ". " + ad.Description;
    int hintRepairCost = hints.EstimateRepairCost(fullAdText, out List<RepairHint> matchedHints, out bool hintIncludesBattery);
    if (matchedHints.Count > 0)
    {
        ad.Hint = matchedHints[0].Text;
        ad.HintQuestion = matchedHints[0].Question;
    }

    ad.BatteryHealthPct = Filters.ExtractBatteryHealthPct(fullAdText);
    ad.BatteryPenalty = Filters.ComputeBatteryPenalty(ad.BatteryHealthPct, ad, rule);
    {
        double totalRepair = hintRepairCost;
        List<string> repairParts = new List<string>();
        if (hintRepairCost > 0)
        {
            repairParts.Add($"hints €{hintRepairCost}");
        }
        if (ad.BatteryPenalty > 0)
        {
            if (hintIncludesBattery)
            {
                int existingBattCost = matchedHints
                    .Where(h => h.Words.Any(w => w.Contains("accu") || w.Contains("batterij")))
                    .Sum(h => h.EstimatedCost);
                if (ad.BatteryPenalty > existingBattCost)
                {
                    totalRepair += ad.BatteryPenalty - existingBattCost;
                }
                repairParts.Add($"battery {ad.BatteryHealthPct}%");
            }
            else
            {
                totalRepair += ad.BatteryPenalty;
                repairParts.Add($"battery {ad.BatteryHealthPct}% €{(int)ad.BatteryPenalty}");
            }
        }
        ad.EstimatedRepairCost = totalRepair;
        ad.RepairCostSummary = string.Join(" + ", repairParts);
    }

    // Resolve strict product catalog normal price FIRST so grade line, TypicalPrice, maxBuy, Est. profit,
    // and AI prompt all agree on ONE single typical price per alert (never two disagreeing numbers).
    CatalogPriceResolution? catalogPrice = productCatalog.ResolveForListing(ad, rule, user.History, user.SoldTracker);
    if (catalogPrice != null)
    {
        ad.CatalogNormalPrice = catalogPrice.NormalPrice;
        ad.CatalogProductName = catalogPrice.ProductName;
        ad.CatalogSampleCount = catalogPrice.SampleCount;
        ad.CatalogIsFallback = catalogPrice.IsFallback;

        if (!DealGrader.PassesMinimumSaving(ad, rule, catalogPrice.NormalPrice, user.Settings.MinSavingEuros, out string minSavingSkip))
        {
            return Skip(minSavingSkip, "price", $"Skipped ({minSavingSkip}): {ad.Title}");
        }
    }

    // TypicalPrice is unified with CatalogNormalPrice when the product is in the catalog;
    // otherwise computed per search + Marktplaats category ID + variant + condition band.
    // Windows laptops with unknown/ambiguous variants stay blank so they never show misleading "% under" or fast-mover notes.
    bool isWindowsLaptop = Filters.ClassifyProductType(ad, rule) == Filters.ProductCategoryType.WindowsLaptop;
    if (isMarktplaats && ad.Price > 0 && ad.CategoryId > 0)
    {
        VariantInfo? adVariant = VariantClassifier.Extract(ad.Title, rule.Query, ad.Description);
        if (adVariant != null)
        {
            user.History.UpdateVariant(ad.Id, adVariant);
        }
        bool unknownLaptopVariant = isWindowsLaptop && (adVariant == null || VariantClassifier.IsAmbiguousKey(adVariant.Key));
        if (!unknownLaptopVariant && adVariant?.Family != "lot")
        {
            string adCondBand = VariantClassifier.ClassifyConditionBand(ad.Condition, ad.Title, ad.Description);
            List<double> soldPrices = user.SoldTracker.GetRecentSoldPrices(
                rule.Key, ad.CategoryId, 30, variantKey: adVariant?.Key, conditionBand: adCondBand);
            double histTypical = user.History.TypicalPrice(
                rule.Key, ad.CategoryId, out int count, soldPrices,
                ad.Title, ad.Description, out string variantLabel, listingCondition: ad.Condition);
            ad.TypicalPrice = histTypical;
            ad.TypicalCount = count;
            ad.TypicalVariantLabel = variantLabel;
            ad.LiquidityNote = user.SoldTracker.GetLiquidityNote(
                rule.Key, ad.CategoryId, count, 30,
                variantKey: adVariant?.Key,
                strictVariant: adVariant?.StrictIsolation == true || isWindowsLaptop);
        }
    }

    if (catalogPrice != null && catalogPrice.NormalPrice > 0)
    {
        ad.TypicalPrice = catalogPrice.NormalPrice;
        ad.TypicalCount = catalogPrice.IsFallback ? Math.Max(ad.TypicalCount, 5) : catalogPrice.SampleCount;
        ad.TypicalVariantLabel = catalogPrice.ProductName;
    }

    if (rule.Defect)
    {
        string faultWord = Filters.FindFaultWord(ad);
        if (faultWord != "")
        {
            ad.FaultReason = $"🛠️ Fault: {faultWord}";
        }
        else if ((!isVinted || ad.Price >= 20) && ad.Price >= 15 && ad.TypicalPrice > 0 && ad.TypicalCount >= 8 && ad.Price <= ad.TypicalPrice * 0.4)
        {
            ad.FaultReason = "🤔 No fault mentioned, but very cheap: ask what's wrong";
        }
        else
        {
            return Skip("Doesn't look broken (defect flag)", "other", $"Skipped (doesn't look broken): {ad.Title}");
        }
    }

    ad.EstimatedShipping = Filters.EstimateShippingCost(ad);
    ad.ComputedMaxBuy = Filters.ComputeMaxBuy(ad, rule);
    if (ad.TypicalPrice > 0 && ad.Price > 0 && !ad.IsAuction)
    {
        double extraShipping = ad.Source.Equals("eBay.de", StringComparison.OrdinalIgnoreCase) ? 0 : ad.EstimatedShipping;
        ad.EstimatedProfit = Math.Round(ad.TypicalPrice * 0.85 - ad.Price - extraShipping - ad.EstimatedRepairCost);
    }

    if (user.Settings.IsBudgetActive)
    {
        double checkPrice = ad.Price > 0 ? ad.Price : (ad.HighestBid > 0 ? ad.HighestBid : ad.MentionedPrice);
        if (checkPrice > user.Settings.BudgetEuros)
        {
            ad.OverBudget = true;
            ad.UserBudget = user.Settings.BudgetEuros;
        }
    }

    string oldCpu = Filters.FindOldCpu(ad, rule.Query);
    if (oldCpu != "")
    {
        return Skip($"Old CPU: {oldCpu}", "other", $"Skipped (old CPU '{oldCpu}'): {ad.Title}");
    }

    ad.ScamWarning = Filters.FindScamSigns(ad);
    ad.RedFlagLine = Filters.GetRedFlagChecklist(ad, rule, user.Settings.IsDutch);

    if (ad.Photo != "" && ad.PhotoHash == "" &&
        await (thumbnail ?? AnalyzeThumbnailAsync(ad.Photo)) is ImageAnalysis analysis)
    {
        ad.PhotoHash = analysis.Hash;
        user.History.SetPhotoHash(ad.Id, ad.PhotoHash);
        if (!isRetailOutlet && analysis.LooksLikeStockPhoto)
        {
            ad.IsStockPhoto = true;
            ad.StockPhotoWarning = analysis.StockReason;
        }
    }

    if (!isRetailOutlet && !ad.IsStockPhoto && ad.PhotoHash != "")
    {
        int reusedTitles = user.History.CountStockPhotoReuse(ad.PhotoHash, ad.Id, ad.Title);
        if (reusedTitles >= 2)
        {
            ad.IsStockPhoto = true;
            ad.StockPhotoWarning = $"same photo used on {reusedTitles}+ unrelated ads";
        }
    }

    ListingHistory.RepostAssessment repostAssess = user.History.AssessLikelyRepost(ad);
    if (repostAssess.Kind == ListingHistory.RepostKind.LikelyRepostSameSeller && repostAssess.PreviousEntry != null)
    {
        ad.LikelyRepostLinkId = repostAssess.PreviousEntry.Id;
        ad.IsLikelyRepostSilent = repostAssess.ShouldTagSilently;
        string prevDate = repostAssess.PreviousEntry.FirstSeen.ToString("d MMM", CultureInfo.InvariantCulture);
        ad.RepostInfo = $"Likely repost of {repostAssess.PreviousEntry.Id} from {prevDate} ({repostAssess.Reason})";
        if (repostAssess.PreviousEntry.Price > 0)
        {
            ad.RepostInfo += $" at {Listing.FormatEuro(repostAssess.PreviousEntry.Price)}";
        }
    }
    else if (repostAssess.Kind == ListingHistory.RepostKind.GenuinePriceDrop && repostAssess.PreviousEntry != null)
    {
        ad.LikelyRepostLinkId = repostAssess.PreviousEntry.Id;
        ad.RepostInfo = $"Relisted cheaper than {repostAssess.PreviousEntry.Id} ({Listing.FormatEuro(repostAssess.PreviousEntry.Price)} → {Listing.FormatEuro(ad.Price)})";
    }
    else if (repostAssess.Kind != ListingHistory.RepostKind.ExpandedOrSecondUnit)
    {
        HistoryEntry? earlier = user.History.FindRepost(ad, out bool matchedByPhoto, out bool crossSeller);
        if (earlier != null)
        {
            ad.CrossSellerRepost = crossSeller;
            ad.LikelyRepostLinkId = earlier.Id;
            string prevDate = earlier.FirstSeen.ToString("d MMM", CultureInfo.InvariantCulture);
            if (crossSeller)
            {
                string prevSeller = earlier.Seller != "" ? $" (was {earlier.Seller})" : "";
                ad.RepostInfo = matchedByPhoto
                    ? $"Same photo on {prevDate}{prevSeller}"
                    : $"Repost under new ID since {prevDate}{prevSeller}";
            }
            else
            {
                ad.RepostInfo = matchedByPhoto
                    ? $"Same photo posted on {prevDate} (\"{earlier.Title}\")"
                    : $"Posted before on {prevDate}";
            }
            if (earlier.Price > 0)
            {
                ad.RepostInfo += $" for {Listing.FormatEuro(earlier.Price)}";
            }
        }
    }

    // Compute alert badge & deterministic DealGrade AFTER unified TypicalPrice, maxBuy, StockPhoto, Repost, and New Account check
    bool riskySellerAlert = !isVinted && !ad.IsAuction && (Filters.IsTooGoodToBeTrue(ad, rule) ||
             (Filters.IsRiskyNewAccount(ad) && ad.Price >= 15 && ad.TypicalPrice > 0 && ad.TypicalCount >= 8 && ad.Price <= ad.TypicalPrice * 0.60));
    string alert = "";
    if (riskySellerAlert && forcedAlert != "PRICE ERROR")
    {
        alert = "⚠️ CHECK SELLER";
    }
    else if (forcedAlert != "")
    {
        alert = forcedAlert;
    }
    else if (!isVinted && Filters.IsSuperDeal(ad, rule))
    {
        alert = "SUPER DEAL";
    }
    else if (rule.Urgent)
    {
        alert = "URGENT";
    }

    if ((ad.CategoryId is 328 or 335 or 343 || rule.SubCategory is 328 or 335 or 343) &&
        !rule.IsCarRule && HardwareLot.Detect(ad.Title, ad.Description, ad.PriceType) == null)
    {
        BundleValuationResult bundleVal = BundleValuator.EvaluateListing(ad, productCatalog, user.History, user.SoldTracker, user.FlipTracker);
        if (!string.IsNullOrEmpty(bundleVal.SummaryLine))
        {
            ad.BundleValuationSummary = bundleVal.SummaryLine;
        }
    }

    if (catalogPrice != null)
    {
        DealGradeEvaluation gradeEval = DealGrader.Evaluate(ad, rule, catalogPrice.NormalPrice);
        ad.DealGrade = gradeEval.Grade;
        ad.PriceDealGrade = gradeEval.PriceGrade;
        ad.DealPctUnder = gradeEval.PctUnder;
        ad.DealSavingEuros = gradeEval.SavingEuros;
        ad.DealGradeReason = gradeEval.Reason;
        ad.SellerRiskWarning = gradeEval.SellerRiskReason;

        if (ad.DealGrade == DealGrade.Check && forcedAlert != "PRICE ERROR")
        {
            alert = "⚠️ CHECK SELLER";
        }
        else if (ad.DealGrade == DealGrade.Steal && alert is "" or "URGENT")
        {
            alert = "STEAL";
        }
        else if (ad.DealGrade == DealGrade.Bargain && alert == "")
        {
            alert = "BARGAIN";
        }
        else if (ad.DealGrade is DealGrade.Good or DealGrade.Bidding && forcedAlert == "")
        {
            alert = "";
        }
    }
    if (ad.LowPriorityAccessory && alert is "URGENT" or "SUPER DEAL" or "STEAL" or "BARGAIN")
    {
        alert = "";
    }

    if (isFarPickupOnly)
    {
        if (!Filters.ShouldAllowFarPickupOnly(ad, rule, alert, out string farPickupNotice))
        {
            return Skip($"Pickup only ({ad.DistanceKm} km > {effectiveMaxKm} km)");
        }
        ad.FarPickupNotice = farPickupNotice;
        if (alert.Equals("URGENT", StringComparison.OrdinalIgnoreCase))
        {
            alert = "";
        }
    }

    bool isDefectContext = rule.Defect || Filters.QueryHasFaultWords(rule.Query);
    List<(bool Good, string Title, double Price)> feedbackExamples = EventLog.GetFeedbackExamples(rule.Key, 3, 3, userHash: EventLog.HashUser(user.ChatId));
    AiPriority aiPriority = isFarPickupOnly ? AiPriority.Normal : AiGrader.ClassifyPriority(rule, alert);
    bool hasCachedAi = user.AiGrader.TryGetCachedGrade(ad, rule, out _);
    bool aiReady = user.AiGrader.IsReady(user.Settings);
    bool canAffordAi = hasCachedAi || user.AiGrader.CanAfford(user.Settings, aiPriority, user.IsOwner, out string earlyAiLimit);
    bool instantUrgentAi = rule.Urgent &&
                           !isFarPickupOnly &&
                           !ad.IsAuction &&
                           aiReady &&
                           !hasCachedAi &&
                           canAffordAi &&
                           !user.Settings.AiAutoSkip &&
                           forcedAlert != "PRICE ERROR";
    AiGradeResult? aiGrade = null;

    if (!instantUrgentAi)
    {
        var (graded, aiLimitNote) = await user.AiGrader.GradeWithStatusAsync(
            ad, rule, user.Settings, feedbackExamples, aiPriority, user.IsOwner);
        aiGrade = graded;
        if (aiGrade != null)
        {
            if (!aiGrade.Match)
            {
                string typeTag = aiGrade.ItemType != "" ? $"[{aiGrade.ItemType}] " : "";
                return Skip($"AI mismatch {typeTag}{aiGrade.Reason}", "other",
                    $"Skipped (AI mismatch {typeTag}{aiGrade.Reason}): {ad.Title}");
            }

            if (aiGrade.StockPhoto && !isRetailOutlet)
            {
                ad.IsStockPhoto = true;
                if (ad.StockPhotoWarning == "")
                {
                    ad.StockPhotoWarning = "AI flagged stock/catalog photo";
                }
                if (alert == "SUPER DEAL")
                {
                    alert = (rule.Urgent && !isFarPickupOnly) ? "URGENT" : "";
                }
            }

            ad.AiVerdict = aiGrade.Verdict;
            ad.AiReason = aiGrade.Reason;
            ad.AiResale = aiGrade.Resale;
            ad.AiMaxBid = aiGrade.MaxBid;
            ad.AiPlate = aiGrade.Plate;
            ad.AiOpener = aiGrade.Opener;
            if (!string.IsNullOrWhiteSpace(aiGrade.KeyboardKey) &&
                !VariantClassifier.HasLowEndLaptopCpu(ad.Title, ad.Description))
            {
                var (kbEra, kbCue) = AiGrader.ClassifyKeyboardKeyToEra(aiGrade.KeyboardKey);
                ad.LaptopKeyboardEra = kbEra;
                ad.LaptopKeyboardCue = kbCue;
            }

            Filters.ApplyVerdictGuards(ad, rule, effectiveMax);
            // AI can only downgrade the deterministic deal grade (e.g. to Check/Good), never upgrade
            DealGrader.ApplyAiDowngrade(ad, isDefectContext);
            if (ad.DealGrade == DealGrade.Check && forcedAlert != "PRICE ERROR")
            {
                alert = "⚠️ CHECK SELLER";
            }
            else if (ad.DealGrade == DealGrade.Good && alert is "STEAL" or "BARGAIN" or "SUPER DEAL")
            {
                alert = "";
            }

            if (user.Settings.AiAutoSkip && ad.AiVerdict == "SKIP")
            {
                return Skip($"AI SKIP: {ad.AiReason}", "other", $"Skipped (AI: {ad.AiReason}): {ad.Title}");
            }

            if (Filters.ShouldSkipNegativeProfitByAi(ad, rule, forcedAlert))
            {
                string profitText = FlipTracker.FormatSignedEuro(ad.EstimatedProfit!.Value);
                return Skip($"Negative est. profit ({profitText}) + AI {ad.AiVerdict}", "other",
                    $"Skipped (negative est. profit {profitText}, AI {ad.AiVerdict}): {ad.Title}");
            }
        }
        else if (aiLimitNote != "")
        {
            ad.AiLimitNote = aiLimitNote;
        }

        // Laptop age from keyboard photo (Win11 / Copilot key => era=new): runs only for Windows laptops
        // when not already answered by the main AI call, cached per ad and capped daily.
        if (string.IsNullOrEmpty(ad.LaptopKeyboardEra) && AiGrader.IsWindowsLaptopCandidate(ad, rule))
        {
            await user.AiGrader.DetectLaptopKeyboardEraAsync(ad, rule, user.Settings, user.IsOwner);
        }
    }
    else if (AiGrader.IsWindowsLaptopCandidate(ad, rule) &&
             user.AiGrader.TryGetCachedKeyboardEra(ad, out string cachedKbEra, out string cachedKbCue))
    {
        ad.LaptopKeyboardEra = cachedKbEra;
        ad.LaptopKeyboardCue = cachedKbCue;
    }

    // Car license plate extraction (attribute -> ad text -> AI photo OCR) + official RDW Open Data lookup
    if (rule.IsCarRule || ad.CategoryId == 91)
    {
        string candidatePlate = ad.LicensePlate;
        if (!RdwLookup.IsValidDutchPlate(candidatePlate))
        {
            candidatePlate = RdwLookup.ExtractPlateFromText(ad.Title + " " + ad.Description);
        }
        if (!RdwLookup.IsValidDutchPlate(candidatePlate) && !string.IsNullOrWhiteSpace(ad.AiPlate))
        {
            candidatePlate = ad.AiPlate;
        }

        if (RdwLookup.IsValidDutchPlate(candidatePlate))
        {
            ad.LicensePlate = RdwLookup.FormatPlate(candidatePlate);
            ad.RdwInfo = await RdwLookup.LookupAsync(browserOtherClient, ad.LicensePlate, ad.Title);
            if (ad.RdwInfo != null)
            {
                if (ad.CarFuel == "" && ad.RdwInfo.Fuel != "")
                {
                    ad.CarFuel = ad.RdwInfo.Fuel;
                }
                if (ad.CarYear <= 0 && ad.RdwInfo.FirstRegistration.Length >= 4 &&
                    int.TryParse(ad.RdwInfo.FirstRegistration.Substring(0, 4), out int rdwYear))
                {
                    ad.CarYear = rdwYear;
                }

                string rdwCarSkip = Filters.CheckCarFilters(ad, rule);
                if (rdwCarSkip != "")
                {
                    return Skip($"{rdwCarSkip} (RDW)", "other", $"Skipped ({rdwCarSkip} via RDW): {ad.Title}");
                }

                string rdwFlagSkip = Filters.CheckRdwFilters(ad, rule);
                if (rdwFlagSkip != "")
                {
                    return Skip(rdwFlagSkip, "other", $"Skipped ({rdwFlagSkip}): {ad.Title}");
                }
            }
        }
    }

    string foundVia = !string.IsNullOrWhiteSpace(ad.FoundVia) ? ad.FoundVia : ad.Source;
    SearchScheduler.SafetyMissDiagnostics? safetyDiag = null;
    if (foundVia.Equals("safety", StringComparison.OrdinalIgnoreCase))
    {
        Dictionary<string, FirehoseBucket> activeCovered = BuildSharedCoveredFirehoseBuckets(blindBuckets.GetBlindFeedKeys());
        FirehoseBucket? coveringBucket = SearchScheduler.TryGetCoveringBucket(rule, activeCovered, user.Settings.FastCategoryMode, effectiveMax)
            ?? SearchScheduler.TryGetCoveringBucket(rule, BuildSharedCoveredFirehoseBuckets(null), true, effectiveMax);
        string bucketKey = coveringBucket?.FeedKey ?? (rule.SubCategory > 0 ? $"{rule.Category}/{rule.SubCategory}" : rule.Category);
        string? lowSiblingKey = coveringBucket != null && coveringBucket.IsHighBand
            ? $"{coveringBucket.L1Category}/{coveringBucket.L2SubCategory}"
            : null;
        long bucketWatermark;
        lock (watermarkLock)
        {
            bucketWatermark = newestIdPerCategory.GetValueOrDefault(bucketKey, 0);
        }
        int bucketCap = lastBucketCapByFeedKey.TryGetValue(bucketKey, out int recordedCap)
            ? recordedCap
            : (coveringBucket?.MaxRulePriceEuros ?? -1);
        DateTime? lastOvUtc = lastAnyOverflowUtcByBucket.TryGetValue(bucketKey, out DateTime anyOvUtc)
            ? anyOvUtc
            : (lastOverflowUtcByBucket.TryGetValue(bucketKey, out DateTime incOvUtc) ? incOvUtc : null);
        safetyDiag = SearchScheduler.BuildSafetyMissDiagnostics(
            ad,
            bucketKey,
            bucketWatermark,
            bucketCap,
            processedIds,
            lastOvUtc,
            fallbackLowBucketKey: lowSiblingKey);
    }

    // A feed price can predate the first matching history entry. Display that
    // confirmed reduction without re-alerting seen listings or changing sound policy.
    if (safetyDiag != null && SearchScheduler.HasObservedSafetyDrop(ad, safetyDiag, effectiveMax))
    {
        ad.OldPrice = safetyDiag.FirehoseSeenPrice!.Value;
    }
    ad.SafetyOldPostNote = Filters.FormatSafetyOldPostNotice(ad);

    bool night = Filters.IsNight(user.Settings);
    bool isWatched = user.Watchlist.Contains(ad.Id);
    AlertSendResult sendResult;
    RequestGate userTgGate = tgSendGates.GetOrAdd(user.ChatId, _ => new RequestGate());
    await userTgGate.WaitAsync(optional: false);
    try
    {
        if (user.Channels.HasTelegram && lastTgSendUtc.TryGetValue(user.ChatId, out DateTime prevSendUtc))
        {
            double remainingMs = 1000.0 - (DateTime.UtcNow - prevSendUtc).TotalMilliseconds;
            if (remainingMs > 10)
            {
                await Task.Delay((int)remainingMs);
            }
        }

        sendResult = await user.AlertRetries.DeliverAsync(ad, rule.Key, forcedAlert,
            () => user.Notifier.SendListingAlertAsync(
                ad, night, alert, isWatched, user.Settings.IsDutch, aiPending: instantUrgentAi));
    }
    finally
    {
        if (user.Channels.HasTelegram) lastTgSendUtc[user.ChatId] = DateTime.UtcNow;
        userTgGate.Release();
    }

    long sentMessageId = sendResult.TelegramMessageId;

    double delayMin = ad.PostedAtUtc != DateTime.MinValue
        ? Math.Round(Math.Max(0, (DateTime.UtcNow - ad.PostedAtUtc).TotalMinutes), 1)
        : (ad.PostedAt != DateTime.MinValue
            ? Math.Round(Math.Max(0, (DateTime.Now - ad.PostedAt).TotalMinutes), 1)
            : -1);
    // Measure alert age on genuine new listings only (price drops, bumped Dagtoppers, pushed-up old ads, and multi-day eBay auctions carry old PostedAt timestamps)
    if (delayMin >= 0 && delayMin <= 1440 && forcedAlert != "PRICE DROP" && !ad.IsBumped && !ad.IsPushedUp && !ad.IsAuction)
    {
        user.Stats.RecordAlertSpeed(ad.Source, delayMin);
        user.Stats.RecordPathSpeed(foundVia, delayMin);
    }

    string sendConfigVersion = user.SearchList.ComputeConfigVersion();
    ListingLifecycleRecord sentLifecycle = user.Lifecycle.RecordSent(ad, rule.Key, foundVia, sendConfigVersion, forcedAlert);
    user.Lifecycle.SaveIfNeeded();
    user.Attribution.RecordAlertSent(
        EventLog.HashUser(user.ChatId),
        ad.Source,
        ad.Id,
        rule.Key,
        ad.MatchedRuleKeys,
        forcedAlert,
        isRetry: false,
        configVersion: sendConfigVersion);
    user.Attribution.SaveIfNeeded();

    user.MarkSeen(ad.Id);
    user.RememberSentMessage(ad, sentMessageId);
    if (long.TryParse(sendResult.DiscordMessageId, out long discSentMsgId) && discSentMsgId > 0)
    {
        user.RememberMessageAlias(ad, discSentMsgId);
    }
    if (ad.IsAuction && ad.AuctionEndsAtUtc > DateTime.UtcNow)
    {
        ebaySource.TrackAuctionReminder(user.ChatId, ad);
    }
    user.History.MarkPriceAlerted(ad.Id, ad.Price);
    user.Digest.RecordSent(ad, alert, wasSilent: night && Telegram.ShouldSendSilently(ad, night, alert));
    user.Feed.RecordSent(ad, alert);
    EventLog.Write("sent", SearchScheduler.BuildSentEventData(
        EventLog.HashUser(user.ChatId),
        ad,
        rule,
        foundVia,
        alert,
        delayMin,
        instantUrgentAi ? "PENDING" : ad.AiVerdict,
        aiGrade?.ItemType ?? "",
        safetyDiag,
        configVersion: sendConfigVersion,
        lifecycle: sentLifecycle));
    webDashboard.BroadcastUpdate();
    user.Stats.RecordSent(rule.Key, ad.Price);
    user.IncrementListingsSent();
    string extraTags = "";
    if (ad.MatchedAlias != "") extraTags += $" [alias:{ad.MatchedAlias}]";
    if (ad.CrossCategoryAlternateRule != "") extraTags += $" [cross-cat {ad.CrossCategorySourceId}->{rule.SubCategory}]";
    BotLog.Write($"Sent ({user.Name} / {rule.Query} via {foundVia}{extraTags}): {ad.Title}");
    if (safetyDiag != null)
    {
        BotLog.Write(SearchScheduler.FormatSafetyMissLogLine(ad, rule, safetyDiag));
    }

    // Instant urgent alert: grade with AI in the background and edit sent Telegram & Discord alert(s) 2-3s later
    if (instantUrgentAi && sendResult.AnySucceeded)
    {
        AlertSendResult editTarget = sendResult;
        _ = Task.Run(async () =>
        {
            try
            {
                var (bgGrade, bgLimitNote) = await user.AiGrader.GradeWithStatusAsync(
                    ad, rule, user.Settings, feedbackExamples, aiPriority, user.IsOwner);
                string editedAlert = alert;
                if (bgGrade != null)
                {
                    if (!bgGrade.Match)
                    {
                        string typeTag = bgGrade.ItemType != "" ? $"[{bgGrade.ItemType}] " : "";
                        ad.AiVerdict = "MISMATCH";
                        ad.AiReason = $"{typeTag}{bgGrade.Reason}".Trim();
                    }
                    else
                    {
                        if (bgGrade.StockPhoto && !isRetailOutlet)
                        {
                            ad.IsStockPhoto = true;
                            if (ad.StockPhotoWarning == "")
                            {
                                ad.StockPhotoWarning = "AI flagged stock/catalog photo";
                            }
                            if (editedAlert == "SUPER DEAL")
                            {
                                editedAlert = (rule.Urgent && !isFarPickupOnly) ? "URGENT" : "";
                            }
                        }

                        ad.AiVerdict = bgGrade.Verdict;
                        ad.AiReason = bgGrade.Reason;
                        ad.AiResale = bgGrade.Resale;
                        ad.AiMaxBid = bgGrade.MaxBid;
                        ad.AiPlate = bgGrade.Plate;
                        ad.AiOpener = bgGrade.Opener;
                        if (!string.IsNullOrWhiteSpace(bgGrade.KeyboardKey) &&
                            !VariantClassifier.HasLowEndLaptopCpu(ad.Title, ad.Description))
                        {
                            var (bgKbEra, bgKbCue) = AiGrader.ClassifyKeyboardKeyToEra(bgGrade.KeyboardKey);
                            ad.LaptopKeyboardEra = bgKbEra;
                            ad.LaptopKeyboardCue = bgKbCue;
                        }

                        Filters.ApplyVerdictGuards(ad, rule, effectiveMax);
                        DealGrader.ApplyAiDowngrade(ad, isDefectContext);
                        if (ad.DealGrade == DealGrade.Check && forcedAlert != "PRICE ERROR")
                        {
                            editedAlert = "⚠️ CHECK SELLER";
                        }
                        else if (ad.DealGrade == DealGrade.Good && editedAlert is "STEAL" or "BARGAIN" or "SUPER DEAL")
                        {
                            editedAlert = "";
                        }
                    }

                    if ((rule.IsCarRule || ad.CategoryId == 91) && ad.RdwInfo == null &&
                        RdwLookup.IsValidDutchPlate(ad.AiPlate))
                    {
                        ad.LicensePlate = RdwLookup.FormatPlate(ad.AiPlate);
                        ad.RdwInfo = await RdwLookup.LookupAsync(browserOtherClient, ad.LicensePlate, ad.Title);
                        if (ad.RdwInfo != null)
                        {
                            if (ad.CarFuel == "" && ad.RdwInfo.Fuel != "")
                            {
                                ad.CarFuel = ad.RdwInfo.Fuel;
                            }
                            if (ad.CarYear <= 0 && ad.RdwInfo.FirstRegistration.Length >= 4 &&
                                int.TryParse(ad.RdwInfo.FirstRegistration.Substring(0, 4), out int bgRdwYear))
                            {
                                ad.CarYear = bgRdwYear;
                            }
                        }
                    }

                    user.RememberSentMessage(ad, sentMessageId);
                    user.Feed.UpdateSentAi(ad);
                }
                else if (bgLimitNote != "")
                {
                    ad.AiLimitNote = bgLimitNote;
                }

                await userTgGate.WaitAsync(optional: true);
                try
                {
                    if (user.Channels.HasTelegram && lastTgSendUtc.TryGetValue(user.ChatId, out DateTime prevEditUtc))
                    {
                        double remainingMs = 1000.0 - (DateTime.UtcNow - prevEditUtc).TotalMilliseconds;
                        if (remainingMs > 10)
                        {
                            await Task.Delay((int)remainingMs);
                        }
                    }

                    await user.Notifier.EditListingAlertAsync(
                        editTarget,
                        ad,
                        editedAlert,
                        user.Watchlist.Contains(ad.Id),
                        user.Settings.IsDutch);
                    if (user.Channels.HasTelegram)
                    {
                        lastTgSendUtc[user.ChatId] = DateTime.UtcNow;
                    }
                }
                finally
                {
                    userTgGate.Release();
                }

                webDashboard.BroadcastUpdate();
            }
            catch (Exception ex)
            {
                BotLog.Write($"Background AI edit failed for '{ad.Title}': {ex.Message}");
            }
        });
    }

    return true;
}

async Task HandleError(string what, Exception ex)
{
    BotLog.Write($"Error with '{what}': {ex.Message}");
    if (Interlocked.Increment(ref errorsInARow) == 5)
    {
        try
        {
            await owner.SendNotificationHtmlAsync(
                $"⚠️ 5 errors in a row. Marktplaats might be blocking me, or the internet is down.\nLast error: {WebUtility.HtmlEncode(ex.Message)}");
        }
        catch
        {
        }
    }
}

bool IsListingEligibleForRuleAlert(UserSession u, Listing ad, SearchRule rule)
{
    if (ad.IsBumped || ad.IsReserved || ad.Price <= 0)
    {
        return false;
    }

    int effMax = u.AutoPrices.GetEffectiveMaxPrice(rule);
    if (effMax <= 0 || ad.Price > effMax)
    {
        return false;
    }

    if (rule.MinPrice > 0 && ad.Price < rule.MinPrice)
    {
        return false;
    }

    if (rule.SubCategory != 0 && ad.CategoryId != 0 && ad.CategoryId != rule.SubCategory)
    {
        return false;
    }

    if (u.Blocklist.IsSellerBlocked(ad.SellerName) || Filters.IsNotForSale(ad.Title))
    {
        return false;
    }

    if (!Filters.MatchesListing(rule.Query, ad))
    {
        return false;
    }

    if (Filters.FindAccessoryWord(ad.Title, rule.Query) != "")
    {
        return false;
    }

    if (Filters.FindSkipWord(ad.Title, ad.Description, rule.SkipWords, rule.Query) != "" ||
        Filters.FindSkipWord(ad.Title, ad.Description, u.Blocklist.GetGlobalSkipWordsArray(), rule.Query) != "")
    {
        return false;
    }

    if (rule.Defect && Filters.FindFaultWord(ad) == "")
    {
        return false;
    }

    if (Filters.FindOldCpu(ad, rule.Query) != "" || Filters.CheckCarFilters(ad, rule) != "")
    {
        return false;
    }

    return true;
}

(SharedKeywordSlot? Slot, Dictionary<string, UserSession> UsersById) PickNextDueSharedSlot()
{
    Dictionary<string, UserSession> usersById = new Dictionary<string, UserSession>(StringComparer.OrdinalIgnoreCase);
    List<UserSlotInput> activeInputs = new List<UserSlotInput>();
    HashSet<string> blindKeys = blindBuckets.GetBlindFeedKeys();
    Dictionary<string, FirehoseBucket> sharedCovered = BuildSharedCoveredFirehoseBuckets(blindKeys);
    HashSet<string> recentlyOverflowedFeeds = GetRecentlyOverflowedFeedKeys();

    foreach (UserSession candidate in userManager.AllUsers)
    {
        if (candidate.GetPauseState().IsPaused || !candidate.OnboardingComplete)
        {
            continue;
        }

        List<SearchRule> rules = candidate.SearchList.GetRulesSnapshot();
        if (rules.Count == 0)
        {
            continue;
        }

        candidate.Scheduler.EnsureFirehoseBackupScheduled(
            rules,
            candidate.Settings.FastCategoryMode,
            hotSubCategoryThreshold: FirehoseBucketThreshold,
            blindFeedKeys: blindKeys,
            getEffectiveMax: r => candidate.AutoPrices.GetEffectiveMaxPrice(r),
            sharedCoveredBuckets: sharedCovered,
            recentlyOverflowedFeedKeys: recentlyOverflowedFeeds);

        usersById[candidate.ChatId] = candidate;
        activeInputs.Add(new UserSlotInput(
            UserId: candidate.ChatId,
            IsOwner: candidate.IsOwner,
            Postcode: candidate.Postcode,
            FastCategoryMode: candidate.Settings.FastCategoryMode,
            Rules: rules,
            GetEffectiveMax: r => candidate.AutoPrices.GetEffectiveMaxPrice(r)));
    }

    if (activeInputs.Count == 0)
    {
        return (null, usersById);
    }

    List<SharedKeywordSlot> sharedSlots = SearchScheduler.PlanSharedKeywordSlots(
        activeInputs,
        hotSubCategoryThreshold: FirehoseBucketThreshold,
        blindFeedKeys: blindKeys,
        sharedCoveredBuckets: sharedCovered);

    DateTime GetEarliestDueUtc(SharedKeywordSlot slot)
    {
        DateTime earliest = DateTime.MaxValue;
        foreach (SharedSlotSubscriber sub in slot.Subscribers)
        {
            if (usersById.TryGetValue(sub.UserId, out UserSession? subUser))
            {
                DateTime due = subUser.Scheduler.GetNextCheckUtc(sub.OriginalSlotKey);
                if (due < earliest)
                {
                    earliest = due;
                }
            }
        }
        return earliest;
    }

    SharedKeywordSlot? picked = slotPicker.PickNextDue(
        sharedSlots,
        GetEarliestDueUtc,
        nonOwnerReqLimiter,
        budgetUtilization: GetHourlyBudgetUtilization());
    return (picked, usersById);
}

// Bounded async alert pipeline so AI grading, thumbnail hashing, RDW lookups, Vinted country checks,
// and Telegram delivery run in parallel (3 workers). A full queue applies backpressure to polling.
Channel<(UserSession User, Listing Ad, List<string> RuleKeys, string ForcedAlert, bool MarkDropCheckedOnSkip, PendingAlert? Retry)> alertQueue =
    Channel.CreateBounded<(UserSession, Listing, List<string>, string, bool, PendingAlert?)>(new BoundedChannelOptions(256)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = false,
        SingleWriter = false
    });
ConcurrentDictionary<string, byte> inFlightAlerts = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

async ValueTask EnqueueAlert(
    UserSession user,
    Listing ad,
    List<string> ruleKeys,
    string forcedAlert = "",
    bool markDropCheckedOnSkip = false,
    double oldPrice = 0,
    PendingAlert? retry = null)
{
    if (ruleKeys.Count == 0)
    {
        return;
    }

    string flightKey = $"{user.ChatId}|{ad.Id}";
    if (forcedAlert != "PRICE DROP" && user.HasSeen(ad.Id))
    {
        return;
    }

    if (!inFlightAlerts.TryAdd(flightKey, 0))
    {
        return;
    }

    try
    {
        Listing cloned = ad.Clone();
        if (oldPrice > 0)
        {
            cloned.OldPrice = oldPrice;
        }
        await alertQueue.Writer.WriteAsync((user, cloned, ruleKeys, forcedAlert, markDropCheckedOnSkip, retry));
    }
    catch
    {
        inFlightAlerts.TryRemove(flightKey, out _);
    }
}

async Task RunDeliveryRetriesAsync()
{
    while (true)
    {
        await Task.Delay(TimeSpan.FromSeconds(1));
        try
        {
            foreach (var u in userManager.AllUsers)
            {
                var due = u.AlertRetries.Due(DateTime.UtcNow);
                if (due.Count == 0 || u.GetPauseState().IsPaused || !u.OnboardingComplete) continue;
                foreach (var retry in due)
                {
                    if ((retry.ForcedAlert != "PRICE DROP" && u.HasSeen(retry.Ad.Id)) ||
                        !u.SearchList.TryGetRule(retry.RuleKey, out _))
                    {
                        u.AlertRetries.Complete(retry.Ad.Id, retry);
                        continue;
                    }
                    if (!u.HasRuleWarmupNeeded(retry.RuleKey))
                        await EnqueueAlert(u, retry.Ad, [retry.RuleKey], retry.ForcedAlert,
                            markDropCheckedOnSkip: retry.ForcedAlert == "PRICE DROP", retry: retry);
                }
            }
        }
        catch (Exception ex)
        {
            BotLog.Write($"Delivery retry loop error: {ex.Message}");
        }
    }
}

async Task RunAlertWorkerAsync(int workerId)
{
    await foreach (var item in alertQueue.Reader.ReadAllAsync())
    {
        string flightKey = $"{item.User.ChatId}|{item.Ad.Id}";
        try
        {
            if (item.Retry is { } retry && (!item.User.AlertRetries.IsCurrent(retry) ||
                retry.ExpiresUtc <= DateTime.UtcNow || item.User.GetPauseState().IsPaused ||
                !item.User.OnboardingComplete || item.User.HasRuleWarmupNeeded(retry.RuleKey) ||
                !userManager.AllUsers.Contains(item.User)))
                continue;

            List<SearchRule> userRulesSnap = item.User.SearchList.GetRulesSnapshot();
            string workerConfigVersion = SearchList.ComputeConfigVersion(userRulesSnap);
            string discoveryRoute = !string.IsNullOrWhiteSpace(item.Ad.FoundVia) ? item.Ad.FoundVia : item.Ad.Source;

            // Multi-rule matching: expand across all matching rules in the user's search list
            // (ordered most-specific & accepting-price first, e.g. "macbook air m1; 450" before "macbook air; 250"),
            // and send the ad if ANY matching rule accepts it without polluting the skip feed.
            List<string> candidateKeys = item.Retry != null ? item.RuleKeys : SearchScheduler.OrderCandidateRulesForListing(
                item.Ad,
                userRulesSnap,
                item.RuleKeys,
                r => item.User.AutoPrices.GetEffectiveMaxPrice(r),
                isRuleExcluded: key => item.User.HasRuleWarmupNeeded(key));

            if (item.Retry == null && candidateKeys.Count > 0)
            {
                string seedKey = item.RuleKeys.Count > 0 ? item.RuleKeys[0] : candidateKeys[0];
                item.User.Lifecycle.RecordDiscovery(item.Ad, seedKey, discoveryRoute, workerConfigVersion, candidateKeys);
                item.User.Attribution.RecordDiscovery(
                    EventLog.HashUser(item.User.ChatId),
                    item.Ad.Source,
                    item.Ad.Id,
                    seedKey,
                    candidateKeys,
                    workerConfigVersion);
                if (item.User.IsOwner)
                {
                    DecisionSnapshotStore.Record(DecisionSnapshot.FromListing(item.Ad, discoveryRoute, workerConfigVersion, seedKey));
                }
            }

            List<(string SearchKey, string Query, string Reason, string Category, string? LogLine, double Typical, double Saving, string MatchedVia)> deferredSkips = new();
            bool anySent = false;
            Listing sharedAd = item.Ad;

            foreach (string ruleKey in candidateKeys)
            {
                Listing attemptAd = sharedAd.Clone();
                attemptAd.MatchedRuleKeys = new List<string>(candidateKeys);
                bool sent = await TrySend(item.User, attemptAd, ruleKey, item.ForcedAlert, deferredSkips);

                // Carry forward fetched detail-page & photo-hash state so subsequent overlapping rules never re-fetch
                if (attemptAd.PageDetailsLoaded && !sharedAd.PageDetailsLoaded)
                {
                    sharedAd.PageDetailsLoaded = true;
                    sharedAd.IsNotFound = attemptAd.IsNotFound;
                    sharedAd.IsReserved = attemptAd.IsReserved;
                    sharedAd.Description = attemptAd.Description;
                    sharedAd.Price = attemptAd.Price;
                    sharedAd.PriceText = attemptAd.PriceText;
                    sharedAd.BidCount = attemptAd.BidCount;
                    sharedAd.HighestBid = attemptAd.HighestBid;
                    sharedAd.Views = attemptAd.Views;
                    sharedAd.Saves = attemptAd.Saves;
                    sharedAd.SellerYears = attemptAd.SellerYears;
                    sharedAd.SellerRating = attemptAd.SellerRating;
                    sharedAd.SellerReviewCount = attemptAd.SellerReviewCount;
                    sharedAd.SellerVerified = attemptAd.SellerVerified;
                    sharedAd.SellerVerificationKnown = attemptAd.SellerVerificationKnown;
                    sharedAd.SellerType = attemptAd.SellerType;
                    if (attemptAd.PostedAtUtc != DateTime.MinValue)
                    {
                        sharedAd.PostedAtUtc = attemptAd.PostedAtUtc;
                        sharedAd.PostedAt = attemptAd.PostedAt;
                    }
                }
                if (attemptAd.PhotoHash != "" && sharedAd.PhotoHash == "")
                {
                    sharedAd.PhotoHash = attemptAd.PhotoHash;
                }

                if (sent)
                {
                    anySent = true;
                    break;
                }

                if (item.MarkDropCheckedOnSkip)
                {
                    item.User.History.MarkPriceDropChecked(item.Ad.Id, ruleKey);
                }

                // Short-circuit immediately if the listing itself is gone/reserved on Marktplaats
                if (sharedAd.IsNotFound || sharedAd.IsReserved)
                {
                    break;
                }
            }

            // Delivery exceptions bypass this point. A retry rejected by the
            // current rules is terminal, even when the rules changed while queued.
            if (item.Retry != null) item.User.AlertRetries.Complete(sharedAd.Id, item.Retry);

            // Only emit ONE deduped skip entry when ALL matching candidate rules rejected the listing
            if (!anySent && deferredSkips.Count > 0)
            {
                var primary = deferredSkips[0];
                if (!string.IsNullOrEmpty(primary.LogLine))
                {
                    BotLog.Write(primary.LogLine);
                }
                item.User.Lifecycle.RecordSkip(sharedAd, primary.SearchKey, discoveryRoute, primary.Reason, workerConfigVersion);
                item.User.Lifecycle.SaveIfNeeded();
                item.User.Digest.RecordFilteredOut();
                item.User.Stats.RecordFiltered(primary.SearchKey);
                item.User.Feed.RecordSkipped(sharedAd, primary.Query, primary.Reason, primary.Category);
                EventLog.Write("skipped", new
                {
                    user = EventLog.HashUser(item.User.ChatId),
                    id = sharedAd.Id,
                    source = sharedAd.Source,
                    route = discoveryRoute,
                    search = primary.Query,
                    searchKey = primary.SearchKey,
                    configVersion = workerConfigVersion,
                    title = sharedAd.Title,
                    price = sharedAd.Price,
                    priceType = sharedAd.PriceType,
                    category = sharedAd.CategoryId,
                    typical = primary.Typical,
                    saving = primary.Saving,
                    matchedVia = primary.MatchedVia,
                    matchedAlias = sharedAd.MatchedAlias,
                    reason = primary.Reason
                });
            }
        }
        catch (AlertDeliveryFailedException ex)
        {
            // Do not immediately resend via an overlapping rule or mark a price drop as checked.
            BotLog.Write(ex.Message);
        }
        catch (Exception ex)
        {
            BotLog.Write($"Alert worker #{workerId} error for '{item.Ad.Title}': {ex.Message}");
        }
        finally
        {
            inFlightAlerts.TryRemove(flightKey, out _);
        }
    }
}

// Category Firehose with L2 hot-subcategory promotion:
// Any L2 subcategory with >=2 searches (e.g. 322/353 GPUs, 322/343 CPUs) gets its own direct L2 feed.
async Task<bool> CheckCategoryFirehose()
{
    List<UserSession> firehoseUsers = userManager.AllUsers
        .Where(u => !u.GetPauseState().IsPaused && u.OnboardingComplete && u.Settings.FastCategoryMode)
        .ToList();

    List<(UserSession User, List<SearchRule> Rules)> userRules = firehoseUsers
        .Select(u => (u, u.SearchList.GetRulesSnapshot()))
        .ToList();

    List<FirehoseBucket> buckets = SearchScheduler.PlanFirehoseBuckets(
        userRules.SelectMany(x => x.Rules.Select(r => (r, x.User.AutoPrices.GetEffectiveMaxPrice(r)))),
        hotSubCategoryThreshold: FirehoseBucketThreshold);

    HashSet<string> hotFeedKeys = new HashSet<string>(
        buckets.Where(b => b.IsHotSubCategory).Select(b => b.FeedKey),
        StringComparer.OrdinalIgnoreCase);

    bool isNight = Filters.IsNight(owner.Settings);
    double hourlyBudgetUtilization = GetHourlyBudgetUtilization();

    // Pre-match rules per bucket so we can prioritize working hardware feeds ahead of repair/defect-only
    // or slow-only feeds (which run on leftover budget and defer at >=85% hourly budget usage).
    var preparedBuckets = new List<(
        FirehoseBucket Bucket,
        List<(UserSession User, List<SearchRule> Rules)> CatUsers,
        bool HasUrgentRule,
        bool AllSlow,
        int PriorityTier)>();

    foreach (FirehoseBucket bucket in buckets)
    {
        List<(UserSession User, List<SearchRule> Rules)> catUsersForBucket = new List<(UserSession, List<SearchRule>)>();
        bool bucketHasUrgent = false;
        bool bucketAllSlow = true;
        foreach (var (u, rules) in userRules)
        {
            List<SearchRule> matching = rules
                .Where(r => bucket.MatchesRule(r, hotFeedKeys, u.AutoPrices.GetEffectiveMaxPrice(r)))
                .ToList();
            if (matching.Count > 0)
            {
                if (matching.Any(r => r.Urgent)) bucketHasUrgent = true;
                if (matching.Any(r => !r.Slow || r.Urgent)) bucketAllSlow = false;
                catUsersForBucket.Add((u, matching));
            }
        }
        if (catUsersForBucket.Count == 0)
        {
            continue;
        }

        int priorityTier = SearchScheduler.GetBucketPriorityTier(catUsersForBucket.SelectMany(x => x.Rules));
        preparedBuckets.Add((bucket, catUsersForBucket, bucketHasUrgent, bucketAllSlow, priorityTier));
    }

    HashSet<string> blindFeedKeys = blindBuckets.GetBlindFeedKeys();
    HashSet<string> healthyFeedKeys = new HashSet<string>(
        preparedBuckets
            .Select(p => p.Bucket.FeedKey)
            .Where(k => !blindFeedKeys.Contains(k)),
        StringComparer.OrdinalIgnoreCase);

    const int MaxSlowBucketDeferMinutes = 15;
    DateTime nowUtc = DateTime.UtcNow;
    bool IsBucketStarved(string feedKey, int priorityTier)
    {
        if (priorityTier < 2) return false;
        DateTime due = nextCategoryCheckUtc.GetValueOrDefault(feedKey, DateTime.MinValue);
        return due != DateTime.MinValue && (nowUtc - due) >= TimeSpan.FromMinutes(MaxSlowBucketDeferMinutes);
    }

    // Order: working urgent (0) -> starved slow/repair bucket >=15m overdue (1) -> working normal (2) -> repair/slow (3),
    // then most-overdue first. Keeps urgent feeds strictly first while preventing normal feeds from starving slow ones.
    var orderedBuckets = preparedBuckets
        .OrderBy(b => b.PriorityTier == 0 ? 0 : (IsBucketStarved(b.Bucket.FeedKey, b.PriorityTier) ? 1 : b.PriorityTier + 1))
        .ThenBy(b => nextCategoryCheckUtc.GetValueOrDefault(b.Bucket.FeedKey, DateTime.MinValue))
        .ThenByDescending(b => b.Bucket.IsHotSubCategory)
        .ToList();

    foreach (var (bucket, catUsers, hasUrgentRule, allSlow, priorityTier) in orderedBuckets)
    {
        if (DateTime.Now < limiter.PausedUntil)
        {
            return false;
        }

        string feedKey = bucket.FeedKey;
        nowUtc = DateTime.UtcNow;
        DateTime nextDueUtc = nextCategoryCheckUtc.GetValueOrDefault(feedKey, DateTime.MinValue);
        if (nowUtc < nextDueUtc)
        {
            continue;
        }

        // Leave repair/defect-only & slow-only category feeds for leftover budget when hourly usage is tight (>=85%),
        // except never-polled feeds (so hot-added buckets warm up once) and feeds starved >=15 min past due.
        bool neverPolled = nextDueUtc == DateTime.MinValue;
        bool severelyOverdue = !neverPolled &&
                               (nowUtc - nextDueUtc) >= TimeSpan.FromMinutes(MaxSlowBucketDeferMinutes);
        if (priorityTier >= 2 &&
            hourlyBudgetUtilization >= OwnerPrioritySlotPicker.TightBudgetRepairDeferThreshold &&
            !neverPolled &&
            !severelyOverdue)
        {
            continue;
        }

        bool quiet;
        long newest;
        lock (watermarkLock)
        {
            quiet = (!newestIdPerCategory.TryGetValue(feedKey, out newest) || newest <= 0) &&
                    !processedIds.HasScopeHistory($"cat:{feedKey}");
        }
        int normalNewInCat = 0;
        int normalTotalInCat = 0;
        int totalAdsInCat = 0;
        bool catchUpOverflowed = false;
        bool catchUpIncomplete = false;

        int? lowApiCap = null;
        if (bucket.IsHighBand)
        {
            string lowKey = $"{bucket.L1Category}/{bucket.L2SubCategory}";
            var low = preparedBuckets.FirstOrDefault(p => p.Bucket.FeedKey.Equals(lowKey, StringComparison.OrdinalIgnoreCase));
            if (low.Bucket != null)
                lowApiCap = SearchScheduler.ComputeApiMaxPriceEuros(
                    low.CatUsers.SelectMany(cu => cu.Rules.Select(r => (r, cu.User.AutoPrices.GetEffectiveMaxPrice(r)))));
        }
        int bucketMinEuros = SearchScheduler.GetEffectiveBucketMinPriceEuros(bucket, healthyFeedKeys, lowApiCap);
        int bucketMaxEuros = bucket.IsHighBand
            ? bucket.MaxRulePriceEuros
            : SearchScheduler.ComputeApiMaxPriceEuros(
                catUsers.SelectMany(cu => cu.Rules.Select(r => (r, cu.User.AutoPrices.GetEffectiveMaxPrice(r)))));
        lastBucketCapByFeedKey[feedKey] = bucketMaxEuros;
        bool bucketIsPriceCapped = bucketMaxEuros >= 0;

        // When polling the low price band, also match sibling #hi rules on ads strictly below bucket.MaxRulePriceEuros
        // so deep steals (e.g. a €250 gaming PC or €500 RTX 4080) aren't missed by the #hi bucket's min_price floor.
        // Does NOT affect tier, wait, API cap, warm-up consumption, or overflow/blind handling of the low bucket.
        List<(UserSession User, List<(SearchRule Rule, bool IsExtraHigh)> Rules)> matchUsers = catUsers
            .Select(cu => (cu.User, cu.Rules.Select(r => (r, false)).ToList()))
            .ToList();
        if (!bucket.IsHighBand && bucket.MaxRulePriceEuros < int.MaxValue)
        {
            string hiSiblingKey = feedKey + FirehoseBucket.HighBandSuffix;
            var hiSibling = preparedBuckets.FirstOrDefault(p => p.Bucket.FeedKey.Equals(hiSiblingKey, StringComparison.OrdinalIgnoreCase));
            if (hiSibling.Bucket != null)
            {
                Dictionary<string, List<(SearchRule Rule, bool IsExtraHigh)>> byUser = matchUsers
                    .ToDictionary(x => x.User.ChatId, x => x.Rules, StringComparer.OrdinalIgnoreCase);
                foreach (var (hiUser, hiRules) in hiSibling.CatUsers)
                {
                    if (!byUser.TryGetValue(hiUser.ChatId, out var list))
                    {
                        list = new List<(SearchRule, bool)>();
                        byUser[hiUser.ChatId] = list;
                        matchUsers.Add((hiUser, list));
                    }
                    foreach (SearchRule hr in hiRules)
                    {
                        list.Add((hr, true));
                    }
                }
            }
        }

        try
        {
            string baseUrl =
                $"https://www.marktplaats.nl/lrp/api/search?l1CategoryId={bucket.L1Category}&l2CategoryIds={bucket.L2SubCategory}&limit=30&sortBy=SORT_INDEX&sortOrder=DECREASING&postcode={Uri.EscapeDataString(owner.Postcode)}" +
                SearchScheduler.BuildPriceRangeQueryParam(bucketMaxEuros, bucketMinEuros);

            List<Listing> allFetchedAds = new List<Listing>();
            HashSet<string> seenRawIdsThisRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Snapshot rules currently in their 1-shot silent warm-up pass (newly added/edited in searches.txt)
            // so existing ads in the feed populate processedIds & History without firing old alerts, while unchanged rules still alert.
            Dictionary<string, HashSet<string>> warmupRulesByUser = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (u, catRules) in catUsers)
            {
                HashSet<string>? wu = null;
                foreach (SearchRule rule in catRules)
                {
                    if (u.HasRuleWarmupNeeded(rule.Key))
                    {
                        wu ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        wu.Add(rule.Key);
                    }
                }
                if (wu != null)
                {
                    warmupRulesByUser[u.ChatId] = wu;
                }
            }

            // Single shared per-ad processor used by page 1 AND catch-up pages (offset 30 / 60); watermark is only updated after ALL pages finish.
            async Task ProcessFirehoseNormalAdAsync(Listing ad, int pageNumber, bool isOld)
            {
                string viaPath = pageNumber == 1 ? "feed" : "catch-up";
                foreach (var (u, userEvalRules) in matchUsers)
                {
                    List<string>? matchedKeys = null;
                    List<string>? dropKeys = null;
                    double dropOldPrice = 0;
                    bool alreadySeen = isOld || u.HasSeen(ad.Id);
                    warmupRulesByUser.TryGetValue(u.ChatId, out HashSet<string>? userWarmupSet);

                    foreach (var (rule, isExtraHigh) in userEvalRules)
                    {
                        if (isExtraHigh && ad.Price >= bucket.MaxRulePriceEuros)
                        {
                            continue;
                        }

                        if (rule.SubCategory != 0 && ad.CategoryId != 0 && ad.CategoryId != rule.SubCategory)
                        {
                            continue;
                        }

                        bool matchesRule = Filters.MatchesSearch(rule.Query, ad) ||
                                           ((rule.Defect || !Filters.QueryHasFaultWords(rule.Query)) &&
                                            Filters.MatchesListing(rule.Query, ad));
                        if (!matchesRule)
                        {
                            continue;
                        }

                        bool ruleWarmingUp = isExtraHigh
                            ? u.HasRuleWarmupNeeded(rule.Key)
                            : (userWarmupSet != null && userWarmupSet.Contains(rule.Key));

                        // Only mark History entries uncapped when no PriceCents cap was applied (DailyUncappedSurvey supplies uncapped medians)
                        double oldPrice = u.History.Remember(ad, rule.Key, uncapped: !bucketIsPriceCapped);
                        if (ruleWarmingUp)
                        {
                            continue;
                        }
                        if (oldPrice > 0 && ad.Price > 0 && ad.Price <= oldPrice * 0.90)
                        {
                            dropOldPrice = Math.Max(dropOldPrice, oldPrice);
                            dropKeys ??= new List<string>();
                            dropKeys.Add(rule.Key);
                            continue;
                        }

                        if (alreadySeen)
                        {
                            continue;
                        }

                        u.Stats.RecordNew(rule.Key);
                        matchedKeys ??= new List<string>();
                        matchedKeys.Add(rule.Key);
                    }

                    // Cross-category recovery (#27): if a listing clearly belongs to a related subcategory
                    // (e.g. a laptop bundle posted in 322/328 or a Ryzen CPU posted in 322/353), evaluate
                    // matching rules in that related subcategory while preserving the original ad.CategoryId.
                    if (!alreadySeen && matchedKeys == null && dropKeys == null &&
                        ad.CategoryId > 0 && Filters.DetectClearProductSubCategory(ad, out _) is int targetSub &&
                        targetSub > 0 && targetSub != ad.CategoryId &&
                        Filters.GetRelatedSubCategories(ad.CategoryId).Contains(targetSub))
                    {
                        foreach (SearchRule altRule in u.SearchList.GetRulesSnapshot())
                        {
                            if (altRule.SubCategory != targetSub || u.HasRuleWarmupNeeded(altRule.Key))
                            {
                                continue;
                            }
                            if (!Filters.MatchesListing(altRule.Query, ad) && !Filters.MatchesSearch(altRule.Query, ad))
                            {
                                continue;
                            }
                            matchedKeys ??= new List<string>();
                            matchedKeys.Add(altRule.Key);
                        }
                    }

                    if (dropKeys != null || matchedKeys != null)
                    {
                        Listing adForUser = ad.Clone();
                        adForUser.FoundVia = viaPath;
                        // Firehose requests use owner.Postcode; clear owner-relative distance for other users with a different postcode
                        if (!string.Equals(u.Postcode, owner.Postcode, StringComparison.OrdinalIgnoreCase))
                        {
                            adForUser.DistanceKm = -1;
                        }

                        if (dropKeys != null)
                        {
                            await EnqueueAlert(u, adForUser, dropKeys, "PRICE DROP", markDropCheckedOnSkip: true, oldPrice: dropOldPrice);
                        }
                        else if (matchedKeys != null)
                        {
                            await EnqueueAlert(u, adForUser, matchedKeys);
                        }
                    }
                }
            }

            FirehoseCatchUpSummary catchUp = await SearchScheduler.RunFirehoseWithCatchUpAsync(
                fetchPageAsync: offset =>
                {
                    string pageUrl = offset > 0 ? $"{baseUrl}&offset={offset}" : baseUrl;
                    string pageCacheKey = $"cat|{feedKey}|{owner.Postcode}|min:{bucketMinEuros}|max:{bucketMaxEuros}|off:{offset}";
                    return FetchListingsWithStatus(pageUrl, pageCacheKey, bypassCache: true, requestKind: "firehose");
                },
                currentWatermark: newest,
                onNormalAdAsync: ProcessFirehoseNormalAdAsync,
                onRawPageFetched: (pageAds, pageNum) =>
                {
                    if (pageNum == 1)
                    {
                        // Self-check: warn on Telegram if >50% of ads come from another category (API parameter drift)
                        parserHealth.CheckSubcategoryMatch(feedKey, bucket.L2SubCategory, pageAds);
                    }
                    foreach (Listing rawAd in pageAds)
                    {
                        if (string.IsNullOrEmpty(rawAd.Id) || seenRawIdsThisRun.Add(rawAd.Id))
                        {
                            allFetchedAds.Add(rawAd);
                        }
                    }
                },
                pageSize: 30,
                maxExtraPages: 2,
                processedIds: processedIds,
                scopeKey: $"cat:{feedKey}");

            processedIds.SaveIfNeeded();

            if (catchUp.PagesFetched == 0 && catchUp.AbortedDueToPause)
            {
                return false;
            }

            totalAdsInCat = catchUp.Page1TotalAds;
            normalTotalInCat = catchUp.Page1NormalTotal;
            normalNewInCat = catchUp.Page1NormalNew;
            catchUpOverflowed = catchUp.Page1Overflowed;
            catchUpIncomplete = catchUp.CatchUpIncomplete;

            foreach (FirehosePageOutcome pageOutcome in catchUp.Pages)
            {
                if (pageOutcome.PageNumber >= 2)
                {
                    BotLog.Write($"Category {feedKey} catch-up page {pageOutcome.PageNumber}: {pageOutcome.NormalNew} new ads");
                }
            }

            // Orphan #hi bucket safeguard: if a subcategory has a #hi bucket with no low bucket (and low isn't blind),
            // run one focused under-floor page (0..MinRulePriceEuros) so cheap steals cannot be pushed off page 1
            // by higher-priced listings in the main sweep.
            if (!catchUp.AbortedDueToPause &&
                DateTime.Now >= limiter.PausedUntil &&
                SearchScheduler.ShouldPollUnderFloorPass(bucket, healthyFeedKeys, blindFeedKeys))
            {
                string underFloorUrl =
                    $"https://www.marktplaats.nl/lrp/api/search?l1CategoryId={bucket.L1Category}&l2CategoryIds={bucket.L2SubCategory}&limit=30&sortBy=SORT_INDEX&sortOrder=DECREASING&postcode={Uri.EscapeDataString(owner.Postcode)}" +
                    SearchScheduler.BuildPriceRangeQueryParam(bucket.MinRulePriceEuros, 0);
                string underFloorCacheKey = $"cat|{feedKey}|{owner.Postcode}|underfloor:{bucket.MinRulePriceEuros}";
                var (underFloorAds, underFloorPaused) = await FetchListingsWithStatus(
                    underFloorUrl,
                    underFloorCacheKey,
                    bypassCache: true,
                    requestKind: "firehose");
                if (!underFloorPaused && underFloorAds.Count > 0)
                {
                    string scopeKey = $"cat:{feedKey}";
                    DateTime underFloorUtc = DateTime.UtcNow;
                    int underFloorNew = 0;
                    foreach (Listing ufAd in underFloorAds)
                    {
                        if (ufAd.IsBumped)
                        {
                            continue;
                        }
                        if (!string.IsNullOrEmpty(ufAd.Id) && !seenRawIdsThisRun.Add(ufAd.Id))
                        {
                            continue;
                        }
                        allFetchedAds.Add(ufAd);
                        bool alreadyHandled = !string.IsNullOrEmpty(ufAd.Id) &&
                                              processedIds.Contains(scopeKey, ufAd.Id, underFloorUtc);
                        bool ufOld = quiet || alreadyHandled;
                        if (!string.IsNullOrEmpty(ufAd.Id))
                        {
                            processedIds.MarkProcessed(scopeKey, ufAd.Id, underFloorUtc, ufAd.Price, ufOld);
                        }
                        if (!ufOld)
                        {
                            underFloorNew++;
                        }
                        await ProcessFirehoseNormalAdAsync(ufAd, 1, ufOld);
                    }
                    processedIds.SaveIfNeeded();
                    if (underFloorNew > 0)
                    {
                        BotLog.Write($"Category {feedKey} under-floor pass (<=€{bucket.MinRulePriceEuros}): {underFloorNew} new ads");
                    }
                }
            }

            // Detect listings disappearing within 60 min ("probably sold") across active firehose users.
            // Passing allFetchedAds (including catch-up pages) ensures ads pushed onto page 2 are not falsely marked sold.
            foreach (var (u, catRules) in catUsers)
            {
                Dictionary<string, SearchRule> catRuleMap = catRules
                    .GroupBy(r => r.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                u.SoldTracker.ObserveBatch(
                    $"cat:{feedKey}",
                    allFetchedAds,
                    resolveSearchKey: item => catRules.FirstOrDefault(r =>
                        (r.SubCategory == 0 || item.CategoryId == 0 || item.CategoryId == r.SubCategory) &&
                        (Filters.MatchesSearch(r.Query, item) || Filters.MatchesListing(r.Query, item)))?.Key ?? "",
                    wasAlertedCheck: id => u.HasSeen(id),
                    uncapped: !bucketIsPriceCapped,
                    isEligibleForAlert: (item, matchedRuleKey) =>
                        catRuleMap.TryGetValue(matchedRuleKey, out SearchRule? matchedRule) &&
                        IsListingEligibleForRuleAlert(u, item, matchedRule));
            }

            // Update watermark ONLY after all pages (page 1 + any catch-up pages) have completed
            if (!catchUp.AbortedDueToPause && catchUp.NewWatermark > 0)
            {
                lock (watermarkLock)
                {
                    newestIdPerCategory[feedKey] = catchUp.NewWatermark;
                }
                SaveWatermarks();
            }

            // Consume 1-shot silent warm-up flags for edited/new rules in this bucket now that the feed pass succeeded
            if (!catchUp.AbortedDueToPause && warmupRulesByUser.Count > 0)
            {
                int warmedCount = 0;
                foreach (var (u, _) in catUsers)
                {
                    if (warmupRulesByUser.TryGetValue(u.ChatId, out HashSet<string>? wu))
                    {
                        foreach (string wk in wu)
                        {
                            if (u.ConsumeRuleWarmupNeeded(wk)) warmedCount++;
                        }
                    }
                }
                if (warmedCount > 0)
                {
                    BotLog.WriteConsoleOnly($"Silent warm-up finished for {warmedCount} edited/new rule(s) in category {feedKey}.");
                }
            }

            foreach (var (u, _) in catUsers)
            {
                u.History.SaveIfNeeded();
                u.Stats.SaveIfNeeded();
            }
        }
        catch (Exception ex)
        {
            await HandleError($"category {feedKey}", ex);
        }

        // Blind-bucket auto-detection: if a subcategory feed returns <3 normal (non-DAGTOPPER) ads 3x in a row
        // (e.g. Monitors 322/336 returning 30/30 DAGTOPPERs), mark it blind, stop wasting firehose calls on it
        // (probe once every 6h), and immediately wake up its searches onto the normal keyword schedule.
        bool isBlindBucket = blindBuckets.RecordBatch(
            feedKey,
            normalTotalInCat,
            totalAdsInCat,
            out bool newlyMarkedBlind,
            out bool recoveredFromBlind);
        if (newlyMarkedBlind)
        {
            owner.Stats.RecordCategoryBlind(feedKey);
            EventLog.Write("feed_health", new
            {
                feed = feedKey,
                kind = "blind",
                normal = normalTotalInCat,
                total = totalAdsInCat
            });
            BotLog.Write($"Category {feedKey} marked BLIND ({normalTotalInCat}/{totalAdsInCat} normal ads, {BlindBucketTracker.BlindThreshold}x in a row — filled with DAGTOPPERs): switching its searches back to normal keyword polling.");
            foreach (var (u, catRules) in catUsers)
            {
                u.Scheduler.WakeUpSearches(catRules.Select(r => r.Key));
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await owner.SendNotificationHtmlAsync(
                        $"🙈 <b>Blind category bucket ({WebUtility.HtmlEncode(feedKey)}):</b> only {normalTotalInCat}/{totalAdsInCat} normal ads ({BlindBucketTracker.BlindThreshold}× in a row — filled with DAGTOPPERs). Switched its searches back to normal keyword polling automatically.",
                        silent: true);
                }
                catch (Exception ex)
                {
                    BotLog.Write($"Blind-bucket notification failed ({feedKey}): {ex.Message}");
                }
            });
        }
        else if (recoveredFromBlind)
        {
            BotLog.Write($"Category {feedKey} recovered from blind state ({normalTotalInCat}/{totalAdsInCat} normal ads) — resuming firehose.");
        }

        if (isBlindBucket)
        {
            categoryWaitSeconds[feedKey] = 21600;
            nextCategoryCheckUtc[feedKey] = DateTime.UtcNow.AddHours(6);
            return true; // Counted as 1 polled firehose bucket
        }

        // Smart per-category timing (limit=30, normal non-DAGTOPPER ads):
        // - Urgent buckets: active ~45-60s, gentle quiet backoff 60 -> 80 -> 100 -> 120s, ~2m night
        // - Normal buckets: ~60s active, up to 3m quiet, 5m night
        // - Slow buckets: 3-5m day, 8m night
        // - Overflow speedup when all normal (non-DAGTOPPER) ads are newer than watermark
        double prevWait = categoryWaitSeconds.GetValueOrDefault(feedKey, 0);
        double waitSec = SearchScheduler.ComputeFirehoseWaitSeconds(
            bucket,
            hasUrgentRule,
            isNight,
            quiet,
            normalNewInCat,
            normalTotalInCat,
            prevWait,
            out bool overflowed,
            allSlow: allSlow,
            overflowOverride: catchUpOverflowed);
        if (overflowed || catchUpOverflowed)
        {
            lastAnyOverflowUtcByBucket[feedKey] = DateTime.UtcNow;
            owner.Stats.RecordCategoryOverflow(feedKey);
            EventLog.Write("feed_health", new
            {
                feed = feedKey,
                kind = "overflow",
                normalNew = normalNewInCat,
                normalTotal = normalTotalInCat,
                catchUpIncomplete
            });

            // Only tighten safety re-checks to 15-20 min if catch-up STILL could not reach old ads (or was cut off by a pause)
            if (catchUpIncomplete)
            {
                lastOverflowUtcByBucket[feedKey] = DateTime.UtcNow;
                foreach (var (u, catRules) in catUsers)
                {
                    u.Scheduler.AccelerateFirehoseBackup(catRules.Where(r => !(r.Slow && !r.Urgent)).Select(r => r.Key));
                }
                BotLog.Write($"Category {feedKey} overflowed ({normalNewInCat}/{normalTotalInCat} normal ads new) and catch-up did not reach watermark — tightening safety re-checks to 15-20m and checking sooner ({waitSec:0}s).");
            }
            else
            {
                BotLog.Write($"Category {feedKey} overflowed ({normalNewInCat}/{normalTotalInCat} normal ads new) — caught up via catch-up page, checking sooner ({waitSec:0}s).");
            }
        }

        categoryWaitSeconds[feedKey] = waitSec;
        nextCategoryCheckUtc[feedKey] = DateTime.UtcNow.AddSeconds(SearchScheduler.ApplyJitter(waitSec));
        return true; // Polled 1 due firehose bucket; caller runs up to 2 per keyword slot
    }

    return false;
}

// Uncapped market price survey for auto-pricing: runs daily while a search has <15 uncapped samples,
// then keeps refreshing weekly regardless of sample count so market medians stay fresh and never drift downward.
// Prioritizes searches with the fewest uncapped samples (and stalest timestamps) so restarts never starve rules near the bottom.
async Task CheckDailyUncappedSurvey()
{
    if (DateTime.UtcNow - lastUncappedSurveyUtc < TimeSpan.FromMinutes(20) || DateTime.Now < limiter.PausedUntil)
    {
        return;
    }

    DateTime nowUtc = DateTime.UtcNow;
    DateTime nowLocal = DateTime.Now;
    (UserSession User, SearchRule Rule, bool NeedsBootstrap, int Samples, DateTime EffectiveLastUtc)? bestCandidate = null;

    foreach (UserSession u in userManager.AllUsers)
    {
        if (u.GetPauseState().IsPaused || !u.OnboardingComplete)
        {
            continue;
        }

        foreach (SearchRule rule in u.SearchList.GetRulesSnapshot())
        {
            if (rule.Locked || rule.MaxPrice <= 0)
            {
                continue;
            }

            u.History.GetUncappedSurveyStats(rule.Key, rule.SubCategory, out int existingSamples, out DateTime newestUncappedSeen);
            bool needsBootstrap = existingSamples < 15;
            TimeSpan cadence = needsBootstrap ? TimeSpan.FromHours(24) : TimeSpan.FromDays(7);
            string surveyKey = $"{u.ChatId}|{rule.Key}";
            DateTime prevSurveyUtc = lastSurveyPerRuleUtc.GetValueOrDefault(surveyKey, DateTime.MinValue);

            if (prevSurveyUtc != DateTime.MinValue && nowUtc - prevSurveyUtc < cadence)
            {
                continue;
            }

            if (!needsBootstrap && newestUncappedSeen != DateTime.MinValue && nowLocal - newestUncappedSeen < cadence)
            {
                continue;
            }

            DateTime newestSeenUtc = newestUncappedSeen != DateTime.MinValue ? newestUncappedSeen.ToUniversalTime() : DateTime.MinValue;
            DateTime effectiveLastUtc = prevSurveyUtc > newestSeenUtc ? prevSurveyUtc : newestSeenUtc;
            bool isBetter = bestCandidate == null ||
                            (needsBootstrap && !bestCandidate.Value.NeedsBootstrap) ||
                            (needsBootstrap == bestCandidate.Value.NeedsBootstrap &&
                             (existingSamples < bestCandidate.Value.Samples ||
                              (existingSamples == bestCandidate.Value.Samples && effectiveLastUtc < bestCandidate.Value.EffectiveLastUtc)));
            if (isBetter)
            {
                bestCandidate = (u, rule, needsBootstrap, existingSamples, effectiveLastUtc);
            }
        }
    }

    if (bestCandidate == null)
    {
        return;
    }

    UserSession targetUser = bestCandidate.Value.User;
    SearchRule targetRule = bestCandidate.Value.Rule;
    lastUncappedSurveyUtc = nowUtc;

    try
    {
        string url =
            $"https://www.marktplaats.nl/lrp/api/search?query={Uri.EscapeDataString(targetRule.Query)}&limit=30&sortBy=SORT_INDEX&sortOrder=DECREASING&postcode={Uri.EscapeDataString(targetUser.Postcode)}";
        if (targetRule.Category != "") url += $"&l1CategoryId={targetRule.Category}";
        if (targetRule.SubCategory != 0) url += $"&l2CategoryIds={targetRule.SubCategory}";

        var (ads, skippedDueToPause) = await FetchListingsWithStatus(url, $"survey|{targetRule.Key}|{targetUser.Postcode}", requestKind: "survey");
        if (skippedDueToPause)
        {
            return;
        }

        lastSurveyPerRuleUtc[$"{targetUser.ChatId}|{targetRule.Key}"] = DateTime.UtcNow;
        foreach (Listing ad in ads)
        {
            if (ad.Price >= 15 &&
                !Filters.IsNotForSale(ad.Title) &&
                (targetRule.SubCategory == 0 || ad.CategoryId == 0 || ad.CategoryId == targetRule.SubCategory) &&
                Filters.MatchesListing(targetRule.Query, ad))
            {
                targetUser.History.Remember(ad, targetRule.Key, uncapped: true);
            }
        }
        targetUser.History.SaveIfNeeded();
    }
    catch (Exception ex)
    {
        BotLog.Write($"Uncapped price survey failed for '{targetRule.Query}': {ex.Message}");
    }
}

// Shared helpers for round-robin extra sources (2dehands.be, Vinted.nl, eBay.de)
List<SearchRule> CollectActiveRules(
    Func<BotSettings, bool> isEnabled,
    Func<SearchRule, bool>? ruleFilter = null,
    bool separateCategories = false)
{
    Dictionary<string, SearchRule> merged = new Dictionary<string, SearchRule>(StringComparer.OrdinalIgnoreCase);
    foreach (UserSession u in userManager.AllUsers)
    {
        if (u.GetPauseState().IsPaused || !u.OnboardingComplete || !isEnabled(u.Settings))
        {
            continue;
        }

        foreach (SearchRule r in u.SearchList.GetRulesSnapshot())
        {
            if (ruleFilter != null && !ruleFilter(r))
            {
                continue;
            }

            int effMax = u.AutoPrices.GetEffectiveMaxPrice(r);
            int resolvedAuctionHours = r.EbayAuction
                ? (r.EbayAuctionHours > 0 ? r.EbayAuctionHours : EbaySource.DefaultAuctionWindowHours)
                : 0;
            string mergeKey = separateCategories
                ? (r.EbayAuction ? $"{r.Key}|auction" : r.Key)
                : r.Query;
            if (!merged.TryGetValue(mergeKey, out SearchRule? existing))
            {
                merged[mergeKey] = new SearchRule
                {
                    Query = r.Query,
                    MaxPrice = effMax,
                    Category = r.Category,
                    SubCategory = r.SubCategory,
                    Urgent = r.Urgent,
                    Slow = r.Slow,
                    Ebay = r.Ebay,
                    EbayAuction = r.EbayAuction,
                    EbayAuctionHours = resolvedAuctionHours
                };
            }
            else
            {
                existing.MaxPrice = Math.Max(existing.MaxPrice, effMax);
                existing.Urgent = existing.Urgent || r.Urgent;
                existing.Slow = !existing.Urgent && existing.Slow && r.Slow;
                existing.EbayAuctionHours = Math.Max(existing.EbayAuctionHours, resolvedAuctionHours);
            }
        }
    }
    return merged.Values.ToList();
}

async Task DispatchQueryResults(
    string query,
    List<Listing> ads,
    Func<BotSettings, bool> isEnabled,
    Func<UserSession, Listing, SearchRule, bool>? extraFilter = null,
    bool recordHistory = true,
    Func<SearchRule, bool>? ruleSelector = null)
{
    if (query == "" || ads.Count == 0)
    {
        return;
    }

    List<(UserSession User, List<SearchRule> Rules)> activeUsers = new List<(UserSession, List<SearchRule>)>();
    foreach (UserSession u in userManager.AllUsers)
    {
        if (u.Paused || !u.OnboardingComplete || !isEnabled(u.Settings))
        {
            continue;
        }

        List<SearchRule> applicable = u.SearchList.GetRulesSnapshot()
            .Where(r => ruleSelector != null
                ? ruleSelector(r)
                : string.Equals(r.Query, query, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (applicable.Count > 0)
        {
            activeUsers.Add((u, applicable));
        }
    }

    if (activeUsers.Count == 0)
    {
        return;
    }

    foreach (Listing ad in ads)
    {
        foreach (var (u, rulesForUser) in activeUsers)
        {
            if (u.HasSeen(ad.Id))
            {
                continue;
            }

            List<string>? matchedKeys = null;
            foreach (SearchRule userRule in rulesForUser)
            {
                if (extraFilter != null && !extraFilter(u, ad, userRule))
                {
                    continue;
                }

                if (recordHistory)
                {
                    u.History.Remember(ad, userRule.Key);
                }
                u.Stats.RecordNew(userRule.Key);
                matchedKeys ??= new List<string>();
                matchedKeys.Add(userRule.Key);
            }

            if (matchedKeys != null)
            {
                await EnqueueAlert(u, ad, matchedKeys);
            }
        }
    }
}

async Task CheckTweakersFeed()
{
    bool anyEnabled = userManager.AllUsers.Any(u => !u.Paused && u.OnboardingComplete && u.Settings.EnableTweakers);
    if (!anyEnabled)
    {
        return;
    }

    List<Listing> newAds = await tweakersSource.FetchNewIfDueAsync(otherSitesClient, TimeSpan.FromMinutes(5));
    if (tweakersSource.Consecutive403s >= 3)
    {
        foreach (UserSession u in userManager.AllUsers)
        {
            if (u.Settings.EnableTweakers)
            {
                u.Settings.EnableTweakers = false;
                u.Settings.Save();
            }
        }
        tweakersSource.ResetBlockCounter();
        BotLog.Write("Tweakers returned 403 three times in a row — auto-disabled Tweakers in settings (re-enable in /settings on a home IP).");
        return;
    }

    foreach (UserSession u in userManager.AllUsers)
    {
        if (u.Paused || !u.OnboardingComplete || !u.Settings.EnableTweakers)
        {
            continue;
        }

        List<SearchRule> rules = u.SearchList.GetRulesSnapshot();
        foreach (Listing ad in newAds)
        {
            if (u.HasSeen(ad.Id))
            {
                continue;
            }

            List<string>? matchedKeys = null;
            foreach (SearchRule rule in rules)
            {
                if (!Filters.MatchesSearch(rule.Query, ad))
                {
                    continue;
                }

                u.Stats.RecordNew(rule.Key);
                matchedKeys ??= new List<string>();
                matchedKeys.Add(rule.Key);
            }

            if (matchedKeys != null)
            {
                await EnqueueAlert(u, ad, matchedKeys);
            }
        }
    }
}

async Task CheckExtraSources()
{
    // 1. Coolblue Tweedekans (slow category rotation, strict price-error filter only)
    if (userManager.AllUsers.Any(u => !u.Paused && u.OnboardingComplete && u.Settings.EnableCoolblue))
    {
        List<Listing> cbAds = await coolblueSource.FetchNextCategoryIfDueAsync(browserOtherClient, TimeSpan.FromSeconds(75));
        if (cbAds.Count > 0)
        {
            foreach (UserSession u in userManager.AllUsers)
            {
                if (u.Paused || !u.OnboardingComplete || !u.Settings.EnableCoolblue)
                {
                    continue;
                }

                List<SearchRule> rules = u.SearchList.GetRulesSnapshot();
                foreach (Listing ad in cbAds)
                {
                    if (u.HasSeen(ad.Id))
                    {
                        continue;
                    }

                    List<string>? matchedKeys = null;
                    foreach (SearchRule rule in rules)
                    {
                        int effMax = u.AutoPrices.GetEffectiveMaxPrice(rule);
                        if (!Filters.MatchesSearch(rule.Query, ad) || !CoolblueSource.IsPriceErrorDeal(ad, effMax))
                        {
                            continue;
                        }

                        u.Stats.RecordNew(rule.Key);
                        matchedKeys ??= new List<string>();
                        matchedKeys.Add(rule.Key);
                    }

                    if (matchedKeys != null)
                    {
                        await EnqueueAlert(u, ad, matchedKeys, "PRICE ERROR");
                    }
                }
            }
        }
    }

    // 2. 2dehands.be: flagged searches only ('2dehands'), 1 search every ~3 min, shipped, strict 85% cap.
    List<SearchRule> beRules = CollectActiveRules(s => s.EnableTweedehands, r => r.Tweedehands);
    if (beRules.Count > 0)
    {
        var (beQuery, beAds) = await tweedehandsSource.FetchNextDueAsync(
            browserOtherClient, beRules, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(10));
        await DispatchQueryResults(
            beQuery,
            beAds,
            s => s.EnableTweedehands,
            (u, ad, r) => r.Tweedehands &&
                          ad.CanShip &&
                          ad.Price > 0 &&
                          ad.Price <= TweedehandsSource.StrictMaxPrice(u.AutoPrices.GetEffectiveMaxPrice(r)),
            recordHistory: false);
    }

    // 3. Vinted.nl: opt-in only via 'vinted' flag in searches.txt, title-checked, no history pollution
    List<SearchRule> vintedRules = CollectActiveRules(s => s.EnableVinted, r => r.Vinted);
    if (vintedRules.Count > 0)
    {
        var (vQuery, vAds) = await vintedSource.FetchNextDueAsync(
            browserOtherClient, vintedRules, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5));
        await DispatchQueryResults(
            vQuery,
            vAds,
            s => s.EnableVinted,
            (_, ad, r) => r.Vinted && Filters.MatchesSearch(r.Query, ad),
            recordHistory: false);
    }

    SaveSourceSeen(force: false);
}

// Dedicated eBay.de check: runs in its own independent loop with day/night + dynamic budget glide pacing
// (16s day / 60s night = ~4,080/day max, hard safety stop at 4,400 / 600 remaining buffer).
async Task CheckEbaySource()
{
    if (!ebaySource.IsConfigured)
    {
        return;
    }

    List<SearchRule> ebayRules = CollectActiveRules(s => s.EnableEbay, r => r.Ebay, separateCategories: true);
    if (ebayRules.Count == 0)
    {
        return;
    }

    TimeSpan globalGap = ebaySource.RecommendedGlobalGap(owner.Settings);
    var (eQuery, eAds) = await ebaySource.FetchNextDueAsync(
        browserOtherClient, ebayRules, globalGap, TimeSpan.FromMinutes(1));
    await DispatchQueryResults(
        eQuery,
        eAds,
        s => s.EnableEbay,
        (_, ad, r) => EbaySource.MatchesRuleModeAndWindow(ad, r) && Filters.MatchesSearch(r.Query, ad),
        recordHistory: false,
        ruleSelector: r => r.Ebay && EbaySource.SlotCoversRule(eQuery, r));

    SaveSourceSeen(force: false);
}

// Independent async loops + 3 parallel alert workers so Marktplaats, eBay.de, Vinted/Coolblue/2dehands/Tweakers,
// maintenance, AI grading, and Telegram long-polling never block each other.
Task telegramLoop = Task.Run(async () =>
{
    while (true)
    {
        try
        {
            bool hadUpdates = await PollTelegramUpdates(timeoutSeconds: 20);
            if (!hadUpdates)
            {
                await Task.Delay(50);
            }
        }
        catch (Exception ex)
        {
            BotLog.Write($"Telegram loop error: {ex.Message}");
            await Task.Delay(2000);
        }
    }
});

Task maintenanceLoop = Task.Run(async () =>
{
    while (true)
    {
        try
        {
            await CheckAutoReload();
            await CheckPeriodicTasks();
        }
        catch (Exception ex)
        {
            BotLog.Write($"Maintenance loop error: {ex.Message}");
        }

        await Task.Delay(10_000);
    }
});

Task ebayLoop = Task.Run(async () =>
{
    if (ebaySource.IsConfigured)
    {
        await ebaySource.SyncRateLimitAsync(browserOtherClient, force: true);
    }

    while (true)
    {
        try
        {
            await CheckEbaySource();
        }
        catch (Exception ex)
        {
            BotLog.Write($"eBay.de loop error: {ex.Message}");
        }

        await Task.Delay(2000);
    }
});

Task extraSourcesLoop = Task.Run(async () =>
{
    while (true)
    {
        try
        {
            await CheckTweakersFeed();
            await CheckExtraSources();
        }
        catch (Exception ex)
        {
            BotLog.Write($"Extra sources loop error: {ex.Message}");
        }

        await Task.Delay(3000);
    }
});

Task marktplaatsLoop = Task.Run(async () =>
{
    while (true)
    {
        try
        {
            if (DateTime.Now < limiter.PausedUntil)
            {
                await Task.Delay(1500);
                continue;
            }

            // Run up to 2 due firehose buckets per keyword slot (each bucket covers 2-34 searches)
            // while still checking 1 keyword slot afterward so direct uncovered searches never starve.
            for (int fh = 0; fh < 2; fh++)
            {
                if (!await CheckCategoryFirehose())
                {
                    break;
                }
            }
            if (DateTime.Now < limiter.PausedUntil)
            {
                await Task.Delay(1500);
                continue;
            }
            await CheckDailyUncappedSurvey();
            await CheckNextWatchedListing();

            var (slot, usersById) = PickNextDueSharedSlot();
            if (slot == null)
            {
                await Task.Delay(1000);
                continue;
            }

            // Resolve active subscribers for this slot (1 user for normal slots, 2+ users when identical queries are merged)
            List<(UserSession User, SharedSlotSubscriber Sub)> resolvedSubs = new List<(UserSession, SharedSlotSubscriber)>();
            foreach (SharedSlotSubscriber sub in slot.Subscribers)
            {
                if (usersById.TryGetValue(sub.UserId, out UserSession? subUser))
                {
                    resolvedSubs.Add((subUser, sub));
                }
            }
            if (resolvedSubs.Count == 0)
            {
                await Task.Delay(500);
                continue;
            }

            // ONE watermark per merged slot, synced smoothly on split/merge so a user whose merged slot
            // splits back to a single-user slot starts from the merged watermark instead of a stale pre-merge one.
            string sharedSlotKey = SearchScheduler.BuildSharedSlotKey(slot.FetchQuery, slot.Category, slot.SubCategory);
            long newest;
            if (slot.Subscribers.Count == 1)
            {
                long userWm = resolvedSubs[0].User.GetWatermark(slot.SlotKey);
                long prevMergedWm;
                lock (watermarkLock)
                {
                    prevMergedWm = newestIdPerMergedSlot.GetValueOrDefault(sharedSlotKey, 0);
                }
                newest = SearchScheduler.ResolveSplitSafeWatermark(userWm, prevMergedWm);
                if (newest > userWm)
                {
                    resolvedSubs[0].User.SetWatermark(slot.SlotKey, newest);
                }
            }
            else
            {
                long mergedWm;
                lock (watermarkLock)
                {
                    mergedWm = newestIdPerMergedSlot.GetValueOrDefault(slot.SlotKey, 0);
                }
                long maxSubWm = 0;
                foreach (var (subUser, sub) in resolvedSubs)
                {
                    long subWm = subUser.GetWatermark(sub.OriginalSlotKey);
                    if (subWm > maxSubWm)
                    {
                        maxSubWm = subWm;
                    }
                }
                newest = SearchScheduler.ResolveSplitSafeWatermark(maxSubWm, mergedWm);
            }
            bool quiet = newest <= 0;
            bool foundNew = false;

            try
            {
                int slotMaxEuros = slot.ApiMaxPriceEuros;
                string reqPostcode = slot.RequestPostcode;
                string url =
                    $"https://www.marktplaats.nl/lrp/api/search?query={Uri.EscapeDataString(slot.FetchQuery)}&limit=30&sortBy=SORT_INDEX&sortOrder=DECREASING&postcode={Uri.EscapeDataString(reqPostcode)}";
                if (slot.Category != "")
                {
                    url += $"&l1CategoryId={slot.Category}";
                }
                if (slot.SubCategory != 0)
                {
                    url += $"&l2CategoryIds={slot.SubCategory}";
                }
                url += SearchScheduler.BuildPriceRangeQueryParam(slotMaxEuros);

                string cacheKey = $"{slot.FetchQuery.ToLowerInvariant()}|{slot.Category}|{slot.SubCategory}|{reqPostcode}|max:{slotMaxEuros}";
                var (ads, skippedDueToPause) = await FetchListingsWithStatus(url, cacheKey, requestKind: "keyword");
                if (skippedDueToPause)
                {
                    await Task.Delay(1500);
                    continue;
                }

                if (!slot.IncludesOwner)
                {
                    foreach (string nonOwnerId in resolvedSubs.Select(x => x.User.ChatId).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        nonOwnerReqLimiter.RecordRequest(nonOwnerId);
                    }
                }

                foreach (var (subUser, sub) in resolvedSubs)
                {
                    subUser.ChecksDone++;
                    subUser.Digest.RecordCheck();
                    foreach (SearchRule memberRule in sub.Rules)
                    {
                        subUser.Stats.RecordCheck(memberRule.Key);
                    }

                    Dictionary<string, SearchRule> subRuleMap = sub.Rules
                        .GroupBy(r => r.Key, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                    if (sub.Rules.Count > 1)
                    {
                        subUser.SoldTracker.ObserveBatch(
                            $"slot:{sub.OriginalSlotKey}",
                            ads,
                            item => sub.Rules.FirstOrDefault(r =>
                                (r.SubCategory == 0 || item.CategoryId == 0 || item.CategoryId == r.SubCategory) &&
                                (Filters.MatchesSearch(r.Query, item) || Filters.MatchesListing(r.Query, item)))?.Key ?? "",
                            id => subUser.HasSeen(id),
                            uncapped: slotMaxEuros < 0,
                            isEligibleForAlert: (item, matchedKey) =>
                                subRuleMap.TryGetValue(matchedKey, out SearchRule? mr) &&
                                IsListingEligibleForRuleAlert(subUser, item, mr));
                    }
                    else
                    {
                        SearchRule singleRule = sub.Rules[0];
                        string singleKey = singleRule.Key;
                        subUser.SoldTracker.ObserveBatch(
                            $"search:{singleKey}",
                            ads,
                            item => (singleRule.SubCategory == 0 || item.CategoryId == 0 || item.CategoryId == singleRule.SubCategory) &&
                                    Filters.MatchesListing(singleRule.Query, item)
                                ? singleKey
                                : "",
                            id => subUser.HasSeen(id),
                            uncapped: slotMaxEuros < 0,
                            isEligibleForAlert: (item, _) => IsListingEligibleForRuleAlert(subUser, item, singleRule));
                    }
                }

                string slotProcessedScope = $"slot:{slot.SlotKey}";
                KeywordBatchEvaluation batchEval = SearchScheduler.EvaluateKeywordBatch(
                    ads,
                    newest,
                    processedIds,
                    slotProcessedScope);
                processedIds.SaveIfNeeded();

                long highestThisCheck = batchEval.HighestNumericId;
                int normalAdsInSlot = batchEval.NormalAdsCount;
                quiet = batchEval.QuietFirstRun;

                // Snapshot rules currently in their 1-shot silent warm-up pass (newly added/edited in searches.txt)
                Dictionary<string, HashSet<string>> slotWarmupByUser = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var (subUser, sub) in resolvedSubs)
                {
                    HashSet<string>? wu = null;
                    foreach (SearchRule mr in sub.Rules)
                    {
                        if (subUser.HasRuleWarmupNeeded(mr.Key))
                        {
                            wu ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            wu.Add(mr.Key);
                        }
                    }
                    if (wu != null)
                    {
                        slotWarmupByUser[subUser.ChatId] = wu;
                    }
                }

                foreach (EvaluatedKeywordAd evalItem in batchEval.Items)
                {
                    Listing ad = evalItem.Ad;
                    bool hasNumericId = evalItem.HasNumericId;

                    foreach (var (subUser, sub) in resolvedSubs)
                    {
                        bool isOld = evalItem.IsOld || (!hasNumericId && subUser.HasSeen(ad.Id));
                        string foundViaTag = sub.CoveredByFirehose ? "safety" : "keyword";
                        bool diffPostcode = !string.Equals(subUser.Postcode, reqPostcode, StringComparison.OrdinalIgnoreCase);
                        slotWarmupByUser.TryGetValue(subUser.ChatId, out HashSet<string>? subWarmupSet);

                        Listing PrepareAdForSubscriber()
                        {
                            Listing copy = ad.Clone();
                            copy.FoundVia = foundViaTag;
                            if (diffPostcode)
                            {
                                copy.DistanceKm = -1;
                            }
                            return copy;
                        }

                        if (sub.Rules.Count == 1 && !slot.IsGrouped)
                        {
                            SearchRule rule = sub.Rules[0];
                            bool ruleWarmingUp = subWarmupSet != null && subWarmupSet.Contains(rule.Key);
                            bool eligibleForHistory = !ad.IsBumped &&
                                                      (rule.SubCategory == 0 || ad.CategoryId == 0 || ad.CategoryId == rule.SubCategory) &&
                                                      !Filters.IsNotForSale(ad.Title) &&
                                                      Filters.MatchesListing(rule.Query, ad);
                            if (eligibleForHistory)
                            {
                                double oldPrice = subUser.History.Remember(ad, rule.Key);
                                if (!ruleWarmingUp && oldPrice > 0 && ad.Price > 0 && ad.Price <= oldPrice * 0.90)
                                {
                                    await EnqueueAlert(subUser, PrepareAdForSubscriber(), new List<string> { rule.Key }, "PRICE DROP", markDropCheckedOnSkip: true, oldPrice: oldPrice);
                                    continue;
                                }
                            }

                            if (ruleWarmingUp || isOld || subUser.HasSeen(ad.Id))
                            {
                                continue;
                            }

                            foundNew = true;
                            subUser.Stats.RecordNew(rule.Key);
                            await EnqueueAlert(subUser, PrepareAdForSubscriber(), new List<string> { rule.Key });
                        }
                        else
                        {
                            List<string>? matchedNewKeys = null;
                            List<string>? dropKeys = null;
                            double dropOldPrice = 0;
                            foreach (SearchRule memberRule in sub.Rules)
                            {
                                if (memberRule.SubCategory != 0 && ad.CategoryId != 0 && ad.CategoryId != memberRule.SubCategory)
                                {
                                    continue;
                                }

                                bool matchesMember = Filters.MatchesSearch(memberRule.Query, ad) ||
                                                     ((memberRule.Defect || !Filters.QueryHasFaultWords(memberRule.Query)) &&
                                                      Filters.MatchesListing(memberRule.Query, ad));
                                if (!matchesMember)
                                {
                                    continue;
                                }

                                bool memberWarmingUp = subWarmupSet != null && subWarmupSet.Contains(memberRule.Key);
                                double oldPrice = subUser.History.Remember(ad, memberRule.Key);
                                if (memberWarmingUp)
                                {
                                    continue;
                                }
                                if (oldPrice > 0 && ad.Price > 0 && ad.Price <= oldPrice * 0.90)
                                {
                                    dropOldPrice = Math.Max(dropOldPrice, oldPrice);
                                    dropKeys ??= new List<string>();
                                    dropKeys.Add(memberRule.Key);
                                    continue;
                                }

                                if (isOld || subUser.HasSeen(ad.Id))
                                {
                                    continue;
                                }

                                foundNew = true;
                                subUser.Stats.RecordNew(memberRule.Key);
                                matchedNewKeys ??= new List<string>();
                                matchedNewKeys.Add(memberRule.Key);
                            }

                            if (dropKeys != null)
                            {
                                await EnqueueAlert(subUser, PrepareAdForSubscriber(), dropKeys, "PRICE DROP", markDropCheckedOnSkip: true, oldPrice: dropOldPrice);
                            }
                            else if (matchedNewKeys != null)
                            {
                                await EnqueueAlert(subUser, PrepareAdForSubscriber(), matchedNewKeys);
                            }
                        }
                    }
                }

                // Consume 1-shot silent warm-up flags for edited/new rules in this keyword slot
                if (slotWarmupByUser.Count > 0)
                {
                    int warmedCount = 0;
                    foreach (var (subUser, _) in resolvedSubs)
                    {
                        if (slotWarmupByUser.TryGetValue(subUser.ChatId, out HashSet<string>? wu))
                        {
                            foreach (string wk in wu)
                            {
                                if (subUser.ConsumeRuleWarmupNeeded(wk)) warmedCount++;
                            }
                        }
                    }
                    if (warmedCount > 0)
                    {
                        BotLog.WriteConsoleOnly($"Silent warm-up finished for {warmedCount} edited/new rule(s) in slot '{slot.FetchQuery}'.");
                    }
                }

                // Self-healing: if a grouped root query is ever flooded with DAGTOPPERs (<3 normal ads 3x in a row),
                // mark that group key blind for 6h so PlanKeywordSlots splits its rules back to individual queries
                // and automatically re-tries grouping after the cooldown expires.
                if (slot.IsGrouped)
                {
                    foreach (var (subUser, sub) in resolvedSubs)
                    {
                        if (!sub.OriginalSlotKey.StartsWith("grp:", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        blindBuckets.RecordBatch(
                            sub.OriginalSlotKey,
                            normalAdsInSlot,
                            ads.Count,
                            out bool groupMarkedBlind,
                            out _,
                            autoExpireAfter: TimeSpan.FromHours(6));
                        if (groupMarkedBlind)
                        {
                            BotLog.Write($"Grouped slot '{sub.OriginalSlotKey}' marked blind for 6h ({normalAdsInSlot}/{ads.Count} normal) — splitting back to individual searches.");
                            subUser.Scheduler.WakeUpSearches(sub.Rules.Select(r => r.Key));
                        }
                    }
                }

                if (highestThisCheck > 0)
                {
                    if (slot.Subscribers.Count == 1)
                    {
                        resolvedSubs[0].User.SetWatermark(slot.SlotKey, highestThisCheck);
                    }
                    else
                    {
                        lock (watermarkLock)
                        {
                            newestIdPerMergedSlot[slot.SlotKey] = highestThisCheck;
                        }
                        // Keep every subscriber's own watermark synced so splitting back later never re-scans old ads
                        foreach (var (subUser, sub) in resolvedSubs)
                        {
                            if (highestThisCheck > subUser.GetWatermark(sub.OriginalSlotKey))
                            {
                                subUser.SetWatermark(sub.OriginalSlotKey, highestThisCheck);
                            }
                        }
                    }
                    SaveWatermarks();
                }

                foreach (UserSession u in resolvedSubs.Select(x => x.User).Distinct())
                {
                    u.History.SaveIfNeeded();
                    u.Stats.SaveIfNeeded();
                }
            }
            catch (Exception ex)
            {
                await HandleError(slot.FetchQuery, ex);
            }

            Dictionary<string, FirehoseBucket>? coveredForDone = slot.CoveredByFirehose && !lastOverflowUtcByBucket.IsEmpty
                ? BuildSharedCoveredFirehoseBuckets(blindBuckets.GetBlindFeedKeys())
                : null;
            foreach (var (subUser, sub) in resolvedSubs)
            {
                bool bucketOverflowedRecently = false;
                if (sub.CoveredByFirehose && coveredForDone != null && sub.Rules.Count > 0)
                {
                    SearchRule firstRule = sub.Rules[0];
                    int effMax = Math.Max(firstRule.MaxPrice, subUser.AutoPrices.GetEffectiveMaxPrice(firstRule));
                    FirehoseBucket? covering = SearchScheduler.TryGetCoveringBucket(firstRule, coveredForDone, subUser.Settings.FastCategoryMode, effMax);
                    bucketOverflowedRecently = covering != null && IsBucketRecentlyOverflowed(covering.FeedKey);
                }
                subUser.Scheduler.Done(
                    sub.OriginalSlotKey,
                    foundNew,
                    slot.Urgent,
                    Filters.IsNight(subUser.Settings),
                    quiet,
                    sub.CoveredByFirehose,
                    slow: slot.Slow,
                    recentlyOverflowedBucket: bucketOverflowedRecently);
            }
            await Task.Delay(250);
        }
        catch (Exception ex)
        {
            BotLog.Write($"Marktplaats loop error (bot keeps running): {ex}");
            await Task.Delay(5000);
        }
    }
});

Task discordBotLoop = discordBotService != null
    ? Task.Run(() => discordBotService.RunAsync(CancellationToken.None))
    : Task.CompletedTask;

Task[] alertWorkers = Enumerable.Range(1, 3).Select(RunAlertWorkerAsync).ToArray();
await Task.WhenAll(alertWorkers.Concat(new[] { RunDeliveryRetriesAsync(), telegramLoop, discordBotLoop, maintenanceLoop, ebayLoop, extraSourcesLoop, marktplaatsLoop }));
