using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

public partial class CommandHandler
{
    private const int PageSize = 8;

    private static readonly Regex NaturalSearchPattern1 = new Regex(
        @"^(.+?)\s+(?:under|onder|max|below|tot|<=)\s*€?\s*(\d{1,5})\s*(?:euro|eur)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex NaturalSearchPattern2 = new Regex(
        @"^(.+?)\s+(?:€\s*(\d{1,5})|(\d{1,5})\s*(?:euro|eur))$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex SnoozeDurationPattern = new Regex(
        @"^(\d+)\s*(m|min|mins|minute|minutes|minuut|minuten|h|hr|hrs|hour|hours|u|uur|uren|d|day|days|dag|dagen)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex DutchPostcodeRegex = new Regex(
        @"^[1-9]\d{3}[A-Z]{2}$",
        RegexOptions.Compiled);

    private static readonly (string Label, string Id)[] Categories =
    {
        ("💻 Computers en Software", "322"),
        ("📺 Audio, Tv en Foto", "31"),
        ("🎮 Spelcomputers en Games", "356"),
        ("📱 Telecommunicatie", "820"),
        ("🚗 Auto-onderdelen", "2600"),
        ("🚲 Fietsen en Brommers", "445"),
        ("🧺 Witgoed en Apparatuur", "537"),
        ("🏠 Huis en Inrichting", "504"),
        ("🔎 All of Marktplaats", "")
    };

    private static readonly string[] MonitorSkipPreset = { "barst", "gebarsten", "strepen", "lijnen", "waterschade" };
    private static readonly string[] WaterSkipPreset = { "waterschade" };
    private static readonly string[] JunkGlobalPreset = { "waterschade", "alleen doos", "lege doos", "handleiding" };

    private static readonly Dictionary<string, (string Title, SearchRule[] Rules)> StarterPacks =
        new Dictionary<string, (string, SearchRule[])>(StringComparer.OrdinalIgnoreCase)
        {
            ["monitors"] = ("🖥️ Broken Monitors", new[]
            {
                new SearchRule { Query = "defect monitor", MaxPrice = 80, Category = "322", SkipWords = MonitorSkipPreset },
                new SearchRule { Query = "monitor geen beeld", MaxPrice = 60, Category = "322", SkipWords = MonitorSkipPreset },
                new SearchRule { Query = "monitor gaat niet aan", MaxPrice = 50, Category = "322", SkipWords = MonitorSkipPreset },
                new SearchRule { Query = "monitor zonder voet", MaxPrice = 50, Category = "322", SkipWords = MonitorSkipPreset },
                new SearchRule { Query = "samsung odyssey defect", MaxPrice = 90, Category = "322", SkipWords = MonitorSkipPreset }
            }),
            ["pc"] = ("💻 PC & GPU Parts", new[]
            {
                new SearchRule { Query = "pc defect", MaxPrice = 100, Category = "322", SkipWords = WaterSkipPreset },
                new SearchRule { Query = "game pc defect", MaxPrice = 150, Category = "322", SkipWords = WaterSkipPreset },
                new SearchRule { Query = "rtx 3060", MaxPrice = 110, Category = "322", SkipWords = WaterSkipPreset },
                new SearchRule { Query = "rtx 3070", MaxPrice = 140, Category = "322", SkipWords = WaterSkipPreset },
                new SearchRule { Query = "ddr4 32gb", MaxPrice = 75, Category = "322", SkipWords = WaterSkipPreset }
            }),
            ["consoles"] = ("🎮 Consoles", new[]
            {
                new SearchRule { Query = "ps5 defect", MaxPrice = 120, Category = "356", SkipWords = WaterSkipPreset },
                new SearchRule { Query = "ps5 geen beeld", MaxPrice = 80, Category = "356", SkipWords = WaterSkipPreset },
                new SearchRule { Query = "ps4 pro defect", MaxPrice = 50, Category = "356", SkipWords = WaterSkipPreset },
                new SearchRule { Query = "joycon drift", MaxPrice = 10, Category = "356", SkipWords = WaterSkipPreset }
            }),
            ["phones"] = ("📱 Phones", new[]
            {
                new SearchRule { Query = "galaxy a55 defect", MaxPrice = 60, Category = "820", SkipWords = WaterSkipPreset },
                new SearchRule { Query = "galaxy a54 defect", MaxPrice = 50, Category = "820", SkipWords = WaterSkipPreset },
                new SearchRule { Query = "iphone scherm kapot", MaxPrice = 80, Category = "820", SkipWords = WaterSkipPreset }
            })
        };

    private readonly UserSession session;
    private readonly UserManager userManager;
    private readonly ICommandTransport ui;
    private readonly IDictionary<int, string> categoryNames;
    private readonly Func<UserSession, string> buildStatusText;
    private readonly Func<string, string, Task<Listing?>> fetchSingleListing;
    private readonly Func<UserSession, SearchRule, Task<string>> checkSearchNow;
    private readonly Func<UserSession, string, Task<PriceCheckResult>> lookupMarketPrice;
    private readonly Action reloadHints;
    private readonly Func<string, string, Task<(bool Ok, string Message)>>? applyEbayKeys;
    private readonly Func<string>? ebayKeyStatus;

    private string step = "";
    private SearchRule pendingRule = new SearchRule();
    private int editRuleId = 0;
    private int editReturnPage = 0;
    private string targetWatchId = "";
    private string pendingFlipName = "";
    private int editFlipId = 0;
    private bool pendingOnboardingTour = false;
    private int tuneUpRunning = 0;

    // 1-tap Undo memory
    private SearchRule? lastDeletedRule;
    private FlipItem? lastDeletedFlip;
    private WatchItem? lastDeletedWatch;

