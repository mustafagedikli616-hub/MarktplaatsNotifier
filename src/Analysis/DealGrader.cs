namespace MarktplaatsNotifier;

public enum DealGrade
{
    None = 0,
    Bidding = 1,
    Check = 2,
    Good = 3,
    Bargain = 4,
    Steal = 5
}

public enum SellerRiskLevel
{
    None = 0,
    Unknown = 1,
    Caution = 2,
    High = 3
}

public sealed record DealGradeEvaluation(
    DealGrade Grade,
    double NormalPrice,
    double PctUnder,
    double SavingEuros,
    string Reason,
    DealGrade PriceGrade = DealGrade.None,
    SellerRiskLevel SellerRisk = SellerRiskLevel.None,
    string SellerRiskReason = "",
    bool SellerDataKnown = false);

// Deterministic deal grading based on % under normal market price, minimum € saving threshold,
// warning-sign checks, and downgrade-only AI integration (AI can only downgrade, never upgrade).
public static class DealGrader
{
    public const double StealMinPct = 50.0;
    public const double BargainMinPct = 35.0;
    public const double GoodMinPct = 20.0;

    private static readonly string[] AiScamRedFlagMarkers =
    {
        "scam", "oplicht", "nep", "fake", "namaak", "counterfeit", "verdacht", "onbetrouwbaar",
        "red flag", "whatsapp", "tikkie", "lege doos", "alleen doos", "empty box", "box only",
        "stock photo", "stockfoto"
    };

    private static readonly string[] AiUnexpectedDamageMarkers =
    {
        "kapot", "defect", "barst", "beschadigd", "waterschade", "broken", "cracked", "damaged"
    };

    public static DealGradeEvaluation Evaluate(Listing ad, SearchRule? rule, double normalPrice)
    {
        double askingPrice = ad.IsAuction ? 0 : Filters.GetEffectiveAskingPrice(ad);
        bool isBidWithoutPrice = ad.IsAuction || (askingPrice <= 0 && !ad.PriceType.Equals("FREE", StringComparison.OrdinalIgnoreCase));
        double pctUnder = normalPrice > 0 && !isBidWithoutPrice
            ? Math.Round((normalPrice - askingPrice) / normalPrice * 100.0, 4)
            : 0;
        double saving = normalPrice > 0 && !isBidWithoutPrice
            ? Math.Round(normalPrice - askingPrice, 2)
            : 0;

        // Compute pure price-based deal quality SEPARATELY from seller risk (#32) so both signals stay visible together.
        DealGrade priceGrade;
        string priceReason;
        if (isBidWithoutPrice)
        {
            priceGrade = DealGrade.Bidding;
            priceReason = "Bid ad without fixed price";
        }
        else if (normalPrice <= 0)
        {
            priceGrade = DealGrade.None;
            priceReason = "";
        }
        else if (pctUnder >= StealMinPct)
        {
            priceGrade = DealGrade.Steal;
            priceReason = $"{pctUnder:0.#}% under normal";
        }
        else if (pctUnder >= BargainMinPct)
        {
            priceGrade = DealGrade.Bargain;
            priceReason = $"{pctUnder:0.#}% under normal";
        }
        else if (pctUnder >= GoodMinPct)
        {
            priceGrade = DealGrade.Good;
            priceReason = $"{pctUnder:0.#}% under normal";
        }
        else
        {
            priceGrade = DealGrade.None;
            priceReason = "";
        }

        bool sellerDataKnown = ad.SellerDataKnown;
        string warningReason = FindWarningReason(ad, rule, normalPrice, askingPrice, isBidWithoutPrice);
        if (warningReason != "")
        {
            SellerRiskLevel riskLevel = warningReason.Contains("New unverified", StringComparison.OrdinalIgnoreCase) ||
                                        warningReason.Contains("Too cheap", StringComparison.OrdinalIgnoreCase) ||
                                        warningReason.Contains("Suspiciously cheap", StringComparison.OrdinalIgnoreCase) ||
                                        warningReason.Contains("repost", StringComparison.OrdinalIgnoreCase)
                ? SellerRiskLevel.High
                : SellerRiskLevel.Caution;
            // Keep Grade = Check for silent notification safety while preserving PriceGrade so alerts show BOTH deal estimate & risk warning.
            return new DealGradeEvaluation(
                Grade: DealGrade.Check,
                NormalPrice: normalPrice,
                PctUnder: pctUnder,
                SavingEuros: saving,
                Reason: warningReason,
                PriceGrade: priceGrade,
                SellerRisk: riskLevel,
                SellerRiskReason: warningReason,
                SellerDataKnown: sellerDataKnown);
        }

        SellerRiskLevel baselineRisk = sellerDataKnown ? SellerRiskLevel.None : SellerRiskLevel.Unknown;
        return new DealGradeEvaluation(
            Grade: priceGrade,
            NormalPrice: normalPrice,
            PctUnder: pctUnder,
            SavingEuros: saving,
            Reason: priceReason,
            PriceGrade: priceGrade,
            SellerRisk: baselineRisk,
            SellerRiskReason: "",
            SellerDataKnown: sellerDataKnown);
    }

