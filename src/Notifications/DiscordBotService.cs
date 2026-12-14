using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace MarktplaatsNotifier;

// Zero-dependency Discord Gateway v10 bot service:
// - Connects via ClientWebSocket with heartbeat, resume, exponential backoff, and automatic 4014 intent fallback.
// - Auto-discovers the configured guild (default "nexora bots") and text channel (default "marktplaats-mustafa").
// - Registers native guild slash commands matching the Telegram bot.
// - Routes slash commands, button clicks, plain messages, URL pastes, and backup zip uploads directly into CommandHandler.
public sealed class DiscordBotService
{
    private const int IntentGuilds = 1 << 0;
    private const int IntentGuildMessages = 1 << 9;
    private const int IntentMessageContent = 1 << 15;

    public const int ReconnectAlertThreshold = 3;

    private readonly DiscordBotConfig config;
    private readonly DiscordBotNotifier notifier;
    private readonly CommandHandler commands;
    private readonly Action<string, string>? onChannelReady;
    private readonly Action<string>? onConnectionAlert;

    private readonly object stateLock = new object();
    private string applicationId = "";
    private string botUserId = "";
    private string sessionId = "";
    private string resumeGatewayUrl = "";
    private string resolvedGuildId = "";
    private string resolvedChannelId = "";
    private long? lastSequence;
    private bool useMessageContentIntent = true;
    private bool commandsRegistered;
    private bool readyAnnounced;
    private bool everConnected;
    private int consecutiveReconnectFailures;
    private bool sessionConfirmedReady;

    public string GuildId { get { lock (stateLock) { return resolvedGuildId; } } }
    public string ChannelId { get { lock (stateLock) { return resolvedChannelId; } } }
    public string ApplicationId { get { lock (stateLock) { return applicationId; } } }
    public int ConsecutiveReconnectFailures { get { lock (stateLock) { return consecutiveReconnectFailures; } } }

    public DiscordBotService(
        DiscordBotConfig config,
        DiscordBotNotifier notifier,
        CommandHandler commands,
        Action<string, string>? onChannelReady = null,
        Action<string>? onConnectionAlert = null)
    {
        this.config = config;
        this.notifier = notifier;
        this.commands = commands;
        this.onChannelReady = onChannelReady;
        this.onConnectionAlert = onConnectionAlert;
        if (!string.IsNullOrWhiteSpace(config.ChannelId))
        {
            resolvedChannelId = config.ChannelId;
            notifier.UpdateTarget(resolvedChannelId);
        }

        if (config.AllowedUserIds.Count == 0)
        {
            BotLog.Write("Discord bot: DISCORD_ALLOWED_USER_IDS is empty — nobody is allowed to run commands or buttons (alerts still post). Add DISCORD_ALLOWED_USER_IDS=<your_discord_user_id> to secrets.txt.");
        }
    }

    // Records a failed reconnect attempt; writes routine lines to stdout/journalctl only and only logs/alerts
    // once consecutive failures reach ReconnectAlertThreshold (3) to keep Telegram/dashboard feeds clean.
    public bool RecordReconnectFailure(string reason)
    {
        int failures;
        lock (stateLock)
        {
            consecutiveReconnectFailures++;
            failures = consecutiveReconnectFailures;
        }

        BotLog.WriteConsoleOnly($"Discord gateway reconnect failure #{failures}: {reason}");
        if (failures == ReconnectAlertThreshold || (failures > ReconnectAlertThreshold && failures % 10 == 0))
        {
            string alertMsg = $"⚠️ Discord bot failed to reconnect {failures} times in a row: {reason}";
            BotLog.Write(alertMsg);
            try { onConnectionAlert?.Invoke(alertMsg); } catch { }
            return true;
        }

        return false;
    }

