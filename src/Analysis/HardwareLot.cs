using System.Globalization;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

public enum LotPriceBasis
{
    Unknown = 0,
    Total = 1,
    PerUnit = 2,
    SeparateItems = 3,
    Bid = 4
}

// Keep variable quantities/conditions out of individual-product price pools.
// Count only units named in the listing, never RAM sizes or a model number.
// Distinguishes total price, per-unit price, separate item prices, bid, and unknown price basis (#30).
public sealed record HardwareLot(
    string Kind,
    int Count,
    bool PerUnit,
    string Capacities,
    LotPriceBasis PriceBasis = LotPriceBasis.Unknown,
    IReadOnlyList<double>? SeparateItemPrices = null)
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant;
    private const string Device = @"(?:laptops?|notebooks?|macbooks?|thinkpads?|latitudes?|elitebooks?|probooks?|desktops?|pc(?:['’]?s)?|computers?|workstations?|mini[ -]?pc(?:['’]?s)?|optiplex)";
    private const string Storage = @"(?:ssd(?:['’]?s)?|nvme(?:['’]?s)?|schijven)";
    private const string Prefix = @"\b(?:(?<n>[2-9]|[1-9]\d)\s*[x×](?!\s*(?:hdmi|usb(?:-?c)?|displayport|dp|vga|dvi|thunderbolt|tb[34]|lan|ethernet|rj45|audio|jack|m\.?2|nvme|sata|pcie|pci-?e|ram|ddr[345]|sodimm|so-dimm|dimm|slots?|fans?|ventilator|a?rgb|pwm|speakers?|mic|camera|webcam|sim|sd|watt|ghz|mhz|khz|hz|mm|cm|inch|cores?|threads?|cpu|gpu|2\.5gbe?|10gbe?|4k|fhd|qhd)\b)\s*|(?<n>[2-9]|[1-9]\d)\s+(?=(?:gebruikte\s+)?(?:laptops|notebooks|desktops|computers|pc['’]?s|ssd['’]?s)\b)|(?:partij(?:tje)?|bundel|meerdere|lot|set van|collectie)\s+(?:van\s+)?(?:(?<n>[2-9]|[1-9]\d)\s*[x×]?\s*)?)";
    private static readonly Regex Units = new(
        Prefix + @"(?:[\p{L}\d.-]+\s+){0,4}?(?:(?<pc>" + Device + ")|(?<ssd>" + Storage + @"))\b", Options);
    private static readonly Regex DeviceName = new(@"\b" + Device + @"\b", Options);
    private static readonly Regex StorageName = new(@"\b" + Storage + @"\b", Options);
    private static readonly Regex Capacity = new(@"(?:\b|(?<=\dx)|(?<=\d×))(?:64|120|128|240|250|256|480|500|512|960|1000|1024|2000|2048)\s*GB\b|(?:\b|(?<=\dx)|(?<=\d×))(?:[1248]|16)\s*TB\b", Options);
    private static readonly Regex PerPiece = new(
        @"\b(?:per\s+(?:stuk|stuks|laptop|pc|computer|desktop|mini\s*pc|ssd|schijf|unit|machine)|prijzen?\s+(?:staan\s+|zijn\s+)?per\s+(?:stuk|laptop|pc|unit)|p[./]?\s*st\.?|a\s*stuk|each|apiece)\b", Options);
    private static readonly Regex TotalLotCue = new(
        @"\b(?:alles\s+in\s+(?:1|een|één)\s+koop|in\s+(?:1|een|één)\s+koop|totaalprijs|samen\s+voor|voor\s+alle(?:maal|\s+\d+)?|alle\s+\d+\s+(?:samen|voor)|in\s+totaal|all\s+together|for\s+all)\b", Options);
    private static readonly Regex SeparateOrFromCue = new(
        @"\b(?:vanaf|los\s+te\s+koop|ook\s+los|apart\s+te\s+koop|prijzen?\s+(?:staan\s+)?(?:in\s+(?:de\s+)?)?(?:beschrijving|omschrijving)|individuele\s+prijzen|verschillende\s+prijzen)\b", Options);
    private static readonly Regex EuroPriceToken = new(
        @"(?:€\s*(\d{2,4})(?:[.,]\d{2})?|\b(\d{2,4})\s*(?:euro|eur)\b)", Options);
    private static readonly Regex Collection = new(@"\b(?:laptops|notebooks|macbooks|desktops|computers|pc['’]?s|ssd['’]?s)\b.{0,32}\b(?:collectie|partij(?:tje)?|bundel|lot)\b", Options);
    private static readonly Regex Kit = new(@"\b\d+\s*[x×]\s*(?:ddr[345]\s+)?\d+\s*(?:gb|tb|mm|mhz|w)\b", Options);

    public static bool IsLotKey(string key) => key.StartsWith("lot-", StringComparison.Ordinal);

    public bool AllowsPerUnitDivision => PriceBasis == LotPriceBasis.Total;

    public bool SuppressesLotBonus => PriceBasis is LotPriceBasis.PerUnit or LotPriceBasis.SeparateItems or LotPriceBasis.Unknown or LotPriceBasis.Bid;

    public double? EstimateTotalPrice(Listing ad)
    {
        if (ad.Price <= 0)
        {
            return SeparateItemPrices is { Count: >= 2 } ? Math.Round(SeparateItemPrices.Sum(), 2) : null;
        }
        return PriceBasis switch
        {
            LotPriceBasis.Total => Math.Round(ad.Price, 2),
            LotPriceBasis.PerUnit when Count > 1 => Math.Round(ad.Price * Count, 2),
            LotPriceBasis.SeparateItems when SeparateItemPrices is { Count: >= 2 } => Math.Round(SeparateItemPrices.Sum(), 2),
            _ => null
        };
    }

    public static HardwareLot? Detect(string title, string description = "", string priceType = "")
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        bool pc = DeviceName.IsMatch(title);
        if (!pc && !StorageName.IsMatch(title)) return null;
        Match units = Units.Match(title);
        bool drives = units.Groups["ssd"].Success;
        if (pc && (drives || (units.Success && Kit.IsMatch(units.Value)))) return null;
        string capacities = "";
        if (!pc)
        {
            var sizes = Capacity.Matches(title).Select(x => x.Value.Replace(" ", "").ToUpperInvariant())
                .Distinct().Take(8).ToList();
            if (!units.Success && sizes.Count < 2 && !Collection.IsMatch(title)) return null;
            capacities = string.Join(" + ", sizes);
        }
        else if (!units.Success && !Collection.IsMatch(title))
        {
            return null;
        }

        int.TryParse(units.Groups["n"].Value, out int count);
        string desc = description ?? "";
        string combined = title + "\n" + desc;

        bool hasPerPiece = PerPiece.IsMatch(title) || PerPiece.IsMatch(desc);
        bool hasTotalCue = TotalLotCue.IsMatch(combined);
        bool hasSeparateOrFrom = SeparateOrFromCue.IsMatch(combined);
        List<double> separatePrices = ExtractSeparateItemPrices(desc);

        LotPriceBasis basis;
        if (hasTotalCue && !hasPerPiece)
        {
            basis = LotPriceBasis.Total;
        }
        else if (hasPerPiece)
        {
            basis = LotPriceBasis.PerUnit;
        }
        else if (separatePrices.Count >= 2 && (hasSeparateOrFrom || separatePrices.Distinct().Count() >= 2))
        {
            basis = LotPriceBasis.SeparateItems;
        }
        else if (hasSeparateOrFrom)
        {
            basis = LotPriceBasis.Unknown;
        }
        else if (priceType is "MIN_BID" or "FAST_BID" or "BIDDING")
        {
            basis = LotPriceBasis.Bid;
        }
        else
        {
            basis = LotPriceBasis.Unknown;
        }

        return new HardwareLot(
            pc ? "computers" : "ssd",
            count,
            hasPerPiece,
            capacities,
            basis,
            separatePrices.Count >= 2 ? separatePrices : null);
    }

    private static List<double> ExtractSeparateItemPrices(string description)
    {
        List<double> prices = new List<double>();
        if (string.IsNullOrWhiteSpace(description)) return prices;
        foreach (Match m in EuroPriceToken.Matches(description))
        {
            string raw = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            if (double.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out double val) &&
                val >= 15 && val <= 5000)
            {
                prices.Add(val);
            }
        }
        return prices;
    }

    public VariantInfo Variant => new($"lot-{Kind}-unknown", Kind == "ssd" ? "SSD lot" : "Computer lot", "lot", true);

    public string Notice(Listing ad, bool dutch)
    {
        string count = Count > 1 ? $" ×{Count}" : "";
        string sizes = Capacities == "" ? "" : $" · {Capacities}";
        string label = dutch ? "Partij" : "Lot";
        LotPriceBasis effectiveBasis = PriceBasis;
        if (effectiveBasis == LotPriceBasis.Unknown && (ad.IsAuction || ad.PriceType is "MIN_BID" or "FAST_BID"))
        {
            effectiveBasis = LotPriceBasis.Bid;
        }

        string info;
        if (effectiveBasis == LotPriceBasis.PerUnit || PerUnit)
        {
            if (Count > 1 && ad.Price > 0)
            {
                string totalStr = Listing.FormatEuro(ad.Price * Count);
                info = dutch
                    ? $"prijs per stuk ({totalStr} voor {Count})"
                    : $"per-unit price ({totalStr} for {Count})";
            }
            else
            {
                info = dutch ? "prijs per stuk genoemd" : "per-unit price mentioned";
            }
        }
        else if (effectiveBasis == LotPriceBasis.SeparateItems)
        {
            string list = SeparateItemPrices is { Count: >= 2 }
                ? string.Join(" / ", SeparateItemPrices.Take(4).Select(Listing.FormatEuro))
                : "";
            info = dutch
                ? (list != "" ? $"losse prijzen genoemd ({list})" : "losse prijzen per item")
                : (list != "" ? $"separate item prices ({list})" : "separate prices per item");
        }
        else if (effectiveBasis == LotPriceBasis.Total)
        {
            if (Count > 1 && ad.Price > 0)
            {
                string each = Listing.FormatEuro(ad.Price / Count);
                string total = Listing.FormatEuro(ad.Price);
                info = dutch
                    ? $"{total} totaal ({each}/stuk)"
                    : $"{total} total ({each} each)";
            }
            else if (ad.Price > 0)
            {
                info = dutch ? $"{Listing.FormatEuro(ad.Price)} totaal" : $"{Listing.FormatEuro(ad.Price)} total";
            }
            else
            {
                info = dutch ? "totaalprijs voor de partij" : "total lot price";
            }
        }
        else if (effectiveBasis == LotPriceBasis.Bid)
        {
            info = dutch ? "biedprijs — prijsbasis onbekend, controleer totaal" : "bid price — price basis unclear, confirm total";
        }
        else if (Count > 1 && ad.Price > 0 && !ad.IsAuction && ad.PriceType is "FIXED" or "FIXED_PRICE" &&
                 !SeparateOrFromCue.IsMatch((ad.Title ?? "") + "\n" + (ad.Description ?? "")))
        {
            string each = Listing.FormatEuro(ad.Price / Count);
            info = dutch ? $"{each}/stuk als dit de totaalprijs is" : $"{each} each if priced together";
        }
        else
        {
            info = dutch ? "prijsbasis onbekend — controleer de totaalprijs" : "price basis unclear — confirm total price";
        }

        return $"📦 {label}{count}{sizes} · {info}";
    }
}