    private void ResetWizardState()
    {
        step = "";
        pendingRule = new SearchRule();
        draftCarRule = null;
        editCarRuleId = 0;
        editRuleId = 0;
        editFlipId = 0;
        targetWatchId = "";
        pendingFlipName = "";
    }

    public CommandHandler(
        UserSession session,
        UserManager userManager,
        IDictionary<int, string> categoryNames,
        Func<UserSession, string> buildStatusText,
        Func<string, string, Task<Listing?>> fetchSingleListing,
        Func<UserSession, SearchRule, Task<string>> checkSearchNow,
        Func<UserSession, string, Task<PriceCheckResult>> lookupMarketPrice,
        Action reloadHints,
        Func<string, string, Task<(bool Ok, string Message)>>? applyEbayKeys = null,
        Func<string>? ebayKeyStatus = null,
        ICommandTransport? transport = null)
    {
        this.session = session;
        this.userManager = userManager;
        ui = transport ?? session.Telegram;
        this.categoryNames = categoryNames;
        this.buildStatusText = buildStatusText;
        this.fetchSingleListing = fetchSingleListing;
        this.checkSearchNow = checkSearchNow;
        this.lookupMarketPrice = lookupMarketPrice;
        this.reloadHints = reloadHints;
        this.applyEbayKeys = applyEbayKeys;
        this.ebayKeyStatus = ebayKeyStatus;
    }

    private string L(string en, string nl) => session.Settings.IsDutch ? nl : en;

    // Runs callback ack in parallel with the UI action (1 Telegram RTT) and guarantees ack is always awaited.
    private async Task RunWithCallbackAck(string callbackId, Func<Task> action, string ackText = "")
    {
        Task ackTask = ui.AnswerCallbackQuery(callbackId, ackText);
        try
        {
            await action();
        }
        finally
        {
            await ackTask;
        }
    }

