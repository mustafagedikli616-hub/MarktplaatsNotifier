using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MarktplaatsNotifier;

public enum InventoryStatus
{
    InStock = 0,
    Listed = 1,
    Sold = 2,
    AllocatedToBuild = 3
}

public sealed class PartialSaleRecord
{
    public DateTime SoldAt { get; set; } = DateTime.Now;
    public string Description { get; set; } = "";
    public double CostAllocated { get; set; }
    public double SalePrice { get; set; }
    public double Expenses { get; set; }
    public double RealisedProfit => Math.Round(SalePrice - CostAllocated - Expenses, 2);
}

public sealed class InventoryItem
{
    public int Id { get; set; }
    public int? FlipId { get; set; }
    public string Name { get; set; } = "";
    public InventoryStatus Status { get; set; } = InventoryStatus.InStock;
    public int? ParentLotId { get; set; }
    public int? TransferredToBuildId { get; set; }

    public string ListingId { get; set; } = "";
    public string RuleKey { get; set; } = "";
    public string Source { get; set; } = "Marktplaats";

    public double PurchasePrice { get; set; }
    public double ShippingCost { get; set; }
    public double PartsCost { get; set; }
    public double RepairCost { get; set; }
    public double TransferredPartsCost { get; set; }
    public double SellingFees { get; set; }

    public double? AskingPrice { get; set; }
    public double? RealisedSalePrice { get; set; }

    public DateTime BoughtAt { get; set; } = DateTime.Now;
    public DateTime? ListedAt { get; set; }
    public DateTime? SoldAt { get; set; }

    public List<PartialSaleRecord> PartialSales { get; set; } = new List<PartialSaleRecord>();

    public double TotalExpenses => Math.Round(ShippingCost + PartsCost + RepairCost + SellingFees, 2);
    public double BaseCost => Math.Round(PurchasePrice + ShippingCost + PartsCost + RepairCost + TransferredPartsCost, 2);
    public double PartialSoldCost => Math.Round(PartialSales.Sum(p => p.CostAllocated), 2);
    public double RemainingInventoryCost => Status is InventoryStatus.Sold or InventoryStatus.AllocatedToBuild
        ? 0
        : Math.Max(0, Math.Round(BaseCost - PartialSoldCost, 2));

    public double RealisedProfit
    {
        get
        {
            double partial = PartialSales.Sum(p => p.RealisedProfit);
            if (Status == InventoryStatus.Sold && RealisedSalePrice.HasValue)
            {
                double finalCostBasis = Math.Max(0, BaseCost - PartialSoldCost);
                return Math.Round(partial + (RealisedSalePrice.Value - finalCostBasis - SellingFees), 2);
            }
            return Math.Round(partial, 2);
        }
    }
}

public sealed class PendingBidRecord
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public double BidAmount { get; set; }
    public string ListingId { get; set; } = "";
    public string RuleKey { get; set; } = "";
    public DateTime PlacedAt { get; set; } = DateTime.Now;
    public bool Active { get; set; } = true;
}

public sealed class InventoryLedgerData
{
    public bool CashTrackingConfigured { get; set; }
    public bool ImportedLegacyFlips { get; set; }
    public double StartingCash { get; set; }
    public double CashBalance { get; set; }
    public int NextItemId { get; set; } = 1;
    public int NextBidId { get; set; } = 1;
    public List<InventoryItem> Items { get; set; } = new List<InventoryItem>();
    public List<PendingBidRecord> PendingBids { get; set; } = new List<PendingBidRecord>();
}

public sealed record InventoryFinancialSnapshot(
    double CashBalance,
    double InventoryCost,
    double PendingBidsTotal,
    double RealisedProfit,
    int OpenItemCount,
    int ListedItemCount,
    int SoldItemCount,
    int ActiveBidCount,
    bool CashConfigured = false);

