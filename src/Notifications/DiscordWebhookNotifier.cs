using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

// Zero-dependency Discord Webhook notifier:
// - POST {webhookUrl}?wait=true returns Discord's message ID so delayed AI verdicts can PATCH the same embed.
// - Sends rich embeds with title, price, link, photo URL, and DealGrade color.
// - Pings (@here or role mention) ONLY on Steal / Bargain (and ungraded SUPER DEAL / PRICE ERROR),
//   strictly respecting ShouldPingLoudly and allowed_mentions.
// - Enforces Discord's ~5 requests / 5 seconds per-webhook rate limit + HTTP 429 retry_after handling.
public sealed class DiscordWebhookNotifier : IAlertNotifier
{
    public const int MaxEmbedTitleLength = 256;
    public const int MaxEmbedDescriptionLength = 4096;
    public const int MaxEmbedFooterLength = 2048;
    public const int MaxPlainContentLength = 2000;
    public const int MaxRequestsPerWindow = 5;
    public static readonly TimeSpan RateLimitWindow = TimeSpan.FromSeconds(5);

    public const int ColorSteal = 0xEF4444;    // Bright red
    public const int ColorBargain = 0xF59E0B;  // Amber / gold
    public const int ColorGood = 0x22C55E;     // Green
    public const int ColorCheck = 0xF97316;    // Warning orange
    public const int ColorBidding = 0x3B82F6;  // Blue
    public const int ColorDefault = 0x5865F2;  // Discord blurple

