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
}

RepairHints hints = new RepairHints();
hints.Load();
EventLog.Init(AppFiles.DataDirectory);
Filters.LoadCustomAliases(AppFiles.DataDirectory);
AdaptiveHtmlExtractor.Init(AppFiles.DataDirectory);
ParserHealthMonitor parserHealth = new ParserHealthMonitor(AppFiles.DataDirectory);
BlindBucketTracker blindBuckets = new BlindBucketTracker();
DomainThrottler domainThrottler = new DomainThrottler();
domainThrottler.Configure("Marktplaats", minDelayMs: 6000, maxDelayMs: RequestLimiter.MaxDelayMs, initialDelayMs: 6000);
domainThrottler.Configure("eBay.de", minDelayMs: 12000, maxDelayMs: 120000, initialDelayMs: 16000);
domainThrottler.Configure("Vinted", minDelayMs: 18000, maxDelayMs: 120000, initialDelayMs: 25000);
domainThrottler.Configure("Coolblue Tweedekans", minDelayMs: 120000, maxDelayMs: 600000, initialDelayMs: 180000);
domainThrottler.Configure("2dehands.be", minDelayMs: 15000, maxDelayMs: 120000, initialDelayMs: 20000);
domainThrottler.Configure("Tweakers", minDelayMs: 120000, maxDelayMs: 600000, initialDelayMs: 180000);

const int FirehoseBucketThreshold = 2;
RequestLimiter limiter = new RequestLimiter();
TweakersSource tweakersSource = new TweakersSource { Health = parserHealth, Throttler = domainThrottler };
TweedehandsSource tweedehandsSource = new TweedehandsSource { Health = parserHealth, Throttler = domainThrottler };
CoolblueSource coolblueSource = new CoolblueSource { Health = parserHealth, Throttler = domainThrottler };
VintedSource vintedSource = new VintedSource { Health = parserHealth, Throttler = domainThrottler };
var (ebayClientId, ebayClientSecret) = EbaySource.LoadCredentials(secretsPath);
EbaySource ebaySource = new EbaySource(ebayClientId, ebayClientSecret) { Throttler = domainThrottler };
DateTime skipDetailsUntil = DateTime.MinValue;
ConcurrentDictionary<string, SemaphoreSlim> tgSendGates = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);
ConcurrentDictionary<string, DateTime> lastTgSendUtc = new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);
DateTime lastWatchFetch = DateTime.MinValue;
DateTime lastUncappedSurvey = DateTime.MinValue;
Dictionary<string, DateTime> lastSurveyPerRule = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
DateTime startedAt = DateTime.Now;
int errorsInARow = 0;

ConcurrentDictionary<int, string> categoryNames = new ConcurrentDictionary<int, string>();
object searchCacheLock = new object();
Dictionary<string, (DateTime FetchedAt, string Json)> searchCache =
    new Dictionary<string, (DateTime, string)>(StringComparer.OrdinalIgnoreCase);
object watermarkLock = new object();
Dictionary<string, long> newestIdPerCategory = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
Dictionary<string, DateTime> nextCategoryCheck = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
Dictionary<string, double> categoryWaitSeconds = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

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

limiter.SetMaxRequestsPerHour(owner.Settings.MarktplaatsMaxRequestsPerHour);
domainThrottler.Configure("Marktplaats", minDelayMs: limiter.MinDelayMs, maxDelayMs: RequestLimiter.MaxDelayMs, initialDelayMs: limiter.MinDelayMs);

parserHealth.OnBreakageAlarm = async alarmHtml => await owner.Telegram.SendText(alarmHtml, parseMode: "HTML");
AdaptiveHtmlExtractor.OnFallbackUsed = async fallbackHtml => await owner.Telegram.SendText(fallbackHtml, parseMode: "HTML");

string BuildStatusText(UserSession user)
{
    TimeSpan running = DateTime.Now - startedAt;
    string state = user.Paused
        ? (user.PausedUntil.HasValue ? $"⏰ snoozed until {user.PausedUntil.Value:HH:mm}" : "⏸️ paused")
        : "▶️ running";
    string detailsStatus = DateTime.Now < skipDetailsUntil
        ? $"\n⚠️ Extra listing details paused until {skipDetailsUntil:HH:mm}"
        : "";
    string aiStatus = user.Settings.AiEnabled
        ? $"\n🤖 AI: {user.Settings.AiProvider}/{user.Settings.AiModel} ({user.AiGrader.CallsToday}/{user.Settings.AiDailyLimit} today)"
        : "";
    string budgetStatus = user.Settings.BudgetEuros > 0
        ? $"\n👛 Budget: {Listing.FormatEuro(user.Settings.BudgetEuros)}"
        : "";
    string ebayStatus = ebaySource.IsConfigured && user.Settings.EnableEbay
        ? $"\n{ebaySource.FormatStatusSummary(user.Settings)}"
        : "";
    string pauseNote = DateTime.Now < limiter.PausedUntil
        ? $"\n🛑 Cooling down until {limiter.PausedUntil:HH:mm}"
        : "";
    var speedMedians = user.Stats.GetRecentSourceSpeedMedians(TimeSpan.FromHours(2));
    string alertAgeLine = speedMedians.Count > 0
        ? "\n⏱️ Alert age (last 2h): " + string.Join(" · ", speedMedians
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => $"{kv.Key} {(kv.Value.MedianMin < 1.0 ? "<1m" : $"{kv.Value.MedianMin:0.0}m")} ({kv.Value.Samples})"))
        : "\n⏱️ Alert age (last 2h): no timed alerts yet";
    List<string> degradedSources = parserHealth.GetDegradedSources();
    string parserStatus = degradedSources.Count > 0
        ? $"\n🚨 Parser alarm: {string.Join(", ", degradedSources)}"
        : "";
    List<string> blindList = blindBuckets.GetBlindSummaries();
    string blindStatus = blindList.Count > 0
        ? $"\n🙈 Blind buckets (keyword mode): {string.Join(", ", blindList)}"
        : "";
    List<string> throttleWarnings = domainThrottler.GetStatusWarnings();
    string throttleStatus = throttleWarnings.Count > 0
        ? $"\n🐢 AutoThrottle: {string.Join(" · ", throttleWarnings)}"
        : "";
    List<KeywordFetchSlot> statusSlots = SearchScheduler.PlanKeywordSlots(
        user.SearchList.GetRulesSnapshot(),
        user.Settings.FastCategoryMode,
        FirehoseBucketThreshold,
        blindBuckets.GetBlindFeedKeys());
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
        pauseNote +
        budgetStatus +
        aiStatus +
        ebayStatus +
        parserStatus +
        blindStatus +
        throttleStatus +
        detailsStatus;
}

UserManager userManager = null!;

async Task<Listing?> FetchSingleListingForWatch(string url, string itemId)
{
    Listing ad = new Listing { Id = itemId, Link = url };
    await AddPageDetails(ad, alsoParseTitleAndPrice: true);
    return ad;
}

