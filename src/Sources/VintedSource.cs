using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

// Polls Vinted.nl SSR catalog sorted by newest first in slow round-robin across active searches.
public class VintedSource : IListingSource
{
    public string Name => "Vinted";
    public bool IsEnabledFor(BotSettings settings) => settings.EnableVinted;
    public string HealthSummary => DateTime.Now < blockedUntil
        ? $"paused until {blockedUntil:HH:mm}"
        : (Throttler?.IsCoolingDown(Name) == true ? "throttled" : "OK");

    public ParserHealthMonitor? Health { get; set; }
    public DomainThrottler? Throttler { get; set; }

    private static readonly Regex CardIdRegex = new Regex(
        @"data-testid=""product-item-id-(\d+)""",
        RegexOptions.Compiled);

    // Adaptive fallback when Vinted renames data-testid attributes: recovers items from embedded SSR JSON blocks
    private static readonly Regex EmbeddedJsonItemRegex = new Regex(
        @"""id""\s*:\s*(\d{7,14})\s*,[^{}]{0,600}?""title""\s*:\s*""([^""\\]*(?:\\.[^""\\]*)*)""[^{}]{0,600}?""price""\s*:\s*(?:\{\s*""amount""\s*:\s*""([\d.,]+)""|""([\d.,]+)""|(\d+(?:\.\d+)?))",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex EuroPriceRegex = new Regex(
        @"(?<![\d.,])(\d{1,3}(?:[.,]\d{3})+|\d{1,5})(?:[.,](\d{2}))?\s*€",
        RegexOptions.Compiled);

    private static readonly Regex BrandRegex = new Regex(
        @",\s*Merk:\s*([^,]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex StateRegex = new Regex(
        @",\s*Staat:\s*([^,]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Matches both plain JSON ("country_iso_code":"NL") and Next.js RSC escaped JSON (\"country_iso_code\":\"NL\")
    private static readonly Regex CountryCodeRegex = new Regex(
        @"\\?""(?:country_iso_code|country_code)\\?""\s*:\s*\\?""([A-Z]{2})\\?""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex CountryTitleRegex = new Regex(
        @"\\?""(?:country_title_local|country_title)\\?""\s*:\s*\\?""([^""\\]+)\\?""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // High-confidence non-NL/BE listing markers so we can skip obvious FR/ES/IT/PT/PL ads without fetching item HTML
    private static readonly (string Lang, Regex Pattern)[] ForeignLanguageMarkers =
    {
        ("FR", new Regex(@"\b(?:comme neuf|tr[eè]s bon [eé]tat|en bon [eé]tat|bon [eé]tat|[eé]tat neuf|fonctionne parfaitement|jamais utilis[eé]|bo[iî]te d['’]origine|pour pi[eè]ces|ne s['’]allume plus|avec chargeur|sans chargeur|manette|vends|vend)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("ES", new Regex(@"\b(?:vendo|en perfecto estado|muy buen estado|buen estado|como nuevo|sin usar|funciona perfectamente|para piezas|con caja|pantalla rota)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("IT", new Regex(@"\b(?:ottime condizioni|buone condizioni|come nuovo|perfettamente funzionante|senza scatola|per pezzi|non si accende)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("PT", new Regex(@"\b(?:como novo|bom estado|a funcionar|sem caixa)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("PL", new Regex(@"\b(?:stan bardzo dobry|stan idealny|w pe[lł]ni sprawny|uszkodzony)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase))
    };

    private DateTime lastFetch = DateTime.MinValue;
    private DateTime blockedUntil = DateTime.MinValue;
    private readonly Dictionary<string, DateTime> lastCheckPerQuery = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
    // Per-search memory of returned IDs; persisted by Program so restarts don't go quiet.
    public QuerySeenCache Seen { get; } = new QuerySeenCache();
    private readonly object countryCacheLock = new object();
    private readonly Dictionary<string, string> itemCountryCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim itemFetchGate = new SemaphoreSlim(1, 1);
    private DateTime lastItemFetch = DateTime.MinValue;

    // French ("FR") can belong to Belgian (Walloon, BE) sellers, so only definitely non-NL/BE languages
    // (ES, IT, PT, PL) should be pre-skipped before checking the item page country.
    public static bool IsDefinitelyNonNlBeLanguage(string langCode) =>
        !string.IsNullOrWhiteSpace(langCode) &&
        !langCode.Equals("FR", StringComparison.OrdinalIgnoreCase);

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
        if (rules.Count == 0 || DateTime.Now < blockedUntil || Throttler?.IsCoolingDown(Name) == true || DateTime.Now - lastFetch < effectiveGap)
        {
            return ("", empty);
        }

        SearchRule? picked = PickDueRule(rules, perQueryInterval);
        if (picked == null)
        {
            return ("", empty);
        }

        lastFetch = DateTime.Now;
        lastCheckPerQuery[picked.Query] = DateTime.Now;

        string url =
            $"https://www.vinted.nl/catalog?search_text={Uri.EscapeDataString(picked.Query)}&order=newest_first";
        if (picked.MaxPrice > 0)
        {
            url += $"&price_to={picked.MaxPrice}";
        }

        try
        {
            Stopwatch sw = Stopwatch.StartNew();
            using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            req.Headers.TryAddWithoutValidation("Accept-Language", "nl-NL,nl;q=0.9,en;q=0.8");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.vinted.nl/");

            using HttpResponseMessage resp = await client.SendAsync(req);
            sw.Stop();
            if (resp.StatusCode == HttpStatusCode.Forbidden || resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                Throttler?.RecordFailure(Name, (int)resp.StatusCode);
                blockedUntil = DateTime.Now.AddMinutes(30);
                BotLog.Write($"Vinted.nl returned {(int)resp.StatusCode}: pausing Vinted checks for 30 min.");
                return (picked.Query, empty);
            }

            if (!resp.IsSuccessStatusCode)
            {
                Throttler?.RecordFailure(Name, (int)resp.StatusCode);
                return (picked.Query, empty);
            }

            Throttler?.RecordSuccess(Name, sw.ElapsedMilliseconds);
            string html = await resp.Content.ReadAsStringAsync();
            List<Listing> parsed = ParseHtml(html);
            Health?.RecordParse(Name, (int)resp.StatusCode, html.Length, parsed.Count, html);
            return (picked.Query, FilterNewForQuery(picked.Query, parsed));
        }
        catch (Exception ex)
        {
            BotLog.Write($"Vinted.nl fetch failed ({picked.Query}): {ex.Message}");
            return (picked.Query, empty);
        }
    }

    public static List<Listing> ParseHtml(string html)
    {
        List<Listing> ads = new List<Listing>();
        HashSet<string> batchIds = new HashSet<string>();

        foreach (Match idMatch in CardIdRegex.Matches(html))
        {
            string itemId = idMatch.Groups[1].Value;
            if (!batchIds.Add(itemId))
            {
                continue;
            }

            int start = idMatch.Index;
            int len = Math.Min(3500, html.Length - start);
            string chunk = html.Substring(start, len);

            Match imgMatch = Regex.Match(
                chunk,
                $@"<img\s+[^>]*src=""([^""]+)""[^>]*alt=""([^""]+)""[^>]*data-testid=""product-item-id-{itemId}--image--img""",
                RegexOptions.IgnoreCase);

