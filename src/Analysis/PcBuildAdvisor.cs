using System.Text;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

public sealed record ParsedHardwareSpec(
    int InventoryItemId,
    string Name,
    string Kind,             // cpu | motherboard | ram | gpu | ssd | psu | case | unknown
    string Socket,           // AM4 | AM5 | LGA1200 | LGA1700 | LGA1851 | ""
    string DdrGeneration,    // DDR4 | DDR5 | ""
    bool IsSoDimm,
    string FormFactor,       // ATX | mATX | ITX | ""
    string StorageInterface, // NVMe | SATA | ""
    int Wattage,
    bool PsuModelKnown,
    int GpuLengthMm,
    int CaseMaxGpuMm,
    bool NeedsBiosCheckForNewerCpu,
    double CostBasis,
    double EstimatedValue);

public sealed record BuildCompatibilityCheck(
    bool IsCompatible,
    IReadOnlyList<string> Incompatibilities,
    IReadOnlyList<string> VerificationWarnings);

public sealed record BuildSuggestion(
    IReadOnlyList<ParsedHardwareSpec> SelectedParts,
    IReadOnlyList<string> MissingSlots,
    BuildCompatibilityCheck Compatibility,
    double CurrentInvestedCost,
    double RemainingSpendEstimate,
    double ComboResaleEstimate,
    double CompleteResaleLow,
    double CompleteResaleHigh,
    double ExtraProfitVsCombo,
    double TargetExtraProfitEuros,
    string Recommendation, // "build_pc" | "verify_before_build" | "keep_combo_listed"
    string Summary);

// Suggests compatible PC builds from open inventory (#35) + valuations (#31) (#37).
// Enforces CPU socket, motherboard BIOS, DDR gen, DIMM vs SO-DIMM, case size / GPU clearance,
// PSU model & connectors, storage interface, and compares extra profit against a configurable target.
public static class PcBuildAdvisor
{
    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant;

    private static readonly Regex Am4CpuRegex = new(@"\b(?:ryzen\s*[3579]?\s*)?([1-5]\d{3}(?:x3d|xt|x|g)?)\b", Opt);
    private static readonly Regex Am5CpuRegex = new(@"\b(?:ryzen\s*[3579]?\s*)?([789]\d{3}(?:x3d2|x3d|x|f)?)\b", Opt);
    private static readonly Regex Intel1011CpuRegex = new(@"\b(?:core\s*)?i[3579][\s\-]?(1[01]\d{3}[a-z]*)\b", Opt);
    private static readonly Regex Intel1214CpuRegex = new(@"\b(?:core\s*)?i[3579][\s\-]?(1[234]\d{3}[a-z]*)\b", Opt);
    private static readonly Regex IntelUltraCpuRegex = new(@"\b(?:core\s*)?ultra\s*[579]?\s*2\d{2}[a-z]*\b", Opt);

    private static readonly Regex Am4BoardRegex = new(@"\b(a320|a520|b350|b450|b550|x370|x470|x570)[a-z0-9\-]*\b", Opt);
    private static readonly Regex Am5BoardRegex = new(@"\b(a620|b650e?|b850|x670e?|x870e?)[a-z0-9\-]*\b", Opt);
    private static readonly Regex Lga1200BoardRegex = new(@"\b(h410|b460|z490|h510|b560|z590)[a-z0-9\-]*\b", Opt);
    private static readonly Regex Lga1700BoardRegex = new(@"\b(h610|b660|b760|z690|z790)[a-z0-9\-]*\b", Opt);
    private static readonly Regex Lga1851BoardRegex = new(@"\b(b860|z890)[a-z0-9\-]*\b", Opt);

