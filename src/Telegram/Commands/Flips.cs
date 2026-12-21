using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

public partial class CommandHandler
{
    private async Task HandleBudgetCommand(string text)
    {
        string arg = text.Length > 7 ? text.Substring(7).Trim() : "";
        if (arg == "")
        {
            double openInvested = session.FlipTracker.OpenItems.Sum(i => i.TotalCost);
            string status = session.Settings.IsBudgetActive
                ? $"👛 <b>Available flip budget:</b> <b>{Listing.FormatEuro(session.Settings.BudgetEuros)}</b>\n📦 Currently invested in open inventory: {Listing.FormatEuro(openInvested)}\n\nAlerts priced above your budget get a <code>💸 Over budget</code> tag.\nBudget auto-updates when you log /bought, /parts, and /sold.\n\nSet a new budget with <code>/budget 400</code> or turn off with <code>/budget off</code>."
                : $"👛 <b>Budget awareness is OFF.</b>\n📦 Open inventory invested: {Listing.FormatEuro(openInvested)}\n\nEnable it with e.g. <code>/budget 500</code> — alerts above your remaining budget will show a <code>💸 Over budget</code> tag.";
            await ui.SendText(status, HomeButtonMarkup(), parseMode: "HTML");
            return;
        }

        if (arg.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            session.Settings.BudgetEnabled = false;
            session.Settings.BudgetEuros = 0;
            session.Settings.Save();
            await ui.SendText("👛 Budget tagging turned OFF.");
            return;
        }

        if (!TryParseEuro(arg, out double amount) || amount < 0)
        {
            await ui.SendText("❌ Use <code>/budget 500</code> or <code>/budget off</code>.", parseMode: "HTML");
            return;
        }

        if (amount == 0)
        {
            session.Settings.BudgetEnabled = false;
            session.Settings.BudgetEuros = 0;
            session.Settings.Save();
            await ui.SendText("👛 Budget tagging turned OFF.");
            return;
        }

        session.Settings.BudgetEnabled = true;
        session.Settings.BudgetEuros = Math.Round(amount, 2);
        session.Settings.Save();
        await ui.SendText(
            $"👛 Budget set to <b>{Listing.FormatEuro(session.Settings.BudgetEuros)}</b>. Alerts above this will be tagged 💸 Over budget, and /bought / /parts / /sold will auto-update it.",
            parseMode: "HTML");
    }

    private async Task HandleBoughtCommand(string text)
    {
        string rest = text.Length > 7 ? text.Substring(7).Trim() : "";
        if (rest == "")
        {
            step = "flip_name";
            await ui.SendText(L("🛒 What item did you buy? (or /cancel)", "🛒 Welk item heb je gekocht? (of /cancel)"));
            return;
        }

        string[] parts = rest.Split(';', StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || parts[0] == "" || !TryParseEuro(parts[1], out double price) || price < 0)
        {
            await ui.SendText(
                "Use <code>/bought item name;price</code>, or tap <b>➕ Log purchase</b> in /profit!",
                parseMode: "HTML");
            return;
        }

        var (item, _) = session.RecordFlipPurchase(parts[0], price);
        string budgetNote = session.Settings.IsBudgetActive ? $"\n👛 Budget left: {Listing.FormatEuro(session.Settings.BudgetEuros)}" : "";
        await ui.SendText(
            $"🛒 Logged #{item.Id}: <b>{Encode(item.Name)}</b> bought for {Listing.FormatEuro(item.BuyPrice)}.{budgetNote}",
            Telegram.InlineKeyboard(new[] { new[] { Telegram.CallbackButton("💰 Open Flips", "flip:home") } }),
            parseMode: "HTML");
    }
    private async Task HandlePartsCommand(string text)
    {
        string rest = text.Length > 6 ? text.Substring(6).Trim() : "";
        string[] parts = rest.Split(';', StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || parts[0] == "" || !TryParseEuro(parts[1], out double cost) || cost < 0)
        {
            await ui.SendText("Use <code>/parts #1;12.50</code>, or tap the item inside /profit.", parseMode: "HTML");
            return;
        }

        FlipItem? item = session.RecordFlipParts(parts[0], cost);
        if (item == null)
        {
            await ui.SendText($"❌ Couldn't find flip \"{parts[0]}\". Send /profit to see your open items.");
            return;
        }

        await ui.SendText(
            $"🔧 Added {Listing.FormatEuro(cost)} parts to #{item.Id} <b>{Encode(item.Name)}</b> (total cost: {Listing.FormatEuro(item.TotalCost)}).",
            parseMode: "HTML");
    }
    private async Task HandleSoldCommand(string text)
    {
        string rest = text.Length > 5 ? text.Substring(5).Trim() : "";
        string[] parts = rest.Split(';', StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || parts[0] == "" || !TryParseEuro(parts[1], out double sellPrice) || sellPrice < 0)
        {
            await ui.SendText("Use <code>/sold #1;135</code>, or tap the item inside /profit.", parseMode: "HTML");
            return;
        }

        FlipItem? item = session.RecordFlipSold(parts[0], sellPrice);
        if (item == null)
        {
            await ui.SendText($"❌ Couldn't find flip \"{parts[0]}\". Send /profit to see your open items.");
            return;
        }

        await SendSaleCelebration(item);
    }