            if (!imgMatch.Success)
            {
                imgMatch = Regex.Match(
                    chunk,
                    $@"<img\s+[^>]*alt=""([^""]+)""[^>]*src=""([^""]+)""[^>]*data-testid=""product-item-id-{itemId}--image--img""",
                    RegexOptions.IgnoreCase);
            }

            Match hrefMatch = Regex.Match(
                chunk,
                $@"<a\s+[^>]*href=""(/items/{itemId}[^""?]*)[^""]*""[^>]*data-testid=""product-item-id-{itemId}--overlay-link""",
                RegexOptions.IgnoreCase);

            if (!imgMatch.Success || !hrefMatch.Success)
            {
                continue;
            }

            bool srcFirst = imgMatch.Value.IndexOf("src=", StringComparison.OrdinalIgnoreCase) <
                            imgMatch.Value.IndexOf("alt=", StringComparison.OrdinalIgnoreCase);
            string photo = WebUtility.HtmlDecode(srcFirst ? imgMatch.Groups[1].Value : imgMatch.Groups[2].Value).Trim();
            string alt = WebUtility.HtmlDecode(srcFirst ? imgMatch.Groups[2].Value : imgMatch.Groups[1].Value).Trim();
            string href = WebUtility.HtmlDecode(hrefMatch.Groups[1].Value).Trim();