    public async Task HandleMessage(string rawText, long? replyToMessageId, long messageId = 0)
    {
        string text = NormalizeCommand(rawText.Trim());
        if (text == "")
        {
            return;
        }

        if (!session.OnboardingComplete)
        {
            await HandleOnboardingInput(text);
            return;
        }

        if (replyToMessageId.HasValue &&
            session.TryGetRecentByMessageId(replyToMessageId.Value, out SentListingRef? replied) &&
            replied != null &&
            await TryHandleReplyShortcut(text, replied))
        {
            return;
        }

        if (text.StartsWith('/'))
        {
            ResetWizardState();
        }
        else if (step != "")
        {
            await HandleStepInput(text, messageId);
            return;
        }
        else if (MarktplaatsUrlParser.TryExtractListingUrl(text, out string sharedListingUrl, out string sharedItemId))
        {
            await HandleSharedListing(sharedListingUrl, sharedItemId);
            return;
        }
        else if (MarktplaatsUrlParser.IsMarktplaatsSearchUrl(text))
        {
            await StartAddFromUrl(text);
            return;
        }
        else if (text.StartsWith("snooze ", StringComparison.OrdinalIgnoreCase))
        {
            await HandleSnoozeCommand("/" + text);
            return;
        }
        else if (TryParseNaturalSearch(text, out string natQuery, out int natPrice))
        {
            await OfferNaturalSearchAdd(natQuery, natPrice);
            return;
        }

        if (text == "/menu" || text == "/start")
        {
            await SendHomeMenu();
        }
        else if (text == "/cancel")
        {
            ResetWizardState();
            await ui.SendText(L("👍 Cancelled.", "👍 Geannuleerd."));
        }
        else if (text == "/add" || text.StartsWith("/add "))
        {
            string rest = text.Substring(4).Trim();
            if (rest == "")
            {
                await StartInteractiveAdd();
            }
            else if (MarktplaatsUrlParser.IsMarktplaatsSearchUrl(rest))
            {
                await StartAddFromUrl(rest);
            }
            else if (rest.Contains(';'))
            {
                string addRes = session.SearchList.Add(rest);
                string[] addParts = rest.Split(';');
                string lookupKey = addParts[0].Trim();
                if (addParts.Length > 2 && SearchList.TryParseCategory(addParts[2], out string c, out int s, out _))
                {
                    lookupKey = SearchList.MakeKey(addParts[0], c, s);
                }
                session.SearchList.TryGetRule(lookupKey, out SearchRule? addedRule);
                string finalMsg = addedRule != null ? AppendAddBudgetWarning(addedRule, addRes) : Encode(addRes);
                await ui.SendText(finalMsg, parseMode: "HTML");
            }
            else if (TryParseNaturalSearch(rest, out string q, out int p))
            {
                await OfferNaturalSearchAdd(q, p);
            }
            else
            {
                await StartAddFromText(rest);
            }
        }
        else if (text == "/list")
        {
            await SendListPage(0);
        }
        else if (text == "/find" || text.StartsWith("/find "))
        {
            string query = text.Length > 5 ? text.Substring(5).Trim() : "";
            if (query == "")
            {
                step = "list_find";
                await ui.SendText(L(
                    "🔍 Type part of a search name to find it (e.g. <code>rtx</code> or <code>monitor</code>). (or /cancel)",
                    "🔍 Typ een deel van een zoekopdracht (bijv. <code>rtx</code> of <code>monitor</code>). (of /cancel)"),
                    parseMode: "HTML");
            }
            else
            {
                await SendFilteredList(query);
            }
        }
        else if (text == "/price" || text.StartsWith("/price "))
        {
            string query = text.Length > 6 ? text.Substring(6).Trim() : "";
            if (query == "")
            {
                step = "price_lookup";
                await ui.SendText(L(
                    "💶 What item do you want to check the market price for? (e.g. <code>rtx 3070</code>) (or /cancel)",
                    "💶 Van welk item wil je de marktprijs checken? (bijv. <code>rtx 3070</code>) (of /cancel)"),
                    parseMode: "HTML");
            }
            else
            {
                PriceCheckResult result = await lookupMarketPrice(session, query);
                await ui.SendText(PriceLookup.FormatHtml(result), HomeButtonMarkup(), parseMode: "HTML");
            }
        }
        else if (text == "/watchlist")
        {
            await SendWatchlistMenu();
        }
        else if (text == "/stale" || text.StartsWith("/stale "))
        {
            int minDays = 7;
            string arg = text.Length > 6 ? text.Substring(6).Trim() : "";
            if (arg != "" && int.TryParse(arg, out int parsedDays) && parsedDays >= 1)
            {
                minDays = parsedDays;
            }

            await SendStaleListings(minDays);
        }
        else if (text == "/settings")
        {
            await SendSettingsMenu();
        }
        else if (text == "/discord" || text.StartsWith("/discord "))
        {
            await HandleDiscordCommand(text, messageId);
        }
        else if (text == "/cars" || text == "/car" || text == "/autos")
        {
            await SendCarsMenu();
        }
        else if (text == "/ai")
        {
            await SendAiMenu();
        }
        else if (text == "/block" || text.StartsWith("/block "))
        {
            await HandleBlockCommand(text);
        }
        else if (text.StartsWith("/unblock "))
        {
            string target = text.Substring(9).Trim();
            bool removedSeller = session.Blocklist.RemoveSeller(target);
            bool removedWord = session.Blocklist.RemoveGlobalSkipWord(target);
            await ui.SendText(removedSeller || removedWord
                ? $"✅ Unblocked \"{target}\"."
                : $"❌ \"{target}\" wasn't in your blocklist.");
        }
        else if (text == "/today")
        {
            await ui.SendText(
                session.Digest.BuildTodaySummaryHtml(),
                HomeButtonMarkup(),
                parseMode: "HTML");
        }
        else if (text == "/stats")
        {
            await ui.SendText(
                session.Stats.BuildReport(session.SearchList.GetKeysSnapshot()),
                HomeButtonMarkup());
        }
        else if (text == "/searchstats" || text.StartsWith("/searchstats "))
        {
            int days = 14;
            string arg = text.Length > 12 ? text.Substring(12).Trim() : "";
            if (arg != "" && int.TryParse(arg, out int parsedDays) && parsedDays >= 1)
            {
                days = Math.Clamp(parsedDays, 1, 365);
            }
            await SendSearchStatsQuietPage(0, days);
        }
        else if (text == "/backup")
        {
            await SendBackupZip();
        }
        else if (text == "/ebaykeys" || (text.StartsWith("/ebaykeys", StringComparison.Ordinal) && text.Length > 9 && char.IsWhiteSpace(text[9])))
        {
            await HandleEbayKeysCommand(text, messageId);
        }
        else if (text == "/export" || text.StartsWith("/export "))
        {
            if (!session.IsOwner)
            {
                await ui.SendText("🔒 Only the bot owner can export event logs.");
            }
            else
            {
                int days = 7;
                string arg = text.Length > 7 ? text.Substring(7).Trim() : "";
                if (arg != "" && int.TryParse(arg, out int parsedDays))
                {
                    days = Math.Clamp(parsedDays, 1, 30);
                }
                await SendEventExportZip(days);
            }
        }
        else if (text == "/bought" || text.StartsWith("/bought "))
        {
            await HandleBoughtCommand(text);
        }
        else if (text == "/parts" || text.StartsWith("/parts "))
        {
            await HandlePartsCommand(text);
        }
        else if (text == "/sold" || text.StartsWith("/sold "))
        {
            await HandleSoldCommand(text);
        }
        else if (text == "/profit")
        {
            await SendFlipsMenu();
        }
        else if (text == "/inv" || text == "/inventory")
        {
            await ui.SendText(session.Inventory.BuildInventorySummaryHtml(session.Settings.IsDutch), HomeButtonMarkup(), parseMode: "HTML");
        }
        else if (text == "/cash" || text.StartsWith("/cash "))
        {
            await HandleCashCommand(text);
        }
        else if (text == "/listed" || text.StartsWith("/listed "))
        {
            await HandleListedCommand(text);
        }
        else if (text == "/bid" || text.StartsWith("/bid "))
        {
            await HandleBidCommand(text);
        }
        else if (text == "/builds" || text == "/build")
        {
            await HandleBuildsCommand();
        }
        else if (text == "/budget" || text.StartsWith("/budget "))
        {
            await HandleBudgetCommand(text);
        }
        else if (text == "/tuneup")
        {
            if (Interlocked.CompareExchange(ref tuneUpRunning, 1, 0) != 0)
            {
                await ui.SendText("⏳ Tune-up is already running, please wait...");
                return;
            }
            try
            {
                await ui.SendText("🛠️ Building weekly report & tune-up suggestions...");
                var (html, markup) = await session.TuneUp.BuildSundayTuneUpAsync(session, markWeekSent: false);
                await ui.SendText(html, markup, parseMode: "HTML");
            }
            finally
            {
                Interlocked.Exchange(ref tuneUpRunning, 0);
            }
        }
        else if (text == "/test")
        {
            await SendTestListing();
        }
        else if (text == "/logs")
        {
            if (!session.IsOwner)
            {
                await ui.SendText("🔒 Only the bot owner can view system logs.");
            }
            else
            {
                await ui.SendText(BotLog.GetRecent(25), HomeButtonMarkup());
            }
        }
        else if (text == "/invite")
        {
            if (!session.IsOwner)
            {
                await ui.SendText("🔒 Only the bot owner can create invite codes.");
            }
            else
            {
                string code = userManager.CreateInviteCode();
                await ui.SendText(
                    $"🎟️ <b>One-time invite code</b> (valid 24 hours):\n\n" +
                    $"Tell your friend to open this bot in Telegram and send:\n" +
                    $"<code>/join {code}</code>",
                    parseMode: "HTML");
            }
        }
        else if (text == "/users")
        {
            if (!session.IsOwner)
            {
                await ui.SendText("🔒 Only the bot owner can manage users.");
            }
            else
            {
                await SendUsersMenu();
            }
        }
        else if (text == "/remove")
        {
            await ui.SendText(
                "Type the search after /remove (like <code>/remove rtx 3070</code>), or use /list to delete with buttons.",
                parseMode: "HTML");
        }
        else if (text.StartsWith("/remove "))
        {
            string target = text.Substring(8).Trim();
            session.SearchList.TryGetRule(target, out SearchRule? snapshot);
            string reply = session.SearchList.Remove(target, out string removedKey);
            if (removedKey != "")
            {
                lastDeletedRule = snapshot;
                session.RemoveWatermark(removedKey);
                session.Scheduler.Remove(removedKey);
                session.Stats.Remove(removedKey);
                session.AutoPrices.RemoveOverride(removedKey);
                await ui.SendText(reply, UndoMarkup("undo:search", "list:0", L("📋 Searches", "📋 Zoekopdrachten")));
            }
            else
            {
                await ui.SendText(reply);
            }
        }
        else if (text == "/pause")
        {
            await SendPauseMenu();
        }
        else if (text == "/snooze" || text.StartsWith("/snooze "))
        {
            await HandleSnoozeCommand(text);
        }
        else if (text == "/resume")
        {
            session.SetPaused(false, null);
            await ui.SendText(L("▶️ Searching again.", "▶️ Zoeken hervat."));
        }
        else if (text == "/status")
        {
            await ui.SendText(buildStatusText(session), HomeButtonMarkup());
        }
        else if (text == "/help")
        {
            await ui.SendText(BuildHelpText(), HomeButtonMarkup(), parseMode: "HTML");
        }
    }