    private static string FindWarningReason(Listing ad, SearchRule? rule, double normalPrice, double askingPrice, bool isBidWithoutPrice)
    {
        if (ad.Source.Equals("Coolblue Tweedekans", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        if (Filters.IsRiskyNewAccount(ad))
        {
            return "New unverified account";
        }

        string scamSigns = !string.IsNullOrEmpty(ad.ScamWarning) ? ad.ScamWarning : Filters.FindScamSigns(ad);
        if (scamSigns != "")
        {
            return scamSigns;
        }

        if (ad.CrossSellerRepost)
        {
            return "Cross-seller repost";
        }

        if (ad.IsStockPhoto)
        {
            return ad.StockPhotoWarning != "" ? ad.StockPhotoWarning : "Stock/catalog photo";
        }

        if (ad.UsedFallbackParse)
        {
            return "Fallback price parse — verify on site";
        }

        if (!isBidWithoutPrice && askingPrice > 0 && normalPrice > 0)
        {
            // Strictly under 50% (< 0.50, NOT <= 0.50 so exact 50% boundary grades cleanly as Steal) in scam-heavy categories
            if (askingPrice < normalPrice * 0.50 && Filters.IsScamHeavyCategory(ad, rule))
            {
                return "Too cheap for high-scam category — check seller";
            }

            // Extremely cheap (< 25% of normal on >= €100 item) warrants verification even outside scam-heavy categories
            if (normalPrice >= 100 && askingPrice < normalPrice * 0.25)
            {
                return "Suspiciously cheap (<25% of normal) — check seller";
            }
        }

        return "";
    }

    // Applies the AI verdict as a DOWNGRADE-ONLY adjustment to the deterministic DealGrade.
    // The AI can downgrade Steal/Bargain/Good -> Good/Check for red flags or SKIP/MAYBE,
    // and can NEVER upgrade None -> Good, Good -> Bargain/Steal, or Check -> Steal.
    public static void ApplyAiDowngrade(Listing ad, bool isDefectRule = false)
    {
        if (ad.DealGrade is DealGrade.None or DealGrade.Check or DealGrade.Bidding)
        {
            return;
        }

        bool hasRedFlag = ad.IsStockPhoto ||
                          ad.AiVerdict.Equals("MISMATCH", StringComparison.OrdinalIgnoreCase) ||
                          AiReasonHasRedFlag(ad.AiReason, isDefectRule);

        if (hasRedFlag || ad.AiVerdict.Equals("SKIP", StringComparison.OrdinalIgnoreCase))
        {
            ad.DealGrade = DealGrade.Check;
            if (ad.DealGradeReason == "" || !ad.DealGradeReason.Contains("AI", StringComparison.OrdinalIgnoreCase))
            {
                string detail = !string.IsNullOrWhiteSpace(ad.AiReason) ? ad.AiReason : $"AI {ad.AiVerdict}";
                ad.DealGradeReason = $"AI downgrade: {detail}";
            }
            return;
        }

        if (ad.AiVerdict.Equals("MAYBE", StringComparison.OrdinalIgnoreCase) &&
            ad.DealGrade is DealGrade.Steal or DealGrade.Bargain)
        {
            ad.DealGrade = DealGrade.Good;
            ad.DealGradeReason = string.IsNullOrWhiteSpace(ad.AiReason)
                ? "AI MAYBE (downgraded to silent Good)"
                : $"AI MAYBE: {ad.AiReason}";
        }
    }

    private static bool AiReasonHasRedFlag(string? reason, bool isDefectRule)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return false;
        }

        string lower = reason.ToLowerInvariant();
        foreach (string marker in AiScamRedFlagMarkers)
        {
            if (lower.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        if (!isDefectRule)
        {
            foreach (string marker in AiUnexpectedDamageMarkers)
            {
                if (lower.Contains(marker, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // Computes the effective minimum euro saving for a listing:
    // - Defect/repair searches are exempt (returns 0).
    // - Explicit per-search minsave=N flag overrides the default (0 disables, >0 sets exact €N).
    // - Default scales with product price: min(defaultMinSavingEuros, max(€15, 25% of normal)) so
    //   small flips like €80 NVMe SSDs / RAM kits only need €20 saving while €25 items still need €15
    //   (killing €15/40%-off noise) and €160+ hardware requires the full €40 saving.
    public static double ComputeEffectiveMinSaving(SearchRule rule, double normalPrice, int defaultMinSavingEuros)
    {
        if (rule.Defect || Filters.QueryHasFaultWords(rule.Query))
        {
            return 0;
        }

        if (normalPrice <= 0)
        {
            return 0;
        }

        if (rule.MinSave >= 0)
        {
            return rule.MinSave;
        }

        if (defaultMinSavingEuros <= 0)
        {
            return 0;
        }

        double scaled = Math.Max(15.0, Math.Round(normalPrice * 0.25));
        return Math.Min(defaultMinSavingEuros, scaled);
    }

    // Enforces minimum euro saving (normal price - asking price >= effectiveMinSaving) to suppress cheap-item noise
    // while keeping worthwhile small flips (NVMe/RAM) and per-search minsave=N overrides working cleanly.
    // Exempts defect/repair searches and unknown products (normalPrice <= 0).
    public static bool PassesMinimumSaving(
        Listing ad,
        SearchRule rule,
        double normalPrice,
        int minSavingEuros,
        out string skipReason)
    {
        skipReason = "";

        double effectiveMin = ComputeEffectiveMinSaving(rule, normalPrice, minSavingEuros);
        if (effectiveMin <= 0)
        {
            return true;
        }

        bool isBidWithoutPrice = ad.Price <= 0 && !ad.PriceType.Equals("FREE", StringComparison.OrdinalIgnoreCase);
        if (isBidWithoutPrice)
        {
            // Pure bid ad has no asking price yet; only skip if even €0 wouldn't meet effectiveMin
            if (normalPrice < effectiveMin)
            {
                skipReason = $"Normal price {Listing.FormatEuro(normalPrice)} < min saving {Listing.FormatEuro(effectiveMin)}";
                return false;
            }
            return true;
        }

        double askingPrice = ad.Price > 0 ? ad.Price : 0;
        double saving = Math.Round(normalPrice - askingPrice, 2);
        if (saving < effectiveMin)
        {
            skipReason = $"Saving {Listing.FormatEuro(Math.Max(0, saving))} < min {Listing.FormatEuro(effectiveMin)} (normal {Listing.FormatEuro(normalPrice)})";
            return false;
        }

        return true;
    }

    public static bool ShouldPingLoudly(DealGrade grade) =>
        grade is DealGrade.Steal or DealGrade.Bargain;

    public static string FormatGradeBadge(DealGrade grade, bool dutch = false) => grade switch
    {
        DealGrade.Steal => "🔥 STEAL",
        DealGrade.Bargain => "⭐ BARGAIN",
        DealGrade.Good => "👍 GOOD",
        DealGrade.Check => dutch ? "⚠️ CHECK VERKOPER" : "⚠️ CHECK",
        DealGrade.Bidding => dutch ? "🔨 BIEDEN" : "🔨 BIDDING",
        _ => ""
    };
}