// Full inventory & profit ledger (#35): tracks Bought, Listed, Sold, Pending Bids, expenses
// (shipping/parts/repairs/fees), lot cost allocation, stock-to-build cost transfers (zero double-counting),
// partial sales, corrections, and links back to original listing ID & winning search rule.
public class InventoryLedger
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true };

    private readonly string filePath;
    private readonly object syncLock = new object();
    private InventoryLedgerData data = new InventoryLedgerData();

    public InventoryLedger(string? dataDir = null)
    {
        string dir = dataDir ?? AppFiles.DataDirectory;
        filePath = Path.Combine(dir, "inventory.json");
    }

    public void Load()
    {
        lock (syncLock)
        {
            if (!File.Exists(filePath))
            {
                data = new InventoryLedgerData();
                return;
            }
            try
            {
                data = JsonSerializer.Deserialize<InventoryLedgerData>(File.ReadAllText(filePath)) ?? new InventoryLedgerData();
                data.Items ??= new List<InventoryItem>();
                data.PendingBids ??= new List<PendingBidRecord>();
                int maxItem = data.Items.Count > 0 ? data.Items.Max(i => i.Id) : 0;
                int maxBid = data.PendingBids.Count > 0 ? data.PendingBids.Max(b => b.Id) : 0;
                if (data.NextItemId <= maxItem) data.NextItemId = maxItem + 1;
                if (data.NextBidId <= maxBid) data.NextBidId = maxBid + 1;
            }
            catch (Exception ex)
            {
                BotLog.Write($"Couldn't read inventory.json ({ex.Message}), starting empty.");
                data = new InventoryLedgerData();
            }
        }
    }

    public void Save()
    {
        lock (syncLock)
        {
            SaveUnlocked();
        }
    }

    private void SaveUnlocked()
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = filePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(data, JsonOptions));
        File.Move(tmp, filePath, overwrite: true);
    }

    public void SetStartingCash(double amount)
    {
        lock (syncLock)
        {
            double clean = double.IsFinite(amount) ? Math.Round(amount, 2) : 0;
            if (!data.CashTrackingConfigured)
            {
                data.CashTrackingConfigured = true;
                data.StartingCash = clean;
                data.CashBalance = clean;
            }
            else
            {
                double delta = clean - data.StartingCash;
                data.StartingCash = clean;
                data.CashBalance = Math.Round(data.CashBalance + delta, 2);
            }
            SaveUnlocked();
        }
    }

    public void DisableCashTracking()
    {
        lock (syncLock)
        {
            data.CashTrackingConfigured = false;
            data.StartingCash = 0;
            data.CashBalance = 0;
            SaveUnlocked();
        }
    }

    // Imports existing legacy FlipTracker items ONCE on first load so existing flips.json entries
    // have matching FlipId-linked ledger entries without ever re-importing deleted items later.
    public int ImportLegacyFlipsOnce(IEnumerable<FlipItem> existingFlips)
    {
        lock (syncLock)
        {
            if (data.ImportedLegacyFlips)
            {
                return 0;
            }

            int imported = 0;
            HashSet<int> existingFlipIds = data.Items
                .Where(i => i.FlipId.HasValue)
                .Select(i => i.FlipId!.Value)
                .ToHashSet();

            foreach (FlipItem f in existingFlips)
            {
                if (existingFlipIds.Contains(f.Id))
                {
                    continue;
                }

                InventoryItem item = new InventoryItem
                {
                    Id = data.NextItemId++,
                    FlipId = f.Id,
                    Name = (f.Name ?? "").Trim(),
                    Status = f.SellPrice.HasValue ? InventoryStatus.Sold : InventoryStatus.InStock,
                    PurchasePrice = CleanPositive(f.BuyPrice),
                    PartsCost = CleanPositive(f.PartsCost),
                    RealisedSalePrice = f.SellPrice.HasValue ? CleanPositive(f.SellPrice.Value) : null,
                    BoughtAt = f.BoughtAt,
                    SoldAt = f.SoldAt
                };
                data.Items.Add(item);
                imported++;
            }

            data.ImportedLegacyFlips = true;
            if (imported > 0 || File.Exists(filePath))
            {
                SaveUnlocked();
            }
            return imported;
        }
    }

    public InventoryItem RecordPurchase(
        string name,
        double purchasePrice,
        double shippingCost = 0,
        string listingId = "",
        string ruleKey = "",
        string source = "Marktplaats",
        DateTime? boughtAt = null,
        int? flipId = null)
    {
        double cleanBuy = CleanPositive(purchasePrice);
        double cleanShip = CleanPositive(shippingCost);
        lock (syncLock)
        {
            InventoryItem item = new InventoryItem
            {
                Id = data.NextItemId++,
                FlipId = flipId,
                Name = (name ?? "").Trim(),
                Status = InventoryStatus.InStock,
                ListingId = listingId ?? "",
                RuleKey = ruleKey ?? "",
                Source = string.IsNullOrWhiteSpace(source) ? "Marktplaats" : source,
                PurchasePrice = cleanBuy,
                ShippingCost = cleanShip,
                BoughtAt = boughtAt ?? DateTime.Now
            };
            data.Items.Add(item);
            if (data.CashTrackingConfigured)
            {
                data.CashBalance = Math.Round(data.CashBalance - cleanBuy - cleanShip, 2);
            }
            SaveUnlocked();
            return item;
        }
    }

    public InventoryItem? GetByFlipId(int flipId)
    {
        lock (syncLock)
        {
            return data.Items.FirstOrDefault(i => i.FlipId == flipId);
        }
    }

    public InventoryItem? AddExpensesByFlipId(int flipId, double shipping = 0, double parts = 0, double repairs = 0, double fees = 0)
    {
        InventoryItem? found = GetByFlipId(flipId);
        return found != null ? AddExpenses(found.Id, shipping, parts, repairs, fees) : null;
    }

    public InventoryItem? MarkSoldByFlipId(int flipId, double salePrice, double extraExpenses = 0, DateTime? soldAt = null)
    {
        InventoryItem? found = GetByFlipId(flipId);
        return found != null ? MarkSold(found.Id, salePrice, extraExpenses, soldAt) : null;
    }

    public InventoryItem? DeleteByFlipId(int flipId)
    {
        lock (syncLock)
        {
            InventoryItem? existing = data.Items.FirstOrDefault(i => i.FlipId == flipId);
            if (existing == null)
            {
                return null;
            }

            data.Items.Remove(existing);
            if (data.CashTrackingConfigured)
            {
                double spent = existing.PurchasePrice + existing.ShippingCost + existing.PartsCost + existing.RepairCost + existing.SellingFees;
                double received = (existing.Status == InventoryStatus.Sold ? (existing.RealisedSalePrice ?? 0) : 0) +
                                  existing.PartialSales.Sum(p => p.SalePrice - p.Expenses);
                data.CashBalance = Math.Round(data.CashBalance + spent - received, 2);
            }
            SaveUnlocked();
            return existing;
        }
    }

    public InventoryItem RestoreFromFlip(FlipItem flip, string listingId = "", string ruleKey = "", string source = "Marktplaats")
    {
        lock (syncLock)
        {
            InventoryItem? existing = data.Items.FirstOrDefault(i => i.FlipId == flip.Id);
            if (existing != null)
            {
                return existing;
            }

            InventoryItem item = new InventoryItem
            {
                Id = data.NextItemId++,
                FlipId = flip.Id,
                Name = (flip.Name ?? "").Trim(),
                Status = flip.SellPrice.HasValue ? InventoryStatus.Sold : InventoryStatus.InStock,
                ListingId = listingId ?? "",
                RuleKey = ruleKey ?? "",
                Source = string.IsNullOrWhiteSpace(source) ? "Marktplaats" : source,
                PurchasePrice = CleanPositive(flip.BuyPrice),
                PartsCost = CleanPositive(flip.PartsCost),
                RealisedSalePrice = flip.SellPrice.HasValue ? CleanPositive(flip.SellPrice.Value) : null,
                BoughtAt = flip.BoughtAt,
                SoldAt = flip.SoldAt
            };
            data.Items.Add(item);
            if (data.CashTrackingConfigured)
            {
                double delta = (item.RealisedSalePrice ?? 0) - item.PurchasePrice - item.PartsCost;
                data.CashBalance = Math.Round(data.CashBalance + delta, 2);
            }
            SaveUnlocked();
            return item;
        }
    }

    // Allocates a lot purchase cost ONCE across all child items so the allocated purchase prices
    // sum to EXACT totalPurchasePrice (rounding remainder assigned to the last item).
    public List<InventoryItem> RecordLotPurchase(
        double totalPurchasePrice,
        IReadOnlyList<string> itemNames,
        IReadOnlyList<double>? weights = null,
        double totalShipping = 0,
        string listingId = "",
        string ruleKey = "",
        string source = "Marktplaats",
        DateTime? boughtAt = null)
    {
        if (itemNames == null || itemNames.Count == 0)
        {
            return new List<InventoryItem>();
        }

        double cleanTotal = CleanPositive(totalPurchasePrice);
        double cleanShip = CleanPositive(totalShipping);
        double[] buyAlloc = AllocateExact(cleanTotal, itemNames.Count, weights);
        double[] shipAlloc = AllocateExact(cleanShip, itemNames.Count, weights);

        lock (syncLock)
        {
            int lotGroupId = data.NextItemId;
            List<InventoryItem> created = new List<InventoryItem>(itemNames.Count);
            DateTime when = boughtAt ?? DateTime.Now;
            for (int i = 0; i < itemNames.Count; i++)
            {
                InventoryItem item = new InventoryItem
                {
                    Id = data.NextItemId++,
                    Name = (itemNames[i] ?? "").Trim(),
                    Status = InventoryStatus.InStock,
                    ParentLotId = lotGroupId,
                    ListingId = listingId ?? "",
                    RuleKey = ruleKey ?? "",
                    Source = string.IsNullOrWhiteSpace(source) ? "Marktplaats" : source,
                    PurchasePrice = buyAlloc[i],
                    ShippingCost = shipAlloc[i],
                    BoughtAt = when
                };
                data.Items.Add(item);
                created.Add(item);
            }
            if (data.CashTrackingConfigured)
            {
                data.CashBalance = Math.Round(data.CashBalance - cleanTotal - cleanShip, 2);
            }
            SaveUnlocked();
            return created;
        }
    }

    // Moves a stock item (e.g. an SSD) into a PC build: transfers its cost basis once with zero double-counting.
    public bool TransferStockItemToBuild(int stockItemId, int targetBuildItemId, out string error)
    {
        error = "";
        lock (syncLock)
        {
            if (stockItemId == targetBuildItemId)
            {
                error = "Cannot transfer an item into itself.";
                return false;
            }
            InventoryItem? part = data.Items.FirstOrDefault(i => i.Id == stockItemId);
            InventoryItem? build = data.Items.FirstOrDefault(i => i.Id == targetBuildItemId);
            if (part == null || build == null)
            {
                error = "Item not found.";
                return false;
            }
            if (part.Status is InventoryStatus.Sold or InventoryStatus.AllocatedToBuild)
            {
                error = "Part is no longer available in stock.";
                return false;
            }
            if (build.Status is InventoryStatus.Sold or InventoryStatus.AllocatedToBuild)
            {
                error = "Target build is already closed.";
                return false;
            }

            double transferCost = part.RemainingInventoryCost;
            part.Status = InventoryStatus.AllocatedToBuild;
            part.TransferredToBuildId = build.Id;
            build.TransferredPartsCost = Math.Round(build.TransferredPartsCost + transferCost, 2);
            SaveUnlocked();
            return true;
        }
    }

    public InventoryItem? AddExpenses(int itemId, double shipping = 0, double parts = 0, double repairs = 0, double fees = 0)
    {
        double s = CleanPositive(shipping);
        double p = CleanPositive(parts);
        double r = CleanPositive(repairs);
        double f = CleanPositive(fees);
        lock (syncLock)
        {
            InventoryItem? item = data.Items.FirstOrDefault(i => i.Id == itemId);
            if (item == null) return null;
            item.ShippingCost = Math.Round(item.ShippingCost + s, 2);
            item.PartsCost = Math.Round(item.PartsCost + p, 2);
            item.RepairCost = Math.Round(item.RepairCost + r, 2);
            item.SellingFees = Math.Round(item.SellingFees + f, 2);
            if (data.CashTrackingConfigured)
            {
                data.CashBalance = Math.Round(data.CashBalance - s - p - r - f, 2);
            }
            SaveUnlocked();
            return item;
        }
    }

    // Marks an item as Listed at an asking price — creates NO profit and leaves CashBalance unchanged.
    public InventoryItem? MarkListed(int itemId, double askingPrice, DateTime? listedAt = null)
    {
        double cleanAsk = CleanPositive(askingPrice);
        lock (syncLock)
        {
            InventoryItem? item = data.Items.FirstOrDefault(i => i.Id == itemId);
            if (item == null || item.Status == InventoryStatus.Sold || item.Status == InventoryStatus.AllocatedToBuild)
            {
                return null;
            }
            item.Status = InventoryStatus.Listed;
            item.AskingPrice = cleanAsk;
            item.ListedAt = listedAt ?? DateTime.Now;
            SaveUnlocked();
            return item;
        }
    }

    // Marks an item Sold with actual realised proceeds & optional extra expenses/fees.
    public InventoryItem? MarkSold(int itemId, double salePrice, double extraExpenses = 0, DateTime? soldAt = null)
    {
        double cleanSale = CleanPositive(salePrice);
        double cleanExp = CleanPositive(extraExpenses);
        lock (syncLock)
        {
            InventoryItem? item = data.Items.FirstOrDefault(i => i.Id == itemId);
            if (item == null || item.Status == InventoryStatus.AllocatedToBuild)
            {
                return null;
            }
            double prevSale = item.Status == InventoryStatus.Sold ? (item.RealisedSalePrice ?? 0) : 0;
            item.SellingFees = Math.Round(item.SellingFees + cleanExp, 2);
            item.RealisedSalePrice = cleanSale;
            item.Status = InventoryStatus.Sold;
            item.SoldAt = soldAt ?? DateTime.Now;
            if (data.CashTrackingConfigured)
            {
                data.CashBalance = Math.Round(data.CashBalance + (cleanSale - prevSale) - cleanExp, 2);
            }
            SaveUnlocked();
            return item;
        }
    }

    public PartialSaleRecord? RecordPartialSale(int itemId, string description, double allocatedCost, double salePrice, double expenses = 0, DateTime? soldAt = null)
    {
        double cleanCost = CleanPositive(allocatedCost);
        double cleanSale = CleanPositive(salePrice);
        double cleanExp = CleanPositive(expenses);
        lock (syncLock)
        {
            InventoryItem? item = data.Items.FirstOrDefault(i => i.Id == itemId);
            if (item == null || item.Status == InventoryStatus.Sold || item.Status == InventoryStatus.AllocatedToBuild)
            {
                return null;
            }
            double cappedCost = Math.Min(cleanCost, item.RemainingInventoryCost);
            PartialSaleRecord rec = new PartialSaleRecord
            {
                SoldAt = soldAt ?? DateTime.Now,
                Description = (description ?? "").Trim(),
                CostAllocated = Math.Round(cappedCost, 2),
                SalePrice = cleanSale,
                Expenses = cleanExp
            };
            item.PartialSales.Add(rec);
            if (data.CashTrackingConfigured)
            {
                data.CashBalance = Math.Round(data.CashBalance + cleanSale - cleanExp, 2);
            }
            SaveUnlocked();
            return rec;
        }
    }

    public bool CorrectPurchasePrice(int itemId, double correctedPurchasePrice)
    {
        double clean = CleanPositive(correctedPurchasePrice);
        lock (syncLock)
        {
            InventoryItem? item = data.Items.FirstOrDefault(i => i.Id == itemId);
            if (item == null) return false;
            double diff = clean - item.PurchasePrice;
            item.PurchasePrice = clean;
            if (data.CashTrackingConfigured)
            {
                data.CashBalance = Math.Round(data.CashBalance - diff, 2);
            }
            SaveUnlocked();
            return true;
        }
    }

    // Records a pending bid — leaves CashBalance and InventoryCost strictly unchanged!
    public PendingBidRecord AddPendingBid(string name, double amount, string listingId = "", string ruleKey = "")
    {
        double cleanAmount = CleanPositive(amount);
        lock (syncLock)
        {
            PendingBidRecord bid = new PendingBidRecord
            {
                Id = data.NextBidId++,
                Name = (name ?? "").Trim(),
                BidAmount = cleanAmount,
                ListingId = listingId ?? "",
                RuleKey = ruleKey ?? "",
                PlacedAt = DateTime.Now,
                Active = true
            };
            data.PendingBids.Add(bid);
            SaveUnlocked();
            return bid;
        }
    }

    public bool ClosePendingBid(int bidId)
    {
        lock (syncLock)
        {
            PendingBidRecord? bid = data.PendingBids.FirstOrDefault(b => b.Id == bidId && b.Active);
            if (bid == null) return false;
            bid.Active = false;
            SaveUnlocked();
            return true;
        }
    }

    public InventoryItem? GetById(int id)
    {
        lock (syncLock) { return data.Items.FirstOrDefault(i => i.Id == id); }
    }

    public List<InventoryItem> GetAllItems()
    {
        lock (syncLock) { return data.Items.ToList(); }
    }

    public List<InventoryItem> GetOpenItems()
    {
        lock (syncLock) { return data.Items.Where(i => i.Status is InventoryStatus.InStock or InventoryStatus.Listed).ToList(); }
    }

    public List<PendingBidRecord> GetActiveBids()
    {
        lock (syncLock) { return data.PendingBids.Where(b => b.Active).ToList(); }
    }

    public InventoryFinancialSnapshot GetFinancialSnapshot()
    {
        lock (syncLock)
        {
            double invCost = Math.Round(data.Items.Sum(i => i.RemainingInventoryCost), 2);
            double bids = Math.Round(data.PendingBids.Where(b => b.Active).Sum(b => b.BidAmount), 2);
            double profit = Math.Round(data.Items.Sum(i => i.RealisedProfit), 2);
            int openCount = data.Items.Count(i => i.Status is InventoryStatus.InStock or InventoryStatus.Listed);
            int listedCount = data.Items.Count(i => i.Status == InventoryStatus.Listed);
            int soldCount = data.Items.Count(i => i.Status == InventoryStatus.Sold);
            int bidCount = data.PendingBids.Count(b => b.Active);
            return new InventoryFinancialSnapshot(
                CashBalance: Math.Round(data.CashBalance, 2),
                InventoryCost: invCost,
                PendingBidsTotal: bids,
                RealisedProfit: profit,
                OpenItemCount: openCount,
                ListedItemCount: listedCount,
                SoldItemCount: soldCount,
                ActiveBidCount: bidCount,
                CashConfigured: data.CashTrackingConfigured);
        }
    }

    public string BuildInventorySummaryHtml(bool dutch = false)
    {
        InventoryFinancialSnapshot snap = GetFinancialSnapshot();
        List<InventoryItem> open = GetOpenItems();
        StringBuilder sb = new StringBuilder();
        sb.AppendLine(dutch ? "📦 <b>Voorraad &amp; Kasboek</b>\n" : "📦 <b>Inventory &amp; Profit Ledger</b>\n");
        if (snap.CashConfigured)
        {
            sb.AppendLine(dutch
                ? $"💵 Kas: <b>{Listing.FormatEuro(snap.CashBalance)}</b>"
                : $"💵 Cash: <b>{Listing.FormatEuro(snap.CashBalance)}</b>");
        }
        else
        {
            sb.AppendLine(dutch
                ? "💵 Kas: <i>niet ingesteld</i> (stel in met <code>/cash 500</code>)"
                : "💵 Cash: <i>not set</i> (set with <code>/cash 500</code>)");
        }
        sb.AppendLine(dutch
            ? $"📦 Voorraadwaarde: <b>{Listing.FormatEuro(snap.InventoryCost)}</b> ({snap.OpenItemCount} open, {snap.ListedItemCount} te koop)"
            : $"📦 Inventory cost: <b>{Listing.FormatEuro(snap.InventoryCost)}</b> ({snap.OpenItemCount} open, {snap.ListedItemCount} listed)");
        sb.AppendLine(dutch
            ? $"⏳ Open biedingen: <b>{Listing.FormatEuro(snap.PendingBidsTotal)}</b> ({snap.ActiveBidCount})"
            : $"⏳ Pending bids: <b>{Listing.FormatEuro(snap.PendingBidsTotal)}</b> ({snap.ActiveBidCount})");
        sb.AppendLine(dutch
            ? $"🏆 Gerealiseerde winst: <b>{FlipTracker.FormatSignedEuro(snap.RealisedProfit)}</b> ({snap.SoldItemCount} verkocht)"
            : $"🏆 Realised profit: <b>{FlipTracker.FormatSignedEuro(snap.RealisedProfit)}</b> ({snap.SoldItemCount} sold)");

        if (open.Count > 0)
        {
            sb.AppendLine(dutch ? "\n📋 <b>Open voorraad:</b>" : "\n📋 <b>Open stock:</b>");
            foreach (InventoryItem item in open.TakeLast(10))
            {
                string statusTag = item.Status == InventoryStatus.Listed && item.AskingPrice.HasValue
                    ? $" · listed {Listing.FormatEuro(item.AskingPrice.Value)}"
                    : "";
                sb.AppendLine($"• #{item.Id} {System.Net.WebUtility.HtmlEncode(item.Name)} — cost {Listing.FormatEuro(item.RemainingInventoryCost)}{statusTag}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static double CleanPositive(double val) => double.IsFinite(val) && val > 0 ? Math.Round(val, 2) : 0;

    private static double[] AllocateExact(double total, int count, IReadOnlyList<double>? weights)
    {
        double[] result = new double[count];
        if (count == 0 || total <= 0) return result;

        double[] w = new double[count];
        double weightSum = 0;
        for (int i = 0; i < count; i++)
        {
            double wi = weights != null && i < weights.Count && double.IsFinite(weights[i]) && weights[i] > 0 ? weights[i] : 1.0;
            w[i] = wi;
            weightSum += wi;
        }

        double allocatedSoFar = 0;
        for (int i = 0; i < count; i++)
        {
            if (i == count - 1)
            {
                result[i] = Math.Round(Math.Max(0, total - allocatedSoFar), 2);
            }
            else
            {
                double share = Math.Round(total * (w[i] / weightSum), 2);
                result[i] = share;
                allocatedSoFar = Math.Round(allocatedSoFar + share, 2);
            }
        }
        return result;
    }
}
