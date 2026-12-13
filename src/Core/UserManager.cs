using System.Security.Cryptography;
using System.Text.Json;

namespace MarktplaatsNotifier;

public class UserManager
{
    private readonly string usersRootDir;
    private readonly string token;
    private readonly HttpClient telegramClient;
    private readonly HttpClient marktplaatsClient;
    private readonly Action<UserSession, UserManager> wireSession;

    private readonly object syncLock = new object();
    private readonly Dictionary<string, UserSession> sessions =
        new Dictionary<string, UserSession>(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> inviteCodes =
        new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

    public UserSession Owner { get; }
    public IReadOnlyCollection<UserSession> AllUsers
    {
        get
        {
            lock (syncLock)
            {
                return sessions.Values.ToArray();
            }
        }
    }

    public UserManager(
        UserSession owner,
        string token,
        HttpClient telegramClient,
        HttpClient marktplaatsClient,
        Action<UserSession, UserManager> wireSession,
        string? usersRootDirOverride = null)
    {
        Owner = owner;
        this.token = token;
        this.telegramClient = telegramClient;
        this.marktplaatsClient = marktplaatsClient;
        this.wireSession = wireSession;
        usersRootDir = string.IsNullOrWhiteSpace(usersRootDirOverride)
            ? Path.Combine(AppFiles.DataDirectory, "users")
            : usersRootDirOverride;

        sessions[owner.ChatId] = owner;
        wireSession(owner, this);
    }

    public void LoadInvitedUsers()
    {
        if (!Directory.Exists(usersRootDir))
        {
            return;
        }

        foreach (string userDir in Directory.GetDirectories(usersRootDir))
        {
            string profilePath = Path.Combine(userDir, "profile.json");
            if (!File.Exists(profilePath))
            {
                continue;
            }

            try
            {
                UserProfileData? profile = JsonSerializer.Deserialize<UserProfileData>(File.ReadAllText(profilePath));
                if (profile == null || string.IsNullOrWhiteSpace(profile.ChatId))
                {
                    continue;
                }

                bool alreadyLoaded;
                lock (syncLock)
                {
                    alreadyLoaded = sessions.ContainsKey(profile.ChatId);
                }
                if (alreadyLoaded)
                {
                    continue;
                }

                UserSession session = new UserSession(
                    profile.ChatId,
                    isOwner: false,
                    name: profile.Name == "" ? profile.ChatId : profile.Name,
                    dataDir: userDir,
                    token: token,
                    postcode: profile.Postcode,
                    pickupKm: profile.PickupKm,
                    onboardingComplete: profile.OnboardingComplete,
                    telegramClient: telegramClient,
                    marktplaatsClient: marktplaatsClient);

                string err = session.LoadData();
                if (err != "")
                {
                    BotLog.Write($"Couldn't load user {profile.ChatId}: {err}");
                    continue;
                }

                wireSession(session, this);
                lock (syncLock)
                {
                    sessions[session.ChatId] = session;
                }
                BotLog.Write($"Loaded user '{session.Name}' ({session.SearchList.Count} searches).");
            }
            catch (Exception ex)
            {
                BotLog.Write($"Error loading user in {userDir}: {ex.Message}");
            }
        }
    }

    public UserSession? GetByChatId(string chatId)
    {
        lock (syncLock)
        {
            return sessions.GetValueOrDefault(chatId);
        }
    }

    public string CreateInviteCode()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        char[] buf = new char[6];
        for (int i = 0; i < buf.Length; i++)
        {
            buf[i] = chars[RandomNumberGenerator.GetInt32(chars.Length)];
        }

        string code = new string(buf);
        lock (syncLock)
        {
            PruneExpiredInvitesUnlocked();
            inviteCodes[code] = DateTime.Now.AddHours(24);
        }
        return code;
    }

    public bool TryRedeemInvite(string code, string chatId, string displayName, out UserSession? created, out string message)
    {
        created = null;
        string cleanCode = code.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(chatId) || !chatId.All(c => char.IsAsciiDigit(c) || c == '-'))
        {
            message = "❌ Invalid chat ID.";
            return false;
        }