            if (alt == "")
            {
                continue;
            }

            // Typical Vinted NL alt: "Vendo nintendo switch, Merk: Nintendo, Staat: Heel goed, 100.00 €, 105.70 €"
            string title = alt;
            int cut = alt.IndexOf(", Merk:", StringComparison.OrdinalIgnoreCase);
            if (cut < 0)
            {
                cut = alt.IndexOf(", Staat:", StringComparison.OrdinalIgnoreCase);
            }
            if (cut > 0)
            {
                title = alt.Substring(0, cut).Trim();
            }
            else
            {
                Match firstPrice = EuroPriceRegex.Match(alt);
                if (firstPrice.Success && firstPrice.Index > 2)
                {
                    title = alt.Substring(0, firstPrice.Index).Trim().TrimEnd(',');
                }
            }

            if (title == "")
            {
                continue;
            }

            string brand = "";
            Match bm = BrandRegex.Match(alt);
            if (bm.Success)
            {
                brand = bm.Groups[1].Value.Trim();
            }

            string condition = "";
            Match sm = StateRegex.Match(alt);
            if (sm.Success)
            {
                condition = sm.Groups[1].Value.Trim();
            }

            MatchCollection prices = EuroPriceRegex.Matches(alt);
            double price = 0;
            double totalWithProtection = 0;
            if (prices.Count >= 2)
            {
                price = ParseEuroMatch(prices[prices.Count - 2]);
                totalWithProtection = ParseEuroMatch(prices[prices.Count - 1]);
            }
            else if (prices.Count == 1)
            {
                price = ParseEuroMatch(prices[0]);
            }

            List<string> descParts = new List<string>();
            if (brand != "") descParts.Add($"Merk: {brand}");
            if (condition != "") descParts.Add($"Staat: {condition}");
            if (totalWithProtection > price && price > 0)
            {
                descParts.Add($"Incl. kopersbescherming: {Listing.FormatEuro(totalWithProtection)}");
            }

