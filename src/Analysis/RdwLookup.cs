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

    // All official Dutch sidecode plate patterns (6 alphanumeric chars without hyphens)
    private static readonly (Regex Pattern, int[] Groups)[] Sidecodes =
    {
        (new Regex(@"^[A-Z]{2}\d{2}\d{2}$", RegexOptions.Compiled), new[] { 2, 2, 2 }),       // XX-99-99
        (new Regex(@"^\d{2}\d{2}[A-Z]{2}$", RegexOptions.Compiled), new[] { 2, 2, 2 }),       // 99-99-XX
        (new Regex(@"^\d{2}[A-Z]{2}\d{2}$", RegexOptions.Compiled), new[] { 2, 2, 2 }),       // 99-XX-99
        (new Regex(@"^[A-Z]{2}\d{2}[A-Z]{2}$", RegexOptions.Compiled), new[] { 2, 2, 2 }),    // XX-99-XX
        (new Regex(@"^[A-Z]{2}[A-Z]{2}\d{2}$", RegexOptions.Compiled), new[] { 2, 2, 2 }),    // XX-XX-99
        (new Regex(@"^\d{2}[A-Z]{2}[A-Z]{2}$", RegexOptions.Compiled), new[] { 2, 2, 2 }),    // 99-XX-XX
        (new Regex(@"^\d{2}[A-Z]{3}\d$", RegexOptions.Compiled), new[] { 2, 3, 1 }),          // 99-XXX-9
        (new Regex(@"^\d[A-Z]{3}\d{2}$", RegexOptions.Compiled), new[] { 1, 3, 2 }),          // 9-XXX-99
        (new Regex(@"^[A-Z]{2}\d{3}[A-Z]$", RegexOptions.Compiled), new[] { 2, 3, 1 }),       // XX-999-X
        (new Regex(@"^[A-Z]\d{3}[A-Z]{2}$", RegexOptions.Compiled), new[] { 1, 3, 2 }),       // X-999-XX
        (new Regex(@"^[A-Z]{3}\d{2}[A-Z]$", RegexOptions.Compiled), new[] { 3, 2, 1 }),       // XXX-99-X
        (new Regex(@"^[A-Z]\d{2}[A-Z]{3}$", RegexOptions.Compiled), new[] { 1, 2, 3 }),       // X-99-XXX
        (new Regex(@"^\d[A-Z]{2}\d{3}$", RegexOptions.Compiled), new[] { 1, 2, 3 }),          // 9-XX-999
        (new Regex(@"^\d{3}[A-Z]{2}\d$", RegexOptions.Compiled), new[] { 3, 2, 1 }),          // 999-XX-9
    };

    // Matches hyphenated Dutch license plates in ad text (requiring hyphens avoids false positives on model codes like RTX3070)
    private static readonly Regex TextPlateRegex = new Regex(
        @"\b([A-Z]{1,3}-\d{2,3}-[A-Z]{1,3}|\d{1,3}-[A-Z]{2,3}-\d{1,3}|[A-Z]{2}-[A-Z]{2}-\d{2}|\d{2}-[A-Z]{2}-[A-Z]{2}|[A-Z]{2}-\d{2}-\d{2}|\d{2}-\d{2}-[A-Z]{2})\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Dictionary<string, string[]> BrandAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["VOLKSWAGEN"] = new[] { "vw", "volkswagen" },
        ["MERCEDES-BENZ"] = new[] { "mercedes", "benz" },
        ["BMW"] = new[] { "bmw" },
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
        ["MINI"] = new[] { "mini" },
        ["TESLA"] = new[] { "tesla" },
        ["DACIA"] = new[] { "dacia" },
        ["MITSUBISHI"] = new[] { "mitsubishi" },
        ["SUBARU"] = new[] { "subaru" },
        ["PORSCHE"] = new[] { "porsche" },
        ["LEXUS"] = new[] { "lexus" },
        ["JEEP"] = new[] { "jeep" },
        ["CHEVROLET"] = new[] { "chevrolet" },
        ["SMART"] = new[] { "smart" }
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
            string norm = NormalizePlate(m.Groups[1].Value);
            if (IsValidDutchPlate(norm))
            {
                return FormatPlate(norm);
            }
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

    public static string CheckTitleAgainstRdw(string adTitle, string rdwBrand, string rdwModel)
    {
        if (string.IsNullOrWhiteSpace(adTitle) || string.IsNullOrWhiteSpace(rdwBrand))
        {
            return "";
        }

        string lowerTitle = adTitle.ToLowerInvariant();
        string normBrand = rdwBrand.Trim().ToUpperInvariant();

        // Check if the RDW brand (or known alias like VW for VOLKSWAGEN) appears as a whole word in the title
        bool brandMatches = ContainsWholeWord(lowerTitle, rdwBrand.Trim());
        if (!brandMatches && BrandAliases.TryGetValue(normBrand, out string[]? aliases))
        {
            brandMatches = aliases.Any(a => ContainsWholeWord(lowerTitle, a));
        }

        // If the title explicitly names a DIFFERENT known car brand and does NOT mention the RDW brand, flag mismatch
        if (!brandMatches)
        {
            foreach (var kv in BrandAliases)
            {
                if (kv.Key.Equals(normBrand, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (kv.Value.Any(a => ContainsWholeWord(lowerTitle, a)))
                {
                    return $"Plate belongs to {rdwBrand} {rdwModel} (doesn't match ad title!)";
                }
            }
        }

        // Also check if the title mentions a distinctive RDW model token (e.g. "Golf 1.4 TSI" without writing "Volkswagen")
        bool modelMatches = false;
        if (!brandMatches && !string.IsNullOrWhiteSpace(rdwModel))
        {
            foreach (string token in rdwModel.ToLowerInvariant().Split(new[] { ' ', '-', '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (token.Length < 3 || GenericModelTokens.Contains(token) || token.All(c => char.IsDigit(c) || c == '.'))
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
        return new RdwVehicleInfo
        {
            Plate = src.Plate,
            Brand = src.Brand,
            Model = src.Model,
            FirstRegistration = src.FirstRegistration,
            ApkExpiry = src.ApkExpiry,
            ApkExpired = src.ApkExpired,
            Insured = src.Insured,
            OdometerJudgment = src.OdometerJudgment,
            Fuel = src.Fuel,
            WaitingForInspection = src.WaitingForInspection,
            Exported = src.Exported,
            TitleMismatchWarning = CheckTitleAgainstRdw(adTitle, src.Brand, src.Model)
        };
    }
}
