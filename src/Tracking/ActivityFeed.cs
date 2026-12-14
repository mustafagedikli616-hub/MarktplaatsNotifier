using System.Globalization;

namespace MarktplaatsNotifier;

public class FeedEvent
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string Kind { get; set; } = "sent"; // "sent" or "skipped"
    public string ListingId { get; set; } = "";
    public string Source { get; set; } = "Marktplaats";
    public string Title { get; set; } = "";
    public string PriceText { get; set; } = "";
    public double Price { get; set; }
    public double OldPrice { get; set; }
    public int TypicalPct { get; set; }
    public string Search { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Alert { get; set; } = "";
    public string AiVerdict { get; set; } = "";
    public string Seller { get; set; } = "";
    public string SellerRating { get; set; } = "";
    public bool Verified { get; set; }
    public string City { get; set; } = "";
    public string Photo { get; set; } = "";
    public string Link { get; set; } = "";
}

public class SkipBreakdown
{
    public int Price { get; set; }
    public int SkipWord { get; set; }
    public int Business { get; set; }
    public int Outbid { get; set; }
}

public class ActivityFeed
{
    private const int MaxEvents = 150;
    private readonly LinkedList<FeedEvent> events = new LinkedList<FeedEvent>();
    private readonly object feedLock = new object();

    private DateOnly breakdownDate = DateOnly.FromDateTime(DateTime.Now);
    private SkipBreakdown breakdown = new SkipBreakdown();
    private readonly HashSet<string> skippedIdsToday = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public void RecordSent(Listing ad, string alert)
    {
        // If this listing was previously recorded as skipped by another overlapping rule, remove that stale skipped row.
        if (!string.IsNullOrWhiteSpace(ad.Id))
        {
            RemoveSkippedByListingId(ad.Id);
        }

        int typicalPct = 0;
        if (ad.Price > 0 && ad.TypicalPrice > 0)
        {
            typicalPct = (int)Math.Round((ad.Price - ad.TypicalPrice) / ad.TypicalPrice * 100);
        }

        string rating = ad.SellerRating >= 0
            ? ad.SellerRating.ToString("0.0", CultureInfo.InvariantCulture) +
              (ad.SellerReviewCount >= 0 ? $" ({ad.SellerReviewCount})" : "")
            : "";

        string cityLine = ad.City;
        if (ad.DistanceKm >= 0)
        {
            cityLine += $" ({ad.DistanceKm} km)";
        }
        if (ad.CanShip)
        {
            cityLine += " · Shipping";
        }

        string reason = "";
        if (ad.AiVerdict != "")
        {
            reason = $"AI {ad.AiVerdict} · {ad.AiReason}";
            if (ad.AiResale != "")
            {
                reason += $" · Resale {ad.AiResale}";
            }
        }
        else if (ad.Hint != "")
        {
            reason = ad.Hint;
        }

        Add(new FeedEvent
        {
            Timestamp = DateTime.Now,
            Kind = "sent",
            ListingId = ad.Id,
            Source = ad.Source,
            Title = ad.Title,
            PriceText = ad.PriceText,
            Price = ad.Price,
            OldPrice = ad.OldPrice,
            TypicalPct = typicalPct,
            Search = ad.MatchedSearch,
            Alert = alert,
            Reason = reason,
            AiVerdict = ad.AiVerdict,
            Seller = ad.SellerName,
            SellerRating = rating,
            Verified = ad.SellerVerified,
            City = cityLine,
            Photo = ad.Photo,
            Link = BuildLink(ad.Link)
        });
    }

    public void UpdateSentAi(Listing ad)
    {
        if (string.IsNullOrWhiteSpace(ad.Id))
        {
            return;
        }

        string reason = "";
        if (ad.AiVerdict != "")
        {
            reason = $"AI {ad.AiVerdict} · {ad.AiReason}";
            if (ad.AiResale != "")
            {
                reason += $" · Resale {ad.AiResale}";
            }
        }
        else if (ad.Hint != "")
        {
            reason = ad.Hint;
        }

        lock (feedLock)
        {
            foreach (FeedEvent ev in events)
            {
                if (ev.Kind == "sent" && ev.ListingId.Equals(ad.Id, StringComparison.OrdinalIgnoreCase))
                {
                    ev.AiVerdict = ad.AiVerdict;
                    ev.Reason = reason;
                    break;
                }
            }
        }
    }

