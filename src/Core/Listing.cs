using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

public class RdwVehicleInfo
{
    public string Plate { get; set; } = "";
    public string Brand { get; set; } = "";
    public string Model { get; set; } = "";
    public string FirstRegistration { get; set; } = "";
    public string ApkExpiry { get; set; } = "";
    public bool ApkExpired { get; set; }
    public string Insured { get; set; } = "";
    public string OdometerJudgment { get; set; } = "";
    public string Fuel { get; set; } = "";
    public bool WaitingForInspection { get; set; }
    public bool Exported { get; set; }
    public string TitleMismatchWarning { get; set; } = "";
}

public class Listing
{
    public string Source { get; set; } = "Marktplaats";
    public string Title { get; set; } = "";
    public string Id { get; set; } = "";
    public string PhotoHash { get; set; } = "";
    public string PriceText { get; set; } = "";
    public double Price { get; set; } = 0;
    public double EstimatedShipping { get; set; } = 0;
    public double? EstimatedProfit { get; set; }
    public string City { get; set; } = "";
    public string CountryCode { get; set; } = "";
    public int DistanceKm { get; set; } = -1;
    public bool CanShip { get; set; } = false;
    public string Date { get; set; } = "";
    public string Link { get; set; } = "";
    public string Description { get; set; } = "";
    public string Photo { get; set; } = "";
    public List<string> PhotoUrls { get; set; } = new List<string>();
    public bool IsBumped { get; set; } = false;
    public string Condition { get; set; } = "";
    public string Delivery { get; set; } = "";
    public string SellerName { get; set; } = "";
    private bool sellerVerified = false;
    public bool SellerVerified
    {
        get => sellerVerified;
        set
        {
            sellerVerified = value;
            SellerVerificationKnown = true;
        }
    }
    public bool SellerVerificationKnown { get; set; } = false;
    public bool SellerProfileCached { get; set; } = false;
    public int PhotoCount { get; set; } = 0;
    public string MatchedVia { get; set; } = "";
    public string MatchedAlias { get; set; } = "";
    public string MatchedSearch { get; set; } = "";
    public string MatchedSearchKey { get; set; } = "";
    public string CrossCategoryAlternateRule { get; set; } = "";
    public int CrossCategorySourceId { get; set; } = 0;
    public List<string> MatchedRuleKeys { get; set; } = new List<string>();
    public string PriceType { get; set; } = "";
    public int Views { get; set; } = -1;
    public int Saves { get; set; } = -1;
    public DateTime PostedAt { get; set; } = DateTime.MinValue;
    public DateTime PostedAtUtc { get; set; } = DateTime.MinValue;
    public int BidCount { get; set; } = 0;
    public double HighestBid { get; set; } = 0;
    public int SellerYears { get; set; } = -1;
    public double SellerRating { get; set; } = -1;
    public int SellerReviewCount { get; set; } = -1;
    public string SellerType { get; set; } = "";
    public bool HasWebsiteLink { get; set; } = false;
    public bool LikelyBusiness { get; set; } = false;
    public double OldPrice { get; set; } = 0;
    public double MentionedPrice { get; set; } = 0;
    public string Hint { get; set; } = "";
    public string HintQuestion { get; set; } = "";
    public double TypicalPrice { get; set; } = 0;
    public int TypicalCount { get; set; } = 0;
    public string TypicalVariantLabel { get; set; } = "";
    public double CatalogNormalPrice { get; set; } = 0;
    public string CatalogProductName { get; set; } = "";
    public int CatalogSampleCount { get; set; } = 0;
    public bool CatalogIsFallback { get; set; } = false;
    public DealGrade DealGrade { get; set; } = DealGrade.None;
    public DealGrade PriceDealGrade { get; set; } = DealGrade.None;
    public double DealPctUnder { get; set; } = 0;
    public double DealSavingEuros { get; set; } = 0;
    public string DealGradeReason { get; set; } = "";
    public string SellerRiskWarning { get; set; } = "";
    public bool SellerDataKnown => SellerYears >= 0 || SellerReviewCount >= 0 || SellerRating >= 0 || SellerVerificationKnown;
    public string BundleValuationSummary { get; set; } = "";
    public bool LowPriorityAccessory { get; set; } = false;
    public string LowPriorityReason { get; set; } = "";
    public string LikelyRepostLinkId { get; set; } = "";
    public bool IsLikelyRepostSilent { get; set; } = false;
    public double EstimatedRepairCost { get; set; } = 0;
    public string RepairCostSummary { get; set; } = "";
    public int BatteryHealthPct { get; set; } = -1;
    public double BatteryPenalty { get; set; } = 0;
    public double ComputedMaxBuy { get; set; } = 0;
    public bool IsStockPhoto { get; set; } = false;
    public string StockPhotoWarning { get; set; } = "";
    public string RedFlagLine { get; set; } = "";
    public string LiquidityNote { get; set; } = "";
    public string RepostInfo { get; set; } = "";
    public bool CrossSellerRepost { get; set; } = false;
    public int CategoryId { get; set; } = 0;
    public string CategoryName { get; set; } = "";
    public string FaultReason { get; set; } = "";
    public string ScamWarning { get; set; } = "";
    public string BonusInfo { get; set; } = "";
    public string FarPickupNotice { get; set; } = "";
    public string SafetyOldPostNote { get; set; } = "";
    public bool IsAuction { get; set; } = false;
    public DateTime AuctionEndsAtUtc { get; set; } = DateTime.MinValue;
    public bool OverBudget { get; set; } = false;
    public double UserBudget { get; set; } = 0;
    public string AiVerdict { get; set; } = "";
    public string AiReason { get; set; } = "";
    public string AiResale { get; set; } = "";
    public string AiMaxBid { get; set; } = "";
    public string AiPlate { get; set; } = "";
    public string AiOpener { get; set; } = "";
    public string AiLimitNote { get; set; } = "";
    public string LaptopKeyboardEra { get; set; } = ""; // "new" | "mid" | "old" | "unknown"
    public string LaptopKeyboardCue { get; set; } = ""; // e.g. "Copilot key", "Win11 key", "Win10 key"
    public string FoundVia { get; set; } = "";
    public bool IsPushedUp { get; set; } = false;
    public bool PageDetailsLoaded { get; set; } = false;
    public bool IsReserved { get; set; } = false;
    public bool IsNotFound { get; set; } = false;
    public bool UsedFallbackParse { get; set; } = false;
    public string FallbackParseNote { get; set; } = "";