    public async Task HandleCallback(string callbackId, long messageId, string data)
    {
        string[] parts = data.Split(':');
        string action = parts.Length > 0 ? parts[0] : "";

        // Main Home Menu navigation
        if (action == "menu" && parts.Length >= 2)
        {
            ResetWizardState();
            await HandleMenuCallback(callbackId, messageId, parts[1]);
            return;
        }

        // 1-tap Undo
        if (action == "undo" && parts.Length >= 2)
        {
            step = "";
            await HandleUndoCallback(callbackId, messageId, parts[1]);
            return;
        }

        // Starter packs
        if (action == "pack" && parts.Length >= 2)
        {
            step = "";
            await HandleStarterPackCallback(callbackId, messageId, parts[1]);
            return;
        }

        // Pause / Snooze buttons
        if (action == "snz" && parts.Length >= 2)
        {
            step = "";
            await HandleSnoozeCallback(callbackId, messageId, parts[1]);
            return;
        }

        // Button-driven Flips UI
        if (action == "flip" && parts.Length >= 2)
        {
            await HandleFlipCallback(callbackId, messageId, parts);
            return;
        }

        // Button-driven Car Settings UI (/cars)
        if (action == "car" && parts.Length >= 2)
        {
            await HandleCarCallback(callbackId, messageId, parts);
            return;
        }

        // Live "Check now" button inside a search detail card
        if (action == "chk" && parts.Length >= 3 &&
            int.TryParse(parts[1], out int chkId) && int.TryParse(parts[2], out int chkPage))
        {
            SearchRule? rule = session.SearchList.FindById(chkId);
            if (rule == null)
            {
                await ui.AnswerCallbackQuery(callbackId, "Search not found");
                return;
            }

            await ui.AnswerCallbackQuery(callbackId, "⚡ Checking Marktplaats...");
            string report = await checkSearchNow(session, rule);
            string backMarkup = Telegram.InlineKeyboard(new[]
            {
                new[] { Telegram.CallbackButton("⬅️ Back to search", $"item:{rule.Id}:{chkPage}") }
            });
            await ui.SendText(report, backMarkup, parseMode: "HTML");
            return;
        }

        // Weekly tune-up ✅ / ❌ buttons
        if (action == "tu" && parts.Length >= 3 && int.TryParse(parts[2], out int tuId))
        {
            if (parts[1] == "ok")
            {
                string msg = session.TuneUp.ApplySuggestion(session, tuId, out bool ok);
                await ui.AnswerCallbackQuery(callbackId, ok ? "Applied ✅" : msg);
                if (ok)
                {
                    await RefreshTuneUpMarkup(messageId);
                    await ui.SendText(msg);
                }
            }
            else
            {
                string msg = session.TuneUp.DismissSuggestion(tuId);
                await ui.AnswerCallbackQuery(callbackId, msg);
                await RefreshTuneUpMarkup(messageId);
            }
            return;
        }

        // Copy-ready Dutch buyer message button under each alert
        if (action == "msg" && parts.Length >= 2)
        {
            string msgItemId = string.Join(":", parts.Skip(1));
            string userHash = EventLog.HashUser(session.ChatId);
            SentListingRef? recent = session.GetRecentById(msgItemId);
            HistoryEntry? hist = session.History.GetById(msgItemId);
            var logged = recent == null && hist == null ? EventLog.FindRecentSent(msgItemId, userHash: userHash) : null;

            string title = recent?.Title ?? hist?.Title ?? logged?.Title ?? "";
            double price = recent != null && recent.Price > 0
                ? recent.Price
                : (hist != null && hist.Price > 0 ? hist.Price : (logged?.Price ?? 0));
            bool isFree = string.Equals(recent?.PriceType, "FREE", StringComparison.OrdinalIgnoreCase);
            double suggestedOffer = !isFree && price > 0 ? Math.Round(price * 0.85) : 0;
            bool canShip = recent?.CanShip ?? true;
            string hintQ = recent?.HintQuestion ?? "";
            string aiOpener = recent?.AiOpener ?? "";

            string buyMsg = Filters.BuildBuyMessage(title, price, suggestedOffer, canShip, hintQ, aiOpener, isFree);
            await ui.AnswerCallbackQuery(callbackId, "Tap the message to copy!");
            await ui.SendText(
                $"💬 <b>{L("Tap to copy message:", "Tik om bericht te kopiëren:")}</b>\n\n<code>{Encode(buyMsg)}</code>",
                parseMode: "HTML");
            return;
        }

        // Inline 👍 / 👎 deal feedback buttons
        if (action == "fb" && parts.Length >= 3)
        {
            string vote = parts[1];
            string fbItemId = string.Join(":", parts.Skip(2));
            string userHash = EventLog.HashUser(session.ChatId);
            SentListingRef? recent = session.GetRecentById(fbItemId);
            HistoryEntry? hist = session.History.GetById(fbItemId);
            var logged = recent == null || string.IsNullOrEmpty(recent.Title) || string.IsNullOrEmpty(recent.MatchedSearch)
                ? EventLog.FindRecentSent(fbItemId, userHash: userHash)
                : null;

            string fbTitle = !string.IsNullOrEmpty(recent?.Title)
                ? recent.Title
                : (!string.IsNullOrEmpty(logged?.Title) ? logged.Value.Title : (hist?.Title ?? ""));
            string fbSearch = !string.IsNullOrEmpty(recent?.MatchedSearch)
                ? recent.MatchedSearch
                : (!string.IsNullOrEmpty(logged?.Search) ? logged.Value.Search : (hist?.Search ?? ""));
            double fbPrice = recent != null && recent.Price > 0
                ? recent.Price
                : (logged != null && logged.Value.Price > 0 ? logged.Value.Price : (hist?.Price ?? 0));
            int fbCategory = recent != null && recent.CategoryId > 0
                ? recent.CategoryId
                : (logged != null && logged.Value.Category > 0 ? logged.Value.Category : (hist?.Category ?? 0));
            string fbSource = !string.IsNullOrEmpty(recent?.Source)
                ? recent.Source
                : (!string.IsNullOrEmpty(logged?.Source) ? logged.Value.Source : InferSourceFromId(fbItemId));

            EventLog.Write("feedback", new
            {
                user = userHash,
                id = fbItemId,
                source = fbSource,
                vote,
                title = fbTitle,
                search = fbSearch,
                price = fbPrice,
                category = fbCategory
            });
            EventLog.InvalidateFeedbackCache();
            string reply = vote == "good"
                ? L("👍 Logged as good deal", "👍 Opgeslagen als goede deal")
                : L("👎 Logged as junk", "👎 Opgeslagen als rommel");
            await ui.AnswerCallbackQuery(callbackId, reply);
            return;
        }

        // Inline "👀 Watch" / "✅ Watching" toggle right under a listing card
        if (action == "w" && parts.Length >= 2)
        {
            await HandleInlineWatchToggle(callbackId, messageId, parts[1]);
            return;
        }

        if (action == "wtgt" && parts.Length >= 2)
        {
            string itemId = parts[1];
            WatchItem? item = session.Watchlist.Get(itemId);
            if (item == null)
            {
                await ui.AnswerCallbackQuery(callbackId, "Not in watchlist");
                return;
            }

            targetWatchId = itemId;
            step = "watch_target";
            await ui.AnswerCallbackQuery(callbackId);
            await ui.SendText(
                $"🎯 Send your target price for <b>{Encode(item.Title)}</b> (e.g. 80, or 0 for any drop). (or /cancel)",
                parseMode: "HTML");
            return;
        }

        if (action == "wdel" && parts.Length >= 2)
        {
            string itemId = parts[1];
            lastDeletedWatch = session.Watchlist.Get(itemId);
            session.Watchlist.Remove(itemId);
            await ui.AnswerCallbackQuery(callbackId, "Stopped watching");
            string name = lastDeletedWatch?.Title ?? itemId;
            await ui.EditMessage(
                messageId,
                $"❌ Stopped watching <b>{Encode(name)}</b>.",
                UndoMarkup("undo:watch", "menu:watch", L("👀 Watchlist", "👀 Volglijst")),
                parseMode: "HTML");
            return;
        }

        if (action == "ws" && parts.Length >= 2)
        {
            string itemId = parts[1];
            HistoryEntry? hist = session.History.GetById(itemId);
            if (hist == null)
            {
                await ui.AnswerCallbackQuery(callbackId, "Listing not found");
                return;
            }

            session.Watchlist.AddOrUpdate(new WatchItem
            {
                Id = hist.Id,
                Title = hist.Title,
                Link = $"https://link.marktplaats.nl/{hist.Id}",
                LastPrice = hist.Price,
                AddedAt = DateTime.Now,
                LastCheckedAt = DateTime.MinValue
            });
            await ui.AnswerCallbackQuery(callbackId, $"👀 Watching {hist.Title}");
            return;
        }

        if (action == "list" && parts.Length >= 2)
        {
            if (parts[1] == "find")
            {
                step = "list_find";
                await ui.AnswerCallbackQuery(callbackId);
                await ui.SendText(L(
                    "🔍 Type part of a search name to find it (e.g. <code>rtx</code> or <code>monitor</code>). (or /cancel)",
                    "🔍 Typ een deel van een zoekopdracht (bijv. <code>rtx</code> of <code>monitor</code>). (of /cancel)"),
                    parseMode: "HTML");
                return;
            }

            if (int.TryParse(parts[1], out int page))
            {
                step = "";
                await RunWithCallbackAck(callbackId, () => SendListPage(page, messageId));
                return;
            }
        }
        else if (action == "item" && parts.Length >= 3 &&
                 int.TryParse(parts[1], out int itemId) && int.TryParse(parts[2], out int itemPage))
        {
            step = "";
            SearchRule? rule = session.SearchList.FindById(itemId);
            if (rule == null)
            {
                await RunWithCallbackAck(callbackId, () => SendListPage(itemPage, messageId), "Search not found");
                return;
            }

            await RunWithCallbackAck(callbackId, () => SendSearchDetail(rule, itemPage, messageId));
        }
        else if (action == "sstat" && parts.Length >= 3 &&
                 int.TryParse(parts[1], out int ssPage) && int.TryParse(parts[2], out int ssDays))
        {
            await RunWithCallbackAck(callbackId, () => SendSearchStatsQuietPage(ssPage, ssDays, messageId));
            return;
        }
        else if (action == "ssdel" && parts.Length >= 4 &&
                 int.TryParse(parts[1], out int ssDelId) &&
                 int.TryParse(parts[2], out int ssDelPage) &&
                 int.TryParse(parts[3], out int ssDelDays))
        {
            SearchRule? rule = session.SearchList.FindById(ssDelId);
            if (rule == null)
            {
                await RunWithCallbackAck(callbackId, () => SendSearchStatsQuietPage(ssDelPage, ssDelDays, messageId), "Already removed");
                return;
            }

            lastDeletedRule = rule;
            session.SearchList.Remove(rule.Key, out string removedKey);
            if (removedKey != "")
            {
                session.RemoveWatermark(removedKey);
                session.Scheduler.Remove(removedKey);
                session.Stats.Remove(removedKey);
                session.AutoPrices.RemoveOverride(removedKey);
            }
            await RunWithCallbackAck(callbackId, () => SendSearchStatsQuietPage(ssDelPage, ssDelDays, messageId, showUndo: true), $"Deleted {rule.Query}");
            return;
        }
        else if (action == "espd" && parts.Length >= 3 &&
                 int.TryParse(parts[1], out int espdId) && int.TryParse(parts[2], out int espdPage))
        {
            SearchRule? rule = session.SearchList.FindById(espdId);
            if (rule == null)
            {
                await ui.AnswerCallbackQuery(callbackId, "Search not found");
                return;
            }

            await RunWithCallbackAck(callbackId, () => SendEditSpeedPicker(rule, espdPage, messageId));
        }
        else if (action == "sspd" && parts.Length >= 4 &&
                 int.TryParse(parts[1], out int sspdId) && int.TryParse(parts[3], out int sspdPage))
        {
            SearchRule? rule = session.SearchList.FindById(sspdId);
            if (rule == null)
            {
                await ui.AnswerCallbackQuery(callbackId, "Search not found");
                return;
            }

            string tierChoice = parts[2].ToLowerInvariant();
            rule.Urgent = tierChoice == "urgent";
            rule.Slow = tierChoice == "slow";
            session.SearchList.UpdateRule(rule);
            session.Scheduler.WakeUpRuleAndGroups(rule);
            string toast = rule.Urgent ? "Speed: Urgent 🚨" : (rule.Slow ? "Speed: Slow 🐢" : "Speed: Normal ⚖️");
            await RunWithCallbackAck(callbackId, () => SendSearchDetail(rule, sspdPage, messageId), toast);
        }
        else if (action == "turg" && parts.Length >= 3 &&
                 int.TryParse(parts[1], out int turgId) && int.TryParse(parts[2], out int turgPage))
        {
            SearchRule? rule = session.SearchList.FindById(turgId);
            if (rule == null)
            {
                await ui.AnswerCallbackQuery(callbackId, "Search not found");
                return;
            }

            // Legacy cycle support for already-sent buttons: normal -> urgent -> slow -> normal
            if (!rule.Urgent && !rule.Slow)
            {
                rule.Urgent = true;
                rule.Slow = false;
            }
            else if (rule.Urgent)
            {
                rule.Urgent = false;
                rule.Slow = true;
            }
            else
            {
                rule.Urgent = false;
                rule.Slow = false;
            }

            session.SearchList.UpdateRule(rule);
            session.Scheduler.WakeUpRuleAndGroups(rule);
            string toast = rule.Urgent ? "Tier: Urgent 🚨" : (rule.Slow ? "Tier: Slow 🐢" : "Tier: Normal ⚖️");
            await RunWithCallbackAck(callbackId, () => SendSearchDetail(rule, turgPage, messageId), toast);
        }
        else if (action == "del" && parts.Length >= 3 &&
                 int.TryParse(parts[1], out int delId) && int.TryParse(parts[2], out int delPage))
        {
            step = "";
            SearchRule? rule = session.SearchList.FindById(delId);
            if (rule == null)
            {
                await ui.AnswerCallbackQuery(callbackId, "Already removed");
                await SendListPage(delPage, messageId);
                return;
            }

            lastDeletedRule = rule;
            session.SearchList.Remove(rule.Key, out string removedKey);
            if (removedKey != "")
            {
                session.RemoveWatermark(removedKey);
                session.Scheduler.Remove(removedKey);
                session.Stats.Remove(removedKey);
                session.AutoPrices.RemoveOverride(removedKey);
            }

            await ui.AnswerCallbackQuery(callbackId, $"Removed {rule.Query}");
            await ui.EditMessage(
                messageId,
                $"🗑️ Removed <b>{Encode(rule.Query)}</b> (€{rule.MaxPrice}).",
                UndoMarkup("undo:search", $"list:{delPage}", L("📋 Back to list", "📋 Terug naar lijst")),
                parseMode: "HTML");
        }
        else if (action == "editp" && parts.Length >= 3 &&
                 int.TryParse(parts[1], out int editPriceId) && int.TryParse(parts[2], out int editPricePage))
        {
            SearchRule? rule = session.SearchList.FindById(editPriceId);
            if (rule == null)
            {
                await ui.AnswerCallbackQuery(callbackId, "Search not found");
                return;
            }

            editRuleId = rule.Id;
            editReturnPage = editPricePage;
            step = "edit_price";
            await ui.AnswerCallbackQuery(callbackId);
            await ui.SendText(
                $"💶 Send the new max price for <b>{Encode(rule.Query)}</b> (currently €{rule.MaxPrice}). (or /cancel)",
                parseMode: "HTML");
        }
        else if (action == "edits" && parts.Length >= 3 &&
                 int.TryParse(parts[1], out int editSkipId) && int.TryParse(parts[2], out int editSkipPage))
        {
            SearchRule? rule = session.SearchList.FindById(editSkipId);
            if (rule == null)
            {
                await ui.AnswerCallbackQuery(callbackId, "Search not found");
                return;
            }

            editRuleId = rule.Id;
            editReturnPage = editSkipPage;
            step = "edit_skip";
            string current = rule.SkipWords.Length > 0 ? string.Join(", ", rule.SkipWords) : "none";
            string markup = Telegram.InlineKeyboard(new[]
            {
                new[] { Telegram.CallbackButton("🖥️ Monitor faults preset", $"eskp:{rule.Id}:monitor:{editSkipPage}") },
                new[] { Telegram.CallbackButton("💧 Waterschade only", $"eskp:{rule.Id}:water:{editSkipPage}") },
                new[] { Telegram.CallbackButton("🧹 Clear skip words", $"eskp:{rule.Id}:none:{editSkipPage}") },
                new[] { Telegram.CallbackButton("⬅️ Back", $"item:{rule.Id}:{editSkipPage}") }
            });
            await ui.AnswerCallbackQuery(callbackId);
            await ui.EditMessage(
                messageId,
                $"🚫 Edit skip words for <b>{Encode(rule.Query)}</b>\nCurrent: <code>{Encode(current)}</code>\n\nPick a preset or type new comma-separated words:",
                markup,
                parseMode: "HTML");
        }
        else if (action == "eskp" && parts.Length >= 4 &&
                 int.TryParse(parts[1], out int eskpId) && int.TryParse(parts[3], out int eskpPage))
        {
            SearchRule? rule = session.SearchList.FindById(eskpId);
            step = "";
            if (rule == null)
            {
                await ui.AnswerCallbackQuery(callbackId, "Search not found");
                return;
            }

            rule.SkipWords = parts[2] switch
            {
                "monitor" => MonitorSkipPreset.ToArray(),
                "water" => WaterSkipPreset.ToArray(),
                _ => Array.Empty<string>()
            };
            session.SearchList.UpdateRule(rule);
            await ui.AnswerCallbackQuery(callbackId, "Skip words updated");
            await SendSearchDetail(rule, eskpPage, messageId);
        }
        else if (action == "nat" && parts.Length >= 2 && parts[1] == "cat")
        {
            if (string.IsNullOrWhiteSpace(pendingRule.Query))
            {
                await ui.AnswerCallbackQuery(callbackId, "Prompt expired");
                await ui.EditMessage(messageId, "⚠️ That prompt expired. Send /add to add a search.", HomeButtonMarkup());
                return;
            }
            await ui.AnswerCallbackQuery(callbackId);
            await AskCategoryForAdd(messageId);
        }
        else if (action == "url" && parts.Length >= 2)
        {
            await ui.AnswerCallbackQuery(callbackId);
            if (parts[1] == "save")
            {
                step = "";
                if (string.IsNullOrWhiteSpace(pendingRule.Query))
                {
                    await ui.EditMessage(messageId, "⚠️ That prompt expired. Send /add to add a search.", HomeButtonMarkup());
                    return;
                }

                SearchRule toSave = pendingRule;
                pendingRule = new SearchRule();
                string saveMsg = AppendAddBudgetWarning(toSave, session.SearchList.AddRule(toSave));
                await ui.EditMessage(messageId, saveMsg, HomeButtonMarkup(), parseMode: "HTML");
            }
            else if (parts[1] == "skip")
            {
                if (string.IsNullOrWhiteSpace(pendingRule.Query))
                {
                    await ui.EditMessage(messageId, "⚠️ That prompt expired. Send /add to add a search.", HomeButtonMarkup());
                    return;
                }
                await AskSkipWordsForAdd(messageId);
            }
            else if (parts[1] == "price")
            {
                if (string.IsNullOrWhiteSpace(pendingRule.Query))
                {
                    await ui.EditMessage(messageId, "⚠️ That prompt expired. Send /add to add a search.", HomeButtonMarkup());
                    return;
                }
                step = "add_price";
                await ui.EditMessage(
                    messageId,
                    $"💶 What's the max price for <b>{Encode(pendingRule.Query)}</b>? (or /cancel)",
                    parseMode: "HTML");
            }
            else
            {
                step = "";
                pendingRule = new SearchRule();
                await ui.EditMessage(messageId, L("👍 Cancelled.", "👍 Geannuleerd."));
            }
        }
        else if (action == "addcat" && parts.Length >= 2)
        {
            if (string.IsNullOrWhiteSpace(pendingRule.Query))
            {
                await ui.AnswerCallbackQuery(callbackId, "Prompt expired");
                await ui.EditMessage(messageId, "⚠️ That prompt expired. Send /add to add a search.", HomeButtonMarkup());
                return;
            }
            pendingRule.Category = parts[1];
            pendingRule.SubCategory = 0;
            await ui.AnswerCallbackQuery(callbackId);
            await AskSkipWordsForAdd(messageId);
        }
        else if (action == "addskip" && parts.Length >= 2)
        {
            if (string.IsNullOrWhiteSpace(pendingRule.Query))
            {
                await ui.AnswerCallbackQuery(callbackId, "Prompt expired");
                await ui.EditMessage(messageId, "⚠️ That prompt expired. Send /add to add a search.", HomeButtonMarkup());
                return;
            }
            pendingRule.SkipWords = parts[1] switch
            {
                "monitor" => MonitorSkipPreset.ToArray(),
                "water" => WaterSkipPreset.ToArray(),
                _ => Array.Empty<string>()
            };
            await ui.AnswerCallbackQuery(callbackId);
            await AskUrgentForAdd(messageId);
        }
        else if (action == "addurg" && parts.Length >= 2)
        {
            step = "";
            if (string.IsNullOrWhiteSpace(pendingRule.Query))
            {
                await ui.AnswerCallbackQuery(callbackId, "Prompt expired");
                await ui.EditMessage(messageId, "⚠️ That prompt expired. Send /add to add a search.", HomeButtonMarkup());
                return;
            }
            string tierChoice = parts[1].ToLowerInvariant();
            pendingRule.Urgent = tierChoice == "yes" || tierChoice == "urgent";
            pendingRule.Slow = tierChoice == "slow";
            SearchRule toSave = pendingRule;
            pendingRule = new SearchRule();
            string result = AppendAddBudgetWarning(toSave, session.SearchList.AddRule(toSave));
            await RunWithCallbackAck(callbackId, () => ui.EditMessage(messageId, result, HomeButtonMarkup(), parseMode: "HTML"), "Saved!");
        }
        else if (action == "set" && parts.Length >= 2)
        {
            step = "";
            await HandleSettingsCallback(callbackId, messageId, parts[1]);
        }
        else if (action == "disc" && parts.Length >= 2)
        {
            step = "";
            await HandleDiscordCallback(callbackId, messageId, parts[1]);
        }
        else if (action == "blk" && parts.Length >= 2)
        {
            step = "";
            await HandleBlockCallback(callbackId, messageId, parts);
        }
        else if (action == "ai" && parts.Length >= 2)
        {
            step = "";
            await HandleAiCallback(callbackId, messageId, parts);
        }
        else if (action == "usr" && parts.Length >= 3 && parts[1] == "del" && session.IsOwner)
        {
            step = "";
            string targetId = parts[2];
            bool removed = userManager.RemoveUser(targetId);
            await ui.AnswerCallbackQuery(callbackId, removed ? "User removed" : "Couldn't remove");
            await SendUsersMenu(messageId);
        }
        else
        {
            await ui.AnswerCallbackQuery(callbackId);
        }
    }

