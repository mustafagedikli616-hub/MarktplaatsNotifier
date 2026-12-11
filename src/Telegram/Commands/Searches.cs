using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

public partial class CommandHandler
{
    private async Task StartInteractiveAdd()
    {
        step = "add_search";
        pendingRule = new SearchRule();
        string markup = Telegram.InlineKeyboard(new[]
        {
            new[]
            {
                Telegram.CallbackButton(L("🎁 Starter Packs", "🎁 Startpakketten"), "menu:packs"),
                Telegram.CallbackButton(L("🏠 Menu", "🏠 Menu"), "menu:home")
            }
        });
        await session.Telegram.SendText(
            L("🔎 What do you want to search for?\nType words (e.g. <code>rtx 3070 under 140</code>), paste a Marktplaats URL, or tap Starter Packs below. (or /cancel)",
              "🔎 Waar wil je naar zoeken?\nTyp zoekwoorden (bijv. <code>rtx 3070 onder 140</code>), plak een Marktplaats link, of kies een Startpakket. (of /cancel)"),
            markup,
            parseMode: "HTML");
    }
    private static bool TryParseNaturalSearch(string text, out string query, out int maxPrice)
    {
        query = "";
        maxPrice = 0;

        if (text.Contains(';') || text.StartsWith('/') || text.Length > 80)
        {
            return false;
        }

        Match m1 = NaturalSearchPattern1.Match(text);
        if (m1.Success && int.TryParse(m1.Groups[2].Value, out int p1))
        {
            query = m1.Groups[1].Value.Trim();
            maxPrice = p1;
            return query.Length >= 2;
        }

        Match m2 = NaturalSearchPattern2.Match(text);
        if (m2.Success)
        {
            string numStr = m2.Groups[2].Success ? m2.Groups[2].Value : m2.Groups[3].Value;
            if (int.TryParse(numStr, out int p2))
            {
                query = m2.Groups[1].Value.Trim();
                maxPrice = p2;
                return query.Length >= 2;
            }
        }

        return false;
    }
    private async Task OfferNaturalSearchAdd(string query, int maxPrice)
    {
        if (session.SearchList.ContainsQuery(query))
        {
            await session.Telegram.SendText($"⚠️ \"{query}\" is already in your list.");
            return;
        }

        pendingRule = new SearchRule { Query = query, MaxPrice = maxPrice };
        step = "";

        string buttons = Telegram.InlineKeyboard(new[]
        {
            new[]
            {
                Telegram.CallbackButton(L("✅ Save now", "✅ Direct opslaan"), "url:save"),
                Telegram.CallbackButton(L("📂 Pick category", "📂 Kies categorie"), "nat:cat")
            },
            new[]
            {
                Telegram.CallbackButton(L("🚫 Skip words", "🚫 Skipwoorden"), "url:skip"),
                Telegram.CallbackButton(L("❌ Cancel", "❌ Annuleer"), "url:cancel")
            }
        });

        await session.Telegram.SendText(
            $"✨ <b>{L("Add this search?", "Deze zoekopdracht toevoegen?")}</b>\n" +
            $"• {L("Search", "Zoekterm")}: <b>{Encode(query)}</b>\n" +
            $"• {L("Max price", "Max prijs")}: <b>€{maxPrice}</b>\n" +
            $"• {L("Category", "Categorie")}: <b>All of Marktplaats</b>",
            buttons,
            parseMode: "HTML");
    }
    private async Task StartAddFromText(string searchText)
    {
        if (searchText.Contains(';'))
        {
            step = "";
            await session.Telegram.SendText("❌ Search text can't contain ';'. Try again with /add.");
            return;
        }

        if (session.SearchList.ContainsQuery(searchText))
        {
            step = "";
            await session.Telegram.SendText($"⚠️ \"{searchText}\" is already in your list.");
            return;
        }

        pendingRule = new SearchRule { Query = searchText };
        step = "add_price";
        await session.Telegram.SendText($"💶 What's the max price for \"{searchText}\"?\nJust the number, like 140. (or /cancel)");
    }
    private async Task StartAddFromUrl(string url)
    {
        if (!MarktplaatsUrlParser.TryParse(url, out ParsedMarktplaatsUrl? parsed, out string error))
        {
            step = "";
            await session.Telegram.SendText("❌ " + error);
            return;
        }

        if (session.SearchList.ContainsKey(SearchList.MakeKey(parsed!.Query, parsed.Category, parsed.SubCategory)))
        {
            step = "";
            await session.Telegram.SendText($"⚠️ \"{parsed.Query}\" is already in your list for that category.");
            return;
        }

        pendingRule = new SearchRule
        {
            Query = parsed.Query,
            MaxPrice = parsed.MaxPrice ?? 0,
            Category = parsed.Category,
            SubCategory = parsed.SubCategory
        };

        string catLabel = FormatCategory(pendingRule.Category, pendingRule.SubCategory);

        if (parsed.MaxPrice.HasValue)
        {
            step = "";
            string summary =
                $"🔗 <b>Found from Marktplaats link:</b>\n" +
                $"• Search: <b>{Encode(pendingRule.Query)}</b>\n" +
                $"• Max price: <b>€{pendingRule.MaxPrice}</b>\n" +
                $"• Category: <b>{Encode(catLabel)}</b>";

            string buttons = Telegram.InlineKeyboard(new[]
            {
                new[]
                {
                    Telegram.CallbackButton("✅ Save now", "url:save"),
                    Telegram.CallbackButton("🚫 Add skip words", "url:skip")
                },
                new[]
                {
                    Telegram.CallbackButton("💶 Change price", "url:price"),
                    Telegram.CallbackButton("❌ Cancel", "url:cancel")
                }
            });

            await session.Telegram.SendText(summary, buttons, parseMode: "HTML");
            return;
        }

        step = "add_price";
        await session.Telegram.SendText(
            $"🔗 Parsed from link:\n• Search: <b>{Encode(pendingRule.Query)}</b>\n• Category: <b>{Encode(catLabel)}</b>\n\n💶 What's your max price in whole euros? (or /cancel)",
            parseMode: "HTML");
    }
    private async Task HandleStepInput(string text, long messageId = 0)
    {
        if (await TryHandleCarStepInput(text))
        {
            return;
        }

        if (step == "add_search")
        {
            if (MarktplaatsUrlParser.IsMarktplaatsSearchUrl(text))
            {
                await StartAddFromUrl(text);
            }
            else if (TryParseNaturalSearch(text, out string q, out int p))
            {
                await OfferNaturalSearchAdd(q, p);
            }
            else
            {
                await StartAddFromText(text);
            }
        }
        else if (step == "add_price")
        {
            if (string.IsNullOrWhiteSpace(pendingRule.Query))
            {
                step = "";
                await session.Telegram.SendText("⚠️ That prompt expired. Send /add to add a search.");
                return;
            }

            string priceInput = text.Replace("€", "").Trim();
            if (!int.TryParse(priceInput, out int price) || price < 0)
            {
                await session.Telegram.SendText("❌ Send just a whole number (0 or higher), like 140. (or /cancel)");
                return;
            }

            pendingRule.MaxPrice = price;
            if (pendingRule.Category != "")
            {
                await AskSkipWordsForAdd();
            }
            else
            {
                await AskCategoryForAdd();
            }
        }
        else if (step == "add_category")
        {
            if (string.IsNullOrWhiteSpace(pendingRule.Query))
            {
                step = "";
                await session.Telegram.SendText("⚠️ That prompt expired. Send /add to add a search.");
                return;
            }

            if (!SearchList.TryParseCategory(text, out string cat, out int sub, out string catError))
            {
                await session.Telegram.SendText("❌ " + catError + " (or tap a button above, or /cancel)");
                return;
            }

            pendingRule.Category = cat;
            pendingRule.SubCategory = sub;
            await AskSkipWordsForAdd();
        }
        else if (step == "add_skip")
        {
            if (string.IsNullOrWhiteSpace(pendingRule.Query))
            {
                step = "";
                await session.Telegram.SendText("⚠️ That prompt expired. Send /add to add a search.");
                return;
            }

            pendingRule.SkipWords = ParseSkipWords(text);
            await AskUrgentForAdd();
        }
        else if (step == "add_urgent")
        {
            if (string.IsNullOrWhiteSpace(pendingRule.Query))
            {
                step = "";
                await session.Telegram.SendText("⚠️ That prompt expired. Send /add to add a search.");
                return;
            }

            string tierChoice = text.Trim().ToLowerInvariant();
            if (tierChoice is not ("urgent" or "yes" or "ja" or "normal" or "normaal" or "no" or "nee" or "slow" or "langzaam"))
            {
                await session.Telegram.SendText("❌ Tap a button above or type <code>urgent</code>, <code>normal</code>, or <code>slow</code>. (or /cancel)", parseMode: "HTML");
                return;
            }

            step = "";
            pendingRule.Urgent = tierChoice is "urgent" or "yes" or "ja";
            pendingRule.Slow = tierChoice is "slow" or "langzaam";
            SearchRule toSave = pendingRule;
            pendingRule = new SearchRule();
            string result = AppendAddBudgetWarning(toSave, session.SearchList.AddRule(toSave));
            await session.Telegram.SendText(result, HomeButtonMarkup(), parseMode: "HTML");
        }
        else if (step == "list_find")
        {
            step = "";
            await SendFilteredList(text);
        }
        else if (step == "price_lookup")
        {
            step = "";
            PriceCheckResult result = await lookupMarketPrice(session, text.Trim());
            await session.Telegram.SendText(PriceLookup.FormatHtml(result), HomeButtonMarkup(), parseMode: "HTML");
        }
        else if (step == "edit_price")
        {
            string priceInput = text.Replace("€", "").Trim();
            if (!int.TryParse(priceInput, out int price) || price < 0)
            {
                await session.Telegram.SendText("❌ Send a whole number (0 or higher), like 120. (or /cancel)");
                return;
            }

            SearchRule? rule = session.SearchList.FindById(editRuleId);
            step = "";
            if (rule == null)
            {
                await session.Telegram.SendText("⚠️ That search no longer exists.");
                return;
            }

            rule.MaxPrice = price;
            session.SearchList.UpdateRule(rule);
            session.AutoPrices.RemoveOverride(rule.Key);
            await SendSearchDetail(rule, editReturnPage);
        }
        else if (step == "edit_skip")
        {
            SearchRule? rule = session.SearchList.FindById(editRuleId);
            step = "";
            if (rule == null)
            {
                await session.Telegram.SendText("⚠️ That search no longer exists.");
                return;
            }

            rule.SkipWords = ParseSkipWords(text);
            session.SearchList.UpdateRule(rule);
            await SendSearchDetail(rule, editReturnPage);
        }
        else if (step == "flip_name")
        {
            pendingFlipName = text.Trim();
            step = "flip_price";
            await session.Telegram.SendText(
                $"💶 {L("How much did you pay for", "Hoeveel heb je betaald voor")} <b>{Encode(pendingFlipName)}</b>? (e.g. 50)",
                parseMode: "HTML");
        }
        else if (step == "flip_price")
        {
            if (!TryParseEuro(text, out double buyPrice) || buyPrice < 0)
            {
                await session.Telegram.SendText("❌ Send a price like 50 or 45.50. (or /cancel)");
                return;
            }

            step = "";
            FlipItem item = session.FlipTracker.AddPurchase(pendingFlipName, buyPrice);
            session.AdjustBudget(-buyPrice);
            await session.Telegram.SendText(
                $"🛒 Logged #{item.Id}: <b>{Encode(item.Name)}</b> ({Listing.FormatEuro(item.BuyPrice)}).",
                parseMode: "HTML");
            await SendFlipsMenu();
        }
        else if (step == "flip_parts")
        {
            if (!TryParseEuro(text, out double cost) || cost < 0)
            {
                await session.Telegram.SendText("❌ Send a cost like 12.50. (or /cancel)");
                return;
            }

            step = "";
            FlipItem? item = session.FlipTracker.AddParts($"#{editFlipId}", cost);
            if (item == null)
            {
                await session.Telegram.SendText("⚠️ That flip no longer exists.");
                return;
            }

            session.AdjustBudget(-cost);
            await SendFlipDetail(item);
        }
        else if (step == "flip_sold")
        {
            if (!TryParseEuro(text, out double sellPrice) || sellPrice < 0)
            {
                await session.Telegram.SendText("❌ Send the sale price like 135. (or /cancel)");
                return;
            }

            step = "";
            FlipItem? item = session.FlipTracker.MarkSold($"#{editFlipId}", sellPrice, out double? prevSellPrice);
            if (item == null)
            {
                await session.Telegram.SendText("⚠️ That flip no longer exists.");
                return;
            }

            session.AdjustBudget(sellPrice - (prevSellPrice ?? 0));
            await SendSaleCelebration(item);
        }
        else if (step == "watch_target")
        {
            WatchItem? item = session.Watchlist.Get(targetWatchId);
            if (item == null)
            {
                step = "";
                await session.Telegram.SendText("⚠️ That listing is no longer in your watchlist.");
                return;
            }

            if (!TryParseEuro(text, out double target) || target < 0)
            {
                await session.Telegram.SendText("❌ Send a number like 80 (or 0 to alert on any drop). (or /cancel)");
                return;
            }

            step = "";
            if (!session.Watchlist.TryUpdateTargetPrice(targetWatchId, target))
            {
                await session.Telegram.SendText("⚠️ That listing is no longer in your watchlist.");
                return;
            }

            string note = target > 0 ? $"≤ {Listing.FormatEuro(target)}" : "any price drop";
            await session.Telegram.SendText($"🎯 Target price for <b>{Encode(item.Title)}</b> set to {note}.", parseMode: "HTML");
        }
        else if (step == "block_seller")
        {
            step = "";
            bool added = session.Blocklist.AddSeller(text);
            await session.Telegram.SendText(added ? $"🚫 Blocked seller \"{text}\"." : $"ℹ️ \"{text}\" is already blocked.");
            await SendBlocklistMenu();
        }
        else if (step == "block_word")
        {
            step = "";
            int added = session.Blocklist.AddGlobalSkipWords(ParseSkipWords(text));
            await session.Telegram.SendText(added > 0 ? $"🚫 Added {added} global skip word(s)." : "ℹ️ Already in your global skip list.");
            await SendBlocklistMenu();
        }
        else if (step == "ai_key")
        {
            step = "";
            bool deleted = messageId > 0 && await session.Telegram.DeleteMessage(messageId);
            session.AiGrader.SaveApiKey(text);
            session.Settings.AiEnabled = true;
            session.Settings.Save();
            string delNote = deleted ? "" : "\n⚠️ Couldn't auto-delete your key message — please delete it manually.";
            await session.Telegram.SendText("✅ API key saved and AI grader turned ON!" + delNote);
            await SendAiMenu();
        }
        else if (step == "ai_model")
        {
            step = "";
            session.Settings.AiModel = text.Trim();
            session.Settings.Save();
            await session.Telegram.SendText($"✅ AI model set to <code>{Encode(session.Settings.AiModel)}</code>.", parseMode: "HTML");
            await SendAiMenu();
        }
        else if (step == "ai_limit")
        {
            if (!int.TryParse(text.Trim(), out int limit) || limit < 1 || limit > 2000)
            {
                await session.Telegram.SendText("❌ Send a whole number between 1 and 2000 (recommended ~300). (or /cancel)");
                return;
            }

            step = "";
            session.Settings.AiDailyLimit = limit;
            session.Settings.Save();
            await session.Telegram.SendText($"✅ AI daily limit set to {limit} calls/day.");
            await SendAiMenu();
        }
        else if (step == "ai_url")
        {
            string url = text.Trim();
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? parsedUri) ||
                (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
            {
                await session.Telegram.SendText("❌ Send a valid http:// or https:// URL, like <code>http://localhost:11434</code>. (or /cancel)", parseMode: "HTML");
                return;
            }

            step = "";
            session.Settings.AiBaseUrl = url;
            session.Settings.Save();
            await session.Telegram.SendText($"✅ Ollama URL set to <code>{Encode(session.Settings.AiBaseUrl)}</code>.", parseMode: "HTML");
            await SendAiMenu();
        }
        else if (step == "set_postcode")
        {
            string clean = text.Trim().ToUpperInvariant().Replace(" ", "");
            if (DutchPostcodeRegex.IsMatch(clean))
            {
                session.Postcode = clean;
                session.SaveProfile();
                step = "";
                await session.Telegram.SendText($"✅ Postcode updated to {clean}.");
                await SendSettingsMenu();
            }
            else
            {
                await session.Telegram.SendText("❌ Use a Dutch postcode like 1234AB. (or /cancel)");
            }
        }
        else if (step == "set_km")
        {
            string clean = text.ToLowerInvariant().Replace("km", "").Trim();
            if (int.TryParse(clean, out int km) && km >= 0 && km <= 500)
            {
                session.PickupKm = km;
                session.SaveProfile();
                step = "";
                await session.Telegram.SendText($"✅ Pickup distance updated to {km} km.");
                await SendSettingsMenu();
            }
            else
            {
                await session.Telegram.SendText("❌ Send a whole number between 0 and 500 (0 = shipping only), like 25. (or /cancel)");
            }
        }
        else if (step == "set_night_hours")
        {
            string[] parts = text.Split('-', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 &&
                int.TryParse(parts[0], out int startHour) && startHour >= 0 && startHour <= 23 &&
                int.TryParse(parts[1], out int endHour) && endHour >= 0 && endHour <= 23 &&
                startHour != endHour)
            {
                session.Settings.QuietNightsEnabled = true;
                session.Settings.NightStartHour = startHour;
                session.Settings.NightEndHour = endHour;
                session.Settings.MorningDigestHour = endHour;
                session.Settings.Save();
                step = "";
                await session.Telegram.SendText($"✅ Quiet nights set to {startHour:00}:00–{endHour:00}:00.");
                await SendSettingsMenu();
            }
            else
            {
                await session.Telegram.SendText("❌ Send two hours separated by a dash, like 23-7 or 22-8. (or /cancel)");
            }
        }
        else
        {
            step = "";
        }
    }
    private async Task AskCategoryForAdd(long? editMessageId = null)
    {
        step = "add_category";
        List<object[]> rows = new List<object[]>();
        for (int i = 0; i < Categories.Length; i += 2)
        {
            if (i + 1 < Categories.Length)
            {
                rows.Add(new[]
                {
                    Telegram.CallbackButton(Categories[i].Label, $"addcat:{Categories[i].Id}"),
                    Telegram.CallbackButton(Categories[i + 1].Label, $"addcat:{Categories[i + 1].Id}")
                });
            }
            else
            {
                rows.Add(new[] { Telegram.CallbackButton(Categories[i].Label, $"addcat:{Categories[i].Id}") });
            }
        }

        string text = "📂 Which category? Tap a button, or type a category number like 322 or 356/2954.";
        string markup = Telegram.InlineKeyboard(rows);
        if (editMessageId.HasValue)
        {
            await session.Telegram.EditMessage(editMessageId.Value, text, markup);
        }
        else
        {
            await session.Telegram.SendText(text, markup);
        }
    }
    private async Task AskSkipWordsForAdd(long? editMessageId = null)
    {
        step = "add_skip";
        string text =
            $"🚫 Any skip words for <b>{Encode(pendingRule.Query)}</b>?\n" +
            "Pick a preset below, or type comma-separated words (e.g. <code>barst,strepen</code>):";
        string markup = Telegram.InlineKeyboard(new[]
        {
            new[] { Telegram.CallbackButton("🖥️ Monitor faults (barst, strepen, waterschade)", "addskip:monitor") },
            new[] { Telegram.CallbackButton("💧 Waterschade only", "addskip:water") },
            new[] { Telegram.CallbackButton("⏭️ None", "addskip:none") }
        });

        if (editMessageId.HasValue)
        {
            await session.Telegram.EditMessage(editMessageId.Value, text, markup, parseMode: "HTML");
        }
        else
        {
            await session.Telegram.SendText(text, markup, parseMode: "HTML");
        }
    }
    private async Task AskUrgentForAdd(long? editMessageId = null)
    {
        step = "add_urgent";
        string text =
            $"⚡ Pick priority tier for <b>{Encode(pendingRule.Query)}</b>:\n" +
            "• <b>Urgent</b>: fast (~60s day / ~2m night) + loud alerts\n" +
            "• <b>Normal</b>: standard cadence\n" +
            "• <b>Slow</b>: low-priority (saves request budget)";
        string markup = Telegram.InlineKeyboard(new[]
        {
            new[]
            {
                Telegram.CallbackButton("🚨 Urgent", "addurg:urgent"),
                Telegram.CallbackButton("⚖️ Normal", "addurg:normal"),
                Telegram.CallbackButton("🐢 Slow", "addurg:slow")
            }
        });

        if (editMessageId.HasValue)
        {
            await session.Telegram.EditMessage(editMessageId.Value, text, markup, parseMode: "HTML");
        }
        else
        {
            await session.Telegram.SendText(text, markup, parseMode: "HTML");
        }
    }

