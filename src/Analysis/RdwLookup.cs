using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

// Validates Dutch license plates (kentekens), looks up official RDW Open Data (APK, 1st reg,
// WAM insurance, odometer judgment, fuel), and cross-checks RDW brand/model against listing title.
public static class RdwLookup
{
    private const string VehicleEndpoint = "https://opendata.rdw.nl/resource/m9d7-ebf2.json?kenteken=";
    private const string FuelEndpoint = "https://opendata.rdw.nl/resource/8ys7-d773.json?kenteken=";

    // All official Dutch sidecode plate patterns (6 ASCII alphanumeric chars without hyphens)
    private static readonly (Regex Pattern, int[] Groups)[] Sidecodes =
    {
        (new Regex(@"^[A-Z]{2}[0-9]{2}[0-9]{2}$", RegexOptions.Compiled), new[] { 2, 2, 2 }),       // XX-99-99
        (new Regex(@"^[0-9]{2}[0-9]{2}[A-Z]{2}$", RegexOptions.Compiled), new[] { 2, 2, 2 }),       // 99-99-XX
        (new Regex(@"^[0-9]{2}[A-Z]{2}[0-9]{2}$", RegexOptions.Compiled), new[] { 2, 2, 2 }),       // 99-XX-99
        (new Regex(@"^[A-Z]{2}[0-9]{2}[A-Z]{2}$", RegexOptions.Compiled), new[] { 2, 2, 2 }),    // XX-99-XX
        (new Regex(@"^[A-Z]{2}[A-Z]{2}[0-9]{2}$", RegexOptions.Compiled), new[] { 2, 2, 2 }),    // XX-XX-99
        (new Regex(@"^[0-9]{2}[A-Z]{2}[A-Z]{2}$", RegexOptions.Compiled), new[] { 2, 2, 2 }),    // 99-XX-XX
        (new Regex(@"^[0-9]{2}[A-Z]{3}[0-9]$", RegexOptions.Compiled), new[] { 2, 3, 1 }),          // 99-XXX-9
        (new Regex(@"^[0-9][A-Z]{3}[0-9]{2}$", RegexOptions.Compiled), new[] { 1, 3, 2 }),          // 9-XXX-99
        (new Regex(@"^[A-Z]{2}[0-9]{3}[A-Z]$", RegexOptions.Compiled), new[] { 2, 3, 1 }),       // XX-999-X
        (new Regex(@"^[A-Z][0-9]{3}[A-Z]{2}$", RegexOptions.Compiled), new[] { 1, 3, 2 }),       // X-999-XX
        (new Regex(@"^[A-Z]{3}[0-9]{2}[A-Z]$", RegexOptions.Compiled), new[] { 3, 2, 1 }),       // XXX-99-X
        (new Regex(@"^[A-Z][0-9]{2}[A-Z]{3}$", RegexOptions.Compiled), new[] { 1, 2, 3 }),       // X-99-XXX
        (new Regex(@"^[0-9][A-Z]{2}[0-9]{3}$", RegexOptions.Compiled), new[] { 1, 2, 3 }),          // 9-XX-999
        (new Regex(@"^[0-9]{3}[A-Z]{2}[0-9]$", RegexOptions.Compiled), new[] { 3, 2, 1 }),          // 999-XX-9
    };

