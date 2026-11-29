using System.Globalization;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

public static class Filters
{
    private static readonly char[] ClauseSeparators = { '.', ',', '!', '?', '\n', '\r', ';', ':' };

    // Matches a whole-word negation right before a fault word, e.g.:
    // "geen barst", "zonder waterschade", "geen enkele strepen", "geen krassen of barsten".
    private static readonly Regex NegationBeforeWord = new Regex(
        @"\b(?:geen|zonder)\s+(?:(?:enkele|enige|zichtbare|grote|diepe)\s+|[\p{L}\d]+\s+of\s+)?$",
        RegexOptions.Compiled);

    private static readonly Regex[] AskingPricePatterns =
    {
        new Regex(@"\b(?:vraagprijs|richtprijs|minimaal|mag weg voor|vaste prijs)\s*:?\s*€?\s*(\d{1,3}(?:\.\d{3})+|\d{2,5})(?!\d)(?:[.,](\d{2}|-)(?!\d))?", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new Regex(@"€\s*(\d{1,3}(?:\.\d{3})+|\d{2,5})(?!\d)(?:[.,](\d{2}|-)(?!\d))?", RegexOptions.Compiled),
        new Regex(@"(?<![\d.,])(\d{1,3}(?:\.\d{3})+|\d{2,5})(?!\d)(?:[.,](\d{2}|-)(?!\d))?\s*(?:euro|eur)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase)
    };

    private static readonly string[] RetailPriceMarkers =
    {
        "nieuwprijs", "winkelprijs", "kost nieuw", "nieuw kost", "adviesprijs", "nieuwwaarde", "betaald"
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
                string word = rawWord.Trim();
                if (word == "")
                {
                    continue;
                }

                int index = clause.IndexOf(word, StringComparison.Ordinal);
                while (index >= 0)
                {
                    string before = clause.Substring(0, index);
                    if (!NegationBeforeWord.IsMatch(before))
                    {
                        return word;
                    }

                    index = clause.IndexOf(word, index + 1, StringComparison.Ordinal);
                }
            }
        }

        return "";
    }

    // Detects an asking price mentioned inside a listing description (e.g. "Vraagprijs €220" or "180 euro"),
    // ignoring retail reference prices like "nieuwprijs €500".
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
                bool isRetailContext = false;
                foreach (string marker in RetailPriceMarkers)
                {
                    if (before.Contains(marker))
                    {
                        isRetailContext = true;
                        break;
                    }
                }

                if (isRetailContext)
                {
                    continue;
                }

                string cleanEuros = match.Groups[1].Value.Replace(".", "");
                if (!int.TryParse(cleanEuros, NumberStyles.Integer, CultureInfo.InvariantCulture, out int euros))
                {
                    continue;
                }

                if (euros < 5 || euros > 50000)
                {
                    continue;
                }

