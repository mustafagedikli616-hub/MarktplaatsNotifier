using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MarktplaatsNotifier;

// Polls eBay.de via the official eBay Browse API (Buy It Now, shipping to NL, newest first).
// Designed for parts/components searches flagged with 'ebay'; shipping cost is counted into ad.Price.
public class EbaySource
{
    private const string TokenEndpoint = "https://api.ebay.com/identity/v1/oauth2/token";
    private const string SearchEndpoint = "https://api.ebay.com/buy/browse/v1/item_summary/search";
    private const string BrowseScope = "https://api.ebay.com/oauth/api_scope";
    private const int DefaultMaxDailyCalls = 4500; // Safety cap under eBay's 5,000/day free Browse API quota (25s gap = max ~3,456/day)

    private string clientId;
    private string clientSecret;
    private readonly int maxDailyCalls;
    private readonly object stateLock = new object();

    private string accessToken = "";
    private DateTime tokenExpiresAt = DateTime.MinValue;
    private DateTime lastFetch = DateTime.MinValue;
    private DateTime blockedUntil = DateTime.MinValue;
    private DateOnly callsDate = DateOnly.FromDateTime(DateTime.Now);
    private int callsToday = 0;

    private readonly Dictionary<string, DateTime> lastCheckPerQuery =
        new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> seenPerQuery =
        new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

    public bool IsConfigured => clientId != "" && clientSecret != "";