    public void ResetReconnectFailures()
    {
        int previous;
        lock (stateLock)
        {
            previous = consecutiveReconnectFailures;
            consecutiveReconnectFailures = 0;
            sessionConfirmedReady = true;
        }

        if (previous >= ReconnectAlertThreshold)
        {
            BotLog.Write($"✅ Discord bot reconnected after {previous} failed attempts.");
        }
    }

    public static object[] BuildSlashCommandDefinitions()
    {
        static object Cmd(string name, string desc, string? optName = null, string? optDesc = null, bool optRequired = false)
        {
            if (string.IsNullOrEmpty(optName))
            {
                return new { name, description = desc, type = 1 };
            }

            return new
            {
                name,
                description = desc,
                type = 1,
                options = new object[]
                {
                    new
                    {
                        name = optName,
                        description = optDesc ?? optName,
                        type = 3, // STRING
                        required = optRequired
                    }
                }
            };
        }

        return new object[]
        {
            Cmd("menu", "Open the interactive main menu"),
            Cmd("status", "Show bot status, speed, rate limits & feed health"),
            Cmd("add", "Add a search or paste a Marktplaats URL", "input", "e.g. rtx 3070; 200 or a Marktplaats URL"),
            Cmd("list", "Browse and edit your searches"),
            Cmd("find", "Find searches by keyword", "query", "Part of a search name, e.g. rtx"),
            Cmd("remove", "Remove a search", "query", "Search name to remove", optRequired: true),
            Cmd("price", "Check catalog & stored market price (offline)", "item", "Product name, e.g. rtx 3070"),
            Cmd("watchlist", "View your watched listings"),
            Cmd("stale", "Show listings sitting unsold for N+ days", "days", "Minimum days (default 7)"),
            Cmd("stats", "Search activity & alert hit rate report"),
            Cmd("searchstats", "Silent searches (14d+) with delete buttons", "days", "Lookback days (default 14)"),
            Cmd("today", "Today's deal summary"),
            Cmd("profit", "Flips and profit tracker"),
            Cmd("bought", "Log a purchase for profit tracking", "details", "e.g. rtx 3070 150"),
            Cmd("parts", "Add repair/part cost to a flip", "details", "e.g. 1 25 pasta"),
            Cmd("sold", "Mark a flip as sold", "details", "e.g. 1 260"),
            Cmd("budget", "View or set your flip budget", "amount", "Euro amount or 'off'"),
            Cmd("tuneup", "Run weekly report & tune-up suggestions"),
            Cmd("cars", "Car search settings and filters"),
            Cmd("ai", "AI grader settings and daily quota"),
            Cmd("block", "Manage blocked sellers and global skip words", "args", "e.g. word waterschade or seller Name"),
            Cmd("settings", "Settings, sources, min saving and language"),
            Cmd("pause", "Pause or snooze alerts", "duration", "Optional duration like 2h or 30m"),
            Cmd("resume", "Resume alerts immediately"),
            Cmd("backup", "Download a .zip backup of your bot data"),
            Cmd("export", "Export recent event logs as .zip", "days", "Number of days (1-30, default 7)"),
            Cmd("test", "Send a sample test listing alert with buttons"),
            Cmd("help", "Show all commands")
        };
    }

    public static string ReconstructSlashCommandText(JsonElement dataElement)
    {
        string name = dataElement.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String
            ? (nEl.GetString() ?? "").Trim().ToLowerInvariant()
            : "";
        if (name == "")
        {
            return "";
        }

        List<string> optValues = new List<string>();
        if (dataElement.TryGetProperty("options", out JsonElement opts) && opts.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement opt in opts.EnumerateArray())
            {
                if (opt.TryGetProperty("value", out JsonElement valEl))
                {
                    string v = valEl.ValueKind == JsonValueKind.String
                        ? (valEl.GetString() ?? "").Trim()
                        : valEl.GetRawText().Trim();
                    if (v != "")
                    {
                        optValues.Add(v);
                    }
                }
            }
        }

