namespace MarktplaatsNotifier;

public sealed record SentAlertReceipt(
    string Channel,
    string MessageId,
    bool IsPhoto = false);

public sealed record AlertSendResult(IReadOnlyList<SentAlertReceipt> Receipts)
{
    public static readonly AlertSendResult Empty = new AlertSendResult(Array.Empty<SentAlertReceipt>());

    public bool AnySucceeded => Receipts.Count > 0;

    public long TelegramMessageId
    {
        get
        {
            foreach (SentAlertReceipt r in Receipts)
            {
                if (r.Channel.Equals("telegram", StringComparison.OrdinalIgnoreCase) &&
                    long.TryParse(r.MessageId, out long id) && id > 0)
                {
                    return id;
                }
            }
            return 0;
        }
    }

    public string DiscordMessageId
    {
        get
        {
            foreach (SentAlertReceipt r in Receipts)
            {
                if ((r.Channel.Equals("discord", StringComparison.OrdinalIgnoreCase) ||
                     r.Channel.Equals("discord-bot", StringComparison.OrdinalIgnoreCase)) &&
                    !string.IsNullOrWhiteSpace(r.MessageId))
                {
                    return r.MessageId;
                }
            }
            return "";
        }
    }
}

public interface IAlertNotifier
{
    string ChannelName { get; }

    Task<AlertSendResult> SendListingAlertAsync(
        Listing ad,
        bool night,
        string alert,
        bool isWatched = false,
        bool dutch = false,
        bool aiPending = false);

    Task EditListingAlertAsync(
        AlertSendResult receipt,
        Listing ad,
        string alert,
        bool isWatched = false,
        bool dutch = false);

    Task SendPlainTextAsync(string text, bool silent = false);
}

// Transport abstraction used by CommandHandler so the exact same menus, wizards, slash commands,
// buttons, watchlist actions, feedback 👍/👎, and backup zips work identically on Telegram and Discord.
public interface ICommandTransport
{
    Task SendText(string text, string replyMarkup = "", string parseMode = "", bool silent = false);
    Task SendDocument(byte[] fileBytes, string fileName, string caption = "");
    Task<byte[]?> DownloadFileAsync(string fileId);
    Task EditMessage(long messageId, string text, string replyMarkup = "", string parseMode = "");
    Task<bool> DeleteMessage(long messageId);
    Task EditReplyMarkup(long messageId, string replyMarkup);
    Task AnswerCallbackQuery(string callbackQueryId, string text = "");
    Task<long> SendListing(Listing ad, bool night, string alert, bool isWatched = false, bool dutch = false);
}

// Fans out listing alerts, delayed AI edits, and plain text messages across all active channels
// configured for a user (Telegram only, Discord only, or both) while isolating per-channel failures.
public sealed class CompositeAlertNotifier : IAlertNotifier
{
    private readonly IReadOnlyList<IAlertNotifier> channels;

    public string ChannelName => channels.Count == 0
        ? "none"
        : string.Join("+", channels.Select(c => c.ChannelName));

    public IReadOnlyList<IAlertNotifier> Channels => channels;

    public CompositeAlertNotifier(IEnumerable<IAlertNotifier> notifiers)
    {
        channels = notifiers.Where(n => n != null).ToList();
    }

    public async Task<AlertSendResult> SendListingAlertAsync(
        Listing ad,
        bool night,
        string alert,
        bool isWatched = false,
        bool dutch = false,
        bool aiPending = false)
    {
        if (channels.Count == 0)
        {
            return AlertSendResult.Empty;
        }

        List<SentAlertReceipt> receipts = new List<SentAlertReceipt>(channels.Count);
        Exception? lastError = null;

        foreach (IAlertNotifier channel in channels)
        {
            try
            {
                AlertSendResult res = await channel.SendListingAlertAsync(ad, night, alert, isWatched, dutch, aiPending);
                if (res.Receipts.Count > 0)
                {
                    receipts.AddRange(res.Receipts);
                }
            }
            catch (Exception ex)
            {
                lastError = ex;
                BotLog.Write($"Notifier '{channel.ChannelName}' failed to send '{ad.Title}': {ex.Message}");
            }
        }

        if (receipts.Count == 0 && lastError != null)
        {
            throw lastError;
        }

        return new AlertSendResult(receipts);
    }

    public async Task EditListingAlertAsync(
        AlertSendResult receipt,
        Listing ad,
        string alert,
        bool isWatched = false,
        bool dutch = false)
    {
        if (channels.Count == 0 || !receipt.AnySucceeded)
        {
            return;
        }

        foreach (IAlertNotifier channel in channels)
        {
            List<SentAlertReceipt> matching = receipt.Receipts
                .Where(r => r.Channel.Equals(channel.ChannelName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matching.Count == 0)
            {
                continue;
            }

            try
            {
                await channel.EditListingAlertAsync(new AlertSendResult(matching), ad, alert, isWatched, dutch);
            }
            catch (Exception ex)
            {
                BotLog.Write($"Notifier '{channel.ChannelName}' failed to edit '{ad.Title}': {ex.Message}");
            }
        }
    }

    public async Task SendPlainTextAsync(string text, bool silent = false)
    {
        if (channels.Count == 0)
        {
            return;
        }

        int succeeded = 0;
        Exception? lastError = null;
        foreach (IAlertNotifier channel in channels)
        {
            try
            {
                await channel.SendPlainTextAsync(text, silent);
                succeeded++;
            }
            catch (Exception ex)
            {
                lastError = ex;
                BotLog.Write($"Notifier '{channel.ChannelName}' plain text failed: {ex.Message}");
            }
        }

        if (succeeded == 0 && lastError != null)
        {
            throw lastError;
        }
    }
}