    private static readonly Regex GpuRegex = new(@"\b(?:rtx|gtx|rx)\s*[1-9]\d{3}(?:\s*(?:ti\s*super|super|ti|xtx|xt|gre|m))?|\barc\s*[ab][357]\d{2}\b", Opt);
    private static readonly Regex RamRegex = new(@"\b(?:ddr[45]|ram|geheugen|sodimm|so-dimm|dimm)\b", Opt);
    private static readonly Regex SoDimmRegex = new(@"\b(?:so[\s\-]?dimm|laptop\s*(?:ram|geheugen)|notebook\s*ram)\b", Opt);
    private static readonly Regex SsdRegex = new(@"\b(?:nvme|m\.?2|ssd|sata\s*ssd)\b", Opt);
    private static readonly Regex PsuRegex = new(@"\b(?:voeding|psu|netzteil|power\s*supply|\d{3,4}\s*w(?:att)?)\b", Opt);
    private static readonly Regex KnownPsuBrandRegex = new(@"\b(?:corsair|seasonic|be\s*quiet|evga|msi\s*(?:mag|mpg)|nzxt|fractal|cooler\s*master\s*(?:mwe|v\d)|super\s*flower|asus\s*(?:rog|tuf)|thermaltake\s*toughpower|rm\d{3}[xe]?|focus\s*gx)\b", Opt);
    private static readonly Regex WattageRegex = new(@"\b([4-9]\d0|1[0-2]\d0)\s*w(?:att)?\b", Opt);
    private static readonly Regex CaseRegex = new(@"\b(?:behuizing|pc\s*kast|case|midi\s*tower|full\s*tower|mini[\s\-]?itx\s*case|nzxt\s*h\d|lian\s*li|fractal\s*design)\b", Opt);

