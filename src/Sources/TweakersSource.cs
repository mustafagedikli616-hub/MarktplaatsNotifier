using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace MarktplaatsNotifier;

// Polls Tweakers Vraag & Aanbod RSS feed as a second listing source for PC hardware, monitors, and consoles.
public class TweakersSource : IListingSource
{
    public string Name => "Tweakers";
    public bool IsEnabledFor(BotSettings settings) => settings.EnableTweakers;
    public string HealthSummary => DateTime.Now < blockedUntil
        ? $"paused until {blockedUntil:HH:mm}"
        : (Throttler?.IsCoolingDown(Name) == true ? "throttled" : "OK");

    public ParserHealthMonitor? Health { get; set; }
    public DomainThrottler? Throttler { get; set; }
    private static readonly string[] FeedUrls =
    {
        "https://tweakers.net/feeds/va/aanbod.xml",
        "https://tweakers.net/feeds/va.xml"
    };

    private static readonly Regex PriceRegex = new Regex(
        @"€\s*(\d{1,3}(?:\.\d{3})+|\d{1,5})(?!\d)(?:[.,](\d{2}|-)(?!\d))?",
        RegexOptions.Compiled);

    private static readonly Regex IdRegex = new Regex(
        @"/aanbod/(\d+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex HtmlTags = new Regex("<[^>]+>", RegexOptions.Compiled);

    private DateTime lastFetch = DateTime.MinValue;
    private DateTime blockedUntil = DateTime.MinValue;
    private bool firstRunDone = false;
    private readonly HashSet<string> seenFeedIds = new HashSet<string>();

    public int Consecutive403s { get; private set; }

    public void ResetBlockCounter()
    {
        Consecutive403s = 0;
        blockedUntil = DateTime.MinValue;
    }

    public async Task<List<Listing>> FetchNewIfDueAsync(HttpClient client, TimeSpan interval)
    {
        List<Listing> result = new List<Listing>();
        TimeSpan effectiveInterval = Throttler != null
            ? TimeSpan.FromMilliseconds(Math.Max(interval.TotalMilliseconds, Throttler.GetDelayMs(Name)))
            : interval;
        if (DateTime.Now < blockedUntil || Throttler?.IsCoolingDown(Name) == true || DateTime.Now - lastFetch < effectiveInterval)
        {
            return result;
        }

        lastFetch = DateTime.Now;
        string xml = "";

        foreach (string url in FeedUrls)
        {
            try
            {
                Stopwatch sw = Stopwatch.StartNew();
                using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("Accept", "application/rss+xml, application/xml, text/xml, */*");
                using HttpResponseMessage resp = await client.SendAsync(req);
                sw.Stop();
                if (resp.StatusCode == HttpStatusCode.Forbidden || resp.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    Throttler?.RecordFailure(Name, (int)resp.StatusCode);
                    if (resp.StatusCode == HttpStatusCode.Forbidden)
                    {
                        Consecutive403s++;
                    }
                    blockedUntil = DateTime.Now.AddMinutes(30);
                    BotLog.Write($"Tweakers RSS returned {(int)resp.StatusCode}: pausing Tweakers checks for 30 min.");
                    return result;
                }

                if (resp.IsSuccessStatusCode)
                {
                    Throttler?.RecordSuccess(Name, sw.ElapsedMilliseconds);
                    string body = await resp.Content.ReadAsStringAsync();
                    if (body.Contains("<rss", StringComparison.OrdinalIgnoreCase) ||
                        body.Contains("<feed", StringComparison.OrdinalIgnoreCase))
                    {
                        Consecutive403s = 0;
                        xml = body;
                        break;
                    }
                }
                else
                {
                    Throttler?.RecordFailure(Name, (int)resp.StatusCode);
                }
            }
            catch (Exception ex)
            {
                BotLog.Write($"Tweakers RSS fetch failed ({url}): {ex.Message}");
            }
        }

        if (xml == "")
        {
            return result;
        }

        List<Listing> parsed = ParseRss(xml);
        Health?.RecordParse(Name, 200, xml.Length, parsed.Count, xml);
        if (!firstRunDone)
        {
            // Quiet first pass so startup doesn't flood with old Tweakers ads
            foreach (Listing ad in parsed)
            {
                seenFeedIds.Add(ad.Id);
            }
            firstRunDone = true;
            BotLog.Write($"Tweakers V&A: baseline remembered ({parsed.Count} listings).");
            return result;
        }

        foreach (Listing ad in parsed)
        {
            if (seenFeedIds.Add(ad.Id))
            {
                result.Add(ad);
            }
        }

        if (seenFeedIds.Count > 5000)
        {
            seenFeedIds.Clear();
            foreach (Listing ad in parsed)
            {
                seenFeedIds.Add(ad.Id);
            }
        }

        return result;
    }

    public static List<Listing> ParseRss(string xml)
    {
        List<Listing> ads = new List<Listing>();
        try
        {
            XDocument doc = XDocument.Parse(xml);
            foreach (XElement item in doc.Descendants("item"))
            {
                string title = WebUtility.HtmlDecode((item.Element("title")?.Value ?? "").Trim());
                string link = (item.Element("link")?.Value ?? "").Trim();
                string rawDesc = item.Element("description")?.Value ?? "";
                string desc = WebUtility.HtmlDecode(HtmlTags.Replace(rawDesc, " ")).Trim();
                string pubDate = (item.Element("pubDate")?.Value ?? "").Trim();
                string guid = (item.Element("guid")?.Value ?? link).Trim();

                if (title == "" || link == "")
                {
                    continue;
                }

                // Skip "Vraag" / "Gevraagd" (wanted) ads on Tweakers and strip leading "A: " prefix
                if (title.StartsWith("Gevraagd:", StringComparison.OrdinalIgnoreCase) ||
                    title.StartsWith("V:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (title.StartsWith("A:", StringComparison.OrdinalIgnoreCase))
                {
                    title = title.Substring(2).Trim();
                }

                Match idMatch = IdRegex.Match(link);
                string id = idMatch.Success
                    ? "tw" + idMatch.Groups[1].Value
                    : "tw" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(guid)))[..12].ToLowerInvariant();

                double price = ExtractPrice(title + " " + desc);
                DateTime postedAt = DateTime.MinValue;
                if (DateTimeOffset.TryParse(pubDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset dto))
                {
                    postedAt = dto.LocalDateTime;
                }

                ads.Add(new Listing
                {
                    Id = id,
                    Source = "Tweakers",
                    Title = title,
                    Description = desc,
                    Price = price,
                    PriceType = price > 0 ? "FIXED" : "FAST_BID",
                    PriceText = price > 0 ? Listing.FormatEuro(price) : "Bieden",
                    City = "Tweakers V&A",
                    Delivery = "Verzenden / Ophalen",
                    CanShip = true,
                    SellerName = "Tweakers member",
                    SellerType = "CONSUMER",
                    PostedAt = postedAt,
                    Date = pubDate,
                    Link = link
                });
            }
        }
        catch (Exception ex)
        {
            BotLog.Write($"Couldn't parse Tweakers RSS: {ex.Message}");
        }

        return ads;
    }

    private static double ExtractPrice(string text)
    {
        Match m = PriceRegex.Match(text);
        string cleanEuros = m.Success ? m.Groups[1].Value.Replace(".", "") : "";
        if (!m.Success || !int.TryParse(cleanEuros, NumberStyles.Integer, CultureInfo.InvariantCulture, out int euros))
        {
            return 0;
        }

        double price = euros;
        if (m.Groups[2].Success && m.Groups[2].Value != "-" &&
            int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cents))
        {
            price += cents / 100.0;
        }

        return price;
    }
}
