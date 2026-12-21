using System.Globalization;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

public sealed record BundleComponentEstimate(
    string Slot,         // cpu | motherboard | ram | gpu | ssd | psu | case
    string Label,
    string VariantKey,
    double AskingEstimate,
    double? ConfirmedResaleEstimate,
    int SampleCount,
    bool IsThinData,
    double LowEstimate,
    double HighEstimate);

public sealed record BundleStrategyComparison(
    double PurchasePrice,
    double ExtraPartsCost,
    double OtherCosts,
    double ComboResaleEstimate,
    double PartOutResaleEstimate,
    double CompletePcResaleEstimate,
    double SellComboProfit,
    double PartOutProfit,
    double FinishPcProfit,
    double ExtraProfitVsCombo,
    string RecommendedStrategy);

public sealed record BundleValuationResult(
    IReadOnlyList<BundleComponentEstimate> Components,
    double AskingLow,
    double AskingMid,
    double AskingHigh,
    double? ConfirmedResaleMid,
    int MinSampleCount,
    bool HasThinData,
    bool HasUnknownGpu,
    bool HasConfidentWholePcEstimate,
    BundleStrategyComparison? Comparison,
    string SummaryLine);

// Values CPU+motherboard bundles and complete PCs strictly by included components (#31).
// Excludes upgrade stories, compatible/supported models, removed parts, and optional extras.
// Counts each component slot once, separates asking prices from confirmed resale proceeds,
// flags thin sample data, and suppresses confident whole-PC profit when GPU is unknown.
public static class BundleValuator
{
    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant;

    private static readonly char[] ClauseSplitters = { '.', '!', '?', '\n', '\r', ';' };

    private static readonly Regex ExcludedClauseContextRegex = new(
        @"\b(?:upgrade(?:d|n)?\s+(?:naar|to)|overgestapt\s+naar|overstap\s+naar|vervangen\s+door|geschikt\s+voor|ondersteunt|ondersteuning\s+voor|supports?|ready\s+for|compatibel\s+met|compatible\s+with|optioneel|tegen\s+meerprijs|meerprijs|optional\s+extra)\b",
        Opt);

    private static readonly Regex RemovedPartRegex = new(
        @"\b(?:zonder|ohne|without|excl(?:usief|\.?)|exclusief|geen|no|missing)\s+(?:de\s+|een\s+|het\s+)?(?<part>gpu|grafikkarte|videokaart|graphics|cpu|processor|ram|geheugen|ssd|nvme|hdd|opslag|schijf|voeding|psu|kast|behuizing|case|moederbord)\b",
        Opt);

    private static readonly Regex RyzenCpuRegex = new(
        @"\b(?:ryzen|rijzen|rysen|ryzn)\s*(?:[3579]\s+)?([35789]\d{3}(?:x3d2|x3d|xt|gt|x|g|f)?)\b", Opt);

    private static readonly Regex IntelCpuRegex = new(
        @"\b(?:core\s*)?i([3579])[\s\-](1[0-4]\d{3}(?:ks|kf|k|f|t)?)\b", Opt);

    private static readonly Regex IntelUltraCpuRegex = new(
        @"\b(?:core\s*)?ultra\s*(?:([579])\s+)?(2(?:25|35|45|50|65|70|85)(?:kf|k|f|t)?)\b", Opt);

    private static readonly Regex MotherboardChipsetRegex = new(
        @"\b(a320|a520|a620|b350|b450|b550|b650e?|b850|x370|x470|x570|x670e?|x870e?|h410|b460|b560|h610|b660|b760|z490|z590|z690|z790|b860|z890)[a-z0-9\-]*\b", Opt);

    private static readonly Regex GpuModelRegex = new(
        @"\b(rtx|gtx|rx)\s*([1-9]\d{3})\s*(ti\s*super|super|ti|xtx|xt|gre|m)?\b", Opt);

    private static readonly Regex ArcGpuRegex = new(@"\barc\s*([ab][357]\d{2})\b", Opt);

