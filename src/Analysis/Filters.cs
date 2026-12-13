using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

public static class Filters
{
    private static readonly char[] ClauseSeparators = { '.', ',', '!', '?', '\n', '\r', ';', ':' };

    // Matches a whole-word negation right before a fault word, e.g.:
    // "geen barst", "zonder waterschade", "niet gebarsten", "nooit gevallen", "geen enkele strepen", "geen krassen of barsten".
    private static readonly Regex NegationBeforeWord = new Regex(
        @"\b(?:geen|zonder|niet|nooit)\s+(?:(?:enkele|enige|zichtbare|grote|diepe)\s+|[\p{L}\d]+\s+of\s+)?$",
        RegexOptions.Compiled);

    private static readonly Regex[] AskingPricePatterns =
    {
        new Regex(@"\b(?:vraagprijs|richtprijs|mag weg voor|vaste prijs)\s*:?\s*€?\s*(\d{1,3}(?:[.,]\d{3})+|\d{1,5})(?!\d|[.,]\d{3})(?:[.,](\d{2}|-)(?!\d))?(?!\s*(?:w|watt|gb|tb|mb|uur|dagen|weken|maanden|jaar|km|cm|mm|hz|fps|%|inch)\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new Regex(@"\bminimaal\s*:?\s*(?:€\s*(\d{1,3}(?:[.,]\d{3})+|\d{1,5})(?!\d|[.,]\d{3})(?:[.,](\d{2}|-)(?!\d))?|(\d{1,3}(?:[.,]\d{3})+|\d{1,5})(?!\d|[.,]\d{3})(?:[.,](\d{2}|-)(?!\d))?\s*(?:euro|eur)\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new Regex(@"€\s*(\d{1,3}(?:[.,]\d{3})+|\d{1,5})(?!\d|[.,]\d{3})(?:[.,](\d{2}|-)(?!\d))?", RegexOptions.Compiled),
        new Regex(@"(?<![\d.,])(\d{1,3}(?:[.,]\d{3})+|\d{1,5})(?!\d|[.,]\d{3})(?:[.,](\d{2}|-)(?!\d))?\s*(?:euro|eur)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)
    };

    private static readonly string[] RetailPriceMarkers =
    {
        "nieuwprijs", "winkelprijs", "kost nieuw", "nieuw kost", "adviesprijs", "nieuwwaarde", "betaald",
        "verzendkosten", "verzenden", "verzending", "porto", "postnl", "dhl", "bezorgkosten"
    };

    public static string FindBadFault(string text, string[] skipWords)
    {
        if (skipWords.Length == 0 || string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        string[] clauses = text.ToLowerInvariant().Split(ClauseSeparators, StringSplitOptions.RemoveEmptyEntries);

        foreach (string clause in clauses)
        {
            foreach (string rawWord in skipWords)
            {
                string word = rawWord.Trim().ToLowerInvariant();
                if (word == "")
                {
                    continue;
                }

                bool requireStrictBoundaries = word.Length <= 4 && !word.Contains(' ');
                int index = clause.IndexOf(word, StringComparison.Ordinal);
                while (index >= 0)
                {
                    int end = index + word.Length;
                    bool startOk = index == 0 || !char.IsLetterOrDigit(clause[index - 1]);
                    bool endOk = end == clause.Length || !char.IsLetterOrDigit(clause[end]);
                    string after = end < clause.Length ? clause.Substring(end) : "";
                    bool isPositiveSuffix = after.StartsWith("vrij", StringComparison.Ordinal) ||
                                            after.StartsWith("loos", StringComparison.Ordinal) ||
                                            after.StartsWith("loze", StringComparison.Ordinal);

                    if ((!requireStrictBoundaries || (startOk && endOk)) && !isPositiveSuffix)
                    {
                        string before = clause.Substring(0, index);
                        if (!NegationBeforeWord.IsMatch(before))
                        {
                            return word;
                        }
                    }

                    index = clause.IndexOf(word, index + 1, StringComparison.Ordinal);
                }
            }
        }

        return "";
    }

    // Detects an asking price mentioned inside a listing description (e.g. "Vraagprijs €220" or "180 euro"),
    // ignoring retail reference prices ("nieuwprijs €500") and shipping costs ("verzendkosten €6,95").
    public static double ExtractMentionedPrice(string description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return 0;
        }

        string lower = description.ToLowerInvariant();
        foreach (Regex pattern in AskingPricePatterns)
        {
            foreach (Match match in pattern.Matches(lower))
            {
                int contextStart = Math.Max(0, match.Index - 28);
                string before = lower.Substring(contextStart, match.Index - contextStart);
                int lastSep = before.LastIndexOfAny(ClauseSeparators);
                if (lastSep >= 0)
                {
                    before = before.Substring(lastSep + 1);
                }
                bool isIgnoredContext = false;
                foreach (string marker in RetailPriceMarkers)
                {
                    if (before.Contains(marker))
                    {
                        isIgnoredContext = true;
                        break;
                    }
                }

                if (isIgnoredContext)
                {
                    continue;
                }

                string rawEuros = match.Groups[1].Success ? match.Groups[1].Value : (match.Groups.Count > 3 && match.Groups[3].Success ? match.Groups[3].Value : "");
                string rawCents = match.Groups[1].Success
                    ? (match.Groups.Count > 2 && match.Groups[2].Success ? match.Groups[2].Value : "")
                    : (match.Groups.Count > 4 && match.Groups[4].Success ? match.Groups[4].Value : "");
                if (rawEuros == "")
                {
                    continue;
                }

                string cleanEuros = rawEuros.Replace(".", "").Replace(",", "");
                if (!int.TryParse(cleanEuros, NumberStyles.Integer, CultureInfo.InvariantCulture, out int euros))
                {
                    continue;
                }

                if (euros < 5 || euros > 50000)
                {
                    continue;
                }

                double amount = euros;
                if (rawCents != "" && rawCents != "-" &&
                    int.TryParse(rawCents, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cents))
                {
                    amount += cents / 100.0;
                }

                return amount;
            }
        }

        return 0;
    }

    public static bool IsNight(BotSettings settings, DateTime? localNowOverride = null)
    {
        if (!settings.QuietNightsEnabled || settings.NightStartHour == settings.NightEndHour)
        {
            return false;
        }

        int hour = (localNowOverride ?? DateTime.Now).Hour;
        if (settings.NightStartHour > settings.NightEndHour)
        {
            return hour >= settings.NightStartHour || hour < settings.NightEndHour;
        }

        return hour >= settings.NightStartHour && hour < settings.NightEndHour;
    }

    // Scam-heavy L1/L2 categories only: Phones (820), Consoles (356), GPUs (353), CPUs (343), RAM (331, 344)
    private static readonly HashSet<string> ScamHeavyCategoryIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "820", "356", "353", "343", "331", "344"
    };

    private static readonly string[] ScamHeavyKeywords =
    {
        "iphone", "macbook", "ps5", "playstation 5", "rtx", "geforce", "radeon", "rx 6", "rx 7", "rx 9",
        "videokaart", "ddr4", "ddr5", "werkgeheugen", "ryzen", "core i5", "core i7", "core i9", "core ultra",
        "switch", "xbox series", "fatbike", "dyson", "airpods", "ipad", "galaxy s2"
    };

    private static readonly string[] ScamHeavyWholeWords =
    {
        "ram", "cpu", "gpu"
    };

    public static bool IsRiskyNewAccount(Listing ad)
    {
        if (ad.Source.Equals("Coolblue Tweedekans", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Require confirmed 0 reviews (never -1 = missing/unknown) AND confirmed unverified status
        return ad.SellerYears == 0 &&
               ad.SellerReviewCount == 0 &&
               ad.SellerVerificationKnown &&
               !ad.SellerVerified;
    }

    public static bool IsScamHeavyCategory(Listing ad, SearchRule? rule = null)
    {
        if (rule != null)
        {
            if (rule.SubCategory > 0 && ScamHeavyCategoryIds.Contains(rule.SubCategory.ToString(CultureInfo.InvariantCulture)))
            {
                return true;
            }
            if (rule.Category != "" && ScamHeavyCategoryIds.Contains(rule.Category))
            {
                return true;
            }
        }

        if (ad.CategoryId > 0 && ScamHeavyCategoryIds.Contains(ad.CategoryId.ToString(CultureInfo.InvariantCulture)))
        {
            return true;
        }

        string text = (ad.Title + " " + (rule?.Query ?? "")).ToLowerInvariant();
        foreach (string kw in ScamHeavyKeywords)
        {
            if (text.Contains(kw, StringComparison.Ordinal))
            {
                return true;
            }
        }

        foreach (string word in ScamHeavyWholeWords)
        {
            if (HasWholeWord(text, word))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsTooGoodToBeTrue(Listing ad, SearchRule? rule = null)
    {
        if (ad.Source.Equals("Coolblue Tweedekans", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (ad.Price <= 0 || ad.TypicalPrice <= 0 || ad.TypicalCount < 8)
        {
            return false;
        }

        return ad.Price < ad.TypicalPrice * 0.50 && IsScamHeavyCategory(ad, rule);
    }

    // SUPER DEAL requires a reliable typical price (8+ similar listings), >= 40% under typical, price >= €15,
    // and must not be an auction, stock photo, over deterministic maxBuy, risky new unverified account, cross-seller repost, or scam risk.
    public static bool IsSuperDeal(Listing ad) => IsSuperDeal(ad, null);

    public static bool IsSuperDeal(Listing ad, SearchRule? rule)
    {
        if (ad.IsAuction || ad.IsStockPhoto || ad.UsedFallbackParse || ad.Price < 15 || ad.TypicalPrice <= 0 || ad.TypicalCount < 8)
        {
            return false;
        }

        if (ad.CrossSellerRepost || IsRiskyNewAccount(ad))
        {
            return false;
        }

        if (IsTooGoodToBeTrue(ad, rule))
        {
            return false;
        }

        if (ad.ComputedMaxBuy > 0 && ad.Price > ad.ComputedMaxBuy)
        {
            return false;
        }

        if (ad.EstimatedProfit.HasValue && ad.EstimatedProfit.Value < 15)
        {
            return false;
        }

        return ad.Price <= ad.TypicalPrice * 0.60;
    }

    // Battery health % extraction (Dutch & English): matches "accu 72%", "batterijconditie: 84%", "battery health 78%", "79% batterij".
    // Ignores charging-limit notes ("laadt tot 80%", "opgeladen 100%") and non-battery percentages ("100% werkend", "50% korting").
    private static readonly Regex BatteryKeywordFirstRegex = new Regex(
        @"\b(?:accu(?:conditie|capaciteit|percentage|gezondheid|status)?|batterij(?:conditie|capaciteit|percentage|gezondheid|status)?|battery(?:\s+(?:health|capacity|condition|life))?|max(?:imale)?\s+capaciteit)\b(?<between>[^.,!?\n\r;%]{0,26}?)(?<!\d)(?<pct>100|[1-9]\d)\s*%",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex BatteryPercentFirstRegex = new Regex(
        @"(?<!\d)(?<pct>100|[1-9]\d)\s*%\s*(?:(?:van\s+de\s+|max(?:imale)?\s+)?(?:accu(?:capaciteit|conditie)?|batterij(?:capaciteit|conditie)?|battery(?:\s+health)?))\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex BatteryChargeLimitNoiseRegex = new Regex(
        @"\b(?:opgeladen|opladen\s+tot|laadt\s+(?:op\s+)?tot|geladen\s+tot|begrensd\s+op|limiet|snelladen|fast\s+charg)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex BatteryNonHealthAfterRegex = new Regex(
        @"^\s*(?:korting|goed|werkend|origineel|functionerend|schadevrij|krasvrij|nieuw|ok|in\s+orde|compleet|getest)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static int ExtractBatteryHealthPct(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return -1;
        }

        string lower = text.ToLowerInvariant();
        foreach (Match m in BatteryKeywordFirstRegex.Matches(lower))
        {
            string between = m.Groups["between"].Value;
            if (BatteryChargeLimitNoiseRegex.IsMatch(between))
            {
                continue;
            }
            int afterIdx = m.Index + m.Length;
            string after = afterIdx < lower.Length ? lower.Substring(afterIdx, Math.Min(24, lower.Length - afterIdx)) : "";
            if (BatteryNonHealthAfterRegex.IsMatch(after))
            {
                continue;
            }
            int prefixStart = Math.Max(0, m.Index - 20);
            string prefix = lower.Substring(prefixStart, m.Index - prefixStart);
            if (BatteryChargeLimitNoiseRegex.IsMatch(prefix))
            {
                continue;
            }

            if (int.TryParse(m.Groups["pct"].Value, out int pct) && pct >= 15 && pct <= 100)
            {
                return pct;
            }
        }

        foreach (Match m in BatteryPercentFirstRegex.Matches(lower))
        {
            int prefixStart = Math.Max(0, m.Index - 20);
            string prefix = lower.Substring(prefixStart, m.Index - prefixStart);
            if (BatteryChargeLimitNoiseRegex.IsMatch(prefix))
            {
                continue;
            }

            if (int.TryParse(m.Groups["pct"].Value, out int pct) && pct >= 15 && pct <= 100)
            {
                return pct;
            }
        }

        return -1;
    }

    // Battery replacement reserve in € when battery health is under 80% (laptops/tablets cost more than phones/handhelds).
    public static double ComputeBatteryPenalty(int batteryHealthPct, Listing ad, SearchRule? rule = null)
    {
        if (batteryHealthPct <= 0 || batteryHealthPct >= 80)
        {
            return 0;
        }

        string combined = ((ad.Title ?? "") + " " + (rule?.Query ?? "")).ToLowerInvariant();
        bool isLaptopOrTablet = combined.Contains("macbook", StringComparison.Ordinal) ||
                                combined.Contains("laptop", StringComparison.Ordinal) ||
                                combined.Contains("thinkpad", StringComparison.Ordinal) ||
                                combined.Contains("ipad", StringComparison.Ordinal) ||
                                combined.Contains("surface", StringComparison.Ordinal) ||
                                combined.Contains("steam deck", StringComparison.Ordinal) ||
                                combined.Contains("rog ally", StringComparison.Ordinal) ||
                                rule?.SubCategory is 325 or 326;

        if (isLaptopOrTablet)
        {
            return batteryHealthPct < 70 ? 60 : 50;
        }

        return batteryHealthPct < 70 ? 40 : 30;
    }

    // Deterministic max-buy price: typical * targetBuyRatio - repairReserve - shipping (so verdicts don't rely solely on AI).
    public static double ComputeMaxBuy(Listing ad, SearchRule rule)
    {
        if (ad.TypicalPrice <= 0)
        {
            return 0;
        }

        bool isDefectContext = rule.Defect || QueryHasFaultWords(rule.Query) || ad.FaultReason != "";
        double extraShipping = ad.Source.Equals("eBay.de", StringComparison.OrdinalIgnoreCase) ? 0 : ad.EstimatedShipping;

        // Start from the working buy-target ratio for this price band, then subtract explicit repair reserve + shipping
        SearchRule workingRatioRule = new SearchRule { Query = rule.Query, Category = rule.Category, Defect = false };
        double workingRatio = WeeklyTuneUp.GetAutoPriceRatio(workingRatioRule, ad.TypicalPrice);

        double repairReserve = ad.EstimatedRepairCost;
        if (isDefectContext && !QueryHasFaultWords(rule.Query))
        {
            // TypicalPrice comes from mostly-working ads, while this listing is defective:
            // enforce at least a 25% (min €25) defect buffer if no specific repair hint cost was detected,
            // or at least 15% diagnostic floor alongside a small hint (e.g. €10 paste).
            double minDefectReserve = repairReserve > 0
                ? Math.Round(ad.TypicalPrice * 0.15)
                : Math.Max(25, Math.Round(ad.TypicalPrice * 0.25));
            repairReserve = Math.Max(repairReserve, minDefectReserve);
        }

        double maxBuy = ad.TypicalPrice * workingRatio - repairReserve - extraShipping;
        return Math.Max(0, Math.Round(maxBuy));
    }

    // Code-level guardrails applied AFTER AI grading (both synchronous & background urgent AI):
    // 1. eBay auctions NEVER get BUY (opening bid != final price).
    // 2. Stock/catalog photos NEVER get BUY (condition unseen).
    // 3. Prices over deterministic maxBuy downgrade BUY -> MAYBE/SKIP so the AI cannot override math.
    public static void ApplyVerdictGuards(Listing ad, SearchRule rule)
    {
        if (string.IsNullOrEmpty(ad.AiVerdict))
        {
            return;
        }

        if (ad.IsAuction && ad.AiVerdict.Equals("BUY", StringComparison.OrdinalIgnoreCase))
        {
            ad.AiVerdict = "MAYBE";
            AppendReasonNote(ad, "auction bid, not final price");
        }

        if (ad.IsStockPhoto && ad.AiVerdict.Equals("BUY", StringComparison.OrdinalIgnoreCase))
        {
            ad.AiVerdict = "MAYBE";
            AppendReasonNote(ad, "stock photo — ask for real pics");
        }

        if (!ad.IsAuction && ad.ComputedMaxBuy > 0 && ad.Price > 0 && ad.TypicalCount >= 5)
        {
            if (ad.AiVerdict.Equals("BUY", StringComparison.OrdinalIgnoreCase) && ad.Price > ad.ComputedMaxBuy * 1.05)
            {
                if (ad.Price > ad.ComputedMaxBuy * 1.25 || (ad.EstimatedProfit.HasValue && ad.EstimatedProfit.Value < 0))
                {
                    ad.AiVerdict = "SKIP";
                }
                else
                {
                    ad.AiVerdict = "MAYBE";
                }
                AppendReasonNote(ad, $"over maxBuy {Listing.FormatEuro(ad.ComputedMaxBuy)}");
            }
            else if (ad.AiVerdict.Equals("MAYBE", StringComparison.OrdinalIgnoreCase) &&
                     ad.EstimatedProfit.HasValue && ad.EstimatedProfit.Value <= -15 &&
                     ad.Price > ad.ComputedMaxBuy * 1.30)
            {
                ad.AiVerdict = "SKIP";
                AppendReasonNote(ad, $"est. profit {FlipTracker.FormatSignedEuro(ad.EstimatedProfit.Value)}");
            }
        }
    }

    private static void AppendReasonNote(Listing ad, string note)
    {
        if (string.IsNullOrWhiteSpace(note)) return;
        if (ad.AiReason.Contains(note, StringComparison.OrdinalIgnoreCase)) return;
        ad.AiReason = string.IsNullOrWhiteSpace(ad.AiReason) ? note : $"{ad.AiReason} ({note})";
    }

    // Concise category/product red-flag checklist shown on alerts so key scam/defect checks aren't forgotten.
    public static string GetRedFlagChecklist(Listing ad, SearchRule rule, bool dutch)
    {
        string qLower = (rule.Query ?? "").ToLowerInvariant();
        string text = ((ad.Title ?? "") + " " + qLower).ToLowerInvariant();

        // 1. Cars first (dedicated category/flags)
        if (rule.IsCarRule || ad.CategoryId == 91)
        {
            return dutch
                ? "Check RDW/NAP/APK, koude start, distributieriem/ketting & olie/koelvloeistof"
                : "Verify RDW/NAP/APK, cold-start sound, timing belt/chain & oil/coolant";
        }

        // 2. AirPods / wireless earbuds (very high counterfeit risk)
        if (text.Contains("airpods", StringComparison.Ordinal) || text.Contains("galaxy buds", StringComparison.Ordinal))
        {
            return dutch
                ? "Check serienummer (checkcoverage.apple.com), scharnier/lettertype & ANC (veel namaak)"
                : "Check serial on checkcoverage.apple.com, hinge/font & ANC (high fake risk)";
        }

        // 3. MacBook / Laptop (check BEFORE SSD so "MacBook Pro 512GB SSD" gets laptop checks)
        if (text.Contains("macbook", StringComparison.Ordinal) || HasWholeWord(text, "laptop") ||
            text.Contains("thinkpad", StringComparison.Ordinal) || HasWholeWord(text, "chromebook") ||
            HasWholeWord(text, "surface") || rule.SubCategory is 325 or 326)
        {
            return dutch
                ? "Check accucycli/conditie, toetsenbord, iCloud/MDM/BIOS-lock & schermcoating"
                : "Check battery cycles/health, keyboard, iCloud/MDM/BIOS lock & screen coating";
        }

        // 4. Phone / iPad / Tablet
        if (text.Contains("iphone", StringComparison.Ordinal) || text.Contains("galaxy s", StringComparison.Ordinal) ||
            text.Contains("galaxy a", StringComparison.Ordinal) || HasWholeWord(text, "pixel") ||
            text.Contains("oneplus", StringComparison.Ordinal) || HasWholeWord(text, "ipad") ||
            HasWholeWord(text, "tablet") || rule.Category == "820" || ad.CategoryId == 820)
        {
            return dutch
                ? "Check IMEI/iCloud/FRP-lock, accu %, FaceID/TouchID & origineel scherm"
                : "Check IMEI/iCloud/FRP lock, battery %, FaceID/TouchID & genuine screen";
        }

        // 5. Standalone controllers / Joy-Con (only when query asks for controller OR title isn't a console bundle like "PS5 met 2 controllers")
        bool queryWantsController = HasWholeWord(qLower, "controller") || HasWholeWord(qLower, "dualsense") ||
                                    HasWholeWord(qLower, "dualshock") || qLower.Contains("joycon", StringComparison.Ordinal) ||
                                    qLower.Contains("joy-con", StringComparison.Ordinal);
        bool mentionsConsole = HasWholeWord(text, "ps5") || HasWholeWord(text, "ps4") || text.Contains("playstation", StringComparison.Ordinal) ||
                               HasWholeWord(text, "xbox") || HasWholeWord(text, "switch") || text.Contains("steam deck", StringComparison.Ordinal) ||
                               text.Contains("rog ally", StringComparison.Ordinal);
        bool mentionsController = HasWholeWord(text, "controller") || HasWholeWord(text, "dualsense") ||
                                  HasWholeWord(text, "dualshock") || text.Contains("joycon", StringComparison.Ordinal) ||
                                  text.Contains("joy-con", StringComparison.Ordinal);
        if (queryWantsController || (mentionsController && !mentionsConsole))
        {
            return dutch
                ? "Test stickdrift (gamepad-tester.com), triggers/knoppen & USB-C poort"
                : "Test stick drift (gamepad-tester.com), triggers/bumpers & USB-C port";
        }

        // 6. Consoles
        if (mentionsConsole || rule.Category == "356" || ad.CategoryId == 356)
        {
            return dutch
                ? "Check HDMI-poort, disc-drive/SD-slot, account-ban & fan-geluid"
                : "Check HDMI port pins, disc drive/SD slot, online ban status & fan noise";
        }

        // 7. Standalone NVMe / SSD / MicroSD (skip whole PCs like "Game PC 1TB SSD")
        bool isWholePc = IsWholeComputerQuery(qLower) || HasWholeWord(text, "gamepc") || text.Contains("game pc", StringComparison.Ordinal) ||
                         HasWholeWord(text, "desktop") || HasWholeWord(text, "computer");
        if (!isWholePc &&
            (HasWholeWord(text, "nvme") || HasWholeWord(text, "ssd") || text.Contains("microsd", StringComparison.Ordinal) ||
             text.Contains("sd kaart", StringComparison.Ordinal) || text.Contains("sd-kaart", StringComparison.Ordinal) ||
             text.Contains("980 pro", StringComparison.Ordinal) || text.Contains("990 pro", StringComparison.Ordinal) ||
             text.Contains("sn850", StringComparison.Ordinal)))
        {
            return dutch
                ? "Test echte capaciteit met f3/H2testw & check SMART-status (CrystalDiskInfo)"
                : "Test real capacity with f3/H2testw & check SMART health (CrystalDiskInfo)";
        }

        // 8. GPU / Graphics Card
        if (HasWholeWord(text, "rtx") || HasWholeWord(text, "gtx") || text.Contains("rx 5", StringComparison.Ordinal) ||
            text.Contains("rx 6", StringComparison.Ordinal) || text.Contains("rx 7", StringComparison.Ordinal) ||
            text.Contains("rx 9", StringComparison.Ordinal) || HasWholeWord(text, "radeon") ||
            HasWholeWord(text, "geforce") || HasWholeWord(text, "videokaart") || HasWholeWord(text, "gpu") ||
            rule.SubCategory == 353 || ad.CategoryId == 353)
        {
            return dutch
                ? "Check artifacts onder load (FurMark/3DMark), fan-lagers, PCIe-pinnen & schroefzegel"
                : "Check artifacting under load (FurMark/3DMark), fan bearings, PCIe pins & seal";
        }

        // 9. Monitor
        if (HasWholeWord(text, "monitor") || text.Contains("odyssey", StringComparison.Ordinal) ||
            text.Contains("ultragear", StringComparison.Ordinal) || text.Contains("ultrawide", StringComparison.Ordinal) ||
            rule.SubCategory == 336 || ad.CategoryId == 336)
        {
            return dutch
                ? "Check paneel op barstjes/dode pixels, backlight bleed, inbranden (OLED) & voeding"
                : "Inspect panel for hairlines/dead pixels, backlight bleed, burn-in (OLED) & power brick";
        }

        // 10. CPU / Motherboard / RAM
        if (HasWholeWord(text, "ryzen") || text.Contains("core i", StringComparison.Ordinal) ||
            HasWholeWord(text, "processor") || HasWholeWord(text, "cpu") ||
            HasWholeWord(text, "moederbord") || HasWholeWord(text, "motherboard") ||
            HasWholeWord(text, "ddr4") || HasWholeWord(text, "ddr5") || HasWholeWord(text, "ram") ||
            rule.SubCategory is 343 or 344 or 331 || ad.CategoryId is 343 or 344 or 331)
        {
            return dutch
                ? "Check CPU/socket-pinnen, POST/MemTest-bewijs & doos/factuur"
                : "Inspect CPU/socket pins, check POST/MemTest proof & box/receipt";
        }

        return "";
    }

    public static double EstimateShippingCost(Listing ad)
    {
        if (ad.EstimatedShipping > 0)
        {
            return ad.EstimatedShipping;
        }

        // Coolblue ships free and eBay.de already bakes shipping into ad.Price
        if (ad.Source.Equals("Coolblue Tweedekans", StringComparison.OrdinalIgnoreCase) ||
            ad.Source.Equals("eBay.de", StringComparison.OrdinalIgnoreCase) ||
            !ad.CanShip)
        {
            return 0;
        }

        if (ad.Source.Equals("2dehands.be", StringComparison.OrdinalIgnoreCase))
        {
            return 10.0;
        }

        if (ad.Source.Equals("Vinted", StringComparison.OrdinalIgnoreCase))
        {
            return 4.50;
        }

        return 6.95; // Standard PostNL/DHL NL parcel
    }

    public static string BuildBuyMessage(
        string title,
        double price,
        double suggestedOffer,
        bool canShip,
        string hintQuestion = "",
        string aiOpener = "",
        bool isFree = false)
    {
        if (!string.IsNullOrWhiteSpace(aiOpener))
        {
            return aiOpener.Trim();
        }

        bool hasTitle = !string.IsNullOrWhiteSpace(title);
        string shortTitle = hasTitle ? title.Trim() : "";
        if (shortTitle.Length > 55)
        {
            shortTitle = shortTitle.Substring(0, 55).TrimEnd();
        }

        string subject = hasTitle ? $"de {shortTitle}" : "het artikel";
        double offer = suggestedOffer > 0 ? Math.Round(suggestedOffer) : (price > 0 ? Math.Round(price) : 0);
        string offerPart = isFree
            ? "Ik kan hem snel komen ophalen als dat uitkomt."
            : (offer > 0
                ? (canShip
                    ? $"Ik kan hem overnemen voor €{(int)offer} (verzenden of ophalen)."
                    : $"Ik kan hem snel ophalen voor €{(int)offer}.")
                : (canShip
                    ? "Wat is je richtprijs? Verzenden of ophalen kan allebei."
                    : "Wat is je richtprijs? Ik kan hem snel komen ophalen."));

        string questionPart = !string.IsNullOrWhiteSpace(hintQuestion) ? " " + hintQuestion.Trim() : "";
        return $"Hoi, is {subject} nog beschikbaar? {offerPart}{questionPart}";
    }

    private static readonly Regex TextMileageRegex = new Regex(
        @"\b(\d{1,3}(?:[.,]\d{3})+|\d{4,7})\s*km\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TextCarYearRegex = new Regex(
        @"(?<!€\s*)(?<!€)\b(19[5-9]\d|20[0-3]\d)\b(?!\s*(?:cc|km|w|watt|euro|eur|€)\b)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ElectricFeatureRegex = new Regex(
        @"\belektrisch(?:e)?\s+(?:ramen|raam|spiegels?|stoel(?:en)?|dak|schuifdak|achterklep|verstel\w*|inklap\w*|bedien\w*|kofferbak|trekhaak|handrem)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static string NormalizeCarFuelCategory(string rawFuel)
    {
        string f = (rawFuel ?? "").Trim().ToLowerInvariant();
        if (f == "") return "";

        bool hasElec = f.Contains("elektriciteit") || f.Contains("elektrisch") || f.Contains("electric") || HasWholeWord(f, "ev") || HasWholeWord(f, "bev");
        bool hasBenz = f.Contains("benzine") || f.Contains("petrol") || f.Contains("gasoline");
        bool hasDiesel = f.Contains("diesel");
        bool hasHybrid = f.Contains("hybride") || f.Contains("hybrid") || f.Contains("phev") || f.Contains("plug-in") || (hasElec && (hasBenz || hasDiesel));

        if (hasHybrid) return "hybride";
        if (hasElec) return "elektrisch";
        if (hasDiesel) return "diesel";
        if (f.Contains("lpg") || f.Contains("autogas")) return "lpg";
        if (f.Contains("cng") || f.Contains("aardgas")) return "cng";
        if (hasBenz) return "benzine";
        return f;
    }

    private static string NormalizeCarGearboxCategory(string rawGear)
    {
        string g = (rawGear ?? "").Trim().ToLowerInvariant();
        if (g == "") return "";
        if (g.Contains("automaat") || g.Contains("automatic") || HasWholeWord(g, "auto") || g.Contains("dsg") || g.Contains("tiptronic") || g.Contains("cvt") || g.Contains("s-tronic"))
        {
            return "automaat";
        }
        if (g.Contains("handgeschakeld") || g.Contains("handbak") || g.Contains("schakel") || g.Contains("manual"))
        {
            return "handgeschakeld";
        }
        return g;
    }

    public static string CheckCarFilters(Listing ad, SearchRule rule)
    {
        if (!rule.IsCarRule)
        {
            return "";
        }

        string combined = (ad.Title + " " + ad.Description).ToLowerInvariant();

        // Populate missing car fields from title/description when Marktplaats attributes didn't include them
        if (ad.CarMileageKm < 0)
        {
            Match mm = TextMileageRegex.Match(combined);
            if (mm.Success && int.TryParse(mm.Groups[1].Value.Replace(".", "").Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out int km) && km >= 1000)
            {
                ad.CarMileageKm = km;
            }
        }

        if (ad.CarYear <= 0)
        {
            int maxValidYear = DateTime.Now.Year + 1;
            int pickedYear = 0;
            foreach (Match ym in TextCarYearRegex.Matches(ad.Title))
            {
                if (!int.TryParse(ym.Groups[1].Value, out int y) || y > maxValidYear)
                {
                    continue;
                }

                // Skip Peugeot 2008 / 3008 / 5008 model numbers immediately after "peugeot"
                int prefixStart = Math.Max(0, ym.Index - 12);
                string before = ad.Title.Substring(prefixStart, ym.Index - prefixStart).TrimEnd().ToLowerInvariant();
                if (y is 2008 or 3008 or 5008 && before.EndsWith("peugeot", StringComparison.Ordinal))
                {
                    continue;
                }

                pickedYear = y;
            }
            if (pickedYear > 0)
            {
                ad.CarYear = pickedYear;
            }
        }

        if (ad.CarFuel == "")
        {
            string fuelText = ElectricFeatureRegex.Replace(combined, " ");
            if (fuelText.Contains("hybride") || fuelText.Contains("hybrid") || HasWholeWord(fuelText, "phev"))
            {
                ad.CarFuel = "Hybride";
            }
            else if (HasWholeWord(fuelText, "diesel") || HasWholeWord(fuelText, "tdi") || HasWholeWord(fuelText, "cdti") || HasWholeWord(fuelText, "dci"))
            {
                ad.CarFuel = "Diesel";
            }
            else if (HasWholeWord(fuelText, "lpg") || fuelText.Contains("autogas"))
            {
                ad.CarFuel = "LPG";
            }
            else if (HasWholeWord(fuelText, "benzine") || HasWholeWord(fuelText, "tsi") || HasWholeWord(fuelText, "tfsi") || HasWholeWord(fuelText, "vti"))
            {
                ad.CarFuel = "Benzine";
            }
            else if (fuelText.Contains("elektrisch") || fuelText.Contains("elektriciteit") || fuelText.Contains("electric") || HasWholeWord(fuelText, "bev"))
            {
                ad.CarFuel = "Elektrisch";
            }
        }

        if (ad.CarGearbox == "")
        {
            if (combined.Contains("automaat") || HasWholeWord(combined, "dsg") || combined.Contains("tiptronic") || HasWholeWord(combined, "cvt") || combined.Contains("s-tronic"))
            {
                ad.CarGearbox = "Automaat";
            }
            else if (combined.Contains("handgeschakeld") || combined.Contains("schakelbak") || combined.Contains("handbak"))
            {
                ad.CarGearbox = "Handgeschakeld";
            }
        }

        if (rule.MaxMileage > 0 && ad.CarMileageKm > rule.MaxMileage)
        {
            return $"Mileage {ad.CarMileageKm.ToString("#,0", CultureInfo.GetCultureInfo("nl-NL"))} km > max {rule.MaxMileage.ToString("#,0", CultureInfo.GetCultureInfo("nl-NL"))} km";
        }

        if (rule.MinYear > 0 && ad.CarYear > 0 && ad.CarYear < rule.MinYear)
        {
            return $"Year {ad.CarYear} < min {rule.MinYear}";
        }

        if (rule.Fuel != "" && ad.CarFuel != "")
        {
            string adFuelCat = NormalizeCarFuelCategory(ad.CarFuel);
            string[] allowedFuels = rule.Fuel.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            bool matchesFuel = allowedFuels.Any(f =>
            {
                string wantCat = NormalizeCarFuelCategory(f);
                return adFuelCat == wantCat || (wantCat != "benzine" && wantCat != "diesel" && ad.CarFuel.Contains(f, StringComparison.OrdinalIgnoreCase));
            });
            if (!matchesFuel)
            {
                return $"Fuel {ad.CarFuel} != {rule.Fuel}";
            }
        }

        if (rule.Gearbox != "" && ad.CarGearbox != "")
        {
            string adGearCat = NormalizeCarGearboxCategory(ad.CarGearbox);
            string[] allowedGears = rule.Gearbox.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            bool matchesGear = allowedGears.Any(g =>
                adGearCat == NormalizeCarGearboxCategory(g) || ad.CarGearbox.Contains(g, StringComparison.OrdinalIgnoreCase));
            if (!matchesGear)
            {
                return $"Gearbox {ad.CarGearbox} != {rule.Gearbox}";
            }
        }

        return "";
    }

    // Optional RDW-backed car filters: 'apk' skips expired APK, 'nap' skips Onlogisch odometer judgments.
    public static string CheckRdwFilters(Listing ad, SearchRule rule)
    {
        if (ad.RdwInfo == null)
        {
            return "";
        }

        if (rule.RequireApk && ad.RdwInfo.ApkExpired)
        {
            return $"RDW APK expired ({ad.RdwInfo.ApkExpiry})";
        }

        if (rule.RequireNap && ad.RdwInfo.OdometerJudgment.Contains("onlogisch", StringComparison.OrdinalIgnoreCase))
        {
            return $"RDW odometer {ad.RdwInfo.OdometerJudgment} (nap flag)";
        }

        return "";
    }

    public static readonly string[] DefaultAccessorySkipWords =
    {
        "kabel", "adapter", "oplader", "beugel", "houder", "hoes", "hoesje",
        "stylus", "amiibo", "filter", "accessoires", "boekje", "brochure"
    };

    private static readonly Regex IncludedBefore = new Regex(
        @"(?:\b(?:met|incl\.?|inclusief|inc\.?|with)\b|\s\+\s|\b(?<!\d\s)plus\b|\s&\s|\ben\b)[^:!?\n]{0,24}$",
        RegexOptions.Compiled);

    private static readonly Regex NonHoesWordsRegex = new Regex(
        @"\b(?:shoes|echoes)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly char[] AccessoryClauseSeparators = { ',', '!', '?', '\n', '\r', ';', ':' };

    // Checks if a listing title is an accessory from the global skip list, unless the search query asks for it,
    // it is included as part of a bundle ("met oplader", "incl. hoes", "+ kabels"), or negated ("zonder adapter").
    public static string FindAccessoryWord(string title, string searchQuery)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return "";
        }

        string lower = title.ToLowerInvariant();
        string qLower = searchQuery.ToLowerInvariant();
        foreach (string w in DefaultAccessorySkipWords)
        {
            if (qLower.Contains(w, StringComparison.Ordinal))
            {
                continue;
            }

            int index = lower.IndexOf(w, StringComparison.Ordinal);
            while (index >= 0)
            {
                // Avoid matching English "shoes" / "echoes" on Dutch "hoes"
                if (w == "hoes" && index > 0 && (lower[index - 1] == 's' || (index >= 2 && lower[index - 2] == 'e' && lower[index - 1] == 'c')))
                {
                    index = lower.IndexOf(w, index + 1, StringComparison.Ordinal);
                    continue;
                }

                string before = lower.Substring(0, index);
                int lastSep = before.LastIndexOfAny(AccessoryClauseSeparators);
                string sameClauseBefore = lastSep >= 0 ? before.Substring(lastSep + 1) : before;

                // Model names like "iPhone 14 Plus hoesje" or "B&O kabel" or "Stevige en mooie houder voor iPhone" are standalone accessories
                bool isModelPlus = Regex.IsMatch(sameClauseBefore, @"\b(?:iphone|galaxy|s\d+|ipad|note|pixel|oneplus|xiaomi)\s+\d+[a-z]?\s+plus\s*$", RegexOptions.IgnoreCase);
                bool isBrandAmp = Regex.IsMatch(sameClauseBefore, @"\b[a-z]&[a-z]\s*$", RegexOptions.IgnoreCase);
                bool isAdjectiveEn = Regex.IsMatch(sameClauseBefore, @"\ben\s+[a-z]+\s+$", RegexOptions.IgnoreCase) &&
                                     !Regex.IsMatch(sameClauseBefore, @"\b(?:met|incl\.?|inclusief|inc\.?|with)\b", RegexOptions.IgnoreCase) &&
                                     !sameClauseBefore.Contains(" + ", StringComparison.Ordinal) &&
                                     !Regex.IsMatch(sameClauseBefore, @"\b(?:ps[45]|xbox|switch|iphone|ipad|macbook|laptop|pc|monitor|camera)\b", RegexOptions.IgnoreCase);

                bool includedInBundle = !isModelPlus && !isBrandAmp && !isAdjectiveEn &&
                                        (IncludedBefore.IsMatch(sameClauseBefore) || NegationBeforeWord.IsMatch(sameClauseBefore));
                if (!includedInBundle)
                {
                    return w;
                }

                index = lower.IndexOf(w, index + 1, StringComparison.Ordinal);
            }
        }

        return "";
    }

    private static readonly Dictionary<string, string[]> TitleAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ps5"] = new[] { "playstation 5" },
        ["ps4"] = new[] { "playstation 4" },
        ["gameboy"] = new[] { "game boy" },
        ["pc"] = new[] { "computer", "desktop", "workstation" },
        ["computer"] = new[] { "pc", "desktop" },
        ["ram"] = new[] { "geheugen", "memory", "ddr3", "ddr4", "ddr5" },
        ["16gb"] = new[] { "2x8gb" },
        ["32gb"] = new[] { "2x16gb" },
        ["64gb"] = new[] { "2x32gb" },
    };

    private static readonly object AliasLock = new object();
    private static readonly Dictionary<string, List<string>> CustomTitleAliases = new(StringComparer.OrdinalIgnoreCase);
    private static string customAliasesPath = "";

    public static void LoadCustomAliases(string dataDir)
    {
        lock (AliasLock)
        {
            customAliasesPath = Path.Combine(dataDir, "aliases.json");
            CustomTitleAliases.Clear();
            if (!File.Exists(customAliasesPath))
            {
                return;
            }

            try
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(customAliasesPath));
                if (loaded != null)
                {
                    foreach (var kv in loaded)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                        {
                            CustomTitleAliases[kv.Key.Trim().ToLowerInvariant()] = kv.Value
                                .Where(v => !string.IsNullOrWhiteSpace(v))
                                .Select(v => v.Trim().ToLowerInvariant())
                                .Distinct()
                                .ToList();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BotLog.Write($"Couldn't read aliases.json: {ex.Message}");
            }
        }
    }

    public static bool AddCustomAlias(string word, string alias)
    {
        string k = word.Trim().ToLowerInvariant();
        string v = alias.Trim().ToLowerInvariant();
        if (k == "" || v == "" || k == v)
        {
            return false;
        }

        lock (AliasLock)
        {
            if (!CustomTitleAliases.TryGetValue(k, out List<string>? list))
            {
                list = new List<string>();
                CustomTitleAliases[k] = list;
            }

            if (list.Contains(v, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }

            list.Add(v);
            if (!string.IsNullOrEmpty(customAliasesPath))
            {
                string tmp = customAliasesPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(CustomTitleAliases, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, customAliasesPath, overwrite: true);
            }

            return true;
        }
    }

    public static bool HasAlias(string word, string alias)
    {
        if (TitleAliases.TryGetValue(word, out string[]? builtIn) &&
            builtIn.Contains(alias, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        lock (AliasLock)
        {
            return CustomTitleAliases.TryGetValue(word, out List<string>? custom) &&
                   custom.Contains(alias, StringComparer.OrdinalIgnoreCase);
        }
    }

    private static readonly HashSet<string> TitleIgnoredFaultWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "defect", "defecte", "kapot", "kapotte", "stuk", "broken", "faulty", "niet", "werkend",
        "geen", "beeld", "zwart", "scherm", "gaat", "aan", "meer", "knippert", "flikkert",
        "start", "op", "valt", "uit", "blauw", "piept", "oververhit", "herrie", "lawaai",
        "maakt", "veel", "drift", "stickdrift", "schade", "barst", "kras", "dode", "pixel",
        "zonder", "voet", "adapter", "voeding", "ssd", "oplader", "moet", "weg", "partij",
        "laadt", "signaal", "wordt", "heet", "fan", "disc", "drive", "windows"
    };

    private sealed class CachedQueryTokens
    {
        public required string LowerQuery { get; init; }
        public required string[] AllWords { get; init; }
        public required bool[] AllWordsHasDigit { get; init; }
        public required string[] CoreWords { get; init; }
        public required bool[] CoreWordsHasDigit { get; init; }
        public required string[][] CoreBuiltInSquashedAliases { get; init; }
    }

    private static readonly ConcurrentDictionary<string, CachedQueryTokens> QueryTokenCache =
        new ConcurrentDictionary<string, CachedQueryTokens>(StringComparer.OrdinalIgnoreCase);

    private static CachedQueryTokens GetCachedQuery(string searchText)
    {
        if (QueryTokenCache.TryGetValue(searchText, out CachedQueryTokens? cached))
        {
            return cached;
        }

        string lower = searchText.Trim().ToLowerInvariant();
        string[] rawWords = lower.Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries);
        bool[] allHasDigit = new bool[rawWords.Length];
        List<string> core = new List<string>(rawWords.Length);
        for (int i = 0; i < rawWords.Length; i++)
        {
            allHasDigit[i] = HasAnyDigit(rawWords[i]);
            if (!TitleIgnoredFaultWords.Contains(rawWords[i]))
            {
                core.Add(rawWords[i]);
            }
        }

        string[] coreArr = core.ToArray();
        bool[] coreHasDigit = new bool[coreArr.Length];
        string[][] builtInAliases = new string[coreArr.Length][];
        for (int i = 0; i < coreArr.Length; i++)
        {
            coreHasDigit[i] = HasAnyDigit(coreArr[i]);
            if (TitleAliases.TryGetValue(coreArr[i], out string[]? aliases))
            {
                builtInAliases[i] = aliases.Select(a => a.Replace(" ", "")).ToArray();
            }
            else
            {
                builtInAliases[i] = Array.Empty<string>();
            }
        }

        CachedQueryTokens built = new CachedQueryTokens
        {
            LowerQuery = lower,
            AllWords = rawWords,
            AllWordsHasDigit = allHasDigit,
            CoreWords = coreArr,
            CoreWordsHasDigit = coreHasDigit,
            CoreBuiltInSquashedAliases = builtInAliases
        };

        if (QueryTokenCache.Count > 2000)
        {
            QueryTokenCache.Clear();
        }
        QueryTokenCache[searchText] = built;
        return built;
    }

    private static bool HasAnyDigit(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsDigit(s[i])) return true;
        }
        return false;
    }

    public static bool QueryHasFaultWords(string searchText)
    {
        CachedQueryTokens q = GetCachedQuery(searchText);
        return q.CoreWords.Length < q.AllWords.Length;
    }

    // Light title check for Marktplaats: every non-fault word in the search query must appear in the title.
    public static bool MatchesTitle(string searchText, string title)
    {
        CachedQueryTokens q = GetCachedQuery(searchText);
        if (q.CoreWords.Length == 0)
        {
            return true;
        }

        string[] titleWords = title.ToLowerInvariant().Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries);
        string squashedTitle = string.Concat(titleWords);

        for (int wi = 0; wi < q.CoreWords.Length; wi++)
        {
            string word = q.CoreWords[wi];
            bool found = false;
            foreach (string tw in titleWords)
            {
                if (tw.StartsWith(word, StringComparison.Ordinal) ||
                    (HasAnyDigit(tw) && tw.Contains(word, StringComparison.Ordinal)))
                {
                    found = true;
                    break;
                }
            }

            if (!found && (word.Length >= 5 || q.CoreWordsHasDigit[wi]) && squashedTitle.Contains(word, StringComparison.Ordinal))
            {
                found = true;
            }

            if (!found && q.CoreBuiltInSquashedAliases[wi].Length > 0)
            {
                foreach (string alias in q.CoreBuiltInSquashedAliases[wi])
                {
                    // Short aliases like "pc" must match a whole word so "top conditie" doesn't match "computer"
                    if (alias.Length <= 3
                        ? titleWords.Any(tw => tw.Equals(alias, StringComparison.Ordinal))
                        : squashedTitle.Contains(alias, StringComparison.Ordinal))
                    {
                        found = true;
                        break;
                    }
                }
            }

            if (!found)
            {
                List<string>? customAliases = null;
                lock (AliasLock)
                {
                    if (CustomTitleAliases.TryGetValue(word, out List<string>? foundList))
                    {
                        customAliases = foundList.ToList();
                    }
                    else if (CustomTitleAliases.TryGetValue(q.LowerQuery, out List<string>? queryList))
                    {
                        customAliases = queryList.ToList();
                    }
                }

                if (customAliases != null)
                {
                    foreach (string alias in customAliases)
                    {
                        string squashedAlias = alias.Replace(" ", "");
                        if (squashedAlias.Length <= 3
                            ? titleWords.Any(tw => tw.Equals(squashedAlias, StringComparison.Ordinal))
                            : squashedTitle.Contains(squashedAlias, StringComparison.Ordinal))
                        {
                            found = true;
                            break;
                        }
                    }
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    private static readonly char[] WordSeparators =
    {
        ' ', '.', ',', '!', '?', '\n', '\r', '(', ')', '/', '-', ':', ';', '"', '\'', '+', '&'
    };

    // Matches a search query locally against a listing (used for Category Firehose, eBay.de & Tweakers V&A).
    // Uses cached query tokens + cached listing tokens + built-in aliases (e.g. ps5 <-> playstation 5).
    public static bool MatchesSearch(string searchText, Listing ad)
    {
        CachedQueryTokens q = GetCachedQuery(searchText);
        if (q.AllWords.Length == 0)
        {
            return false;
        }

        var (textWords, squashedText) = ad.GetSearchTokens(WordSeparators);
        bool isGermanSource = ad.Source.Equals("eBay.de", StringComparison.OrdinalIgnoreCase);

        for (int i = 0; i < q.AllWords.Length; i++)
        {
            string searchWord = q.AllWords[i];
            bool found = false;
            foreach (string textWord in textWords)
            {
                if (textWord.StartsWith(searchWord, StringComparison.Ordinal) ||
                    (HasAnyDigit(textWord) && textWord.Contains(searchWord, StringComparison.Ordinal)))
                {
                    found = true;
                    break;
                }
            }

            if (!found && (q.AllWordsHasDigit[i] || searchWord.Length >= 5) && squashedText.Contains(searchWord, StringComparison.Ordinal))
            {
                found = true;
            }

            // On German eBay.de, Dutch "defect" matches German "defekt"
            if (!found && isGermanSource && searchWord is "defect" or "defecte" or "kapot" or "kapotte" &&
                (textWords.Any(tw => tw.StartsWith("defekt", StringComparison.Ordinal) || tw.Equals("bastler", StringComparison.Ordinal)) ||
                 squashedText.Contains("defekt", StringComparison.Ordinal)))
            {
                found = true;
            }

            if (!found && TitleAliases.TryGetValue(searchWord, out string[]? aliases))
            {
                foreach (string alias in aliases)
                {
                    string sqAlias = alias.Replace(" ", "");
                    if (sqAlias.Length <= 3
                        ? textWords.Any(tw => tw.Equals(sqAlias, StringComparison.Ordinal))
                        : squashedText.Contains(sqAlias, StringComparison.Ordinal))
                    {
                        found = true;
                        break;
                    }
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsNotForSale(string title)
    {
        string lowerTitle = title.ToLowerInvariant();
        return lowerTitle.Contains("gezocht") ||
               lowerTitle.Contains("reparatie") ||
               lowerTitle.Contains("inkoop");
    }

    private static readonly string[] FaultWords =
    {
        "defect", "defecte", "kapot", "kapotte", "is stuk", "gaat stuk", "werkt niet", "niet werkend",
        "doet het niet", "doet niks", "doet niets", "doet helemaal niks",
        "geen beeld", "geen stroom", "geen signaal", "geen geluid", "leest geen",
        "valt uit", "slaat af", "gaat niet aan", "gaat niet meer aan", "niet aangaat", "niet meer aangaat",
        "niet meer aan", "start niet", "laadt niet", "niet meer goed", "werkt niet goed", "werkt niet altijd",
        "werkt half", "half werkend", "beperkt werkend", "werkt soms", "hapert", "loopt vast", "blijft hangen",
        "vastloper", "herstart steeds", "herstart vanzelf", "blijft herstarten", "geen wifi", "geen bluetooth",
        "herrie", "lawaai", "oververhit", "oververhitting", "wordt heet", "wordt erg warm",
        "zwart scherm", "blauw scherm", "bluescreen", "knippert", "flikkert", "strepen", "piept", "bootloop",
        "dode pixel", "dode pixels", "pixelfout",
        "barst", "barstje", "barsten", "gebarsten", "gebroken", "kapotgevallen", "gevallen", "schermschade",
        "scherm beschadigd", "beschadigd scherm", "stickdrift", "stick drift", "drift", "vermoedelijk",
        "fan kapot", "ventilator kapot",
        "voor onderdelen", "als onderdelen", "voor parts", "for parts", "reparatie nodig", "te repareren", "klusser",
        "handige harry", "handig is", "knutselaar", "zoals hij is", "zoals deze is", "zoals het is", "as is",
        "zonder adapter", "zonder voet", "zonder voeding", "zonder ssd", "zonder harde schijf", "zonder oplader",
        "broken", "not working", "faulty"
    };

    private static readonly string[] NotWords = { "geen ", "zonder ", "niet ", "nooit ", "geen enkele ", "zonder enige " };

    public static string FindFaultWord(Listing ad)
    {
        if (ad.Condition.Equals("niet werkend", StringComparison.OrdinalIgnoreCase))
        {
            return "niet werkend";
        }

        string[] words = (ad.Title + " " + ad.Description).ToLowerInvariant()
            .Split(new char[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        string text = string.Join(" ", words);

        foreach (string faultWord in FaultWords)
        {
            if (HasWholeWord(text, faultWord))
            {
                return faultWord;
            }
        }

        return "";
    }

    private static bool HasWholeWord(string text, string word)
    {
        int index = text.IndexOf(word, StringComparison.Ordinal);
        while (index >= 0)
        {
            int end = index + word.Length;
            bool startOk = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
            bool endOk = end == text.Length || !char.IsLetterOrDigit(text[end]);

            string before = text.Substring(0, index);
            bool negated = NegationBeforeWord.IsMatch(before);
            if (!negated)
            {
                foreach (string notWord in NotWords)
                {
                    if (before.EndsWith(notWord, StringComparison.Ordinal) &&
                        (before.Length == notWord.Length || !char.IsLetterOrDigit(before[before.Length - notWord.Length - 1])))
                    {
                        negated = true;
                        break;
                    }
                }
            }

            if (startOk && endOk && !negated)
            {
                return true;
            }

            index = text.IndexOf(word, index + 1, StringComparison.Ordinal);
        }

        return false;
    }

    private static readonly string[] ComputerSearchMarkers =
    {
        "pc", "laptop", "desktop", "thinkpad", "optiplex", "elitedesk", "prodesk", "tiny", "micro", "nuc", "macbook",
        "imac", "mac mini", "mac studio", "chromebook", "surface"
    };

    private static readonly string[] BuiltInSpecDeviceMarkers =
    {
        "ps5", "ps4", "playstation", "xbox", "switch", "steam deck", "rog ally",
        "ipad", "iphone", "samsung", "galaxy", "pixel", "tablet", "nas", "server"
    };

    public static bool IsWholeComputerQuery(string query)
    {
        string qLower = (query ?? "").ToLowerInvariant();
        return qLower != "" && ComputerSearchMarkers.Any(m => HasWholeWord(qLower, m));
    }

    // Catches 1st-5th gen Intel Core (e.g. i5-4570, i7 3770, i5 750) plus ancient Intel/AMD CPUs,
    // without matching RTX GPU models (i7 4070Ti / i5 3060), years (i5 2024), SSD sizes (i5 512 GB), or PSUs (i7 750W).
    private static readonly Regex OldIntelGenRegex = new Regex(
        @"\bi[357][\s\-]?(?!(?:30[5-9]0|40[6-9]0|50[6-9]0)\b)(?:(?:2[1-9]\d{2}|[345]\d{3})(?:k[fs]?|f|t|s|u|y|m[q]?|h[qk]?|qm|eq|p|r|c|b|x[e]?)?|[56789]\d{2}(?:k|s|u|m|q|x)?)\b(?!\s*(?:gb|tb|mb|w|watt|euro|eur|€)\b)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex OldCpuNamedRegex = new Regex(
        @"\b(?:core\s*2\s*(?:duo|quad)|pentium(?:\s+(?:d|4|dual|g\d{3,4}))?|celeron|intel\s+atom|amd\s+fx[\s\-]?\d{4}|fx[\s\-]?[468]\d{3}|athlon\s*(?:ii|64|x[24])|phenom|sempron|a[468][\s\-]\d{4}|a10[\s\-]\d{4})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string FindOldCpu(Listing ad, string searchQuery)
    {
        string qLower = searchQuery.ToLowerInvariant();
        string combined = (ad.Title + " " + ad.Description).ToLowerInvariant();

        bool isComputerSearch = false;
        foreach (string marker in ComputerSearchMarkers)
        {
            if (HasWholeWord(qLower, marker))
            {
                isComputerSearch = true;
                break;
            }
        }

        if (!isComputerSearch)
        {
            return "";
        }

        Match genMatch = OldIntelGenRegex.Match(combined);
        if (genMatch.Success && !qLower.Contains(genMatch.Value, StringComparison.OrdinalIgnoreCase))
        {
            return genMatch.Value.Trim();
        }

        Match namedMatch = OldCpuNamedRegex.Match(combined);
        if (namedMatch.Success && !qLower.Contains(namedMatch.Value, StringComparison.OrdinalIgnoreCase))
        {
            return namedMatch.Value.Trim();
        }

        return "";
    }

    private static readonly string[] ScamPhrases =
    {
        "tikkie vooruit", "vooraf betalen", "overschrijven vooraf", "alleen overschrijven",
        "geen kopersbescherming", "buiten marktplaats", "stuur een whatsapp", "via whatsapp",
        "mail mij op", "western union", "giftcard", "cadeaukaart", "crypto"
    };

    public static string FindScamSigns(Listing ad)
    {
        if (ad.Source.Equals("Coolblue Tweedekans", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        List<string> signs = new List<string>();
        double effectivePrice = ad.Price > 0 ? ad.Price : ad.HighestBid;
        string lowerDesc = (ad.Title + " " + ad.Description).ToLowerInvariant();

        if (IsRiskyNewAccount(ad) && effectivePrice >= 50)
        {
            signs.Add(ad.CanShip ? "0 yr / 0 reviews / unverified (shipping)" : "0 yr / 0 reviews / unverified");
        }

        foreach (string phrase in ScamPhrases)
        {
            if (lowerDesc.Contains(phrase, StringComparison.Ordinal))
            {
                signs.Add($"mentions \"{phrase}\"");
                break;
            }
        }

        if (ad.PhotoCount == 1 && effectivePrice >= 100 && ad.SellerYears == 0 &&
            ad.SellerVerificationKnown && !ad.SellerVerified &&
            ad.TypicalPrice > 0 && effectivePrice <= ad.TypicalPrice * 0.40)
        {
            signs.Add("1 photo & suspiciously cheap");
        }

        return string.Join(" · ", signs);
    }

    private static readonly (string Label, bool Valuable, string[] Patterns, string[] QueryExcludeTokens)[] BonusComponents =
    {
        // Valuable extras -> 🎁 tag + 1.5x max price boost
        ("moederbord", true, new[] { "moederbord", "mainboard", "motherboard" }, new[] { "moederbord", "mainboard", "motherboard", "b450", "b550", "b650", "x570", "x670", "z690", "z790", "am4", "am5" }),
        ("ram", true, new[] { "werkgeheugen", "ddr5", "ddr4", "ram" }, new[] { "ram", "werkgeheugen", "ddr4", "ddr5", "sodimm", "geheugen" }),
        ("ssd", true, new[] { "nvme", "ssd" }, new[] { "ssd", "nvme", "m.2" }),
        ("videokaart", true, new[] { "videokaart", "gpu" }, new[] { "gpu", "videokaart", "rtx", "gtx", "rx ", "radeon", "geforce" }),
        ("voeding", true, new[] { "voeding", "psu" }, new[] { "voeding", "psu" }),
        ("monitor", true, new[] { "monitor" }, new[] { "monitor", "odyssey", "ultragear", "ultrawide" }),
        ("processor", true, new[] { "processor", "cpu" }, new[] { "cpu", "processor", "ryzen", "core i", "5600", "5700", "5800", "7600", "7800", "9800", "12400", "12600", "12700", "13600", "13700", "14600", "14700" }),
        // Small extras -> 🎁 tag only, no max price boost
        ("koeler", false, new[] { "waterkoeling", "cpu koeler", "cpu-koeler", "koeler", "aio" }, new[] { "koeler", "waterkoeling", "aio", "noctua" }),
        ("kast", false, new[] { "behuizing", "kast" }, new[] { "kast", "behuizing", "pc case" }),
        ("controller", false, new[] { "controllers", "controller" }, new[] { "controller", "dualsense", "joycon", "joy-con" }),
        ("games", false, new[] { "spellen", "games" }, new[] { "game", "games", "spel", "spellen" }),
        ("toetsenbord", false, new[] { "toetsenbord" }, new[] { "toetsenbord", "keyboard" }),
        ("muis", false, new[] { "muis" }, new[] { "muis", "mouse" })
    };

    private static readonly Regex StockCoolerRegex = new Regex(
        @"\b(?:originele?|stock|wraith|boxed?|standaard|meegeleverde)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] CpuOrMotherboardMarkers =
    {
        "ryzen", "core i3", "core i5", "core i7", "core i9", "core ultra", "processor",
        "5600", "5700", "5800", "5900", "5950", "7500f", "7600", "7700", "7800", "7900", "7950",
        "9600", "9700", "9800", "9900", "9950",
        "12400", "12600", "12700", "12900", "13400", "13600", "13700", "13900", "14400", "14600", "14700", "14900",
        "moederbord", "mainboard", "motherboard", "b450", "b550", "b650", "b850",
        "x570", "x670", "x870", "z690", "z790", "am4", "am5", "lga1700", "lga1851"
    };

    private static readonly string[] GpuQueryMarkers =
    {
        "rtx", "gtx", "rx ", "radeon", "geforce", "gpu", "videokaart", "arc a", "arc b"
    };

    private static readonly Regex PsuWattageRegex = new Regex(
        @"\b\d{3,4}\s*w(?:att)?\b|\bpsu\b|\b(?:corsair|seasonic|be\s*quiet|evga|cooler\s*master|fractal|thermaltake|silverstone)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex CompatibilityContextRegex = new Regex(
        @"\b(?:gebruikt|getest|werkt|werkend|compatibel|geschikt|ondersteunt|voor|op|in\s+combinatie)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PostItemNegationRegex = new Regex(
        @"^\s*(?:niet\s+(?:inbegrepen|meegeleverd|erbij)|excl\.?|exclusief)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Whether a listing priced between max and 1.5x max is worth a speculative full-page fetch to
    // look for a valuable bonus buried lower in the description (e.g. "gratis moederbord").
    // Scoped strictly to CPU & motherboard searches so GPUs, consoles, phones, monitors, and whole PCs
    // never burn request budget on market-priced listings. (Bonuses visible in title/snippet still work everywhere.)
    public static bool CanHaveHiddenValuableBonus(SearchRule rule)
    {
        if (rule.IsCarRule || rule.SubCategory is 353 or 339 or 325 or 328 or 336 || rule.Category is "356" or "820" or "445")
        {
            return false;
        }

        string qLower = (rule.Query ?? "").ToLowerInvariant();
        if (qLower == "" || ComputerSearchMarkers.Any(m => HasWholeWord(qLower, m)) ||
            GpuQueryMarkers.Any(g => qLower.Contains(g, StringComparison.Ordinal)))
        {
            return false;
        }

        if (rule.SubCategory == 343 || HasWholeWord(qLower, "cpu"))
        {
            return true;
        }

        foreach (string marker in CpuOrMotherboardMarkers)
        {
            bool isNumericOnly = marker.All(char.IsDigit);
            if (isNumericOnly ? HasWholeWord(qLower, marker) : qLower.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static readonly Regex BonusPrefixRegex = new Regex(
        @"(?:\b(?:inclusief|incl\.?|met|gratis|cadeau|kado|extra|plus)\b|\+)[ \t]*(?:(?:een|de|het|ook|nog|extra|nieuwe|goede|originele|stock|wraith|\d+x?)[ \t]+){0,3}(?<rest>[a-z0-9][a-z0-9\- \t/+]{1,48})",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex BonusSuffixRegex = new Regex(
        @"(?<item>\b(?:moederbord|mainboard|motherboard|ram|werkgeheugen|ddr4|ddr5|koeler|cpu[\s-]?koeler|waterkoeling|aio|voeding|psu|kast|behuizing|ssd|nvme|processor|cpu|videokaart|gpu|controllers?|games|spellen|monitor|toetsenbord|muis)\b)[ \t]+(?:erbij|gratis|cadeau|kado|meegeleverd|inbegrepen|krijg[ \t]+je[ \t]+erbij)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex GenericGratisBonusRegex = new Regex(
        @"\b(?:gratis|cadeau|kado)[ \t]+(?<item>[a-z0-9][a-z0-9\-]{2,24}(?:[ \t]+[a-z0-9][a-z0-9\-]{2,20})?)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex BonusNegationTailRegex = new Regex(
        @"\b(?:geen|zonder|excl\.?|exclusief|niet|niet\s+inclusief|niet\s+incl\.?|niet\s+met|niet\s+erbij)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> NonBonusWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "verzenden", "verzending", "ophalen", "afhalen", "bezorgen", "bezorging", "parkeren", "testen",
        "gekregen", "gehad", "gekocht", "gedaan", "gegeven", "tip", "doen", "op", "te", "voor", "als",
        "doos", "bon", "factuur", "garantie", "kabel", "kabels", "boekje", "handleiding", "stroomkabel",
        "af", "thuis", "proberen", "kijken", "bieden", "info", "advies", "hulp", "check",
        "erbij", "bij", "mee", "van", "een", "het", "de", "ook", "nog", "wel", "niet", "geen",
        "originele", "stock", "wraith", "box", "boxed"
    };

    // Detects bundle/freebie extras in title or description.
    public static string FindBundleBonus(string description, string searchQuery = "") =>
        FindBundleBonus(description, searchQuery, out _);

    // Splits bonuses into two tiers:
    // - Valuable extras (moederbord, RAM, SSD, videokaart, voeding, monitor, processor) -> 🎁 tag + allowPriceBoost = true (1.5x limit)
    // - Small extras (koeler, kast, controller, games, toetsenbord, muis, generic freebies) -> 🎁 tag only, allowPriceBoost = false
    // Stock/boxed/Wraith coolers are ignored completely.
    public static string FindBundleBonus(string description, string searchQuery, out bool allowPriceBoost)
    {
        allowPriceBoost = false;
        if (string.IsNullOrWhiteSpace(description))
        {
            return "";
        }

        string lower = description.ToLowerInvariant();
        string qLower = (searchQuery ?? "").ToLowerInvariant();
        bool isWholeComputerSearch = qLower != "" && ComputerSearchMarkers.Any(m => HasWholeWord(qLower, m));
        bool isBuiltInSpecDevice = qLower != "" && BuiltInSpecDeviceMarkers.Any(m => HasWholeWord(qLower, m));
        bool isPcComponentQuery = qLower != "" && (
            HasWholeWord(qLower, "cpu") ||
            CpuOrMotherboardMarkers.Any(m => m.All(char.IsDigit) ? HasWholeWord(qLower, m) : qLower.Contains(m, StringComparison.Ordinal)) ||
            GpuQueryMarkers.Any(g => qLower.Contains(g, StringComparison.Ordinal)) ||
            HasWholeWord(qLower, "kast") || HasWholeWord(qLower, "behuizing") ||
            HasWholeWord(qLower, "ram") || qLower.Contains("ddr4") || qLower.Contains("ddr5"));
        List<string> found = new List<string>();
        bool hasValuable = false;

        bool IsQueryItem(string label, string[] queryExcludes)
        {
            if (isWholeComputerSearch &&
                label is "moederbord" or "ram" or "koeler" or "voeding" or "kast" or "ssd" or "processor" or "videokaart")
            {
                return true;
            }

            if (isBuiltInSpecDevice && label is "ram" or "ssd" or "processor" or "voeding")
            {
                return true;
            }

            if (qLower == "")
            {
                return false;
            }
            foreach (string ex in queryExcludes)
            {
                if (qLower.Contains(ex, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        bool IsNegatedBefore(int index)
        {
            int start = Math.Max(0, index - 28);
            string before = lower.Substring(start, index - start).TrimEnd();
            return BonusNegationTailRegex.IsMatch(before);
        }

        void TryAddComponent(string textFragment, int matchStartIndex, int matchLength)
        {
            if (IsNegatedBefore(matchStartIndex))
            {
                return;
            }

            // Skip usage/compatibility phrases like "gebruikt met Ryzen CPU" or "geschikt voor ... met DDR4 RAM"
            int preStart = Math.Max(0, matchStartIndex - 28);
            string pre = lower.Substring(preStart, matchStartIndex - preStart).TrimEnd();
            if (CompatibilityContextRegex.IsMatch(pre))
            {
                return;
            }

            int afterStart = Math.Min(lower.Length, matchStartIndex + matchLength);
            string afterTail = lower.Substring(afterStart, Math.Min(32, lower.Length - afterStart));
            if (PostItemNegationRegex.IsMatch(afterTail))
            {
                return;
            }

            int ctxStart = Math.Max(0, matchStartIndex - 20);
            int ctxEnd = Math.Min(lower.Length, matchStartIndex + matchLength + 20);
            string localContext = lower.Substring(ctxStart, ctxEnd - ctxStart);

            foreach (var (label, valuable, patterns, queryExcludes) in BonusComponents)
            {
                if (found.Contains(label) || IsQueryItem(label, queryExcludes))
                {
                    continue;
                }

                foreach (string pat in patterns)
                {
                    if (!HasWholeWord(textFragment, pat))
                    {
                        continue;
                    }

                    // Ignore stock/boxed/Wraith coolers (standard CPU box contents, not a real extra)
                    if (label == "koeler" && pat != "waterkoeling" && pat != "aio" && StockCoolerRegex.IsMatch(localContext))
                    {
                        break;
                    }

                    // "voeding" means an ordinary power brick on monitors/consoles/gadgets; only boost as valuable ATX PSU
                    // on PC-component searches or when wattage/PSU brand is stated.
                    bool effectiveValuable = valuable;
                    if (label == "voeding" && !isPcComponentQuery && !PsuWattageRegex.IsMatch(localContext))
                    {
                        if (pat == "voeding")
                        {
                            break;
                        }
                        effectiveValuable = false;
                    }

                    found.Add(label);
                    if (effectiveValuable)
                    {
                        hasValuable = true;
                    }
                    break;
                }
            }
        }

        // 1. Prefix patterns: "inclusief/met/+/gratis/cadeau ... moederbord, ram, koeler, voeding, kast..."
        foreach (Match m in BonusPrefixRegex.Matches(lower))
        {
            string rest = m.Groups["rest"].Value;
            // Cut at sentence/clause boundaries that introduce negations like "zonder ..."
            int negSplit = rest.IndexOf(" zonder ", StringComparison.Ordinal);
            if (negSplit >= 0) rest = rest.Substring(0, negSplit);
            int exclSplit = rest.IndexOf(" excl", StringComparison.Ordinal);
            if (exclSplit >= 0) rest = rest.Substring(0, exclSplit);
            TryAddComponent(rest, m.Index, m.Length);
        }

        // 2. Suffix patterns: "moederbord erbij", "koeler gratis", "voeding cadeau", "ram meegeleverd"
        foreach (Match m in BonusSuffixRegex.Matches(lower))
        {
            TryAddComponent(m.Groups["item"].Value, m.Index, m.Length);
        }

        if (found.Count > 0)
        {
            allowPriceBoost = hasValuable;
            return string.Join(" + ", found.Take(3)) + " erbij";
        }

        // 3. Fallback for explicit "gratis <item>" / "cadeau <item>" (tag only, never boosts max price)
        foreach (Match m in GenericGratisBonusRegex.Matches(lower))
        {
            if (IsNegatedBefore(m.Index))
            {
                continue;
            }

            string rawItem = m.Groups["item"].Value.Trim();
            string[] words = rawItem.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0 || NonBonusWords.Contains(words[0]))
            {
                continue;
            }
            if (words.Length > 1 && NonBonusWords.Contains(words[1]))
            {
                rawItem = words[0];
            }
            if (rawItem.Length < 3 || NonBonusWords.Contains(rawItem))
            {
                continue;
            }
            // Ignore stock coolers here too
            if (rawItem.Contains("koeler", StringComparison.Ordinal) &&
                StockCoolerRegex.IsMatch(lower.Substring(Math.Max(0, m.Index - 15), Math.Min(lower.Length - Math.Max(0, m.Index - 15), m.Length + 30))))
            {
                continue;
            }
            // Ignore "als cadeau" / "voor cadeau"
            int start = Math.Max(0, m.Index - 10);
            string before = lower.Substring(start, m.Index - start).TrimEnd();
            if (before.EndsWith("als", StringComparison.Ordinal) || before.EndsWith("voor", StringComparison.Ordinal))
            {
                continue;
            }

            return $"{rawItem} erbij";
        }

        return "";
    }
}