    private async Task RefreshTuneUpMarkup(long messageId)
    {
        List<TuneUpSuggestion> pending = session.TuneUp.GetPendingSuggestions()
            .OrderBy(s => s.Id)
            .Take(10)
            .ToList();
        List<object[]> rows = new List<object[]>();
        foreach (TuneUpSuggestion s in pending)
        {
            string shortLbl = s.Kind switch
            {
                "price" => $"{Telegram.SafeTruncate(s.Query, 14)} → €{s.NewPrice}",
                "alias" => $"+alias {s.AliasValue}",
                "rmskip" => $"-skip {s.TargetWord}",
                "addskip" => $"+skip {s.TargetWord}",
                _ => $"#{s.Id}"
            };
            rows.Add(new[]
            {
                Telegram.CallbackButton($"✅ {shortLbl}", $"tu:ok:{s.Id}"),
                Telegram.CallbackButton("❌ Skip", $"tu:no:{s.Id}")
            });
        }
        rows.Add(new[] { Telegram.CallbackButton("🏠 Menu", "menu:home") });
        await ui.EditReplyMarkup(messageId, Telegram.InlineKeyboard(rows));
    }

    private static string InferSourceFromId(string itemId)
    {
        if (string.IsNullOrEmpty(itemId)) return "Marktplaats";
        if (itemId.StartsWith("vinted-", StringComparison.OrdinalIgnoreCase)) return "Vinted";
        if (itemId.StartsWith("ebay-", StringComparison.OrdinalIgnoreCase)) return "eBay.de";
        if (itemId.StartsWith("2dh-", StringComparison.OrdinalIgnoreCase)) return "2dehands.be";
        if (itemId.StartsWith("cb-", StringComparison.OrdinalIgnoreCase)) return "Coolblue Tweedekans";
        if (itemId.StartsWith("tw", StringComparison.OrdinalIgnoreCase)) return "Tweakers";
        return "Marktplaats";
    }