    // Matches hyphenated Dutch license plates in ad text (requiring hyphens avoids false positives on model codes like RTX3070)
    private static readonly Regex TextPlateRegex = new Regex(
        @"\b([A-Z]{1,3}-[0-9]{2,3}-[A-Z]{1,3}|[0-9]{1,3}-[A-Z]{2,3}-[0-9]{1,3}|[A-Z]{2}-[A-Z]{2}-[0-9]{2}|[0-9]{2}-[A-Z]{2}-[A-Z]{2}|[A-Z]{2}-[0-9]{2}-[0-9]{2}|[0-9]{2}-[0-9]{2}-[A-Z]{2})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Dictionary<string, string[]> BrandAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["VOLKSWAGEN"] = new[] { "vw", "volkswagen" },
        ["VW"] = new[] { "vw", "volkswagen" },
        ["MERCEDES-BENZ"] = new[] { "mercedes", "benz" },
        ["MERCEDES-AMG"] = new[] { "mercedes", "amg", "benz" },
        ["BMW"] = new[] { "bmw" },
        ["BMW I"] = new[] { "bmw" },
        ["ALFA ROMEO"] = new[] { "alfa" },
        ["LAND ROVER"] = new[] { "landrover", "land rover", "range rover" },
        ["CITROEN"] = new[] { "citroen", "citroën" },
        ["SKODA"] = new[] { "skoda", "škoda" },
        ["HYUNDAI"] = new[] { "hyundai" },
        ["RENAULT"] = new[] { "renault" },
        ["PEUGEOT"] = new[] { "peugeot" },
        ["TOYOTA"] = new[] { "toyota" },
        ["OPEL"] = new[] { "opel" },
        ["FORD"] = new[] { "ford" },
        ["AUDI"] = new[] { "audi" },
        ["SEAT"] = new[] { "seat" },
        ["VOLVO"] = new[] { "volvo" },
        ["FIAT"] = new[] { "fiat" },
        ["KIA"] = new[] { "kia" },
        ["NISSAN"] = new[] { "nissan" },
        ["MAZDA"] = new[] { "mazda" },
        ["HONDA"] = new[] { "honda" },
        ["SUZUKI"] = new[] { "suzuki" },
        ["MINI"] = new[] { "mini", "cooper" },
        ["TESLA"] = new[] { "tesla" },
        ["TESLA MOTORS"] = new[] { "tesla" },
        ["DACIA"] = new[] { "dacia" },
        ["MITSUBISHI"] = new[] { "mitsubishi" },
        ["SUBARU"] = new[] { "subaru" },
        ["PORSCHE"] = new[] { "porsche" },
        ["LEXUS"] = new[] { "lexus" },
        ["JEEP"] = new[] { "jeep" },
        ["CHEVROLET"] = new[] { "chevrolet" },
        ["SMART"] = new[] { "smart" },
        ["CUPRA"] = new[] { "cupra" },
        ["POLESTAR"] = new[] { "polestar" },
        ["MG"] = new[] { "mg" },
        ["BYD"] = new[] { "byd" }
    };