    private static readonly Regex GenericGpuMentionRegex = new(
        @"\b(?:videokaart|grafikkarte|gpu|graphics\s+card|game\s*pc|gaming\s*pc|gamepc)\b", Opt);

    private static readonly Regex RamKitRegex = new(
        @"\b(?:(?<n>[24])\s*[x×]\s*(?<per>4|8|16|32)\s*(?:gb|gig)|(?<tot>8|16|24|32|48|64)\s*(?:gb|gig))\s*(?:ddr(?<gen>[45]))?\b", Opt);

    private static readonly Regex RamDdrRegex = new(@"\b(ddr[45])\b", Opt);

    private static readonly Regex SsdRegex = new(
        @"\b(?:(?<cap1>(?:1|2|4)\s*tb|(?:128|240|250|256|480|500|512)\s*gb)\s*(?:m\.?2\s*)?(?:nvme|ssd)|(?:m\.?2\s*)?(?:nvme|ssd)\s*(?:van\s+)?(?<cap2>(?:1|2|4)\s*tb|(?:128|240|250|256|480|500|512)\s*gb))\b", Opt);

    private static readonly Regex PsuRegex = new(
        @"\b([4-9]\d0|1[0-2]\d0)\s*w(?:att)?\b(?=[^.\n]{0,24}\b(?:voeding|psu|gold|bronze|platinum|corsair|seasonic|be\s*quiet|modular|modulair|atx|netzteil)\b)|\b(?:voeding|psu|netzteil)\b[^.\n]{0,20}\b([4-9]\d0|1[0-2]\d0)\s*w(?:att)?\b", Opt);

    private static readonly Regex CaseMentionRegex = new(
        @"\b(?:behuizing|pc\s*kast|game\s*pc|gaming\s*pc|gamepc|desktop\s*pc|midi\s*tower|full\s*tower|nzxt\s*h\d|lian\s*li|fractal\s*design|corsair\s*\d{4}[dx])\b", Opt);

    private static readonly Dictionary<string, (double Used, string Label)> MotherboardBaseline = new(StringComparer.OrdinalIgnoreCase)
    {
        ["a320"] = (35, "A320 Board"),
        ["a520"] = (45, "A520 Board"),
        ["b350"] = (40, "B350 Board"),
        ["b450"] = (55, "B450 Board"),
        ["b550"] = (75, "B550 Board"),
        ["x470"] = (65, "X470 Board"),
        ["x570"] = (95, "X570 Board"),
        ["a620"] = (65, "A620 Board"),
        ["b650"] = (110, "B650 Board"),
        ["b650e"] = (135, "B650E Board"),
        ["b850"] = (130, "B850 Board"),
        ["x670"] = (165, "X670 Board"),
        ["x670e"] = (185, "X670E Board"),
        ["x870"] = (195, "X870 Board"),
        ["x870e"] = (225, "X870E Board"),
        ["h410"] = (35, "H410 Board"),
        ["b460"] = (45, "B460 Board"),
        ["b560"] = (55, "B560 Board"),
        ["z490"] = (70, "Z490 Board"),
        ["z590"] = (80, "Z590 Board"),
        ["h610"] = (45, "H610 Board"),
        ["b660"] = (75, "B660 Board"),
        ["b760"] = (90, "B760 Board"),
        ["z690"] = (110, "Z690 Board"),
        ["z790"] = (145, "Z790 Board"),
        ["b860"] = (120, "B860 Board"),
        ["z890"] = (190, "Z890 Board"),
    };

