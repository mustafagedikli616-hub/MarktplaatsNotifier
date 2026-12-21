using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

public static class Filters
{
    private static readonly char[] ClauseSeparators = { '.', ',', '!', '?', '\n', '\r', ';', ':' };

    // Matches a whole-word negation right before a fault/accessory word (Dutch, German & English), e.g.:
    // "geen barst", "zonder waterschade", "niet gebarsten", "nooit gevallen", "ohne Kabel", "without charger".
    private static readonly Regex NegationBeforeWord = new Regex(
        @"\b(?:geen|zonder|niet|nooit|ohne|without|no)\s+(?:(?:enkele|enige|zichtbare|grote|diepe)\s+|[\p{L}\d]+\s+of\s+)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Consumer RAM listings often say "Non-ECC" or "on-die ECC" (built into all DDR5); do not treat those as server ECC.
    private static readonly Regex NonEccOrOnDieBeforeRegex = new Regex(
        @"\b(?:(?:non|niet)[\s-]+|on[\s-]?die\s+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Words in skip lists that represent accessories/extras rather than faults or wrong device types.
    // Checked ONLY in ad.Title (never ad.Description) and exempted when part of a main-product bundle.
    private static readonly HashSet<string> ExactAccessorySkipWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "kabel", "kabels", "cable", "cables", "ladekabel", "stroomkabel", "voedingskabel", "hdmikabel", "hdmi",
        "adapter", "adapters", "oplader", "opladers", "lader", "laders", "charger", "netzteil", "voeding",
        "hoes", "hoesje", "hoesjes", "case", "cases", "cover", "covers", "sleeve", "hülle", "hulle", "schutzhülle",
        "tas", "tasje", "tasche", "draagtas", "reistas", "opbergtas", "koffer", "faceplate", "faceplates", "platen",
        "screenprotector", "protector", "beschermglas", "glasplaatje", "folie", "bumper", "skin", "sticker", "stickers",
        "beugel", "muurbeugel", "wandbeugel", "houder", "standaard", "stand", "vloerstandaard", "dock", "docking",
        "laadstation", "ladestation", "charging", "voet", "poot", "statief", "tripod",
        "controller", "controllers", "dualsense", "dualshock", "joycon", "joy-con", "gamepad",
        "game", "games", "spel", "spellen", "spiel", "spiele", "amiibo", "cartridge",
        "stylus", "pencil", "apple pencil", "toetsenbord", "keyboard", "magic keyboard", "muis", "mouse", "trackpad", "muismat",
        "headset", "koptelefoon", "oortjes", "oortelefoon", "earbuds", "microfoon",
        "bandje", "bandjes", "strap", "polsband", "horlogeband", "armband",
        "afstandsbediening", "remote", "boekje", "boekjes", "handleiding", "manual", "brochure",
        "accessoire", "accessoires", "accessory", "accessories", "zubehör", "zubehor",
        "filter", "filters", "lensdop", "zonnekap",
        "waterblock", "waterblok", "backplate", "riser", "bracket", "koeler", "ventilator",
        "accu", "batterij", "battery", "acculader"
    };

    private static readonly string[] AccessorySkipSuffixes =
    {
        "hoes", "hoesje", "hoesjes", "kabel", "kabels", "oplader", "lader", "adapter",
        "beugel", "houder", "tasje", "tasche", "hülle", "hulle", "standaard", "controller",
        "controllers", "laadstation", "ladestation", "protector", "bandje", "boekje"
    };

    public static bool IsAccessorySkipWord(string rawWord)
    {
        string w = (rawWord ?? "").Trim().ToLowerInvariant();
        if (w == "")
        {
            return false;
        }

        if (ExactAccessorySkipWords.Contains(w))
        {
            return true;
        }

        if (w.Contains(' '))
        {
            return false;
        }

        // Reject compound words containing fault/box indicators
        if (w.Contains("defect", StringComparison.Ordinal) || w.Contains("kapot", StringComparison.Ordinal) ||
            w.Contains("barst", StringComparison.Ordinal) || w.Contains("schade", StringComparison.Ordinal) ||
            w.Contains("doos", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (string suffix in AccessorySkipSuffixes)
        {
            if (w.Length > suffix.Length + 1 && w.EndsWith(suffix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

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

    // Checks user/global skip words against title & description:
    // - Accessory skip words (hoes, hoesje, kabel, controller, games, etc.) are checked ONLY in the title (never description)
    //   and are exempted when part of a main-product bundle (after met/mit/incl./inkl./inklusive/with/+/&/en/und, even past commas).
    // - Fault/damage/wrong-item skip words (barst, defect, laptop, lege doos, icloud, etc.) are checked in both title & description.
    public static string FindSkipWord(string title, string description, string[] skipWords, string searchQuery = "")
    {
        if (skipWords.Length == 0)
        {
            return "";
        }

        string lowerTitle = (title ?? "").ToLowerInvariant();
        List<string>? nonAccessoryWords = null;

        foreach (string rawWord in skipWords)
        {
            string word = rawWord.Trim().ToLowerInvariant();
            if (word == "")
            {
                continue;
            }

            if (IsAccessorySkipWord(word))
            {
                if (lowerTitle != "" && HasUnbundledTitleWord(lowerTitle, word, searchQuery))
                {
                    return word;
                }
            }
            else
            {
                nonAccessoryWords ??= new List<string>();
                nonAccessoryWords.Add(word);
            }
        }

        if (nonAccessoryWords != null && nonAccessoryWords.Count > 0)
        {
            string combined = string.IsNullOrWhiteSpace(description) ? (title ?? "") : $"{title}. {description}";
            return FindBadFault(combined, nonAccessoryWords.ToArray());
        }

        return "";
    }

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
                        bool isNegatedEcc = word == "ecc" && NonEccOrOnDieBeforeRegex.IsMatch(before);
                        if (!NegationBeforeWord.IsMatch(before) && !isNegatedEcc)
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

    public enum ProductCategoryType
    {
        Generic,
        Car,
        AirPods,
        MacBook,
        WindowsLaptop,
        Phone,
        Tablet,
        Controller,
        Game,
        Console,
        Ssd,
        Gpu,
        Monitor,
        Cpu,
        Motherboard,
        Ram,
        GamingPc,
        MiniPc,
        AudioSpeaker,
        PowerTool
    }

    private static readonly string[] ControllerMarkerWords =
    {
        "controller", "controllers", "dualsense", "dualshock", "joycon", "joy-con",
        "gamepad", "elite series", "scuf", "pro controller", "victrix"
    };

    private static readonly string[] GameMarkerWords =
    {
        "game", "games", "spel", "spellen", "spiel", "spiele", "cartridge",
        "fifa", "ea fc", "fc 24", "fc 25", "fc 26", "zelda", "mario", "pokemon", "pokémon",
        "call of duty", "elden ring", "spider-man", "spiderman", "god of war",
        "gran turismo", "cyberpunk", "astro bot", "hogwarts legacy", "super smash",
        "splatoon", "animal crossing", "metroid", "ghost of tsushima", "the last of us",
        "horizon forbidden", "ratchet", "returnal", "resident evil", "assassin's creed"
    };

    private static readonly string[] ConsoleHardwareWords =
    {
        "console", "disc edition", "digital edition", "slim", "oled", "lite",
        "825gb", "1tb", "2tb", "500gb", "cfi-", "bundel", "bundle", "systeem"
    };

    private static readonly Regex MotherboardChipsetRegex = new Regex(
        @"\b(?:b450m?|b550m?|b650[emi]?|b840m?|b850[emi]?|x570s?|x670e?|x870e?|z690[emi]?|z790[emi]?|z890[emi]?|b660m?|b760m?|b860[emi]?|a620m?|h610m?|h810m?)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static ProductCategoryType ClassifyProductType(Listing ad, SearchRule? rule = null)
    {
        string qLower = (rule?.Query ?? "").ToLowerInvariant();
        string tLower = (ad.Title ?? "").ToLowerInvariant();
        string text = (tLower + " " + qLower).Trim();

        // 1. Cars
        if (rule?.IsCarRule == true || ad.CategoryId == 91)
        {
            return ProductCategoryType.Car;
        }

        // 2. AirPods / wireless earbuds
        if (text.Contains("airpods", StringComparison.Ordinal) ||
            text.Contains("galaxy buds", StringComparison.Ordinal) ||
            text.Contains("sony wf-", StringComparison.Ordinal))
        {
            return ProductCategoryType.AirPods;
        }

        // 3. Standalone controllers / Joy-Con (must check BEFORE Console so controllers never inherit console scam/checklist flags)
        bool queryWantsController = ControllerMarkerWords.Any(m => m.Contains(' ')
            ? qLower.Contains(m, StringComparison.Ordinal)
            : HasWholeWord(qLower, m));
        bool mentionsConsole = HasWholeWord(text, "ps5") || HasWholeWord(text, "ps4") || text.Contains("playstation", StringComparison.Ordinal) ||
                               HasWholeWord(text, "xbox") || HasWholeWord(text, "switch") || text.Contains("steam deck", StringComparison.Ordinal) ||
                               text.Contains("rog ally", StringComparison.Ordinal) || text.Contains("legion go", StringComparison.Ordinal);

        if (queryWantsController)
        {
            return ProductCategoryType.Controller;
        }

        if (tLower != "")
        {
            foreach (string ctrl in ControllerMarkerWords)
            {
                int idx = FindWordIndex(tLower, ctrl, strictBoundary: !ctrl.Contains(' '));
                if (idx >= 0 && (!mentionsConsole || !IsBundledInTitle(tLower, idx, qLower)))
                {
                    return ProductCategoryType.Controller;
                }
            }
        }

        // 4. Standalone games (must check BEFORE Console so games never inherit console scam/checklist flags)
        bool queryWantsGame = GameMarkerWords.Any(m => m.Contains(' ')
            ? qLower.Contains(m, StringComparison.Ordinal)
            : HasWholeWord(qLower, m));
        if (queryWantsGame && !ConsoleHardwareWords.Any(h => qLower.Contains(h, StringComparison.Ordinal)))
        {
            return ProductCategoryType.Game;
        }

        if (tLower != "")
        {
            bool titleHasConsoleHardware = ConsoleHardwareWords.Any(h => tLower.Contains(h, StringComparison.Ordinal));
            foreach (string gm in GameMarkerWords)
            {
                int idx = FindWordIndex(tLower, gm, strictBoundary: !gm.Contains(' '));
                if (idx >= 0)
                {
                    bool bundled = IsBundledInTitle(tLower, idx, qLower);
                    if (!bundled && (!mentionsConsole || !titleHasConsoleHardware))
                    {
                        return ProductCategoryType.Game;
                    }
                }
            }
        }

        // 5. MacBook (BEFORE WindowsLaptop & SSD so "MacBook Pro 512GB SSD" gets MacBook checks)
        if (text.Contains("macbook", StringComparison.Ordinal) || rule?.SubCategory == 325)
        {
            return ProductCategoryType.MacBook;
        }

        // 6. Tablet / iPad (BEFORE Phone & WindowsLaptop so "iPad Pro" gets tablet-specific checks)
        if (HasWholeWord(text, "ipad") || text.Contains("galaxy tab", StringComparison.Ordinal) ||
            HasWholeWord(text, "tablet") || text.Contains("surface pro", StringComparison.Ordinal) ||
            text.Contains("surface go", StringComparison.Ordinal) || rule?.SubCategory == 326)
        {
            return ProductCategoryType.Tablet;
        }

        // 7. Windows Laptop / Chromebook
        if (HasWholeWord(text, "laptop") || HasWholeWord(text, "notebook") ||
            text.Contains("thinkpad", StringComparison.Ordinal) || text.Contains("elitebook", StringComparison.Ordinal) ||
            text.Contains("probook", StringComparison.Ordinal) || text.Contains("latitude", StringComparison.Ordinal) ||
            text.Contains("zenbook", StringComparison.Ordinal) || text.Contains("ideapad", StringComparison.Ordinal) ||
            text.Contains("legion", StringComparison.Ordinal) || text.Contains("zephyrus", StringComparison.Ordinal) ||
            text.Contains("chromebook", StringComparison.Ordinal) || HasWholeWord(text, "surface") ||
            rule?.SubCategory == 339 || ad.CategoryId == 339)
        {
            return ProductCategoryType.WindowsLaptop;
        }

        // 8. Phone
        if (text.Contains("iphone", StringComparison.Ordinal) || text.Contains("galaxy s", StringComparison.Ordinal) ||
            text.Contains("galaxy a", StringComparison.Ordinal) || text.Contains("galaxy z", StringComparison.Ordinal) ||
            HasWholeWord(text, "pixel") || text.Contains("oneplus", StringComparison.Ordinal) ||
            text.Contains("xiaomi", StringComparison.Ordinal) || rule?.Category == "820" || ad.CategoryId == 820)
        {
            return ProductCategoryType.Phone;
        }

        // 9. Console
        if (mentionsConsole || rule?.Category == "356" || ad.CategoryId == 356)
        {
            return ProductCategoryType.Console;
        }

        // 10. Mini PC
        if (text.Contains("mini pc", StringComparison.Ordinal) || text.Contains("minipc", StringComparison.Ordinal) ||
            text.Contains("optiplex", StringComparison.Ordinal) || text.Contains("elitedesk", StringComparison.Ordinal) ||
            text.Contains("prodesk", StringComparison.Ordinal) || HasWholeWord(text, "tiny") ||
            HasWholeWord(text, "micro") || HasWholeWord(text, "nuc") || text.Contains("mac mini", StringComparison.Ordinal) ||
            text.Contains("m720q", StringComparison.Ordinal) || text.Contains("m920q", StringComparison.Ordinal) ||
            text.Contains("m710q", StringComparison.Ordinal))
        {
            return ProductCategoryType.MiniPc;
        }

        // 11. Whole Gaming PC / Desktop
        bool isWholePc = (qLower != "" && IsWholeComputerQuery(qLower) && !qLower.Contains("laptop", StringComparison.Ordinal) && !qLower.Contains("macbook", StringComparison.Ordinal)) ||
                         HasWholeWord(text, "gamepc") || text.Contains("game pc", StringComparison.Ordinal) ||
                         text.Contains("gaming pc", StringComparison.Ordinal) || HasWholeWord(text, "desktop") ||
                         rule?.SubCategory == 328 || ad.CategoryId == 328;
        if (isWholePc)
        {
            return ProductCategoryType.GamingPc;
        }

        // 12. Standalone NVMe / SSD / MicroSD
        if (HasWholeWord(text, "nvme") || HasWholeWord(text, "ssd") || text.Contains("microsd", StringComparison.Ordinal) ||
            text.Contains("sd kaart", StringComparison.Ordinal) || text.Contains("sd-kaart", StringComparison.Ordinal) ||
            text.Contains("980 pro", StringComparison.Ordinal) || text.Contains("990 pro", StringComparison.Ordinal) ||
            text.Contains("sn850", StringComparison.Ordinal) || text.Contains("kc3000", StringComparison.Ordinal))
        {
            return ProductCategoryType.Ssd;
        }

        // 13. GPU / Graphics Card
        if (HasWholeWord(text, "rtx") || HasWholeWord(text, "gtx") || text.Contains("rx 5", StringComparison.Ordinal) ||
            text.Contains("rx 6", StringComparison.Ordinal) || text.Contains("rx 7", StringComparison.Ordinal) ||
            text.Contains("rx 9", StringComparison.Ordinal) || HasWholeWord(text, "radeon") ||
            HasWholeWord(text, "geforce") || HasWholeWord(text, "videokaart") || HasWholeWord(text, "gpu") ||
            text.Contains("arc a7", StringComparison.Ordinal) || text.Contains("arc b5", StringComparison.Ordinal) ||
            rule?.SubCategory == 353 || ad.CategoryId == 353)
        {
            return ProductCategoryType.Gpu;
        }

        // 14. Monitor / TV
        if (HasWholeWord(text, "monitor") || text.Contains("odyssey", StringComparison.Ordinal) ||
            text.Contains("ultragear", StringComparison.Ordinal) || text.Contains("ultrawide", StringComparison.Ordinal) ||
            HasWholeWord(text, "oled") || HasWholeWord(text, "tv") ||
            rule?.SubCategory == 336 || ad.CategoryId == 336)
        {
            return ProductCategoryType.Monitor;
        }

        // 15. Motherboard (before CPU so "AM5 moederbord" classifies as Motherboard)
        if (HasWholeWord(text, "moederbord") || HasWholeWord(text, "motherboard") ||
            HasWholeWord(text, "mainboard") || MotherboardChipsetRegex.IsMatch(text) ||
            rule?.SubCategory == 335 || ad.CategoryId == 335)
        {
            return ProductCategoryType.Motherboard;
        }

        // 16. CPU
        if (HasWholeWord(text, "ryzen") || text.Contains("core i", StringComparison.Ordinal) ||
            text.Contains("core ultra", StringComparison.Ordinal) || HasWholeWord(text, "processor") ||
            HasWholeWord(text, "cpu") || rule?.SubCategory == 343 || ad.CategoryId == 343)
        {
            return ProductCategoryType.Cpu;
        }

        // 17. RAM
        if (HasWholeWord(text, "ddr4") || HasWholeWord(text, "ddr5") || HasWholeWord(text, "ddr3") ||
            HasWholeWord(text, "sodimm") || HasWholeWord(text, "werkgeheugen") || HasWholeWord(text, "ram") ||
            rule?.SubCategory is 344 or 331 || ad.CategoryId is 344 or 331)
        {
            return ProductCategoryType.Ram;
        }

        // 18. Audio / Speaker
        if (text.Contains("sonos", StringComparison.Ordinal) || text.Contains("bose", StringComparison.Ordinal) ||
            text.Contains("jbl", StringComparison.Ordinal) || text.Contains("homepod", StringComparison.Ordinal) ||
            text.Contains("soundbar", StringComparison.Ordinal) || HasWholeWord(text, "speaker"))
        {
            return ProductCategoryType.AudioSpeaker;
        }

        // 19. Power Tools
        if (text.Contains("makita", StringComparison.Ordinal) || text.Contains("dewalt", StringComparison.Ordinal) ||
            text.Contains("milwaukee", StringComparison.Ordinal) || text.Contains("bosch", StringComparison.Ordinal) ||
            text.Contains("festool", StringComparison.Ordinal) || text.Contains("boormachine", StringComparison.Ordinal) ||
            text.Contains("slijptol", StringComparison.Ordinal))
        {
            return ProductCategoryType.PowerTool;
        }

        return ProductCategoryType.Generic;
    }

    public static bool IsScamHeavyCategory(Listing ad, SearchRule? rule = null)
    {
        // Standalone controllers & games are their own product type — never apply the console scam flag to them.
        ProductCategoryType ptype = ClassifyProductType(ad, rule);
        if (ptype is ProductCategoryType.Controller or ProductCategoryType.Game)
        {
            return false;
        }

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

    public const double FarPickupMinSavingEuros = 80.0;
    public const double FarPickupMinPriceForDealBadge = 100.0;

    // For Windows laptops & Chromebooks, "% under" and Great/Super Deal badges require a known
    // variant bucket with at least 8 matching live listings. Non-laptops return true here.
    public static bool HasReliableLaptopTypical(Listing ad, SearchRule? rule = null)
    {
        if (ClassifyProductType(ad, rule) != ProductCategoryType.WindowsLaptop)
        {
            return true;
        }

        if (ad.CatalogNormalPrice > 0 && !ad.CatalogIsFallback &&
            ad.CatalogSampleCount >= ListingHistory.MinListingsForLaptopTypical)
        {
            return true;
        }

        return ad.TypicalCount >= ListingHistory.MinListingsForLaptopTypical &&
               !string.IsNullOrWhiteSpace(ad.TypicalVariantLabel) &&
               !ad.TypicalVariantLabel.Contains('?');
    }

    // Effective asking price for deal/saving math: counts fixed prices and MIN_BID prices
    // (including HighestBid / MentionedPrice fallback when a MIN_BID listing has priceCents=0).
    public static double GetEffectiveAskingPrice(Listing ad)
    {
        if (ad.Price > 0)
        {
            return ad.Price;
        }

        if (ad.PriceType.Equals("MIN_BID", StringComparison.OrdinalIgnoreCase))
        {
            if (ad.HighestBid > 0)
            {
                return ad.HighestBid;
            }
            if (ad.MentionedPrice > 0)
            {
                return ad.MentionedPrice;
            }
        }

        return 0;
    }

    // Far pickup-only rescue: when a pickup-only ad exceeds the effective distance limit (default 25 km or maxkm=N),
    // still send it (silently, with no urgent flag) if the estimated saving is >= €80 OR the asking price is >= €100
    // and the deal check grades it as Great/Super Deal (or Steal/Bargain). Low-value ads stay blocked by maxkm.
    public static bool ShouldAllowFarPickupOnly(Listing ad, SearchRule? rule, string alertBadge, out string notice) =>
        ShouldAllowFarPickupOnly(ad, rule, alertBadge, out notice, out _, out _);

    public static bool ShouldAllowFarPickupOnly(
        Listing ad,
        SearchRule? rule,
        string alertBadge,
        out string notice,
        out double computedTypical,
        out double computedSaving)
    {
        notice = "";
        double askingPrice = GetEffectiveAskingPrice(ad);
        bool reliableLaptop = HasReliableLaptopTypical(ad, rule);
        computedTypical = reliableLaptop
            ? (ad.CatalogNormalPrice > 0
                ? ad.CatalogNormalPrice
                : (ad.TypicalPrice > 0 && ad.TypicalCount >= 5 ? ad.TypicalPrice : 0))
            : 0;
        computedSaving = computedTypical > 0 && askingPrice > 0
            ? Math.Round(computedTypical - askingPrice, 2)
            : 0;

        if (ad.DistanceKm < 0 || askingPrice <= 0 || ad.IsAuction || ad.UsedFallbackParse ||
            ad.IsStockPhoto || ad.CrossSellerRepost || IsRiskyNewAccount(ad))
        {
            return false;
        }

        // Reject explicit scam warnings (WhatsApp/Tikkie etc.), but do NOT block solely because
        // asking price is <50% of normal in a scam-heavy category (big-saving pickup-only ads like
        // a €120 RTX 3070 are the exact steals this rescue targets; any ⚠️ CHECK SELLER badge stays intact).
        string scamSigns = !string.IsNullOrEmpty(ad.ScamWarning) ? ad.ScamWarning : FindScamSigns(ad);
        if (scamSigns != "")
        {
            return false;
        }

        if (!reliableLaptop)
        {
            return false;
        }

        double pctUnder = computedTypical > 0 && askingPrice > 0
            ? (computedTypical - askingPrice) / computedTypical * 100.0
            : 0;

        bool isGreatOrSuperDeal =
            ad.DealGrade is DealGrade.Steal or DealGrade.Bargain ||
            string.Equals(alertBadge, "SUPER DEAL", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(alertBadge, "STEAL", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(alertBadge, "BARGAIN", StringComparison.OrdinalIgnoreCase) ||
            IsSuperDeal(ad, rule) ||
            (computedTypical > 0 && !ad.LikelyBusiness && ad.SellerType != "TRADER" &&
             (ad.CatalogNormalPrice > 0 || ad.TypicalCount >= 8) &&
             Math.Round(pctUnder) >= 30);

        if (computedSaving >= FarPickupMinSavingEuros ||
            (askingPrice >= FarPickupMinPriceForDealBadge && isGreatOrSuperDeal))
        {
            notice = $"📦 Alleen ophalen ({ad.DistanceKm} km) – vraag om verzending";
            return true;
        }

        return false;
    }

    // Tag shown on safety-sweep alerts whose original posting is over 6 hours old so late arrival is self-explanatory.
    public static string FormatSafetyOldPostNotice(Listing ad, DateTime? utcNowOverride = null)
    {
        if (!string.Equals(ad.FoundVia, "safety", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        TimeSpan age;
        if (ad.PostedAtUtc != DateTime.MinValue)
        {
            age = utcNow - ad.PostedAtUtc;
        }
        else if (ad.PostedAt != DateTime.MinValue)
        {
            age = utcNow.ToLocalTime() - ad.PostedAt;
        }
        else
        {
            return "";
        }

        if (age <= TimeSpan.FromHours(6))
        {
            return "";
        }

        if (age.TotalHours < 24)
        {
            int hours = Math.Max(6, (int)Math.Round(age.TotalHours));
            return $"🔁 ouder bericht ({hours} uur)";
        }

        int days = Math.Max(1, (int)Math.Round(age.TotalDays));
        return days == 1
            ? "🔁 ouder bericht (1 dag)"
            : $"🔁 ouder bericht ({days} dagen)";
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

        if (!HasReliableLaptopTypical(ad, rule))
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

    private static readonly Regex NonPriceSkipReasonRegex = new Regex(
        @"\b(?:scam|oplicht|fraud|fake|namaak|replica|counterfeit|phish|whatsapp|tikkie|stolen|gestolen|" +
        @"wrong\s+(?:item|product|model)|verkeerd|not\s+a\s+|geen\s+(?:console|laptop|gpu|macbook|ps5|iphone|ipad)|" +
        @"accessory|accessoire|cable|kabel|case|hoes|cover|charger|oplader|adapter|controller\s+only|alleen\s+controller|" +
        @"empty\s+box|box\s+only|lege\s+doos|alleen\s+doos|manual|boekje|ovp\s+ohne|" +
        @"broken|defect|kapot|damaged|beschadigd|crack|barst|water|waterschade|dead|parts\s+only|for\s+parts|onderdelen|not\s+working|werkt\s+niet|smashed|shattered|burn[\s-]?in|inbrand|" +
        @"icloud|mdm|activation\s+lock|bios\s+lock|bitlocker|frp|banned|blacklist|locked|vergrendeld|" +
        @"wanted|gezocht|reparatie\s+dienst|repair\s+service|mismatch|different\s+product|anders\s+dan|" +
        @"unfixable|onrepareerbaar|too\s+old|te\s+oud|ancient|obsolete|pentium|celeron|atom|core\s*2)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex EighthGenIntentRegex = new Regex(
        @"\b(?:8(?:th|e|de)|9(?:th|e|de)|1[0-5](?:th|e|de))\s*gen(?:eratie|eration|\+)?\b|\bmin(?:imaal|imum)?\s*(?:8|9|1[0-5])(?:th|e|de)?\s*gen\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Matches explicit Intel Core 1st-7th gen laptop/desktop SKUs (e.g. i5-6200U, i7-7500U, i5-4570)
    // and explicit "6th gen" / "7e generatie" text.
    private static readonly Regex PreEighthGenCoreRegex = new Regex(
        @"\b(?:core\s*)?i[357][\s\-]?(?!(?:30[5-9]0|40[6-9]0|50[6-9]0)\b)(?:(?:2[1-9]\d{2}|[3-7]\d{3})(?:k[fs]?|f|t|s|u|y|m[q]?|h[qk]?|qm|eq|p|r|c|b|x[e]?|g\d)?|[56789]\d{2}(?:k|s|u|m|q|x)?)\b(?!\s*(?:gb|tb|mb|w|watt|euro|eur|€)\b)|" +
        @"\b(?:[1-7])(?:st|nd|rd|th|de|e)\s*gen(?:eratie|eration)?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool RuleRequiresEighthGenOrNewer(SearchRule? rule)
    {
        if (rule == null)
        {
            return false;
        }

        string text = $"{rule.Intent} {rule.Query}";
        return !string.IsNullOrWhiteSpace(text) && EighthGenIntentRegex.IsMatch(text);
    }

    private static readonly Regex PriceSkipReasonRegex = new Regex(
        @"(?:€|\b(?:price|priced|overpriced|expensive|duur|te\s+duur|margin|marge|profit|winst|resale|doorverkoop|" +
        @"market|markt|worth|waard|value|waarde|max\s*buy|max\s*€|budget|asking|vraagprijs|retail|nieuwprijs|typical|normaal|no\s+room|thin\s+margin|break[\s-]?even|loss|verlies)\b)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Code-level guardrails applied AFTER AI grading (both synchronous & background urgent AI):
    // 1. eBay auctions NEVER get BUY (opening bid != final price).
    // 2. Stock/catalog photos NEVER get BUY (condition unseen).
    // 3. When the price is at or below the user's line max, NEVER reject (SKIP) on price alone:
    //    cap over-maxBuy BUY -> MAYBE, and lift price-only AI SKIP -> MAYBE.
    // 4. When over the line max (e.g. bonus-boosted) or uncapped, over-maxBuy BUY/MAYBE can downgrade to SKIP.
    public static void ApplyVerdictGuards(Listing ad, SearchRule rule, double effectiveMaxPrice = 0)
    {
        if (string.IsNullOrEmpty(ad.AiVerdict))
        {
            return;
        }

        double lineMax = effectiveMaxPrice > 0 ? effectiveMaxPrice : rule.MaxPrice;
        bool underLineMax = ad.Price > 0 && lineMax > 0 && ad.Price <= lineMax;

        // AI must never reject purely on price when asking price is already within the line's configured max.
        if (underLineMax && ad.AiVerdict.Equals("SKIP", StringComparison.OrdinalIgnoreCase))
        {
            string reason = ad.AiReason ?? "";
            bool hasNonPriceRedFlag = NonPriceSkipReasonRegex.IsMatch(reason);
            if (!hasNonPriceRedFlag && (string.IsNullOrWhiteSpace(reason) || PriceSkipReasonRegex.IsMatch(reason)))
            {
                ad.AiVerdict = "MAYBE";
                AppendReasonNote(ad, "under line max");
            }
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

        // Known CPU class (Celeron/Pentium/Atom or pre-8th-gen Core) NEVER meets an "8th gen or newer" intent,
        // regardless of release year or keyboard-era photo hint.
        if (RuleRequiresEighthGenOrNewer(rule) &&
            ClassifyProductType(ad, rule) == ProductCategoryType.WindowsLaptop)
        {
            if (VariantClassifier.HasLowEndLaptopCpu(ad.Title, ad.Description))
            {
                if (ad.AiVerdict.Equals("BUY", StringComparison.OrdinalIgnoreCase) ||
                    ad.AiVerdict.Equals("MAYBE", StringComparison.OrdinalIgnoreCase))
                {
                    ad.AiVerdict = "SKIP";
                }
                AppendReasonNote(ad, "Celeron/Pentium/Atom does not meet 8th gen+ requirement");
            }
            else if (ad.AiVerdict.Equals("BUY", StringComparison.OrdinalIgnoreCase))
            {
                string combinedCpu = $"{ad.Title} {ad.Description}";
                if (PreEighthGenCoreRegex.IsMatch(combinedCpu))
                {
                    ad.AiVerdict = "SKIP";
                    AppendReasonNote(ad, "pre-8th-gen Intel Core CPU");
                }
            }
        }

        if (!ad.IsAuction && ad.ComputedMaxBuy > 0 && ad.Price > 0 && ad.TypicalCount >= 5)
        {
            if (ad.AiVerdict.Equals("BUY", StringComparison.OrdinalIgnoreCase) && ad.Price > ad.ComputedMaxBuy * 1.05)
            {
                if (!underLineMax && (ad.Price > ad.ComputedMaxBuy * 1.25 || (ad.EstimatedProfit.HasValue && ad.EstimatedProfit.Value < 0)))
                {
                    ad.AiVerdict = "SKIP";
                }
                else
                {
                    ad.AiVerdict = "MAYBE";
                }
                AppendReasonNote(ad, $"over maxBuy {Listing.FormatEuro(ad.ComputedMaxBuy)}");
            }
            else if (!underLineMax &&
                     ad.AiVerdict.Equals("MAYBE", StringComparison.OrdinalIgnoreCase) &&
                     ad.EstimatedProfit.HasValue && ad.EstimatedProfit.Value <= -15 &&
                     ad.Price > ad.ComputedMaxBuy * 1.30)
            {
                ad.AiVerdict = "SKIP";
                AppendReasonNote(ad, $"est. profit {FlipTracker.FormatSignedEuro(ad.EstimatedProfit.Value)}");
            }
        }
    }

    // Skip non-urgent alerts when estimated profit is negative (< €0) and AI verdict is MAYBE or worse.
    // Unknown profit (null), break-even/positive (>= €0), BUY verdicts, missing AI verdict, urgent lines, and PRICE ERROR are kept.
    public static bool ShouldSkipNegativeProfitByAi(Listing ad, SearchRule rule, string forcedAlert = "")
    {
        if (rule.Urgent || string.Equals(forcedAlert, "PRICE ERROR", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!ad.EstimatedProfit.HasValue || ad.EstimatedProfit.Value >= 0)
        {
            return false;
        }

        string verdict = (ad.AiVerdict ?? "").Trim().ToUpperInvariant();
        return verdict is "MAYBE" or "SKIP";
    }

    private static void AppendReasonNote(Listing ad, string note)
    {
        if (string.IsNullOrWhiteSpace(note)) return;
        if (ad.AiReason.Contains(note, StringComparison.OrdinalIgnoreCase)) return;
        ad.AiReason = string.IsNullOrWhiteSpace(ad.AiReason) ? note : $"{ad.AiReason} ({note})";
    }

    // Concise product-specific red-flag checklist shown on alerts so key scam/defect checks aren't forgotten.
    public static string GetRedFlagChecklist(Listing ad, SearchRule rule, bool dutch)
    {
        return ClassifyProductType(ad, rule) switch
        {
            ProductCategoryType.Car => dutch
                ? "Check RDW/NAP/APK, koude start, distributieriem/ketting & olie/koelvloeistof"
                : "Verify RDW/NAP/APK, cold-start sound, timing belt/chain & oil/coolant",

            ProductCategoryType.AirPods => dutch
                ? "Check serienummer (checkcoverage.apple.com), scharnier/lettertype & ANC (veel namaak)"
                : "Check serial on checkcoverage.apple.com, hinge/font & ANC (high fake risk)",

            ProductCategoryType.MacBook => dutch
                ? "Check accucycli/conditie, toetsenbord/trackpad, iCloud/MDM-lock & schermcoating"
                : "Check battery cycles/health, keyboard/trackpad, iCloud/MDM lock & screen coating",

            ProductCategoryType.WindowsLaptop => dutch
                ? "Check accu %, toetsenbord/scharnieren, BIOS/BitLocker/MDM-lock & originele lader"
                : "Check battery %, keyboard/hinges, BIOS/BitLocker/MDM lock & original charger",

            ProductCategoryType.Phone => dutch
                ? "Check IMEI/iCloud/FRP-lock, accu %, FaceID/TouchID & origineel scherm"
                : "Check IMEI/iCloud/FRP lock, battery %, FaceID/TouchID & genuine screen",

            ProductCategoryType.Tablet => dutch
                ? "Check iCloud/FRP-lock, accu %, touch/Pencil-respons & recht frame"
                : "Check iCloud/FRP lock, battery %, touch/Pencil response & straight frame",

            ProductCategoryType.Controller => dutch
                ? "Test stickdrift (gamepad-tester.com), triggers/knoppen, USB-C poort & trilmotor"
                : "Test stick drift (gamepad-tester.com), triggers/bumpers, USB-C port & rumble",

            ProductCategoryType.Game => dutch
                ? "Check disc-krassen / cartridge-pinnen, regio/taal (PEGI/PAL), doosje & DLC-codes"
                : "Check disc scratches / cartridge pins, region/language (PEGI/PAL), case & DLC codes",

            ProductCategoryType.Console => dutch
                ? "Check HDMI-poort, disc-drive/SD-slot, account-ban & fan-geluid"
                : "Check HDMI port pins, disc drive/SD slot, online ban status & fan noise",

            ProductCategoryType.Ssd => dutch
                ? "Test echte capaciteit met f3/H2testw & check SMART-status (CrystalDiskInfo)"
                : "Test real capacity with f3/H2testw & check SMART health (CrystalDiskInfo)",

            ProductCategoryType.Gpu => dutch
                ? "Check artifacts onder load (FurMark/3DMark), fan-lagers, PCIe-pinnen & schroefzegel"
                : "Check artifacting under load (FurMark/3DMark), fan bearings, PCIe pins & seal",

            ProductCategoryType.Monitor => dutch
                ? "Check paneel op barstjes/dode pixels, backlight bleed, inbranden (OLED) & voeding"
                : "Inspect panel for hairlines/dead pixels, backlight bleed, burn-in (OLED) & power brick",

            ProductCategoryType.Cpu => dutch
                ? "Check pinnen/pads (AM4 kromme pinnen), POST-bewijs, exact modelnummer & doos/factuur"
                : "Inspect CPU pins/pads (AM4 bent pins), POST proof, exact marking & box/receipt",

            ProductCategoryType.Motherboard => dutch
                ? "Check kromme socket-pinnen (LGA), alle RAM-slots, I/O-shield/WiFi-antennes & BIOS POST"
                : "Check bent socket pins (LGA), all RAM slots, I/O shield/WiFi antennas & BIOS POST",

            ProductCategoryType.Ram => dutch
                ? "Check matchende kit (DDR4 vs DDR5), XMP/EXPO-profiel & MemTest86-bewijs"
                : "Verify matching kit (DDR4 vs DDR5), XMP/EXPO profile & MemTest86 proof",

            ProductCategoryType.GamingPc => dutch
                ? "Check exacte GPU/CPU in Taakbeheer, stress-test temps, voeding-merk & fan-geluid"
                : "Verify exact GPU/CPU in Task Manager, stress-test temps, PSU brand & fan noise",

            ProductCategoryType.MiniPc => dutch
                ? "Check BIOS/Computrace-lock, originele voedingsadapter, RAM/SSD aanwezig & fan-geluid"
                : "Check BIOS/Computrace lock, original power adapter, RAM/SSD present & fan noise",

            ProductCategoryType.AudioSpeaker => dutch
                ? "Check S2-app compatibiliteit, factory reset/account-ontkoppeling, WiFi & speaker-kraak"
                : "Check S2 app support, factory reset/account unbind, WiFi pairing & speaker rattle",

            ProductCategoryType.PowerTool => dutch
                ? "Check boorkop-speling, originele accu/celconditie, koolborstels/motorgeur & lader"
                : "Check chuck wobble, genuine battery cell health, motor brushes/smell & charger",

            _ => ""
        };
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

    private static readonly Regex BundleWordRegex = new Regex(
        @"(?:\b(?:met|incl\.?|inclusief|inc\.?|with|mit|inkl\.?|inklusive|plus|en|und)\b|\+|&)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ModelPlusBeforeRegex = new Regex(
        @"\b(?:iphone|galaxy|s\d+|ipad|note|pixel|oneplus|xiaomi|evo|p5|pro|tab|watch)\s*(?:\d+[a-z]?|[a-z]+)?\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ForTargetAfterRegex = new Regex(
        @"\b(?:voor|for|für|fur)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex StandaloneQualifierRegex = new Regex(
        @"\b(?:alleen|enkel|los|losse|only|nur)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AdjectiveEnGuardRegex = new Regex(
        @"\ben\s+[a-z]+\s+$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly char[] HardTitleSentenceSeparators = { '!', '?', '\n', '\r', ';' };

    private static int FindWordIndex(string lowerText, string word, bool strictBoundary)
    {
        int index = lowerText.IndexOf(word, StringComparison.Ordinal);
        while (index >= 0)
        {
            if (!strictBoundary)
            {
                return index;
            }
            int end = index + word.Length;
            bool startOk = index == 0 || !char.IsLetterOrDigit(lowerText[index - 1]);
            bool endOk = end == lowerText.Length || !char.IsLetterOrDigit(lowerText[end]);
            if (startOk && endOk)
            {
                return index;
            }
            index = lowerText.IndexOf(word, index + 1, StringComparison.Ordinal);
        }
        return -1;
    }

    // Checks whether at least one core token (or built-in alias) of searchQuery appears in the title prefix.
    private static bool MainProductPresentIn(string lowerPrefix, string searchQuery)
    {
        if (string.IsNullOrWhiteSpace(lowerPrefix) || string.IsNullOrWhiteSpace(searchQuery))
        {
            return false;
        }

        CachedQueryTokens q = GetCachedQuery(searchQuery);
        if (q.CoreWords.Length == 0)
        {
            return false;
        }

        string[] prefixWords = lowerPrefix.Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries);
        if (prefixWords.Length == 0)
        {
            return false;
        }
        string squashedPrefix = string.Concat(prefixWords);

        for (int i = 0; i < q.CoreWords.Length; i++)
        {
            string word = q.CoreWords[i];
            foreach (string pw in prefixWords)
            {
                if (pw.StartsWith(word, StringComparison.Ordinal) ||
                    (HasAnyDigit(pw) && pw.Contains(word, StringComparison.Ordinal)))
                {
                    return true;
                }
            }

            if ((word.Length >= 5 || q.CoreWordsHasDigit[i]) && squashedPrefix.Contains(word, StringComparison.Ordinal))
            {
                return true;
            }

            foreach (string alias in q.CoreBuiltInSquashedAliases[i])
            {
                if (alias.Length <= 3
                    ? prefixWords.Any(pw => pw.Equals(alias, StringComparison.Ordinal))
                    : squashedPrefix.Contains(alias, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // Determines whether an accessory/extra word at matchIndex inside lowerTitle is bundled with the main product
    // (after met/mit/incl./inkl./inklusive/with/+/&/en/und — including past commas — or negated with zonder/geen/ohne).
    public static bool IsBundledInTitle(string lowerTitle, int matchIndex, string searchQuery = "")
    {
        if (string.IsNullOrEmpty(lowerTitle) || matchIndex <= 0 || matchIndex >= lowerTitle.Length)
        {
            return false;
        }

        string beforeFull = lowerTitle.Substring(0, matchIndex);
        int hardSep = beforeFull.LastIndexOfAny(HardTitleSentenceSeparators);
        string before = hardSep >= 0 ? beforeFull.Substring(hardSep + 1) : beforeFull;

        // 1. Direct negation in the immediate clause ("zonder adapter", "geen kabel", "ohne Kabel")
        int lastComma = before.LastIndexOf(',');
        string immediateClauseBefore = lastComma >= 0 ? before.Substring(lastComma + 1) : before;
        if (NegationBeforeWord.IsMatch(immediateClauseBefore))
        {
            return true;
        }

        string afterWord = lowerTitle.Substring(matchIndex);
        bool forTargetAfter = ForTargetAfterRegex.IsMatch(afterWord);
        bool hasQuery = !string.IsNullOrWhiteSpace(searchQuery);

        // 2. Any genuine bundle word anywhere earlier in the same sentence (also past commas, no 24-char cap)
        foreach (Match bm in BundleWordRegex.Matches(before))
        {
            string tok = bm.Value.TrimEnd('.').ToLowerInvariant();
            string preToken = before.Substring(0, bm.Index);
            if (string.IsNullOrWhiteSpace(preToken))
            {
                continue;
            }

            // Reject model names ("iPhone 14 Plus hoesje", "970 Evo Plus") and brand ampersands ("B&O kabel")
            if (tok == "plus" && ModelPlusBeforeRegex.IsMatch(preToken))
            {
                continue;
            }

            if (tok == "&")
            {
                bool letterLeft = bm.Index > 0 && char.IsLetter(before[bm.Index - 1]);
                bool letterRight = bm.Index + 1 < before.Length && char.IsLetter(before[bm.Index + 1]);
                if (letterLeft && letterRight)
                {
                    continue;
                }
            }

            bool isExplicitBundleWord = tok is "met" or "incl" or "inclusief" or "inc" or "with" or "mit" or "inkl" or "inklusive" or "+";
            bool hasMainBefore = hasQuery && MainProductPresentIn(preToken, searchQuery);

            if (isExplicitBundleWord)
            {
                // If "voor/for/für <main product>" comes AFTER the accessory and main product wasn't before the bundle word
                // (e.g. "Tasche mit HDMI Kabel für PS5"), it's a standalone accessory bundle, not the main product.
                if (hasQuery && forTargetAfter && !hasMainBefore)
                {
                    continue;
                }
                return true;
            }

            // Conjunctions ("en", "und", "&", "plus"): require main product before the conjunction
            // (so "Stevige en mooie houder voor iPhone" and "Tasche und Kabel für PS5" still skip).
            if (hasQuery)
            {
                if (hasMainBefore)
                {
                    return true;
                }
                continue;
            }

            // Query-less fallback (e.g. VariantClassifier standalone check): disallow "voor/for/für" after or adjective conjunction
            if (!forTargetAfter && !AdjectiveEnGuardRegex.IsMatch(before))
            {
                return true;
            }
        }

        // 3. Comma-separated bundle extras after the main product ("PS5 Disc Edition 1TB, 2 controllers, HDMI kabel")
        if (hasQuery && !forTargetAfter && lastComma > 0)
        {
            int firstComma = before.IndexOf(',');
            string head = before.Substring(0, firstComma);
            int nextComma = afterWord.IndexOf(',');
            string currentSegment = immediateClauseBefore + (nextComma >= 0 ? afterWord.Substring(0, nextComma) : afterWord);
            if (MainProductPresentIn(head, searchQuery) && !StandaloneQualifierRegex.IsMatch(currentSegment))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasUnbundledTitleWord(string lowerTitle, string word, string searchQuery)
    {
        // "hoes" should also catch Dutch diminutives/compounds ("hoesje", "beschermhoes"), excluding "shoes"/"echoes".
        bool requireStrictBoundaries = word.Length <= 4 && !word.Contains(' ') && word != "hoes";
        int index = lowerTitle.IndexOf(word, StringComparison.Ordinal);
        while (index >= 0)
        {
            // Avoid matching English "shoes" / "echoes" on Dutch "hoes"
            if (word == "hoes" && index > 0 &&
                (lowerTitle[index - 1] == 's' || (index >= 2 && lowerTitle[index - 2] == 'e' && lowerTitle[index - 1] == 'c')))
            {
                index = lowerTitle.IndexOf(word, index + 1, StringComparison.Ordinal);
                continue;
            }

            int end = index + word.Length;
            bool startOk = index == 0 || !char.IsLetterOrDigit(lowerTitle[index - 1]);
            bool endOk = end == lowerTitle.Length || !char.IsLetterOrDigit(lowerTitle[end]);
            string after = end < lowerTitle.Length ? lowerTitle.Substring(end) : "";
            bool isPositiveSuffix = after.StartsWith("vrij", StringComparison.Ordinal) ||
                                    after.StartsWith("loos", StringComparison.Ordinal) ||
                                    after.StartsWith("loze", StringComparison.Ordinal);

            if ((!requireStrictBoundaries || (startOk && endOk)) && !isPositiveSuffix)
            {
                if (!IsBundledInTitle(lowerTitle, index, searchQuery))
                {
                    return true;
                }
            }

            index = lowerTitle.IndexOf(word, index + 1, StringComparison.Ordinal);
        }

        return false;
    }

    // Checks if a listing title is an accessory from the global skip list, unless the search query asks for it,
    // it is included as part of a bundle ("met oplader", "mit Controller, Kabel", "inkl. Hülle", "+ kabels"), or negated ("zonder adapter").
    // Checks ONLY the title (never description).
    public static string FindAccessoryWord(string title, string searchQuery)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return "";
        }

        string lower = title.ToLowerInvariant();
        string qLower = (searchQuery ?? "").ToLowerInvariant();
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

                if (!IsBundledInTitle(lower, index, searchQuery ?? ""))
                {
                    return w;
                }

                index = lower.IndexOf(w, index + 1, StringComparison.Ordinal);
            }
        }

        return "";
    }

    // Detects sold, deleted, expired, or unavailable listings on HTTP 200 detail pages (Marktplaats / 2dehands / eBay).
    private static readonly Regex DetailUnavailableJsonStatusRegex = new Regex(
        @"""(?:listingStatus|adStatus|itemStatus|status|state)""\s*:\s*""(SOLD|DELETED|REMOVED|EXPIRED|CLOSED|INACTIVE|UNAVAILABLE|WITHDRAWN|PAUSED|RESERVED_SOLD|NOT_FOUND)""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex DetailUnavailableBoolFlagRegex = new Regex(
        @"""(?:isSold|sold|isExpired|expired|isDeleted|deleted|isClosed|isRemoved)""\s*:\s*true|""(?:isAvailable|available)""\s*:\s*false",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex DetailUnavailableJsonLdRegex = new Regex(
        @"""availability""\s*:\s*""[^""]*(?:SoldOut|OutOfStock|Discontinued)""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex DetailUnavailableBannerRegex = new Regex(
        @"(?:deze\s+advertentie\s+is\s+(?:niet\s+meer\s+beschikbaar|verwijderd|verlopen|verkocht)|" +
        @"advertentie\s+is\s+(?:niet\s+meer\s+beschikbaar|verwijderd|verlopen)|" +
        @"dit\s+(?:artikel|zoekertje)\s+is\s+(?:niet\s+meer\s+beschikbaar|verwijderd|verkocht)|" +
        @"helaas,\s+deze\s+advertentie|" +
        @"dieses\s+angebot\s+wurde\s+beendet|" +
        @"artikel\s+wurde\s+verkauft|" +
        @"this\s+listing\s+(?:has|was)\s+ended)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex DetailSoldBadgeRegex = new Regex(
        @"<(?:span|div|p|strong|h[1-3])[^>]*class=""[^""]*(?:status|badge|pill|label|banner|sold|unavailable|expired)[^""]*""[^>]*>\s*(Verkocht|Niet\s+meer\s+beschikbaar|Verlopen|Verwijderd)\s*</",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex DetailReservedRegex = new Regex(
        @"""(?:isReserved|reserved)""\s*:\s*true|""(?:listingStatus|adStatus|status)""\s*:\s*""RESERVED""|Gereserveerd\s*</(?:span|div|p|strong)>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool DetectUnavailableOrSoldDetailPage(string html, out bool isReserved, out string reason)
    {
        isReserved = false;
        reason = "";
        if (string.IsNullOrWhiteSpace(html))
        {
            return false;
        }

        Match statusMatch = DetailUnavailableJsonStatusRegex.Match(html);
        if (statusMatch.Success)
        {
            reason = $"status={statusMatch.Groups[1].Value.ToLowerInvariant()}";
            return true;
        }

        Match flagMatch = DetailUnavailableBoolFlagRegex.Match(html);
        if (flagMatch.Success)
        {
            reason = "sold/unavailable flag";
            return true;
        }

        if (DetailUnavailableJsonLdRegex.IsMatch(html))
        {
            reason = "JSON-LD SoldOut/OutOfStock";
            return true;
        }

        Match bannerMatch = DetailUnavailableBannerRegex.Match(html);
        if (bannerMatch.Success)
        {
            reason = bannerMatch.Value.Trim();
            return true;
        }

        Match badgeMatch = DetailSoldBadgeRegex.Match(html);
        if (badgeMatch.Success)
        {
            reason = badgeMatch.Groups[1].Value.Trim().ToLowerInvariant();
            return true;
        }

        if (DetailReservedRegex.IsMatch(html))
        {
            isReserved = true;
        }

        return false;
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
            // "zonder SSD" is fault wording, but "SSD" alone is a product search.
            if (!TitleIgnoredFaultWords.Contains(rawWords[i]) || (rawWords.Length == 1 && rawWords[i] == "ssd"))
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

    public static bool MatchesTitle(string searchText, string title) =>
        MatchCoreWords(searchText, title, null, out _);

    public static bool MatchesListing(string searchText, Listing ad) =>
        MatchesListing(searchText, ad, out _);

    public static bool MatchesListing(string searchText, Listing ad, out string matchedVia) =>
        MatchCoreWords(searchText, ad.Title, ad, out matchedVia);

    // Only a truncated trailing token may be cut short. Never infer a model number
    // from a prefix (e.g. 3070 must not turn a 307 into a match).
    private static bool IsCutWord(string token, string word) =>
        token.Length >= 4 && token.Length < word.Length && !HasAnyDigit(word) &&
        word.StartsWith(token, StringComparison.Ordinal);

    // Reject description mentions that clearly talk about upgrading to, replacing with, or comparing against
    // another product in the same sentence (e.g. "wegens overstap naar OLED monitor", "vervangen door een SSD").
    private static readonly Regex DescriptionNonSubjectContextRegex = new Regex(
        @"\b(?:upgrade(?:d|n)?|ge[uü]pgrade(?:d)?|overstap(?:t|pen)?|overgestapt|vervangen\s+(?:door|met|voor)|aanschaf\s+van|niet\s+geschikt\s+voor|compatibel\s+met)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly char[] SentenceBoundaryChars = { '.', '!', '?', '\n', '\r', ';' };

    private static readonly string[] SsdTitleEvidenceTokens =
    {
        "nvme", "m2", "sata", "msata", "solid", "opslag", "schijf", "schijven"
    };

    private static bool DescriptionMentionsWordAsSubject(Listing ad, string word)
    {
        if (string.IsNullOrWhiteSpace(ad.Description)) return false;
        string[] descWords = ad.GetDescriptionTokens(WordSeparators).Words;
        if (descWords.Length == 0) return false;

        bool matchedToken = false;
        for (int i = 0; i < descWords.Length; i++)
        {
            string token = descWords[i];
            // Only the final description token may be cut short by a snippet truncation;
            // never match interior 4-char words like "onder" -> "onderdelen" or "video" -> "videokaart".
            bool isMatch = token.StartsWith(word, StringComparison.Ordinal) ||
                           (i == descWords.Length - 1 && IsCutWord(token, word));
            if (!isMatch) continue;

            matchedToken = true;
            break;
        }

        if (!matchedToken) return false;

        string descLower = ad.Description.ToLowerInvariant();
        string probe = descWords[^1];
        int pos = descLower.IndexOf(word, StringComparison.Ordinal);
        if (pos < 0 && IsCutWord(probe, word))
        {
            pos = descLower.LastIndexOf(probe, StringComparison.Ordinal);
        }
        if (pos > 0)
        {
            int start = Math.Max(0, pos - 36);
            string before = descLower.Substring(start, pos - start);
            int sentenceBreak = before.LastIndexOfAny(SentenceBoundaryChars);
            if (sentenceBreak >= 0)
            {
                before = before.Substring(sentenceBreak + 1);
            }
            if (DescriptionNonSubjectContextRegex.IsMatch(before))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SuppliesMissingWord(Listing ad, string word, bool hasDigit, out bool fromTitleCut)
    {
        fromTitleCut = false;
        string[] title = ad.GetTitleTokens(WordSeparators).Words;
        if (title.Length > 0 && IsCutWord(title[^1], word))
        {
            fromTitleCut = true;
            return true;
        }

        // Model numbers / digit tokens (e.g. 3070, 4070, 13600k, 5490) must appear in the title
        // so an unrelated item saying "upgrade naar RTX 3070" never matches.
        if (hasDigit)
        {
            return false;
        }

        return DescriptionMentionsWordAsSubject(ad, word);
    }

    private static bool HasSingleWordTitleEvidence(string coreWord, string[] titleWords, string squashedTitle)
    {
        if (coreWord.Equals("ssd", StringComparison.OrdinalIgnoreCase))
        {
            return squashedTitle.Contains("m2", StringComparison.Ordinal) ||
                   titleWords.Any(tw => SsdTitleEvidenceTokens.Any(ev => tw.StartsWith(ev, StringComparison.Ordinal)));
        }

        return false;
    }

    private static bool MatchCoreWords(string searchText, string title, Listing? ad, out string matchedVia)
    {
        matchedVia = "title";
        CachedQueryTokens q = GetCachedQuery(searchText);
        if (q.CoreWords.Length == 0)
        {
            return true;
        }

        var (titleWords, squashedTitle) = ad != null
            ? ad.GetTitleTokens(WordSeparators)
            : Listing.SplitTokens(title, WordSeparators);

        int matchedInTitle = 0;
        for (int wi = 0; wi < q.CoreWords.Length; wi++)
        {
            string word = q.CoreWords[wi];
            bool foundInTitle = false;
            foreach (string tw in titleWords)
            {
                if (tw.StartsWith(word, StringComparison.Ordinal) ||
                    (HasAnyDigit(tw) && tw.Contains(word, StringComparison.Ordinal)))
                {
                    foundInTitle = true;
                    break;
                }
            }

            if (!foundInTitle && (word.Length >= 5 || q.CoreWordsHasDigit[wi]) && squashedTitle.Contains(word, StringComparison.Ordinal))
            {
                foundInTitle = true;
            }

            if (!foundInTitle && q.CoreBuiltInSquashedAliases[wi].Length > 0)
            {
                foreach (string alias in q.CoreBuiltInSquashedAliases[wi])
                {
                    // Short aliases like "pc" must match a whole word so "top conditie" doesn't match "computer"
                    if (alias.Length <= 3
                        ? titleWords.Any(tw => tw.Equals(alias, StringComparison.Ordinal))
                        : squashedTitle.Contains(alias, StringComparison.Ordinal))
                    {
                        foundInTitle = true;
                        break;
                    }
                }
            }

            if (!foundInTitle)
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
                            foundInTitle = true;
                            break;
                        }
                    }
                }
            }

            bool found = foundInTitle;
            if (foundInTitle)
            {
                matchedInTitle++;
            }
            else
            {
                bool fromTitleCut = false;
                if (ad != null)
                {
                    found = SuppliesMissingWord(ad, word, q.CoreWordsHasDigit[wi], out fromTitleCut);
                }
                else if (titleWords.Length > 0 && IsCutWord(titleWords[^1], word))
                {
                    found = true;
                    fromTitleCut = true;
                }

                if (found)
                {
                    if (fromTitleCut) matchedInTitle++;
                    matchedVia = "title+desc";
                }
            }
            if (!found)
            {
                matchedVia = "";
                return false;
            }
        }

        // Prevent pure description-only matches when ZERO core words (and no close title cue) appeared in the title.
        if (matchedInTitle == 0 &&
            !(q.CoreWords.Length == 1 && HasSingleWordTitleEvidence(q.CoreWords[0], titleWords, squashedTitle)))
        {
            matchedVia = "";
            return false;
        }

        return true;
    }

    private static readonly char[] WordSeparators =
    {
        ' ', '.', '…', ',', '!', '?', '\n', '\r', '(', ')', '/', '-', ':', ';', '"', '\'', '+', '&'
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

            if (!found && searchWord.Length > 4 && !q.AllWordsHasDigit[i] &&
                ad.Source.Equals("Marktplaats", StringComparison.OrdinalIgnoreCase))
            {
                found = SuppliesMissingWord(ad, searchWord, false, out _);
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
        "pc", "laptop", "desktop", "thinkpad", "latitude", "elitebook", "probook", "optiplex", "elitedesk", "prodesk",
        "tiny", "micro", "nuc", "macbook", "imac", "mac mini", "mac studio", "chromebook", "surface"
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
        ("moederbord", true, new[] { "moederbord", "mainboard", "motherboard" }, new[] { "moederbord", "mainboard", "motherboard", "b450", "b550", "b650", "b840", "b850", "b860", "h810", "x570", "x670", "x870", "z690", "z790", "z890", "am4", "am5", "lga1700", "lga1851", "lga 1851" }),
        ("ram", true, new[] { "werkgeheugen", "ddr5", "ddr4", "ram" }, new[] { "ram", "werkgeheugen", "ddr4", "ddr5", "sodimm", "geheugen" }),
        ("ssd", true, new[] { "nvme", "ssd" }, new[] { "ssd", "nvme", "m.2" }),
        ("videokaart", true, new[] { "videokaart", "gpu" }, new[] { "gpu", "videokaart", "rtx", "gtx", "rx ", "radeon", "geforce" }),
        ("voeding", true, new[] { "voeding", "psu" }, new[] { "voeding", "psu" }),
        ("monitor", true, new[] { "monitor" }, new[] { "monitor", "odyssey", "ultragear", "ultrawide" }),
        ("processor", true, new[] { "processor", "cpu" }, new[] { "cpu", "processor", "ryzen", "core i", "core ultra", "ultra 225", "ultra 235", "ultra 245", "ultra 250", "ultra 265", "ultra 270", "ultra 285", "5600", "5700", "5800", "5900", "5950", "7500", "7600", "7700", "7800", "7900", "7950", "8700", "9600", "9700", "9800", "9850", "9900", "9950", "12400", "12600", "12700", "13600", "13700", "14600", "14700" }),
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
        "ultra 225", "ultra 235", "ultra 245", "ultra 250", "ultra 265", "ultra 270", "ultra 285",
        "5600", "5700", "5800", "5900", "5950", "7500f", "7600", "7700", "7800", "7900", "7950", "8700",
        "9600", "9700", "9800", "9850", "9900", "9950",
        "12400", "12600", "12700", "12900", "13400", "13600", "13700", "13900", "14400", "14600", "14700", "14900",
        "moederbord", "mainboard", "motherboard", "b450", "b550", "b650", "b840", "b850", "b860", "h810",
        "x570", "x670", "x870", "z690", "z790", "z890", "am4", "am5", "lga1700", "lga1851", "lga 1851"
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

    private static readonly HashSet<string> DesktopOnlyBonusLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "moederbord", "ram", "ssd", "videokaart", "voeding", "processor", "koeler", "kast"
    };

    private static readonly string[] DesktopOnlyGratisKeywords =
    {
        "kast", "behuizing", "voeding", "psu", "koeler", "waterkoeling", "aio",
        "moederbord", "mainboard", "motherboard", "ram", "ddr4", "ddr5", "ssd", "nvme",
        "videokaart", "gpu", "processor", "cpu"
    };

    public static bool IsDesktopPcBonusCategory(string category, int subCategory) =>
        (string.IsNullOrEmpty(category) || category.Equals("322", StringComparison.OrdinalIgnoreCase)) &&
        subCategory is 328 or 335 or 343;

    // Detects bundle/freebie extras in title or description.
    public static string FindBundleBonus(string description, string searchQuery = "") =>
        FindBundleBonus(description, searchQuery, out _);

    // Splits bonuses into two tiers:
    // - Valuable extras (moederbord, RAM, SSD, videokaart, voeding, monitor, processor) -> 🎁 tag + allowPriceBoost = true (1.5x limit)
    // - Small extras (koeler, kast, controller, games, toetsenbord, muis, generic freebies) -> 🎁 tag only, allowPriceBoost = false
    // Desktop-only bonus words (kast, voeding, koeler, moederbord, ram, ssd, videokaart, processor) only count in
    // desktop/PC categories (322/328, 322/335, 322/343), never in laptops (322/339, 322/325).
    // Stock/boxed/Wraith coolers are ignored completely.
    public static string FindBundleBonus(
        string description,
        string searchQuery,
        out bool allowPriceBoost,
        string category = "",
        int subCategory = 0)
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
        bool isLaptopContext = subCategory is 339 or 325 ||
                               HasWholeWord(qLower, "laptop") || HasWholeWord(qLower, "notebook") ||
                               qLower.Contains("macbook", StringComparison.Ordinal) || qLower.Contains("chromebook", StringComparison.Ordinal) ||
                               qLower.Contains("thinkpad", StringComparison.Ordinal) || qLower.Contains("latitude", StringComparison.Ordinal) ||
                               qLower.Contains("elitebook", StringComparison.Ordinal) || qLower.Contains("probook", StringComparison.Ordinal);
        bool textMentionsLaptop = HasWholeWord(lower, "laptop") || HasWholeWord(lower, "notebook") ||
                                  lower.Contains("macbook", StringComparison.Ordinal) || lower.Contains("chromebook", StringComparison.Ordinal) ||
                                  lower.Contains("thinkpad", StringComparison.Ordinal) || lower.Contains("latitude", StringComparison.Ordinal) ||
                                  lower.Contains("elitebook", StringComparison.Ordinal) || lower.Contains("probook", StringComparison.Ordinal);
        bool hasExplicitCategory = subCategory > 0 || !string.IsNullOrWhiteSpace(category);
        bool allowDesktopBonus = !isLaptopContext && (
            hasExplicitCategory
                ? (subCategory > 0
                    ? IsDesktopPcBonusCategory(category, subCategory)
                    : (category.Equals("322", StringComparison.OrdinalIgnoreCase) && !textMentionsLaptop))
                : (isPcComponentQuery || !textMentionsLaptop));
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

                if (!allowDesktopBonus && DesktopOnlyBonusLabels.Contains(label))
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
            if (!allowDesktopBonus && DesktopOnlyGratisKeywords.Any(k => HasWholeWord(rawItem, k)))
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
