using System.Text.Json;

namespace MarktplaatsNotifier;

public sealed record CatalogEntry(
    string VariantKey,
    string Name,
    double FallbackUsedPrice,
    double FallbackNewPrice,
    string Category = "");

public sealed record CatalogPriceResolution(
    string VariantKey,
    string ProductName,
    string ConditionBand,
    double NormalPrice,
    int SampleCount,
    bool IsFallback,
    string Source,
    DateTime LastUpdated,
    double MinPrice = 0,
    double MaxPrice = 0);

// Strict product catalog backed by VariantClassifier + live SoldTracker/ListingHistory data per (variant, condition).
// Uses fixed fallback prices ONLY when fewer than MinLiveSamples live data points exist.
// Unknown or ambiguous products return null so the bot falls back cleanly to normal max-price rules.
public class ProductCatalog
{
    public const int DefaultMinLiveSamples = 5;

    private readonly object syncLock = new object();
    private readonly Dictionary<string, CatalogEntry> entries =
        new Dictionary<string, CatalogEntry>(StringComparer.OrdinalIgnoreCase);
    private readonly string? overridesPath;

    public ProductCatalog(string? dataDir = null)
    {
        RegisterBuiltInProducts();
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            overridesPath = Path.Combine(dataDir, "catalog_overrides.json");
            LoadOverrides();
        }
    }

    public int Count
    {
        get { lock (syncLock) { return entries.Count; } }
    }

    public CatalogEntry? GetEntry(string variantKey)
    {
        if (string.IsNullOrWhiteSpace(variantKey))
        {
            return null;
        }

        lock (syncLock)
        {
            return entries.GetValueOrDefault(variantKey);
        }
    }

    public void RegisterOrUpdate(CatalogEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.VariantKey))
        {
            return;
        }

        lock (syncLock)
        {
            entries[entry.VariantKey] = entry;
        }
    }

    public void LoadOverrides()
    {
        if (string.IsNullOrWhiteSpace(overridesPath) || !File.Exists(overridesPath))
        {
            return;
        }

        try
        {
            List<CatalogEntry>? custom = JsonSerializer.Deserialize<List<CatalogEntry>>(File.ReadAllText(overridesPath));
            if (custom != null)
            {
                lock (syncLock)
                {
                    foreach (CatalogEntry entry in custom)
                    {
                        if (!string.IsNullOrWhiteSpace(entry.VariantKey) && entry.FallbackUsedPrice > 0)
                        {
                            entries[entry.VariantKey] = entry;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            BotLog.Write($"Couldn't read catalog_overrides.json ({ex.Message}), using built-in catalog.");
        }
    }

    // Strict product recognition via VariantClassifier: never guesses on ambiguous/unknown titles or accessories.
    public static VariantInfo? MatchStrict(string title, string query = "", string description = "")
    {
        VariantInfo? v = VariantClassifier.Extract(title, query, description);
        if (v == null || VariantClassifier.IsAmbiguousKey(v.Key))
        {
            return null;
        }

        return v;
    }

    // Resolves the normal market price for a strict (variantKey, conditionBand) pair:
    // 1. Live data first: SoldTracker + uncapped ListingHistory when >= minLiveSamples exist.
    // 2. Fixed catalog fallback ONLY when too little live data exists.
    // 3. Unknown products without enough live data return null (fall back to normal max-price rule).
    public CatalogPriceResolution? ResolveNormalPrice(
        string variantKey,
        string conditionBand,
        ListingHistory? history,
        SoldTracker? soldTracker,
        string? fallbackDisplayName = null,
        int minLiveSamples = DefaultMinLiveSamples)
    {
        if (string.IsNullOrWhiteSpace(variantKey) || VariantClassifier.IsAmbiguousKey(variantKey))
        {
            return null;
        }

        string cond = string.IsNullOrWhiteSpace(conditionBand)
            ? VariantClassifier.ConditionUsed
            : conditionBand.Trim().ToLowerInvariant();

        CatalogEntry? entry = GetEntry(variantKey);
        string productName = entry?.Name
            ?? (!string.IsNullOrWhiteSpace(fallbackDisplayName) ? fallbackDisplayName : VariantClassifier.DescribeKey(variantKey).Label);

        List<double> soldPrices = new List<double>();
        DateTime latestSold = DateTime.MinValue;
        if (soldTracker != null)
        {
            soldPrices = soldTracker.GetRecentSoldPricesByVariant(variantKey, cond, out latestSold, days: 30, uncappedOnly: false);
        }

        List<double> uncappedHist = new List<double>();
        List<double> allHist = new List<double>();
        DateTime latestHist = DateTime.MinValue;
        if (history != null)
        {
            history.GetPricesByVariant(variantKey, cond, out uncappedHist, out allHist, out latestHist);
        }

        DateTime latestUpdated = latestSold > latestHist ? latestSold : latestHist;

        // 1. Prefer uncapped history + sold prices (immune to capped-search downward drift)
        List<double> primaryLive = new List<double>(soldPrices.Count + uncappedHist.Count);
        primaryLive.AddRange(soldPrices);
        primaryLive.AddRange(uncappedHist);

        if (primaryLive.Count >= minLiveSamples)
        {
            var (med, min, max) = ComputeTrimmedStats(primaryLive);
            string src = soldPrices.Count > 0 && uncappedHist.Count > 0
                ? "sold + history"
                : (soldPrices.Count > 0 ? "sold prices" : "history");
            return new CatalogPriceResolution(
                VariantKey: variantKey,
                ProductName: productName,
                ConditionBand: cond,
                NormalPrice: med,
                SampleCount: primaryLive.Count,
                IsFallback: false,
                Source: src,
                LastUpdated: latestUpdated,
                MinPrice: min,
                MaxPrice: max);
        }

        // 2. If not in fixed catalog, allow combined all-history + sold when enough samples exist
        List<double> combinedAll = new List<double>(soldPrices.Count + allHist.Count);
        combinedAll.AddRange(soldPrices);
        combinedAll.AddRange(allHist);

        if (entry == null && combinedAll.Count >= minLiveSamples)
        {
            var (med, min, max) = ComputeTrimmedStats(combinedAll);
            return new CatalogPriceResolution(
                VariantKey: variantKey,
                ProductName: productName,
                ConditionBand: cond,
                NormalPrice: med,
                SampleCount: combinedAll.Count,
                IsFallback: false,
                Source: soldPrices.Count > 0 ? "sold + history" : "history",
                LastUpdated: latestUpdated,
                MinPrice: min,
                MaxPrice: max);
        }

        // 3. Too little live data -> fall back to fixed catalog price ONLY if exact product is in catalog
        if (entry != null)
        {
            double fallbackPrice = cond == VariantClassifier.ConditionNew
                ? entry.FallbackNewPrice
                : entry.FallbackUsedPrice;
            if (fallbackPrice > 0)
            {
                double minP = combinedAll.Count > 0 ? combinedAll.Min() : 0;
                double maxP = combinedAll.Count > 0 ? combinedAll.Max() : 0;
                return new CatalogPriceResolution(
                    VariantKey: variantKey,
                    ProductName: entry.Name,
                    ConditionBand: cond,
                    NormalPrice: fallbackPrice,
                    SampleCount: primaryLive.Count > 0 ? primaryLive.Count : combinedAll.Count,
                    IsFallback: true,
                    Source: "catalog fallback",
                    LastUpdated: latestUpdated,
                    MinPrice: minP,
                    MaxPrice: maxP);
            }
        }

        // 4. Unknown product with insufficient data -> return null (fall back to normal max-price rule)
        return null;
    }

    public CatalogPriceResolution? ResolveForListing(
        Listing ad,
        SearchRule? rule,
        ListingHistory? history,
        SoldTracker? soldTracker,
        int minLiveSamples = DefaultMinLiveSamples)
    {
        VariantInfo? variant = MatchStrict(ad.Title, rule?.Query ?? "", ad.Description);
        if (variant == null)
        {
            return null;
        }

        string cond = VariantClassifier.ClassifyConditionBand(ad.Condition, ad.Title, ad.Description);
        return ResolveNormalPrice(variant.Key, cond, history, soldTracker, variant.Label, minLiveSamples);
    }

    private static (double Median, double Min, double Max) ComputeTrimmedStats(List<double> values)
    {
        List<double> sorted = values.Where(p => p >= 15 && p <= 50000).OrderBy(p => p).ToList();
        if (sorted.Count == 0)
        {
            return (0, 0, 0);
        }

        if (sorted.Count >= 10)
        {
            int trim = Math.Max(1, sorted.Count / 10);
            sorted = sorted.GetRange(trim, sorted.Count - trim * 2);
        }

        double median = sorted.Count % 2 == 1
            ? sorted[sorted.Count / 2]
            : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2.0;

        return (Math.Round(median, 2), sorted[0], sorted[^1]);
    }

    private void RegisterBuiltInProducts()
    {
        void Add(string key, string name, double used, double @new, string cat) =>
            entries[key] = new CatalogEntry(key, name, used, @new, cat);

        // NVIDIA GPUs (strict separation: 3070 != 3070 Ti, 4070 != 4070 Super != 4070 Ti != 4070 Ti Super)
        Add("gpu-gtx-1660", "GTX 1660", 85, 130, "gpu");
        Add("gpu-gtx-1660-super", "GTX 1660 Super", 100, 150, "gpu");
        Add("gpu-gtx-1660-ti", "GTX 1660 Ti", 105, 155, "gpu");
        Add("gpu-rtx-2060", "RTX 2060", 115, 170, "gpu");
        Add("gpu-rtx-2060-super", "RTX 2060 Super", 140, 200, "gpu");
        Add("gpu-rtx-2070", "RTX 2070", 145, 210, "gpu");
        Add("gpu-rtx-2070-super", "RTX 2070 Super", 165, 230, "gpu");
        Add("gpu-rtx-2080", "RTX 2080", 180, 250, "gpu");
        Add("gpu-rtx-2080-super", "RTX 2080 Super", 200, 275, "gpu");
        Add("gpu-rtx-2080-ti", "RTX 2080 Ti", 240, 330, "gpu");
        Add("gpu-rtx-3060", "RTX 3060", 185, 260, "gpu");
        Add("gpu-rtx-3060-ti", "RTX 3060 Ti", 215, 300, "gpu");
        Add("gpu-rtx-3070", "RTX 3070", 235, 340, "gpu");
        Add("gpu-rtx-3070-ti", "RTX 3070 Ti", 275, 390, "gpu");
        Add("gpu-rtx-3080", "RTX 3080", 350, 480, "gpu");
        Add("gpu-rtx-3080-ti", "RTX 3080 Ti", 430, 580, "gpu");
        Add("gpu-rtx-3090", "RTX 3090", 620, 820, "gpu");
        Add("gpu-rtx-4060", "RTX 4060", 230, 300, "gpu");
        Add("gpu-rtx-4060-ti", "RTX 4060 Ti", 310, 410, "gpu");
        Add("gpu-rtx-4070", "RTX 4070", 440, 560, "gpu");
        Add("gpu-rtx-4070-super", "RTX 4070 Super", 520, 640, "gpu");
        Add("gpu-rtx-4070-ti", "RTX 4070 Ti", 560, 700, "gpu");
        Add("gpu-rtx-4070-ti-super", "RTX 4070 Ti Super", 680, 840, "gpu");
        Add("gpu-rtx-4080", "RTX 4080", 800, 990, "gpu");
        Add("gpu-rtx-4080-super", "RTX 4080 Super", 880, 1060, "gpu");
        Add("gpu-rtx-4090", "RTX 4090", 1550, 1900, "gpu");
        Add("gpu-rtx-5070", "RTX 5070", 540, 640, "gpu");
        Add("gpu-rtx-5070-ti", "RTX 5070 Ti", 760, 890, "gpu");
        Add("gpu-rtx-5080", "RTX 5080", 1050, 1220, "gpu");
        Add("gpu-rtx-5090", "RTX 5090", 2100, 2450, "gpu");

        // AMD Radeon & Intel Arc GPUs (strict: 6800 != 6800 XT, 7900 != 7900 XT != 7900 XTX)
        Add("gpu-rx-6600", "RX 6600", 140, 200, "gpu");
        Add("gpu-rx-6600-xt", "RX 6600 XT", 165, 230, "gpu");
        Add("gpu-rx-6650-xt", "RX 6650 XT", 180, 245, "gpu");
        Add("gpu-rx-6700-xt", "RX 6700 XT", 230, 320, "gpu");
        Add("gpu-rx-6750-xt", "RX 6750 XT", 250, 340, "gpu");
        Add("gpu-rx-6800", "RX 6800", 295, 400, "gpu");
        Add("gpu-rx-6800-xt", "RX 6800 XT", 345, 460, "gpu");
        Add("gpu-rx-6900-xt", "RX 6900 XT", 410, 540, "gpu");
        Add("gpu-rx-6950-xt", "RX 6950 XT", 450, 590, "gpu");
        Add("gpu-rx-7600", "RX 7600", 190, 260, "gpu");
        Add("gpu-rx-7700-xt", "RX 7700 XT", 320, 420, "gpu");
        Add("gpu-rx-7800-xt", "RX 7800 XT", 410, 510, "gpu");
        Add("gpu-rx-7900-gre", "RX 7900 GRE", 460, 570, "gpu");
        Add("gpu-rx-7900-xt", "RX 7900 XT", 560, 700, "gpu");
        Add("gpu-rx-7900-xtx", "RX 7900 XTX", 760, 940, "gpu");
        Add("gpu-rx-9070", "RX 9070", 540, 650, "gpu");
        Add("gpu-rx-9070-xt", "RX 9070 XT", 640, 760, "gpu");
        Add("gpu-arc-a750", "Intel Arc A750", 150, 220, "gpu");
        Add("gpu-arc-a770", "Intel Arc A770", 210, 290, "gpu");
        Add("gpu-arc-b580", "Intel Arc B580", 240, 300, "gpu");

        // Consoles & Handhelds
        Add("ps5-digital", "PS5 Digital", 285, 410, "console");
        Add("ps5-digital-cfi12", "PS5 Digital CFI-12xx", 295, 415, "console");
        Add("ps5-disc", "PS5 Disc", 345, 480, "console");
        Add("ps5-disc-cfi12", "PS5 Disc CFI-12xx", 365, 495, "console");
        Add("ps5-slim-digital", "PS5 Slim Digital", 330, 430, "console");
        Add("ps5-slim-disc", "PS5 Slim Disc", 390, 510, "console");
        Add("ps5-slim", "PS5 Slim", 360, 470, "console");
        Add("ps5-pro", "PS5 Pro", 650, 790, "console");
        Add("ps4-std", "PS4", 95, 160, "console");
        Add("ps4-slim", "PS4 Slim", 115, 180, "console");
        Add("ps4-pro", "PS4 Pro", 155, 230, "console");
        Add("xbox-series-s", "Xbox Series S", 175, 270, "console");
        Add("xbox-series-x", "Xbox Series X", 340, 490, "console");
        Add("switch-lite", "Switch Lite", 110, 195, "console");
        Add("switch-std", "Switch v1/v2", 160, 260, "console");
        Add("switch-oled", "Switch OLED", 225, 325, "console");
        Add("switch-2", "Switch 2", 420, 470, "console");
        Add("steamdeck-lcd", "Steam Deck LCD", 285, 410, "console");
        Add("steamdeck-oled", "Steam Deck OLED", 460, 569, "console");
        Add("rog-ally-z1", "ROG Ally Z1", 310, 450, "console");
        Add("rog-ally-z1e", "ROG Ally Z1 Extreme", 410, 580, "console");
        Add("rog-ally-x", "ROG Ally X", 660, 850, "console");
        Add("legion-go", "Lenovo Legion Go", 480, 680, "console");

        // Apple MacBooks & Mac Mini
        Add("mac-air-intel", "MacBook Air Intel", 200, 350, "mac");
        Add("mac-pro-intel", "MacBook Pro Intel", 280, 450, "mac");
        Add("mac-air-m1", "MacBook Air M1", 520, 750, "mac");
        Add("mac-air-m2", "MacBook Air M2", 720, 960, "mac");
        Add("mac-air-m3", "MacBook Air M3", 880, 1120, "mac");
        Add("mac-air-m4", "MacBook Air M4", 980, 1199, "mac");
        Add("mac-pro-m1", "MacBook Pro M1", 650, 920, "mac");
        Add("mac-pro-m1-pro", "MacBook Pro M1 Pro", 980, 1350, "mac");
        Add("mac-pro-m2", "MacBook Pro M2", 820, 1120, "mac");
        Add("mac-pro-m2-pro", "MacBook Pro M2 Pro", 1220, 1600, "mac");
        Add("mac-pro-m3", "MacBook Pro M3", 1180, 1520, "mac");
        Add("mac-pro-m3-pro", "MacBook Pro M3 Pro", 1550, 1980, "mac");
        Add("mac-mini-m1", "Mac Mini M1", 340, 500, "mac");
        Add("mac-mini-m2", "Mac Mini M2", 440, 620, "mac");
        Add("mac-mini-m4", "Mac Mini M4", 560, 699, "mac");

        // Apple AirPods, iPhones & iPads
        Add("airpods-2", "AirPods 2", 55, 110, "audio");
        Add("airpods-3", "AirPods 3", 85, 150, "audio");
        Add("airpods-4", "AirPods 4", 105, 149, "audio");
        Add("airpods-pro-1", "AirPods Pro 1", 95, 175, "audio");
        Add("airpods-pro-2", "AirPods Pro 2", 155, 240, "audio");
        Add("airpods-max", "AirPods Max", 340, 530, "audio");
        Add("iphone-13", "iPhone 13", 310, 480, "phone");
        Add("iphone-13-pro", "iPhone 13 Pro", 410, 600, "phone");
        Add("iphone-14", "iPhone 14", 390, 580, "phone");
        Add("iphone-14-pro", "iPhone 14 Pro", 510, 740, "phone");
        Add("iphone-15", "iPhone 15", 520, 720, "phone");
        Add("iphone-15-pro", "iPhone 15 Pro", 690, 950, "phone");
        Add("iphone-15-pro-max", "iPhone 15 Pro Max", 790, 1080, "phone");
        Add("iphone-16", "iPhone 16", 680, 869, "phone");
        Add("iphone-16-pro", "iPhone 16 Pro", 890, 1129, "phone");

        // CPUs (strict suffix split: 5600 != 5600X, 5700X != 5700X3D)
        Add("cpu-ryzen-5600", "Ryzen 5600", 80, 115, "cpu");
        Add("cpu-ryzen-5600x", "Ryzen 5600X", 95, 130, "cpu");
        Add("cpu-ryzen-5700x", "Ryzen 5700X", 125, 165, "cpu");
        Add("cpu-ryzen-5700x3d", "Ryzen 5700X3D", 180, 230, "cpu");
        Add("cpu-ryzen-5800x", "Ryzen 5800X", 135, 180, "cpu");
        Add("cpu-ryzen-5800x3d", "Ryzen 5800X3D", 230, 310, "cpu");
        Add("cpu-ryzen-7500f", "Ryzen 7500F", 125, 165, "cpu");
        Add("cpu-ryzen-7600", "Ryzen 7600", 145, 195, "cpu");
        Add("cpu-ryzen-7600x", "Ryzen 7600X", 160, 215, "cpu");
        Add("cpu-ryzen-7700", "Ryzen 7700", 205, 275, "cpu");
        Add("cpu-ryzen-7700x", "Ryzen 7700X", 220, 295, "cpu");
        Add("cpu-ryzen-7800x3d", "Ryzen 7800X3D", 320, 420, "cpu");
        Add("cpu-ryzen-9800x3d", "Ryzen 9800X3D", 440, 540, "cpu");
        Add("cpu-intel-12400f", "Core i5-12400F", 80, 115, "cpu");
        Add("cpu-intel-12600k", "Core i5-12600K", 135, 185, "cpu");
        Add("cpu-intel-13600k", "Core i5-13600K", 180, 245, "cpu");
        Add("cpu-intel-14600k", "Core i5-14600K", 200, 265, "cpu");
        Add("cpu-intel-13700k", "Core i7-13700K", 240, 340, "cpu");
        Add("cpu-intel-14700k", "Core i7-14700K", 290, 390, "cpu");

        // RAM & NVMe SSDs
        Add("ram-ddr4-16gb", "DDR4 16GB", 28, 42, "ram");
        Add("ram-ddr4-32gb", "DDR4 32GB", 55, 78, "ram");
        Add("ram-ddr5-32gb", "DDR5 32GB", 85, 115, "ram");
        Add("ram-ddr5-64gb", "DDR5 64GB", 165, 220, "ram");
        Add("ssd-980-pro-1tb", "Samsung 980 Pro 1TB", 65, 95, "ssd");
        Add("ssd-980-pro-2tb", "Samsung 980 Pro 2TB", 120, 165, "ssd");
        Add("ssd-990-pro-1tb", "Samsung 990 Pro 1TB", 80, 110, "ssd");
        Add("ssd-990-pro-2tb", "Samsung 990 Pro 2TB", 135, 180, "ssd");
        Add("ssd-990-pro-4tb", "Samsung 990 Pro 4TB", 250, 330, "ssd");
        Add("ssd-sn850x-2tb", "WD SN850X 2TB", 125, 165, "ssd");

        // Sonos speakers & soundbars
        Add("sonos-play-1", "Sonos Play:1", 75, 120, "audio");
        Add("sonos-one-sl", "Sonos One SL", 115, 175, "audio");
        Add("sonos-one", "Sonos One", 125, 190, "audio");
        Add("sonos-era-100", "Sonos Era 100", 175, 249, "audio");
        Add("sonos-era-300", "Sonos Era 300", 350, 469, "audio");
        Add("sonos-ray", "Sonos Ray", 155, 229, "audio");
        Add("sonos-beam-gen1", "Sonos Beam Gen 1", 210, 320, "audio");
        Add("sonos-beam-gen2", "Sonos Beam Gen 2", 320, 449, "audio");
        Add("sonos-arc", "Sonos Arc", 540, 799, "audio");
        Add("sonos-arc-ultra", "Sonos Arc Ultra", 790, 999, "audio");
        Add("sonos-sub-mini", "Sonos Sub Mini", 310, 449, "audio");
        Add("sonos-sub", "Sonos Sub", 480, 749, "audio");
        Add("sonos-move", "Sonos Move", 210, 320, "audio");
        Add("sonos-move-2", "Sonos Move 2", 340, 469, "audio");
        Add("sonos-roam", "Sonos Roam", 95, 159, "audio");
        Add("sonos-roam-2", "Sonos Roam 2", 135, 189, "audio");
        Add("sonos-five", "Sonos Five", 360, 569, "audio");

        // Makita 18V tools (body / common kits)
        Add("makita-ddf482", "Makita DDF482", 65, 105, "tools");
        Add("makita-ddf484", "Makita DDF484", 105, 155, "tools");
        Add("makita-ddf485", "Makita DDF485", 80, 125, "tools");
        Add("makita-ddf486", "Makita DDF486", 135, 195, "tools");
        Add("makita-dhp482", "Makita DHP482", 70, 115, "tools");
        Add("makita-dhp484", "Makita DHP484", 115, 165, "tools");
        Add("makita-dhp486", "Makita DHP486", 145, 205, "tools");
        Add("makita-dtd152", "Makita DTD152", 65, 105, "tools");
        Add("makita-dtd153", "Makita DTD153", 95, 145, "tools");
        Add("makita-dtd172", "Makita DTD172", 145, 210, "tools");
        Add("makita-dga504", "Makita DGA504", 115, 175, "tools");
        Add("makita-dga506", "Makita DGA506", 135, 195, "tools");
        Add("makita-dhr241", "Makita DHR241", 125, 185, "tools");
        Add("makita-dhr242", "Makita DHR242", 165, 240, "tools");
        Add("makita-dhr243", "Makita DHR243", 180, 260, "tools");
        Add("makita-djv181", "Makita DJV181", 135, 195, "tools");
        Add("makita-djv182", "Makita DJV182", 140, 205, "tools");
        Add("makita-dhs680", "Makita DHS680", 165, 240, "tools");
        Add("makita-dtm51", "Makita DTM51", 105, 160, "tools");
        Add("makita-dtm52", "Makita DTM52", 145, 215, "tools");
        Add("makita-bl1850b", "Makita BL1850B", 50, 75, "tools");
        Add("makita-bl1860b", "Makita BL1860B", 65, 95, "tools");

        // Mini PCs
        Add("minipc-lenovo-m710q", "Lenovo Tiny M710q", 85, 150, "minipc");
        Add("minipc-lenovo-m720q", "Lenovo Tiny M720q", 115, 190, "minipc");
        Add("minipc-lenovo-m920q", "Lenovo Tiny M920q", 135, 220, "minipc");
        Add("minipc-lenovo-m70q", "Lenovo Tiny M70q", 180, 290, "minipc");
        Add("minipc-lenovo-m80q", "Lenovo Tiny M80q", 210, 330, "minipc");
        Add("minipc-lenovo-m90q", "Lenovo Tiny M90q", 250, 390, "minipc");
        Add("minipc-optiplex-3070", "OptiPlex 3070 Micro", 115, 190, "minipc");
        Add("minipc-optiplex-3080", "OptiPlex 3080 Micro", 165, 260, "minipc");
        Add("minipc-optiplex-7080", "OptiPlex 7080 Micro", 195, 310, "minipc");
    }
}