async Task<string> CheckSearchNow(UserSession user, SearchRule rule)
{
    try
    {
        int effectiveMax = user.AutoPrices.GetEffectiveMaxPrice(rule);
        int apiMaxEuros = SearchScheduler.ComputeApiMaxPriceEuros(new[] { (rule, effectiveMax) });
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
        url += SearchScheduler.BuildPriceRangeQueryParam(apiMaxEuros);

        string cacheKey = $"{rule.Query.ToLowerInvariant()}|{rule.Category}|{rule.SubCategory}|{user.Postcode}|max:{apiMaxEuros}";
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

            if (!Filters.MatchesTitle(rule.Query, ad.Title))
            {
                continue;
            }

            if (Filters.FindAccessoryWord(ad.Title, rule.Query) != "")
            {
                continue;
            }

            string text = ad.Title + ". " + ad.Description;
            if (Filters.FindBadFault(text, rule.SkipWords) != "" || Filters.FindBadFault(text, globalSkip) != "")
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

            if (ad.Price > 0 && ad.Price < cheapestOverall)
            {
                cheapestOverall = ad.Price;
            }

            if (ad.Price > effectiveMax)
            {
                continue;
            }

            if (rule.MinPrice > 0 && ad.Price > 0 && ad.Price < rule.MinPrice)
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
                else if (mentioned > 0 && effectiveMax > 0 && user.Settings.SkipHighDescriptionPrice &&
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

async Task<PriceCheckResult> LookupMarketPrice(UserSession user, string query)
{
    List<double> livePrices = new List<double>();
    try
    {
        string url =
            $"https://www.marktplaats.nl/lrp/api/search?query={Uri.EscapeDataString(query)}&limit=30&sortBy=SORT_INDEX&sortOrder=DECREASING&postcode={Uri.EscapeDataString(user.Postcode)}";
        string cacheKey = $"price|{query.ToLowerInvariant()}|{user.Postcode}";
        List<Listing> ads = await FetchListings(url, cacheKey);
        foreach (Listing ad in ads)
        {
            if (ad.Price > 0 && !Filters.IsNotForSale(ad.Title))
            {
                livePrices.Add(ad.Price);
            }
        }
    }
    catch (Exception ex)
    {
        BotLog.Write($"Price check fetch failed for '{query}': {ex.Message}");
    }

    List<double> historyPrices = user.History.GetPricesForQuery(query);
    return PriceLookup.Compute(query, livePrices, historyPrices);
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

string watermarkPath = Path.Combine(AppFiles.DataDirectory, "watermarks.json");

// Round-robin sources remember what they've already returned, so a restart catches up instead of going quiet.
(string Name, QuerySeenCache Cache)[] sourceSeenCaches =
{
    ("vinted", vintedSource.Seen),
    ("2dehands", tweedehandsSource.Seen),
    ("ebay", ebaySource.Seen)
};

string SourceSeenPath(string name) => Path.Combine(AppFiles.DataDirectory, $"seen-{name}.json");

DateTime lastWatermarkSave = DateTime.MinValue;

void LoadWatermarks()
{
    try
    {
        if (!File.Exists(watermarkPath)) return;
        if (DateTime.Now - File.GetLastWriteTime(watermarkPath) > TimeSpan.FromHours(3))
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
        }
        foreach (UserSession u in userManager.AllUsers)
        {
            if (data.Searches.TryGetValue(u.ChatId.ToString(), out var perSearch))
            {
                List<SearchRule> userRules = u.SearchList.GetRulesSnapshot();
                foreach (var kv in perSearch)
                {
                    if (kv.Value <= 0) continue;

                    if (u.SearchList.ContainsKey(kv.Key))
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
            if (!force && DateTime.Now - lastWatermarkSave < TimeSpan.FromMinutes(1)) return;
            lastWatermarkSave = DateTime.Now;
            data = new WatermarkData
            {
                Categories = newestIdPerCategory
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

DateTime lastSourceSeenSave = DateTime.MinValue;

void SaveSourceSeen(bool force)
{
    lock (watermarkLock)
    {
        if (!force && DateTime.Now - lastSourceSeenSave < TimeSpan.FromMinutes(1))
        {
            return;
        }

        if (!force && !sourceSeenCaches.Any(c => c.Cache.Dirty))
        {
            return;
        }

        lastSourceSeenSave = DateTime.Now;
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

using WebDashboard webDashboard = new WebDashboard(owner, hints, limiter, startedAt, CheckSearchNow, LookupMarketPrice);
webDashboard.Start();
BotLog.OnWrite += () => webDashboard.BroadcastUpdate();

void SaveAllShutdownState()
{
    userManager.SaveAllUsers();
    SaveWatermarks(force: true);
    ebaySource.SaveQuota(ebayQuotaPath);
    AdaptiveHtmlExtractor.SaveFingerprints();
}

using PosixSignalRegistration ctrlC = PosixSignalRegistration.Create(PosixSignal.SIGINT, _ => SaveAllShutdownState());
using PosixSignalRegistration stop = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => SaveAllShutdownState());
using PosixSignalRegistration hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, _ => SaveAllShutdownState());
AppDomain.CurrentDomain.ProcessExit += (_, _) => SaveAllShutdownState();

try
{
    await owner.Telegram.SetCommands(CommandHandler.GetMenuCommands());

    if (lastUpdateId == 0)
    {
        string pendingJson = await owner.Telegram.GetUpdatesJson(0);
        using JsonDocument pendingDoc = JsonDocument.Parse(pendingJson);
        foreach (JsonElement update in pendingDoc.RootElement.GetProperty("result").EnumerateArray())
        {
            lastUpdateId = update.GetProperty("update_id").GetInt64();
        }
    }

    string? pendingCrashHtml = CrashReporter.ConsumePendingCrashHtml(AppFiles.DataDirectory);
    if (!string.IsNullOrEmpty(pendingCrashHtml))
    {
        await owner.Telegram.SendText(pendingCrashHtml, parseMode: "HTML");
        BotLog.Write("Sent previous crash alert to Telegram.");
    }

    if (owner.SearchList.Count == 0)
    {
        await owner.Telegram.SendText("The bot is running. Send /menu or paste a Marktplaats URL to get started.");
    }
    else
    {
        string usersNote = userManager.AllUsers.Count > 1 ? $" ({userManager.AllUsers.Count} users)" : "";
        await owner.Telegram.SendText($"✅ Bot started, watching {owner.SearchList.Count} searches{usersNote}. Send /menu for options.");
    }

    // Warn each user on Telegram if any invalid lines in their searches.txt were skipped at startup
    foreach (UserSession u in userManager.AllUsers)
    {
        List<string> loadWarnings = u.SearchList.ConsumeLoadWarnings();
        if (loadWarnings.Count > 0)
        {
            string joined = string.Join("\n", loadWarnings.Take(10));
            if (loadWarnings.Count > 10)
            {
                joined += $"\n… and {loadWarnings.Count - 10} more.";
            }
            await u.Telegram.SendText(
                $"⚠️ Skipped {loadWarnings.Count} invalid line(s) in searches.txt (loaded {u.SearchList.Count} valid searches):\n{joined}");
        }
    }
}
catch (Exception ex)
{
    BotLog.Write($"Couldn't reach Telegram at startup: {ex.Message}");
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
    try
    {
        foreach (UserSession user in userManager.AllUsers)
        {
            if (user.SearchList.ReloadIfChanged(out string reloadError, out List<string> removedKeys))
            {
                if (user.SearchList.LastReloadKeptPrevious)
                {
                    BotLog.Write($"Couldn't reload searches.txt for {user.Name}: {reloadError}");
                    await user.Telegram.SendText($"⚠️ Couldn't reload searches.txt:\n{reloadError}\n\nKeeping previous searches.");
                }
                else
                {
                    foreach (string key in removedKeys)
                    {
                        user.RemoveWatermark(key);
                        user.Scheduler.Remove(key);
                        user.Stats.Remove(key);
                        user.AutoPrices.RemoveOverride(key);
                    }

                    if (reloadError != "")
                    {
                        BotLog.Write($"Reloaded searches.txt for {user.Name} ({user.SearchList.Count} valid), skipped invalid lines: {reloadError}");
                        await user.Telegram.SendText(
                            $"⚠️ Reloaded searches.txt ({user.SearchList.Count} valid searches), skipped invalid line(s):\n{reloadError}");
                    }
                    else
                    {
                        string msg = $"🔄 Reloaded searches.txt ({user.SearchList.Count} searches).";
                        BotLog.Write(msg);
                        await user.Telegram.SendText(msg, silent: true);
                    }
                }
            }
        }

        if (hints.ReloadIfChanged())
        {
            string msg = $"🔄 Reloaded hints.txt ({hints.Count} repair hints).";
            BotLog.Write(msg);
            await owner.Telegram.SendText(msg, silent: true);
        }
    }
    catch (Exception ex)
    {
        BotLog.Write($"Auto-reload check failed: {ex.Message}");
    }
}

async Task CheckPeriodicTasks()
{
    foreach (UserSession user in userManager.AllUsers)
    {
        try
        {
            // Automatically end timed snooze when it expires
            if (user.Paused && user.PausedUntil.HasValue && DateTime.Now >= user.PausedUntil.Value)
            {
                user.Paused = false;
                user.PausedUntil = null;
                await user.Telegram.SendText(
                    user.Settings.IsDutch ? "▶️ Snooze voorbij, zoeken is weer gestart." : "▶️ Snooze over, searching again.",
                    silent: true);
            }

            string? morningDigest = user.Digest.TryBuildMorningDigestHtml(user.Settings);
            if (morningDigest != null)
            {
                await user.Telegram.SendText(morningDigest, parseMode: "HTML");
                BotLog.Write($"Sent morning digest to {user.Name}.");
            }

            if (user.TuneUp.IsDueNow(user.Settings))
            {
                var (tuneUpHtml, tuneUpMarkup) = await user.TuneUp.BuildSundayTuneUpAsync(user, markWeekSent: true);
                await user.Telegram.SendText(tuneUpHtml, tuneUpMarkup, parseMode: "HTML");
                BotLog.Write($"Sent weekly Sunday report & tune-up to {user.Name}.");
            }

            if (DateTime.Now - user.LastHeartbeat >= TimeSpan.FromDays(7))
            {
                int checksThisWeek = user.ChecksDone - user.ChecksAtLastHeartbeat;
                user.ChecksAtLastHeartbeat = user.ChecksDone;
                user.LastHeartbeat = DateTime.Now;
                await user.Telegram.SendText(
                    $"💚 Still running ({checksThisWeek} checks this week, {user.SearchList.Count} searches).",
                    silent: true);
            }
        }
        catch (Exception ex)
        {
            BotLog.Write($"Periodic task error ({user.Name}): {ex.Message}");
        }
    }

    // Send ~10 min last-call alerts for tracked eBay auctions ending soon
    List<EbayAuctionReminder> dueAuctions = ebaySource.PopDueAuctionReminders(leadMinutes: 10);
    foreach (EbayAuctionReminder rem in dueAuctions)
    {
        UserSession? targetUser = userManager.GetByChatId(rem.UserChatId);
        if (targetUser == null || targetUser.Paused || !targetUser.Settings.EnableEbay)
        {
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
            await targetUser.Telegram.SendText(msg, markup, parseMode: "HTML", silent: false);
            BotLog.Write($"Sent 10-min auction reminder ({targetUser.Name}): {rem.Title}");
        }
        catch (Exception ex)
        {
            BotLog.Write($"Couldn't send eBay auction reminder for '{rem.Title}': {ex.Message}");
        }
    }
}

async Task<List<Listing>> FetchListings(string url, string cacheKey, bool bypassCache = false, string requestKind = "keyword")
{
    string? cachedJson = null;
    if (!bypassCache)
    {
        lock (searchCacheLock)
        {
            if (searchCache.TryGetValue(cacheKey, out var cached) &&
                DateTime.Now - cached.FetchedAt < TimeSpan.FromSeconds(45))
            {
                cachedJson = cached.Json;
            }
        }
    }

    string json;
    if (cachedJson != null)
    {
        json = cachedJson;
    }
    else
    {
        if (DateTime.Now < limiter.PausedUntil)
        {
            return new List<Listing>();
        }

        // Single Marktplaats lane: firehose, searches, surveys, watchlist, and detail pages never overlap
        using (await limiter.AcquireSingleLaneAsync(domainThrottler.GetDelayMs("Marktplaats")))
        {
            if (DateTime.Now < limiter.PausedUntil)
            {
                return new List<Listing>();
            }

            using HttpRequestMessage searchReq = new HttpRequestMessage(HttpMethod.Get, url);
            searchReq.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            searchReq.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
            searchReq.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
            searchReq.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");

            limiter.LogRequest(requestKind);
            long reqStart = Environment.TickCount64;
            using HttpResponseMessage searchResp = await marktplaatsClient.SendAsync(searchReq);
            long elapsedMs = Environment.TickCount64 - reqStart;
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
            domainThrottler.RecordSuccess("Marktplaats", elapsedMs);
            json = await searchResp.Content.ReadAsStringAsync();
        }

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

        limiter.Success();
        lock (searchCacheLock)
        {
            searchCache[cacheKey] = (DateTime.Now, json);
            if (searchCache.Count > 200)
            {
                DateTime expire = DateTime.Now.AddSeconds(-45);
                foreach (string k in searchCache.Where(kv => kv.Value.FetchedAt < expire).Select(kv => kv.Key).ToList())
                {
                    searchCache.Remove(k);
                }
            }
        }
    }

    List<Listing> ads = new List<Listing>();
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

    if (cachedJson == null &&
        url.Contains("l1CategoryId=", StringComparison.OrdinalIgnoreCase) &&
        !url.Contains("query=", StringComparison.OrdinalIgnoreCase))
    {
        parserHealth.RecordParse("Marktplaats", 200, json.Length, ads.Count, json);
    }

    return ads;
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

    int markerStart = text.IndexOf(arrayMarker, sectionStart, StringComparison.Ordinal);
    if (markerStart < 0)
    {
        return "";
    }

    int openBracket = text.IndexOf('[', markerStart + arrayMarker.Length);
    if (openBracket < 0)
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

async Task<(bool Fetched, bool NotFound, bool Reserved)> AddPageDetails(Listing ad, bool alsoParseTitleAndPrice = false)
{
    if (!alsoParseTitleAndPrice && ad.PageDetailsLoaded)
    {
        return (true, false, false);
    }

    if (DateTime.Now < skipDetailsUntil || DateTime.Now < limiter.PausedUntil || ad.Link == "")
    {
        return (false, false, false);
    }

    try
    {
        string html;
        Uri? finalUri;

        // Share the exact same single Marktplaats lane as firehose & keyword searches
        using (await limiter.AcquireSingleLaneAsync(domainThrottler.GetDelayMs("Marktplaats")))
        {
            if (!alsoParseTitleAndPrice && ad.PageDetailsLoaded)
            {
                return (true, false, false);
            }

            if (DateTime.Now < skipDetailsUntil || DateTime.Now < limiter.PausedUntil)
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
                return (true, true, false);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests || response.StatusCode == HttpStatusCode.Forbidden)
            {
                skipDetailsUntil = DateTime.Now.AddMinutes(30);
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
                pageTitle = WebUtility.HtmlDecode(pageTitle)
                    .Replace("≥ ", "")
                    .Split(" - ")[0]
                    .Trim();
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

        ad.PageDetailsLoaded = true;
        bool isReserved = html.Contains("\"reserved\":true", StringComparison.OrdinalIgnoreCase) ||
                          html.Contains("Gereserveerd</span>", StringComparison.OrdinalIgnoreCase);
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
    if (DateTime.Now < skipDetailsUntil || DateTime.Now < limiter.PausedUntil || DateTime.Now - lastWatchFetch < TimeSpan.FromSeconds(15))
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

        lastWatchFetch = DateTime.Now;

        item.LastCheckedAt = DateTime.Now;
        Listing probe = new Listing { Id = item.Id, Title = item.Title, Link = item.Link };
        var (fetched, notFound, reserved) = await AddPageDetails(probe, alsoParseTitleAndPrice: true);

        if (!fetched)
        {
            user.Watchlist.Save();
            return;
        }

        if (notFound)
        {
            user.Watchlist.Remove(item.Id);
            try
            {
                await user.Telegram.SendText(
                    $"❌ <b>Watched listing removed or sold:</b>\n{WebUtility.HtmlEncode(item.Title)}",
                    parseMode: "HTML");
            }
            catch (Exception ex)
            {
                BotLog.Write($"Couldn't send watchlist removal alert: {ex.Message}");
            }
            return;
        }

        try
        {
            if (probe.Title != "" && item.Title.StartsWith("Listing m"))
            {
                item.Title = probe.Title;
            }
            if (probe.Link != "")
            {
                item.Link = probe.Link;
            }

            string fullUrl = item.Link.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? item.Link
                : "https://www.marktplaats.nl" + item.Link;
            string buttons = Telegram.ListingButtons(fullUrl, item.Id, watching: true, user.Settings.IsDutch);

            if (reserved && item.Status != "RESERVED")
            {
                item.Status = "RESERVED";
                try
                {
                    await user.Telegram.SendText(
                        $"🔒 <b>Watched listing marked Gereserveerd:</b>\n{WebUtility.HtmlEncode(item.Title)}",
                        buttons,
                        parseMode: "HTML");
                }
                catch (Exception ex)
                {
                    BotLog.Write($"Couldn't send watchlist reserved alert: {ex.Message}");
                }
            }
            else if (!reserved && item.Status == "RESERVED")
            {
                item.Status = "ACTIVE";
                try
                {
                    await user.Telegram.SendText(
                        $"🔓 <b>Watched listing available again:</b>\n{WebUtility.HtmlEncode(item.Title)}",
                        buttons,
                        parseMode: "HTML");
                }
                catch (Exception ex)
                {
                    BotLog.Write($"Couldn't send watchlist active alert: {ex.Message}");
                }
            }

            if (probe.Price > 0 && item.LastPrice > 0 && probe.Price < item.LastPrice)
            {
                double oldPrice = item.LastPrice;
                item.LastPrice = probe.Price;
                bool hitTarget = item.TargetPrice > 0 && probe.Price <= item.TargetPrice;
                string header = hitTarget ? "🎯 <b>WATCH TARGET HIT!</b>" : "📉 <b>Watched listing price drop!</b>";
                try
                {
                    await user.Telegram.SendText(
                        $"{header}\n{WebUtility.HtmlEncode(item.Title)}\n💶 {Listing.FormatEuro(oldPrice)} → <b>{Listing.FormatEuro(probe.Price)}</b>",
                        buttons,
                        parseMode: "HTML");
                }
                catch (Exception ex)
                {
                    BotLog.Write($"Couldn't send watchlist price drop alert: {ex.Message}");
                }
            }
            else if (probe.Price > 0 && item.LastPrice == 0)
            {
                item.LastPrice = probe.Price;
            }

            if (probe.HighestBid > item.HighestBid && probe.HighestBid > 0)
            {
                double oldBid = item.HighestBid;
                item.HighestBid = probe.HighestBid;
                item.BidCount = probe.BidCount;
                string bidLine = oldBid > 0
                    ? $"{Listing.FormatEuro(oldBid)} → <b>{Listing.FormatEuro(probe.HighestBid)}</b>"
                    : $"<b>{Listing.FormatEuro(probe.HighestBid)}</b>";
                try
                {
                    await user.Telegram.SendText(
                        $"💰 <b>New highest bid on watched listing:</b>\n{WebUtility.HtmlEncode(item.Title)}\n{bidLine} ({probe.BidCount} bids)",
                        buttons,
                        parseMode: "HTML");
                }
                catch (Exception ex)
                {
                    BotLog.Write($"Couldn't send watchlist bid alert: {ex.Message}");
                }
            }
        }
        finally
        {
            user.Watchlist.Save();
        }
        return;
    }
}

async Task<bool> TrySend(UserSession user, Listing ad, string search, string forcedAlert = "")
{
    if (!user.SearchList.TryGetRule(search, out SearchRule? rule) || rule == null)
    {
        return false;
    }

    int effectiveMax = user.AutoPrices.GetEffectiveMaxPrice(rule);

    // Reset per-evaluation fields so a previous search/user attempt never leaks onto this alert
    ad.MatchedSearch = "";
    ad.MatchedSearchKey = "";
    ad.MentionedPrice = 0;
    ad.Hint = "";
    ad.HintQuestion = "";
    ad.TypicalPrice = 0;
    ad.TypicalCount = 0;
    ad.LiquidityNote = "";
    ad.RepostInfo = "";
    ad.CrossSellerRepost = false;
    ad.FaultReason = "";
    ad.ScamWarning = "";
    ad.BonusInfo = "";
    ad.AiVerdict = "";
    ad.AiReason = "";
    ad.AiResale = "";
    ad.AiMaxBid = "";
    ad.AiPlate = "";
    ad.AiOpener = "";
    ad.LikelyBusiness = false;
    ad.EstimatedProfit = null;
    ad.OverBudget = false;
    ad.UserBudget = 0;
    ad.RdwInfo = null;
    ad.CarYear = 0;
    ad.CarMileageKm = -1;
    ad.CarFuel = "";
    ad.CarGearbox = "";
    ad.PopulateCarFieldsFromAttributes();

    bool Skip(string reason, string category = "other", string? logLine = null)
    {
        if (!string.IsNullOrEmpty(logLine))
        {
            BotLog.Write(logLine);
        }
        user.Digest.RecordFilteredOut();
        user.Stats.RecordFiltered(rule.Key);
        user.Feed.RecordSkipped(ad, rule.Query, reason, category);
        EventLog.Write("skipped", new
        {
            user = EventLog.HashUser(user.ChatId),
            id = ad.Id,
            source = ad.Source,
            search = rule.Query,
            searchKey = rule.Key,
            title = ad.Title,
            price = ad.Price,
            priceType = ad.PriceType,
            category = ad.CategoryId,
            reason
        });
        return false;
    }

    bool isMarktplaats = ad.Source.Equals("Marktplaats", StringComparison.OrdinalIgnoreCase);
    string[] globalSkip = user.Blocklist.GetGlobalSkipWordsArray();

    // Cross-search dedupe by ad ID: never send the same ad twice unless it's a >=10% price drop
    if (forcedAlert != "PRICE DROP" && user.HasSeen(ad.Id))
    {
        return false;
    }
    if (forcedAlert == "PRICE DROP" && (ad.OldPrice <= 0 || ad.Price <= 0 || ad.Price > ad.OldPrice * 0.90))
    {
        return false;
    }

    if (isMarktplaats && rule.SubCategory != 0 && ad.CategoryId != rule.SubCategory)
    {
        return Skip($"Wrong subcategory ({ad.CategoryId})");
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
        if (!Filters.MatchesTitle(rule.Query, ad.Title))
        {
            // Log listings in the right category under max that failed ONLY on title words so Sunday tune-up can suggest aliases
            if (ad.Price > 0 && ad.Price <= effectiveMax &&
                (rule.MinPrice <= 0 || ad.Price >= rule.MinPrice) &&
                Filters.FindAccessoryWord(ad.Title, rule.Query) == "" &&
                Filters.FindBadFault(ad.Title + ". " + ad.Description, rule.SkipWords) == "" &&
                Filters.FindBadFault(ad.Title + ". " + ad.Description, globalSkip) == "")
            {
                user.TuneUp.RecordMissedTitle(rule.Key, rule.Query, ad.Title, ad.Price);
            }
            return Skip("Title missing core search words");
        }
    }
    else if (!Filters.MatchesSearch(rule.Query, ad))
    {
        return Skip("Title/snippet doesn't match search");
    }

    string accessoryWord = Filters.FindAccessoryWord(ad.Title, rule.Query);
    if (accessoryWord != "")
    {
        return Skip($"Accessory skip: {accessoryWord}", "skipWord", $"Skipped (accessory '{accessoryWord}'): {ad.Title}");
    }

    string initialText = ad.Title + ". " + ad.Description;
    string badWord = Filters.FindBadFault(initialText, rule.SkipWords);
    if (badWord == "")
    {
        badWord = Filters.FindBadFault(initialText, globalSkip);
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
    if (!rule.IsCarRule)
    {
        ad.BonusInfo = Filters.FindBundleBonus(ad.Title + "\n" + ad.Description, rule.Query, out earlyBonusBoost);
    }
    int bonusMax = effectiveMax > 0 ? (int)Math.Ceiling(effectiveMax * 1.5) : effectiveMax;
    // For CPU/motherboard ads priced between max and 1.5x max, defer the price skip until after
    // AddPageDetails (capped at 20 speculative fetches/hour) so "gratis moederbord" buried lower
    // in the full description is still caught without hurting GPU/alert latency.
    bool isSpeculativeBonusCheck = isMarktplaats && !earlyBonusBoost && effectiveMax > 0 &&
                                   ad.Price > effectiveMax && ad.Price <= bonusMax &&
                                   Filters.CanHaveHiddenValuableBonus(rule) &&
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
        if (!rule.Bieden)
        {
            if (earlyMentioned > 0)
            {
                if (earlyPriceLimit > 0 && earlyMentioned > earlyPriceLimit)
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
        else if (earlyMentioned > 0 && earlyPriceLimit > 0 &&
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
    if (!ad.CanShip && !isNearby)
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
        if (isSpeculativeBonusCheck && !ad.PageDetailsLoaded && !limiter.TryConsumeBonusPageBudget(20))
        {
            return Skip($"Over max price ({Listing.FormatEuro(ad.Price)} > €{effectiveMax})", "price");
        }
        await AddPageDetails(ad);
    }

    string lateCarSkip = Filters.CheckCarFilters(ad, rule);
    if (lateCarSkip != "")
    {
        return Skip(lateCarSkip, "other", $"Skipped ({lateCarSkip}): {ad.Title}");
    }

    bool allowBonusBoost = false;
    if (!rule.IsCarRule)
    {
        ad.BonusInfo = Filters.FindBundleBonus(ad.Title + "\n" + ad.Description, rule.Query, out allowBonusBoost);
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
            if (priceLimit > 0 && ad.MentionedPrice > priceLimit)
            {
                return Skip($"Bieden mentions {Listing.FormatEuro(ad.MentionedPrice)} > max €{priceLimit}", "price",
                    $"Skipped (mentions {Listing.FormatEuro(ad.MentionedPrice)} > max €{priceLimit}): {ad.Title}");
            }
            if (rule.MinPrice > 0 && ad.MentionedPrice < rule.MinPrice)
            {
                return Skip($"Bieden mentions {Listing.FormatEuro(ad.MentionedPrice)} < min €{rule.MinPrice}", "price");
            }
        }
        else if (ad.MentionedPrice > 0 && priceLimit > 0 &&
                 user.Settings.SkipHighDescriptionPrice &&
                 ad.MentionedPrice > priceLimit * 1.35)
        {
            return Skip($"Description mentions {Listing.FormatEuro(ad.MentionedPrice)}", "price",
                $"Skipped (description mentions {Listing.FormatEuro(ad.MentionedPrice)} > max €{priceLimit}): {ad.Title}");
        }
    }

    string lateBadWord = Filters.FindBadFault(ad.Description, rule.SkipWords);
    if (lateBadWord == "")
    {
        lateBadWord = Filters.FindBadFault(ad.Description, globalSkip);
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

    RepairHint? hint = hints.Find(ad.Title + ". " + ad.Description);
    if (hint != null)
    {
        ad.Hint = hint.Text;
        ad.HintQuestion = hint.Question;
    }

    // TypicalPrice is computed per search + Marktplaats category ID (8+ listings, accessories excluded)
    if (isMarktplaats && ad.Price > 0 && ad.CategoryId > 0)
    {
        List<double> soldPrices = user.SoldTracker.GetRecentSoldPrices(rule.Key, ad.CategoryId, 30);
        ad.TypicalPrice = user.History.TypicalPrice(rule.Key, ad.CategoryId, out int count, soldPrices);
        ad.TypicalCount = count;
        ad.LiquidityNote = user.SoldTracker.GetLiquidityNote(rule.Key, ad.CategoryId, count, 30);
    }

    ad.EstimatedShipping = Filters.EstimateShippingCost(ad);
    if (ad.TypicalPrice > 0 && ad.Price > 0)
    {
        ad.EstimatedProfit = Math.Round(ad.TypicalPrice * 0.85 - ad.Price - ad.EstimatedShipping);
    }

    if (user.Settings.BudgetEuros > 0)
    {
        double checkPrice = ad.Price > 0 ? ad.Price : ad.MentionedPrice;
        if (checkPrice > user.Settings.BudgetEuros)
        {
            ad.OverBudget = true;
            ad.UserBudget = user.Settings.BudgetEuros;
        }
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

    string oldCpu = Filters.FindOldCpu(ad, rule.Query);
    if (oldCpu != "")
    {
        return Skip($"Old CPU: {oldCpu}", "other", $"Skipped (old CPU '{oldCpu}'): {ad.Title}");
    }

    ad.ScamWarning = Filters.FindScamSigns(ad);

    // Compute perceptual thumbnail hash to catch reposts even when the seller changes the title
    if (ad.Photo != "" && ad.PhotoHash == "")
    {
        try
        {
            using HttpResponseMessage imgResp = await browserOtherClient.GetAsync(ad.Photo);
            if (imgResp.IsSuccessStatusCode)
            {
                byte[] imgBytes = await imgResp.Content.ReadAsByteArrayAsync();
                if (imgBytes.Length > 0 && imgBytes.Length <= 1024 * 1024)
                {
                    ad.PhotoHash = ImageHasher.ComputeHash(imgBytes);
                    user.History.SetPhotoHash(ad.Id, ad.PhotoHash);
                }
            }
        }
        catch
        {
        }
    }

    HistoryEntry? earlier = user.History.FindRepost(ad, out bool matchedByPhoto, out bool crossSeller);
    if (earlier != null)
    {
        ad.CrossSellerRepost = crossSeller;
        string prevDate = earlier.FirstSeen.ToString("d MMM", CultureInfo.InvariantCulture);
        if (crossSeller)
        {
            string prevSeller = earlier.Seller != "" ? $" (was {earlier.Seller})" : "";
            ad.RepostInfo = matchedByPhoto
                ? $"Same photo on {prevDate}{prevSeller}"
                : $"Same title under new ID since {prevDate}{prevSeller}";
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

    // Compute alert badge AFTER TypicalPrice, Repost check, and New Account check
    string alert = "";
    if (forcedAlert != "")
    {
        alert = forcedAlert;
    }
    else if (!isVinted && (Filters.IsTooGoodToBeTrue(ad, rule) ||
             (Filters.IsRiskyNewAccount(ad) && ad.Price >= 15 && ad.TypicalPrice > 0 && ad.TypicalCount >= 8 && ad.Price <= ad.TypicalPrice * 0.60)))
    {
        alert = "⚠️ CHECK SELLER";
    }
    else if (!isVinted && Filters.IsSuperDeal(ad, rule))
    {
        alert = "SUPER DEAL";
    }
    else if (rule.Urgent)
    {
        alert = "URGENT";
    }

    List<(bool Good, string Title, double Price)> feedbackExamples = EventLog.GetFeedbackExamples(rule.Key, 3, 3);
    bool instantUrgentAi = rule.Urgent &&
                           user.AiGrader.IsReady(user.Settings) &&
                           !user.Settings.AiAutoSkip &&
                           forcedAlert != "PRICE ERROR";
    AiGradeResult? aiGrade = null;

    if (!instantUrgentAi)
    {
        aiGrade = await user.AiGrader.GradeAsync(ad, rule, user.Settings, feedbackExamples);
        if (aiGrade != null)
        {
            if (!aiGrade.Match)
            {
                string typeTag = aiGrade.ItemType != "" ? $"[{aiGrade.ItemType}] " : "";
                return Skip($"AI mismatch {typeTag}{aiGrade.Reason}", "other",
                    $"Skipped (AI mismatch {typeTag}{aiGrade.Reason}): {ad.Title}");
            }

            ad.AiVerdict = aiGrade.Verdict;
            ad.AiReason = aiGrade.Reason;
            ad.AiResale = aiGrade.Resale;
            ad.AiMaxBid = aiGrade.MaxBid;
            ad.AiPlate = aiGrade.Plate;
            ad.AiOpener = aiGrade.Opener;

            if (user.Settings.AiAutoSkip && aiGrade.Verdict == "SKIP")
            {
                return Skip($"AI SKIP: {aiGrade.Reason}", "other", $"Skipped (AI: {aiGrade.Reason}): {ad.Title}");
            }
        }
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

    bool night = Filters.IsNight(user.Settings);
    bool isWatched = user.Watchlist.Contains(ad.Id);
    long sentMessageId;
    bool sentIsPhoto;
    SemaphoreSlim userTgGate = tgSendGates.GetOrAdd(user.ChatId, _ => new SemaphoreSlim(1, 1));
    await userTgGate.WaitAsync();
    try
    {
        if (lastTgSendUtc.TryGetValue(user.ChatId, out DateTime prevSendUtc))
        {
            double remainingMs = 1000.0 - (DateTime.UtcNow - prevSendUtc).TotalMilliseconds;
            if (remainingMs > 10)
            {
                await Task.Delay((int)remainingMs);
            }
        }

        (sentMessageId, sentIsPhoto) = await user.Telegram.SendListingDetailed(
            ad, night, alert, isWatched, user.Settings.IsDutch, aiPending: instantUrgentAi);
        lastTgSendUtc[user.ChatId] = DateTime.UtcNow;
    }
    catch (Exception ex)
    {
        BotLog.Write($"Couldn't send '{ad.Title}' to Telegram: {ex.Message}");
        return false;
    }
    finally
    {
        userTgGate.Release();
    }

    double delayMin = ad.PostedAt != DateTime.MinValue
        ? Math.Round(Math.Max(0, (DateTime.Now - ad.PostedAt).TotalMinutes), 1)
        : -1;
    // Measure alert age on genuine new listings only (price drops and bumped Dagtoppers carry old PostedAt timestamps)
    if (delayMin >= 0 && delayMin <= 1440 && forcedAlert != "PRICE DROP" && !ad.IsBumped)
    {
        user.Stats.RecordAlertSpeed(ad.Source, delayMin);
    }

    user.MarkSeen(ad.Id);
    user.RememberSentMessage(ad, sentMessageId);
    if (ad.IsAuction && ad.AuctionEndsAtUtc > DateTime.UtcNow)
    {
        ebaySource.TrackAuctionReminder(user.ChatId, ad);
    }
    user.History.MarkPriceAlerted(ad.Id, ad.Price);
    user.Digest.RecordSent(ad, alert, wasSilent: night && alert == "");
    user.Feed.RecordSent(ad, alert);
    EventLog.Write("sent", new
    {
        user = EventLog.HashUser(user.ChatId),
        id = ad.Id,
        source = ad.Source,
        search = rule.Query,
        searchKey = rule.Key,
        title = ad.Title,
        price = ad.Price,
        priceType = ad.PriceType,
        typical = ad.TypicalPrice,
        typicalCount = ad.TypicalCount,
        category = ad.CategoryId,
        alert,
        delayMin = delayMin >= 0 ? delayMin : 0,
        aiVerdict = instantUrgentAi ? "PENDING" : ad.AiVerdict,
        aiType = aiGrade?.ItemType ?? ""
    });
    webDashboard.BroadcastUpdate();
    user.Stats.RecordSent(rule.Key, ad.Price);
    user.ListingsSent++;
    BotLog.Write($"Sent ({user.Name} / {rule.Query}): {ad.Title}");

    // Instant urgent alert: grade with AI in the background and edit the sent Telegram message 2-3s later
    if (instantUrgentAi && sentMessageId > 0)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                AiGradeResult? bgGrade = await user.AiGrader.GradeAsync(ad, rule, user.Settings, feedbackExamples);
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
                        ad.AiVerdict = bgGrade.Verdict;
                        ad.AiReason = bgGrade.Reason;
                        ad.AiResale = bgGrade.Resale;
                        ad.AiMaxBid = bgGrade.MaxBid;
                        ad.AiPlate = bgGrade.Plate;
                        ad.AiOpener = bgGrade.Opener;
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
                }

                await userTgGate.WaitAsync();
                try
                {
                    if (lastTgSendUtc.TryGetValue(user.ChatId, out DateTime prevEditUtc))
                    {
                        double remainingMs = 1000.0 - (DateTime.UtcNow - prevEditUtc).TotalMilliseconds;
                        if (remainingMs > 10)
                        {
                            await Task.Delay((int)remainingMs);
                        }
                    }

                    await user.Telegram.EditListingMessage(
                        sentMessageId,
                        sentIsPhoto,
                        ad,
                        alert,
                        user.Watchlist.Contains(ad.Id),
                        user.Settings.IsDutch);
                    lastTgSendUtc[user.ChatId] = DateTime.UtcNow;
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
            await owner.Telegram.SendText(
                $"⚠️ 5 errors in a row. Marktplaats might be blocking me, or the internet is down.\nLast error: {ex.Message}");
        }
        catch
        {
        }
    }
}

int userTurnOffset = 0;

(UserSession? User, KeywordFetchSlot? Slot) PickNextDueSlot()
{
    List<UserSession> users = userManager.AllUsers.ToList();
    if (users.Count == 0)
    {
        return (null, null);
    }

    HashSet<string> blindKeys = blindBuckets.GetBlindFeedKeys();
    (UserSession User, KeywordFetchSlot Slot, int OffsetIndex)? fallbackNonUrgent = null;

    for (int i = 0; i < users.Count; i++)
    {
        UserSession candidate = users[(userTurnOffset + i) % users.Count];
        if (candidate.Paused || !candidate.OnboardingComplete)
        {
            continue;
        }

        List<SearchRule> rules = candidate.SearchList.GetRulesSnapshot();
        candidate.Scheduler.EnsureFirehoseBackupScheduled(
            rules,
            candidate.Settings.FastCategoryMode,
            hotSubCategoryThreshold: FirehoseBucketThreshold,
            blindFeedKeys: blindKeys);

        List<KeywordFetchSlot> slots = SearchScheduler.PlanKeywordSlots(
            rules,
            candidate.Settings.FastCategoryMode,
            hotSubCategoryThreshold: FirehoseBucketThreshold,
            blindFeedKeys: blindKeys);

        KeywordFetchSlot? due = candidate.Scheduler.NextDueSlot(slots);
        if (due == null)
        {
            continue;
        }

        if (due.Urgent)
        {
            userTurnOffset = (userTurnOffset + i + 1) % users.Count;
            return (candidate, due);
        }

        fallbackNonUrgent ??= (candidate, due, i);
    }

    if (fallbackNonUrgent.HasValue)
    {
        userTurnOffset = (userTurnOffset + fallbackNonUrgent.Value.OffsetIndex + 1) % users.Count;
        return (fallbackNonUrgent.Value.User, fallbackNonUrgent.Value.Slot);
    }

    return (null, null);
}

// Bounded async alert pipeline so AI grading, thumbnail hashing, RDW lookups, Vinted country checks,
// and Telegram delivery run in parallel (3 workers) without ever stalling Marktplaats or eBay polling.
Channel<(UserSession User, Listing Ad, List<string> RuleKeys, string ForcedAlert, bool MarkDropCheckedOnSkip)> alertQueue =
    Channel.CreateBounded<(UserSession, Listing, List<string>, string, bool)>(new BoundedChannelOptions(256)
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
    bool markDropCheckedOnSkip = false)
{
    if (ruleKeys.Count == 0)
    {
        return;
    }

    string flightKey = $"{user.ChatId}|{ad.Id}|{forcedAlert}";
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
        await alertQueue.Writer.WriteAsync((user, ad.Clone(), ruleKeys, forcedAlert, markDropCheckedOnSkip));
    }
    catch
    {
        inFlightAlerts.TryRemove(flightKey, out _);
    }
}

async Task RunAlertWorkerAsync(int workerId)
{
    await foreach (var item in alertQueue.Reader.ReadAllAsync())
    {
        string flightKey = $"{item.User.ChatId}|{item.Ad.Id}|{item.ForcedAlert}";
        try
        {
            foreach (string ruleKey in item.RuleKeys)
            {
                bool sent = await TrySend(item.User, item.Ad, ruleKey, item.ForcedAlert);
                if (sent)
                {
                    break;
                }

                if (item.MarkDropCheckedOnSkip)
                {
                    item.User.History.MarkPriceDropChecked(item.Ad.Id, ruleKey);
                }
            }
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

// 25-35s Category Firehose with L2 hot-subcategory promotion:
// Any L2 subcategory with 3+ searches (e.g. 322/353 GPUs, 322/343 CPUs) gets its own direct L2 top-100 firehose
// so busy hardware ads never scroll off the L1 top-100 page. Remaining rules share the L1 bucket.
async Task CheckCategoryFirehose()
{
    List<UserSession> firehoseUsers = userManager.AllUsers
        .Where(u => !u.Paused && u.OnboardingComplete && u.Settings.FastCategoryMode)
        .ToList();

    List<(UserSession User, List<SearchRule> Rules)> userRules = firehoseUsers
        .Select(u => (u, u.SearchList.GetRulesSnapshot()))
        .ToList();

    List<FirehoseBucket> buckets = SearchScheduler.PlanFirehoseBuckets(
        userRules.SelectMany(x => x.Rules),
        hotSubCategoryThreshold: FirehoseBucketThreshold);

    HashSet<string> hotFeedKeys = new HashSet<string>(
        buckets.Where(b => b.IsHotSubCategory).Select(b => b.FeedKey),
        StringComparer.OrdinalIgnoreCase);

    bool isNight = Filters.IsNight(owner.Settings);

    // Check most-overdue categories first (preferring hot/valuable subcategories on ties)
    List<FirehoseBucket> orderedBuckets = buckets
        .OrderBy(b => nextCategoryCheck.GetValueOrDefault(b.FeedKey, DateTime.MinValue))
        .ThenByDescending(b => b.IsHotSubCategory)
        .ToList();

    foreach (FirehoseBucket bucket in orderedBuckets)
    {
        if (DateTime.Now < limiter.PausedUntil)
        {
            return;
        }

        string feedKey = bucket.FeedKey;
        DateTime nextDue = nextCategoryCheck.GetValueOrDefault(feedKey, DateTime.MinValue);
        if (DateTime.Now < nextDue)
        {
            continue;
        }

        List<(UserSession User, List<SearchRule> Rules)> catUsers = new List<(UserSession, List<SearchRule>)>();
        bool hasUrgentRule = false;
        bool allSlow = true;
        foreach (var (u, rules) in userRules)
        {
            List<SearchRule> matching = rules.Where(r => bucket.MatchesRule(r, hotFeedKeys)).ToList();
            if (matching.Count > 0)
            {
                if (matching.Any(r => r.Urgent)) hasUrgentRule = true;
                if (matching.Any(r => !r.Slow || r.Urgent)) allSlow = false;
                catUsers.Add((u, matching));
            }
        }
        if (catUsers.Count == 0)
        {
            continue;
        }

        bool quiet;
        long newest;
        lock (watermarkLock)
        {
            quiet = !newestIdPerCategory.TryGetValue(feedKey, out newest) || newest <= 0;
        }
        long highest = newest;
        int normalNewInCat = 0;
        int normalTotalInCat = 0;
        int totalAdsInCat = 0;

        int bucketMaxEuros = SearchScheduler.ComputeApiMaxPriceEuros(
            catUsers.SelectMany(cu => cu.Rules.Select(r => (r, cu.User.AutoPrices.GetEffectiveMaxPrice(r)))));
        bool bucketIsPriceCapped = bucketMaxEuros >= 0;

        try
        {
            string url =
                $"https://www.marktplaats.nl/lrp/api/search?l1CategoryId={bucket.L1Category}&l2CategoryIds={bucket.L2SubCategory}&limit=30&sortBy=SORT_INDEX&sortOrder=DECREASING&postcode={Uri.EscapeDataString(owner.Postcode)}" +
                SearchScheduler.BuildPriceRangeQueryParam(bucketMaxEuros);
            List<Listing> ads = await FetchListings(url, $"cat|{feedKey}|{owner.Postcode}|max:{bucketMaxEuros}", bypassCache: true, requestKind: "firehose");
            totalAdsInCat = ads.Count;

            // Self-check: warn on Telegram if >50% of ads come from another category (API parameter drift)
            parserHealth.CheckSubcategoryMatch(feedKey, bucket.L2SubCategory, ads);

            foreach (Listing ad in ads)
            {
                long idNumber = 0;
                bool hasNum = ad.Id.Length > 1 && long.TryParse(ad.Id.AsSpan(1), out idNumber);
                if (hasNum && idNumber > highest)
                {
                    highest = idNumber;
                }

                bool isOld = quiet || (hasNum && idNumber <= newest);
                if (!ad.IsBumped)
                {
                    normalTotalInCat++;
                    if (!isOld)
                    {
                        normalNewInCat++;
                    }
                }

                foreach (var (u, catRules) in catUsers)
                {
                    List<string>? matchedKeys = null;
                    bool alreadySeen = isOld || u.HasSeen(ad.Id);

                    foreach (SearchRule rule in catRules)
                    {
                        if (rule.SubCategory != 0 && ad.CategoryId != 0 && ad.CategoryId != rule.SubCategory)
                        {
                            continue;
                        }

                        bool matchesRule = Filters.MatchesSearch(rule.Query, ad) ||
                                           ((rule.Defect || !Filters.QueryHasFaultWords(rule.Query)) &&
                                            Filters.MatchesTitle(rule.Query, ad.Title));
                        if (!matchesRule)
                        {
                            continue;
                        }

                        // Only mark History entries uncapped when no PriceCents cap was applied (DailyUncappedSurvey supplies uncapped medians)
                        double oldPrice = u.History.Remember(ad, rule.Key, uncapped: !bucketIsPriceCapped);
                        if (oldPrice > 0 && ad.Price > 0 && ad.Price <= oldPrice * 0.90)
                        {
                            ad.OldPrice = oldPrice;
                            await EnqueueAlert(u, ad, new List<string> { rule.Key }, "PRICE DROP", markDropCheckedOnSkip: true);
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

                    if (matchedKeys != null)
                    {
                        await EnqueueAlert(u, ad, matchedKeys);
                    }
                }
            }

            // Detect listings disappearing within 60 min ("probably sold") across active firehose users
            foreach (var (u, catRules) in catUsers)
            {
                u.SoldTracker.ObserveBatch(
                    $"cat:{feedKey}",
                    ads,
                    resolveSearchKey: item => catRules.FirstOrDefault(r =>
                        (r.SubCategory == 0 || item.CategoryId == 0 || item.CategoryId == r.SubCategory) &&
                        Filters.MatchesSearch(r.Query, item))?.Key ?? "",
                    wasAlertedCheck: id => u.HasSeen(id));
            }

            if (highest > 0)
            {
                lock (watermarkLock)
                {
                    newestIdPerCategory[feedKey] = highest;
                }
                SaveWatermarks();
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
            BotLog.Write($"Category {feedKey} marked BLIND ({normalTotalInCat}/{totalAdsInCat} normal ads, {BlindBucketTracker.BlindThreshold}x in a row — filled with DAGTOPPERs): switching its searches back to normal keyword polling.");
            foreach (var (u, catRules) in catUsers)
            {
                u.Scheduler.WakeUpSearches(catRules.Select(r => r.Key));
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await owner.Telegram.SendText(
                        $"🙈 <b>Blind category bucket ({WebUtility.HtmlEncode(feedKey)}):</b> only {normalTotalInCat}/{totalAdsInCat} normal ads ({BlindBucketTracker.BlindThreshold}× in a row — filled with DAGTOPPERs). Switched its searches back to normal keyword polling automatically.",
                        parseMode: "HTML",
                        silent: true);
                }
                catch (Exception ex)
                {
                    BotLog.Write($"Blind-bucket Telegram notification failed ({feedKey}): {ex.Message}");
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
            nextCategoryCheck[feedKey] = DateTime.Now.AddHours(6);
            return; // Interleave 1 firehose bucket per loop turn so keyword searches are never starved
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
            allSlow: allSlow);
        if (overflowed)
        {
            BotLog.Write($"Category {feedKey} overflowed ({normalNewInCat}/{normalTotalInCat} normal ads new) — checking sooner ({waitSec:0}s).");
        }

        categoryWaitSeconds[feedKey] = waitSec;
        nextCategoryCheck[feedKey] = DateTime.Now.AddSeconds(SearchScheduler.ApplyJitter(waitSec));
        return; // Poll at most 1 due firehose bucket per turn, interleaving 1:1 with keyword/grouped slots
    }
}

// Uncapped market price survey for auto-pricing: runs daily while a search has <15 uncapped samples,
// then keeps refreshing weekly regardless of sample count so market medians stay fresh and never drift downward.
async Task CheckDailyUncappedSurvey()
{
    if (DateTime.Now - lastUncappedSurvey < TimeSpan.FromMinutes(20) || DateTime.Now < limiter.PausedUntil)
    {
        return;
    }

    foreach (UserSession u in userManager.AllUsers)
    {
        if (u.Paused || !u.OnboardingComplete)
        {
            continue;
        }

        foreach (SearchRule rule in u.SearchList.GetRulesSnapshot())
        {
            if (rule.Locked || rule.MaxPrice <= 0)
            {
                continue;
            }

            u.History.MarketMedian(rule.Key, rule.SubCategory, 15, out int existingSamples);
            TimeSpan cadence = existingSamples < 15 ? TimeSpan.FromHours(24) : TimeSpan.FromDays(7);
            string surveyKey = $"{u.ChatId}|{rule.Key}";
            if (lastSurveyPerRule.TryGetValue(surveyKey, out DateTime prevSurvey) &&
                DateTime.Now - prevSurvey < cadence)
            {
                continue;
            }

            lastUncappedSurvey = DateTime.Now;
            lastSurveyPerRule[surveyKey] = DateTime.Now;

            try
            {
                string url =
                    $"https://www.marktplaats.nl/lrp/api/search?query={Uri.EscapeDataString(rule.Query)}&limit=30&sortBy=SORT_INDEX&sortOrder=DECREASING&postcode={Uri.EscapeDataString(u.Postcode)}";
                if (rule.Category != "") url += $"&l1CategoryId={rule.Category}";
                if (rule.SubCategory != 0) url += $"&l2CategoryIds={rule.SubCategory}";

                List<Listing> ads = await FetchListings(url, $"survey|{rule.Key}|{u.Postcode}", requestKind: "survey");
                foreach (Listing ad in ads)
                {
                    if (ad.Price >= 15 && Filters.MatchesTitle(rule.Query, ad.Title))
                    {
                        u.History.Remember(ad, rule.Key, uncapped: true);
                    }
                }
                u.History.SaveIfNeeded();
            }
            catch (Exception ex)
            {
                BotLog.Write($"Uncapped price survey failed for '{rule.Query}': {ex.Message}");
            }

            return; // At most one survey fetch per 20 minutes
        }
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
        if (u.Paused || !u.OnboardingComplete || !isEnabled(u.Settings))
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
                    EbayAuctionHours = r.EbayAuctionHours
                };
            }
            else
            {
                bool anyUnlimited = existing.MaxPrice <= 0 || effMax <= 0;
                existing.MaxPrice = anyUnlimited ? 0 : Math.Max(existing.MaxPrice, effMax);
                existing.Urgent = existing.Urgent || r.Urgent;
                existing.Slow = !existing.Urgent && existing.Slow && r.Slow;
                existing.EbayAuctionHours = Math.Max(existing.EbayAuctionHours, r.EbayAuctionHours);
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
        (_, ad, r) => r.Ebay && (!r.EbayAuction || ad.IsAuction) && Filters.MatchesSearch(r.Query, ad),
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

            await CheckCategoryFirehose();
            await CheckDailyUncappedSurvey();
            await CheckNextWatchedListing();

            var (activeUser, slot) = PickNextDueSlot();
            if (activeUser == null || slot == null)
            {
                await Task.Delay(1000);
                continue;
            }

            long newest = activeUser.GetWatermark(slot.SlotKey);
            bool quiet = newest <= 0;
            bool foundNew = false;

            try
            {
                int slotMaxEuros = SearchScheduler.ComputeApiMaxPriceEuros(
                    slot.Rules.Select(r => (r, activeUser.AutoPrices.GetEffectiveMaxPrice(r))));
                string url =
                    $"https://www.marktplaats.nl/lrp/api/search?query={Uri.EscapeDataString(slot.FetchQuery)}&limit=30&sortBy=SORT_INDEX&sortOrder=DECREASING&postcode={Uri.EscapeDataString(activeUser.Postcode)}";
                if (slot.Category != "")
                {
                    url += $"&l1CategoryId={slot.Category}";
                }
                if (slot.SubCategory != 0)
                {
                    url += $"&l2CategoryIds={slot.SubCategory}";
                }
                url += SearchScheduler.BuildPriceRangeQueryParam(slotMaxEuros);

                string cacheKey = $"{slot.FetchQuery.ToLowerInvariant()}|{slot.Category}|{slot.SubCategory}|{activeUser.Postcode}|max:{slotMaxEuros}";
                List<Listing> ads = await FetchListings(url, cacheKey, requestKind: "keyword");
                activeUser.ChecksDone++;
                activeUser.Digest.RecordCheck();
                foreach (SearchRule memberRule in slot.Rules)
                {
                    activeUser.Stats.RecordCheck(memberRule.Key);
                }

                if (slot.IsGrouped)
                {
                    activeUser.SoldTracker.ObserveBatch(
                        $"slot:{slot.SlotKey}",
                        ads,
                        item => slot.Rules.FirstOrDefault(r => Filters.MatchesSearch(r.Query, item))?.Key ?? "",
                        id => activeUser.HasSeen(id));
                }
                else
                {
                    string singleKey = slot.Rules[0].Key;
                    activeUser.SoldTracker.ObserveBatch($"search:{singleKey}", ads, _ => singleKey, id => activeUser.HasSeen(id));
                }

                long highestThisCheck = newest;
                int normalAdsInSlot = 0;

                foreach (Listing ad in ads)
                {
                    if (!ad.IsBumped)
                    {
                        normalAdsInSlot++;
                    }

                    long idNumber = 0;
                    bool hasNumericId = ad.Id.Length > 1 && long.TryParse(ad.Id.AsSpan(1), out idNumber);
                    if (hasNumericId && idNumber > highestThisCheck)
                    {
                        highestThisCheck = idNumber;
                    }

                    bool isOld = quiet || (hasNumericId ? idNumber <= newest : activeUser.HasSeen(ad.Id));

                    if (!slot.IsGrouped)
                    {
                        SearchRule rule = slot.Rules[0];
                        double oldPrice = activeUser.History.Remember(ad, rule.Key);
                        if (oldPrice > 0 && ad.Price > 0 && ad.Price <= oldPrice * 0.90)
                        {
                            ad.OldPrice = oldPrice;
                            await EnqueueAlert(activeUser, ad, new List<string> { rule.Key }, "PRICE DROP", markDropCheckedOnSkip: true);
                            continue;
                        }

                        if (isOld)
                        {
                            continue;
                        }

                        foundNew = true;
                        activeUser.Stats.RecordNew(rule.Key);
                        await EnqueueAlert(activeUser, ad, new List<string> { rule.Key });
                    }
                    else
                    {
                        List<string>? matchedNewKeys = null;
                        foreach (SearchRule memberRule in slot.Rules)
                        {
                            bool matchesMember = Filters.MatchesSearch(memberRule.Query, ad) ||
                                                 ((memberRule.Defect || !Filters.QueryHasFaultWords(memberRule.Query)) &&
                                                  Filters.MatchesTitle(memberRule.Query, ad.Title));
                            if (!matchesMember)
                            {
                                continue;
                            }

                            double oldPrice = activeUser.History.Remember(ad, memberRule.Key);
                            if (oldPrice > 0 && ad.Price > 0 && ad.Price <= oldPrice * 0.90)
                            {
                                ad.OldPrice = oldPrice;
                                await EnqueueAlert(activeUser, ad, new List<string> { memberRule.Key }, "PRICE DROP", markDropCheckedOnSkip: true);
                                continue;
                            }

                            if (isOld || activeUser.HasSeen(ad.Id))
                            {
                                continue;
                            }

                            foundNew = true;
                            activeUser.Stats.RecordNew(memberRule.Key);
                            matchedNewKeys ??= new List<string>();
                            matchedNewKeys.Add(memberRule.Key);
                        }

                        if (matchedNewKeys != null)
                        {
                            await EnqueueAlert(activeUser, ad, matchedNewKeys);
                        }
                    }
                }

                // Self-healing: if a grouped root query is ever flooded with DAGTOPPERs (<3 normal ads 3x in a row),
                // mark that group key blind so PlanKeywordSlots automatically splits its rules back to individual queries.
                if (slot.IsGrouped)
                {
                    blindBuckets.RecordBatch(slot.SlotKey, normalAdsInSlot, ads.Count, out bool groupMarkedBlind, out _);
                    if (groupMarkedBlind)
                    {
                        BotLog.Write($"Grouped slot '{slot.SlotKey}' marked blind ({normalAdsInSlot}/{ads.Count} normal) — splitting back to individual searches.");
                        activeUser.Scheduler.WakeUpSearches(slot.Rules.Select(r => r.Key));
                    }
                }

                if (highestThisCheck > 0)
                {
                    activeUser.SetWatermark(slot.SlotKey, highestThisCheck);
                    SaveWatermarks();
                }

                activeUser.History.SaveIfNeeded();
                activeUser.Stats.SaveIfNeeded();
            }
            catch (Exception ex)
            {
                await HandleError(slot.FetchQuery, ex);
            }

            activeUser.Scheduler.Done(slot.SlotKey, foundNew, slot.Urgent, Filters.IsNight(activeUser.Settings), quiet, slot.CoveredByFirehose, slow: slot.Slow);
            await Task.Delay(250);
        }
        catch (Exception ex)
        {
            BotLog.Write($"Marktplaats loop error (bot keeps running): {ex}");
            await Task.Delay(5000);
        }
    }
});

Task[] alertWorkers = Enumerable.Range(1, 3).Select(RunAlertWorkerAsync).ToArray();
await Task.WhenAll(alertWorkers.Concat(new[] { telegramLoop, maintenanceLoop, ebayLoop, extraSourcesLoop, marktplaatsLoop }));
