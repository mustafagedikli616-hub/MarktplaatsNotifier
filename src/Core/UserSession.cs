using System.Globalization;
using System.IO.Compression;
using System.Text.Json;

namespace MarktplaatsNotifier;

public class UserProfileData
{
    public string ChatId { get; set; } = "";
    public string TelegramChatId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Postcode { get; set; } = "";
    public int PickupKm { get; set; } = 0;
    public bool OnboardingComplete { get; set; } = false;
    public DateTime JoinedAt { get; set; } = DateTime.Now;
}

// Per-user alert destination settings stored in channels.json (gitignored, never included in /backup zips).
// A user can enable Telegram only, Discord webhook only, or both at the same time.
public class UserChannelsConfig
{
    public string TelegramChatId { get; set; } = "";
    public bool TelegramEnabled { get; set; } = true;
    public string DiscordWebhookUrl { get; set; } = "";
    public bool DiscordEnabled { get; set; } = true;
    public string DiscordPingMention { get; set; } = "@here";

    public bool HasTelegram => TelegramEnabled && !string.IsNullOrWhiteSpace(TelegramChatId);
    public bool HasDiscord => DiscordEnabled && DiscordWebhookNotifier.IsValidWebhookUrl(DiscordWebhookUrl);

    public string FormatSummary()
    {
        if (HasTelegram && HasDiscord) return "Telegram + Discord";
        if (HasTelegram) return "Telegram";
        if (HasDiscord) return "Discord";
        return "None";
    }
}

public class SentListingRef
{
    public string Id { get; set; } = "";
    public long MessageId { get; set; }
    public string Source { get; set; } = "Marktplaats";
    public string Title { get; set; } = "";
    public string Link { get; set; } = "";
    public double Price { get; set; }
    public string PriceType { get; set; } = "";
    public double HighestBid { get; set; }
    public int BidCount { get; set; }
    public string SellerName { get; set; } = "";
    public string MatchedSearch { get; set; } = "";
    public string MatchedSearchKey { get; set; } = "";
    public int CategoryId { get; set; }
    public bool CanShip { get; set; }
    public string HintQuestion { get; set; } = "";
    public string AiOpener { get; set; } = "";
    public double TypicalPrice { get; set; }
}

