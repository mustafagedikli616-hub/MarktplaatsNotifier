using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

public class RdwInfo
{
    public string Plate { get; set; } = "";
    public string FormattedPlate { get; set; } = "";
    public string Brand { get; set; } = "";
    public string Model { get; set; } = "";
    public DateOnly? ApkExpiry { get; set; }
    public int FirstRegistrationYear { get; set; }
    public bool? Insured { get; set; }
    public string OdometerJudgement { get; set; } = "";
}

public class RdwClient
{
    // All 14 official Dutch RDW license plate sidecodes (6 alphanumeric characters)
    private static readonly (Regex Pattern, int[] DashAfter)[] DutchSidecodes =
    {
        (new Regex(@"^[A-Z]{2}\d{4}$", RegexOptions.Compiled), new[] { 2, 4 }),       // 1: XX-99-99
        (new Regex(@"^\d{4}[A-Z]{2}$", RegexOptions.Compiled), new[] { 2, 4 }),       // 2: 99-99-XX
        (new Regex(@"^\d{2}[A-Z]{2}\d{2}$", RegexOptions.Compiled), new[] { 2, 4 }),  // 3: 99-XX-99
        (new Regex(@"^[A-Z]{2}\d{2}[A-Z]{2}$", RegexOptions.Compiled), new[] { 2, 4 }),// 4: XX-99-XX
        (new Regex(@"^[A-Z]{4}\d{2}$", RegexOptions.Compiled), new[] { 2, 4 }),       // 5: XX-XX-99
        (new Regex(@"^\d{2}[A-Z]{4}$", RegexOptions.Compiled), new[] { 2, 4 }),       // 6: 99-XX-XX
        (new Regex(@"^\d{2}[A-Z]{3}\d$", RegexOptions.Compiled), new[] { 2, 5 }),     // 7: 99-XXX-9
        (new Regex(@"^\d[A-Z]{3}\d{2}$", RegexOptions.Compiled), new[] { 1, 4 }),     // 8: 9-XXX-99
        (new Regex(@"^[A-Z]{2}\d{3}[A-Z]$", RegexOptions.Compiled), new[] { 2, 5 }),  // 9: XX-999-X
        (new Regex(@"^[A-Z]\d{3}[A-Z]{2}$", RegexOptions.Compiled), new[] { 1, 4 }),  // 10: X-999-XX
        (new Regex(@"^[A-Z]{3}\d{2}[A-Z]$", RegexOptions.Compiled), new[] { 3, 5 }),  // 11: XXX-99-X
        (new Regex(@"^[A-Z]\d{2}[A-Z]{3}$", RegexOptions.Compiled), new[] { 1, 3 }),  // 12: X-99-XXX
        (new Regex(@"^\d[A-Z]{2}\d{3}$", RegexOptions.Compiled), new[] { 1, 3 }),     // 13: 9-XX-999
        (new Regex(@"^\d{3}[A-Z]{2}\d$", RegexOptions.Compiled), new[] { 3, 5 })      // 14: 999-XX-9
    };

