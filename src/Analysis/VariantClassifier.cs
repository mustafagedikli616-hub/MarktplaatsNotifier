using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

public sealed record VariantInfo(string Key, string Label, string Family, bool StrictIsolation);

// Classifies listings into fine-grained model/chip/tier buckets so mixed searches like "macbook",
// "ps5", "switch", "iphone", "rtx 4070", or "ddr5" never blend incompatible generations into one price pool.
public static class VariantClassifier
{
    // Matches Apple Silicon chip tokens (M1..M5 + optional Pro/Max/Ultra), excluding M.2 storage/slots
    // (m.2, m2 ssd/nvme/sata/slot/schijf/drive/2280) while still matching "M1 256GB", "M2 16GB", "M3 14 inch".
    private static readonly Regex AppleSiliconRegex = new Regex(
        @"(?<![./])\bm([1-5])(?:\s+(pro|max|ultra))?\b(?!\s*(?:ssd|nvme|sata|pcie|slot|schijf|drive|adapter|behuizing|enclosure|kaart|2230|2242|2260|2280|22110)\b)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex IntelCpuRegex = new Regex(
        @"\b(?:intel|core\s*i[3579]|core\s*m\d?|i[3579](?:[\s\-]\d{4,5}[a-z]{0,2})?)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex MacOldYearRegex = new Regex(
        @"\b(201[0-9])\b",
        RegexOptions.Compiled);

    private static readonly Regex MacModelARegex = new Regex(
        @"\b(a\d{4})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Known Apple Silicon vs Intel MacBook A-model identifiers
    private static readonly Dictionary<string, (string Form, string Chip, string Label)> AppleSiliconANumbers =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["a2337"] = ("air", "m1", "M1 Air"),
            ["a2338"] = ("pro", "m1", "M1/M2 13\" Pro"),
            ["a2442"] = ("pro", "m1-pro", "M1 Pro 14\""),
            ["a2485"] = ("pro", "m1-pro", "M1 Pro 16\""),
            ["a2681"] = ("air", "m2", "M2 Air"),
            ["a2779"] = ("pro", "m2-pro", "M2 Pro 14\""),
            ["a2780"] = ("pro", "m2-pro", "M2 Pro 16\""),
            ["a2941"] = ("air", "m2", "MacBook Air 15\" M2"),
            ["a2918"] = ("pro", "m3", "MacBook Pro 14\" M3"),
            ["a2992"] = ("pro", "m3-pro", "MacBook Pro 14\" M3 Pro"),
            ["a2991"] = ("pro", "m3-pro", "M3 Pro 16\""),
            ["a3113"] = ("air", "m3", "M3 Air"),
            ["a3114"] = ("air", "m3", "M3 Air 15\""),
            ["a3240"] = ("air", "m4", "M4 Air"),
            ["a3241"] = ("air", "m4", "M4 Air 15\"")
        };