    private async Task HandleCashCommand(string text)
    {
        string arg = text.Length > 5 ? text.Substring(5).Trim() : "";
        if (arg == "")
        {
            InventoryFinancialSnapshot snap = session.Inventory.GetFinancialSnapshot();
            string msg = snap.CashConfigured
                ? $"💵 <b>Ledger cash:</b> <b>{Listing.FormatEuro(snap.CashBalance)}</b>\nUse <code>/cash 500</code> to adjust starting cash or <code>/cash off</code> to hide cash tracking."
                : "💵 <b>Ledger cash tracking is OFF.</b>\nSet your starting cash with e.g. <code>/cash 500</code>.";
            await ui.SendText(msg, HomeButtonMarkup(), parseMode: "HTML");
            return;
        }

        if (arg.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            session.Inventory.DisableCashTracking();
            await ui.SendText("💵 Ledger cash tracking hidden.");
            return;
        }

        if (!TryParseEuro(arg, out double amount) || amount < 0)
        {
            await ui.SendText("❌ Use <code>/cash 500</code> or <code>/cash off</code>.", parseMode: "HTML");
            return;
        }

        session.Inventory.SetStartingCash(amount);
        InventoryFinancialSnapshot updated = session.Inventory.GetFinancialSnapshot();
        await ui.SendText(
            $"💵 Ledger cash set to <b>{Listing.FormatEuro(updated.CashBalance)}</b> (updates automatically on purchases, parts, and sales).",
            parseMode: "HTML");
    }

    private async Task HandleListedCommand(string text)
    {
        string rest = text.Length > 7 ? text.Substring(7).Trim() : "";
        string[] parts = rest.Split(';', StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || !int.TryParse(parts[0].TrimStart('#'), out int id) || !TryParseEuro(parts[1], out double ask) || ask < 0)
        {
            await ui.SendText("Use <code>/listed #1;179</code> to mark an inventory item as listed (no profit booked until sold).", parseMode: "HTML");
            return;
        }

        InventoryItem? updated = session.Inventory.MarkListed(id, ask);
        if (updated == null)
        {
            await ui.SendText($"❌ Couldn't find open inventory item #{id}. Send /inv to inspect stock.");
            return;
        }

        await ui.SendText(
            $"📝 Listed #{updated.Id} <b>{Encode(updated.Name)}</b> at {Listing.FormatEuro(ask)} (realised profit unchanged until sold).",
            parseMode: "HTML");
    }