    // Common words that are also car brands — only treat as a brand mismatch if no model token matches
    private static readonly HashSet<string> AmbiguousBrandNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "MINI", "SMART", "SEAT", "MG"
    };

    private static readonly HashSet<string> DistinctiveShortModels = new(StringComparer.OrdinalIgnoreCase)
    {
        "c1", "c3", "c4", "c5", "a1", "a3", "a4", "a5", "a6", "q2", "q3", "q5", "q7",
        "x1", "x3", "x5", "i3", "i4", "i8", "up", "tt", "id", "v40", "v60", "s60"
    };

    private static readonly object CacheLock = new object();
    private static readonly Dictionary<string, (DateTime FetchedAt, RdwVehicleInfo? Info)> Cache =
        new Dictionary<string, (DateTime, RdwVehicleInfo?)>(StringComparer.OrdinalIgnoreCase);

    public static string NormalizePlate(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }

        return new string(raw.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
    }

    public static bool IsValidDutchPlate(string rawOrNormalized)
    {
        string norm = NormalizePlate(rawOrNormalized);
        if (norm.Length != 6)
        {
            return false;
        }

        // Dutch plates never contain vowels A, E, I, O, U (except rare historic/royal plates), C, or Q in modern series;
        // check sidecode structural format strictly.
        foreach (var (pattern, _) in Sidecodes)
        {
            if (pattern.IsMatch(norm))
            {
                return true;
            }
        }

        return false;
    }

    public static string FormatPlate(string rawOrNormalized)
    {
        string norm = NormalizePlate(rawOrNormalized);
        if (norm.Length != 6)
        {
            return norm;
        }

        foreach (var (pattern, groups) in Sidecodes)
        {
            if (pattern.IsMatch(norm))
            {
                return $"{norm.Substring(0, groups[0])}-{norm.Substring(groups[0], groups[1])}-{norm.Substring(groups[0] + groups[1], groups[2])}";
            }
        }

        return norm;
    }

    public static string ExtractPlateFromText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        foreach (Match m in TextPlateRegex.Matches(text))
        {
            string rawMatch = m.Groups[1].Value;
            string norm = NormalizePlate(rawMatch);
            if (!IsValidDutchPlate(norm))
            {
                continue;
            }

            // Skip common non-plate car-ad patterns like "E-220-CD", "C-200-CD", "APK-12-M", "VW-20-18", "01-ME-24"
            // (modern Dutch sidecodes 7-14 never use C, Q, or vowels A/E/I/O/U in text extraction)
            bool looksLikeDateOrModel = Regex.IsMatch(rawMatch, @"^(?:[EC]-?\d{3}-?CD|APK-|VW-|0[1-9]|1[0-9]|2[0-9]|3[01])-", RegexOptions.IgnoreCase) &&
                                        norm.Any(ch => ch is 'A' or 'E' or 'I' or 'O' or 'U' or 'C' or 'Q');
            if (looksLikeDateOrModel)
            {
                continue;
            }

            return FormatPlate(norm);
        }

        return "";
    }

    public static async Task<RdwVehicleInfo?> LookupAsync(HttpClient client, string rawPlate, string adTitle = "")
    {
        string norm = NormalizePlate(rawPlate);
        if (!IsValidDutchPlate(norm))
        {
            return null;
        }

        lock (CacheLock)
        {
            if (Cache.TryGetValue(norm, out var cached) && DateTime.Now - cached.FetchedAt < TimeSpan.FromHours(24))
            {
                return cached.Info == null ? null : CloneWithTitleCheck(cached.Info, adTitle);
            }
        }

        try
        {
            using HttpResponseMessage resp = await client.GetAsync(VehicleEndpoint + Uri.EscapeDataString(norm));
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            string vehicleJson = await resp.Content.ReadAsStringAsync();
            string fuelJson = "";
            try
            {
                using HttpResponseMessage fuelResp = await client.GetAsync(FuelEndpoint + Uri.EscapeDataString(norm));
                if (fuelResp.IsSuccessStatusCode)
                {
                    fuelJson = await fuelResp.Content.ReadAsStringAsync();
                }
            }
            catch
            {
            }

            RdwVehicleInfo? parsed = ParseRdwJson(norm, vehicleJson, fuelJson, adTitle);
            lock (CacheLock)
            {
                if (Cache.Count > 2000)
                {
                    Cache.Clear();
                }
                Cache[norm] = (DateTime.Now, parsed);
            }

            return parsed;
        }
        catch (Exception ex)
        {
            BotLog.Write($"RDW lookup failed for {norm}: {ex.Message}");
            return null;
        }
    }

    public static RdwVehicleInfo? ParseRdwJson(string rawPlate, string vehicleJson, string fuelJson = "", string adTitle = "")
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(vehicleJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            {
                return null;
            }

            JsonElement v = doc.RootElement[0];
            string ReadProp(JsonElement el, string name) =>
                el.TryGetProperty(name, out JsonElement p)
                    ? (p.ValueKind == JsonValueKind.String ? (p.GetString() ?? "").Trim() : p.GetRawText().Trim())
                    : "";

            string apkRaw = ReadProp(v, "vervaldatum_apk");
            string firstRegRaw = ReadProp(v, "datum_eerste_toelating");
            bool apkExpired = false;
            string apkFormatted = FormatRdwDate(apkRaw, out DateTime apkDate);
            if (apkDate != DateTime.MinValue && apkDate < DateTime.Today)
            {
                apkExpired = true;
            }

            string firstRegFormatted = FormatRdwDate(firstRegRaw, out _);
            string fuel = "";
            if (!string.IsNullOrWhiteSpace(fuelJson))
            {
                try
                {
                    using JsonDocument fDoc = JsonDocument.Parse(fuelJson);
                    if (fDoc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        List<string> fuels = new List<string>();
                        foreach (JsonElement fItem in fDoc.RootElement.EnumerateArray())
                        {
                            string fName = ReadProp(fItem, "brandstof_omschrijving");
                            if (fName != "" && !fuels.Contains(fName, StringComparer.OrdinalIgnoreCase))
                            {
                                fuels.Add(fName);
                            }
                        }
                        fuel = string.Join(" / ", fuels);
                    }
                }
                catch
                {
                }
            }

            RdwVehicleInfo info = new RdwVehicleInfo
            {
                Plate = FormatPlate(rawPlate),
                Brand = ReadProp(v, "merk"),
                Model = ReadProp(v, "handelsbenaming"),
                FirstRegistration = firstRegFormatted,
                ApkExpiry = apkFormatted,
                ApkExpired = apkExpired,
                Insured = ReadProp(v, "wam_verzekerd"),
                OdometerJudgment = ReadProp(v, "tellerstandoordeel"),
                Fuel = fuel,
                WaitingForInspection = ReadProp(v, "wacht_op_keuren").Equals("Ja", StringComparison.OrdinalIgnoreCase),
                Exported = ReadProp(v, "export_indicator").Equals("Ja", StringComparison.OrdinalIgnoreCase)
            };

            info.TitleMismatchWarning = CheckTitleAgainstRdw(adTitle, info.Brand, info.Model);
            return info;
        }
        catch
        {
            return null;
        }
    }

    private static readonly HashSet<string> GenericModelTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "tdi", "tsi", "tfsi", "gti", "gte", "rs", "gt", "pro", "van", "com", "eco", "air", "sport",
        "auto", "car", "hybrid", "hybride", "plus", "line", "max", "touring", "avant", "sedan",
        "hatchback", "station", "cabrio", "coupe", "estate", "variant", "sw", "alltrack", "cross",
        "electric", "elektro", "ev", "phev", "amg", "sline", "business", "edition", "comfort",
        "highline", "trendline", "comfortline", "life", "style", "active", "dynamic", "executive",
        "pure", "tech", "blue", "motion", "start", "stop", "dsg", "automaat", "handgeschakeld",
        "benzine", "diesel", "lpg", "4x4", "awd", "fwd", "rwd", "quattro", "4matic", "xdrive",
        "deurs", "personen", "combi", "limousine", "mpv", "suv", "bus", "bestel", "pick", "up"
    };

    private static bool ContainsWholeWord(string text, string word)
    {
        if (string.IsNullOrEmpty(word))
        {
            return false;
        }

        return Regex.IsMatch(text, @"(?<![a-z0-9])" + Regex.Escape(word) + @"(?![a-z0-9])", RegexOptions.IgnoreCase);
    }

    private static string StripDiacritics(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string formD = text.Normalize(System.Text.NormalizationForm.FormD);
        System.Text.StringBuilder sb = new System.Text.StringBuilder(formD.Length);
        foreach (char c in formD)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(c);
            }
        }
        return sb.ToString().Normalize(System.Text.NormalizationForm.FormC);
    }

    public static string CheckTitleAgainstRdw(string adTitle, string rdwBrand, string rdwModel)
    {
        if (string.IsNullOrWhiteSpace(adTitle) || string.IsNullOrWhiteSpace(rdwBrand))
        {
            return "";
        }

        string lowerTitle = StripDiacritics(adTitle).ToLowerInvariant();
        string normBrand = StripDiacritics(rdwBrand.Trim()).ToUpperInvariant();
        string firstBrandWord = normBrand.Split(new[] { ' ', '-' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? normBrand;

        // Check if the RDW brand (or known alias like VW for VOLKSWAGEN, BMW for BMW I) appears as a whole word in the title
        bool brandMatches = ContainsWholeWord(lowerTitle, normBrand) ||
                            (firstBrandWord.Length >= 3 && ContainsWholeWord(lowerTitle, firstBrandWord));
        if (!brandMatches && BrandAliases.TryGetValue(normBrand, out string[]? aliases))
        {
            brandMatches = aliases.Any(a => ContainsWholeWord(lowerTitle, StripDiacritics(a)));
        }
        if (!brandMatches && BrandAliases.TryGetValue(firstBrandWord, out string[]? firstAliases))
        {
            brandMatches = firstAliases.Any(a => ContainsWholeWord(lowerTitle, StripDiacritics(a)));
        }

        // Check if the title mentions a distinctive RDW model token (e.g. "Golf 1.4 TSI", "Mégane", "A3")
        bool modelMatches = false;
        if (!brandMatches && !string.IsNullOrWhiteSpace(rdwModel))
        {
            foreach (string token in StripDiacritics(rdwModel).ToLowerInvariant().Split(new[] { ' ', '-', '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                bool allowedShort = token.Length == 2 && DistinctiveShortModels.Contains(token);
                if ((!allowedShort && token.Length < 3) || GenericModelTokens.Contains(token) || token.All(c => char.IsDigit(c) || c == '.'))
                {
                    continue;
                }

                if (ContainsWholeWord(lowerTitle, token))
                {
                    modelMatches = true;
                    break;
                }
            }
        }

        // If the title explicitly names a DIFFERENT unambiguous car brand and does NOT mention the RDW brand, flag mismatch
        if (!brandMatches)
        {
            foreach (var kv in BrandAliases)
            {
                if (kv.Key.Equals(normBrand, StringComparison.OrdinalIgnoreCase) ||
                    kv.Key.Equals(firstBrandWord, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Skip ambiguous words ("smart", "mini", "seat") when a distinctive model token already matched
                if (modelMatches && AmbiguousBrandNames.Contains(kv.Key))
                {
                    continue;
                }

                // Don't flag e.g. BMW against "BMW I" or MERCEDES-BENZ against "MERCEDES-AMG"
                if (BrandAliases.TryGetValue(normBrand, out string[]? ownAliases) &&
                    kv.Value.Any(a => ownAliases.Contains(a, StringComparer.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (kv.Value.Any(a => ContainsWholeWord(lowerTitle, StripDiacritics(a))))
                {
                    return $"Plate belongs to {rdwBrand} {rdwModel} (doesn't match ad title!)";
                }
            }
        }

        if (brandMatches || modelMatches)
        {
            return "";
        }

        return $"Plate belongs to {rdwBrand} {rdwModel} (doesn't match ad title!)";
    }

    private static string FormatRdwDate(string yyyymmdd, out DateTime parsedDate)
    {
        parsedDate = DateTime.MinValue;
        string digits = new string(yyyymmdd.Where(char.IsDigit).ToArray());
        if (digits.Length >= 8 &&
            DateTime.TryParseExact(digits.Substring(0, 8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedDate))
        {
            return parsedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        return yyyymmdd;
    }

    private static RdwVehicleInfo CloneWithTitleCheck(RdwVehicleInfo src, string adTitle)
    {
        bool apkExpired = src.ApkExpired;
        if (!string.IsNullOrWhiteSpace(src.ApkExpiry) &&
            DateTime.TryParseExact(src.ApkExpiry, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime apkDate))
        {
            apkExpired = apkDate < DateTime.Today;
        }

        return new RdwVehicleInfo
        {
            Plate = src.Plate,
            Brand = src.Brand,
            Model = src.Model,
            FirstRegistration = src.FirstRegistration,
            ApkExpiry = src.ApkExpiry,
            ApkExpired = apkExpired,
            Insured = src.Insured,
            OdometerJudgment = src.OdometerJudgment,
            Fuel = src.Fuel,
            WaitingForInspection = src.WaitingForInspection,
            Exported = src.Exported,
            TitleMismatchWarning = CheckTitleAgainstRdw(adTitle, src.Brand, src.Model)
        };
    }
}
