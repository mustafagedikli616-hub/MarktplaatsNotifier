using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

// Keep variable quantities/conditions out of individual-product price pools.
// Count only units named in the listing, never RAM sizes or a model number.
public sealed record HardwareLot(string Kind, int Count, bool PerUnit, string Capacities)
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant;
    private const string Device = @"(?:laptops?|notebooks?|macbooks?|thinkpads?|latitudes?|elitebooks?|probooks?|desktops?|pc(?:['’]?s)?|computers?|workstations?|mini[ -]?pc(?:['’]?s)?|optiplex)";
    private const string Storage = @"(?:ssd(?:['’]?s)?|nvme(?:['’]?s)?|schijven)";
    private const string Prefix = @"\b(?:(?<n>[2-9]|[1-9]\d)\s*[x×](?!\s*(?:hdmi|usb(?:-?c)?|displayport|dp|vga|dvi|thunderbolt|tb[34]|lan|ethernet|rj45|audio|jack|m\.?2|nvme|sata|pcie|pci-?e|ram|ddr[345]|sodimm|so-dimm|dimm|slots?|fans?|ventilator|a?rgb|pwm|speakers?|mic|camera|webcam|sim|sd|watt|ghz|mhz|khz|hz|mm|cm|inch|cores?|threads?|cpu|gpu|2\.5gbe?|10gbe?|4k|fhd|qhd)\b)\s*|(?<n>[2-9]|[1-9]\d)\s+(?=(?:gebruikte\s+)?(?:laptops|notebooks|desktops|computers|pc['’]?s|ssd['’]?s)\b)|(?:partij(?:tje)?|bundel|meerdere|lot|set van|collectie)\s+(?:(?<n>[2-9]|[1-9]\d)\s*[x×]?\s*)?)";
    private static readonly Regex Units = new(
        Prefix + @"(?:[\p{L}\d.-]+\s+){0,4}?(?:(?<pc>" + Device + ")|(?<ssd>" + Storage + @"))\b", Options);
    private static readonly Regex DeviceName = new(@"\b" + Device + @"\b", Options);
    private static readonly Regex StorageName = new(@"\b" + Storage + @"\b", Options);
    private static readonly Regex Capacity = new(@"(?:\b|(?<=\dx)|(?<=\d×))(?:64|120|128|240|250|256|480|500|512|960|1000|1024|2000|2048)\s*GB\b|(?:\b|(?<=\dx)|(?<=\d×))(?:[1248]|16)\s*TB\b", Options);
    private static readonly Regex PerPiece = new(@"\b(?:per\s+(?:stuk|stuks|laptop|pc|ssd|schijf|unit)|p[./]?\s*st\.?|each)\b", Options);
    private static readonly Regex Collection = new(@"\b(?:laptops|notebooks|macbooks|desktops|computers|pc['’]?s|ssd['’]?s)\b.{0,32}\b(?:collectie|partij(?:tje)?|bundel|lot)\b", Options);
    private static readonly Regex Kit = new(@"\b\d+\s*[x×]\s*(?:ddr[345]\s+)?\d+\s*(?:gb|tb|mm|mhz|w)\b", Options);

    public static bool IsLotKey(string key) => key.StartsWith("lot-", StringComparison.Ordinal);

    public static HardwareLot? Detect(string title, string description = "")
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
        return new HardwareLot(pc ? "computers" : "ssd", count,
            PerPiece.IsMatch(title) || PerPiece.IsMatch(description ?? ""), capacities);
    }

    public VariantInfo Variant => new($"lot-{Kind}-unknown", Kind == "ssd" ? "SSD lot" : "Computer lot", "lot", true);

    public string Notice(Listing ad, bool dutch)
    {
        string count = Count > 1 ? $" ×{Count}" : "";
        string sizes = Capacities == "" ? "" : $" · {Capacities}";
        string label = dutch ? "Partij" : "Lot";
        string info;
        if (PerUnit) info = dutch ? "prijs per stuk genoemd" : "per-unit price mentioned";
        else if (Count > 1 && ad.Price > 0 && !ad.IsAuction && ad.PriceType is "FIXED" or "FIXED_PRICE")
        {
            string each = Listing.FormatEuro(ad.Price / Count);
            info = dutch ? $"{each}/stuk als dit de totaalprijs is" : $"{each} each if priced together";
        }
        else info = dutch ? "controleer de totaalprijs" : "confirm total price";
        return $"📦 {label}{count}{sizes} · {info}";
    }
}