    public static ParsedHardwareSpec ParseItemSpec(InventoryItem item, ProductCatalog? catalog = null)
    {
        string text = item.Name ?? "";
        string lower = text.ToLowerInvariant();
        double cost = item.RemainingInventoryCost > 0 ? item.RemainingInventoryCost : item.PurchasePrice;

        string kind = "unknown";
        string socket = "";
        string ddr = lower.Contains("ddr5") ? "DDR5" : (lower.Contains("ddr4") ? "DDR4" : "");
        bool isSoDimm = SoDimmRegex.IsMatch(lower);
        string formFactor = lower.Contains("itx") ? "ITX" : (lower.Contains("matx") || lower.Contains("micro-atx") || lower.Contains("m-atx") ? "mATX" : (lower.Contains("atx") ? "ATX" : ""));
        string storageIf = lower.Contains("nvme") || lower.Contains("m.2") || lower.Contains("m2") ? "NVMe" : (lower.Contains("sata") ? "SATA" : "");
        int wattage = 0;
        bool psuKnown = false;
        bool biosCheck = false;
        double estValue = cost;

        // Classify motherboard first (because boards like "B450 Tomahawk Max" have model numbers)
        if (Am4BoardRegex.IsMatch(lower))
        {
            kind = "motherboard";
            socket = "AM4";
            ddr = "DDR4";
            if (Regex.IsMatch(lower, @"\b(?:a320|b350|b450|x370|x470)\b") && !lower.Contains("max"))
            {
                biosCheck = true;
            }
            estValue = 65;
        }
        else if (Am5BoardRegex.IsMatch(lower))
        {
            kind = "motherboard";
            socket = "AM5";
            ddr = "DDR5";
            estValue = 120;
        }
        else if (Lga1200BoardRegex.IsMatch(lower))
        {
            kind = "motherboard";
            socket = "LGA1200";
            ddr = "DDR4";
            estValue = 55;
        }
        else if (Lga1700BoardRegex.IsMatch(lower))
        {
            kind = "motherboard";
            socket = "LGA1700";
            if (Regex.IsMatch(lower, @"\b(?:b660|z690)\b")) biosCheck = true;
            estValue = 95;
        }
        else if (Lga1851BoardRegex.IsMatch(lower))
        {
            kind = "motherboard";
            socket = "LGA1851";
            ddr = "DDR5";
            estValue = 135;
        }
        else if (GpuRegex.IsMatch(lower))
        {
            kind = "gpu";
            estValue = EstimateCatalogOrFallback(text, catalog, 150);
        }
        else if (Am5CpuRegex.IsMatch(lower) && (lower.Contains("ryzen") || Regex.IsMatch(lower, @"\b(?:7500f|7600x?|7700x?|7800x3d|7900x?|7950x3d?|9600x|9700x|9800x3d|9850x3d|9900x|9950x3d?)\b")))
        {
            kind = "cpu";
            socket = "AM5";
            ddr = "DDR5";
            estValue = EstimateCatalogOrFallback(text, catalog, 150);
        }
        else if (Am4CpuRegex.IsMatch(lower) && (lower.Contains("ryzen") || Regex.IsMatch(lower, @"\b(?:3600|5500|5600x?|5700x3d?|5800x3d?|5900x|5950x)\b")))
        {
            kind = "cpu";
            socket = "AM4";
            ddr = "DDR4";
            if (Regex.IsMatch(lower, @"\b5\d{3}")) biosCheck = true;
            estValue = EstimateCatalogOrFallback(text, catalog, 75);
        }
        else if (Intel1011CpuRegex.IsMatch(lower))
        {
            kind = "cpu";
            socket = "LGA1200";
            ddr = "DDR4";
            estValue = EstimateCatalogOrFallback(text, catalog, 65);
        }
        else if (Intel1214CpuRegex.IsMatch(lower))
        {
            kind = "cpu";
            socket = "LGA1700";
            if (Regex.IsMatch(lower, @"\b1[34]\d{3}")) biosCheck = true;
            estValue = EstimateCatalogOrFallback(text, catalog, 140);
        }
        else if (IntelUltraCpuRegex.IsMatch(lower))
        {
            kind = "cpu";
            socket = "LGA1851";
            ddr = "DDR5";
            estValue = EstimateCatalogOrFallback(text, catalog, 180);
        }
        else if (RamRegex.IsMatch(lower))
        {
            kind = "ram";
            estValue = EstimateCatalogOrFallback(text, catalog, ddr == "DDR5" ? 220 : 80);
        }
        else if (SsdRegex.IsMatch(lower))
        {
            kind = "ssd";
            estValue = EstimateCatalogOrFallback(text, catalog, 55);
        }
        else if (PsuRegex.IsMatch(lower))
        {
            kind = "psu";
            Match wm = WattageRegex.Match(lower);
            if (wm.Success) int.TryParse(wm.Groups[1].Value, out wattage);
            psuKnown = KnownPsuBrandRegex.IsMatch(lower);
            estValue = wattage >= 750 ? 60 : 40;
        }
        else if (CaseRegex.IsMatch(lower))
        {
            kind = "case";
            estValue = 40;
        }

        return new ParsedHardwareSpec(
            InventoryItemId: item.Id,
            Name: text,
            Kind: kind,
            Socket: socket,
            DdrGeneration: ddr,
            IsSoDimm: isSoDimm,
            FormFactor: formFactor,
            StorageInterface: storageIf,
            Wattage: wattage,
            PsuModelKnown: psuKnown,
            GpuLengthMm: 0,
            CaseMaxGpuMm: 0,
            NeedsBiosCheckForNewerCpu: biosCheck,
            CostBasis: cost,
            EstimatedValue: estValue);
    }