    private static readonly Regex RoleMentionRegex = new Regex(@"^<@&(\d{5,25})>$", RegexOptions.Compiled);
    private static readonly Regex RawRoleIdRegex = new Regex(@"^\d{5,25}$", RegexOptions.Compiled);
    private static readonly Regex HtmlTagStripRegex = new Regex(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex BoldTagRegex = new Regex(@"</?b>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ItalicTagRegex = new Regex(@"</?i>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CodeTagRegex = new Regex(@"</?code>", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly HttpClient http;
    private readonly string baseWebhookUrl;
    private readonly string threadId;
    private readonly string pingMention;
    private readonly Func<DateTime> utcNow;
    private readonly Func<TimeSpan, Task> delayAsync;
    private readonly SemaphoreSlim rateGate = new SemaphoreSlim(1, 1);
    private readonly Queue<DateTime> recentRequestsUtc = new Queue<DateTime>();

    public string ChannelName => "discord";
    public string MaskedWebhookUrl => MaskWebhookUrl(baseWebhookUrl);
    public string PingMention => pingMention;

    public DiscordWebhookNotifier(
        HttpClient http,
        string webhookUrl,
        string pingMention = "@here",
        Func<DateTime>? utcNowProvider = null,
        Func<TimeSpan, Task>? delayProvider = null)
    {
        if (!TryParseWebhookUrl(webhookUrl, out string normalizedBase, out string parsedThreadId))
        {
            throw new ArgumentException("Invalid Discord webhook URL.", nameof(webhookUrl));
        }

        this.http = http;
        baseWebhookUrl = normalizedBase;
        threadId = parsedThreadId;
        this.pingMention = NormalizePingMention(pingMention);
        utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
        delayAsync = delayProvider ?? (ts => Task.Delay(ts));
    }

    public static bool IsValidWebhookUrl(string? url) => TryParseWebhookUrl(url, out _, out _);

    public static bool TryParseWebhookUrl(string? url, out string normalizedBaseUrl, out string threadId)
    {
        normalizedBaseUrl = "";
        threadId = "";
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) ||
            !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string host = uri.Host.ToLowerInvariant();
        if (host is not ("discord.com" or "discordapp.com" or "ptb.discord.com" or "canary.discord.com"))
        {
            return false;
        }

        string[] segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        // Expected: api/webhooks/{id}/{token} OR api/v10/webhooks/{id}/{token}
        int webhooksIdx = -1;
        if (segments.Length >= 4 &&
            segments[0].Equals("api", StringComparison.OrdinalIgnoreCase) &&
            segments[1].Equals("webhooks", StringComparison.OrdinalIgnoreCase))
        {
            webhooksIdx = 1;
        }
        else if (segments.Length >= 5 &&
                 segments[0].Equals("api", StringComparison.OrdinalIgnoreCase) &&
                 segments[1].StartsWith("v", StringComparison.OrdinalIgnoreCase) &&
                 segments[2].Equals("webhooks", StringComparison.OrdinalIgnoreCase))
        {
            webhooksIdx = 2;
        }

        if (webhooksIdx < 0 || segments.Length < webhooksIdx + 3)
        {
            return false;
        }

        string hookId = segments[webhooksIdx + 1];
        string hookToken = segments[webhooksIdx + 2];
        if (!hookId.All(char.IsAsciiDigit) || hookId.Length < 5 || hookToken.Length < 10)
        {
            return false;
        }

        normalizedBaseUrl = $"https://{uri.Host}/api/webhooks/{hookId}/{hookToken}";

        // Preserve optional thread_id for forum/thread webhooks
        if (!string.IsNullOrEmpty(uri.Query))
        {
            foreach (string pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq > 0 && pair.Substring(0, eq).Equals("thread_id", StringComparison.OrdinalIgnoreCase))
                {
                    string val = Uri.UnescapeDataString(pair.Substring(eq + 1)).Trim();
                    if (val.Length > 0 && val.All(char.IsAsciiDigit))
                    {
                        threadId = val;
                    }
                }
            }
        }

        return true;
    }

    public static string MaskWebhookUrl(string? url)
    {
        if (!TryParseWebhookUrl(url, out string normalized, out _))
        {
            return "(not set)";
        }

        int lastSlash = normalized.LastIndexOf('/');
        if (lastSlash < 0 || lastSlash >= normalized.Length - 4)
        {
            return normalized;
        }

        string prefix = normalized.Substring(0, lastSlash + 1);
        string tok = normalized.Substring(lastSlash + 1);
        string tail = tok.Length >= 4 ? tok.Substring(tok.Length - 4) : tok;
        return $"{prefix}...{tail}";
    }

    public static string NormalizePingMention(string? mention)
    {
        string trimmed = (mention ?? "").Trim();
        if (trimmed == "" ||
            trimmed.Equals("off", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        if (trimmed.Equals("@here", StringComparison.OrdinalIgnoreCase))
        {
            return "@here";
        }

        if (trimmed.Equals("@everyone", StringComparison.OrdinalIgnoreCase))
        {
            return "@everyone";
        }

        if (RoleMentionRegex.IsMatch(trimmed))
        {
            return trimmed;
        }

        if (RawRoleIdRegex.IsMatch(trimmed))
        {
            return $"<@&{trimmed}>";
        }

        return "";
    }

    public string BuildPostUrl()
    {
        return threadId != ""
            ? $"{baseWebhookUrl}?wait=true&thread_id={threadId}"
            : $"{baseWebhookUrl}?wait=true";
    }

    public string BuildEditUrl(string messageId)
    {
        string cleanId = Uri.EscapeDataString(messageId.Trim());
        return threadId != ""
            ? $"{baseWebhookUrl}/messages/{cleanId}?thread_id={threadId}"
            : $"{baseWebhookUrl}/messages/{cleanId}";
    }

    // Reuses ShouldPingLoudly & ShouldSendSilently so Discord ONLY pings (@here / role) on Steal & Bargain
    // (or ungraded SUPER DEAL / PRICE ERROR), never on Good, Check, Bidding, MAYBE, SKIP, or quiet night alerts.
    public static bool ShouldPing(Listing ad, bool night, string alert)
    {
        if (Telegram.ShouldSendSilently(ad, night, alert))
        {
            return false;
        }

        if (ad.DealGrade != DealGrade.None)
        {
            return DealGrader.ShouldPingLoudly(ad.DealGrade);
        }

        return alert.Equals("SUPER DEAL", StringComparison.OrdinalIgnoreCase) ||
               alert.Equals("PRICE ERROR", StringComparison.OrdinalIgnoreCase);
    }

    public static int GetEmbedColor(Listing ad, string alert)
    {
        if (ad.DealGrade != DealGrade.None)
        {
            return ad.DealGrade switch
            {
                DealGrade.Steal => ColorSteal,
                DealGrade.Bargain => ColorBargain,
                DealGrade.Good => ColorGood,
                DealGrade.Check => ColorCheck,
                DealGrade.Bidding => ColorBidding,
                _ => ColorDefault
            };
        }

        if (alert.Contains("CHECK SELLER", StringComparison.OrdinalIgnoreCase) ||
            Filters.IsRiskyNewAccount(ad) ||
            ad.IsStockPhoto ||
            ad.CrossSellerRepost ||
            ad.UsedFallbackParse)
        {
            return ColorCheck;
        }

        if (alert.Equals("PRICE ERROR", StringComparison.OrdinalIgnoreCase) ||
            alert.Equals("SUPER DEAL", StringComparison.OrdinalIgnoreCase) ||
            alert.Equals("STEAL", StringComparison.OrdinalIgnoreCase))
        {
            return ColorSteal;
        }

        if (alert.Equals("BARGAIN", StringComparison.OrdinalIgnoreCase) ||
            alert.Equals("PRICE DROP", StringComparison.OrdinalIgnoreCase))
        {
            return ColorBargain;
        }

        if (ad.IsAuction || (ad.Price <= 0 && !ad.PriceType.Equals("FREE", StringComparison.OrdinalIgnoreCase)))
        {
            return ColorBidding;
        }

        return ColorDefault;
    }

    public static string BuildListingEmbedDescription(Listing ad, string alert, bool dutch, bool aiPending = false)
    {
        StringBuilder sb = new StringBuilder();
        bool isCheckSellerAlert = alert.Contains("CHECK SELLER", StringComparison.OrdinalIgnoreCase);

        if (alert != "")
        {
            sb.Append(alert.StartsWith("⚠", StringComparison.Ordinal)
                ? $"**{alert}**\n"
                : $"🚨 **{alert}** 🚨\n");
        }

        if (HardwareLot.Detect(ad.Title, ad.Description, ad.PriceType) is { } lot)
        {
            sb.AppendLine(lot.Notice(ad, dutch));
        }
        if (ad.LowPriorityAccessory)
        {
            string lpDetail = ad.LowPriorityReason != "" ? $" ({ad.LowPriorityReason})" : "";
            sb.Append(dutch
                ? $"📎 **Lage prioriteit** — lijkt accessoire{lpDetail}\n"
                : $"📎 **Low priority** — accessory-only phrasing{lpDetail}\n");
        }
        if (!string.IsNullOrEmpty(ad.SafetyOldPostNote))
        {
            sb.Append($"**{ad.SafetyOldPostNote}**\n");
        }
        else if (ad.IsPushedUp)
        {
            sb.Append(dutch
                ? "🔁 **pushed up** (oudere advertentie)\n"
                : "🔁 **pushed up** (older listing)\n");
        }

        if (!string.IsNullOrEmpty(ad.FarPickupNotice))
        {
            sb.Append($"**{ad.FarPickupNotice}**\n");
        }

        if (ad.OverBudget && ad.UserBudget > 0)
        {
            sb.Append($"💸 **Over budget** (budget: {Listing.FormatEuro(ad.UserBudget)})\n");
        }

        if (Filters.IsRiskyNewAccount(ad))
        {
            sb.Append(dutch
                ? "🚨 **NIEUW ONGEVERIFIEERD ACCOUNT** (0 jr · 0 reviews) — let op!\n"
                : "🚨 **NEW UNVERIFIED ACCOUNT** (0 yr · 0 reviews) — verify seller!\n");
        }

        if (ad.UsedFallbackParse)
        {
            string note = ad.FallbackParseNote != "" ? $" ({ad.FallbackParseNote})" : "";
            sb.Append(dutch
                ? $"⚠️ **Fallback-parse{note}** — controleer prijs op de site\n"
                : $"⚠️ **Fallback parse{note}** — verify price on site\n");
        }

        if (ad.IsStockPhoto)
        {
            string stockDetail = ad.StockPhotoWarning != "" ? $" ({ad.StockPhotoWarning})" : "";
            sb.Append(dutch
                ? $"🖼️ **Stock/catalogusfoto{stockDetail}** — vraag om echte foto's\n"
                : $"🖼️ **Stock/catalog photo{stockDetail}** — ask for real photos\n");
        }

        bool reliableTypical = Filters.HasReliableLaptopTypical(ad);
        if (ad.DealGrade != DealGrade.None)
        {
            string gradeBadge = DealGrader.FormatGradeBadge(ad.DealGrade, dutch);
            if (reliableTypical && ad.DealGrade is DealGrade.Steal or DealGrade.Bargain or DealGrade.Good && ad.CatalogNormalPrice > 0)
            {
                int pctDisplay = (int)Math.Round(ad.DealPctUnder);
                string prodTag = ad.CatalogProductName != "" ? $"{ad.CatalogProductName} " : "";
                string srcTag = ad.CatalogIsFallback ? "catalog" : $"{ad.CatalogSampleCount} ads";
                sb.Append($"**{gradeBadge}** · {pctDisplay}% under {prodTag}normal {Listing.FormatEuro(ad.CatalogNormalPrice)} ({srcTag}) · save **{Listing.FormatEuro(ad.DealSavingEuros)}**\n");
            }
            else if (ad.DealGrade == DealGrade.Check)
            {
                if (reliableTypical && ad.CatalogNormalPrice > 0 &&
                    ad.PriceDealGrade is DealGrade.Steal or DealGrade.Bargain or DealGrade.Good)
                {
                    string priceBadge = DealGrader.FormatGradeBadge(ad.PriceDealGrade, dutch);
                    int pctDisplay = (int)Math.Round(ad.DealPctUnder);
                    string prodTag = ad.CatalogProductName != "" ? $"{ad.CatalogProductName} " : "";
                    string srcTag = ad.CatalogIsFallback ? "catalog" : $"{ad.CatalogSampleCount} ads";
                    sb.Append($"**{priceBadge}** · {pctDisplay}% under {prodTag}normal {Listing.FormatEuro(ad.CatalogNormalPrice)} ({srcTag}) · save **{Listing.FormatEuro(ad.DealSavingEuros)}**\n");
                }
                string whyText = !string.IsNullOrEmpty(ad.SellerRiskWarning) ? ad.SellerRiskWarning : ad.DealGradeReason;
                string why = whyText != "" ? $" · {whyText}" : "";
                sb.Append($"**{gradeBadge}**{why}\n");
            }
            else if (ad.DealGrade == DealGrade.Bidding)
            {
                string normTag = reliableTypical && ad.CatalogNormalPrice > 0 ? $" · normal {Listing.FormatEuro(ad.CatalogNormalPrice)}" : "";
                sb.Append($"**{gradeBadge}**{normTag}\n");
            }
        }
        else if (reliableTypical && ad.Price > 0 && ad.TypicalPrice > 0 && !ad.IsAuction && !ad.IsStockPhoto && !ad.UsedFallbackParse && !ad.LikelyBusiness &&
                 ad.SellerType != "TRADER" && !Filters.IsRiskyNewAccount(ad) && !ad.CrossSellerRepost &&
                 !isCheckSellerAlert && !Filters.IsTooGoodToBeTrue(ad))
        {
            int pctUnder = (int)Math.Round((ad.TypicalPrice - ad.Price) / ad.TypicalPrice * 100);
            if (pctUnder >= 30)
            {
                string privateTag = ad.SellerType == "CONSUMER" ? " · private seller" : "";
                sb.Append($"⭐ **Great deal** · {pctUnder}% under typical{privateTag}\n");
            }
            else if (pctUnder >= 20)
            {
                sb.Append($"👍 **Good price** · {pctUnder}% under typical\n");
            }
        }

        sb.Append($"💶 **{ad.PriceText}**");
        if (ad.Condition != "")
        {
            sb.Append($" · 🏷️ {ad.Condition}");
        }
        sb.Append('\n');
        if (!string.IsNullOrEmpty(ad.BundleValuationSummary))
        {
            sb.Append($"{ad.BundleValuationSummary}\n");
        }

        if (ad.OldPrice > 0)
        {
            sb.Append($"📉 Price drop: {Listing.FormatEuro(ad.OldPrice)} → {Listing.FormatEuro(ad.Price)}\n");
        }

        bool gradeShowedNormalPrice =
            (ad.DealGrade is DealGrade.Steal or DealGrade.Bargain or DealGrade.Good or DealGrade.Bidding) &&
            ad.CatalogNormalPrice > 0;

        if (gradeShowedNormalPrice)
        {
            if (ad.ComputedMaxBuy > 0)
            {
                sb.Append($"🎯 Max buy {Listing.FormatEuro(ad.ComputedMaxBuy)}\n");
            }
        }
        else if (reliableTypical && ad.TypicalPrice > 0)
        {
            int difference = (int)Math.Round((ad.Price - ad.TypicalPrice) / ad.TypicalPrice * 100);
            string compared = difference <= 0 ? $"{-difference}% under" : $"{difference}% over";
            string poolDesc = ad.TypicalVariantLabel != ""
                ? $"{ad.TypicalVariantLabel}, {ad.TypicalCount} ads"
                : $"{ad.TypicalCount} similar listings";
            string maxBuyTag = ad.ComputedMaxBuy > 0 ? $" · 🎯 Max buy {Listing.FormatEuro(ad.ComputedMaxBuy)}" : "";
            sb.Append($"📊 Typical {Listing.FormatEuro(ad.TypicalPrice)} ({poolDesc}) · {compared}{maxBuyTag}\n");
        }

        if (!string.IsNullOrEmpty(ad.LaptopKeyboardEra) &&
            !ad.LaptopKeyboardEra.Equals("unknown", StringComparison.OrdinalIgnoreCase))
        {
            string cueNote = ad.LaptopKeyboardCue != "" ? $" ({ad.LaptopKeyboardCue})" : "";
            sb.Append($"⌨️ Laptop era: **{ad.LaptopKeyboardEra}**{cueNote}\n");
        }

        if (ad.EstimatedProfit.HasValue)
        {
            bool ebayShipIncluded = ad.Source.Equals("eBay.de", StringComparison.OrdinalIgnoreCase);
            string shipNote = !ebayShipIncluded && ad.EstimatedShipping > 0 ? $" − {Listing.FormatEuro(ad.EstimatedShipping)} ship" : "";
            string repairNote = ad.EstimatedRepairCost > 0 ? $" − {Listing.FormatEuro(ad.EstimatedRepairCost)} repair" : "";
            sb.Append($"💵 Est. profit: **{FlipTracker.FormatSignedEuro(ad.EstimatedProfit.Value)}** (85% typical{shipNote}{repairNote})\n");
        }
        else if (ad.EstimatedRepairCost > 0)
        {
            string repairDetail = ad.RepairCostSummary != "" ? $" ({ad.RepairCostSummary})" : "";
            sb.Append($"🔧 Repair reserve: **−{Listing.FormatEuro(ad.EstimatedRepairCost)}**{repairDetail}\n");
        }

        if (ad.BatteryHealthPct > 0)
        {
            if (ad.BatteryHealthPct < 80)
            {
                string penNote = ad.BatteryPenalty > 0 ? $" · −{Listing.FormatEuro(ad.BatteryPenalty)} reserve" : "";
                sb.Append($"🔋 **Battery: {ad.BatteryHealthPct}%** (under 80%{penNote})\n");
            }
            else
            {
                sb.Append($"🔋 Battery: {ad.BatteryHealthPct}%\n");
            }
        }

        if (ad.BonusInfo != "")
        {
            sb.Append($"🎁 **Bonus:** {ad.BonusInfo}\n");
        }

        string carLine = ad.FormatCarSummaryLine();
        if (carLine != "")
        {
            sb.Append($"{carLine}\n");
        }

        if (ad.RepostInfo != "")
        {
            string icon = ad.CrossSellerRepost ? "⚠️ **REPOST:** " : "🔁 ";
            sb.Append($"{icon}{ad.RepostInfo}\n");
        }

        if (ad.FaultReason != "")
        {
            sb.Append($"{ad.FaultReason}\n");
        }

        string place = ad.City;
        if (ad.DistanceKm >= 0)
        {
            place += $" ({ad.DistanceKm} km)";
        }
        if (place != "" || ad.Delivery != "")
        {
            sb.Append($"📍 {place}");
            if (ad.Delivery != "")
            {
                sb.Append($" · 📦 {ad.Delivery}");
            }
            sb.Append('\n');
        }

        sb.Append($"⏱️ {Telegram.FormatAlertAge(ad, dutch)}");
        if (ad.Views >= 0)
        {
            sb.Append($" · 👀 {ad.Views}");
            if (ad.Saves >= 0)
            {
                sb.Append($" · ❤️ {ad.Saves}");
            }
        }
        sb.Append('\n');

        if (ad.BidCount > 0)
        {
            sb.Append($"💰 {ad.BidCount} bids, highest {Listing.FormatEuro(ad.HighestBid)}\n");
        }

        if (ad.SellerName != "")
        {
            sb.Append($"👤 {ad.SellerName}");
            if (ad.SellerVerified) sb.Append(" ✓");
            if (ad.SellerRating >= 0)
            {
                string rev = ad.SellerReviewCount >= 0 ? $" ({ad.SellerReviewCount})" : "";
                sb.Append($" · ⭐ {ad.SellerRating.ToString("0.0", CultureInfo.InvariantCulture)}{rev}");
            }
            else if (ad.SellerReviewCount >= 0)
            {
                sb.Append($" · {ad.SellerReviewCount} reviews");
            }
            else if (ad.Source.Equals("Marktplaats", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append(dutch ? " · beoordelingen onbekend" : " · reviews unknown");
            }
            if (ad.SellerYears >= 0)
            {
                sb.Append($" · {ad.SellerYears} yr");
            }
            sb.Append('\n');
        }

        if (ad.ScamWarning != "")
        {
            sb.Append($"⚠️ **Scam check:** {ad.ScamWarning}\n");
        }

        if (ad.Description != "")
        {
            string snippet = Truncate(ad.Description.Replace("\r", " ").Replace("\n", " "), 240);
            sb.Append($"📝 *{snippet}*\n");
        }

        if (ad.AiVerdict != "")
        {
            string icon = ad.AiVerdict switch
            {
                "BUY" => "✅",
                "MAYBE" => "🟡",
                "SKIP" => "⛔",
                "MISMATCH" => "🚫",
                _ => "🤖"
            };
            sb.Append($"{icon} **AI: {ad.AiVerdict}**");
            if (ad.AiReason != "") sb.Append($" — {ad.AiReason}");
            sb.Append('\n');
            if (ad.AiResale != "" || ad.AiMaxBid != "")
            {
                List<string> extras = new List<string>();
                if (ad.AiResale != "") extras.Add($"Resale: {ad.AiResale}");
                if (ad.AiMaxBid != "") extras.Add($"Max bid: {ad.AiMaxBid}");
                sb.Append($"💡 {string.Join(" · ", extras)}\n");
            }
        }
        else if (aiPending)
        {
            sb.Append(dutch ? "🤖 *AI beoordeelt...*\n" : "🤖 *AI grading...*\n");
        }
        else if (ad.AiLimitNote != "")
        {
            sb.Append($"🤖 *{ad.AiLimitNote}*\n");
        }

        if (ad.RedFlagLine != "")
        {
            sb.Append($"🚩 **Check:** {ad.RedFlagLine}\n");
        }

        if (ad.IsBumped)
        {
            sb.Append("🔁 Dagtopper (paid to the top, may be an old listing)\n");
        }

        return Truncate(sb.ToString().TrimEnd(), MaxEmbedDescriptionLength);
    }

    public string BuildListingPayloadJson(
        Listing ad,
        bool night,
        string alert,
        bool dutch,
        bool aiPending = false,
        bool isEdit = false)
    {
        bool ping = !isEdit && ShouldPing(ad, night, alert) && pingMention != "";
        string content = ping ? pingMention : "";
        object allowedMentions = BuildAllowedMentions(ping ? pingMention : "");

        string fullUrl = Telegram.FullListingUrl(ad);
        string title = Truncate(string.IsNullOrWhiteSpace(ad.Title) ? "Listing" : ad.Title, MaxEmbedTitleLength);
        string description = BuildListingEmbedDescription(ad, alert, dutch, aiPending);
        int color = GetEmbedColor(ad, alert);

        Dictionary<string, object> embed = new Dictionary<string, object>
        {
            ["title"] = title,
            ["description"] = description,
            ["color"] = color
        };

        if (IsHttpUrl(fullUrl))
        {
            embed["url"] = fullUrl;
        }

        if (IsHttpUrl(ad.Photo))
        {
            embed["image"] = new Dictionary<string, object> { ["url"] = ad.Photo };
        }

        List<string> footerParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(ad.Source)) footerParts.Add(ad.Source);
        if (!string.IsNullOrWhiteSpace(ad.MatchedSearch)) footerParts.Add($"via: {ad.MatchedSearch}");
        if (!string.IsNullOrWhiteSpace(ad.CategoryName)) footerParts.Add($"{ad.CategoryName} ({ad.CategoryId})");
        if (footerParts.Count > 0)
        {
            embed["footer"] = new Dictionary<string, object>
            {
                ["text"] = Truncate(string.Join(" · ", footerParts), MaxEmbedFooterLength)
            };
        }

        if (ad.PostedAtUtc != DateTime.MinValue)
        {
            embed["timestamp"] = ad.PostedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        }

        Dictionary<string, object> payload = new Dictionary<string, object>
        {
            ["content"] = content,
            ["allowed_mentions"] = allowedMentions,
            ["embeds"] = new[] { embed }
        };

        return JsonSerializer.Serialize(payload);
    }

    public async Task<AlertSendResult> SendListingAlertAsync(
        Listing ad,
        bool night,
        string alert,
        bool isWatched = false,
        bool dutch = false,
        bool aiPending = false)
    {
        string json = BuildListingPayloadJson(ad, night, alert, dutch, aiPending, isEdit: false);
        string responseJson = await SendWithRateLimitAsync(HttpMethod.Post, BuildPostUrl(), json);
        string msgId = ExtractDiscordMessageId(responseJson);
        return new AlertSendResult(new[] { new SentAlertReceipt(ChannelName, msgId) });
    }

    public async Task EditListingAlertAsync(
        AlertSendResult receipt,
        Listing ad,
        string alert,
        bool isWatched = false,
        bool dutch = false)
    {
        string msgId = receipt.DiscordMessageId;
        if (string.IsNullOrWhiteSpace(msgId))
        {
            return;
        }

        string json = BuildListingPayloadJson(ad, night: false, alert, dutch, aiPending: false, isEdit: true);
        await SendWithRateLimitAsync(HttpMethod.Patch, BuildEditUrl(msgId), json);
    }

    public async Task SendPlainTextAsync(string text, bool silent = false)
    {
        string markdown = HtmlToDiscordMarkdown(text);
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return;
        }

        foreach (string chunk in SplitPlainContent(markdown, MaxPlainContentLength))
        {
            Dictionary<string, object> payload = new Dictionary<string, object>
            {
                ["content"] = chunk,
                ["allowed_mentions"] = new Dictionary<string, object> { ["parse"] = Array.Empty<string>() }
            };
            await SendWithRateLimitAsync(HttpMethod.Post, BuildPostUrl(), JsonSerializer.Serialize(payload));
        }
    }

    private async Task<string> SendWithRateLimitAsync(HttpMethod method, string url, string jsonBody)
    {
        await rateGate.WaitAsync();
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                await WaitForWindowSlotUnlockedAsync();

                using HttpRequestMessage req = new HttpRequestMessage(method, url)
                {
                    Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
                };

                using HttpResponseMessage resp = await http.SendAsync(req);
                string respBody = await resp.Content.ReadAsStringAsync();

                if ((int)resp.StatusCode == 429 && attempt == 0)
                {
                    TimeSpan retryWait = ParseRetryAfter(resp, respBody);
                    await delayAsync(retryWait);
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    string detail = respBody.Length > 200 ? respBody.Substring(0, 200) : respBody;
                    throw new HttpRequestException($"Discord webhook HTTP {(int)resp.StatusCode} ({MaskedWebhookUrl}): {detail}");
                }

                return respBody;
            }

            throw new HttpRequestException($"Discord webhook rate-limited after retry ({MaskedWebhookUrl}).");
        }
        finally
        {
            rateGate.Release();
        }
    }