    // All Marktplaats attributes stored raw for cars and future category filters
    public Dictionary<string, string> Attributes { get; set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    // Parsed car metadata (populated from Attributes or title/description)
    public int CarYear { get; set; } = 0;
    public int CarMileageKm { get; set; } = -1;
    public string CarFuel { get; set; } = "";
    public string CarGearbox { get; set; } = "";
    public string LicensePlate { get; set; } = "";
    public RdwVehicleInfo? RdwInfo { get; set; }

    private static readonly object LoggedAttrKeysLock = new object();
    private static readonly HashSet<string> LoggedAttrKeyCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex YearRegex = new Regex(@"\b(19[5-9]\d|20[0-3]\d)\b", RegexOptions.Compiled);

    public static string FormatEuro(double amount)
    {
        long cents = (long)Math.Round(amount * 100);
        if (cents % 100 == 0)
        {
            return "€" + (cents / 100).ToString(CultureInfo.InvariantCulture);
        }

        return "€" + (cents / 100.0).ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static long TryReadCents(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement el))
        {
            return 0;
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long num))
        {
            return Math.Max(0, num);
        }

        if (el.ValueKind == JsonValueKind.String &&
            long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
        {
            return Math.Max(0, parsed);
        }

        return 0;
    }

    private static string ReadStr(JsonElement obj, string propertyName, string fallback = "")
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement el) || el.ValueKind != JsonValueKind.String)
        {
            return fallback;
        }

        return el.GetString() ?? fallback;
    }

    public static Listing FromJson(JsonElement json)
    {
        Listing ad = new Listing();

        ad.Id = ReadStr(json, "itemId");
        ad.Title = ReadStr(json, "title");
        ad.Description = ReadStr(json, "description");

        if (json.TryGetProperty("categoryId", out JsonElement categoryElement) &&
            categoryElement.ValueKind == JsonValueKind.Number &&
            categoryElement.TryGetInt32(out int categoryId))
        {
            ad.CategoryId = categoryId;
        }

        string priority = ReadStr(json, "priorityProduct", "NONE");
        ad.IsBumped = !string.IsNullOrWhiteSpace(priority) && !priority.Equals("NONE", StringComparison.OrdinalIgnoreCase);

        if (json.TryGetProperty("traits", out JsonElement traits) && traits.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement trait in traits.EnumerateArray())
            {
                if (trait.ValueKind == JsonValueKind.String && trait.GetString() == "URL")
                {
                    ad.HasWebsiteLink = true;
                }
            }
        }

        if (json.TryGetProperty("priceInfo", out JsonElement priceInfo) && priceInfo.ValueKind == JsonValueKind.Object)
        {
            long priceCents = TryReadCents(priceInfo, "priceCents");
            string priceType = ReadStr(priceInfo, "priceType");

            ad.Price = priceCents / 100.0;
            ad.PriceType = priceType;
            ad.PriceText = FormatEuro(ad.Price);

            if (priceType == "FAST_BID")
            {
                ad.Price = 0;
                ad.PriceText = "Bieden";
            }
            else if (priceType == "MIN_BID" && ad.Price == 0)
            {
                ad.PriceText = "Bieden";
            }
            else if (priceType == "MIN_BID")
            {
                ad.PriceText = $"Bieden vanaf {FormatEuro(ad.Price)}";
            }
            else if (priceType == "FREE")
            {
                ad.Price = 0;
                ad.PriceText = "Gratis";
            }
            else if (priceType == "SEE_DESCRIPTION")
            {
                ad.Price = 0;
                ad.PriceText = "Zie omschrijving";
            }
            else if (priceType == "NOTK")
            {
                ad.Price = 0;
                ad.PriceText = "N.o.t.k.";
            }
            else if (priceType == "RESERVED")
            {
                ad.IsReserved = true;
                ad.PriceText = ad.Price > 0 ? FormatEuro(ad.Price) : "Gereserveerd";
            }
        }

        ad.City = "Onbekend";
        if (json.TryGetProperty("location", out JsonElement location) && location.ValueKind == JsonValueKind.Object)
        {
            if (location.TryGetProperty("distanceMeters", out JsonElement distanceElement) &&
                distanceElement.ValueKind == JsonValueKind.Number &&
                distanceElement.TryGetInt32(out int distanceMeters))
            {
                ad.DistanceKm = distanceMeters >= 0 ? distanceMeters / 1000 : -1;
            }

            string city = ReadStr(location, "cityName");
            if (!string.IsNullOrWhiteSpace(city))
            {
                ad.City = city;
            }
        }

        if (json.TryGetProperty("sellerInformation", out JsonElement seller) && seller.ValueKind == JsonValueKind.Object)
        {
            ad.SellerName = ReadStr(seller, "sellerName");

            if (seller.TryGetProperty("isVerified", out JsonElement verifiedElement) &&
                (verifiedElement.ValueKind == JsonValueKind.True || verifiedElement.ValueKind == JsonValueKind.False))
            {
                ad.SellerVerified = verifiedElement.GetBoolean();
            }
        }

        ad.Date = ReadStr(json, "date");
        if (ad.Date != "" && DateTimeOffset.TryParse(ad.Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset parsedListingDate))
        {
            ad.PostedAtUtc = parsedListingDate.UtcDateTime;
            ad.PostedAt = parsedListingDate.LocalDateTime;
        }
        ad.Link = ReadStr(json, "vipUrl");

        void ParseAttributeArray(JsonElement arr)
        {
            foreach (JsonElement attribute in arr.EnumerateArray())
            {
                if (attribute.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string key = ReadStr(attribute, "key");
                string value = ReadStr(attribute, "value");
                if (value == "" && attribute.TryGetProperty("value", out JsonElement rawVal) && rawVal.ValueKind == JsonValueKind.Number)
                {
                    value = rawVal.GetRawText();
                }

                if (key != "" && value != "")
                {
                    ad.Attributes[key] = value;
                }

                if (key.Equals("delivery", StringComparison.OrdinalIgnoreCase) && value != "")
                {
                    ad.Delivery = value;
                    if (value.Contains("Verzenden", StringComparison.OrdinalIgnoreCase))
                    {
                        ad.CanShip = true;
                    }
                }
                else if (key.Equals("condition", StringComparison.OrdinalIgnoreCase) && value != "")
                {
                    ad.Condition = value;
                }
            }
        }

        if (json.TryGetProperty("attributes", out JsonElement attributes) && attributes.ValueKind == JsonValueKind.Array)
        {
            ParseAttributeArray(attributes);
        }

        if (json.TryGetProperty("extendedAttributes", out JsonElement extAttrs) && extAttrs.ValueKind == JsonValueKind.Array)
        {
            ParseAttributeArray(extAttrs);
        }

        if (ad.Attributes.Count > 0)
        {
            ad.PopulateCarFieldsFromAttributes();
            LogAttributeKeysOnce(ad.CategoryId, ad.Attributes.Keys);
        }

        if (json.TryGetProperty("imageUrls", out JsonElement images) &&
            images.ValueKind == JsonValueKind.Array &&
            images.GetArrayLength() > 0)
        {
            ad.PhotoCount = images.GetArrayLength();
            int limit = Math.Min(3, ad.PhotoCount);
            for (int i = 0; i < limit; i++)
            {
                if (images[i].ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                string rawPhoto = images[i].GetString() ?? "";
                if (rawPhoto != "")
                {
                    string normalized = rawPhoto.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                        ? rawPhoto
                        : (rawPhoto.StartsWith("//", StringComparison.Ordinal) ? "https:" + rawPhoto : "https://" + rawPhoto.TrimStart('/'));
                    normalized = normalized.Replace("$_82", "$_85");
                    ad.PhotoUrls.Add(normalized);
                }
            }

            if (ad.PhotoUrls.Count > 0)
            {
                ad.Photo = ad.PhotoUrls[0];
            }
        }

        return ad;
    }

    public void PopulateCarFieldsFromAttributes()
    {
        if (TryGetAnyAttr(out string yearVal, "constructionYear", "bouwjaar", "year", "modelYear"))
        {
            Match ym = YearRegex.Match(yearVal);
            if (ym.Success && int.TryParse(ym.Groups[1].Value, out int y))
            {
                CarYear = y;
            }
        }

        if (TryGetAnyAttr(out string kmVal, "mileage", "kilometerstand", "kmStand", "odometer", "kilometers"))
        {
            string digitsOnly = new string(kmVal.Where(char.IsDigit).ToArray());
            if (digitsOnly.Length > 0 && int.TryParse(digitsOnly, NumberStyles.Integer, CultureInfo.InvariantCulture, out int miles) && miles >= 0)
            {
                CarMileageKm = miles;
            }
        }

        if (TryGetAnyAttr(out string fuelVal, "fuel", "brandstof", "fuelType"))
        {
            CarFuel = fuelVal.Trim();
        }

        if (TryGetAnyAttr(out string gearVal, "transmission", "transmissie", "gearbox", "versnellingsbak"))
        {
            CarGearbox = gearVal.Trim();
        }

        if (TryGetAnyAttr(out string plateVal, "kenteken", "licensePlate", "license_plate", "plate"))
        {
            string norm = RdwLookup.NormalizePlate(plateVal);
            if (RdwLookup.IsValidDutchPlate(norm))
            {
                LicensePlate = RdwLookup.FormatPlate(norm);
            }
        }
    }

    public bool HasCarInfo => CarYear > 0 || CarMileageKm >= 0 || CarFuel != "" || CarGearbox != "" || LicensePlate != "" || RdwInfo != null;

    public string FormatCarSummaryLine()
    {
        List<string> parts = new List<string>();
        if (CarYear > 0) parts.Add(CarYear.ToString(CultureInfo.InvariantCulture));
        if (CarMileageKm >= 0)
        {
            parts.Add(CarMileageKm.ToString("#,0", CultureInfo.GetCultureInfo("nl-NL")) + " km");
        }
        if (CarFuel != "") parts.Add(CarFuel);
        if (CarGearbox != "") parts.Add(CarGearbox);
        return parts.Count > 0 ? "🚗 " + string.Join(" · ", parts) : "";
    }

    private bool TryGetAnyAttr(out string value, params string[] keys)
    {
        foreach (string k in keys)
        {
            if (Attributes.TryGetValue(k, out string? found) && !string.IsNullOrWhiteSpace(found))
            {
                value = found;
                return true;
            }
        }

        value = "";
        return false;
    }

    private static void LogAttributeKeysOnce(int categoryId, IEnumerable<string> keys)
    {
        List<string> keyList = keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        if (keyList.Count == 0)
        {
            return;
        }

        string sig = $"{categoryId}:{string.Join(",", keyList)}";
        lock (LoggedAttrKeysLock)
        {
            if (!LoggedAttrKeyCategories.Add(sig))
            {
                return;
            }
            if (LoggedAttrKeyCategories.Count > 100)
            {
                return;
            }
        }

        // Only log when interesting attributes beyond basic condition/delivery appear
        if (keyList.Any(k => !k.Equals("delivery", StringComparison.OrdinalIgnoreCase) &&
                             !k.Equals("condition", StringComparison.OrdinalIgnoreCase)))
        {
            BotLog.Write($"Discovered attribute keys (cat {categoryId}): {string.Join(", ", keyList)}");
        }
    }

    // Cached tokenized Title+Description so matching 150 searches against 1 listing doesn't re-split 150 times
    private sealed record SearchTokenCache(string Title, string Desc, char[] Separators, string[] Words, string Squashed);
    private SearchTokenCache? tokenCache;
    private SearchTokenCache? titleCache;
    private SearchTokenCache? descriptionCache;

    internal static (string[] Words, string Squashed) SplitTokens(string text, char[] separators)
    {
        string[] words = text.ToLowerInvariant().Split(separators, StringSplitOptions.RemoveEmptyEntries);
        return (words, string.Concat(words));
    }

    private static (string[] Words, string Squashed) FieldTokens(
        ref SearchTokenCache? field, string text, char[] separators)
    {
        SearchTokenCache? current = Volatile.Read(ref field);
        if (current == null || !ReferenceEquals(current.Title, text) || !ReferenceEquals(current.Separators, separators))
        {
            var (words, squashed) = SplitTokens(text, separators);
            current = new SearchTokenCache(text, "", separators, words, squashed);
            Volatile.Write(ref field, current);
        }
        return (current.Words, current.Squashed);
    }

    internal (string[] Words, string Squashed) GetTitleTokens(char[] separators) =>
        FieldTokens(ref titleCache, Title ?? "", separators);

    internal (string[] Words, string Squashed) GetDescriptionTokens(char[] separators) =>
        FieldTokens(ref descriptionCache, Description ?? "", separators);

    public (string[] Words, string Squashed) GetSearchTokens(char[] separators)
    {
        string t = Title ?? "";
        string d = Description ?? "";
        SearchTokenCache? cached = Volatile.Read(ref tokenCache);
        if (cached != null && ReferenceEquals(cached.Title, t) && ReferenceEquals(cached.Desc, d) &&
            ReferenceEquals(cached.Separators, separators))
        {
            return (cached.Words, cached.Squashed);
        }

        var (titleWords, titleText) = GetTitleTokens(separators);
        var (descWords, descText) = GetDescriptionTokens(separators);
        string[] words = descWords.Length == 0 ? titleWords : [.. titleWords, .. descWords];
        string squashed = titleText + descText;
        Volatile.Write(ref tokenCache, new SearchTokenCache(t, d, separators, words, squashed));
        return (words, squashed);
    }

    // Creates an isolated copy for async multi-user/parallel alert workers so per-evaluation fields never race.
    public Listing Clone()
    {
        Listing copy = (Listing)MemberwiseClone();
        copy.PhotoUrls = PhotoUrls != null ? new List<string>(PhotoUrls) : new List<string>();
        copy.MatchedRuleKeys = MatchedRuleKeys != null ? new List<string>(MatchedRuleKeys) : new List<string>();
        copy.Attributes = Attributes != null
            ? new Dictionary<string, string>(Attributes, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (RdwInfo != null)
        {
            copy.RdwInfo = new RdwVehicleInfo
            {
                Plate = RdwInfo.Plate,
                Brand = RdwInfo.Brand,
                Model = RdwInfo.Model,
                FirstRegistration = RdwInfo.FirstRegistration,
                ApkExpiry = RdwInfo.ApkExpiry,
                ApkExpired = RdwInfo.ApkExpired,
                Insured = RdwInfo.Insured,
                OdometerJudgment = RdwInfo.OdometerJudgment,
                Fuel = RdwInfo.Fuel,
                WaitingForInspection = RdwInfo.WaitingForInspection,
                Exported = RdwInfo.Exported,
                TitleMismatchWarning = RdwInfo.TitleMismatchWarning
            };
        }
        return copy;
    }
}