    public string AppendAddBudgetWarning(SearchRule rule, string addResult)
    {
        string encodedResult = Encode(addResult);
        if (!addResult.StartsWith("✅", StringComparison.Ordinal))
        {
            return encodedResult;
        }

        StringBuilder sb = new StringBuilder(encodedResult);

        if (session.Settings.IsBudgetActive && rule.MaxPrice > session.Settings.BudgetEuros)
        {
            sb.Append($"\n💸 <i>Over /budget:</i> max €{rule.MaxPrice} exceeds your {Listing.FormatEuro(session.Settings.BudgetEuros)} budget.");
        }

        List<SearchRule> rules = session.SearchList.GetRulesSnapshot();
        int estReqPerHour = SearchScheduler.EstimateHourlyMarktplaatsRequests(rules, session.Settings.FastCategoryMode);
        int cap = session.Settings.MarktplaatsMaxRequestsPerHour;
        bool uncovered = session.Settings.FastCategoryMode && rule.SubCategory == 0 && !rule.Slow;
        if (estReqPerHour >= (int)(cap * 0.80) || uncovered)
        {
            string tip = rule.SubCategory == 0
                ? " — no subcategory (uses its own keyword search; pick a subcategory or mark slow)"
                : " — consider marking quieter searches as slow or pruning via /searchstats";
            sb.Append($"\n⚠️ <i>Request budget:</i> ~{estReqPerHour}/{cap} Marktplaats req/h{tip}.");
        }

        return sb.ToString();
    }

