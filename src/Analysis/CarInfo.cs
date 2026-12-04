using System.Globalization;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

public static class CarInfo
{
    private static readonly string[] YearKeys = { "constructionYear", "year", "bouwjaar", "modelYear" };
    private static readonly string[] MileageKeys = { "mileage", "kilometerstand", "kmStand", "odometer" };
    private static readonly string[] FuelKeys = { "fuel", "brandstof", "fuelType" };
    private static readonly string[] GearboxKeys = { "transmission", "gearbox", "transmissie", "versnellingsbak" };
    private static readonly string[] PlateKeys = { "licensePlate", "kenteken", "plate" };

    private static readonly Regex DigitsRegex = new Regex(@"\d+", RegexOptions.Compiled);

    public static string FormatNumber(int value)
    {
        return value.ToString("#,0", CultureInfo.InvariantCulture).Replace(',', '.');
    }

    public static string GetAttribute(Listing ad, params string[] keys)
    {
        foreach (string key in keys)
        {
            if (ad.Attributes.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return "";
    }

    public static int GetYear(Listing ad)
    {
        string raw = GetAttribute(ad, YearKeys);
        if (raw == "")
        {
            return 0;
        }

        Match m = Regex.Match(raw, @"\b(19[5-9]\d|20[0-3]\d)\b");
        if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int year))
        {
            return year;
        }

        return 0;
    }

    public static int GetMileage(Listing ad)
    {
        string raw = GetAttribute(ad, MileageKeys);
        if (raw == "")
        {
            return -1;
        }

        // Strip thousand separators (dots/commas/spaces) and units like "km"
        string cleaned = raw.Replace(".", "").Replace(",", "").Replace(" ", "");
        Match m = DigitsRegex.Match(cleaned);
        if (m.Success && int.TryParse(m.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int km) && km >= 0)
        {
            return km;
        }

        return -1;
    }

    public static string GetFuel(Listing ad) => GetAttribute(ad, FuelKeys);

    public static string GetGearbox(Listing ad) => GetAttribute(ad, GearboxKeys);

    public static string GetPlateFromAttributes(Listing ad) => GetAttribute(ad, PlateKeys);

    public static bool HasCarAttributes(Listing ad)
    {
        return GetYear(ad) > 0 || GetMileage(ad) >= 0 || GetFuel(ad) != "" || GetGearbox(ad) != "";
    }

    public static bool IsCarListing(Listing ad, SearchRule? rule = null)
    {
        if (rule != null && (rule.Category == "91" || rule.MaxMileage > 0 || rule.MinYear > 0 ||
                             !string.IsNullOrWhiteSpace(rule.Fuel) || !string.IsNullOrWhiteSpace(rule.Gearbox)))
        {
            return true;
        }

        if (ad.CategoryId == 91)
        {
            return true;
        }

        return HasCarAttributes(ad);
    }

    public static bool MatchesFuel(string actual, string wanted)
    {
        if (string.IsNullOrWhiteSpace(wanted) || string.IsNullOrWhiteSpace(actual))
        {
            return true;
        }

        string a = actual.Trim().ToLowerInvariant();
        string w = wanted.Trim().ToLowerInvariant();

        if (a == w)
        {
            return true;
        }

        string normW = w switch
        {
            "petrol" or "gasoline" => "benzine",
            "hybrid" or "phev" => "hybride",
            "electric" or "ev" or "electro" => "elektrisch",
            _ => w
        };

        bool actualIsHybrid = a.Contains("hybride", StringComparison.Ordinal) || a.Contains("hybrid", StringComparison.Ordinal);
        if (normW == "hybride")
        {
            return actualIsHybrid;
        }

        // Don't match "Hybride (elektrisch/benzine)" when the user specifically wants plain "benzine" or "elektrisch"
        if (actualIsHybrid && (normW == "benzine" || normW == "elektrisch" || normW == "diesel"))
        {
            return false;
        }

        return a.Contains(normW, StringComparison.Ordinal);
    }

    public static bool MatchesGearbox(string actual, string wanted)
    {
        if (string.IsNullOrWhiteSpace(wanted) || string.IsNullOrWhiteSpace(actual))
        {
            return true;
        }

        string a = actual.Trim().ToLowerInvariant();
        string w = wanted.Trim().ToLowerInvariant();

        if (a == w)
        {
            return true;
        }

        bool wantManual = w is "handgeschakeld" or "hand" or "manual" or "schakel";
        bool wantAuto = w is "automaat" or "auto" or "automatic" or "automatisch";

        bool actualManual = a.Contains("hand", StringComparison.Ordinal) || a.Contains("manual", StringComparison.Ordinal) || a.Contains("schakel", StringComparison.Ordinal);
        bool actualAuto = a.Contains("automaat", StringComparison.Ordinal) || a.Contains("automat", StringComparison.Ordinal) || a.Contains("dsg", StringComparison.Ordinal) || a.Contains("cvt", StringComparison.Ordinal);

        if (wantManual) return actualManual;
        if (wantAuto) return actualAuto;

        return a.Contains(w, StringComparison.Ordinal);
    }

    // Returns empty string if listing passes all car filters, or a clear skip reason.
    public static string CheckFilters(Listing ad, SearchRule rule)
    {
        if (rule.MaxMileage > 0)
        {
            int mileage = GetMileage(ad);
            if (mileage > 0 && mileage > rule.MaxMileage)
            {
                return $"mileage {FormatNumber(mileage)} > max {FormatNumber(rule.MaxMileage)}";
            }
        }

        if (rule.MinYear > 0)
        {
            int year = GetYear(ad);
            if (year > 0 && year < rule.MinYear)
            {
                return $"year {year} < min {rule.MinYear}";
            }
        }

        if (!string.IsNullOrWhiteSpace(rule.Fuel))
        {
            string fuel = GetFuel(ad);
            if (fuel != "" && !MatchesFuel(fuel, rule.Fuel))
            {
                return $"fuel {fuel} != {rule.Fuel}";
            }
        }

        if (!string.IsNullOrWhiteSpace(rule.Gearbox))
        {
            string gearbox = GetGearbox(ad);
            if (gearbox != "" && !MatchesGearbox(gearbox, rule.Gearbox))
            {
                return $"gearbox {gearbox} != {rule.Gearbox}";
            }
        }

        return "";
    }

    // Formats: "🚗 2014 · 145.000 km · Benzine · Handgeschakeld" (or "" if no car attributes).
    public static string FormatSummaryLine(Listing ad)
    {
        List<string> parts = new List<string>();
        int year = GetYear(ad);
        if (year > 0)
        {
            parts.Add(year.ToString(CultureInfo.InvariantCulture));
        }

        int mileage = GetMileage(ad);
        if (mileage >= 0)
        {
            parts.Add($"{FormatNumber(mileage)} km");
        }

        string fuel = GetFuel(ad);
        if (fuel != "")
        {
            parts.Add(fuel);
        }

        string gearbox = GetGearbox(ad);
        if (gearbox != "")
        {
            parts.Add(gearbox);
        }

        return parts.Count > 0 ? "🚗 " + string.Join(" · ", parts) : "";
    }
}