                double amount = euros;
                if (match.Groups.Count > 2 && match.Groups[2].Success && match.Groups[2].Value != "-" &&
                    int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int cents))
                {
                    amount += cents / 100.0;
                }

                return amount;
            }
        }

        return 0;
    }

    public static bool IsNight(BotSettings settings)
    {
        if (!settings.QuietNightsEnabled || settings.NightStartHour == settings.NightEndHour)
        {
            return false;
        }

        int hour = DateTime.Now.Hour;
        if (settings.NightStartHour > settings.NightEndHour)
        {
            return hour >= settings.NightStartHour || hour < settings.NightEndHour;
        }

        return hour >= settings.NightStartHour && hour < settings.NightEndHour;
    }

    // SUPER DEAL requires a reliable typical price (8+ similar listings), >= 40% under typical, and price >= €15.
    public static bool IsSuperDeal(Listing ad)
    {
        if (ad.Price < 15 || ad.TypicalPrice <= 0 || ad.TypicalCount < 8)
        {
            return false;
        }

        return ad.Price <= ad.TypicalPrice * 0.60;
    }

    public static readonly string[] DefaultAccessorySkipWords =
    {
        "kabel", "adapter", "oplader", "beugel", "houder", "hoes", "hoesje",
        "stylus", "amiibo", "filter", "accessoires", "boekje", "brochure"
    };

    private static readonly Regex IncludedBefore = new Regex(
        @"\b(?:met|incl|inclusief|inc|plus|en|with|and)\b|[+&]", RegexOptions.Compiled);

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
            if (index < 0)
            {
                continue;
            }

            string before = lower.Substring(0, index);
            if (IncludedBefore.IsMatch(before) || NegationBeforeWord.IsMatch(before))
            {
                continue;
            }

            return w;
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

    private static readonly HashSet<string> TitleIgnoredFaultWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "defect", "defecte", "kapot", "kapotte", "stuk", "broken", "faulty", "niet", "werkend",
        "geen", "beeld", "zwart", "scherm", "gaat", "aan", "meer", "knippert", "flikkert",
        "start", "op", "valt", "uit", "blauw", "piept", "oververhit", "herrie", "lawaai",
        "maakt", "veel", "drift", "stickdrift", "schade", "barst", "kras", "dode", "pixel",
        "zonder", "voet", "adapter", "voeding", "ssd", "oplader", "moet", "weg", "partij",
        "laadt", "signaal", "wordt", "heet", "fan", "disc", "drive", "windows"
    };

    // Light title check for Marktplaats: every non-fault word in the search query must appear in the title.
    public static bool MatchesTitle(string searchText, string title)
    {
        string[] rawWords = searchText.ToLowerInvariant().Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries);
        List<string> coreWords = new List<string>();
        foreach (string w in rawWords)
        {
            if (!TitleIgnoredFaultWords.Contains(w))
            {
                coreWords.Add(w);
            }
        }

        if (coreWords.Count == 0)
        {
            return true;
        }

        string[] titleWords = title.ToLowerInvariant().Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries);
        string squashedTitle = string.Concat(titleWords);

        foreach (string word in coreWords)
        {
            bool found = false;
            foreach (string tw in titleWords)
            {
                if (tw.StartsWith(word, StringComparison.Ordinal) ||
                    (tw.Any(char.IsDigit) && tw.Contains(word, StringComparison.Ordinal)))
                {
                    found = true;
                    break;
                }
            }

            if (!found && (word.Length >= 5 || word.Any(char.IsDigit)) && squashedTitle.Contains(word, StringComparison.Ordinal))
            {
                found = true;
            }

            if (!found && TitleAliases.TryGetValue(word, out string[]? aliases))
            {
                foreach (string alias in aliases)
                {
                    if (squashedTitle.Contains(alias.Replace(" ", ""), StringComparison.Ordinal))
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

    private static readonly char[] WordSeparators =
    {
        ' ', '.', ',', '!', '?', '\n', '\r', '(', ')', '/', '-', ':', ';', '"', '\'', '+', '&'
    };

    // Matches a search query locally against a listing (used for Category Firehose & Tweakers V&A).
    // Every search word must appear as the start of a word (so "ram" doesn't match "frame",
    // while "monitor" matches "monitoren"). Model numbers with digits also match squashed ("rtx3070" <-> "rtx 3070").
    public static bool MatchesSearch(string searchText, Listing ad)
    {
        string[] searchWords = searchText.ToLowerInvariant().Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries);
        if (searchWords.Length == 0)
        {
            return false;
        }

        string[] textWords = (ad.Title + " " + ad.Description)
            .ToLowerInvariant()
            .Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries);
        string squashedText = string.Concat(textWords);

        foreach (string searchWord in searchWords)
        {
            bool found = false;
            foreach (string textWord in textWords)
            {
                if (textWord.StartsWith(searchWord, StringComparison.Ordinal) ||
                    (textWord.Any(char.IsDigit) && textWord.Contains(searchWord, StringComparison.Ordinal)))
                {
                    found = true;
                    break;
                }
            }

            if (!found && searchWord.Any(char.IsDigit) && squashedText.Contains(searchWord, StringComparison.Ordinal))
            {
                found = true;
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
                    if (before.EndsWith(notWord, StringComparison.Ordinal))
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
        "pc", "laptop", "desktop", "thinkpad", "optiplex", "elitedesk", "prodesk", "tiny", "micro", "nuc", "macbook"
    };

    // Catches 1st-5th gen Intel Core (e.g. i5-4570, i7 3770, i5 750) plus ancient Intel/AMD CPUs
    private static readonly Regex OldIntelGenRegex = new Regex(
        @"\bi[357][\s\-]?(?:[2345]\d{3}[a-z]{0,2}|[56789]\d{2}[a-z]?)\b",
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

        if (ad.SellerYears == 0 && ad.SellerReviewCount <= 0 && !ad.SellerVerified && effectivePrice >= 50)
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

        if (ad.PhotoCount == 1 && effectivePrice >= 100 && ad.SellerYears == 0 && !ad.SellerVerified &&
            ad.TypicalPrice > 0 && effectivePrice <= ad.TypicalPrice * 0.40)
        {
            signs.Add("1 photo & suspiciously cheap");
        }

        return string.Join(" · ", signs);
    }
}
