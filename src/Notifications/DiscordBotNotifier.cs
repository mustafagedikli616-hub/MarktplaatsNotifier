using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MarktplaatsNotifier;

public sealed class DiscordBotConfig
{
    public const string DefaultGuildName = "nexora bots";
    public const string DefaultChannelName = "marktplaats-mustafa";

    public string BotToken { get; set; } = "";
    public string GuildName { get; set; } = DefaultGuildName;
    public string ChannelName { get; set; } = DefaultChannelName;
    public string ChannelId { get; set; } = "";
    public string PingMention { get; set; } = "@here";
    public HashSet<string> AllowedUserIds { get; set; } = new HashSet<string>(StringComparer.Ordinal);

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BotToken);

    public static DiscordBotConfig Load(string secretsPath)
    {
        DiscordBotConfig cfg = new DiscordBotConfig();

        if (!string.IsNullOrWhiteSpace(secretsPath) && File.Exists(secretsPath))
        {
            try
            {
                foreach (string rawLine in File.ReadAllLines(secretsPath))
                {
                    string line = rawLine.Trim();
                    int eq = line.IndexOf('=');
                    if (eq <= 0 || line.StartsWith('#'))
                    {
                        continue;
                    }

                    string key = line.Substring(0, eq).Trim().ToUpperInvariant();
                    string val = line.Substring(eq + 1).Trim();
                    ApplyKeyValue(cfg, key, val);
                }
            }
            catch (Exception ex)
            {
                BotLog.Write($"Couldn't read Discord bot config from secrets.txt: {ex.Message}");
            }
        }

        // Environment variables override secrets.txt so secrets never need to touch disk or repo
        ApplyEnv(cfg, "DISCORD_BOT_TOKEN");
        ApplyEnv(cfg, "DISCORD_GUILD_NAME");
        ApplyEnv(cfg, "DISCORD_CHANNEL_NAME");
        ApplyEnv(cfg, "DISCORD_CHANNEL_ID");
        ApplyEnv(cfg, "DISCORD_PING_MENTION");
        ApplyEnv(cfg, "DISCORD_ALLOWED_USER_IDS");

        cfg.ChannelName = cfg.ChannelName.Trim().TrimStart('#');
        if (string.IsNullOrWhiteSpace(cfg.GuildName)) cfg.GuildName = DefaultGuildName;
        if (string.IsNullOrWhiteSpace(cfg.ChannelName)) cfg.ChannelName = DefaultChannelName;
        cfg.PingMention = DiscordWebhookNotifier.NormalizePingMention(cfg.PingMention);
        return cfg;
    }

    private static void ApplyEnv(DiscordBotConfig cfg, string key)
    {
        string? val = Environment.GetEnvironmentVariable(key);
        if (val != null)
        {
            ApplyKeyValue(cfg, key, val.Trim());
        }
    }

    private static void ApplyKeyValue(DiscordBotConfig cfg, string key, string val)
    {
        if (val == "" && key != "DISCORD_PING_MENTION")
        {
            return;
        }

        switch (key)
        {
            case "DISCORD_BOT_TOKEN":
                cfg.BotToken = val;
                break;
            case "DISCORD_GUILD_NAME":
                cfg.GuildName = val;
                break;
            case "DISCORD_CHANNEL_NAME":
                cfg.ChannelName = val.TrimStart('#');
                break;
            case "DISCORD_CHANNEL_ID":
                if (val.All(char.IsAsciiDigit)) cfg.ChannelId = val;
                break;
            case "DISCORD_PING_MENTION":
                cfg.PingMention = val;
                break;
            case "DISCORD_ALLOWED_USER_IDS":
                cfg.AllowedUserIds.Clear();
                foreach (string id in val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (id.All(char.IsAsciiDigit))
                    {
                        cfg.AllowedUserIds.Add(id);
                    }
                }
                break;
        }
    }
}

public sealed class DiscordInteractionContext
{
    public string InteractionId { get; }
    public string InteractionToken { get; }
    public string ApplicationId { get; }
    public bool IsSlashCommand { get; }
    private int originalFulfilled;

    public DiscordInteractionContext(string interactionId, string interactionToken, string applicationId, bool isSlashCommand)
    {
        InteractionId = interactionId;
        InteractionToken = interactionToken;
        ApplicationId = applicationId;
        IsSlashCommand = isSlashCommand;
    }

