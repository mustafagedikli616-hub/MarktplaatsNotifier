using System.Globalization;
using System.Net;
using System.Text;

namespace MarktplaatsNotifier;

public class PriceCheckResult
{
    public string Query { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string VariantKey { get; set; } = "";
    public string ConditionBand { get; set; } = VariantClassifier.ConditionUsed;
    public double CatalogPrice { get; set; } = 0;
    public double? OtherConditionPrice { get; set; }
    public bool UsedFallbackPrice { get; set; } = false;
    public string DataSource { get; set; } = "";
    public DateTime LastUpdated { get; set; } = DateTime.MinValue;
    public int SampleCount { get; set; }
    public double MinPrice { get; set; }
    public double MedianPrice { get; set; }
    public double MaxPrice { get; set; }
    public int SuggestedBrokenBuy { get; set; }
    public int SuggestedWorkingBuy { get; set; }
}

public static class PriceLookup
{
    public static PriceCheckResult Compute(string query, IEnumerable<double> livePrices, IEnumerable<double> historyPrices)
    {
        List<double> all = new List<double>();
        foreach (double p in livePrices)
        {
            if (p >= 2 && p <= 50000)
            {
                all.Add(p);
            }
        }
        foreach (double p in historyPrices)
        {
            if (p >= 2 && p <= 50000)
            {
                all.Add(p);
            }
        }

        all.Sort();

        // Trim extreme top/bottom 10% outliers when we have enough samples
        if (all.Count >= 10)
        {
            int trim = Math.Max(1, all.Count / 10);
            all = all.GetRange(trim, all.Count - trim * 2);
        }

        if (all.Count == 0)
        {
            return new PriceCheckResult { Query = query };
        }

        double median = all.Count % 2 == 1
            ? all[all.Count / 2]
            : (all[all.Count / 2 - 1] + all[all.Count / 2]) / 2.0;

        return new PriceCheckResult
        {
            Query = query,
            SampleCount = all.Count,
            MinPrice = all[0],
            MedianPrice = Math.Round(median, 2),
            MaxPrice = all[^1],
            SuggestedBrokenBuy = (int)Math.Round(median * 0.35),
            SuggestedWorkingBuy = (int)Math.Round(median * 0.55)
        };
    }

    // Strictly offline /price lookup: answers ONLY from ProductCatalog + stored SoldTracker/ListingHistory data.
    // Never makes any live Marktplaats or external network request.
    public static PriceCheckResult LookupOffline(
        string query,
        ListingHistory history,
        SoldTracker soldTracker,
        ProductCatalog? catalog = null)
    {
        string cleanQuery = (query ?? "").Trim();
        if (cleanQuery == "")
        {
            return new PriceCheckResult { Query = "" };
        }

        ProductCatalog cat = catalog ?? new ProductCatalog();
        string condBand = VariantClassifier.QueryWantsNewCondition(cleanQuery)
            ? VariantClassifier.ConditionNew
            : VariantClassifier.ConditionUsed;

        VariantInfo? strictVariant = ProductCatalog.MatchStrict(cleanQuery, cleanQuery);
        if (strictVariant != null)
        {
            CatalogPriceResolution? resolved = cat.ResolveNormalPrice(
                strictVariant.Key, condBand, history, soldTracker, strictVariant.Label);
            if (resolved != null)
            {
                string otherCond = condBand == VariantClassifier.ConditionNew
                    ? VariantClassifier.ConditionUsed
                    : VariantClassifier.ConditionNew;
                CatalogPriceResolution? otherResolved = cat.ResolveNormalPrice(
                    strictVariant.Key, otherCond, history, soldTracker, strictVariant.Label);

                return new PriceCheckResult
                {
                    Query = cleanQuery,
                    ProductName = resolved.ProductName,
                    VariantKey = resolved.VariantKey,
                    ConditionBand = resolved.ConditionBand,
                    CatalogPrice = resolved.NormalPrice,
                    OtherConditionPrice = otherResolved?.NormalPrice,
                    UsedFallbackPrice = resolved.IsFallback,
                    DataSource = resolved.Source,
                    LastUpdated = resolved.LastUpdated,
                    SampleCount = resolved.SampleCount,
                    MinPrice = resolved.MinPrice,
                    MedianPrice = resolved.NormalPrice,
                    MaxPrice = resolved.MaxPrice,
                    SuggestedBrokenBuy = (int)Math.Round(resolved.NormalPrice * 0.35),
                    SuggestedWorkingBuy = (int)Math.Round(resolved.NormalPrice * 0.55)
                };
            }
        }

        // Fallback to stored history matching the query (still 100% offline, zero HTTP requests)
        List<double> historyPrices = history.GetPricesForQuery(cleanQuery, out DateTime latestHist);
        PriceCheckResult computed = Compute(cleanQuery, Array.Empty<double>(), historyPrices);
        computed.ConditionBand = condBand;
        computed.DataSource = historyPrices.Count > 0 ? "stored history" : "";
        computed.LastUpdated = latestHist;
        return computed;
    }