    private async Task SendSearchStatsQuietPage(int page, int silentDays, long? editMessageId = null, bool showUndo = false)
    {
        List<SearchRule> rules = session.SearchList.GetRulesSnapshot();
        List<QuietSearchInfo> quiet = session.Stats.GetQuietSearches(rules, silentDays);

        if (quiet.Count == 0)
        {
            string cleanText = $"✅ No searches have been silent for {silentDays}+ days ({rules.Count} active searches).";
            List<object[]> emptyRows = new List<object[]>();
            if (showUndo && lastDeletedRule != null)
            {
                emptyRows.Add(new[] { Telegram.CallbackButton("↩️ Undo last delete", "undo:search") });
            }
            emptyRows.Add(new[] { Telegram.CallbackButton("🏠 Menu", "menu:home") });
            string emptyMarkup = Telegram.InlineKeyboard(emptyRows);
            if (editMessageId.HasValue)
            {
                await session.Telegram.EditMessage(editMessageId.Value, cleanText, emptyMarkup, parseMode: "HTML");
            }
            else
            {
                await session.Telegram.SendText(cleanText, emptyMarkup, parseMode: "HTML");
            }
            return;
        }

        int totalPages = (int)Math.Ceiling(quiet.Count / (double)PageSize);
        page = Math.Clamp(page, 0, totalPages - 1);
        int start = page * PageSize;
        int end = Math.Min(start + PageSize, quiet.Count);

        StringBuilder sb = new StringBuilder();
        sb.AppendLine($"💤 <b>Silent searches ({quiet.Count} with no alert in {silentDays}+ days)</b> — Page {page + 1}/{totalPages}");
        sb.AppendLine("Tap any button below to delete it:");
        sb.AppendLine();

        List<object[]> rows = new List<object[]>();
        for (int i = start; i < end; i++)
        {
            QuietSearchInfo q = quiet[i];
            string ageNote = q.NeverSent
                ? (q.SilentDays >= 0 ? $"0 sent in {q.SilentDays}d" : $"0 sent, {q.Stat.Checks} checks")
                : $"last alert {q.SilentDays}d ago";
            string tierIcon = q.Rule.Urgent ? "🚨 " : (q.Rule.Slow ? "🐢 " : "");
            sb.AppendLine($"• {tierIcon}<b>{Encode(q.Rule.Query)}</b> (€{q.Rule.MaxPrice}) — {ageNote}");
            string btnLabel = Telegram.SafeTruncate($"🗑️ {q.Rule.Query} ({ageNote})", 48);
            rows.Add(new[] { Telegram.CallbackButton(btnLabel, $"ssdel:{q.Rule.Id}:{page}:{silentDays}") });
        }

        if (totalPages > 1)
        {
            List<object> nav = new List<object>();
            if (page > 0) nav.Add(Telegram.CallbackButton("⬅️ Prev", $"sstat:{page - 1}:{silentDays}"));
            nav.Add(Telegram.CallbackButton($"Page {page + 1}/{totalPages}", "noop"));
            if (page < totalPages - 1) nav.Add(Telegram.CallbackButton("Next ➡️", $"sstat:{page + 1}:{silentDays}"));
            rows.Add(nav.ToArray());
        }

        List<object> bottomRow = new List<object>();
        if (showUndo && lastDeletedRule != null)
        {
            bottomRow.Add(Telegram.CallbackButton("↩️ Undo delete", "undo:search"));
        }
        bottomRow.Add(Telegram.CallbackButton("🏠 Menu", "menu:home"));
        rows.Add(bottomRow.ToArray());

        string markup = Telegram.InlineKeyboard(rows);
        if (editMessageId.HasValue)
        {
            await session.Telegram.EditMessage(editMessageId.Value, sb.ToString().TrimEnd(), markup, parseMode: "HTML");
        }
        else
        {
            await session.Telegram.SendText(sb.ToString().TrimEnd(), markup, parseMode: "HTML");
        }
    }
    private async Task SendFilteredList(string keyword)
    {
        List<SearchRule> matches = session.SearchList.GetRulesSnapshot()
            .Where(r => r.Query.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .Take(15)
            .ToList();

        if (matches.Count == 0)
        {
            await session.Telegram.SendText(
                $"🔍 No searches matching \"{keyword}\".",
                Telegram.InlineKeyboard(new[]
                {
                    new[]
                    {
                        Telegram.CallbackButton("🔍 Search again", "list:find"),
                        Telegram.CallbackButton("📋 All searches", "list:0")
                    }
                }));
            return;
        }

        List<object[]> rows = new List<object[]>();
        foreach (SearchRule rule in matches)
        {
            string prefix = rule.Urgent ? "🚨 " : (rule.Slow ? "🐢 " : "");
            rows.Add(new[] { Telegram.CallbackButton($"{prefix}{rule.Query} (€{rule.MaxPrice})", $"item:{rule.Id}:0") });
        }

        rows.Add(new[]
        {
            Telegram.CallbackButton("🔍 Find another", "list:find"),
            Telegram.CallbackButton("📋 All searches", "list:0"),
            Telegram.CallbackButton("🏠 Menu", "menu:home")
        });

        await session.Telegram.SendText(
            $"🔍 <b>Matches for \"{Encode(keyword)}\" ({matches.Count}):</b>",
            Telegram.InlineKeyboard(rows),
            parseMode: "HTML");
    }
    private async Task SendListPage(int page, long? editMessageId = null)
    {
        List<SearchRule> all = session.SearchList.GetRulesSnapshot();
        if (all.Count == 0)
        {
            string emptyText = "📋 You have no searches yet. Send /add, pick a Starter Pack, or paste a Marktplaats URL!";
            string emptyMarkup = Telegram.InlineKeyboard(new[]
            {
                new[]
                {
                    Telegram.CallbackButton("➕ Add Search", "menu:add"),
                    Telegram.CallbackButton("🎁 Starter Packs", "menu:packs")
                },
                new[] { Telegram.CallbackButton("🏠 Menu", "menu:home") }
            });
            if (editMessageId.HasValue)
            {
                await session.Telegram.EditMessage(editMessageId.Value, emptyText, emptyMarkup);
            }
            else
            {
                await session.Telegram.SendText(emptyText, emptyMarkup);
            }

            return;
        }

        int totalPages = (int)Math.Ceiling(all.Count / (double)PageSize);
        page = Math.Clamp(page, 0, totalPages - 1);

        int start = page * PageSize;
        int end = Math.Min(start + PageSize, all.Count);

        List<object[]> rows = new List<object[]>
        {
            new[]
            {
                Telegram.CallbackButton(L("🔍 Find", "🔍 Zoek"), "list:find"),
                Telegram.CallbackButton(L("➕ Add", "➕ Nieuw"), "menu:add"),
                Telegram.CallbackButton("🏠 Menu", "menu:home")
            }
        };

        for (int i = start; i < end; i++)
        {
            SearchRule rule = all[i];
            string prefix = rule.Urgent ? "🚨 " : (rule.Slow ? "🐢 " : "");
            string label = Telegram.SafeTruncate($"{prefix}{rule.Query} (€{rule.MaxPrice})", 45);
            rows.Add(new[] { Telegram.CallbackButton(label, $"item:{rule.Id}:{page}") });
        }

        if (totalPages > 1)
        {
            List<object> nav = new List<object>();
            if (page > 0)
            {
                nav.Add(Telegram.CallbackButton("⬅️ Prev", $"list:{page - 1}"));
            }

            nav.Add(Telegram.CallbackButton($"Page {page + 1}/{totalPages}", "noop"));

            if (page + 1 < totalPages)
            {
                nav.Add(Telegram.CallbackButton("Next ➡️", $"list:{page + 1}"));
            }

            rows.Add(nav.ToArray());
        }

        string text = $"📋 <b>{L("Your searches", "Jouw zoekopdrachten")} ({all.Count})</b> — {L("Page", "Pagina")} {page + 1}/{totalPages}\n{L("Tap a search to edit, test, or remove it:", "Tik op een zoekopdracht om te bewerken of testen:")}";
        string markup = Telegram.InlineKeyboard(rows);

        if (editMessageId.HasValue)
        {
            await session.Telegram.EditMessage(editMessageId.Value, text, markup, parseMode: "HTML");
        }
        else
        {
            await session.Telegram.SendText(text, markup, parseMode: "HTML");
        }
    }
    private async Task SendSearchDetail(SearchRule rule, int returnPage, long? editMessageId = null)
    {
        string skipText = rule.SkipWords.Length > 0 ? string.Join(", ", rule.SkipWords) : "none";
        string tierText = rule.Urgent
            ? "🚨 Urgent (fast + loud at night)"
            : (rule.Slow ? "🐢 Slow (low-priority)" : "⚖️ Normal");
        string categoryText = FormatCategory(rule.Category, rule.SubCategory);

        int effectiveMax = session.AutoPrices.GetEffectiveMaxPrice(rule);
        string autoNote = effectiveMax != rule.MaxPrice ? $" (auto-tuned: <b>€{effectiveMax}</b>)" : "";
        StringBuilder sb = new StringBuilder();
        sb.AppendLine($"🔎 <b>{Encode(rule.Query)}</b>\n");
        sb.AppendLine($"💶 Max price: <b>€{rule.MaxPrice}</b>{autoNote}" + (rule.MinPrice > 0 ? $" (min €{rule.MinPrice})" : ""));
        sb.AppendLine($"📂 Category: <b>{Encode(categoryText)}</b>");
        sb.AppendLine($"🚫 Skip words: <code>{Encode(skipText)}</code>");
        sb.Append($"⚡ Tier: <b>{tierText}</b>");

        List<string> extraFlags = new List<string>();
        if (rule.Defect) extraFlags.Add("defect");
        if (rule.Bieden) extraFlags.Add("bieden");
        if (rule.Locked) extraFlags.Add("lock");
        if (rule.Vinted) extraFlags.Add("vinted");
        if (rule.Tweedehands) extraFlags.Add("2dehands");
        if (rule.Ebay && !rule.EbayAuction) extraFlags.Add("ebay");
        if (rule.EbayAuction) extraFlags.Add(rule.EbayAuctionHours > 0 ? $"auction={rule.EbayAuctionHours}h" : "auction");
        if (rule.MaxKm > 0) extraFlags.Add($"maxkm={rule.MaxKm}");
        if (rule.MaxMileage > 0) extraFlags.Add($"maxmileage={rule.MaxMileage}");
        if (rule.MinYear > 0) extraFlags.Add($"minyear={rule.MinYear}");
        if (rule.Fuel != "") extraFlags.Add($"fuel={rule.Fuel}");
        if (rule.Gearbox != "") extraFlags.Add($"gearbox={rule.Gearbox}");
        if (rule.RequireApk) extraFlags.Add("apk");
        if (rule.RequireNap) extraFlags.Add("nap");
        if (extraFlags.Count > 0)
        {
            sb.Append($"\n🏷️ Flags: <code>{Encode(string.Join(", ", extraFlags))}</code>");
        }
        if (!string.IsNullOrWhiteSpace(rule.Intent))
        {
            sb.Append($"\n🎯 Intent: <i>{Encode(rule.Intent)}</i>");
        }

        string speedBtnLabel = rule.Urgent
            ? L("⚡ Speed: Urgent 🚨", "⚡ Snelheid: Urgent 🚨")
            : (rule.Slow ? L("⚡ Speed: Slow 🐢", "⚡ Snelheid: Slow 🐢") : L("⚡ Speed: Normal ⚖️", "⚡ Snelheid: Normal ⚖️"));

        List<object[]> detailRows = new List<object[]>
        {
            new[]
            {
                Telegram.CallbackButton(L("⚡ Check now", "⚡ Check nu"), $"chk:{rule.Id}:{returnPage}"),
                Telegram.CallbackButton(L("💶 Edit price", "💶 Prijs"), $"editp:{rule.Id}:{returnPage}")
            },
            new[]
            {
                Telegram.CallbackButton(speedBtnLabel, $"espd:{rule.Id}:{returnPage}"),
                Telegram.CallbackButton(L("🚫 Skip words", "🚫 Skipwoorden"), $"edits:{rule.Id}:{returnPage}")
            }
        };
        if (rule.IsCarRule)
        {
            detailRows.Add(new[]
            {
                Telegram.CallbackButton(L("🚗 Edit car filters", "🚗 Auto-filters bewerken"), $"car:edit:{rule.Id}")
            });
        }
        detailRows.Add(new[]
        {
            Telegram.CallbackButton(L("🗑️ Delete", "🗑️ Verwijder"), $"del:{rule.Id}:{returnPage}"),
            Telegram.CallbackButton(L("⬅️ Back to list", "⬅️ Terug"), $"list:{returnPage}")
        });
        string markup = Telegram.InlineKeyboard(detailRows);

        if (editMessageId.HasValue)
        {
            await session.Telegram.EditMessage(editMessageId.Value, sb.ToString(), markup, parseMode: "HTML");
        }
        else
        {
            await session.Telegram.SendText(sb.ToString(), markup, parseMode: "HTML");
        }
    }

    private async Task SendEditSpeedPicker(SearchRule rule, int returnPage, long? editMessageId = null)
    {
        string uMark = rule.Urgent ? " ✓" : "";
        string nMark = !rule.Urgent && !rule.Slow ? " ✓" : "";
        string sMark = rule.Slow ? " ✓" : "";
        string text =
            $"⚡ <b>{L("Edit speed for", "Snelheid aanpassen voor")} {Encode(rule.Query)}</b>\n\n" +
            $"• <b>🚨 Urgent{uMark}</b>: {L("fast (~60s day / ~2m night) + loud alerts", "snel (~60s dag / ~2m nacht) + geluid")}\n" +
            $"• <b>⚖️ Normal{nMark}</b>: {L("standard cadence", "normale snelheid")}\n" +
            $"• <b>🐢 Slow{sMark}</b>: {L("low-priority (saves request budget)", "lage prioriteit (bespaart requests)")}";
        string markup = Telegram.InlineKeyboard(new[]
        {
            new[]
            {
                Telegram.CallbackButton($"🚨 Urgent{uMark}", $"sspd:{rule.Id}:urgent:{returnPage}"),
                Telegram.CallbackButton($"⚖️ Normal{nMark}", $"sspd:{rule.Id}:normal:{returnPage}"),
                Telegram.CallbackButton($"🐢 Slow{sMark}", $"sspd:{rule.Id}:slow:{returnPage}")
            },
            new[] { Telegram.CallbackButton(L("⬅️ Back", "⬅️ Terug"), $"item:{rule.Id}:{returnPage}") }
        });

        if (editMessageId.HasValue)
        {
            await session.Telegram.EditMessage(editMessageId.Value, text, markup, parseMode: "HTML");
        }
        else
        {
            await session.Telegram.SendText(text, markup, parseMode: "HTML");
        }
    }
    private string FormatCategory(string category, int subCategory)
    {
        if (category == "")
        {
            return "All of Marktplaats";
        }

        string? knownName = null;
        foreach ((string label, string id) in Categories)
        {
            if (id == category)
            {
                knownName = label;
                break;
            }
        }

        string baseText = knownName != null ? $"{knownName} ({category})" : category;
        if (subCategory != 0)
        {
            string subName = categoryNames.TryGetValue(subCategory, out string? foundSub) ? foundSub : "";
            baseText += subName != "" ? $" / {subName} ({subCategory})" : $" / {subCategory}";
        }

        return baseText;
    }
    private static string[] ParseSkipWords(string text)
    {
        return text.ToLowerInvariant()
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }
}