    private async Task WaitForWindowSlotUnlockedAsync()
    {
        while (true)
        {
            DateTime now = utcNow();
            while (recentRequestsUtc.Count > 0 && now - recentRequestsUtc.Peek() >= RateLimitWindow)
            {
                recentRequestsUtc.Dequeue();
            }

            if (recentRequestsUtc.Count < MaxRequestsPerWindow)
            {
                recentRequestsUtc.Enqueue(now);
                return;
            }

            TimeSpan wait = (recentRequestsUtc.Peek() + RateLimitWindow) - now + TimeSpan.FromMilliseconds(100);
            if (wait > TimeSpan.Zero)
            {
                await delayAsync(wait);
            }
            else
            {
                recentRequestsUtc.Dequeue();
            }
        }
    }

    private static TimeSpan ParseRetryAfter(HttpResponseMessage resp, string body)
    {
        if (resp.Headers.RetryAfter?.Delta is TimeSpan delta && delta > TimeSpan.Zero)
        {
            return delta > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : delta;
        }

        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("retry_after", out JsonElement ra) && ra.TryGetDouble(out double sec) && sec > 0)
                {
                    return TimeSpan.FromSeconds(Math.Clamp(sec, 0.25, 30.0));
                }
            }
            catch
            {
            }
        }

        return TimeSpan.FromSeconds(2);
    }

    private static string ExtractDiscordMessageId(string responseJson)
    {
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            return "";
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseJson);
            if (doc.RootElement.TryGetProperty("id", out JsonElement idEl))
            {
                if (idEl.ValueKind == JsonValueKind.String)
                {
                    return idEl.GetString() ?? "";
                }
                if (idEl.ValueKind == JsonValueKind.Number)
                {
                    return idEl.GetRawText();
                }
            }
        }
        catch
        {
        }

        return "";
    }

    private static object BuildAllowedMentions(string activeMention)
    {
        if (string.IsNullOrWhiteSpace(activeMention))
        {
            return new Dictionary<string, object> { ["parse"] = Array.Empty<string>() };
        }

        if (activeMention is "@here" or "@everyone")
        {
            return new Dictionary<string, object> { ["parse"] = new[] { "everyone" } };
        }

        Match roleMatch = RoleMentionRegex.Match(activeMention);
        if (roleMatch.Success)
        {
            return new Dictionary<string, object>
            {
                ["parse"] = Array.Empty<string>(),
                ["roles"] = new[] { roleMatch.Groups[1].Value }
            };
        }

        return new Dictionary<string, object> { ["parse"] = Array.Empty<string>() };
    }

    public static string HtmlToDiscordMarkdown(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        string s = BoldTagRegex.Replace(text, "**");
        s = ItalicTagRegex.Replace(s, "*");
        s = CodeTagRegex.Replace(s, "`");
        s = HtmlTagStripRegex.Replace(s, "");
        return WebUtility.HtmlDecode(s).Trim();
    }

    private static List<string> SplitPlainContent(string text, int maxLen)
    {
        List<string> chunks = new List<string>();
        string remaining = text.Trim();
        while (remaining.Length > maxLen)
        {
            int splitAt = remaining.LastIndexOf('\n', maxLen);
            if (splitAt < maxLen / 2) splitAt = remaining.LastIndexOf(' ', maxLen);
            if (splitAt <= 0) splitAt = maxLen;
            chunks.Add(remaining.Substring(0, splitAt).TrimEnd());
            remaining = remaining.Substring(splitAt).TrimStart();
        }
        if (remaining.Length > 0)
        {
            chunks.Add(remaining);
        }
        return chunks;
    }

    private static bool IsHttpUrl(string? url)
    {
        return !string.IsNullOrWhiteSpace(url) &&
               Uri.TryCreate(url, UriKind.Absolute, out Uri? u) &&
               (u.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
                u.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase));
    }

    private static string Truncate(string text, int maxLen)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLen)
        {
            return text ?? "";
        }

        return maxLen > 1 ? text.Substring(0, maxLen - 1) + "…" : text.Substring(0, maxLen);
    }
}