public class UserSession
{
    public static readonly object SecretsFileLock = new object();
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true };

    private static readonly string[] BackupFileNames =
    {
        "searches.txt", "hints.txt", "settings.json", "blocklist.json",
        "watchlist.json", "flips.json", "inventory.json", "stats.json", "history.txt", "profile.json",
        "auto_prices.json", "aliases.json"
    };

    private readonly string token;
    private readonly HttpClient discordHttpClient;
    private readonly string seenPath;
    private readonly string profilePath;
    private readonly string channelsPath;
    private readonly string recentSentPath;
    private readonly object seenLock = new object();
    private readonly object watermarkLock = new object();
    private readonly object recentLock = new object();
    private readonly object profileLock = new object();
    private readonly object channelsLock = new object();
    private readonly object pauseLock = new object();
    private readonly object budgetLock = new object();
    private readonly object warmupLock = new object();
    private readonly HashSet<string> pendingWarmupRules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public void MarkRuleWarmupNeeded(string ruleKey)
    {
        if (string.IsNullOrWhiteSpace(ruleKey)) return;
        lock (warmupLock) { pendingWarmupRules.Add(ruleKey.Trim()); }
    }

    public bool HasRuleWarmupNeeded(string ruleKey)
    {
        if (string.IsNullOrWhiteSpace(ruleKey)) return false;
        lock (warmupLock) { return pendingWarmupRules.Contains(ruleKey.Trim()); }
    }

    public bool ConsumeRuleWarmupNeeded(string ruleKey)
    {
        if (string.IsNullOrWhiteSpace(ruleKey)) return false;
        lock (warmupLock) { return pendingWarmupRules.Remove(ruleKey.Trim()); }
    }

    public void ClearRuleWarmupNeeded(string ruleKey)
    {
        if (string.IsNullOrWhiteSpace(ruleKey)) return;
        lock (warmupLock) { pendingWarmupRules.Remove(ruleKey.Trim()); }
    }
    private IAlertNotifier notifier = null!;
    private DiscordWebhookNotifier? discordNotifier;
    private DiscordBotNotifier? discordBotNotifier;
    private string discordBotChannelLabel = "";
    private readonly Queue<string> recentIdOrder = new Queue<string>();
    private readonly Queue<long> recentMessageOrder = new Queue<long>();
    private bool paused;
    private DateTime? pausedUntil;
    private DateTime joinedAt = DateTime.Now;
    private int listingsSent;

    public string ChatId { get; }
    public bool IsOwner { get; }
    public string Name { get; set; }
    public string DataDir { get; }
    public string Postcode { get; set; }
    public int PickupKm { get; set; }
    public bool OnboardingComplete { get; set; }
    public bool Paused
    {
        get { lock (pauseLock) { return paused; } }
        set { lock (pauseLock) { paused = value; } }
    }
    public DateTime? PausedUntil
    {
        get { lock (pauseLock) { return pausedUntil; } }
        set { lock (pauseLock) { pausedUntil = value; } }
    }

    public void SetPaused(bool isPaused, DateTime? until = null)
    {
        lock (pauseLock)
        {
            paused = isPaused;
            pausedUntil = isPaused ? until : null;
        }
    }

    public (bool IsPaused, DateTime? Until) GetPauseState()
    {
        lock (pauseLock)
        {
            return (paused, pausedUntil);
        }
    }

    public bool TryExpireSnooze(DateTime? nowOverride = null)
    {
        DateTime now = nowOverride ?? DateTime.Now;
        lock (pauseLock)
        {
            if (paused && pausedUntil.HasValue && now >= pausedUntil.Value)
            {
                paused = false;
                pausedUntil = null;
                return true;
            }
            return false;
        }
    }

    public Telegram Telegram { get; }
    public UserChannelsConfig Channels { get; private set; } = new UserChannelsConfig();
    public DiscordWebhookNotifier? DiscordNotifier { get { lock (channelsLock) { return discordNotifier; } } }
    public DiscordBotNotifier? DiscordBotNotifier { get { lock (channelsLock) { return discordBotNotifier; } } }
    public IAlertNotifier Notifier { get { lock (channelsLock) { return notifier; } } }
    public CommandHandler? DiscordCommands { get; set; }
    public SearchList SearchList { get; }
    public SearchScheduler Scheduler { get; } = new SearchScheduler();
    public BotSettings Settings { get; }
    public ListingHistory History { get; }
    public ListingLifecycleTracker Lifecycle { get; }
    public AlertRetryQueue AlertRetries { get; }
    public Blocklist Blocklist { get; }
    public Watchlist Watchlist { get; }
    public FlipTracker FlipTracker { get; }
    public InventoryLedger Inventory { get; }
    public SearchAttributionStore Attribution { get; }
    public SearchStats Stats { get; }
    public AutoPriceStore AutoPrices { get; }
    public SoldTracker SoldTracker { get; }
    public WeeklyTuneUp TuneUp { get; }
    public DailyDigest Digest { get; } = new DailyDigest();
    public ActivityFeed Feed { get; } = new ActivityFeed();
    public AiGrader AiGrader { get; }

    public HashSet<string> SeenIds { get; } = new HashSet<string>();
    public Dictionary<string, long> NewestIdPerSearch { get; } =
        new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, SentListingRef> RecentById { get; } =
        new Dictionary<string, SentListingRef>(StringComparer.OrdinalIgnoreCase);
    public Dictionary<long, SentListingRef> RecentByMessageId { get; } = new Dictionary<long, SentListingRef>();

    public int ChecksDone { get; set; }
    public int ListingsSent
    {
        get => Volatile.Read(ref listingsSent);
        set => Volatile.Write(ref listingsSent, value);
    }
    public int IncrementListingsSent() => Interlocked.Increment(ref listingsSent);
    public DateTime LastHeartbeat { get; set; } = DateTime.Now;
    public int ChecksAtLastHeartbeat { get; set; }

    public CommandHandler? Commands { get; set; }

    public UserSession(
        string chatId,
        bool isOwner,
        string name,
        string dataDir,
        string token,
        string postcode,
        int pickupKm,
        bool onboardingComplete,
        HttpClient telegramClient,
        HttpClient marktplaatsClient,
        HttpClient? discordClient = null)
    {
        Directory.CreateDirectory(dataDir);

        ChatId = chatId;
        IsOwner = isOwner;
        Name = name;
        DataDir = dataDir;
        this.token = token;
        discordHttpClient = discordClient ?? telegramClient;
        Postcode = postcode;
        PickupKm = pickupKm;
        OnboardingComplete = onboardingComplete;

        seenPath = Path.Combine(dataDir, "seen.txt");
        profilePath = Path.Combine(dataDir, "profile.json");
        channelsPath = Path.Combine(dataDir, "channels.json");
        recentSentPath = Path.Combine(dataDir, "recent_sent.json");

        Telegram = new Telegram(telegramClient, token, chatId);
        LoadChannelsConfig();
        SearchList = new SearchList(dataDir)
        {
            MaxRules = isOwner ? 0 : BotSettings.DefaultMaxSearchesPerNonOwner
        };
        bool hadSettingsFile = File.Exists(Path.Combine(dataDir, "settings.json"));
        Settings = BotSettings.Load(dataDir);
        if (!hadSettingsFile && pickupKm > 0)
        {
            Settings.PickupKm = Math.Clamp(pickupKm, 0, 500);
            Settings.Save();
        }
        // PickupKm is a first-class setting (default 25 km); sync session.PickupKm from Settings.PickupKm
        PickupKm = Settings.PickupKm;
        if (!isOwner && File.Exists(profilePath))
        {
            try
            {
                UserProfileData? existingProf = JsonSerializer.Deserialize<UserProfileData>(File.ReadAllText(profilePath));
                if (existingProf != null && existingProf.JoinedAt != DateTime.MinValue)
                {
                    joinedAt = existingProf.JoinedAt;
                }
            }
            catch
            {
            }
        }
        History = new ListingHistory(dataDir);
        Lifecycle = new ListingLifecycleTracker(dataDir);
        AlertRetries = new AlertRetryQueue(dataDir);
        Blocklist = new Blocklist(dataDir);
        Watchlist = new Watchlist(dataDir);
        FlipTracker = new FlipTracker(dataDir);
        Inventory = new InventoryLedger(dataDir);
        Attribution = new SearchAttributionStore(dataDir);
        Stats = new SearchStats(dataDir);
        AutoPrices = new AutoPriceStore(dataDir);
        SoldTracker = new SoldTracker(dataDir);
        TuneUp = new WeeklyTuneUp(dataDir);
        AiGrader = new AiGrader(marktplaatsClient, dataDir);
    }

    public string LoadData()
    {
        string loadError = SearchList.Load();
        if (loadError != "")
        {
            return loadError;
        }

        History.Load();
        Lifecycle.Load();
        Blocklist.Load();
        Watchlist.Load();
        FlipTracker.Load();
        Inventory.Load();
        Inventory.ImportLegacyFlipsOnce(FlipTracker.AllItems);
        Attribution.Load();
        Stats.Load();
        AutoPrices.Load();
        SoldTracker.Load();
        TuneUp.Load();
        LoadRecentSent();

        lock (seenLock)
        {
            if (File.Exists(seenPath))
            {
                string[] savedIds = File.ReadAllLines(seenPath);
                if (savedIds.Length > 50000)
                {
                    savedIds = savedIds[^50000..];
                    string tempSeen = seenPath + ".tmp";
                    File.WriteAllLines(tempSeen, savedIds);
                    File.Move(tempSeen, seenPath, overwrite: true);
                }

                foreach (string id in savedIds)
                {
                    if (id != "")
                    {
                        SeenIds.Add(id);
                    }
                }
            }
        }

        return "";
    }

    public void SaveProfile()
    {
        Settings.PickupKm = Math.Clamp(PickupKm, 0, 500);
        Settings.Save();
        PickupKm = Settings.PickupKm;

        lock (profileLock)
        {
            if (IsOwner)
            {
                lock (SecretsFileLock)
                {
                    string secretsPath = Path.Combine(DataDir, "secrets.txt");
                    List<string> lines = new List<string>
                    {
                        token, ChatId, Postcode, PickupKm.ToString(CultureInfo.InvariantCulture)
                    };
                    // Preserve any extra lines in secrets.txt (e.g. EBAY_CLIENT_ID / EBAY_CLIENT_SECRET)
                    if (File.Exists(secretsPath))
                    {
                        string[] existing = File.ReadAllLines(secretsPath);
                        for (int i = 4; i < existing.Length; i++)
                        {
                            lines.Add(existing[i]);
                        }
                    }
                    string tempSecrets = secretsPath + ".tmp";
                    File.WriteAllLines(tempSecrets, lines);
                    File.Move(tempSecrets, secretsPath, overwrite: true);
                }
                return;
            }

            UserProfileData profile = new UserProfileData
            {
                ChatId = ChatId,
                TelegramChatId = Channels.TelegramChatId,
                Name = Name,
                Postcode = Postcode,
                PickupKm = PickupKm,
                OnboardingComplete = OnboardingComplete,
                JoinedAt = joinedAt
            };
            string tempPath = profilePath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(profile, JsonOptions));
            File.Move(tempPath, profilePath, overwrite: true);
        }
    }

    private static bool LooksLikeTelegramChatId(string? id)
    {
        return !string.IsNullOrWhiteSpace(id) && id.All(c => char.IsAsciiDigit(c) || c == '-');
    }

    public void LoadChannelsConfig()
    {
        lock (channelsLock)
        {
            UserChannelsConfig loaded = new UserChannelsConfig
            {
                TelegramChatId = LooksLikeTelegramChatId(ChatId) ? ChatId : "",
                TelegramEnabled = LooksLikeTelegramChatId(ChatId),
                DiscordWebhookUrl = "",
                DiscordEnabled = true,
                DiscordPingMention = "@here"
            };

            if (File.Exists(channelsPath))
            {
                try
                {
                    UserChannelsConfig? fromDisk = JsonSerializer.Deserialize<UserChannelsConfig>(File.ReadAllText(channelsPath));
                    if (fromDisk != null)
                    {
                        loaded = fromDisk;
                        if (string.IsNullOrWhiteSpace(loaded.TelegramChatId) && LooksLikeTelegramChatId(ChatId))
                        {
                            loaded.TelegramChatId = ChatId;
                        }
                        if (!LooksLikeTelegramChatId(loaded.TelegramChatId))
                        {
                            loaded.TelegramEnabled = false;
                        }
                        loaded.DiscordPingMention = DiscordWebhookNotifier.NormalizePingMention(loaded.DiscordPingMention);
                    }
                }
                catch (Exception ex)
                {
                    BotLog.Write($"Couldn't read channels.json for {Name} ({ex.Message}), using defaults.");
                }
            }

            // Environment fallback for owner so webhook secrets can be provided via env vars without committing to repo
            if (IsOwner && string.IsNullOrWhiteSpace(loaded.DiscordWebhookUrl))
            {
                string envHook = (Environment.GetEnvironmentVariable("DISCORD_WEBHOOK_URL") ?? "").Trim();
                if (DiscordWebhookNotifier.IsValidWebhookUrl(envHook))
                {
                    loaded.DiscordWebhookUrl = envHook;
                    string? envPing = Environment.GetEnvironmentVariable("DISCORD_PING_MENTION");
                    if (envPing != null)
                    {
                        loaded.DiscordPingMention = DiscordWebhookNotifier.NormalizePingMention(envPing);
                    }
                }
            }

            Channels = loaded;
            RebuildNotifierUnlocked();
        }
    }

    public void SaveChannelsConfig()
    {
        lock (channelsLock)
        {
            string tmp = channelsPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Channels, JsonOptions));
            File.Move(tmp, channelsPath, overwrite: true);
        }
    }

    public bool ConfigureChannels(
        out string error,
        bool? telegramEnabled = null,
        string? discordWebhookUrl = null,
        bool? discordEnabled = null,
        string? discordPingMention = null)
    {
        error = "";
        lock (channelsLock)
        {
            string nextWebhook = discordWebhookUrl != null ? discordWebhookUrl.Trim() : Channels.DiscordWebhookUrl;
            if (nextWebhook != "" && !DiscordWebhookNotifier.IsValidWebhookUrl(nextWebhook))
            {
                error = "Invalid Discord webhook URL. Use a https://discord.com/api/webhooks/... URL.";
                return false;
            }

            bool nextDiscordEnabled = discordEnabled ?? Channels.DiscordEnabled;
            bool nextTelegramEnabled = telegramEnabled ?? Channels.TelegramEnabled;
            if (nextTelegramEnabled && !LooksLikeTelegramChatId(Channels.TelegramChatId))
            {
                error = "This user has no Telegram chat ID configured.";
                return false;
            }

            bool hasNextTelegram = nextTelegramEnabled && LooksLikeTelegramChatId(Channels.TelegramChatId);
            bool hasNextDiscord = (nextDiscordEnabled && DiscordWebhookNotifier.IsValidWebhookUrl(nextWebhook)) ||
                                  (discordBotNotifier != null && !string.IsNullOrWhiteSpace(discordBotNotifier.ChannelId));
            if (!hasNextTelegram && !hasNextDiscord)
            {
                error = "At least one alert channel (Telegram or a valid Discord webhook) must remain enabled.";
                return false;
            }

            Channels.TelegramEnabled = nextTelegramEnabled;
            Channels.DiscordWebhookUrl = nextWebhook;
            Channels.DiscordEnabled = nextDiscordEnabled;
            if (discordPingMention != null)
            {
                Channels.DiscordPingMention = DiscordWebhookNotifier.NormalizePingMention(discordPingMention);
            }

            RebuildNotifierUnlocked();
            string tmp = channelsPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Channels, JsonOptions));
            File.Move(tmp, channelsPath, overwrite: true);
            return true;
        }
    }

    public void AttachDiscordBot(DiscordBotNotifier botNotifier, string channelLabel = "")
    {
        lock (channelsLock)
        {
            discordBotNotifier = botNotifier;
            if (!string.IsNullOrWhiteSpace(channelLabel))
            {
                discordBotChannelLabel = channelLabel.Trim().TrimStart('#');
            }
            RebuildNotifierUnlocked();
        }
    }

    public string FormatActiveChannels()
    {
        lock (channelsLock)
        {
            List<string> active = new List<string>();
            if (Channels.HasTelegram) active.Add("Telegram");
            if (discordBotNotifier != null && !string.IsNullOrWhiteSpace(discordBotNotifier.ChannelId))
            {
                active.Add(discordBotChannelLabel != ""
                    ? $"Discord Bot (#{discordBotChannelLabel})"
                    : "Discord Bot");
            }
            if (Channels.HasDiscord) active.Add("Discord Webhook");
            return active.Count > 0 ? string.Join(" + ", active) : "None";
        }
    }

    private void RebuildNotifierUnlocked()
    {
        List<IAlertNotifier> active = new List<IAlertNotifier>();
        if (Channels.HasTelegram)
        {
            active.Add(Telegram);
        }

        if (discordBotNotifier != null && !string.IsNullOrWhiteSpace(discordBotNotifier.ChannelId))
        {
            active.Add(discordBotNotifier);
        }

        if (Channels.HasDiscord)
        {
            discordNotifier = new DiscordWebhookNotifier(
                discordHttpClient,
                Channels.DiscordWebhookUrl,
                Channels.DiscordPingMention);
            active.Add(discordNotifier);
        }
        else
        {
            discordNotifier = null;
        }

        notifier = new CompositeAlertNotifier(active);
    }

    // Sends a formatted HTML notification to Telegram (with optional buttons), Discord Bot (with converted buttons),
    // and/or Discord webhook (converted to Markdown).
    public async Task SendNotificationHtmlAsync(string htmlText, string telegramReplyMarkup = "", bool silent = false)
    {
        bool sentAny = false;
        Exception? lastErr = null;

        if (Channels.HasTelegram)
        {
            try
            {
                await Telegram.SendText(htmlText, telegramReplyMarkup, parseMode: "HTML", silent: silent);
                sentAny = true;
            }
            catch (Exception ex)
            {
                lastErr = ex;
                BotLog.Write($"Telegram notification failed ({Name}): {ex.Message}");
            }
        }

        DiscordBotNotifier? bot = DiscordBotNotifier;
        if (bot != null && !string.IsNullOrWhiteSpace(bot.ChannelId))
        {
            try
            {
                await bot.SendHtmlWithButtonsAsync(htmlText, telegramReplyMarkup, silent: silent);
                sentAny = true;
            }
            catch (Exception ex)
            {
                lastErr = ex;
                BotLog.Write($"Discord bot notification failed ({Name}): {ex.Message}");
            }
        }

        DiscordWebhookNotifier? discord = DiscordNotifier;
        if (discord != null)
        {
            try
            {
                await discord.SendPlainTextAsync(htmlText, silent: silent);
                sentAny = true;
            }
            catch (Exception ex)
            {
                lastErr = ex;
                BotLog.Write($"Discord notification failed ({Name}): {ex.Message}");
            }
        }

        if (!sentAny && lastErr != null)
        {
            throw lastErr;
        }
    }

    // Automatically updates remaining budget when purchases, parts, or sales are logged in FlipTracker
    public void AdjustBudget(double deltaEuros)
    {
        if (!double.IsFinite(deltaEuros))
        {
            return;
        }

        lock (budgetLock)
        {
            if (!Settings.IsBudgetActive)
            {
                return;
            }

            Settings.BudgetEnabled = true;
            Settings.BudgetEuros = Math.Max(0, Math.Round(Settings.BudgetEuros + deltaEuros, 2));
            Settings.Save();
        }
    }

    public bool HasSeen(string itemId)
    {
        lock (seenLock)
        {
            return SeenIds.Contains(itemId);
        }
    }

    public bool MarkSeen(string itemId)
    {
        lock (seenLock)
        {
            if (SeenIds.Contains(itemId))
            {
                return false;
            }

            SeenIds.Add(itemId);
            try
            {
                File.AppendAllText(seenPath, itemId + "\n");
            }
            catch (Exception ex)
            {
                BotLog.Write($"Couldn't persist seen ID '{itemId}': {ex.Message}");
            }
            return true;
        }
    }

    public bool HasWatermark(string search)
    {
        lock (watermarkLock)
        {
            return NewestIdPerSearch.ContainsKey(search);
        }
    }

    public long GetWatermark(string search)
    {
        lock (watermarkLock)
        {
            return NewestIdPerSearch.GetValueOrDefault(search, 0);
        }
    }

    public void SetWatermark(string search, long id)
    {
        if (id <= 0)
        {
            return;
        }

        lock (watermarkLock)
        {
            NewestIdPerSearch[search] = id;
        }
    }

    public void RemoveWatermark(string search)
    {
        lock (watermarkLock)
        {
            NewestIdPerSearch.Remove(search);
        }
    }

    public Dictionary<string, long> SnapshotWatermarks()
    {
        lock (watermarkLock)
        {
            return new Dictionary<string, long>(NewestIdPerSearch, StringComparer.OrdinalIgnoreCase);
        }
    }

    public SentListingRef? GetRecentById(string itemId)
    {
        lock (recentLock)
        {
            return RecentById.GetValueOrDefault(itemId);
        }
    }

    public bool TryGetRecentByMessageId(long messageId, out SentListingRef? info)
    {
        lock (recentLock)
        {
            return RecentByMessageId.TryGetValue(messageId, out info);
        }
    }

    public void RememberSentMessage(Listing ad, long messageId)
    {
        if (ad.Id == "")
        {
            return;
        }

        SentListingRef info = new SentListingRef
        {
            Id = ad.Id,
            MessageId = messageId,
            Source = ad.Source,
            Title = ad.Title,
            Link = ad.Link.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? ad.Link
                : "https://www.marktplaats.nl" + ad.Link,
            Price = ad.Price,
            PriceType = ad.PriceType,
            HighestBid = ad.HighestBid,
            BidCount = ad.BidCount,
            SellerName = ad.SellerName,
            MatchedSearch = ad.MatchedSearch,
            MatchedSearchKey = ad.MatchedSearchKey,
            CategoryId = ad.CategoryId,
            CanShip = ad.CanShip,
            HintQuestion = ad.HintQuestion,
            AiOpener = ad.AiOpener,
            TypicalPrice = ad.TypicalPrice
        };

        lock (recentLock)
        {
            if (!RecentById.ContainsKey(ad.Id))
            {
                recentIdOrder.Enqueue(ad.Id);
            }
            RecentById[ad.Id] = info;
            while (recentIdOrder.Count > 500)
            {
                string oldest = recentIdOrder.Dequeue();
                RecentById.Remove(oldest);
            }

            if (messageId > 0)
            {
                if (!RecentByMessageId.ContainsKey(messageId))
                {
                    recentMessageOrder.Enqueue(messageId);
                }
                RecentByMessageId[messageId] = info;
                while (recentMessageOrder.Count > 500)
                {
                    long oldestMsg = recentMessageOrder.Dequeue();
                    RecentByMessageId.Remove(oldestMsg);
                }
            }

            SaveRecentSentUnlocked();
        }
    }

    // Registers an additional channel's message ID (e.g. Discord snowflake) pointing to the same sent listing
    // so replying to an alert in either Telegram or Discord resolves the exact same listing.
    public void RememberMessageAlias(Listing ad, long extraMessageId)
    {
        if (extraMessageId <= 0 || string.IsNullOrWhiteSpace(ad.Id))
        {
            return;
        }

        lock (recentLock)
        {
            if (RecentById.TryGetValue(ad.Id, out SentListingRef? existing))
            {
                if (!RecentByMessageId.ContainsKey(extraMessageId))
                {
                    recentMessageOrder.Enqueue(extraMessageId);
                }
                RecentByMessageId[extraMessageId] = existing;
                while (recentMessageOrder.Count > 500)
                {
                    long oldestMsg = recentMessageOrder.Dequeue();
                    RecentByMessageId.Remove(oldestMsg);
                }
            }
        }
    }

    private void LoadRecentSent()
    {
        lock (recentLock)
        {
            if (!File.Exists(recentSentPath))
            {
                return;
            }

            try
            {
                List<SentListingRef>? loaded = JsonSerializer.Deserialize<List<SentListingRef>>(File.ReadAllText(recentSentPath));
                if (loaded == null)
                {
                    return;
                }

                foreach (SentListingRef item in loaded.TakeLast(500))
                {
                    if (!string.IsNullOrWhiteSpace(item.Id))
                    {
                        if (!RecentById.ContainsKey(item.Id))
                        {
                            recentIdOrder.Enqueue(item.Id);
                        }
                        RecentById[item.Id] = item;
                    }
                    if (item.MessageId > 0)
                    {
                        if (!RecentByMessageId.ContainsKey(item.MessageId))
                        {
                            recentMessageOrder.Enqueue(item.MessageId);
                        }
                        RecentByMessageId[item.MessageId] = item;
                    }
                }
            }
            catch
            {
            }
        }
    }

    private void SaveRecentSentUnlocked()
    {
        try
        {
            List<SentListingRef> list = recentIdOrder
                .Where(id => RecentById.ContainsKey(id))
                .Select(id => RecentById[id])
                .ToList();
            string tmp = recentSentPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list));
            File.Move(tmp, recentSentPath, overwrite: true);
        }
        catch
        {
        }
    }

    public byte[] CreateBackupZip()
    {
        History.Save();
        Stats.Save();

        using MemoryStream ms = new MemoryStream();
        using (ZipArchive zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (string fileName in BackupFileNames)
            {
                string fullPath = Path.Combine(DataDir, fileName);
                if (!File.Exists(fullPath))
                {
                    continue;
                }

                ZipArchiveEntry entry = zip.CreateEntry(fileName, CompressionLevel.Optimal);
                using Stream entryStream = entry.Open();
                using FileStream fs = File.OpenRead(fullPath);
                fs.CopyTo(entryStream);
            }
        }

        return ms.ToArray();
    }

    public bool RestoreFromBackupZip(byte[] zipBytes, out List<string> restoredFiles, out string error)
    {
        restoredFiles = new List<string>();
        error = "";

        HashSet<string> allowed = new HashSet<string>(BackupFileNames, StringComparer.OrdinalIgnoreCase);
        allowed.Remove("profile.json");

        try
        {
            using MemoryStream ms = new MemoryStream(zipBytes);
            using ZipArchive zip = new ZipArchive(ms, ZipArchiveMode.Read);

            const long maxEntryBytes = 25L * 1024 * 1024;
            const long maxTotalBytes = 50L * 1024 * 1024;
            long totalArchiveBytes = 0;
            Dictionary<string, byte[]> extracted = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                // Reject nested paths / directory traversal — backup files live at root of zip
                if (entry.FullName.Contains('/') || entry.FullName.Contains('\\'))
                {
                    continue;
                }

                string fileName = Path.GetFileName(entry.FullName);
                if (fileName == "" || !allowed.Contains(fileName))
                {
                    continue;
                }

                // Never allow secrets or arbitrary paths
                if (fileName.Equals("secrets.txt", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals("ai_key.txt", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals("channels.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (entry.Length > maxEntryBytes)
                {
                    error = $"File '{fileName}' in backup exceeds 25 MB limit.";
                    return false;
                }

                using Stream src = entry.Open();
                using MemoryStream entryBuf = new MemoryStream();
                byte[] chunk = new byte[8192];
                long total = 0;
                int read;
                while ((read = src.Read(chunk, 0, chunk.Length)) > 0)
                {
                    total += read;
                    totalArchiveBytes += read;
                    if (total > maxEntryBytes || totalArchiveBytes > maxTotalBytes)
                    {
                        error = $"Backup exceeds maximum allowed extracted size.";
                        return false;
                    }
                    entryBuf.Write(chunk, 0, read);
                }

                extracted[fileName] = entryBuf.ToArray();
            }

            if (extracted.Count == 0)
            {
                error = "No recognized Marktplaats Notifier files were found inside that .zip.";
                return false;
            }

            if (extracted.TryGetValue("searches.txt", out byte[]? searchesBytes))
            {
                string searchesText = System.Text.Encoding.UTF8.GetString(searchesBytes).TrimStart('\uFEFF');
                string validationErr = SearchList.ValidateContent(searchesText);
                if (validationErr != "")
                {
                    error = "Backup searches.txt has an error (nothing was overwritten): " + validationErr;
                    return false;
                }
                extracted["searches.txt"] = System.Text.Encoding.UTF8.GetBytes(searchesText);
            }

            // Validate JSON files before overwriting anything on disk
            foreach (var kv in extracted)
            {
                if (kv.Key.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        using JsonDocument _ = JsonDocument.Parse(kv.Value);
                    }
                    catch (JsonException jex)
                    {
                        error = $"Backup '{kv.Key}' is invalid JSON (nothing was overwritten): {jex.Message}";
                        return false;
                    }
                }
            }

            List<string> oldKeys = SearchList.GetKeysSnapshot();
            foreach (var kv in extracted)
            {
                string targetPath = Path.Combine(DataDir, kv.Key);
                string tempPath = targetPath + $".{Guid.NewGuid():N}.restore.tmp";
                File.WriteAllBytes(tempPath, kv.Value);
                File.Move(tempPath, targetPath, overwrite: true);
                restoredFiles.Add(kv.Key);
            }

            string searchErr = SearchList.Load();
            if (searchErr != "")
            {
                error = "Restored files, but searches.txt had an error: " + searchErr;
                return false;
            }

            HashSet<string> newKeys = new HashSet<string>(SearchList.GetKeysSnapshot(), StringComparer.OrdinalIgnoreCase);
            foreach (string oldKey in oldKeys)
            {
                if (!newKeys.Contains(oldKey))
                {
                    RemoveWatermark(oldKey);
                    Scheduler.Remove(oldKey);
                    Stats.Remove(oldKey);
                    AutoPrices.RemoveOverride(oldKey);
                }
            }

            Settings.ReloadFromDisk();
            PickupKm = Settings.PickupKm;
            if (extracted.ContainsKey("settings.json"))
            {
                SaveProfile();
            }
            Blocklist.Load();
            Watchlist.Load();
            FlipTracker.Load();
            Inventory.Load();
            Inventory.ImportLegacyFlipsOnce(FlipTracker.AllItems);
            Stats.Load();
            History.Load();
            AutoPrices.Load();
            if (IsOwner)
            {
                Filters.LoadCustomAliases(DataDir);
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"Couldn't read that .zip file: {ex.Message}";
            return false;
        }
    }

    // Shared single-source-of-truth flip + inventory + budget + attribution operations (#40)
    // so Telegram commands, inline buttons, reply shortcuts, and Web Dashboard never drift out of sync.
    public (FlipItem Flip, InventoryItem InventoryItem) RecordFlipPurchase(
        string name,
        double buyPrice,
        string listingId = "",
        string ruleKey = "",
        string source = "Marktplaats")
    {
        FlipItem flip = FlipTracker.AddPurchase(name, buyPrice);
        InventoryItem inv = Inventory.RecordPurchase(
            name,
            buyPrice,
            listingId: listingId,
            ruleKey: ruleKey,
            source: source,
            flipId: flip.Id);
        if (!string.IsNullOrEmpty(listingId))
        {
            Attribution.LinkPurchaseAndProfit(
                EventLog.HashUser(ChatId),
                string.IsNullOrWhiteSpace(source) ? "Marktplaats" : source,
                listingId,
                inv.Id,
                realisedProfitEuros: 0,
                isRealisedSale: false);
            Attribution.SaveIfNeeded();
        }
        AdjustBudget(-flip.BuyPrice);
        return (flip, inv);
    }

    public FlipItem? RecordFlipParts(string queryOrFlipId, double partsCost)
    {
        FlipItem? item = FlipTracker.AddParts(queryOrFlipId, partsCost);
        if (item == null)
        {
            return null;
        }
        if (Inventory.AddExpensesByFlipId(item.Id, parts: partsCost) == null)
        {
            Inventory.RestoreFromFlip(item);
        }
        AdjustBudget(-partsCost);
        return item;
    }

    public FlipItem? RecordFlipSold(string queryOrFlipId, double sellPrice)
    {
        FlipItem? item = FlipTracker.MarkSold(queryOrFlipId, sellPrice, out double? prevSellPrice);
        if (item == null)
        {
            return null;
        }
        InventoryItem? soldInv = Inventory.MarkSoldByFlipId(item.Id, sellPrice) ?? Inventory.RestoreFromFlip(item);
        if (soldInv != null && !string.IsNullOrEmpty(soldInv.ListingId))
        {
            Attribution.LinkPurchaseAndProfit(
                EventLog.HashUser(ChatId),
                soldInv.Source,
                soldInv.ListingId,
                soldInv.Id,
                soldInv.RealisedProfit,
                isRealisedSale: true);
            Attribution.SaveIfNeeded();
        }
        AdjustBudget(sellPrice - (prevSellPrice ?? 0));
        return item;
    }

    public FlipItem? DeleteFlip(int flipId)
    {
        FlipItem? deleted = FlipTracker.Delete(flipId);
        if (deleted == null)
        {
            return null;
        }
        Inventory.DeleteByFlipId(deleted.Id);
        double refundDelta = deleted.TotalCost - (deleted.SellPrice ?? 0);
        if (Math.Abs(refundDelta) > 0.001)
        {
            AdjustBudget(refundDelta);
        }
        return deleted;
    }

    public void RestoreFlip(FlipItem flip)
    {
        FlipTracker.Restore(flip);
        Inventory.RestoreFromFlip(flip);
        double reapplyDelta = (flip.SellPrice ?? 0) - flip.TotalCost;
        if (Math.Abs(reapplyDelta) > 0.001)
        {
            AdjustBudget(reapplyDelta);
        }
    }

    public void SaveAllState()
    {
        try
        {
            History.Save();
            Stats.Save();
            SoldTracker.Save();
            TuneUp.Save();
        }
        catch
        {
        }
    }
}