    private static readonly Dictionary<string, string[]> BrandAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["volkswagen"] = new[] { "vw", "volkswagen" },
        ["mercedes-benz"] = new[] { "mercedes", "mercedes-benz", "mercedes benz", "mb" },
        ["mercedes-amg"] = new[] { "mercedes", "amg" },
        ["alfa romeo"] = new[] { "alfa", "alfa romeo" },
        ["land rover"] = new[] { "land rover", "landrover", "range rover" },
        ["citroen"] = new[] { "citroen" },
        ["skoda"] = new[] { "skoda" },
        ["chevrolet"] = new[] { "chevrolet", "chevy" },
        ["mini"] = new[] { "mini", "cooper" },
        ["bmw"] = new[] { "bmw" },
        ["audi"] = new[] { "audi" },
        ["opel"] = new[] { "opel" },
        ["ford"] = new[] { "ford" },
        ["peugeot"] = new[] { "peugeot" },
        ["renault"] = new[] { "renault" },
        ["toyota"] = new[] { "toyota" },
        ["volvo"] = new[] { "volvo" },
        ["hyundai"] = new[] { "hyundai" },
        ["kia"] = new[] { "kia" },
        ["mazda"] = new[] { "mazda" },
        ["nissan"] = new[] { "nissan" },
        ["honda"] = new[] { "honda" },
        ["seat"] = new[] { "seat" },
        ["fiat"] = new[] { "fiat" },
        ["suzuki"] = new[] { "suzuki" },
        ["mitsubishi"] = new[] { "mitsubishi" },
        ["porsche"] = new[] { "porsche" },
        ["tesla"] = new[] { "tesla" },
        ["dacia"] = new[] { "dacia" },
        ["lexus"] = new[] { "lexus" },
        ["subaru"] = new[] { "subaru" },
        ["jaguar"] = new[] { "jaguar" },
        ["jeep"] = new[] { "jeep" },
        ["smart"] = new[] { "smart" },
        ["saab"] = new[] { "saab" },
        ["daihatsu"] = new[] { "daihatsu" },
        ["lancia"] = new[] { "lancia" },
        ["cupra"] = new[] { "cupra" },
        ["polestar"] = new[] { "polestar" },
        ["byd"] = new[] { "byd" },
        ["mg"] = new[] { "mg" }
    };

    private readonly ConcurrentDictionary<string, RdwInfo?> cache = new(StringComparer.OrdinalIgnoreCase);

    public static bool TryNormalizeDutchPlate(string? raw, out string cleanPlate, out string formattedPlate)
    {
        cleanPlate = "";
        formattedPlate = "";

        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        if (trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("n/a", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("unknown", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string clean = Regex.Replace(trimmed.ToUpperInvariant(), @"[^A-Z0-9]", "");
        if (clean.Length != 6)
        {
            return false;
        }

        foreach (var (pattern, dashes) in DutchSidecodes)
        {
            if (pattern.IsMatch(clean))
            {
                cleanPlate = clean;
                formattedPlate = $"{clean.Substring(0, dashes[0])}-{clean.Substring(dashes[0], dashes[1] - dashes[0])}-{clean.Substring(dashes[1])}";
                return true;
            }
        }

        return false;
    }

    public async Task<RdwInfo?> LookupAsync(HttpClient client, string rawPlate)
    {
        if (!TryNormalizeDutchPlate(rawPlate, out string cleanPlate, out string formattedPlate))
        {
            return null;
        }

        if (cache.TryGetValue(cleanPlate, out RdwInfo? cached))
        {
            return cached;
        }

        try
        {
            string url = $"https://opendata.rdw.nl/resource/m9d7-ebf2.json?kenteken={Uri.EscapeDataString(cleanPlate)}";
            using HttpResponseMessage resp = await client.GetAsync(url);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            string json = await resp.Content.ReadAsStringAsync();
            RdwInfo? info = ParseResponseJson(json, cleanPlate, formattedPlate);
            if (cache.Count > 2000)
            {
                cache.Clear();
            }
            cache[cleanPlate] = info;
            return info;
        }
        catch (Exception ex)
        {
            BotLog.Write($"RDW lookup failed for '{formattedPlate}': {ex.Message}");
            return null;
        }
    }

    public static RdwInfo? ParseResponseJson(string json, string cleanPlate, string formattedPlate)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            {
                return null;
            }

            JsonElement row = doc.RootElement[0];
            if (row.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string brand = ReadProp(row, "merk");
            string model = ReadProp(row, "handelsbenaming");
            string apkRaw = ReadProp(row, "vervaldatum_apk");
            string firstRegRaw = ReadProp(row, "datum_eerste_toelating");
            string insuredRaw = ReadProp(row, "wam_verzekerd");
            string odometerRaw = ReadProp(row, "tellerstandoordeel");

            DateOnly? apk = TryParseRdwDate(apkRaw);
            int firstRegYear = 0;
            if (firstRegRaw.Length >= 4 &&
                int.TryParse(firstRegRaw.Substring(0, 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out int yr) &&
                yr >= 1950 && yr <= 2100)
            {
                firstRegYear = yr;
            }

            bool? insured = null;
            if (insuredRaw.Equals("Ja", StringComparison.OrdinalIgnoreCase) ||
                insuredRaw.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                insured = true;
            }
            else if (insuredRaw.Equals("Nee", StringComparison.OrdinalIgnoreCase) ||
                     insuredRaw.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                insured = false;
            }

            return new RdwInfo
            {
                Plate = cleanPlate,
                FormattedPlate = formattedPlate,
                Brand = brand,
                Model = model,
                ApkExpiry = apk,
                FirstRegistrationYear = firstRegYear,
                Insured = insured,
                OdometerJudgement = odometerRaw
            };
        }
        catch
        {
            return null;
        }
    }

    public static bool MatchesTitle(RdwInfo info, string listingTitle)
    {
        if (string.IsNullOrWhiteSpace(listingTitle))
        {
            return true;
        }

        string normTitle = NormalizeText(listingTitle);
        string normBrand = NormalizeText(info.Brand);
        string normModel = NormalizeText(info.Model);

        if (normBrand == "" && normModel == "")
        {
            return true;
        }

        // Check whether RDW brand matches the listing title
        bool brandMatches = BrandMatchesText(normBrand, normTitle);

        // If title explicitly names a DIFFERENT known brand, it's a mismatch
        if (!brandMatches && normBrand != "")
        {
            foreach (var kv in BrandAliases)
            {
                if (BrandKeyMatches(kv.Key, normBrand))
                {
                    continue;
                }

                foreach (string alias in kv.Value)
                {
                    if (ContainsWord(normTitle, alias))
                    {
                        return false;
                    }
                }
            }
        }

        if (brandMatches)
        {
            return true;
        }

        // Allow titles that omit the brand and name the model (e.g. "Golf 7 1.4 TSI")
        if (normModel != "")
        {
            string[] modelTokens = normModel.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            foreach (string token in modelTokens)
            {
                if (token.Length >= 2 && ContainsWord(normTitle, token))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static string FormatAlertLine(RdwInfo info, DateOnly? today = null)
    {
        List<string> parts = new List<string>();
        DateOnly now = today ?? DateOnly.FromDateTime(DateTime.Now);

        if (info.ApkExpiry.HasValue)
        {
            string mmYyyy = info.ApkExpiry.Value.ToString("MM-yyyy", CultureInfo.InvariantCulture);
            parts.Add(info.ApkExpiry.Value < now ? $"APK expired {mmYyyy} ⚠️" : $"APK until {mmYyyy}");
        }

        if (info.FirstRegistrationYear > 0)
        {
            parts.Add(info.FirstRegistrationYear.ToString(CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrWhiteSpace(info.OdometerJudgement))
        {
            string judge = info.OdometerJudgement.Trim().ToLowerInvariant();
            if (judge == "logisch")
            {
                parts.Add("odometer: logical ✅");
            }
            else if (judge == "onlogisch")
            {
                parts.Add("odometer: illogical ⚠️");
            }
            else if (judge.Contains("geen oordeel", StringComparison.Ordinal))
            {
                parts.Add("odometer: no judgement");
            }
            else
            {
                parts.Add($"odometer: {info.OdometerJudgement.Trim()}");
            }
        }

        if (info.Insured == false)
        {
            parts.Add("uninsured ⚠️");
        }

        if (parts.Count == 0)
        {
            return "";
        }

        return "🔎 RDW: " + string.Join(" · ", parts);
    }

    public static string FormatMismatchWarning(RdwInfo info, string listingTitle)
    {
        if (MatchesTitle(info, listingTitle))
        {
            return "";
        }

        string car = $"{info.Brand} {info.Model}".Trim();
        return $"RDW mismatch ({info.FormattedPlate} is {car}) — possible misread or fishy listing";
    }

    private static bool BrandMatchesText(string normBrand, string normTitle)
    {
        if (normBrand == "")
        {
            return false;
        }

        if (ContainsWord(normTitle, normBrand))
        {
            return true;
        }

        foreach (var kv in BrandAliases)
        {
            if (BrandKeyMatches(kv.Key, normBrand))
            {
                foreach (string alias in kv.Value)
                {
                    if (ContainsWord(normTitle, alias))
                    {
                        return true;
                    }
                }
            }
        }

        string firstWord = normBrand.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return firstWord.Length >= 3 && ContainsWord(normTitle, firstWord);
    }

    private static bool BrandKeyMatches(string key, string normBrand)
    {
        string normKey = NormalizeText(key);
        return normBrand == normKey || normBrand.StartsWith(normKey + " ", StringComparison.Ordinal);
    }

    private static bool ContainsWord(string text, string word)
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

    private static string NormalizeText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        string decomposed = text.Normalize(NormalizationForm.FormD);
        StringBuilder sb = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }
            sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }

        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    private static DateOnly? TryParseRdwDate(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string clean = raw.Trim();
        if (clean.Length >= 8 && DateOnly.TryParseExact(clean.Substring(0, 8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly d1))
        {
            return d1;
        }

        if (clean.Length >= 10 && DateOnly.TryParseExact(clean.Substring(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly d2))
        {
            return d2;
        }

        return null;
    }

    private static string ReadProp(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement el) || el.ValueKind != JsonValueKind.String)
        {
            return "";
        }

        return (el.GetString() ?? "").Trim();
    }
}