        lock (syncLock)
        {
            PruneExpiredInvitesUnlocked();

            if (sessions.ContainsKey(chatId))
            {
                message = "✅ You're already connected to this bot! Send /help to see commands.";
                return false;
            }

            if (!inviteCodes.ContainsKey(cleanCode))
            {
                message = "❌ Invalid or expired invite code. Ask the bot owner for a fresh /invite code.";
                return false;
            }

            string userDir = Path.Combine(usersRootDir, chatId);
            Directory.CreateDirectory(userDir);

            UserSession session = new UserSession(
                chatId,
                isOwner: false,
                name: string.IsNullOrWhiteSpace(displayName) ? chatId : displayName.Trim(),
                dataDir: userDir,
                token: token,
                postcode: "",
                pickupKm: 0,
                onboardingComplete: false,
                telegramClient: telegramClient,
                marktplaatsClient: marktplaatsClient);

            session.LoadData();
            session.SaveProfile();
            wireSession(session, this);
            inviteCodes.Remove(cleanCode);
            sessions[chatId] = session;

            created = session;
            message = "";
            BotLog.Write($"New user joined: {session.Name} ({chatId}).");
            return true;
        }
    }

    public bool ConfigureUserChannels(
        string userId,
        bool? telegramEnabled,
        string? discordWebhookUrl,
        bool? discordEnabled,
        string? discordPingMention,
        out string error)
    {
        UserSession? session = GetByChatId(userId);
        if (session == null)
        {
            error = "User not found.";
            return false;
        }

        return session.ConfigureChannels(out error, telegramEnabled, discordWebhookUrl, discordEnabled, discordPingMention);
    }

    // Creates a Discord-only user (no Telegram account required) stored under users/<id>/ with profile.json + channels.json.
    public bool AddDiscordUser(
        string displayName,
        string webhookUrl,
        string postcode,
        int pickupKm,
        string pingMention,
        out UserSession? created,
        out string message)
    {
        created = null;
        string cleanName = (displayName ?? "").Trim();
        if (cleanName == "")
        {
            message = "❌ Name is required.";
            return false;
        }

        if (!DiscordWebhookNotifier.IsValidWebhookUrl(webhookUrl))
        {
            message = "❌ Invalid Discord webhook URL. Use a https://discord.com/api/webhooks/... URL.";
            return false;
        }

        string cleanPostcode = (postcode ?? "").Trim().ToUpperInvariant().Replace(" ", "");
        if (cleanPostcode.Length != 6 || !int.TryParse(cleanPostcode.Substring(0, 4), out _) ||
            !char.IsLetter(cleanPostcode[4]) || !char.IsLetter(cleanPostcode[5]))
        {
            message = "❌ Invalid Dutch postcode (use e.g. 1011AB).";
            return false;
        }

        string slug = new string(cleanName.ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-').ToArray());
        if (slug == "")
        {
            slug = "user";
        }
        if (slug.Length > 24)
        {
            slug = slug.Substring(0, 24);
        }

        lock (syncLock)
        {
            string userId = $"discord_{slug}";
            int suffix = 2;
            while (sessions.ContainsKey(userId))
            {
                userId = $"discord_{slug}_{suffix++}";
            }

            string userDir = Path.Combine(usersRootDir, userId);
            Directory.CreateDirectory(userDir);

            UserSession session = new UserSession(
                userId,
                isOwner: false,
                name: cleanName,
                dataDir: userDir,
                token: token,
                postcode: cleanPostcode,
                pickupKm: Math.Clamp(pickupKm, 0, 500),
                onboardingComplete: true,
                telegramClient: telegramClient,
                marktplaatsClient: marktplaatsClient);

            if (!session.ConfigureChannels(
                    out string chErr,
                    telegramEnabled: false,
                    discordWebhookUrl: webhookUrl,
                    discordEnabled: true,
                    discordPingMention: pingMention))
            {
                message = $"❌ {chErr}";
                return false;
            }

            session.LoadData();
            session.SaveProfile();
            wireSession(session, this);
            sessions[userId] = session;

            created = session;
            message = $"✅ Added Discord user '{cleanName}' ({userId}) → {DiscordWebhookNotifier.MaskWebhookUrl(webhookUrl)}";
            BotLog.Write($"New Discord-only user added: {cleanName} ({userId}).");
            return true;
        }
    }

    public bool RemoveUser(string targetChatId)
    {
        UserSession? session;
        lock (syncLock)
        {
            if (targetChatId == Owner.ChatId || !sessions.TryGetValue(targetChatId, out session))
            {
                return false;
            }

            sessions.Remove(targetChatId);
        }

        session.SaveAllState();

        try
        {
            if (Directory.Exists(session.DataDir))
            {
                Directory.Delete(session.DataDir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            BotLog.Write($"Removed user {targetChatId} in memory, but couldn't delete folder: {ex.Message}");
        }

        BotLog.Write($"Removed user: {session.Name} ({targetChatId}).");
        return true;
    }

    public void SaveAllUsers()
    {
        foreach (UserSession session in AllUsers)
        {
            session.SaveAllState();
        }
    }

    private void PruneExpiredInvitesUnlocked()
    {
        DateTime now = DateTime.Now;
        List<string> expired = inviteCodes.Where(kv => kv.Value < now).Select(kv => kv.Key).ToList();
        foreach (string code in expired)
        {
            inviteCodes.Remove(code);
        }
    }
}