    public static bool TryParseEuro(string raw, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string clean = raw.Replace("€", "").Replace("EUR", "", StringComparison.OrdinalIgnoreCase)
            .Replace("eur", "", StringComparison.OrdinalIgnoreCase)
            .Replace(",-", "").Replace(".-", "").Trim();
        if (clean == "" || clean.StartsWith('-'))
        {
            return false;
        }

        if (clean is "0" or "0.0" or "0,0" or "0.00" or "0,00")
        {
            value = 0;
            return true;
        }

        // Strict character check so "abc" or "NaN" or "Infinity" never parses
        foreach (char c in clean)
        {
            if (!char.IsDigit(c) && c != '.' && c != ',' && c != ' ')
            {
                return false;
            }
        }

        string noSpaces = clean.Replace(" ", "");
        if (!AdaptiveHtmlExtractor.TryParseFlexiblePrice(noSpaces, out double parsed) || !double.IsFinite(parsed) || parsed <= 0)
        {
            return false;
        }

        value = Math.Round(parsed, 2);
        return true;
    }

    public static string NormalizeCommand(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.StartsWith('/'))
        {
            return text;
        }

        int sepIndex = text.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
        string commandPart = sepIndex >= 0 ? text.Substring(0, sepIndex) : text;
        int atIndex = commandPart.IndexOf('@');
        if (atIndex >= 0)
        {
            commandPart = commandPart.Substring(0, atIndex);
        }

        commandPart = commandPart.ToLowerInvariant();
        return sepIndex >= 0 ? commandPart + text.Substring(sepIndex) : commandPart;
    }

    private static string Encode(string value) => WebUtility.HtmlEncode(value);
}