    private static readonly Dictionary<string, (string Form, string Label)> IntelMacANumbers =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["a1465"] = ("air", "Intel Air"),
            ["a1466"] = ("air", "Intel Air"),
            ["a1932"] = ("air", "Intel Air"),
            ["a2179"] = ("air", "Intel Air"),
            ["a1398"] = ("pro", "Intel Pro"),
            ["a1502"] = ("pro", "Intel Pro"),
            ["a1706"] = ("pro", "Intel Pro"),
            ["a1707"] = ("pro", "Intel Pro"),
            ["a1708"] = ("pro", "Intel Pro"),
            ["a1989"] = ("pro", "Intel Pro"),
            ["a1990"] = ("pro", "Intel Pro"),
            ["a2141"] = ("pro", "Intel Pro"),
            ["a2159"] = ("pro", "Intel Pro"),
            ["a2251"] = ("pro", "Intel Pro"),
            ["a2289"] = ("pro", "Intel Pro"),
            ["a1534"] = ("base", "Intel MacBook")
        };

    private static readonly Regex NegatedBeforeRegex = new Regex(
        @"\b(?:geen|niet|zonder|no|not)\s+(?:(?:de|een|the|a)\s+)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Switch2Regex = new Regex(@"\bswitch\s*2\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ProControllerAfterRegex = new Regex(@"^\s*(?:controller|controllers|dualsense|pad)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AirPodsPro2Regex = new Regex(@"\b(?:pro\s*2(?:e|nd|de)?|2(?:e|nd|de)\s*gen|usb[\s\-]?c|a2931|a3047)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AirPods4Regex = new Regex(@"\bairpods\s*4\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AirPods3Regex = new Regex(@"\bairpods\s*3\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AirPods2Regex = new Regex(@"\bairpods\s*2\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex WhitespaceCollapseRegex = new Regex(@"\s+", RegexOptions.Compiled);

    private static readonly Regex IphoneRegex = new Regex(
        @"\biphone\s*(se(?:\s*(?:2020|2022|2|3))?|x[rs]?|1[1-7]e?)(?:\s+(pro\s+max|pro|plus|mini|max|air))?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex GpuModelRegex = new Regex(
        @"\b(rtx|gtx|rx)\s*([1-9]\d{3})\s*(ti\s*super|super|ti|xtx|xt|gre|m)?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex IntelArcGpuRegex = new Regex(
        @"\barc\s*([ab][357]\d{2})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Ps5Cfi12Regex = new Regex(
        @"\bcfi[\s\-]?12\d{2}([ab])?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Ps5Cfi20Regex = new Regex(
        @"\bcfi[\s\-]?20\d{2}([ab])?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Ps5Cfi70Regex = new Regex(
        @"\bcfi[\s\-]?70\d{2}[a-z]?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex RyzenCpuRegex = new Regex(
        @"\b(?:ryzen|rijzen|rysen|ryzn)\s*(?:[3579]\s+)?([35789]\d{3}(?:x3d2|x3d|xt|gt|x|g|f)?)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex IntelDesktopCpuRegex = new Regex(
        @"\b(?:core\s*)?i([3579])[\s\-](1[0-4]\d{3}(?:ks|kf|k|f|t)?)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Intel Core Ultra 200S / 200S Plus desktop LGA 1851 CPUs (excludes mobile H/HX/U/V parts and non-CPU "Ultra" devices).
    private static readonly Regex IntelCoreUltraDesktopRegex = new Regex(
        @"\b(?:core\s*)?ultra\s*(?:([579])\s+)?(2(?:25|35|45|50|65|70|85)(?:kf|k|f|t)?)(?:\s+(plus))?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex MakitaModelRegex = new Regex(
        @"\b(d(?:df|hp|td|tw|ga|hr|jv|hs|tm|mr|ub|uc|cl|bo|kp|ls|jr|rt|fs|fr|sc|pj|fn|pt)\d{3}|bl18[3456]0b?|dc18rc)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex LenovoTinyModelRegex = new Regex(
        @"\b(m(?:710|720|920|70|80|90|75)[qx])\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex OptiPlexMicroRegex = new Regex(
        @"\boptiplex\s*(30[6789]0|50[789]0|70[789]0)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex NvmeModelRegex = new Regex(
        @"\b(990\s*pro|980\s*pro|970\s*evo\s*plus|sn850x|kc3000|p5\s*plus|t500|pm9a1|pm991a|660p)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex StorageCapacityRegex = new Regex(
        @"\b(1|2|4|8)\s*tb\b|\b(120|128|240|250|256|480|500|512|960)\s*gb\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Ps5ProInDescRegex = new Regex(
        @"\b(?:ps5|playstation\s*5)\s+pro\b(?!\s*(?:controller|controllers|dualsense|pad)\b)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] ConsoleAccessoryTerms =
    {
        "controller", "controllers", "dualsense", "dualshock", "joycon", "joy-con",
        "headset", "laadstation", "ladestation", "charging", "faceplate", "cover", "platen",
        "standaard", "vertical stand", "tas", "tasche", "koffer", "case", "hülle",
        "spel", "spellen", "game", "games", "spiel", "spiele", "lege doos", "alleen doos", "doos zonder"
    };

    private static readonly string[] HardwarePartAccessoryTerms =
    {
        "waterblock", "waterblok", "backplate", "riser", "ventilator", "koeler",
        "lege doos", "alleen doos", "doos zonder"
    };

    private static readonly string[] AudioAccessoryTerms =
    {
        "muurbeugel", "beugel", "standaard", "vloerstandaard", "voet",
        "stroomkabel", "kabel", "lege doos", "alleen doos"
    };

    private static readonly Regex RamSpecRegex = new Regex(
        @"\b(ddr[345])\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex CapacityGbRegex = new Regex(
        @"\b(8|16|24|32|48|64|96|128)\s*gb\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex KitMultiplierGbRegex = new Regex(
        @"\b([2-8])\s*[x×]\s*(4|8|16|24|32|48|64)\s*gb\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] LaptopAccessoryTerms =
    {
        "oplader", "lader", "adapter", "accu", "batterij", "battery", "charger",
        "tas", "laptoptas", "sleeve", "hoes", "cover", "dock", "docking", "dockingstation",
        "scherm", "beeldscherm", "display", "paneel", "lcd", "toetsenbord", "keyboard",
        "moederbord", "mainboard", "scharnier", "scharnieren", "hinge", "ventilator", "fan",
        "koelpad", "standaard", "stand", "lege doos", "alleen doos", "doos zonder"
    };

    private static readonly string[] LaptopPartTitlePhrases =
    {
        "laptop ram", "laptop geheugen", "laptop-geheugen", "notebook ram", "notebook geheugen",
        "sodimm", "so-dimm", "laptop ssd", "laptop hdd", "laptop accu", "laptop batterij",
        "laptop lader", "laptop oplader", "laptop adapter", "laptop scherm", "laptop tas",
        "laptoptas", "laptop sleeve", "laptop hoes", "laptop standaard", "laptop koeler",
        "laptop ventilator", "laptop toetsenbord", "laptop moederbord", "laptop onderdeel",
        "laptop onderdelen"
    };

    private static readonly string[] LaptopBrandOrModelMarkers =
    {
        "thinkpad", "latitude", "elitebook", "probook", "zbook", "chromebook",
        "ideapad", "zenbook", "vivobook", "inspiron", "vostro",
        "envy", "spectre", "zephyrus",
        "aspire", "swift", "travelmate", "extensa", "lifebook", "dynabook",
        "portege", "tecra", "surface laptop", "surface book"
    };

    private static readonly string[] LaptopGamingMarkers =
    {
        "gaming", "legion", "zephyrus", "omen", "victus", "tuf gaming",
        "nitro", "predator", "alienware", "razer blade", "katana", "stealth", "rog"
    };

    private static readonly Regex LaptopXpsRegex = new Regex(
        @"\bxps\s*(?:13|14|15|16|17|9\d{3})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex LaptopBudgetScreenRegex = new Regex(
        @"\b11[.,]6\s*(?:""|''|inch)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex LaptopLatitude3Regex = new Regex(
        @"\blatitude\s*e?3\d{3}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex LaptopLatitude57Regex = new Regex(
        @"\blatitude\s*e?[579]\d{3}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex LaptopThinkPadTxRegex = new Regex(
        @"\bthinkpad\s*(?:[txp]\d{2,3}[a-z]?|x1|carbon|nano|titanium)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex LaptopThinkPadElRegex = new Regex(
        @"\bthinkpad\s*[el]\d{2,3}[a-z]?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex LaptopLowEndCpuRegex = new Regex(
        @"\b(?:celeron|pentium|atom|intel\s+n(?:9[57]|100|150|200|30[05]|[3456]\d{3})|processor\s+n(?:9[57]|100|150|200)|n(?:30[56]0|31[56]0|3350|3450|40[02]0|41[02]0|4200|4500|50[03]0|5100|6000))\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex LaptopRyzenCpuRegex = new Regex(
        @"\bryzen\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex LaptopCoreI5I7Regex = new Regex(
        @"\b(?:core\s*)?(?:i[579]|ultra\s*[579])\b|\bcore\s+[579]\s+\d{3}[uhp]\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex LaptopCoreI3Regex = new Regex(
        @"\b(?:core\s*)?(?:i3|ultra\s*3)\b|\bcore\s+3\s+\d{3}[uhp]\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex LaptopDiscreteGpuRegex = new Regex(
        @"\b(?:rtx|gtx)\s*\d{4}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool HasLowEndLaptopCpu(string? title, string? description = "")
    {
        string tLower = (title ?? "").ToLowerInvariant();
        if (tLower != "" && FindUnnegatedMatch(tLower, LaptopLowEndCpuRegex) != null)
        {
            return true;
        }

        string dLower = string.IsNullOrWhiteSpace(description)
            ? ""
            : (description.Length > 600 ? description.Substring(0, 600) : description).ToLowerInvariant();
        return dLower != "" && FindUnnegatedMatch(dLower, LaptopLowEndCpuRegex) != null;
    }

    // Extracts a canonical variant bucket from listing text (title preferred, optional description fallback for chip/tier).
    // Returns null when the product does not belong to a multi-tier family needing price-pool splitting.
    public static VariantInfo? Extract(string title, string query = "", string description = "")
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        HardwareLot? lot = HardwareLot.Detect(title, description);
        if (lot != null) return lot.Variant;

        string tLower = title.ToLowerInvariant();
        string qLower = (query ?? "").ToLowerInvariant();
        string descShort = string.IsNullOrWhiteSpace(description)
            ? ""
            : (description.Length > 500 ? description.Substring(0, 500) : description).ToLowerInvariant();
        string titleAndDesc = descShort == "" ? tLower : (tLower + " " + descShort);

        // 1. Apple MacBook / Mac (strict chip + form-factor isolation: Intel Air NEVER mixes with M1/M2/M3/M4!)
        if (tLower.Contains("macbook", StringComparison.Ordinal) ||
            qLower.Contains("macbook", StringComparison.Ordinal) ||
            tLower.Contains("mac mini", StringComparison.Ordinal) ||
            qLower.Contains("mac mini", StringComparison.Ordinal) ||
            tLower.Contains("imac", StringComparison.Ordinal) ||
            qLower.Contains("imac", StringComparison.Ordinal) ||
            tLower.Contains("mac studio", StringComparison.Ordinal))
        {
            if (IsStandaloneAccessoryTitle(title, tLower, AudioAccessoryTerms, qLower))
            {
                return null;
            }
            return ClassifyMac(tLower, descShort);
        }

        // 1b. Windows Laptops & Chromebooks (strict business tier + CPU class isolation so a Celeron
        //     Latitude 3190 Education NEVER shares a price pool with a Latitude 5490 Core i5-8350U!)
        if (IsWindowsLaptopListing(title, tLower, qLower))
        {
            return ClassifyWindowsLaptop(tLower, descShort);
        }

        bool queryIsControllerOrGame = HasWord(qLower, "controller") || HasWord(qLower, "dualsense") ||
                                       HasWord(qLower, "dualshock") || qLower.Contains("joycon", StringComparison.Ordinal) ||
                                       qLower.Contains("joy-con", StringComparison.Ordinal) ||
                                       HasWord(qLower, "game") || HasWord(qLower, "games") || HasWord(qLower, "spel");
        bool titleIsConsoleAccessory = IsStandaloneAccessoryTitle(title, tLower, ConsoleAccessoryTerms, qLower);

        // 2. Nintendo Switch (Lite vs Standard v1/v2 vs OLED vs Switch 2)
        if (!queryIsControllerOrGame && !titleIsConsoleAccessory && (HasWord(tLower, "switch") || HasWord(qLower, "switch")))
        {
            if (Switch2Regex.IsMatch(tLower))
            {
                return new VariantInfo("switch-2", "Switch 2", "switch", StrictIsolation: true);
            }
            if (HasUnnegatedWord(tLower, "oled") || tLower.Contains("heg-001", StringComparison.Ordinal))
            {
                return new VariantInfo("switch-oled", "Switch OLED", "switch", StrictIsolation: true);
            }
            if (HasUnnegatedWord(tLower, "lite") || tLower.Contains("hdh-001", StringComparison.Ordinal))
            {
                return new VariantInfo("switch-lite", "Switch Lite", "switch", StrictIsolation: true);
            }
            if (descShort != "")
            {
                if (HasUnnegatedWord(descShort, "oled"))
                {
                    return new VariantInfo("switch-oled", "Switch OLED", "switch", StrictIsolation: true);
                }
                if (HasUnnegatedWord(descShort, "lite"))
                {
                    return new VariantInfo("switch-lite", "Switch Lite", "switch", StrictIsolation: true);
                }
            }
            return new VariantInfo("switch-std", "Switch v1/v2", "switch", StrictIsolation: true);
        }

        // 3. PlayStation 5 (Pro vs Slim Digital/Disc vs CFI-12xx Digital/Disc vs Digital/Disc)
        if (!queryIsControllerOrGame && !titleIsConsoleAccessory &&
            (tLower.Contains("ps5", StringComparison.Ordinal) || tLower.Contains("playstation 5", StringComparison.Ordinal) ||
             qLower.Contains("ps5", StringComparison.Ordinal) || qLower.Contains("playstation 5", StringComparison.Ordinal)))
        {
            if (HasUnnegatedConsolePro(tLower) ||
                (descShort != "" && Ps5ProInDescRegex.IsMatch(descShort)) ||
                Ps5Cfi70Regex.IsMatch(titleAndDesc))
            {
                return new VariantInfo("ps5-pro", "PS5 Pro", "ps5", StrictIsolation: true);
            }

            Match cfi20 = Ps5Cfi20Regex.Match(titleAndDesc);
            Match cfi12 = Ps5Cfi12Regex.Match(titleAndDesc);

            bool isSlim = HasUnnegatedWord(tLower, "slim") ||
                          (descShort != "" && HasUnnegatedWord(descShort, "slim")) ||
                          cfi20.Success;
            bool isDigital = HasUnnegatedWord(tLower, "digital") ||
                             HasUnnegatedWord(tLower, "digitaal") ||
                             tLower.Contains("zonder disc", StringComparison.Ordinal);
            bool isDisc = !isDigital &&
                          (HasUnnegatedWord(tLower, "disc") ||
                           HasUnnegatedWord(tLower, "disk") ||
                           HasUnnegatedWord(tLower, "bluray") ||
                           tLower.Contains("blu-ray", StringComparison.Ordinal));

            if (!isDigital && !isDisc && descShort != "")
            {
                if (HasUnnegatedWord(descShort, "digital") || HasUnnegatedWord(descShort, "digitaal"))
                {
                    isDigital = true;
                }
                else if (HasUnnegatedWord(descShort, "disc") || HasUnnegatedWord(descShort, "disk"))
                {
                    isDisc = true;
                }
            }

            if (!isDigital && !isDisc)
            {
                string revSuffix = cfi20.Success ? cfi20.Groups[1].Value : (cfi12.Success ? cfi12.Groups[1].Value : "");
                if (revSuffix.Equals("b", StringComparison.OrdinalIgnoreCase)) isDigital = true;
                else if (revSuffix.Equals("a", StringComparison.OrdinalIgnoreCase)) isDisc = true;
            }

            if (isSlim)
            {
                if (isDigital) return new VariantInfo("ps5-slim-digital", "PS5 Slim Digital", "ps5", StrictIsolation: true);
                if (isDisc) return new VariantInfo("ps5-slim-disc", "PS5 Slim Disc", "ps5", StrictIsolation: true);
                return new VariantInfo("ps5-slim", "PS5 Slim", "ps5", StrictIsolation: true);
            }

            if (cfi12.Success)
            {
                if (isDigital) return new VariantInfo("ps5-digital-cfi12", "PS5 Digital CFI-12xx", "ps5", StrictIsolation: true);
                if (isDisc) return new VariantInfo("ps5-disc-cfi12", "PS5 Disc CFI-12xx", "ps5", StrictIsolation: true);
            }

            if (isDigital) return new VariantInfo("ps5-digital", "PS5 Digital", "ps5", StrictIsolation: true);
            if (isDisc) return new VariantInfo("ps5-disc", "PS5 Disc", "ps5", StrictIsolation: true);
            return new VariantInfo("ps5-base", "PS5", "ps5", StrictIsolation: false);
        }

        // 4. PlayStation 4 (Pro vs Slim vs Fat)
        if (!queryIsControllerOrGame && !titleIsConsoleAccessory &&
            (tLower.Contains("ps4", StringComparison.Ordinal) || tLower.Contains("playstation 4", StringComparison.Ordinal)))
        {
            if (HasUnnegatedConsolePro(tLower)) return new VariantInfo("ps4-pro", "PS4 Pro", "ps4", StrictIsolation: true);
            if (HasUnnegatedWord(tLower, "slim")) return new VariantInfo("ps4-slim", "PS4 Slim", "ps4", StrictIsolation: true);
            return new VariantInfo("ps4-std", "PS4", "ps4", StrictIsolation: true);
        }

        // 4b. Xbox Series X / S
        if (!queryIsControllerOrGame && !titleIsConsoleAccessory &&
            (tLower.Contains("xbox series", StringComparison.Ordinal) || qLower.Contains("xbox series", StringComparison.Ordinal)))
        {
            if (Regex.IsMatch(tLower, @"\bseries\s*x\b")) return new VariantInfo("xbox-series-x", "Xbox Series X", "xbox", StrictIsolation: true);
            if (Regex.IsMatch(tLower, @"\bseries\s*s\b")) return new VariantInfo("xbox-series-s", "Xbox Series S", "xbox", StrictIsolation: true);
        }

        // 5. Handhelds: Steam Deck (OLED vs LCD), ROG Ally (X / Z1 Extreme / Z1), Legion Go
        if (!titleIsConsoleAccessory &&
            (tLower.Contains("steam deck", StringComparison.Ordinal) || tLower.Contains("steamdeck", StringComparison.Ordinal) ||
             qLower.Contains("steam deck", StringComparison.Ordinal)))
        {
            if (HasUnnegatedWord(titleAndDesc, "oled"))
            {
                return new VariantInfo("steamdeck-oled", "Steam Deck OLED", "steamdeck", StrictIsolation: true);
            }
            return new VariantInfo("steamdeck-lcd", "Steam Deck LCD", "steamdeck", StrictIsolation: true);
        }

        if (!titleIsConsoleAccessory && (tLower.Contains("rog ally", StringComparison.Ordinal) || qLower.Contains("rog ally", StringComparison.Ordinal)))
        {
            if (Regex.IsMatch(tLower, @"\bally\s*x\b")) return new VariantInfo("rog-ally-x", "ROG Ally X", "handheld", StrictIsolation: true);
            if (tLower.Contains("extreme", StringComparison.Ordinal) || tLower.Contains("z1e", StringComparison.Ordinal))
                return new VariantInfo("rog-ally-z1e", "ROG Ally Z1 Extreme", "handheld", StrictIsolation: true);
            return new VariantInfo("rog-ally-z1", "ROG Ally Z1", "handheld", StrictIsolation: true);
        }

        if (!titleIsConsoleAccessory && (tLower.Contains("legion go", StringComparison.Ordinal) || qLower.Contains("legion go", StringComparison.Ordinal)))
        {
            return new VariantInfo("legion-go", "Lenovo Legion Go", "handheld", StrictIsolation: true);
        }

        // 6. AirPods (Max vs Pro 2 vs Pro vs Gen 4/3/2)
        if (tLower.Contains("airpods", StringComparison.Ordinal) || qLower.Contains("airpods", StringComparison.Ordinal))
        {
            if (HasUnnegatedWord(tLower, "max")) return new VariantInfo("airpods-max", "AirPods Max", "airpods", StrictIsolation: true);
            if (HasUnnegatedWord(tLower, "pro"))
            {
                if (AirPodsPro2Regex.IsMatch(titleAndDesc))
                {
                    return new VariantInfo("airpods-pro-2", "AirPods Pro 2", "airpods", StrictIsolation: true);
                }
                return new VariantInfo("airpods-pro-1", "AirPods Pro 1", "airpods", StrictIsolation: true);
            }
            if (AirPods4Regex.IsMatch(tLower)) return new VariantInfo("airpods-4", "AirPods 4", "airpods", StrictIsolation: true);
            if (AirPods3Regex.IsMatch(tLower)) return new VariantInfo("airpods-3", "AirPods 3", "airpods", StrictIsolation: true);
            if (AirPods2Regex.IsMatch(tLower)) return new VariantInfo("airpods-2", "AirPods 2", "airpods", StrictIsolation: true);
            return new VariantInfo("airpods-std", "AirPods", "airpods", StrictIsolation: true);
        }

        // 7. iPhone (model + tier)
        Match ipm = IphoneRegex.Match(tLower);
        if (ipm.Success)
        {
            string gen = WhitespaceCollapseRegex.Replace(ipm.Groups[1].Value.Trim(), "-");
            string tier = ipm.Groups[2].Success ? WhitespaceCollapseRegex.Replace(ipm.Groups[2].Value.Trim(), "-") : "";
            string key = tier != "" ? $"iphone-{gen}-{tier}" : $"iphone-{gen}";
            string label = tier != ""
                ? $"iPhone {gen.ToUpperInvariant()} {System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(tier.Replace('-', ' '))}"
                : $"iPhone {gen.ToUpperInvariant()}";
            return new VariantInfo(key, label, "iphone", StrictIsolation: true);
        }

        // 8. iPad (Pro / Air / Mini + M-chip)
        if (HasWord(tLower, "ipad") || HasWord(qLower, "ipad"))
        {
            string tier = HasUnnegatedWord(tLower, "pro") ? "pro"
                : (HasUnnegatedWord(tLower, "air") ? "air"
                : (HasUnnegatedWord(tLower, "mini") ? "mini" : "base"));
            Match? mChip = FindUnnegatedMatch(tLower, AppleSiliconRegex) ?? FindUnnegatedMatch(titleAndDesc, AppleSiliconRegex);
            string chip = mChip != null ? $"m{mChip.Groups[1].Value}" : "";
            string key = chip != "" ? $"ipad-{tier}-{chip}" : $"ipad-{tier}";
            string tierLbl = tier == "base" ? "iPad" : $"iPad {char.ToUpperInvariant(tier[0])}{tier.Substring(1)}";
            string label = chip != "" ? $"{tierLbl} {chip.ToUpperInvariant()}" : tierLbl;
            return new VariantInfo(key, label, "ipad", StrictIsolation: true);
        }

        // 9. Discrete GPUs (only when NOT a whole computer search and NOT a standalone GPU part/waterblock/box)
        if (!Filters.IsWholeComputerQuery(qLower) && !IsWholePcTitle(tLower) &&
            !IsStandaloneAccessoryTitle(title, tLower, HardwarePartAccessoryTerms, qLower))
        {
            Match gm = GpuModelRegex.Match(tLower);
            if (gm.Success)
            {
                string prefix = gm.Groups[1].Value.ToLowerInvariant();
                string num = gm.Groups[2].Value;
                string suffix = gm.Groups[3].Success
                    ? WhitespaceCollapseRegex.Replace(gm.Groups[3].Value.ToLowerInvariant().Trim(), "-")
                    : "";
                string key = suffix != "" ? $"gpu-{prefix}-{num}-{suffix}" : $"gpu-{prefix}-{num}";
                string label = suffix != ""
                    ? $"{prefix.ToUpperInvariant()} {num} {suffix.Replace('-', ' ').ToUpperInvariant()}"
                    : $"{prefix.ToUpperInvariant()} {num}";
                return new VariantInfo(key, label, "gpu", StrictIsolation: true);
            }

            Match arc = IntelArcGpuRegex.Match(tLower);
            if (arc.Success)
            {
                string model = arc.Groups[1].Value.ToLowerInvariant();
                return new VariantInfo($"gpu-arc-{model}", $"Intel Arc {model.ToUpperInvariant()}", "gpu", StrictIsolation: true);
            }
        }

        // 9b. Standalone CPUs (AMD Ryzen incl. spelling aliases, Intel Core 10th-14th gen & Core Ultra 200S/Plus;
        // never on whole PC/laptop, and never when a motherboard only mentions CPU compatibility like "geschikt voor Ryzen 5600")
        if (!Filters.IsWholeComputerQuery(qLower) && !IsWholePcTitle(tLower) &&
            !IsStandaloneAccessoryTitle(title, tLower, HardwarePartAccessoryTerms, qLower) &&
            !Filters.IsCompatibilityOnlyCpuMention(title, description))
        {
            Match rzm = RyzenCpuRegex.Match(tLower);
            if (rzm.Success)
            {
                string code = rzm.Groups[1].Value.ToLowerInvariant();
                return new VariantInfo($"cpu-ryzen-{code}", $"Ryzen {code.ToUpperInvariant()}", "cpu", StrictIsolation: true);
            }

            Match icm = IntelDesktopCpuRegex.Match(tLower);
            if (icm.Success)
            {
                string tier = icm.Groups[1].Value;
                string sku = icm.Groups[2].Value.ToLowerInvariant();
                return new VariantInfo($"cpu-intel-{sku}", $"Core i{tier}-{sku.ToUpperInvariant()}", "cpu", StrictIsolation: true);
            }

            Match ium = IntelCoreUltraDesktopRegex.Match(tLower);
            if (ium.Success)
            {
                string tier = ium.Groups[1].Success ? ium.Groups[1].Value : "";
                string sku = ium.Groups[2].Value.ToLowerInvariant();
                bool isPlus = ium.Groups[3].Success;
                string key = isPlus ? $"cpu-intel-ultra-{sku}-plus" : $"cpu-intel-ultra-{sku}";
                string tierPrefix = tier != "" ? $"Core Ultra {tier} " : "Core Ultra ";
                string label = isPlus ? $"{tierPrefix}{sku.ToUpperInvariant()} Plus" : $"{tierPrefix}{sku.ToUpperInvariant()}";
                return new VariantInfo(key, label, "cpu", StrictIsolation: true);
            }
        }

        // 10. Standalone RAM sticks (DDR4/DDR5 + capacity + SODIMM)
        if (!Filters.IsWholeComputerQuery(qLower) && !IsWholePcTitle(tLower))
        {
            Match rm = RamSpecRegex.Match(tLower);
            if (!rm.Success && (tLower.Contains("sodimm") || tLower.Contains("so-dimm") || tLower.Contains("so dimm")))
                rm = RamSpecRegex.Match(descShort);
            if (rm.Success)
            {
                string gen = rm.Groups[1].Value.ToLowerInvariant();
                int totalGb = ExtractRamCapacityGb(tLower);
                if (totalGb == 0 && !KitMultiplierGbRegex.IsMatch(tLower))
                    totalGb = ExtractRamCapacityGb(descShort);
                bool sodimm = tLower.Contains("sodimm", StringComparison.Ordinal) ||
                              tLower.Contains("so-dimm", StringComparison.Ordinal) ||
                              tLower.Contains("so dimm", StringComparison.Ordinal) ||
                              tLower.Contains("laptop geheugen", StringComparison.Ordinal) ||
                              tLower.Contains("laptop-geheugen", StringComparison.Ordinal) ||
                              tLower.Contains("laptop ram", StringComparison.Ordinal) ||
                              tLower.Contains("notebook", StringComparison.Ordinal);
                if (totalGb > 0)
                {
                    string key = sodimm ? $"ram-{gen}-{totalGb}gb-sodimm" : $"ram-{gen}-{totalGb}gb";
                    string label = sodimm ? $"{gen.ToUpperInvariant()} {totalGb}GB SODIMM" : $"{gen.ToUpperInvariant()} {totalGb}GB";
                    return new VariantInfo(key, label, "ram", StrictIsolation: true);
                }
            }
        }

        // 11. Standalone NVMe SSD models (when NOT a whole computer)
        if (!Filters.IsWholeComputerQuery(qLower) && !IsWholePcTitle(tLower))
        {
            Match ssdm = NvmeModelRegex.Match(tLower);
            Match tbm = StorageCapacityRegex.Match(tLower);
            if (ssdm.Success && tbm.Success)
            {
                string model = WhitespaceCollapseRegex.Replace(ssdm.Groups[1].Value.Trim().ToLowerInvariant(), "-");
                string cap = tbm.Groups[1].Success ? tbm.Groups[1].Value + "tb" : tbm.Groups[2].Value + "gb";
                string label = $"{System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(model.Replace('-', ' '))} {cap.ToUpperInvariant()}";
                return new VariantInfo($"ssd-{model}-{cap}", label, "ssd", StrictIsolation: true);
            }
        }

        // 12. Sonos speakers & soundbars (strict model & gen split, excluding wall mounts/stands/cables)
        if ((HasWord(tLower, "sonos") || HasWord(qLower, "sonos")) &&
            !IsStandaloneAccessoryTitle(title, tLower, AudioAccessoryTerms, qLower))
        {
            VariantInfo? sonos = ClassifySonos(tLower);
            if (sonos != null)
            {
                return sonos;
            }
        }

        // 13. Makita cordless tools & batteries (strict exact model code match)
        if (HasWord(tLower, "makita") || HasWord(qLower, "makita") || MakitaModelRegex.IsMatch(tLower))
        {
            Match mk = MakitaModelRegex.Match(tLower);
            if (mk.Success)
            {
                string code = mk.Groups[1].Value.ToLowerInvariant();
                return new VariantInfo($"makita-{code}", $"Makita {code.ToUpperInvariant()}", "makita", StrictIsolation: true);
            }
        }

        // 14. Mini PCs (Lenovo ThinkCentre Tiny & Dell OptiPlex Micro)
        Match tiny = LenovoTinyModelRegex.Match(tLower);
        if (tiny.Success && (tLower.Contains("lenovo", StringComparison.Ordinal) || tLower.Contains("thinkcentre", StringComparison.Ordinal) ||
                             tLower.Contains("tiny", StringComparison.Ordinal) || qLower.Contains("tiny", StringComparison.Ordinal) ||
                             qLower.Contains("lenovo", StringComparison.Ordinal) || qLower.Contains(tiny.Groups[1].Value, StringComparison.OrdinalIgnoreCase)))
        {
            string code = tiny.Groups[1].Value.ToLowerInvariant();
            return new VariantInfo($"minipc-lenovo-{code}", $"Lenovo Tiny {code.ToUpperInvariant()}", "minipc", StrictIsolation: true);
        }

        Match opti = OptiPlexMicroRegex.Match(tLower);
        if (opti.Success && (tLower.Contains("micro", StringComparison.Ordinal) || tLower.Contains("mff", StringComparison.Ordinal) ||
                             tLower.Contains("mini", StringComparison.Ordinal) || qLower.Contains("micro", StringComparison.Ordinal)))
        {
            string num = opti.Groups[1].Value;
            return new VariantInfo($"minipc-optiplex-{num}", $"OptiPlex {num} Micro", "minipc", StrictIsolation: true);
        }

        return null;
    }

    private static VariantInfo? ClassifySonos(string tLower)
    {
        if (Regex.IsMatch(tLower, @"\bera\s*300\b")) return new VariantInfo("sonos-era-300", "Sonos Era 300", "sonos", StrictIsolation: true);
        if (Regex.IsMatch(tLower, @"\bera\s*100\b")) return new VariantInfo("sonos-era-100", "Sonos Era 100", "sonos", StrictIsolation: true);
        if (Regex.IsMatch(tLower, @"\barc\s*ultra\b")) return new VariantInfo("sonos-arc-ultra", "Sonos Arc Ultra", "sonos", StrictIsolation: true);
        if (HasUnnegatedWord(tLower, "arc")) return new VariantInfo("sonos-arc", "Sonos Arc", "sonos", StrictIsolation: true);
        if (Regex.IsMatch(tLower, @"\bsub\s*mini\b")) return new VariantInfo("sonos-sub-mini", "Sonos Sub Mini", "sonos", StrictIsolation: true);
        if (HasUnnegatedWord(tLower, "sub")) return new VariantInfo("sonos-sub", "Sonos Sub", "sonos", StrictIsolation: true);
        if (HasUnnegatedWord(tLower, "beam"))
        {
            if (Regex.IsMatch(tLower, @"\b(?:gen\s*2|2e?\s*gen|g2|beam\s*2)\b"))
                return new VariantInfo("sonos-beam-gen2", "Sonos Beam Gen 2", "sonos", StrictIsolation: true);
            return new VariantInfo("sonos-beam-gen1", "Sonos Beam Gen 1", "sonos", StrictIsolation: true);
        }
        if (Regex.IsMatch(tLower, @"\bmove\s*2\b")) return new VariantInfo("sonos-move-2", "Sonos Move 2", "sonos", StrictIsolation: true);
        if (HasUnnegatedWord(tLower, "move")) return new VariantInfo("sonos-move", "Sonos Move", "sonos", StrictIsolation: true);
        if (Regex.IsMatch(tLower, @"\broam\s*2\b")) return new VariantInfo("sonos-roam-2", "Sonos Roam 2", "sonos", StrictIsolation: true);
        if (HasUnnegatedWord(tLower, "roam")) return new VariantInfo("sonos-roam", "Sonos Roam", "sonos", StrictIsolation: true);
        if (Regex.IsMatch(tLower, @"\bone\s*sl\b")) return new VariantInfo("sonos-one-sl", "Sonos One SL", "sonos", StrictIsolation: true);
        if (HasUnnegatedWord(tLower, "one")) return new VariantInfo("sonos-one", "Sonos One", "sonos", StrictIsolation: true);
        if (Regex.IsMatch(tLower, @"\bplay\s*:?\s*1\b")) return new VariantInfo("sonos-play-1", "Sonos Play:1", "sonos", StrictIsolation: true);
        if (HasUnnegatedWord(tLower, "five") || Regex.IsMatch(tLower, @"\bplay\s*:?\s*5\b"))
            return new VariantInfo("sonos-five", "Sonos Five", "sonos", StrictIsolation: true);
        if (HasUnnegatedWord(tLower, "ray")) return new VariantInfo("sonos-ray", "Sonos Ray", "sonos", StrictIsolation: true);
        return null;
    }

    // Detects standalone accessory/game/empty-box listings while keeping real main-device bundles ("PS5 met 2 controllers", "PS5 mit Controller, Kabel").
    private static bool IsStandaloneAccessoryTitle(string originalTitle, string tLower, string[] extraAccessoryTerms, string qLower = "")
    {
        if (Filters.FindAccessoryWord(originalTitle, qLower) != "")
        {
            return true;
        }

        foreach (string term in extraAccessoryTerms)
        {
            int idx = tLower.IndexOf(term, StringComparison.Ordinal);
            while (idx >= 0)
            {
                int end = idx + term.Length;
                bool startOk = idx == 0 || !char.IsLetterOrDigit(tLower[idx - 1]);
                bool endOk = end == tLower.Length || !char.IsLetterOrDigit(tLower[end]);
                if (startOk && endOk)
                {
                    // Empty-box phrases are never bundled extras
                    bool isEmptyBox = term.Contains("doos", StringComparison.Ordinal);
                    if (isEmptyBox || !Filters.IsBundledInTitle(tLower, idx, qLower))
                    {
                        return true;
                    }
                }
                idx = tLower.IndexOf(term, idx + 1, StringComparison.Ordinal);
            }
        }

        return false;
    }

    // Formats a persisted variant key (e.g. "mac-air-m1") into a readable label & strict flag when loading from disk.
    public static (string Label, bool Strict) DescribeKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return ("", false);
        }

        bool strict = !key.Equals("ps5-base", StringComparison.OrdinalIgnoreCase);
        if (key.StartsWith("mac-", StringComparison.OrdinalIgnoreCase))
        {
            string[] parts = key.Split('-', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3)
            {
                string formLbl = parts[1].ToLowerInvariant() switch
                {
                    "air" => "MacBook Air",
                    "pro" => "MacBook Pro",
                    "mini" => "Mac Mini",
                    "imac" => "iMac",
                    "studio" => "Mac Studio",
                    _ => "MacBook"
                };
                string chip = string.Join(" ", parts.Skip(2).Select(p =>
                    p.Equals("intel", StringComparison.OrdinalIgnoreCase) ? "Intel"
                    : p.Equals("unknown", StringComparison.OrdinalIgnoreCase) ? "(chip ?)"
                    : (p.Length == 2 && (p[0] == 'm' || p[0] == 'M') && char.IsDigit(p[1])
                        ? p.ToUpperInvariant()
                        : char.ToUpperInvariant(p[0]) + p.Substring(1))));
                return ($"{formLbl} {chip}", true);
            }
        }

        if (key.StartsWith("laptop-", StringComparison.OrdinalIgnoreCase))
        {
            if (key.Equals("laptop-unknown", StringComparison.OrdinalIgnoreCase))
            {
                return ("Laptop (?)", true);
            }

            string rest = key.Substring("laptop-".Length);
            int lastDash = rest.LastIndexOf('-');
            if (lastDash > 0 && lastDash < rest.Length - 1)
            {
                string tier = rest.Substring(0, lastDash).ToLowerInvariant();
                string cpu = rest.Substring(lastDash + 1).ToLowerInvariant();
                string tierLbl = FormatLaptopTierLabel(tier);
                string cpuLbl = FormatLaptopCpuLabel(cpu);
                return ($"{tierLbl} {cpuLbl}".Trim(), true);
            }
        }

        string fallback = System.Globalization.CultureInfo.InvariantCulture.TextInfo
            .ToTitleCase(key.Replace('-', ' '));
        return (fallback, strict);
    }

    private static readonly Regex SealedOrNewRegex = new Regex(
        @"\b(?:nieuw\s+in\s+(?:de\s+)?doos|nieuwe?\s+in\s+doos|nid|bnib|nib|sealed|geseald|gesealde|verzegeld|verzegelde|ongeopend|ongeopende|fabrieksnieuw|splinternieuw|ongebruikt\s+in\s+doos|niet\s+geopend|nog\s+in\s+(?:de\s+)?seal|in\s+seal|nog\s+geseald)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex UsedOverrideRegex = new Regex(
        @"\b(?:zo\s+goed\s+als\s+nieuw|z\.?g\.?a\.?n\.?|als\s+nieuw|gebruikt|gebruikte|tweedehands|defect|defecte|kapot|kapotte|onderdelen|for\s+parts)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex QueryWantsNewRegex = new Regex(
        @"\b(?:nieuw|nieuwe|sealed|geseald|bnib|ongeopend|splinternieuw|fabrieksnieuw)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public const string ConditionUsed = "used";
    public const string ConditionNew = "new";

    // Splits listings into "new" (brand-new / sealed / BNIB) vs "used" so sealed/retail listings
    // never inflate used market medians (e.g. sealed PS5 Digital mixing with used PS5 Digital).
    public static string ClassifyConditionBand(string? condition, string? title = "", string? description = "")
    {
        string cond = (condition ?? "").Trim().ToLowerInvariant();
        string tLower = (title ?? "").ToLowerInvariant();
        string dLower = string.IsNullOrWhiteSpace(description)
            ? ""
            : (description.Length > 300 ? description.Substring(0, 300) : description).ToLowerInvariant();

        if (UsedOverrideRegex.IsMatch(tLower))
        {
            return ConditionUsed;
        }

        if (FindUnnegatedMatch(tLower, SealedOrNewRegex) != null)
        {
            return ConditionNew;
        }

        if (cond is "nieuw" or "new" or "brand new")
        {
            if (dLower != "" && UsedOverrideRegex.IsMatch(dLower))
            {
                return ConditionUsed;
            }
            return ConditionNew;
        }

        if (cond is "niet werkend" or "gebruikt" or "used" or "refurbished" or "zo goed als nieuw")
        {
            return ConditionUsed;
        }

        if (dLower != "" && !UsedOverrideRegex.IsMatch(dLower) && FindUnnegatedMatch(dLower, SealedOrNewRegex) != null)
        {
            return ConditionNew;
        }

        return ConditionUsed;
    }

    public static bool QueryWantsNewCondition(string? query)
    {
        return !string.IsNullOrWhiteSpace(query) && QueryWantsNewRegex.IsMatch(query);
    }

    public static bool IsAmbiguousKey(string key) =>
        string.IsNullOrEmpty(key) ||
        key.EndsWith("-unknown", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("-unknown-", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("ps5-base", StringComparison.OrdinalIgnoreCase);

    private static bool IsWindowsLaptopListing(string originalTitle, string tLower, string qLower)
    {
        if (HasWord(tLower, "ipad") || tLower.Contains("galaxy tab", StringComparison.Ordinal) ||
            tLower.Contains("surface pro", StringComparison.Ordinal) || tLower.Contains("surface go", StringComparison.Ordinal) ||
            tLower.Contains("legion go", StringComparison.Ordinal) || tLower.Contains("rog ally", StringComparison.Ordinal) ||
            HasWord(tLower, "tablet") || HasWord(tLower, "iphone") ||
            tLower.Contains("optiplex", StringComparison.Ordinal) || tLower.Contains("elitedesk", StringComparison.Ordinal) ||
            tLower.Contains("prodesk", StringComparison.Ordinal) || tLower.Contains("thinkcentre", StringComparison.Ordinal) ||
            HasWord(tLower, "desktop") || HasWord(tLower, "gamepc") || tLower.Contains("game pc", StringComparison.Ordinal))
        {
            return false;
        }

        if (qLower != "" && (HasWord(qLower, "ram") || qLower.Contains("ddr4", StringComparison.Ordinal) ||
                             qLower.Contains("ddr5", StringComparison.Ordinal) || qLower.Contains("sodimm", StringComparison.Ordinal) ||
                             qLower.Contains("so-dimm", StringComparison.Ordinal) || HasWord(qLower, "ssd") ||
                             HasWord(qLower, "nvme") || HasWord(qLower, "lader") || HasWord(qLower, "oplader") ||
                             HasWord(qLower, "accu") || HasWord(qLower, "batterij") || HasWord(qLower, "dock") ||
                             HasWord(qLower, "tas") || HasWord(qLower, "sleeve")))
        {
            return false;
        }

        foreach (string part in LaptopPartTitlePhrases)
        {
            if (tLower.Contains(part, StringComparison.Ordinal))
            {
                return false;
            }
        }

        bool looksLikeLaptop =
            HasWord(tLower, "laptop") || HasWord(tLower, "notebook") ||
            HasWord(qLower, "laptop") || HasWord(qLower, "notebook") ||
            LaptopXpsRegex.IsMatch(tLower) ||
            LaptopBrandOrModelMarkers.Any(m => m.Contains(' ')
                ? (tLower.Contains(m, StringComparison.Ordinal) || qLower.Contains(m, StringComparison.Ordinal))
                : (HasWord(tLower, m) || HasWord(qLower, m)));

        if (!looksLikeLaptop)
        {
            return false;
        }

        if (IsStandaloneAccessoryTitle(originalTitle, tLower, LaptopAccessoryTerms, qLower))
        {
            return false;
        }

        return true;
    }

    private static VariantInfo ClassifyWindowsLaptop(string tLower, string descLower)
    {
        string titleAndDesc = descLower == "" ? tLower : (tLower + " " + descLower);

        // 1. Business / form-factor tier (budget/school markers always win over series number,
        //    e.g. "Dell Latitude 3190 Education" or "ThinkPad 11e" -> budget).
        string tier;
        if (HasWord(titleAndDesc, "chromebook") ||
            HasWord(titleAndDesc, "education") ||
            HasWord(tLower, "11e") ||
            LaptopBudgetScreenRegex.IsMatch(tLower) ||
            (descLower != "" && LaptopBudgetScreenRegex.IsMatch(descLower) &&
             !LaptopLatitude57Regex.IsMatch(tLower) && !LaptopThinkPadTxRegex.IsMatch(tLower)))
        {
            tier = "budget";
        }
        else if (LaptopLatitude57Regex.IsMatch(tLower) || (descLower != "" && LaptopLatitude57Regex.IsMatch(descLower)))
        {
            tier = "lat57";
        }
        else if (LaptopLatitude3Regex.IsMatch(tLower) || (descLower != "" && LaptopLatitude3Regex.IsMatch(descLower)))
        {
            tier = "lat3";
        }
        else if (LaptopThinkPadTxRegex.IsMatch(tLower) || (descLower != "" && LaptopThinkPadTxRegex.IsMatch(descLower)))
        {
            tier = "tp-tx";
        }
        else if (LaptopThinkPadElRegex.IsMatch(tLower) || (descLower != "" && LaptopThinkPadElRegex.IsMatch(descLower)))
        {
            tier = "tp-el";
        }
        else if (HasWord(tLower, "elitebook") || HasWord(descLower, "elitebook"))
        {
            tier = "elitebook";
        }
        else if (HasWord(tLower, "probook") || HasWord(descLower, "probook"))
        {
            tier = "probook";
        }
        else if (HasWord(tLower, "latitude") || HasWord(tLower, "thinkpad"))
        {
            // Series number omitted (e.g. "Dell Latitude i5") — keep ambiguous so 3xxx never blends with 5xxx/7xxx
            tier = "unknown";
        }
        else if (LaptopDiscreteGpuRegex.IsMatch(tLower) ||
                 LaptopGamingMarkers.Any(m => m.Contains(' ') ? tLower.Contains(m, StringComparison.Ordinal) : HasWord(tLower, m)))
        {
            tier = "gaming";
        }
        else
        {
            tier = "std";
        }

        // 2. CPU class (title checked across ALL classes first, then description as fallback)
        string cpu = ExtractLaptopCpuClass(tLower);
        if (cpu == "unknown" && descLower != "")
        {
            cpu = ExtractLaptopCpuClass(descLower);
        }

        if (tier is "std" or "unknown" && cpu == "unknown")
        {
            return new VariantInfo("laptop-unknown", "Laptop (?)", "laptop", StrictIsolation: true);
        }

        string key = $"laptop-{tier}-{cpu}";
        string label = $"{FormatLaptopTierLabel(tier)} {FormatLaptopCpuLabel(cpu)}".Trim();
        return new VariantInfo(key, label, "laptop", StrictIsolation: true);
    }

    private static string ExtractLaptopCpuClass(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "unknown";
        }

        if (FindUnnegatedMatch(text, LaptopLowEndCpuRegex) != null)
        {
            return "celeron";
        }

        if (FindUnnegatedMatch(text, LaptopRyzenCpuRegex) != null)
        {
            return "ryzen";
        }

        if (FindUnnegatedMatch(text, LaptopCoreI5I7Regex) != null)
        {
            return "i5i7";
        }

        if (FindUnnegatedMatch(text, LaptopCoreI3Regex) != null)
        {
            return "i3";
        }

        return "unknown";
    }

    private static string FormatLaptopTierLabel(string tier) => tier switch
    {
        "budget" => "Budget Laptop",
        "lat3" => "Latitude 3xxx",
        "lat57" => "Latitude 5/7xxx",
        "tp-el" => "ThinkPad E/L",
        "tp-tx" => "ThinkPad T/X",
        "probook" => "ProBook",
        "elitebook" => "EliteBook",
        "gaming" => "Gaming Laptop",
        "unknown" => "Laptop (tier ?)",
        _ => "Laptop"
    };

    private static string FormatLaptopCpuLabel(string cpu) => cpu switch
    {
        "celeron" => "Celeron/Pentium/Atom",
        "i3" => "Core i3",
        "i5i7" => "Core i5/i7",
        "ryzen" => "Ryzen",
        _ => "(CPU ?)"
    };

    private static VariantInfo ClassifyMac(string tLower, string descLower)
    {
        string form = tLower.Contains("mac mini", StringComparison.Ordinal) ? "mini"
            : (tLower.Contains("mac studio", StringComparison.Ordinal) ? "studio"
            : (tLower.Contains("imac", StringComparison.Ordinal) ? "imac"
            : (HasWord(tLower, "air") ? "air"
            : (HasWord(tLower, "pro") ? "pro" : "macbook"))));

        string formLbl = form switch
        {
            "air" => "MacBook Air",
            "pro" => "MacBook Pro",
            "mini" => "Mac Mini",
            "imac" => "iMac",
            "studio" => "Mac Studio",
            _ => "MacBook"
        };

        VariantInfo BuildChip(Match m)
        {
            string gen = "m" + m.Groups[1].Value;
            string tier = m.Groups[2].Success ? m.Groups[2].Value.ToLowerInvariant() : "";
            string chipKey = tier != "" ? $"{gen}-{tier}" : gen;
            string chipLbl = tier != ""
                ? $"{gen.ToUpperInvariant()} {char.ToUpperInvariant(tier[0])}{tier.Substring(1)}"
                : gen.ToUpperInvariant();
            return new VariantInfo($"mac-{form}-{chipKey}", $"{formLbl} {chipLbl}", "mac", StrictIsolation: true);
        }

        VariantInfo? TryByANumber(string text)
        {
            foreach (Match am in MacModelARegex.Matches(text))
            {
                string code = am.Groups[1].Value;
                if (AppleSiliconANumbers.TryGetValue(code, out var silicon))
                {
                    string f = form is "macbook" ? silicon.Form : form;
                    return new VariantInfo($"mac-{f}-{silicon.Chip}", silicon.Label, "mac", StrictIsolation: true);
                }
                if (IntelMacANumbers.TryGetValue(code, out var intel))
                {
                    string f = form is "macbook" ? intel.Form : form;
                    return new VariantInfo($"mac-{f}-intel", intel.Label, "mac", StrictIsolation: true);
                }
            }
            return null;
        }

        // 1. Title signals ALWAYS beat description (so "MacBook Pro 2015 i5" + "met nieuwe M2 SSD" stays Intel!)
        Match? mTitle = FindUnnegatedMatch(tLower, AppleSiliconRegex);
        if (mTitle != null)
        {
            return BuildChip(mTitle);
        }

        VariantInfo? titleA = TryByANumber(tLower);
        if (titleA != null)
        {
            return titleA;
        }

        if (IntelCpuRegex.IsMatch(tLower) || MacOldYearRegex.IsMatch(tLower))
        {
            return new VariantInfo($"mac-{form}-intel", $"{formLbl} Intel", "mac", StrictIsolation: true);
        }

        // 2. Description fallback only when the title did not identify the chip/generation
        if (descLower != "")
        {
            Match? mDesc = FindUnnegatedMatch(descLower, AppleSiliconRegex);
            if (mDesc != null)
            {
                return BuildChip(mDesc);
            }

            VariantInfo? descA = TryByANumber(descLower);
            if (descA != null)
            {
                return descA;
            }

            if (IntelCpuRegex.IsMatch(descLower) || MacOldYearRegex.IsMatch(descLower))
            {
                return new VariantInfo($"mac-{form}-intel", $"{formLbl} Intel", "mac", StrictIsolation: true);
            }
        }

        // 3. Chip genuinely not stated — isolate in unknown bucket so it NEVER pulls M-series OR Intel pricing falsely
        return new VariantInfo($"mac-{form}-unknown", $"{formLbl} (chip ?)", "mac", StrictIsolation: true);
    }

    private static Match? FindUnnegatedMatch(string text, Regex regex)
    {
        foreach (Match m in regex.Matches(text))
        {
            int start = Math.Max(0, m.Index - 20);
            string before = text.Substring(start, m.Index - start);
            if (!NegatedBeforeRegex.IsMatch(before))
            {
                return m;
            }
        }
        return null;
    }

    private static bool HasUnnegatedConsolePro(string text)
    {
        int idx = text.IndexOf("pro", StringComparison.Ordinal);
        while (idx >= 0)
        {
            int end = idx + 3;
            bool startOk = idx == 0 || !char.IsLetterOrDigit(text[idx - 1]);
            bool endOk = end == text.Length || !char.IsLetterOrDigit(text[end]);
            if (startOk && endOk)
            {
                int beforeStart = Math.Max(0, idx - 20);
                string before = text.Substring(beforeStart, idx - beforeStart);
                string after = end < text.Length ? text.Substring(end, Math.Min(20, text.Length - end)) : "";
                if (!NegatedBeforeRegex.IsMatch(before) && !ProControllerAfterRegex.IsMatch(after))
                {
                    return true;
                }
            }
            idx = text.IndexOf("pro", idx + 1, StringComparison.Ordinal);
        }
        return false;
    }

    private static bool HasUnnegatedWord(string text, string word)
    {
        int idx = text.IndexOf(word, StringComparison.Ordinal);
        while (idx >= 0)
        {
            int end = idx + word.Length;
            bool startOk = idx == 0 || !char.IsLetterOrDigit(text[idx - 1]);
            bool endOk = end == text.Length || !char.IsLetterOrDigit(text[end]);
            if (startOk && endOk)
            {
                int beforeStart = Math.Max(0, idx - 20);
                string before = text.Substring(beforeStart, idx - beforeStart);
                if (!NegatedBeforeRegex.IsMatch(before))
                {
                    return true;
                }
            }
            idx = text.IndexOf(word, idx + 1, StringComparison.Ordinal);
        }
        return false;
    }

    private static int ExtractRamCapacityGb(string text)
    {
        Match kit = KitMultiplierGbRegex.Match(text);
        if (kit.Success &&
            int.TryParse(kit.Groups[1].Value, out int sticks) &&
            int.TryParse(kit.Groups[2].Value, out int perStick))
        {
            return sticks * perStick;
        }

        Match cap = CapacityGbRegex.Match(text);
        if (cap.Success && int.TryParse(cap.Groups[1].Value, out int gb))
        {
            return gb;
        }

        return 0;
    }

    private static bool IsWholePcTitle(string tLower)
    {
        return HasWord(tLower, "laptop") || HasWord(tLower, "desktop") ||
               HasWord(tLower, "gamepc") || tLower.Contains("game pc", StringComparison.Ordinal) ||
               tLower.Contains("gaming pc", StringComparison.Ordinal) || HasWord(tLower, "computer") ||
               HasWord(tLower, "workstation") || HasWord(tLower, "thinkpad") || HasWord(tLower, "macbook") ||
               HasWord(tLower, "latitude") || HasWord(tLower, "elitebook") || HasWord(tLower, "probook") ||
               HasWord(tLower, "chromebook");
    }

    private static bool HasWord(string text, string word)
    {
        int idx = text.IndexOf(word, StringComparison.Ordinal);
        while (idx >= 0)
        {
            int end = idx + word.Length;
            bool startOk = idx == 0 || !char.IsLetterOrDigit(text[idx - 1]);
            bool endOk = end == text.Length || !char.IsLetterOrDigit(text[end]);
            if (startOk && endOk)
            {
                return true;
            }
            idx = text.IndexOf(word, idx + 1, StringComparison.Ordinal);
        }
        return false;
    }
}