    // Pure strategy comparison helper (#31): compares selling tested combo vs parting out vs finishing a PC.
    public static BundleStrategyComparison CompareStrategies(
        double comboPurchasePrice,
        double extraPartsCost,
        double completePcResaleEstimate,
        double comboResaleEstimate = 0,
        double partOutResaleEstimate = 0,
        double fees = 0,
        double transport = 0,
        double repairs = 0)
    {
        double otherCosts = Math.Round(Math.Max(0, fees) + Math.Max(0, transport) + Math.Max(0, repairs), 2);
        double sellCombo = comboResaleEstimate > 0
            ? Math.Round(comboResaleEstimate - comboPurchasePrice - otherCosts, 2)
            : 0;
        double partOut = partOutResaleEstimate > 0
            ? Math.Round(partOutResaleEstimate - comboPurchasePrice - otherCosts, 2)
            : 0;
        double finishPc = Math.Round(completePcResaleEstimate - comboPurchasePrice - extraPartsCost - otherCosts, 2);
        // When combo resale is unknown, compare directly against the purchase + extra parts outlay (extra profit before other costs).
        double extraVsCombo = comboResaleEstimate > 0
            ? Math.Round(finishPc - sellCombo, 2)
            : Math.Round(completePcResaleEstimate - comboPurchasePrice - extraPartsCost - otherCosts, 2);

        string best = "finish_pc";
        double bestProfit = finishPc;
        if (comboResaleEstimate > 0 && sellCombo >= bestProfit)
        {
            best = "sell_combo";
            bestProfit = sellCombo;
        }
        if (partOutResaleEstimate > 0 && partOut > bestProfit)
        {
            best = "part_out";
        }

        return new BundleStrategyComparison(
            PurchasePrice: Math.Round(comboPurchasePrice, 2),
            ExtraPartsCost: Math.Round(extraPartsCost, 2),
            OtherCosts: otherCosts,
            ComboResaleEstimate: Math.Round(comboResaleEstimate, 2),
            PartOutResaleEstimate: Math.Round(partOutResaleEstimate, 2),
            CompletePcResaleEstimate: Math.Round(completePcResaleEstimate, 2),
            SellComboProfit: sellCombo,
            PartOutProfit: partOut,
            FinishPcProfit: finishPc,
            ExtraProfitVsCombo: extraVsCombo,
            RecommendedStrategy: best);
    }