    private async Task HandleBidCommand(string text)
    {
        string rest = text.Length > 4 ? text.Substring(4).Trim() : "";
        string[] parts = rest.Split(';', StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || parts[0] == "" || !TryParseEuro(parts[1], out double bidAmount) || bidAmount <= 0)
        {
            await ui.SendText("Use <code>/bid DDR4 16GB;35</code> to record a pending bid (cash stays unchanged).", parseMode: "HTML");
            return;
        }

        PendingBidRecord bid = session.Inventory.AddPendingBid(parts[0], bidAmount);
        InventoryFinancialSnapshot snap = session.Inventory.GetFinancialSnapshot();
        await ui.SendText(
            $"⏳ Recorded pending bid #{bid.Id}: <b>{Encode(bid.Name)}</b> for {Listing.FormatEuro(bid.BidAmount)}.\n" +
            $"Pending bids total: {Listing.FormatEuro(snap.PendingBidsTotal)} · Cash unchanged ({Listing.FormatEuro(snap.CashBalance)}).",
            parseMode: "HTML");
    }

    private async Task HandleBuildsCommand()
    {
        ProductCatalog catalog = new ProductCatalog(session.DataDir);
        List<BuildSuggestion> suggestions = PcBuildAdvisor.SuggestBuildsFromInventory(session.Inventory, catalog);
        await ui.SendText(PcBuildAdvisor.FormatSuggestionsHtml(suggestions), HomeButtonMarkup(), parseMode: "HTML");
    }
    private async Task SendSaleCelebration(FlipItem item)
    {
        double profit = item.Profit ?? 0;
        string roi = item.TotalCost > 0 ? $" ({Math.Round(profit / item.TotalCost * 100)}% ROI)" : "";
        await ui.SendText(
            $"🎉 Sold #{item.Id} <b>{Encode(item.Name)}</b>!\n" +
            $"Cost {Listing.FormatEuro(item.TotalCost)} → Sold {Listing.FormatEuro(item.SellPrice ?? 0)} = <b>{FlipTracker.FormatSignedEuro(profit)}{roi}</b>",
            Telegram.InlineKeyboard(new[] { new[] { Telegram.CallbackButton("💰 Flips & Profit", "flip:home") } }),
            parseMode: "HTML");
    }
    private async Task HandleFlipCallback(string callbackId, long messageId, string[] parts)
    {
        string sub = parts[1];
        if (sub == "home")
        {
            step = "";
            await ui.AnswerCallbackQuery(callbackId);
            await SendFlipsMenu(messageId);
        }
        else if (sub == "new")
        {
            step = "flip_name";
            await ui.AnswerCallbackQuery(callbackId);
            await ui.SendText(L(
                "🛒 What item did you buy? (e.g. Samsung Odyssey G5) (or /cancel)",
                "🛒 Welk item heb je gekocht? (bijv. Samsung Odyssey G5) (of /cancel)"));
        }
        else if (sub == "item" && parts.Length >= 3 && int.TryParse(parts[2], out int flipId))
        {
            FlipItem? item = session.FlipTracker.GetById(flipId);
            if (item == null)
            {
                await ui.AnswerCallbackQuery(callbackId, "Flip not found");
                await SendFlipsMenu(messageId);
                return;
            }

            await ui.AnswerCallbackQuery(callbackId);
            await SendFlipDetail(item, messageId);
        }
        else if (sub == "parts" && parts.Length >= 3 && int.TryParse(parts[2], out int partsId))
        {
            editFlipId = partsId;
            step = "flip_parts";
            await ui.AnswerCallbackQuery(callbackId);
            await ui.SendText(L(
                "🔧 How much did the repair parts cost? (e.g. 12.50) (or /cancel)",
                "🔧 Hoeveel kostten de onderdelen? (bijv. 12.50) (of /cancel)"));
        }
        else if (sub == "sold" && parts.Length >= 3 && int.TryParse(parts[2], out int soldId))
        {
            editFlipId = soldId;
            step = "flip_sold";
            await ui.AnswerCallbackQuery(callbackId);
            await ui.SendText(L(
                "💵 How much did you sell it for? (e.g. 135) (or /cancel)",
                "💵 Voor hoeveel heb je het verkocht? (bijv. 135) (of /cancel)"));
        }
        else if (sub == "del" && parts.Length >= 3 && int.TryParse(parts[2], out int delId))
        {
            FlipItem? deleted = session.DeleteFlip(delId);
            if (deleted == null)
            {
                await ui.AnswerCallbackQuery(callbackId, "Already deleted");
                await SendFlipsMenu(messageId);
                return;
            }

            lastDeletedFlip = deleted;
            await ui.AnswerCallbackQuery(callbackId, "Deleted");
            await ui.EditMessage(
                messageId,
                $"🗑️ Deleted flip #{deleted.Id} <b>{Encode(deleted.Name)}</b>.",
                UndoMarkup("undo:flip", "flip:home", "💰 Flips & Profit"),
                parseMode: "HTML");
        }
        else
        {
            await ui.AnswerCallbackQuery(callbackId);
        }
    }
    private async Task SendFlipsMenu(long? editMessageId = null)
    {
        string text = session.FlipTracker.BuildProfitSummary(session.Settings.IsDutch);
        List<object[]> rows = new List<object[]>
        {
            new[] { Telegram.CallbackButton(L("➕ Log Purchase", "➕ Aankoop toevoegen"), "flip:new") }
        };

        foreach (FlipItem item in session.FlipTracker.OpenItems.TakeLast(8))
        {
            string shortName = Telegram.SafeTruncate(item.Name, 25);
            rows.Add(new[] { Telegram.CallbackButton($"🔧 #{item.Id} {shortName} ({Listing.FormatEuro(item.TotalCost)})", $"flip:item:{item.Id}") });
        }

        rows.Add(new[] { Telegram.CallbackButton("🏠 Menu", "menu:home") });
        string markup = Telegram.InlineKeyboard(rows);

        if (editMessageId.HasValue)
        {
            await ui.EditMessage(editMessageId.Value, text, markup, parseMode: "HTML");
        }
        else
        {
            await ui.SendText(text, markup, parseMode: "HTML");
        }
    }
    private async Task SendFlipDetail(FlipItem item, long? editMessageId = null)
    {
        string text =
            $"🔧 <b>#{item.Id} {Encode(item.Name)}</b>\n\n" +
            $"🛒 {L("Bought", "Gekocht")}: <b>{Listing.FormatEuro(item.BuyPrice)}</b> ({item.BoughtAt:d MMM})\n" +
            $"🔩 {L("Parts", "Onderdelen")}: <b>{Listing.FormatEuro(item.PartsCost)}</b>\n" +
            $"💶 {L("Total cost", "Totale kosten")}: <b>{Listing.FormatEuro(item.TotalCost)}</b>";

        string markup = Telegram.InlineKeyboard(new[]
        {
            new[]
            {
                Telegram.CallbackButton(L("🔧 Add parts", "🔧 Onderdelen +"), $"flip:parts:{item.Id}"),
                Telegram.CallbackButton(L("💵 Mark sold", "💵 Verkocht"), $"flip:sold:{item.Id}")
            },
            new[]
            {
                Telegram.CallbackButton(L("🗑️ Delete", "🗑️ Verwijder"), $"flip:del:{item.Id}"),
                Telegram.CallbackButton(L("⬅️ Back", "⬅️ Terug"), "flip:home")
            }
        });

        if (editMessageId.HasValue)
        {
            await ui.EditMessage(editMessageId.Value, text, markup, parseMode: "HTML");
        }
        else
        {
            await ui.SendText(text, markup, parseMode: "HTML");
        }
    }
}