    // Masked App ID for status messages, e.g. "Mustafa-Mar…-PRD-1a2b".
    public string MaskedClientId => MaskKey(clientId);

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
                RolloverDayUnlocked();
                return callsToday;
            }
        }
    }

    public int MaxDailyCalls => maxDailyCalls;

    public EbaySource(string clientId, string clientSecret, int maxDailyCalls = DefaultMaxDailyCalls)
    {
        this.clientId = (clientId ?? "").Trim();
        this.clientSecret = (clientSecret ?? "").Trim();
        this.maxDailyCalls = Math.Max(100, maxDailyCalls);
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
        if (!IsConfigured || rules.Count == 0 || DateTime.Now < blockedUntil || DateTime.Now - lastFetch < minGlobalGap)
        {
            return ("", empty);
        }

        lock (stateLock)
        {
            RolloverDayUnlocked();
            if (callsToday >= maxDailyCalls)
            {
                return ("", empty);
            }
        }

        SearchRule? picked = PickDueRule(rules, perQueryInterval);
        if (picked == null)
        {
            return ("", empty);
        }

        lastFetch = DateTime.Now;
        lastCheckPerQuery[picked.Query] = DateTime.Now;

        try
        {
            string? token = await GetAccessTokenAsync(client);
            if (string.IsNullOrEmpty(token))
            {
                return (picked.Query, empty);
            }

            string filter = "buyingOptions:{FIXED_PRICE},deliveryCountry:NL";
            if (picked.MaxPrice > 0)
            {
                filter += $",price:[..{picked.MaxPrice}],priceCurrency:EUR";
            }

            string url =
                $"{SearchEndpoint}?q={Uri.EscapeDataString(picked.Query)}&filter={Uri.EscapeDataString(filter)}&sort=newlyListed&limit=20";
            string ebayCategory = EbayCategoryFor(picked);
            if (ebayCategory != "")
            {
                url += $"&category_ids={ebayCategory}";
            }

            using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.TryAddWithoutValidation("X-EBAY-C-MARKETPLACE-ID", "EBAY_DE");
            req.Headers.TryAddWithoutValidation("Accept", "application/json");

            lock (stateLock)
            {
                RolloverDayUnlocked();
                callsToday++;
            }

            long reqStart = Environment.TickCount64;
            using HttpResponseMessage resp = await client.SendAsync(req);
            EventLog.Write("request", new
            {
                source = "eBay.de",
                kind = "search",
                status = (int)resp.StatusCode,
                ms = Environment.TickCount64 - reqStart
            });

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                accessToken = "";
                tokenExpiresAt = DateTime.MinValue;
                BotLog.Write("eBay.de OAuth token rejected (401); will refresh on next check.");
                return (picked.Query, empty);
            }

            if (resp.StatusCode == HttpStatusCode.TooManyRequests || resp.StatusCode == HttpStatusCode.Forbidden)
            {
                blockedUntil = DateTime.Now.AddMinutes(30);
                BotLog.Write($"eBay.de returned {(int)resp.StatusCode}: pausing eBay checks for 30 min.");
                return (picked.Query, empty);
            }

            if (!resp.IsSuccessStatusCode)
            {
                return (picked.Query, empty);
            }

            string json = await resp.Content.ReadAsStringAsync();
            List<Listing> parsed = ParseBrowseJson(json)
                .Where(ad => IsEuCountry(ad.CountryCode))
                .ToList();
            return (picked.Query, FilterNewForQuery(picked.Query, parsed));
        }
        catch (Exception ex)
        {
            BotLog.Write($"eBay.de fetch failed ({picked.Query}): {ex.Message}");
            return (picked.Query, empty);
        }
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

                if (!TryReadMoneyEur(item, "price", out double itemPrice) || itemPrice <= 0)
                {
                    continue;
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
                string priceText = shippingCost > 0
                    ? $"{Listing.FormatEuro(totalPrice)} ({Listing.FormatEuro(itemPrice)} + {Listing.FormatEuro(shippingCost)} verz.)"
                    : (hasShippingInfo ? $"{Listing.FormatEuro(itemPrice)} (gratis verz.)" : Listing.FormatEuro(itemPrice));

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

                ads.Add(new Listing
                {
                    Id = "ebay-" + cleanId,
                    Source = "eBay.de",
                    Title = title,
                    Description = condition != "" ? $"eBay.de Buy It Now · {condition}" : "eBay.de Buy It Now",
                    Price = totalPrice,
                    EstimatedShipping = shippingCost,
                    PriceType = "FIXED",
                    PriceText = priceText,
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
        if (accessToken != "" && DateTime.UtcNow < tokenExpiresAt)
        {
            return accessToken;
        }

        string basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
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
            blockedUntil = DateTime.Now.AddMinutes(15);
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

        accessToken = tok;
        tokenExpiresAt = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 120));
        return accessToken;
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
        ["356"] = "139971" // Spelcomputers (no subcategory, e.g. "nintendo switch") -> Konsolen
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

        return "";
    }

    private SearchRule? PickDueRule(IReadOnlyList<SearchRule> rules, TimeSpan perQueryInterval)
    {
        DateTime now = DateTime.Now;
        SearchRule? best = null;
        DateTime oldest = DateTime.MaxValue;

        foreach (SearchRule rule in rules)
        {
            DateTime last = lastCheckPerQuery.GetValueOrDefault(rule.Query, DateTime.MinValue);
            TimeSpan wait = rule.Urgent ? TimeSpan.FromSeconds(Math.Max(180, perQueryInterval.TotalSeconds / 2)) : perQueryInterval;
            if (now - last >= wait && last < oldest)
            {
                oldest = last;
                best = rule;
            }
        }

        return best;
    }

    private List<Listing> FilterNewForQuery(string query, List<Listing> parsed)
    {
        List<Listing> fresh = new List<Listing>();
        if (!seenPerQuery.TryGetValue(query, out HashSet<string>? seen))
        {
            seen = new HashSet<string>(parsed.Select(a => a.Id));
            seenPerQuery[query] = seen;
            return fresh;
        }

        foreach (Listing ad in parsed)
        {
            if (seen.Add(ad.Id))
            {
                fresh.Add(ad);
            }
        }

        if (seen.Count > 2000)
        {
            seen.Clear();
            foreach (Listing ad in parsed)
            {
                seen.Add(ad.Id);
            }
        }

        return fresh;
    }

    private void RolloverDayUnlocked()
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        if (today != callsDate)
        {
            callsDate = today;
            callsToday = 0;
        }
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