    public static BundleValuationResult EvaluateListing(
        Listing ad,
        ProductCatalog catalog,
        ListingHistory? history = null,
        SoldTracker? soldTracker = null,
        FlipTracker? flips = null)
    {
        string rawCombined = string.IsNullOrWhiteSpace(ad.Description)
            ? (ad.Title ?? "")
            : $"{ad.Title}. {ad.Description}";

        // Track explicitly removed parts across the whole text (e.g. "zonder GPU", "ohne Grafikkarte", "zonder SSD").
        HashSet<string> removedSlots = DetectRemovedSlots(rawCombined);

        // Filter out clauses that talk about upgrades, compatibility, or optional extras.
        string[] clauses = rawCombined.Split(ClauseSplitters, StringSplitOptions.RemoveEmptyEntries);
        List<string> includedClauses = new List<string>();
        foreach (string clause in clauses)
        {
            string trimmed = clause.Trim();
            if (trimmed == "") continue;
            if (ExcludedClauseContextRegex.IsMatch(trimmed))
            {
                // Still keep the portion BEFORE the excluded phrase (e.g. "B450 moederbord geschikt voor Ryzen 5600" -> keep "B450 moederbord")
                Match excl = ExcludedClauseContextRegex.Match(trimmed);
                string before = trimmed.Substring(0, excl.Index).Trim();
                if (before.Length >= 3)
                {
                    includedClauses.Add(before);
                }
                continue;
            }
            includedClauses.Add(trimmed);
        }

        string includedText = string.Join(". ", includedClauses);
        string titleLower = (ad.Title ?? "").ToLowerInvariant();
        string textLower = includedText.ToLowerInvariant();

        Dictionary<string, BundleComponentEstimate> bySlot = new Dictionary<string, BundleComponentEstimate>(StringComparer.OrdinalIgnoreCase);
        bool hasConfirmedResaleData = false;

        void TryAddCatalogSlot(string slot, string variantKey, string label, double fallbackPrice)
        {
            if (bySlot.ContainsKey(slot) || removedSlots.Contains(slot)) return;

            CatalogPriceResolution? res = catalog.ResolveNormalPrice(variantKey, VariantClassifier.ConditionUsed, history, null, label);
            double askingEst = res?.NormalPrice ?? fallbackPrice;
            int samples = res != null && !res.IsFallback ? res.SampleCount : 0;

            // Keep confirmed resale proceeds strictly separate from asking-price listings.
            double? confirmed = ResolveConfirmedResale(variantKey, label, flips);
            if (confirmed.HasValue) hasConfirmedResaleData = true;

            bool thin = samples < ProductCatalog.DefaultMinLiveSamples;
            double spread = thin ? 0.15 : 0.08;
            bySlot[slot] = new BundleComponentEstimate(
                Slot: slot,
                Label: res?.ProductName ?? label,
                VariantKey: variantKey,
                AskingEstimate: Math.Round(askingEst, 2),
                ConfirmedResaleEstimate: confirmed,
                SampleCount: samples,
                IsThinData: thin,
                LowEstimate: Math.Round(askingEst * (1.0 - spread), 2),
                HighEstimate: Math.Round(askingEst * (1.0 + spread), 2));
        }

        // 1. CPU (never on compatibility-only mention; counted at most once)
        if (!removedSlots.Contains("cpu") && !Filters.IsCompatibilityOnlyCpuMention(ad.Title ?? "", ad.Description ?? ""))
        {
            Match rzm = RyzenCpuRegex.Match(textLower);
            if (rzm.Success)
            {
                string code = rzm.Groups[1].Value.ToLowerInvariant();
                TryAddCatalogSlot("cpu", $"cpu-ryzen-{code}", $"Ryzen {code.ToUpperInvariant()}", 70);
            }
            else
            {
                Match icm = IntelCpuRegex.Match(textLower);
                if (icm.Success)
                {
                    string tier = icm.Groups[1].Value;
                    string sku = icm.Groups[2].Value.ToLowerInvariant();
                    TryAddCatalogSlot("cpu", $"cpu-intel-{sku}", $"Core i{tier}-{sku.ToUpperInvariant()}", 85);
                }
                else
                {
                    Match ium = IntelUltraCpuRegex.Match(textLower);
                    if (ium.Success)
                    {
                        string sku = ium.Groups[2].Value.ToLowerInvariant();
                        TryAddCatalogSlot("cpu", $"cpu-intel-ultra-{sku}", $"Core Ultra {sku.ToUpperInvariant()}", 160);
                    }
                }
            }
        }

        // 2. Motherboard (counted at most once)
        if (!removedSlots.Contains("motherboard"))
        {
            Match mb = MotherboardChipsetRegex.Match(textLower);
            if (mb.Success)
            {
                string chip = mb.Groups[1].Value.ToLowerInvariant();
                if (MotherboardBaseline.TryGetValue(chip, out var info))
                {
                    TryAddCatalogSlot("motherboard", $"mb-{chip}", info.Label, info.Used);
                }
            }
        }

        // 3. RAM (counted at most once)
        if (!removedSlots.Contains("ram"))
        {
            Match rm = RamKitRegex.Match(textLower);
            if (rm.Success)
            {
                int gb = 0;
                if (rm.Groups["n"].Success &&
                    int.TryParse(rm.Groups["n"].Value, out int sticks) &&
                    int.TryParse(rm.Groups["per"].Value, out int per))
                {
                    gb = sticks * per;
                }
                else if (rm.Groups["tot"].Success)
                {
                    int.TryParse(rm.Groups["tot"].Value, out gb);
                }

                string gen = rm.Groups["gen"].Success
                    ? "ddr" + rm.Groups["gen"].Value
                    : (RamDdrRegex.Match(textLower) is { Success: true } dm ? dm.Groups[1].Value.ToLowerInvariant() : "ddr4");

                if (gb is 16 or 32 or 64)
                {
                    double fallback = (gen, gb) switch
                    {
                        ("ddr5", 16) => 220,
                        ("ddr5", 32) => 450,
                        ("ddr5", 64) => 840,
                        ("ddr4", 16) => 85,
                        ("ddr4", 32) => 185,
                        ("ddr4", 64) => 340,
                        _ => 60
                    };
                    TryAddCatalogSlot("ram", $"ram-{gen}-{gb}gb", $"{gen.ToUpperInvariant()} {gb}GB", fallback);
                }
            }
        }

        // 4. GPU (counted at most once; flag unknown GPU if whole PC / GPU mentioned without recognizable model)
        bool hasUnknownGpu = false;
        if (!removedSlots.Contains("gpu"))
        {
            Match gm = GpuModelRegex.Match(textLower);
            if (gm.Success)
            {
                string prefix = gm.Groups[1].Value.ToLowerInvariant();
                string num = gm.Groups[2].Value;
                string suffix = gm.Groups[3].Success
                    ? Regex.Replace(gm.Groups[3].Value.Trim().ToLowerInvariant(), @"\s+", "-")
                    : "";
                string key = suffix != "" ? $"gpu-{prefix}-{num}-{suffix}" : $"gpu-{prefix}-{num}";
                string label = suffix != "" ? $"{prefix.ToUpperInvariant()} {num} {suffix.Replace('-', ' ').ToUpperInvariant()}" : $"{prefix.ToUpperInvariant()} {num}";
                if (catalog.GetEntry(key) != null)
                {
                    TryAddCatalogSlot("gpu", key, label, 120);
                }
                else
                {
                    hasUnknownGpu = true;
                }
            }
            else if (ArcGpuRegex.Match(textLower) is { Success: true } am)
            {
                string model = am.Groups[1].Value.ToLowerInvariant();
                TryAddCatalogSlot("gpu", $"gpu-arc-{model}", $"Intel Arc {model.ToUpperInvariant()}", 180);
            }
            else if (GenericGpuMentionRegex.IsMatch(textLower) && (ad.CategoryId == 328 || titleLower.Contains("pc", StringComparison.Ordinal)))
            {
                hasUnknownGpu = true;
            }
        }

        // 5. SSD (counted at most once)
        if (!removedSlots.Contains("ssd"))
        {
            Match sm = SsdRegex.Match(textLower);
            if (sm.Success)
            {
                string capRaw = (sm.Groups["cap1"].Success ? sm.Groups["cap1"].Value : sm.Groups["cap2"].Value)
                    .Replace(" ", "").ToLowerInvariant();
                double fallback = capRaw switch
                {
                    "256gb" or "250gb" or "240gb" => 18,
                    "512gb" or "500gb" or "480gb" => 35,
                    "1tb" => 65,
                    "2tb" => 125,
                    "4tb" => 240,
                    _ => 30
                };
                TryAddCatalogSlot("ssd", $"ssd-nvme-{capRaw}", $"SSD {capRaw.ToUpperInvariant()}", fallback);
            }
        }

        // 6. PSU (counted at most once)
        if (!removedSlots.Contains("psu"))
        {
            Match pm = PsuRegex.Match(textLower);
            if (pm.Success)
            {
                string wattsStr = pm.Groups[1].Success ? pm.Groups[1].Value : pm.Groups[2].Value;
                if (int.TryParse(wattsStr, out int watts))
                {
                    double fallback = watts >= 850 ? 75 : (watts >= 750 ? 60 : (watts >= 650 ? 45 : 30));
                    TryAddCatalogSlot("psu", $"psu-{watts}w", $"{watts}W PSU", fallback);
                }
            }
        }

        // 7. Case (counted at most once)
        if (!removedSlots.Contains("case") && CaseMentionRegex.IsMatch(textLower))
        {
            TryAddCatalogSlot("case", "case-atx", "PC Case", 35);
        }

        List<BundleComponentEstimate> components = bySlot.Values.ToList();
        double low = Math.Round(components.Sum(c => c.LowEstimate), 2);
        double mid = Math.Round(components.Sum(c => c.AskingEstimate), 2);
        double high = Math.Round(components.Sum(c => c.HighEstimate), 2);
        double? confirmedMid = hasConfirmedResaleData
            ? Math.Round(components.Where(c => c.ConfirmedResaleEstimate.HasValue).Sum(c => c.ConfirmedResaleEstimate!.Value), 2)
            : null;
        int minSamples = components.Count > 0 ? components.Min(c => c.SampleCount) : 0;
        bool thinData = components.Count == 0 || components.Any(c => c.IsThinData);

        bool looksLikeWholePc = ad.CategoryId == 328 || titleLower.Contains("game pc", StringComparison.Ordinal) ||
                                titleLower.Contains("gaming pc", StringComparison.Ordinal) || titleLower.Contains("desktop", StringComparison.Ordinal);
        bool hasConfidentWholePc = looksLikeWholePc && !hasUnknownGpu && components.Count >= 3 && bySlot.ContainsKey("cpu") && bySlot.ContainsKey("gpu");

        BundleStrategyComparison? comparison = null;
        if (components.Count >= 2 && ad.Price > 0 && (!looksLikeWholePc || !hasUnknownGpu))
        {
            double comboResale = Math.Round(mid * 0.85, 2);
            double partOutResale = Math.Round(mid * 0.92, 2);
            double extraParts = looksLikeWholePc ? 0 : 120; // typical GPU+SSD completion baseline for CPU+board combo
            double completeSale = looksLikeWholePc ? Math.Round(mid * 0.90, 2) : Math.Round((mid + extraParts) * 1.12, 2);
            comparison = CompareStrategies(ad.Price, extraParts, completeSale, comboResale, partOutResale);
        }

        string summary = "";
        if (components.Count >= 2)
        {
            string partsText = string.Join(" + ", components.Select(c => c.Label));
            string thinTag = thinData ? (minSamples == 0 ? " · thin data (catalog)" : $" · thin data (n={minSamples})") : $" · n={minSamples}+";
            if (hasUnknownGpu)
            {
                summary = $"🧩 Parts: {partsText} (~{Listing.FormatEuro(low)}–{Listing.FormatEuro(high)} asking, GPU unknown — verify){thinTag}";
            }
            else
            {
                summary = $"🧩 Parts: {partsText} (~{Listing.FormatEuro(low)}–{Listing.FormatEuro(high)} asking{thinTag})";
            }
        }

        return new BundleValuationResult(
            Components: components,
            AskingLow: low,
            AskingMid: mid,
            AskingHigh: high,
            ConfirmedResaleMid: confirmedMid,
            MinSampleCount: minSamples,
            HasThinData: thinData,
            HasUnknownGpu: hasUnknownGpu,
            HasConfidentWholePcEstimate: hasConfidentWholePc,
            Comparison: comparison,
            SummaryLine: summary);
    }