            ads.Add(new Listing
            {
                Id = "vinted-" + itemId,
                Source = "Vinted",
                Title = title,
                Description = string.Join(" · ", descParts),
                Price = price,
                EstimatedShipping = totalWithProtection > price ? Math.Round(totalWithProtection - price + 3.99, 2) : 4.50,
                PriceType = "FIXED",
                PriceText = price > 0 ? Listing.FormatEuro(price) : "Vinted",
                Condition = condition,
                CountryCode = ParseItemCountryFromHtml(chunk),
                City = "Vinted EU",
                Delivery = "Verzenden via Vinted",
                CanShip = true,
                SellerName = "Vinted seller",
                SellerType = "CONSUMER",
                Photo = photo,
                PhotoCount = photo != "" ? 1 : 0,
                Link = "https://www.vinted.nl" + href
            });
        }

        // Adaptive fallback: if Vinted renamed data-testid="product-item-id-..." attributes,
        // recover items from embedded SSR JSON blocks without external dependencies.
        if (ads.Count == 0 && !string.IsNullOrEmpty(html))
        {
            string normalized = html.Replace("\\\"", "\"");
            foreach (Match m in EmbeddedJsonItemRegex.Matches(normalized))
            {
                string itemId = m.Groups[1].Value;
                if (!batchIds.Add(itemId))
                {
                    continue;
                }

                string title = WebUtility.HtmlDecode(Regex.Unescape(m.Groups[2].Value)).Trim();
                if (title.Length < 2)
                {
                    continue;
                }

                string priceStr = m.Groups[3].Success ? m.Groups[3].Value
                    : m.Groups[4].Success ? m.Groups[4].Value
                    : m.Groups[5].Value;
                double.TryParse(priceStr.Replace(",", "."), NumberStyles.Float, CultureInfo.InvariantCulture, out double price);
                if (price <= 0)
                {
                    continue;
                }

                int ctxStart = m.Index;
                string ctx = normalized.Substring(ctxStart, Math.Min(1200, normalized.Length - ctxStart));
                string country = ParseItemCountryFromHtml(ctx);

                ads.Add(new Listing
                {
                    Id = "vinted-" + itemId,
                    Source = "Vinted",
                    Title = title,
                    Description = "Vinted (adaptive SSR JSON fallback)",
                    Price = price,
                    EstimatedShipping = 4.50,
                    PriceType = "FIXED",
                    PriceText = Listing.FormatEuro(price),
                    CountryCode = country,
                    City = "Vinted EU",
                    Delivery = "Verzenden via Vinted",
                    CanShip = true,
                    SellerName = "Vinted seller",
                    SellerType = "CONSUMER",
                    Link = $"https://www.vinted.nl/items/{itemId}",
                    UsedFallbackParse = true,
                    FallbackParseNote = "SSR JSON fallback"
                });
            }

            if (ads.Count > 0)
            {
                AdaptiveHtmlExtractor.NotifyFallbackUsed("Vinted", "embedded SSR JSON");
            }
        }

        return ads;
    }

    public static bool IsNlOrBe(string countryCode)
    {
        return countryCode.Equals("NL", StringComparison.OrdinalIgnoreCase) ||
               countryCode.Equals("BE", StringComparison.OrdinalIgnoreCase);
    }

    // Cheap pre-filter before fetching Vinted item HTML: flags obvious FR/ES/IT/PT/PL listings by title/description phrasing.
    public static string DetectNonNlBeLanguage(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        foreach (var (lang, pattern) in ForeignLanguageMarkers)
        {
            if (pattern.IsMatch(text))
            {
                return lang;
            }
        }

        return "";
    }

    public static string ParseItemCountryFromHtml(string html)
    {
        if (string.IsNullOrEmpty(html))
        {
            return "";
        }

        Match codeMatch = CountryCodeRegex.Match(html);
        if (codeMatch.Success)
        {
            return codeMatch.Groups[1].Value.ToUpperInvariant();
        }

        Match titleMatch = CountryTitleRegex.Match(html);
        if (titleMatch.Success)
        {
            string title = titleMatch.Groups[1].Value.Trim().ToLowerInvariant();
            if (title.Contains("nederland") || title.Contains("netherlands")) return "NL";
            if (title.Contains("belgi")) return "BE";
            if (title.Contains("france") || title.Contains("frankrijk")) return "FR";
            if (title.Contains("ital")) return "IT";
            if (title.Contains("esp") || title.Contains("spanje") || title.Contains("spain")) return "ES";
            if (title.Contains("portug")) return "PT";
            if (title.Contains("deutsch") || title.Contains("duits") || title.Contains("germany")) return "DE";
            if (title.Contains("pol")) return "PL";
        }

        return "";
    }

    public async Task<string> FetchItemCountryAsync(HttpClient client, string itemId, string itemUrl)
    {
        lock (countryCacheLock)
        {
            if (itemCountryCache.TryGetValue(itemId, out string? cached))
            {
                return cached;
            }
        }

        if (DateTime.Now < blockedUntil || Throttler?.IsCoolingDown(Name) == true || string.IsNullOrWhiteSpace(itemUrl))
        {
            return "";
        }

        await itemFetchGate.WaitAsync();
        try
        {
            lock (countryCacheLock)
            {
                if (itemCountryCache.TryGetValue(itemId, out string? cachedAfterWait))
                {
                    return cachedAfterWait;
                }
            }

            if (DateTime.Now < blockedUntil || Throttler?.IsCoolingDown(Name) == true)
            {
                return "";
            }

            int minGapMs = Math.Max(1500, Math.Min(8000, (Throttler?.GetDelayMs(Name) ?? 1500) / 4));
            double elapsedSinceLast = (DateTime.Now - lastItemFetch).TotalMilliseconds;
            if (elapsedSinceLast < minGapMs)
            {
                await Task.Delay((int)(minGapMs - elapsedSinceLast));
            }
            lastItemFetch = DateTime.Now;

            Stopwatch sw = Stopwatch.StartNew();
            using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Get, itemUrl);
            req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            req.Headers.TryAddWithoutValidation("Accept-Language", "nl-NL,nl;q=0.9,en;q=0.8");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.vinted.nl/");

            using HttpResponseMessage resp = await client.SendAsync(req);
            sw.Stop();
            EventLog.Write("request", new
            {
                source = Name,
                kind = "item_country",
                status = (int)resp.StatusCode,
                ms = sw.ElapsedMilliseconds
            });

            if (resp.StatusCode == HttpStatusCode.Forbidden || resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                Throttler?.RecordFailure(Name, (int)resp.StatusCode);
                blockedUntil = DateTime.Now.AddMinutes(30);
                return "";
            }

            if (!resp.IsSuccessStatusCode)
            {
                Throttler?.RecordFailure(Name, (int)resp.StatusCode);
                return "";
            }

            Throttler?.RecordSuccess(Name, sw.ElapsedMilliseconds);
            string html = await resp.Content.ReadAsStringAsync();
            string country = ParseItemCountryFromHtml(html);
            if (country != "")
            {
                lock (countryCacheLock)
                {
                    if (itemCountryCache.Count > 2000)
                    {
                        itemCountryCache.Clear();
                    }
                    itemCountryCache[itemId] = country;
                }
            }
            return country;
        }
        catch
        {
            return "";
        }
        finally
        {
            itemFetchGate.Release();
        }
    }

    private SearchRule? PickDueRule(IReadOnlyList<SearchRule> rules, TimeSpan perQueryInterval)
    {
        DateTime now = DateTime.Now;
        SearchRule? best = null;
        DateTime oldest = DateTime.MaxValue;

        foreach (SearchRule rule in rules)
        {
            DateTime last = lastCheckPerQuery.GetValueOrDefault(rule.Query, DateTime.MinValue);
            TimeSpan wait = rule.Urgent ? TimeSpan.FromSeconds(Math.Max(120, perQueryInterval.TotalSeconds / 2)) : perQueryInterval;
            if (now - last >= wait && last < oldest)
            {
                oldest = last;
                best = rule;
            }
        }

        return best;
    }

    private List<Listing> FilterNewForQuery(string query, List<Listing> parsed) => Seen.FilterNew(query, parsed);

    private static double ParseEuroMatch(Match m)
    {
        string cleanEuros = m.Groups[1].Value.Replace(".", "").Replace(",", "");
        if (!int.TryParse(cleanEuros, NumberStyles.Integer, CultureInfo.InvariantCulture, out int euros))
        {
            return 0;
        }

        double val = euros;
        if (m.Groups[2].Success && int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cents))
        {
            val += cents / 100.0;
        }

        return val;
    }
}