    public static string FormatHtml(PriceCheckResult result)
    {
        if (result.CatalogPrice > 0)
        {
            string title = result.ProductName != "" ? result.ProductName : result.Query;
            string condLabel = result.ConditionBand == VariantClassifier.ConditionNew ? "new/sealed" : "used";
            string srcNote = result.UsedFallbackPrice
                ? $"catalog fallback · {result.SampleCount} stored samples"
                : $"{result.SampleCount} stored samples ({result.DataSource})";
            string updatedText = result.LastUpdated != DateTime.MinValue
                ? result.LastUpdated.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : "catalog default (no live samples yet)";

            StringBuilder csb = new StringBuilder();
            csb.AppendLine($"💶 <b>{WebUtility.HtmlEncode(title)}</b> ({condLabel})");
            csb.AppendLine($"• Normal price: <b>{Listing.FormatEuro(result.CatalogPrice)}</b> ({WebUtility.HtmlEncode(srcNote)})");
            if (result.OtherConditionPrice.HasValue && result.OtherConditionPrice.Value > 0)
            {
                string otherLbl = result.ConditionBand == VariantClassifier.ConditionNew ? "Used" : "New/sealed";
                csb.AppendLine($"• {otherLbl}: <b>{Listing.FormatEuro(result.OtherConditionPrice.Value)}</b>");
            }
            if (result.MinPrice > 0 && result.MaxPrice > 0)
            {
                csb.AppendLine($"• Range: {Listing.FormatEuro(result.MinPrice)} – {Listing.FormatEuro(result.MaxPrice)}");
            }
            csb.AppendLine($"• Last update: <code>{WebUtility.HtmlEncode(updatedText)}</code>\n");
            csb.AppendLine("<b>Deal grades</b>");
            csb.AppendLine($"• 🔥 Steal (≥50% off): <b>≤ {Listing.FormatEuro(Math.Round(result.CatalogPrice * 0.50))}</b>");
            csb.AppendLine($"• ⭐ Bargain (≥35% off): <b>≤ {Listing.FormatEuro(Math.Round(result.CatalogPrice * 0.65))}</b>");
            csb.Append($"• 👍 Good (≥20% off, silent): <b>≤ {Listing.FormatEuro(Math.Round(result.CatalogPrice * 0.80))}</b>");
            return csb.ToString();
        }

        if (result.SampleCount == 0)
        {
            return $"💶 No stored price data for <b>{WebUtility.HtmlEncode(result.Query)}</b> yet (offline lookup — no live request sent).";
        }

        StringBuilder sb = new StringBuilder();
        sb.AppendLine($"💶 <b>Stored price: {WebUtility.HtmlEncode(result.Query)}</b> ({result.SampleCount} stored listings)\n");
        sb.AppendLine($"• Lowest: <b>{Listing.FormatEuro(result.MinPrice)}</b>");
        sb.AppendLine($"• Median: <b>{Listing.FormatEuro(result.MedianPrice)}</b>");
        sb.AppendLine($"• Highest: <b>{Listing.FormatEuro(result.MaxPrice)}</b>");
        if (result.LastUpdated != DateTime.MinValue)
        {
            sb.AppendLine($"• Last update: <code>{result.LastUpdated.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}</code>");
        }
        sb.AppendLine();
        sb.AppendLine("<b>Buy targets</b>");
        sb.AppendLine($"• Broken (≤35%): <b>≤ €{result.SuggestedBrokenBuy}</b>");
        sb.Append($"• Working (≤55%): <b>≤ €{result.SuggestedWorkingBuy}</b>");
        return sb.ToString();
    }
}