    public bool TryClaimOriginalResponse() => Interlocked.CompareExchange(ref originalFulfilled, 1, 0) == 0;
    public bool WasOriginalFulfilled => Volatile.Read(ref originalFulfilled) == 1;
}

// Converts Telegram inline_keyboard JSON into valid Discord ActionRow Button Components
// (max 5 rows x 5 buttons = 25 buttons, auto-packing tall menus so no buttons are lost).
public static class DiscordComponentConverter
{
    public const int MaxActionRows = 5;
    public const int MaxButtonsPerRow = 5;
    public const int MaxLabelLength = 80;
    public const int MaxCustomIdLength = 100;

    public static List<Dictionary<string, object>> ConvertTelegramMarkup(string? replyMarkupJson)
    {
        List<Dictionary<string, object>> actionRows = new List<Dictionary<string, object>>();
        if (string.IsNullOrWhiteSpace(replyMarkupJson))
        {
            return actionRows;
        }

        List<List<Dictionary<string, object>>> parsedRows = new List<List<Dictionary<string, object>>>();
        HashSet<string> usedCustomIds = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            using JsonDocument doc = JsonDocument.Parse(replyMarkupJson);
            if (!doc.RootElement.TryGetProperty("inline_keyboard", out JsonElement kb) ||
                kb.ValueKind != JsonValueKind.Array)
            {
                return actionRows;
            }

            foreach (JsonElement rowEl in kb.EnumerateArray())
            {
                if (rowEl.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                List<Dictionary<string, object>> rowButtons = new List<Dictionary<string, object>>();
                foreach (JsonElement btnEl in rowEl.EnumerateArray())
                {
                    if (btnEl.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    string rawText = btnEl.TryGetProperty("text", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String
                        ? (tEl.GetString() ?? "").Trim()
                        : "";
                    string label = Truncate(rawText == "" ? "Button" : rawText, MaxLabelLength);

                    string url = btnEl.TryGetProperty("url", out JsonElement uEl) && uEl.ValueKind == JsonValueKind.String
                        ? (uEl.GetString() ?? "").Trim()
                        : "";
                    string cbData = btnEl.TryGetProperty("callback_data", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String
                        ? (cEl.GetString() ?? "").Trim()
                        : "";

                    if (!string.IsNullOrWhiteSpace(url) && IsHttpUrl(url))
                    {
                        rowButtons.Add(new Dictionary<string, object>
                        {
                            ["type"] = 2,
                            ["style"] = 5, // Link button
                            ["label"] = label,
                            ["url"] = url
                        });
                    }
                    else if (!string.IsNullOrWhiteSpace(cbData))
                    {
                        string customId = MakeUniqueCustomId(cbData, usedCustomIds);
                        rowButtons.Add(new Dictionary<string, object>
                        {
                            ["type"] = 2,
                            ["style"] = ChooseButtonStyle(label, customId),
                            ["label"] = label,
                            ["custom_id"] = customId
                        });
                    }
                }

                if (rowButtons.Count > 0)
                {
                    parsedRows.Add(rowButtons);
                }
            }
        }
        catch
        {
            return actionRows;
        }

        if (parsedRows.Count == 0)
        {
            return actionRows;
        }

        // Preserve exact row layout when <= 5 rows (each <= 5 buttons); otherwise auto-pack into 5x5 so tall menus
        // like /settings (11 rows, 18 buttons) and /list (10 rows) keep every button up to Discord's 25-button cap.
        bool fitsNaturally = parsedRows.Count <= MaxActionRows && parsedRows.All(r => r.Count <= MaxButtonsPerRow);
        if (fitsNaturally)
        {
            foreach (var row in parsedRows)
            {
                actionRows.Add(new Dictionary<string, object>
                {
                    ["type"] = 1,
                    ["components"] = row
                });
            }
            return actionRows;
        }

        List<Dictionary<string, object>> packedRow = new List<Dictionary<string, object>>();
        foreach (var row in parsedRows)
        {
            // Keep short rows together if packing won't overflow 5 rows; otherwise pack greedily 5 per row
            foreach (var btn in row)
            {
                if (actionRows.Count >= MaxActionRows)
                {
                    break;
                }

                packedRow.Add(btn);
                if (packedRow.Count >= MaxButtonsPerRow)
                {
                    actionRows.Add(new Dictionary<string, object>
                    {
                        ["type"] = 1,
                        ["components"] = packedRow
                    });
                    packedRow = new List<Dictionary<string, object>>();
                }
            }
            if (actionRows.Count >= MaxActionRows)
            {
                break;
            }
        }

        if (packedRow.Count > 0 && actionRows.Count < MaxActionRows)
        {
            actionRows.Add(new Dictionary<string, object>
            {
                ["type"] = 1,
                ["components"] = packedRow
            });
        }

        return actionRows;
    }

    private static int ChooseButtonStyle(string label, string customId)
    {
        if (label.StartsWith("✅", StringComparison.Ordinal) ||
            label.StartsWith("👍", StringComparison.Ordinal) ||
            label.StartsWith("➕", StringComparison.Ordinal) ||
            customId.StartsWith("fb:good:", StringComparison.OrdinalIgnoreCase) ||
            customId.StartsWith("tu:ok:", StringComparison.OrdinalIgnoreCase))
        {
            return 3; // Success (green)
        }

        if (label.StartsWith("❌", StringComparison.Ordinal) ||
            label.StartsWith("🗑️", StringComparison.Ordinal) ||
            label.StartsWith("👎", StringComparison.Ordinal) ||
            customId.StartsWith("fb:bad:", StringComparison.OrdinalIgnoreCase) ||
            customId.StartsWith("tu:no:", StringComparison.OrdinalIgnoreCase) ||
            customId.Contains(":del:", StringComparison.OrdinalIgnoreCase))
        {
            return 4; // Danger (red)
        }

        if (label.StartsWith("👀", StringComparison.Ordinal) ||
            label.StartsWith("💬", StringComparison.Ordinal) ||
            label.StartsWith("🏠", StringComparison.Ordinal) ||
            label.StartsWith("⚡", StringComparison.Ordinal))
        {
            return 1; // Primary (blurple)
        }

        return 2; // Secondary (gray)
    }

    private static string MakeUniqueCustomId(string raw, HashSet<string> used)
    {
        string baseId = raw.Length <= MaxCustomIdLength ? raw : raw.Substring(0, MaxCustomIdLength);
        if (used.Add(baseId))
        {
            return baseId;
        }

        int n = 2;
        while (true)
        {
            string suffix = $"#{n++}";
            string candidate = (baseId.Length + suffix.Length <= MaxCustomIdLength
                ? baseId
                : baseId.Substring(0, MaxCustomIdLength - suffix.Length)) + suffix;
            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static bool IsHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? u) &&
        (u.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
         u.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase));

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : (max > 1 ? s.Substring(0, max - 1) + "…" : s.Substring(0, max));
}

// Full interactive Discord Bot REST v10 notifier + CommandHandler UI transport.
// Runs in the same process alongside Telegram so there is zero duplicate Marktplaats polling.
public sealed class DiscordBotNotifier : IAlertNotifier, ICommandTransport
{
    public const string ApiBaseUrl = "https://discord.com/api/v10";
    public const string BotUserAgent = "DiscordBot (https://github.com/marktplaats-notifier, 1.0)";
    public const int MaxRequestsPerWindow = 5;
    public static readonly TimeSpan RateLimitWindow = TimeSpan.FromSeconds(5);

    private readonly HttpClient http;
    private readonly string botToken;
    private readonly string pingMention;
    private readonly Func<DateTime> utcNow;
    private readonly Func<TimeSpan, Task> delayAsync;
    private readonly SemaphoreSlim rateGate = new SemaphoreSlim(1, 1);
    private readonly Queue<DateTime> recentRequestsUtc = new Queue<DateTime>();
    private readonly ConcurrentDictionary<string, DiscordInteractionContext> pendingCallbacks =
        new ConcurrentDictionary<string, DiscordInteractionContext>(StringComparer.Ordinal);
    private readonly AsyncLocal<DiscordInteractionContext?> activeSlashContext = new AsyncLocal<DiscordInteractionContext?>();

    private string channelId;
    private string applicationId;

    public string ChannelName => "discord-bot";
    public string ChannelId => Volatile.Read(ref channelId);
    public string ApplicationId => Volatile.Read(ref applicationId);

    public DiscordBotNotifier(
        HttpClient http,
        string botToken,
        string channelId,
        string applicationId = "",
        string pingMention = "@here",
        Func<DateTime>? utcNowProvider = null,
        Func<TimeSpan, Task>? delayProvider = null)
    {
        if (string.IsNullOrWhiteSpace(botToken))
        {
            throw new ArgumentException("Discord bot token is required.", nameof(botToken));
        }

        this.http = http;
        this.botToken = botToken.Trim();
        this.channelId = (channelId ?? "").Trim();
        this.applicationId = (applicationId ?? "").Trim();
        this.pingMention = DiscordWebhookNotifier.NormalizePingMention(pingMention);
        utcNow = utcNowProvider ?? (() => DateTime.UtcNow);
        delayAsync = delayProvider ?? (ts => Task.Delay(ts));
    }

    public void UpdateTarget(string newChannelId, string newApplicationId = "")
    {
        if (!string.IsNullOrWhiteSpace(newChannelId))
        {
            Volatile.Write(ref channelId, newChannelId.Trim());
        }
        if (!string.IsNullOrWhiteSpace(newApplicationId))
        {
            Volatile.Write(ref applicationId, newApplicationId.Trim());
        }
    }

    public void RegisterCallbackInteraction(string callbackKey, DiscordInteractionContext ctx)
    {
        pendingCallbacks[callbackKey] = ctx;
    }

    public void UnregisterCallbackInteraction(string callbackKey)
    {
        pendingCallbacks.TryRemove(callbackKey, out _);
    }

    public async Task RunWithSlashContextAsync(DiscordInteractionContext ctx, Func<Task> action)
    {
        DiscordInteractionContext? prev = activeSlashContext.Value;
        activeSlashContext.Value = ctx;
        try
        {
            await action();
            if (!ctx.WasOriginalFulfilled && ctx.TryClaimOriginalResponse() && !string.IsNullOrWhiteSpace(ctx.ApplicationId))
            {
                string doneJson = JsonSerializer.Serialize(new { content = "✅ Done." });
                await SendBotJsonAsync(HttpMethod.Patch,
                    $"{ApiBaseUrl}/webhooks/{ctx.ApplicationId}/{ctx.InteractionToken}/messages/@original",
                    doneJson);
            }
        }
        finally
        {
            activeSlashContext.Value = prev;
        }
    }

    public async Task AcknowledgeInteractionAsync(string interactionId, string interactionToken, int callbackType)
    {
        string body = JsonSerializer.Serialize(new { type = callbackType });
        await SendBotJsonAsync(HttpMethod.Post,
            $"{ApiBaseUrl}/interactions/{interactionId}/{interactionToken}/callback",
            body,
            includeAuthHeader: false);
    }

    public async Task ReplyEphemeralInteractionAsync(string interactionId, string interactionToken, string content)
    {
        string body = JsonSerializer.Serialize(new
        {
            type = 4, // CHANNEL_MESSAGE_WITH_SOURCE
            data = new
            {
                content = Truncate(content, DiscordWebhookNotifier.MaxPlainContentLength),
                flags = 64, // Ephemeral (visible only to caller)
                allowed_mentions = new { parse = Array.Empty<string>() }
            }
        });
        await SendBotJsonAsync(HttpMethod.Post,
            $"{ApiBaseUrl}/interactions/{interactionId}/{interactionToken}/callback",
            body,
            includeAuthHeader: false);
    }

    public async Task RegisterGuildCommandsAsync(string appId, string guildId, IEnumerable<object> commands)
    {
        if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(guildId))
        {
            return;
        }

        string json = JsonSerializer.Serialize(commands);
        await SendBotJsonAsync(HttpMethod.Put,
            $"{ApiBaseUrl}/applications/{appId}/guilds/{guildId}/commands",
            json);
    }

    public async Task<string> GetGatewayBotJsonAsync()
    {
        return await SendBotJsonAsync(HttpMethod.Get, $"{ApiBaseUrl}/gateway/bot", jsonBody: null);
    }

    public string BuildListingMessagePayloadJson(
        Listing ad,
        bool night,
        string alert,
        bool isWatched,
        bool dutch,
        bool aiPending = false,
        bool isEdit = false)
    {
        bool ping = !isEdit && DiscordWebhookNotifier.ShouldPing(ad, night, alert) && pingMention != "";
        string content = ping ? pingMention : "";
        object allowedMentions = BuildAllowedMentions(ping ? pingMention : "");

        string fullUrl = Telegram.FullListingUrl(ad);
        string title = Truncate(string.IsNullOrWhiteSpace(ad.Title) ? "Listing" : ad.Title, DiscordWebhookNotifier.MaxEmbedTitleLength);
        string description = DiscordWebhookNotifier.BuildListingEmbedDescription(ad, alert, dutch, aiPending);
        int color = DiscordWebhookNotifier.GetEmbedColor(ad, alert);

        Dictionary<string, object> embed = new Dictionary<string, object>
        {
            ["title"] = title,
            ["description"] = description,
            ["color"] = color
        };

        if (IsHttpUrl(fullUrl))
        {
            embed["url"] = fullUrl;
        }

        if (IsHttpUrl(ad.Photo))
        {
            embed["image"] = new Dictionary<string, object> { ["url"] = ad.Photo };
        }

        List<string> footerParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(ad.Source)) footerParts.Add(ad.Source);
        if (!string.IsNullOrWhiteSpace(ad.MatchedSearch)) footerParts.Add($"via: {ad.MatchedSearch}");
        if (!string.IsNullOrWhiteSpace(ad.CategoryName)) footerParts.Add($"{ad.CategoryName} ({ad.CategoryId})");
        if (footerParts.Count > 0)
        {
            embed["footer"] = new Dictionary<string, object>
            {
                ["text"] = Truncate(string.Join(" · ", footerParts), DiscordWebhookNotifier.MaxEmbedFooterLength)
            };
        }

        if (ad.PostedAtUtc != DateTime.MinValue)
        {
            embed["timestamp"] = ad.PostedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        }

        string tgButtonsJson = Telegram.ListingButtons(fullUrl, ad.Id, isWatched, dutch, ad.Source, ad.IsAuction);
        List<Dictionary<string, object>> components = DiscordComponentConverter.ConvertTelegramMarkup(tgButtonsJson);

        Dictionary<string, object> payload = new Dictionary<string, object>
        {
            ["content"] = content,
            ["allowed_mentions"] = allowedMentions,
            ["embeds"] = new[] { embed },
            ["components"] = components
        };

        return JsonSerializer.Serialize(payload);
    }

    public async Task<AlertSendResult> SendListingAlertAsync(
        Listing ad,
        bool night,
        string alert,
        bool isWatched = false,
        bool dutch = false,
        bool aiPending = false)
    {
        string targetChannel = ChannelId;
        if (string.IsNullOrWhiteSpace(targetChannel))
        {
            return AlertSendResult.Empty;
        }

        string json = BuildListingMessagePayloadJson(ad, night, alert, isWatched, dutch, aiPending, isEdit: false);
        string resp = await SendBotJsonAsync(HttpMethod.Post, $"{ApiBaseUrl}/channels/{targetChannel}/messages", json);
        string msgId = ExtractMessageId(resp);
        return new AlertSendResult(new[] { new SentAlertReceipt(ChannelName, msgId) });
    }

    public async Task EditListingAlertAsync(
        AlertSendResult receipt,
        Listing ad,
        string alert,
        bool isWatched = false,
        bool dutch = false)
    {
        string targetChannel = ChannelId;
        if (string.IsNullOrWhiteSpace(targetChannel))
        {
            return;
        }

        foreach (SentAlertReceipt r in receipt.Receipts)
        {
            if (r.Channel.Equals(ChannelName, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(r.MessageId))
            {
                string json = BuildListingMessagePayloadJson(ad, night: false, alert, isWatched, dutch, aiPending: false, isEdit: true);
                await SendBotJsonAsync(HttpMethod.Patch, $"{ApiBaseUrl}/channels/{targetChannel}/messages/{r.MessageId}", json);
            }
        }
    }

    public Task SendPlainTextAsync(string text, bool silent = false)
    {
        return SendText(text, replyMarkup: "", parseMode: "", silent: silent);
    }

    public Task SendHtmlWithButtonsAsync(string htmlText, string telegramReplyMarkup = "", bool silent = false)
    {
        return SendText(htmlText, replyMarkup: telegramReplyMarkup, parseMode: "HTML", silent: silent);
    }

    // --- ICommandTransport implementation ---

    public async Task SendText(string text, string replyMarkup = "", string parseMode = "", bool silent = false)
    {
        string targetChannel = ChannelId;
        DiscordInteractionContext? slashCtx = activeSlashContext.Value;
        if (string.IsNullOrWhiteSpace(targetChannel) && slashCtx == null)
        {
            return;
        }

        string markdown = parseMode.Equals("HTML", StringComparison.OrdinalIgnoreCase)
            ? DiscordWebhookNotifier.HtmlToDiscordMarkdown(text)
            : (text ?? "").Trim();
        if (markdown == "")
        {
            return;
        }

        List<Dictionary<string, object>> components = DiscordComponentConverter.ConvertTelegramMarkup(replyMarkup);
        bool useEmbed = components.Count > 0 || markdown.Length > 1900;
        int chunkLimit = useEmbed ? DiscordWebhookNotifier.MaxEmbedDescriptionLength : DiscordWebhookNotifier.MaxPlainContentLength;
        List<string> chunks = SplitText(markdown, chunkLimit);

        for (int i = 0; i < chunks.Count; i++)
        {
            bool isLast = i == chunks.Count - 1;
            Dictionary<string, object> payload = BuildTextOrEmbedPayload(
                chunks[i],
                useEmbed,
                isLast ? components : new List<Dictionary<string, object>>());
            string json = JsonSerializer.Serialize(payload);

            if (i == 0 && slashCtx != null && slashCtx.IsSlashCommand &&
                !string.IsNullOrWhiteSpace(slashCtx.ApplicationId) &&
                slashCtx.TryClaimOriginalResponse())
            {
                await SendBotJsonAsync(HttpMethod.Patch,
                    $"{ApiBaseUrl}/webhooks/{slashCtx.ApplicationId}/{slashCtx.InteractionToken}/messages/@original",
                    json);
            }
            else if (!string.IsNullOrWhiteSpace(targetChannel))
            {
                await SendBotJsonAsync(HttpMethod.Post, $"{ApiBaseUrl}/channels/{targetChannel}/messages", json);
            }
        }
    }

    public async Task EditMessage(long messageId, string text, string replyMarkup = "", string parseMode = "")
    {
        string targetChannel = ChannelId;
        if (string.IsNullOrWhiteSpace(targetChannel) || messageId <= 0)
        {
            return;
        }

        string markdown = parseMode.Equals("HTML", StringComparison.OrdinalIgnoreCase)
            ? DiscordWebhookNotifier.HtmlToDiscordMarkdown(text)
            : (text ?? "").Trim();
        List<Dictionary<string, object>> components = DiscordComponentConverter.ConvertTelegramMarkup(replyMarkup);
        bool useEmbed = components.Count > 0 || markdown.Length > 1900;
        string clipped = Truncate(markdown, useEmbed ? DiscordWebhookNotifier.MaxEmbedDescriptionLength : DiscordWebhookNotifier.MaxPlainContentLength);
        Dictionary<string, object> payload = BuildTextOrEmbedPayload(clipped, useEmbed, components);
        await SendBotJsonAsync(HttpMethod.Patch,
            $"{ApiBaseUrl}/channels/{targetChannel}/messages/{messageId.ToString(CultureInfo.InvariantCulture)}",
            JsonSerializer.Serialize(payload));
    }

    public async Task EditReplyMarkup(long messageId, string replyMarkup)
    {
        string targetChannel = ChannelId;
        if (string.IsNullOrWhiteSpace(targetChannel) || messageId <= 0)
        {
            return;
        }

        List<Dictionary<string, object>> components = DiscordComponentConverter.ConvertTelegramMarkup(replyMarkup);
        string json = JsonSerializer.Serialize(new { components });
        await SendBotJsonAsync(HttpMethod.Patch,
            $"{ApiBaseUrl}/channels/{targetChannel}/messages/{messageId.ToString(CultureInfo.InvariantCulture)}",
            json);
    }

    public async Task<bool> DeleteMessage(long messageId)
    {
        string targetChannel = ChannelId;
        if (string.IsNullOrWhiteSpace(targetChannel) || messageId <= 0)
        {
            return false;
        }

        try
        {
            await SendBotJsonAsync(HttpMethod.Delete,
                $"{ApiBaseUrl}/channels/{targetChannel}/messages/{messageId.ToString(CultureInfo.InvariantCulture)}",
                jsonBody: null);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task AnswerCallbackQuery(string callbackQueryId, string text = "")
    {
        if (string.IsNullOrWhiteSpace(callbackQueryId) || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (!pendingCallbacks.TryGetValue(callbackQueryId, out DiscordInteractionContext? ctx) ||
            string.IsNullOrWhiteSpace(ctx.ApplicationId))
        {
            return;
        }

        try
        {
            // Button interaction was already deferred with type=6 on receipt; deliver toast text as ephemeral follow-up
            string json = JsonSerializer.Serialize(new
            {
                content = Truncate(text, DiscordWebhookNotifier.MaxPlainContentLength),
                flags = 64,
                allowed_mentions = new { parse = Array.Empty<string>() }
            });
            await SendBotJsonAsync(HttpMethod.Post,
                $"{ApiBaseUrl}/webhooks/{ctx.ApplicationId}/{ctx.InteractionToken}",
                json,
                includeAuthHeader: false);
        }
        catch (Exception ex)
        {
            BotLog.Write($"Discord ephemeral toast failed: {ex.Message}");
        }
    }

    public async Task<long> SendListing(Listing ad, bool night, string alert, bool isWatched = false, bool dutch = false)
    {
        AlertSendResult res = await SendListingAlertAsync(ad, night, alert, isWatched, dutch, aiPending: false);
        foreach (SentAlertReceipt r in res.Receipts)
        {
            if (long.TryParse(r.MessageId, out long parsed) && parsed > 0)
            {
                return parsed;
            }
        }
        return 0;
    }

    public async Task SendDocument(byte[] fileBytes, string fileName, string caption = "")
    {
        string targetChannel = ChannelId;
        if (string.IsNullOrWhiteSpace(targetChannel))
        {
            return;
        }

        await rateGate.WaitAsync();
        try
        {
            await WaitForWindowSlotUnlockedAsync();
            using MultipartFormDataContent form = new MultipartFormDataContent();
            string payloadJson = JsonSerializer.Serialize(new
            {
                content = Truncate(DiscordWebhookNotifier.HtmlToDiscordMarkdown(caption), DiscordWebhookNotifier.MaxPlainContentLength),
                allowed_mentions = new { parse = Array.Empty<string>() }
            });
            form.Add(new StringContent(payloadJson, Encoding.UTF8, "application/json"), "payload_json");

            ByteArrayContent fileContent = new ByteArrayContent(fileBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(fileContent, "files[0]", fileName);

            using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, $"{ApiBaseUrl}/channels/{targetChannel}/messages")
            {
                Content = form
            };
            req.Headers.TryAddWithoutValidation("Authorization", $"Bot {botToken}");
            req.Headers.TryAddWithoutValidation("User-Agent", BotUserAgent);

            using HttpResponseMessage resp = await http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
            {
                string body = await resp.Content.ReadAsStringAsync();
                throw new HttpRequestException($"Discord SendDocument HTTP {(int)resp.StatusCode}: {Truncate(body, 200)}");
            }
        }
        finally
        {
            rateGate.Release();
        }
    }

    public async Task<byte[]?> DownloadFileAsync(string fileId)
    {
        if (!IsHttpUrl(fileId))
        {
            return null;
        }

        try
        {
            using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Get, fileId);
            req.Headers.TryAddWithoutValidation("User-Agent", BotUserAgent);
            using HttpResponseMessage resp = await http.SendAsync(req);
            return resp.IsSuccessStatusCode ? await resp.Content.ReadAsByteArrayAsync() : null;
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, object> BuildTextOrEmbedPayload(
        string text,
        bool useEmbed,
        List<Dictionary<string, object>> components)
    {
        Dictionary<string, object> payload = new Dictionary<string, object>
        {
            ["allowed_mentions"] = new Dictionary<string, object> { ["parse"] = Array.Empty<string>() }
        };

        if (useEmbed)
        {
            payload["content"] = "";
            payload["embeds"] = new[]
            {
                new Dictionary<string, object>
                {
                    ["description"] = text,
                    ["color"] = DiscordWebhookNotifier.ColorDefault
                }
            };
        }
        else
        {
            payload["content"] = text;
            payload["embeds"] = Array.Empty<object>();
        }

        if (components.Count > 0)
        {
            payload["components"] = components;
        }
        else
        {
            payload["components"] = Array.Empty<object>();
        }

        return payload;
    }

    private async Task<string> SendBotJsonAsync(HttpMethod method, string url, string? jsonBody, bool includeAuthHeader = true)
    {
        await rateGate.WaitAsync();
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                await WaitForWindowSlotUnlockedAsync();

                using HttpRequestMessage req = new HttpRequestMessage(method, url);
                if (includeAuthHeader)
                {
                    req.Headers.TryAddWithoutValidation("Authorization", $"Bot {botToken}");
                }
                req.Headers.TryAddWithoutValidation("User-Agent", BotUserAgent);
                if (jsonBody != null)
                {
                    req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                }

                using HttpResponseMessage resp = await http.SendAsync(req);
                string respBody = await resp.Content.ReadAsStringAsync();

                if ((int)resp.StatusCode == 429 && attempt == 0)
                {
                    TimeSpan wait = ParseRetryAfter(resp, respBody);
                    await delayAsync(wait);
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"Discord API {method} HTTP {(int)resp.StatusCode}: {Truncate(respBody, 220)}");
                }

                return respBody;
            }

            throw new HttpRequestException($"Discord API {method} rate-limited after retry.");
        }
        finally
        {
            rateGate.Release();
        }
    }

    private async Task WaitForWindowSlotUnlockedAsync()
    {
        while (true)
        {
            DateTime now = utcNow();
            while (recentRequestsUtc.Count > 0 && now - recentRequestsUtc.Peek() >= RateLimitWindow)
            {
                recentRequestsUtc.Dequeue();
            }

            if (recentRequestsUtc.Count < MaxRequestsPerWindow)
            {
                recentRequestsUtc.Enqueue(now);
                return;
            }

            TimeSpan wait = (recentRequestsUtc.Peek() + RateLimitWindow) - now + TimeSpan.FromMilliseconds(100);
            if (wait > TimeSpan.Zero)
            {
                await delayAsync(wait);
            }
            else
            {
                recentRequestsUtc.Dequeue();
            }
        }
    }

    private static TimeSpan ParseRetryAfter(HttpResponseMessage resp, string body)
    {
        if (resp.Headers.RetryAfter?.Delta is TimeSpan delta && delta > TimeSpan.Zero)
        {
            return delta > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : delta;
        }

        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("retry_after", out JsonElement ra) && ra.TryGetDouble(out double sec) && sec > 0)
                {
                    return TimeSpan.FromSeconds(Math.Clamp(sec, 0.25, 30.0));
                }
            }
            catch
            {
            }
        }

        return TimeSpan.FromSeconds(2);
    }