    private static HashSet<string> DetectRemovedSlots(string text)
    {
        HashSet<string> removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in RemovedPartRegex.Matches(text))
        {
            string p = m.Groups["part"].Value.ToLowerInvariant();
            string slot = p switch
            {
                "gpu" or "grafikkarte" or "videokaart" or "graphics" => "gpu",
                "cpu" or "processor" => "cpu",
                "ram" or "geheugen" => "ram",
                "ssd" or "nvme" or "hdd" or "opslag" or "schijf" => "ssd",
                "voeding" or "psu" => "psu",
                "kast" or "behuizing" or "case" => "case",
                "moederbord" => "motherboard",
                _ => ""
            };
            if (slot != "") removed.Add(slot);
        }
        return removed;
    }

    private static double? ResolveConfirmedResale(string variantKey, string label, FlipTracker? flips)
    {
        if (flips == null) return null;
        List<double> realised = flips.AllItems
            .Where(i => i.SellPrice.HasValue && i.SellPrice.Value > 0 &&
                        (i.Name.Contains(label, StringComparison.OrdinalIgnoreCase) ||
                         (!string.IsNullOrEmpty(variantKey) && i.Name.Contains(variantKey, StringComparison.OrdinalIgnoreCase))))
            .Select(i => i.SellPrice!.Value)
            .OrderBy(v => v)
            .ToList();
        if (realised.Count == 0) return null;
        return Math.Round(realised[realised.Count / 2], 2);
    }
}