    public static BuildCompatibilityCheck CheckCompatibility(IReadOnlyList<ParsedHardwareSpec> parts)
    {
        List<string> incompat = new List<string>();
        List<string> warnings = new List<string>();

        ParsedHardwareSpec? cpu = parts.FirstOrDefault(p => p.Kind == "cpu");
        ParsedHardwareSpec? mb = parts.FirstOrDefault(p => p.Kind == "motherboard");
        ParsedHardwareSpec? ram = parts.FirstOrDefault(p => p.Kind == "ram");
        ParsedHardwareSpec? gpu = parts.FirstOrDefault(p => p.Kind == "gpu");
        ParsedHardwareSpec? psu = parts.FirstOrDefault(p => p.Kind == "psu");
        ParsedHardwareSpec? pcCase = parts.FirstOrDefault(p => p.Kind == "case");
        ParsedHardwareSpec? ssd = parts.FirstOrDefault(p => p.Kind == "ssd");

        if (cpu != null && mb != null)
        {
            if (cpu.Socket != "" && mb.Socket != "" && !cpu.Socket.Equals(mb.Socket, StringComparison.OrdinalIgnoreCase))
            {
                incompat.Add($"CPU socket {cpu.Socket} incompatible with motherboard socket {mb.Socket}");
            }
            if (mb.NeedsBiosCheckForNewerCpu && cpu.NeedsBiosCheckForNewerCpu)
            {
                warnings.Add($"Verify motherboard BIOS supports {cpu.Name}");
            }
        }

        if (ram != null)
        {
            if (ram.IsSoDimm)
            {
                incompat.Add("Laptop SO-DIMM RAM is incompatible with standard desktop motherboards");
            }
            string boardDdr = mb?.DdrGeneration ?? "";
            string cpuDdr = cpu?.DdrGeneration ?? "";
            if (ram.DdrGeneration != "" && boardDdr != "" && !ram.DdrGeneration.Equals(boardDdr, StringComparison.OrdinalIgnoreCase))
            {
                incompat.Add($"{ram.DdrGeneration} RAM incompatible with {boardDdr} motherboard");
            }
            else if (ram.DdrGeneration != "" && boardDdr == "" && mb != null)
            {
                warnings.Add($"Verify motherboard supports {ram.DdrGeneration} (LGA1700 boards exist in DDR4 & DDR5)");
            }
            else if (ram.DdrGeneration != "" && cpuDdr != "" && !ram.DdrGeneration.Equals(cpuDdr, StringComparison.OrdinalIgnoreCase))
            {
                incompat.Add($"{ram.DdrGeneration} RAM incompatible with {cpuDdr} CPU platform");
            }
        }

        if (pcCase != null && mb != null)
        {
            if (pcCase.FormFactor == "ITX" && mb.FormFactor is "ATX" or "mATX")
            {
                incompat.Add($"{mb.FormFactor} motherboard does not fit an ITX case");
            }
            else if (pcCase.FormFactor == "" || mb.FormFactor == "")
            {
                warnings.Add("Verify case & motherboard form factor (ATX/mATX/ITX)");
            }
        }

        if (gpu != null && pcCase != null)
        {
            if (gpu.GpuLengthMm > 0 && pcCase.CaseMaxGpuMm > 0 && gpu.GpuLengthMm > pcCase.CaseMaxGpuMm)
            {
                incompat.Add($"GPU length ({gpu.GpuLengthMm}mm) exceeds case clearance ({pcCase.CaseMaxGpuMm}mm)");
            }
            else
            {
                warnings.Add("Verify GPU length clearance in case");
            }
        }

        if (psu != null)
        {
            if (!psu.PsuModelKnown)
            {
                warnings.Add("Unknown PSU model — verify brand/tier & PCIe connectors before recommending");
            }
            if (psu.Wattage == 0)
            {
                warnings.Add("Verify PSU wattage & PCIe power cables");
            }
            else if (gpu != null && psu.Wattage < 550)
            {
                warnings.Add($"PSU ({psu.Wattage}W) may be underpowered for discrete GPU — verify connectors");
            }
        }

        if (ssd != null && mb != null && ssd.StorageInterface == "NVMe" && mb.Socket == "AM4" && mb.Name.Contains("a320", StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add("Verify M.2 NVMe slot presence on entry A320 board");
        }

        return new BuildCompatibilityCheck(incompat.Count == 0, incompat, warnings);
    }

    public static BuildSuggestion EvaluateCandidateBuild(
        IReadOnlyList<ParsedHardwareSpec> parts,
        double targetExtraProfitEuros = 75,
        double? completeResaleLowOverride = null,
        double? completeResaleHighOverride = null,
        double? comboResaleOverride = null,
        double? remainingSpendOverride = null)
    {
        BuildCompatibilityCheck compat = CheckCompatibility(parts);
        HashSet<string> present = parts.Select(p => p.Kind).ToHashSet(StringComparer.OrdinalIgnoreCase);

        string[] fullBuildSlots = { "cpu", "motherboard", "ram", "gpu", "ssd", "psu", "case" };
        Dictionary<string, double> typicalMissingCost = new(StringComparer.OrdinalIgnoreCase)
        {
            ["cpu"] = 65,
            ["motherboard"] = 60,
            ["ram"] = 60,
            ["gpu"] = 120,
            ["ssd"] = 25,
            ["psu"] = 45,
            ["case"] = 35
        };

        List<string> missing = fullBuildSlots.Where(s => !present.Contains(s)).ToList();
        double invested = Math.Round(parts.Sum(p => p.CostBasis), 2);
        double remainingSpend = remainingSpendOverride ?? Math.Round(missing.Sum(m => typicalMissingCost[m]), 2);
        double comboResale = comboResaleOverride ?? Math.Round(parts.Sum(p => p.EstimatedValue) * 0.90, 2);

        double baseFullValue = Math.Round(parts.Sum(p => p.EstimatedValue) + remainingSpend * 1.15, 2);
        double resaleLow = completeResaleLowOverride ?? Math.Round(baseFullValue * 0.92, 2);
        double resaleHigh = completeResaleHighOverride ?? Math.Round(baseFullValue * 1.08, 2);
        double resaleMid = Math.Round((resaleLow + resaleHigh) / 2.0, 2);

        double comboProfit = Math.Round(comboResale - invested, 2);
        double completeProfit = Math.Round(resaleMid - invested - remainingSpend, 2);
        double extraProfit = Math.Round(completeProfit - comboProfit, 2);

        string recommendation;
        if (!compat.IsCompatible)
        {
            recommendation = "incompatible";
        }
        else if (extraProfit < targetExtraProfitEuros)
        {
            recommendation = "keep_combo_listed";
        }
        else if (compat.VerificationWarnings.Count > 0)
        {
            recommendation = "verify_before_build";
        }
        else
        {
            recommendation = "build_pc";
        }

        string recText = recommendation switch
        {
            "build_pc" => $"✅ Build PC (+{Listing.FormatEuro(extraProfit)} extra vs combo)",
            "verify_before_build" => $"⚠️ Verify specs first (+{Listing.FormatEuro(extraProfit)} extra vs combo)",
            "keep_combo_listed" => $"💡 Keep combo listed (+{Listing.FormatEuro(extraProfit)} extra < {Listing.FormatEuro(targetExtraProfitEuros)} target)",
            _ => "❌ Incompatible parts"
        };

        string summary = $"{string.Join(" + ", parts.Select(p => p.Name))} | Spend {Listing.FormatEuro(remainingSpend)} more | Est. resale {Listing.FormatEuro(resaleLow)}–{Listing.FormatEuro(resaleHigh)} | {recText}";
        return new BuildSuggestion(
            SelectedParts: parts,
            MissingSlots: missing,
            Compatibility: compat,
            CurrentInvestedCost: invested,
            RemainingSpendEstimate: remainingSpend,
            ComboResaleEstimate: comboResale,
            CompleteResaleLow: resaleLow,
            CompleteResaleHigh: resaleHigh,
            ExtraProfitVsCombo: extraProfit,
            TargetExtraProfitEuros: targetExtraProfitEuros,
            Recommendation: recommendation,
            Summary: summary);
    }

    // Automatically finds compatible candidate builds from open InventoryLedger stock (#37).
    public static List<BuildSuggestion> SuggestBuildsFromInventory(
        InventoryLedger ledger,
        ProductCatalog catalog,
        double targetExtraProfitEuros = 75)
    {
        List<ParsedHardwareSpec> specs = ledger.GetOpenItems()
            .Select(i => ParseItemSpec(i, catalog))
            .Where(s => s.Kind != "unknown")
            .ToList();

        List<BuildSuggestion> suggestions = new List<BuildSuggestion>();
        List<ParsedHardwareSpec> boards = specs.Where(s => s.Kind == "motherboard").ToList();
        List<ParsedHardwareSpec> cpus = specs.Where(s => s.Kind == "cpu").ToList();
        List<ParsedHardwareSpec> rams = specs.Where(s => s.Kind == "ram").ToList();
        List<ParsedHardwareSpec> gpus = specs.Where(s => s.Kind == "gpu").ToList();
        List<ParsedHardwareSpec> ssds = specs.Where(s => s.Kind == "ssd").ToList();
        List<ParsedHardwareSpec> psus = specs.Where(s => s.Kind == "psu").ToList();
        List<ParsedHardwareSpec> cases = specs.Where(s => s.Kind == "case").ToList();

        foreach (ParsedHardwareSpec board in boards)
        {
            List<ParsedHardwareSpec> compatCpus = cpus
                .Where(c => c.Socket == "" || board.Socket == "" || c.Socket.Equals(board.Socket, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (compatCpus.Count == 0) continue;

            foreach (ParsedHardwareSpec cpu in compatCpus)
            {
                List<ParsedHardwareSpec> chosen = new List<ParsedHardwareSpec> { board, cpu };
                ParsedHardwareSpec? compatRam = rams.FirstOrDefault(r =>
                    !r.IsSoDimm && (r.DdrGeneration == "" || board.DdrGeneration == "" || r.DdrGeneration.Equals(board.DdrGeneration, StringComparison.OrdinalIgnoreCase)));
                if (compatRam != null) chosen.Add(compatRam);
                if (gpus.Count > 0) chosen.Add(gpus[0]);
                if (ssds.Count > 0) chosen.Add(ssds[0]);
                if (psus.Count > 0) chosen.Add(psus[0]);
                if (cases.Count > 0) chosen.Add(cases[0]);

                BuildSuggestion s = EvaluateCandidateBuild(chosen, targetExtraProfitEuros);
                if (s.Compatibility.IsCompatible)
                {
                    suggestions.Add(s);
                }
            }
        }

        return suggestions.OrderByDescending(s => s.ExtraProfitVsCombo).ToList();
    }

    public static string FormatSuggestionsHtml(IReadOnlyList<BuildSuggestion> suggestions)
    {
        if (suggestions.Count == 0)
        {
            return "🛠️ <b>PC Build Advisor</b>\n\nNo compatible CPU + motherboard build candidates in open inventory yet. Log parts with /bought or /inv.";
        }

        StringBuilder sb = new StringBuilder();
        sb.AppendLine("🛠️ <b>Compatible PC Build Suggestions</b>\n");
        foreach (BuildSuggestion s in suggestions.Take(5))
        {
            sb.AppendLine($"• <b>{System.Net.WebUtility.HtmlEncode(string.Join(" + ", s.SelectedParts.Select(p => p.Name)))}</b>");
            if (s.MissingSlots.Count > 0)
            {
                sb.AppendLine($"  Missing: {System.Net.WebUtility.HtmlEncode(string.Join(", ", s.MissingSlots))} (~{Listing.FormatEuro(s.RemainingSpendEstimate)})");
            }
            sb.AppendLine($"  Resale: {Listing.FormatEuro(s.CompleteResaleLow)}–{Listing.FormatEuro(s.CompleteResaleHigh)} · Extra vs combo: <b>{FlipTracker.FormatSignedEuro(s.ExtraProfitVsCombo)}</b>");
            foreach (string warn in s.Compatibility.VerificationWarnings)
            {
                sb.AppendLine($"  ⚠️ {System.Net.WebUtility.HtmlEncode(warn)}");
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static double EstimateCatalogOrFallback(string name, ProductCatalog? catalog, double fallback)
    {
        if (catalog == null) return fallback;
        VariantInfo? v = VariantClassifier.Extract(name, name);
        if (v != null && catalog.GetEntry(v.Key) is { } entry && entry.FallbackUsedPrice > 0)
        {
            return entry.FallbackUsedPrice;
        }
        return fallback;
    }
}