        return optValues.Count > 0 ? $"/{name} {string.Join(" ", optValues)}" : $"/{name}";
    }

    public static bool TryMatchGuildChannel(
        JsonElement guildElement,
        string targetGuildName,
        string targetChannelName,
        string explicitChannelId,
        out string guildId,
        out string channelId)
    {
        guildId = "";
        channelId = "";

        string gId = ReadString(guildElement, "id");
        string gName = ReadString(guildElement, "name").Trim();
        if (gId == "")
        {
            return false;
        }

        bool guildNameMatches = string.IsNullOrWhiteSpace(targetGuildName) ||
                                gName.Equals(targetGuildName.Trim(), StringComparison.OrdinalIgnoreCase);

        if (!guildElement.TryGetProperty("channels", out JsonElement channelsEl) ||
            channelsEl.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        string cleanChannelName = (targetChannelName ?? "").Trim().TrimStart('#');
        foreach (JsonElement ch in channelsEl.EnumerateArray())
        {
            string cId = ReadString(ch, "id");
            string cName = ReadString(ch, "name").Trim().TrimStart('#');
            int cType = ch.TryGetProperty("type", out JsonElement tEl) && tEl.TryGetInt32(out int tVal) ? tVal : -1;
            // Text (0) or Announcement (5) channels only
            if (cType is not (0 or 5))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(explicitChannelId) && cId == explicitChannelId)
            {
                guildId = gId;
                channelId = cId;
                return true;
            }

            if (guildNameMatches && !string.IsNullOrWhiteSpace(cleanChannelName) &&
                cName.Equals(cleanChannelName, StringComparison.OrdinalIgnoreCase))
            {
                guildId = gId;
                channelId = cId;
                return true;
            }
        }

        return false;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        int backoffSec = 2;
        while (!ct.IsCancellationRequested)
        {
            lock (stateLock) { sessionConfirmedReady = false; }
            try
            {
                await ConnectAndListenOnceAsync(ct);
                bool wasReady;
                lock (stateLock) { wasReady = sessionConfirmedReady; }
                if (wasReady)
                {
                    backoffSec = 2;
                }
                else
                {
                    RecordReconnectFailure("gateway closed before READY/RESUMED");
                    await Task.Delay(TimeSpan.FromSeconds(backoffSec), ct);
                    backoffSec = Math.Min(30, backoffSec * 2);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                RecordReconnectFailure($"{ex.Message} (retrying in {backoffSec}s)");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(backoffSec), ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                backoffSec = Math.Min(30, backoffSec * 2);
            }
        }
    }

    private async Task ConnectAndListenOnceAsync(CancellationToken ct)
    {
        string gatewayBase = resumeGatewayUrl;
        if (string.IsNullOrWhiteSpace(gatewayBase))
        {
            string gwJson = await notifier.GetGatewayBotJsonAsync();
            using JsonDocument gwDoc = JsonDocument.Parse(gwJson);
            gatewayBase = ReadString(gwDoc.RootElement, "url");
            if (string.IsNullOrWhiteSpace(gatewayBase))
            {
                gatewayBase = "wss://gateway.discord.gg";
            }
        }

        string wsUrl = gatewayBase.TrimEnd('/') + "/?v=10&encoding=json";
        using ClientWebSocket ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("User-Agent", DiscordBotNotifier.BotUserAgent);
        await ws.ConnectAsync(new Uri(wsUrl), ct);

        using CancellationTokenSource sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        Task? heartbeatTask = null;
        int heartbeatAcked = 1;

        async Task SendGatewayJsonAsync(object payload)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            await sendLock.WaitAsync(sessionCts.Token);
            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, sessionCts.Token);
                }
            }
            finally
            {
                sendLock.Release();
            }
        }

        try
        {
            byte[] buffer = new byte[16384];
            while (ws.State == WebSocketState.Open && !sessionCts.Token.IsCancellationRequested)
            {
                string? rawMessage = await ReceiveFullMessageAsync(ws, buffer, sessionCts.Token);
                if (rawMessage == null)
                {
                    int closeCode = ws.CloseStatus.HasValue ? (int)ws.CloseStatus.Value : 0;
                    if (closeCode == 4014 && useMessageContentIntent)
                    {
                        useMessageContentIntent = false;
                        BotLog.Write("Discord MESSAGE_CONTENT intent is not enabled in Developer Portal (close 4014). Reconnecting with slash commands & buttons active — enable 'Message Content Intent' in Bot settings to also allow plain URL pastes / wizard text replies.");
                        ClearResumeState();
                    }
                    else if (closeCode is 4004 or 4010 or 4011 or 4012 or 4013)
                    {
                        ClearResumeState();
                        RecordReconnectFailure($"fatal close code {closeCode}: {ws.CloseStatusDescription}");
                        await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    }
                    else
                    {
                        BotLog.WriteConsoleOnly($"Discord gateway closed (code {closeCode}: {ws.CloseStatusDescription}), reconnecting...");
                    }
                    return;
                }

                using JsonDocument doc = JsonDocument.Parse(rawMessage);
                JsonElement root = doc.RootElement;
                int op = root.TryGetProperty("op", out JsonElement opEl) && opEl.TryGetInt32(out int opVal) ? opVal : -1;
                if (root.TryGetProperty("s", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.Number && sEl.TryGetInt64(out long seq))
                {
                    lock (stateLock)
                    {
                        lastSequence = seq;
                    }
                }

                switch (op)
                {
                    case 10: // Hello
                    {
                        int intervalMs = 41250;
                        if (root.TryGetProperty("d", out JsonElement dEl) &&
                            dEl.TryGetProperty("heartbeat_interval", out JsonElement hbEl) &&
                            hbEl.TryGetInt32(out int parsedHb) && parsedHb >= 5000)
                        {
                            intervalMs = parsedHb;
                        }

                        heartbeatTask = Task.Run(async () =>
                        {
                            try
                            {
                                int firstDelay = (int)(intervalMs * (0.2 + Random.Shared.NextDouble() * 0.6));
                                await Task.Delay(firstDelay, sessionCts.Token);
                                while (!sessionCts.Token.IsCancellationRequested && ws.State == WebSocketState.Open)
                                {
                                    if (Interlocked.Exchange(ref heartbeatAcked, 0) == 0)
                                    {
                                        BotLog.WriteConsoleOnly("Discord gateway missed heartbeat ACK — forcing reconnect.");
                                        sessionCts.Cancel();
                                        return;
                                    }

                                    long? currentSeq;
                                    lock (stateLock) { currentSeq = lastSequence; }
                                    await SendGatewayJsonAsync(new { op = 1, d = currentSeq });
                                    await Task.Delay(intervalMs, sessionCts.Token);
                                }
                            }
                            catch (OperationCanceledException)
                            {
                            }
                            catch (Exception ex)
                            {
                                BotLog.WriteConsoleOnly($"Discord heartbeat stopped: {ex.Message}");
                                sessionCts.Cancel();
                            }
                        }, sessionCts.Token);

                        string curSession;
                        long? curSeq;
                        lock (stateLock)
                        {
                            curSession = sessionId;
                            curSeq = lastSequence;
                        }

                        if (!string.IsNullOrWhiteSpace(curSession) && curSeq.HasValue)
                        {
                            await SendGatewayJsonAsync(new
                            {
                                op = 6, // Resume
                                d = new { token = config.BotToken, session_id = curSession, seq = curSeq.Value }
                            });
                        }
                        else
                        {
                            int intents = IntentGuilds | IntentGuildMessages | (useMessageContentIntent ? IntentMessageContent : 0);
                            await SendGatewayJsonAsync(new
                            {
                                op = 2, // Identify
                                d = new
                                {
                                    token = config.BotToken,
                                    intents,
                                    properties = new
                                    {
                                        os = "linux",
                                        browser = "marktplaats-notifier",
                                        device = "marktplaats-notifier"
                                    }
                                }
                            });
                        }
                        break;
                    }

                    case 1: // Server requests immediate heartbeat
                    {
                        long? currentSeq;
                        lock (stateLock) { currentSeq = lastSequence; }
                        await SendGatewayJsonAsync(new { op = 1, d = currentSeq });
                        break;
                    }

                    case 11: // Heartbeat ACK
                        Interlocked.Exchange(ref heartbeatAcked, 1);
                        break;

                    case 7: // Reconnect
                        BotLog.WriteConsoleOnly("Discord gateway requested reconnect (op 7).");
                        return;

                    case 9: // Invalid Session
                    {
                        bool resumable = root.TryGetProperty("d", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.True;
                        if (!resumable)
                        {
                            ClearResumeState();
                        }
                        BotLog.WriteConsoleOnly($"Discord gateway invalid session (resumable={resumable}), reconnecting...");
                        await Task.Delay(TimeSpan.FromSeconds(2), ct);
                        return;
                    }

                    case 0: // Dispatch event
                    {
                        string eventName = ReadString(root, "t");
                        if (root.TryGetProperty("d", out JsonElement dEl))
                        {
                            string clonedData = dEl.GetRawText();
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    await HandleGatewayDispatchJsonAsync(eventName, clonedData);
                                }
                                catch (Exception ex)
                                {
                                    BotLog.Write($"Discord dispatch '{eventName}' error: {ex.Message}");
                                }
                            });
                        }
                        break;
                    }
                }
            }
        }
        finally
        {
            sessionCts.Cancel();
            if (heartbeatTask != null)
            {
                try { await heartbeatTask; } catch { }
            }
            sendLock.Dispose();
        }
    }

    public async Task HandleGatewayDispatchJsonAsync(string eventName, string dataJson)
    {
        if (string.IsNullOrWhiteSpace(eventName) || string.IsNullOrWhiteSpace(dataJson))
        {
            return;
        }

        using JsonDocument doc = JsonDocument.Parse(dataJson);
        JsonElement d = doc.RootElement;

        if (eventName == "RESUMED")
        {
            ResetReconnectFailures();
            BotLog.WriteConsoleOnly("Discord gateway session resumed.");
            return;
        }

        if (eventName == "READY")
        {
            string sId = ReadString(d, "session_id");
            string rUrl = ReadString(d, "resume_gateway_url");
            string appId = d.TryGetProperty("application", out JsonElement appEl) ? ReadString(appEl, "id") : "";
            string uId = d.TryGetProperty("user", out JsonElement uEl) ? ReadString(uEl, "id") : "";
            string botTag = d.TryGetProperty("user", out JsonElement uEl2) ? ReadString(uEl2, "username") : "DiscordBot";

            bool isFirstConnect;
            lock (stateLock)
            {
                if (sId != "") sessionId = sId;
                if (rUrl != "") resumeGatewayUrl = rUrl;
                if (appId != "") applicationId = appId;
                if (uId != "") botUserId = uId;
                isFirstConnect = !everConnected;
                everConnected = true;
            }
            ResetReconnectFailures();
            if (appId != "")
            {
                notifier.UpdateTarget(ChannelId, appId);
            }
            string readyMsg = $"Discord bot connected as '{botTag}' (app {appId}) — looking for guild '{config.GuildName}' / #{config.ChannelName}...";
            if (isFirstConnect)
            {
                BotLog.Write(readyMsg);
            }
            else
            {
                BotLog.WriteConsoleOnly(readyMsg);
            }
            return;
        }

        if (eventName == "GUILD_CREATE")
        {
            if (TryMatchGuildChannel(d, config.GuildName, config.ChannelName, config.ChannelId, out string gId, out string cId))
            {
                string appId;
                bool shouldRegister;
                bool shouldAnnounce;
                lock (stateLock)
                {
                    resolvedGuildId = gId;
                    resolvedChannelId = cId;
                    appId = applicationId;
                    shouldRegister = !commandsRegistered && appId != "";
                    if (shouldRegister) commandsRegistered = true;
                    shouldAnnounce = !readyAnnounced;
                    if (shouldAnnounce) readyAnnounced = true;
                }

                notifier.UpdateTarget(cId, appId);
                string resolvedMsg = $"Discord target resolved: guild '{ReadString(d, "name")}' ({gId}) → #{config.ChannelName} ({cId}).";
                if (shouldAnnounce)
                {
                    BotLog.Write(resolvedMsg);
                }
                else
                {
                    BotLog.WriteConsoleOnly(resolvedMsg);
                }
                onChannelReady?.Invoke(gId, cId);

                if (shouldRegister)
                {
                    try
                    {
                        await notifier.RegisterGuildCommandsAsync(appId, gId, BuildSlashCommandDefinitions());
                        BotLog.Write($"Registered Discord slash commands in '{ReadString(d, "name")}'.");
                    }
                    catch (Exception ex)
                    {
                        lock (stateLock) { commandsRegistered = false; }
                        BotLog.Write($"Couldn't register Discord slash commands: {ex.Message}");
                    }
                }
            }
            return;
        }

        if (eventName == "INTERACTION_CREATE")
        {
            await HandleInteractionAsync(d);
            return;
        }

        if (eventName == "MESSAGE_CREATE")
        {
            await HandleMessageCreateAsync(d);
        }
    }

    private async Task HandleInteractionAsync(JsonElement d)
    {
        int type = d.TryGetProperty("type", out JsonElement tEl) && tEl.TryGetInt32(out int tVal) ? tVal : 0;
        string interactionId = ReadString(d, "id");
        string interactionToken = ReadString(d, "token");
        string chId = ReadString(d, "channel_id");
        string appId = ReadString(d, "application_id");
        if (appId == "") appId = ApplicationId;
        if (interactionId == "" || interactionToken == "")
        {
            return;
        }

        // Only respond inside our configured channel once resolved
        string targetCh = ChannelId;
        if (targetCh != "" && chId != "" && !chId.Equals(targetCh, StringComparison.Ordinal))
        {
            return;
        }

        string userId = ExtractInteractionUserId(d, out bool isBot);
        if (isBot)
        {
            return;
        }

        if (!IsUserAllowed(userId))
        {
            string denyMsg = config.AllowedUserIds.Count == 0
                ? $"🔒 Discord commands are locked because DISCORD_ALLOWED_USER_IDS is empty in secrets.txt. Your Discord user ID: `{userId}`"
                : "🔒 You are not authorized to control this bot.";
            try
            {
                await notifier.ReplyEphemeralInteractionAsync(interactionId, interactionToken, denyMsg);
            }
            catch (Exception ex)
            {
                BotLog.Write($"Discord unauthorized interaction reply failed: {ex.Message}");
            }
            return;
        }

        if (type == 2 && d.TryGetProperty("data", out JsonElement slashData))
        {
            // Slash command: ACK immediately with type=5 (DEFERRED_CHANNEL_MESSAGE_WITH_SOURCE) within 3s
            await notifier.AcknowledgeInteractionAsync(interactionId, interactionToken, callbackType: 5);
            string cmdText = ReconstructSlashCommandText(slashData);
            if (cmdText == "")
            {
                return;
            }

            DiscordInteractionContext ctx = new DiscordInteractionContext(interactionId, interactionToken, appId, isSlashCommand: true);
            await notifier.RunWithSlashContextAsync(ctx, () => commands.HandleMessage(cmdText, replyToMessageId: null, messageId: 0));
            return;
        }

        if (type == 3 && d.TryGetProperty("data", out JsonElement compData))
        {
            // Button click: ACK immediately with type=6 (DEFERRED_UPDATE_MESSAGE) within 3s
            await notifier.AcknowledgeInteractionAsync(interactionId, interactionToken, callbackType: 6);
            string customId = ReadString(compData, "custom_id");
            if (customId == "")
            {
                return;
            }

            long msgId = 0;
            if (d.TryGetProperty("message", out JsonElement msgEl))
            {
                long.TryParse(ReadString(msgEl, "id"), out msgId);
            }

            DiscordInteractionContext ctx = new DiscordInteractionContext(interactionId, interactionToken, appId, isSlashCommand: false);
            notifier.RegisterCallbackInteraction(interactionId, ctx);
            try
            {
                await commands.HandleCallback(interactionId, msgId, customId);
            }
            finally
            {
                notifier.UnregisterCallbackInteraction(interactionId);
            }
        }
    }

    private async Task HandleMessageCreateAsync(JsonElement d)
    {
        string chId = ReadString(d, "channel_id");
        string targetCh = ChannelId;
        if (targetCh == "" || !chId.Equals(targetCh, StringComparison.Ordinal))
        {
            return;
        }

        if (d.TryGetProperty("author", out JsonElement authorEl))
        {
            if (authorEl.TryGetProperty("bot", out JsonElement bEl) && bEl.ValueKind == JsonValueKind.True)
            {
                return;
            }
            string authorId = ReadString(authorEl, "id");
            if (authorId == "" || authorId == botUserId || !IsUserAllowed(authorId))
            {
                return;
            }
        }

        long.TryParse(ReadString(d, "id"), out long msgId);
        long? replyToId = null;
        if (d.TryGetProperty("message_reference", out JsonElement refEl) &&
            long.TryParse(ReadString(refEl, "message_id"), out long parsedRef) && parsedRef > 0)
        {
            replyToId = parsedRef;
        }

        // Handle .zip backup or searches.txt attachment upload
        if (d.TryGetProperty("attachments", out JsonElement attArr) && attArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement att in attArr.EnumerateArray())
            {
                string fileName = ReadString(att, "filename");
                string url = ReadString(att, "url");
                if ((fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                     fileName.Equals("searches.txt", StringComparison.OrdinalIgnoreCase)) &&
                    url != "")
                {
                    await commands.HandleDocument(url, fileName);
                    return;
                }
            }
        }

        string content = ReadString(d, "content").Trim();
        if (content == "")
        {
            return;
        }

        await commands.HandleMessage(content, replyToId, msgId);
    }

    // Fail-closed: empty DISCORD_ALLOWED_USER_IDS allows nobody to execute commands or buttons.
    public bool IsUserAllowed(string userId)
    {
        return config.AllowedUserIds.Count > 0 &&
               !string.IsNullOrWhiteSpace(userId) &&
               config.AllowedUserIds.Contains(userId);
    }

    private static string ExtractInteractionUserId(JsonElement d, out bool isBot)
    {
        isBot = false;
        if (d.TryGetProperty("member", out JsonElement memberEl) &&
            memberEl.TryGetProperty("user", out JsonElement mUser))
        {
            isBot = mUser.TryGetProperty("bot", out JsonElement bEl) && bEl.ValueKind == JsonValueKind.True;
            return ReadString(mUser, "id");
        }
        if (d.TryGetProperty("user", out JsonElement uEl))
        {
            isBot = uEl.TryGetProperty("bot", out JsonElement bEl) && bEl.ValueKind == JsonValueKind.True;
            return ReadString(uEl, "id");
        }
        return "";
    }

    private void ClearResumeState()
    {
        lock (stateLock)
        {
            sessionId = "";
            resumeGatewayUrl = "";
            lastSequence = null;
        }
    }

    private static async Task<string?> ReceiveFullMessageAsync(ClientWebSocket ws, byte[] buffer, CancellationToken ct)
    {
        using MemoryStream ms = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }
    }

    private static string ReadString(JsonElement obj, string prop)
    {
        return obj.ValueKind == JsonValueKind.Object &&
               obj.TryGetProperty(prop, out JsonElement el) &&
               el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? "")
            : "";
    }
}