    private static string ExtractMessageId(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return "";
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("id", out JsonElement idEl))
            {
                return idEl.ValueKind == JsonValueKind.String ? (idEl.GetString() ?? "") : idEl.GetRawText();
            }
        }
        catch
        {
        }

        return "";
    }

    private static object BuildAllowedMentions(string activeMention)
    {
        if (string.IsNullOrWhiteSpace(activeMention))
        {
            return new Dictionary<string, object> { ["parse"] = Array.Empty<string>() };
        }

        if (activeMention is "@here" or "@everyone")
        {
            return new Dictionary<string, object> { ["parse"] = new[] { "everyone" } };
        }

        if (activeMention.StartsWith("<@&", StringComparison.Ordinal) && activeMention.EndsWith('>'))
        {
            string roleId = activeMention.Substring(3, activeMention.Length - 4);
            if (roleId.All(char.IsAsciiDigit))
            {
                return new Dictionary<string, object>
                {
                    ["parse"] = Array.Empty<string>(),
                    ["roles"] = new[] { roleId }
                };
            }
        }

        return new Dictionary<string, object> { ["parse"] = Array.Empty<string>() };
    }

    private static List<string> SplitText(string text, int maxLen)
    {
        List<string> chunks = new List<string>();
        string remaining = text.Trim();
        while (remaining.Length > maxLen)
        {
            int splitAt = remaining.LastIndexOf('\n', maxLen);
            if (splitAt < maxLen / 2) splitAt = remaining.LastIndexOf(' ', maxLen);
            if (splitAt <= 0) splitAt = maxLen;
            chunks.Add(remaining.Substring(0, splitAt).TrimEnd());
            remaining = remaining.Substring(splitAt).TrimStart();
        }
        if (remaining.Length > 0)
        {
            chunks.Add(remaining);
        }
        return chunks;
    }

    private static bool IsHttpUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) &&
        Uri.TryCreate(url, UriKind.Absolute, out Uri? u) &&
        (u.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
         u.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase));

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? (s ?? "") : (max > 1 ? s.Substring(0, max - 1) + "…" : s.Substring(0, max));
}