    public void RecordSkipped(Listing ad, string search, string reason, string category = "other")
    {
        string listingId = (ad.Id ?? "").Trim();
        lock (feedLock)
        {
            RolloverDayUnlocked();

            // Dedupe skipped events by ad ID: if this listing already has a "skipped" entry in the feed
            // (or was already alerted as "sent"), don't add duplicate skip rows or double-count breakdown stats.
            if (listingId != "")
            {
                foreach (FeedEvent existing in events)
                {
                    if (existing.ListingId.Equals(listingId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (existing.Kind == "sent")
                        {
                            return;
                        }
                        if (existing.Kind == "skipped")
                        {
                            existing.Timestamp = DateTime.Now;
                            return;
                        }
                    }
                }

                if (skippedIdsToday.Add(listingId))
                {
                    IncrementBreakdownUnlocked(category);
                }
            }
            else
            {
                IncrementBreakdownUnlocked(category);
            }

            events.AddFirst(new FeedEvent
            {
                Timestamp = DateTime.Now,
                Kind = "skipped",
                ListingId = listingId,
                Source = ad.Source,
                Title = ad.Title,
                PriceText = ad.PriceText,
                Price = ad.Price,
                Search = search,
                Reason = reason,
                Seller = ad.SellerName,
                Verified = ad.SellerVerified,
                City = ad.DistanceKm >= 0 ? $"{ad.City} ({ad.DistanceKm} km)" : ad.City,
                Photo = ad.Photo,
                Link = BuildLink(ad.Link)
            });
            while (events.Count > MaxEvents)
            {
                events.RemoveLast();
            }
        }
    }

    private void IncrementBreakdownUnlocked(string category)
    {
        switch (category)
        {
            case "price": breakdown.Price++; break;
            case "skipWord": breakdown.SkipWord++; break;
            case "business": breakdown.Business++; break;
            default: breakdown.Outbid++; break;
        }
    }

    private void RemoveSkippedByListingId(string listingId)
    {
        lock (feedLock)
        {
            LinkedListNode<FeedEvent>? node = events.First;
            while (node != null)
            {
                LinkedListNode<FeedEvent>? next = node.Next;
                if (node.Value.Kind == "skipped" &&
                    node.Value.ListingId.Equals(listingId, StringComparison.OrdinalIgnoreCase))
                {
                    events.Remove(node);
                }
                node = next;
            }
        }
    }

    public SkipBreakdown GetSkipBreakdown()
    {
        lock (feedLock)
        {
            RolloverDayUnlocked();
            return new SkipBreakdown
            {
                Price = breakdown.Price,
                SkipWord = breakdown.SkipWord,
                Business = breakdown.Business,
                Outbid = breakdown.Outbid
            };
        }
    }

    public List<FeedEvent> GetRecent(string? kind = null, int limit = 80)
    {
        lock (feedLock)
        {
            IEnumerable<FeedEvent> query = events;
            if (!string.IsNullOrWhiteSpace(kind) && kind != "all")
            {
                query = query.Where(e => e.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase));
            }

            return query.Take(limit).ToList();
        }
    }

    private void Add(FeedEvent item)
    {
        lock (feedLock)
        {
            events.AddFirst(item);
            while (events.Count > MaxEvents)
            {
                events.RemoveLast();
            }
        }
    }

    private void RolloverDayUnlocked()
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        if (today != breakdownDate)
        {
            breakdownDate = today;
            breakdown = new SkipBreakdown();
            skippedIdsToday.Clear();
        }
    }

    private static string BuildLink(string link)
    {
        if (string.IsNullOrWhiteSpace(link))
        {
            return "";
        }

        string trimmed = link.Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return "https:" + trimmed;
        }

        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return trimmed.StartsWith("/", StringComparison.Ordinal)
            ? "https://www.marktplaats.nl" + trimmed
            : "https://www.marktplaats.nl/" + trimmed;
    }
}
