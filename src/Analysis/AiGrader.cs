using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

public enum AiPriority
{
    Low = 0,
    Normal = 1,
    High = 2
}

public class AiGradeResult
{
    public bool Match { get; set; } = true;
    public bool StockPhoto { get; set; } = false;
    public string ItemType { get; set; } = "";
    public string Verdict { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Resale { get; set; } = "";
    public string MaxBid { get; set; } = "";
    public string Plate { get; set; } = "";
    public string Opener { get; set; } = "";
    public string KeyboardKey { get; set; } = "";

    public AiGradeResult Clone() => new AiGradeResult
    {
        Match = Match,
        StockPhoto = StockPhoto,
        ItemType = ItemType,
        Verdict = Verdict,
        Reason = Reason,
        Resale = Resale,
        MaxBid = MaxBid,
        Plate = Plate,
        Opener = Opener,
        KeyboardKey = KeyboardKey
    };
}

public class AiGrader
{
    public static readonly (string Id, string Name, string DefaultModel, string Note)[] Providers =
    {
        ("gemini", "✨ Gemini (Recommended)", "gemini-3.5-flash-lite", "Free tier + generous limits · aistudio.google.com/apikey"),
        ("groq", "⚡ Groq", "meta-llama/llama-4-scout-17b-16e-instruct", "Fast free tier · console.groq.com"),
        ("openrouter", "🌐 OpenRouter (100+ models)", "google/gemini-3.5-flash-lite", "Gemini, Claude, GPT, Llama, Qwen · openrouter.ai/keys"),
        ("claude", "🧠 Claude", "claude-haiku-4-5", "Anthropic API · console.anthropic.com"),
        ("openai", "🤖 OpenAI", "gpt-4o-mini", "GPT-4o / GPT-4.1 · platform.openai.com"),
        ("ollama", "🏠 Ollama (Local / Mini PC)", "llama3.2-vision", "100% free & offline · no API key needed")
    };

    private const int MaxPhotosToSend = 2;
    private const int MaxKeyboardPhotosToSend = 3;
    private const int MaxImageBytes = 2 * 1024 * 1024;
    public const int DefaultGemini503RetryDelayMs = 4000;
    private const double PriceDropRegradeThreshold = 0.15;
    private static readonly TimeSpan RepostCacheTtl = TimeSpan.FromDays(7);

    private static readonly Regex KnownLaptopCpuGenRegex = new Regex(
        @"\b(?:core\s*)?i[3579][\s\-]?(?:1[0-4]\d{2,3}|[2-9]\d{3}|[3-9]\d{2})(?:[a-z]{1,2}\d?)?\b|" +
        @"\b(?:core\s*)?ultra\s*[3579]\b|" +
        @"\bryzen\s*(?:[3579]\s+)?(?:[2-9]\d{3}[a-z]{0,2}|ai\s*(?:[579]\s+)?(?:hx\s*)?\d{3})\b|" +
        @"\b(?:[1-9]|1[0-5])(?:st|nd|rd|th|de|e)\s*gen(?:eratie|eration)?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TitleYearRegex = new Regex(
        @"\b20(?:1\d|2[0-9])\b",
        RegexOptions.Compiled);

    private static readonly Regex DescriptionModelYearRegex = new Regex(
        @"\b(?:bouwjaar|model(?:jaar)?|jaargang|jaartal|release(?:d|jaar)?|year)\s*[:\-]?\s*20(?:1\d|2[0-9])\b|" +
        @"\b20(?:1\d|2[0-9])\s+(?:model|edition|editie|versie|version|release)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] LowPriorityMaybeQueries =
    {
        "sonos", "soundbar", "bose", "jbl", "koffie", "nespresso", "dyson", "stofzuiger"
    };

    private readonly HttpClient aiClient;
    private readonly HttpClient imageClient;
    private readonly int gemini503RetryDelayMs;
    private readonly string keyFilePath;
    private readonly object keyFileLock = new object();
    private readonly object cacheLock = new object();
    private readonly Dictionary<string, (AiGradeResult Result, DateTime CachedAtUtc, double CachedPrice)> cache =
        new Dictionary<string, (AiGradeResult, DateTime, double)>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Era, string Cue, DateTime CachedAtUtc)> keyboardEraCache =
        new Dictionary<string, (string, string, DateTime)>(StringComparer.OrdinalIgnoreCase);

    private DateOnly usageDate = DateOnly.FromDateTime(DateTime.Now);
    private int currentHour = DateTime.Now.Hour;
    private int callsToday = 0;
    private int callsThisHour = 0;
    private int keyboardEraChecksToday = 0;

    public int CallsToday
    {
        get
        {
            lock (cacheLock)
            {
                RolloverDayUnlocked(DateTime.Now);
                return callsToday;
            }
        }
    }

    public int CallsThisHour
    {
        get
        {
            lock (cacheLock)
            {
                RolloverDayUnlocked(DateTime.Now);
                return callsThisHour;
            }
        }
    }

    public int KeyboardEraChecksToday
    {
        get
        {
            lock (cacheLock)
            {
                RolloverDayUnlocked(DateTime.Now);
                return keyboardEraChecksToday;
            }
        }
    }

    public AiGrader(
        HttpClient imageClient,
        string? dataDir = null,
        HttpClient? aiClientOverride = null,
        int gemini503RetryDelayMs = DefaultGemini503RetryDelayMs)
    {
        this.imageClient = imageClient;
        aiClient = aiClientOverride ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        this.gemini503RetryDelayMs = Math.Max(0, gemini503RetryDelayMs);
        string dir = dataDir ?? AppFiles.DataDirectory;
        keyFilePath = Path.Combine(dir, "ai_key.txt");
    }

    public static string DefaultModelFor(string provider)
    {
        foreach (var p in Providers)
        {
            if (p.Id.Equals(provider, StringComparison.OrdinalIgnoreCase))
            {
                return p.DefaultModel;
            }
        }

        return "gemini-3.5-flash-lite";
    }

    public string GetApiKey(string provider)
    {
        lock (keyFileLock)
        {
            if (File.Exists(keyFilePath))
            {
                try
                {
                    string saved = File.ReadAllText(keyFilePath).Trim();
                    if (saved != "")
                    {
                        return saved;
                    }
                }
                catch
                {
                }
            }
        }

        string? generic = Environment.GetEnvironmentVariable("AI_API_KEY");
        if (!string.IsNullOrWhiteSpace(generic))
        {
            return generic.Trim();
        }

        string envVar = provider.ToLowerInvariant() switch
        {
            "gemini" => "GEMINI_API_KEY",
            "claude" => "ANTHROPIC_API_KEY",
            "openai" => "OPENAI_API_KEY",
            "openrouter" => "OPENROUTER_API_KEY",
            "groq" => "GROQ_API_KEY",
            _ => ""
        };

        return envVar != "" ? (Environment.GetEnvironmentVariable(envVar) ?? "").Trim() : "";
    }

    public void SaveApiKey(string key)
    {
        lock (keyFileLock)
        {
            string? dir = Path.GetDirectoryName(keyFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string tmp = keyFilePath + ".tmp";
            File.WriteAllText(tmp, key.Trim());
            File.Move(tmp, keyFilePath, overwrite: true);
        }
    }

    public bool IsReady(BotSettings settings)
    {
        if (!settings.AiEnabled)
        {
            return false;
        }

        if (settings.AiProvider.Equals("ollama", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return GetApiKey(settings.AiProvider) != "";
    }

    public bool HasOwnApiKey()
    {
        lock (keyFileLock)
        {
            if (!File.Exists(keyFilePath))
            {
                return false;
            }

            try
            {
                return !string.IsNullOrWhiteSpace(File.ReadAllText(keyFilePath));
            }
            catch
            {
                return false;
            }
        }
    }

    public int GetEffectiveDailyLimit(BotSettings settings, bool isOwner = true)
    {
        int configured = Math.Max(0, settings.AiDailyLimit);
        if (isOwner || HasOwnApiKey() || settings.AiProvider.Equals("ollama", StringComparison.OrdinalIgnoreCase))
        {
            return configured;
        }

        // Non-owner users sharing the host/env API key get a small cap so they never drain the owner's evening quota
        return Math.Min(configured, BotSettings.DefaultNonOwnerSharedAiDailyLimit);
    }

    public static AiPriority ClassifyPriority(SearchRule rule, string alertBadge = "")
    {
        if (rule.Urgent ||
            alertBadge.Equals("STEAL", StringComparison.OrdinalIgnoreCase) ||
            alertBadge.Equals("BARGAIN", StringComparison.OrdinalIgnoreCase) ||
            alertBadge.Equals("SUPER DEAL", StringComparison.OrdinalIgnoreCase) ||
            alertBadge.Equals("PRICE ERROR", StringComparison.OrdinalIgnoreCase))
        {
            return AiPriority.High;
        }

        if (rule.Slow)
        {
            return AiPriority.Low;
        }

        string qLower = (rule.Query ?? "").ToLowerInvariant();
        foreach (string kw in LowPriorityMaybeQueries)
        {
            if (qLower.Contains(kw, StringComparison.Ordinal))
            {
                return AiPriority.Low;
            }
        }

        return AiPriority.Normal;
    }

    // Weight prime evening hours (17:00-23:00) 2x higher than daytime and 4x higher than night
    // so daily quota comfortably stretches through evening prime time.
    public static double GetHourWeight(int hour)
    {
        if (hour is >= 17 and <= 22)
        {
            return 2.0;
        }
        if (hour is >= 8 and <= 16)
        {
            return 1.0;
        }
        return 0.5;
    }

    private static double GetRemainingDayWeight(int startHour)
    {
        double total = 0;
        for (int h = Math.Clamp(startHour, 0, 23); h <= 23; h++)
        {
            total += GetHourWeight(h);
        }
        return Math.Max(0.5, total);
    }

    private static (string PrimaryKey, string RepostTitleKey) BuildCacheKeys(Listing ad, SearchRule rule)
    {
        string normTitle = ListingHistory.NormalizeTitleForRepost(ad.Title);
        string rulePart = $"{rule.Key.Trim().ToLowerInvariant()}|{rule.Intent.Trim().ToLowerInvariant()}";
        string idPart = (ad.Id ?? "").Trim().ToLowerInvariant();

        // Keyed by listing ID + normalized title; price changes >15% trigger re-grade when quota allows
        string primary = idPart != "" ? $"id|{idPart}|{normTitle}|{rulePart}" : "";

        // Secondary repost cache is scoped to the SAME seller so two different sellers listing the same title never collide
        string normSeller = (ad.SellerName ?? "").Trim().ToLowerInvariant();
        bool hasValidSeller = normSeller.Length >= 2 &&
                              normSeller != "onbekend" &&
                              normSeller != "marktplaats";
        string repost = hasValidSeller && normTitle.Length >= 8 && normTitle.Contains(' ')
            ? $"repost|{normSeller}|{normTitle}|{rulePart}"
            : "";

        return (primary, repost);
    }

    // Looks up any non-expired cached grade and reports whether a >15% price drop (or >15% price shift on a repost)
    // warrants re-grading when AI quota allows.
    public bool TryLookupCachedGrade(
        Listing ad,
        SearchRule rule,
        out AiGradeResult? cached,
        out bool needsPriceDropRegrade,
        DateTime? utcNowOverride = null)
    {
        cached = null;
        needsPriceDropRegrade = false;
        var (primaryKey, repostKey) = BuildCacheKeys(ad, rule);
        if (primaryKey == "" && repostKey == "")
        {
            return false;
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (cacheLock)
        {
            if (primaryKey != "" && cache.TryGetValue(primaryKey, out var exact))
            {
                if (utcNow - exact.CachedAtUtc <= RepostCacheTtl)
                {
                    cached = exact.Result.Clone();
                    needsPriceDropRegrade = ad.Price > 0 && exact.CachedPrice > 0 &&
                                            ad.Price < exact.CachedPrice * (1.0 - PriceDropRegradeThreshold);
                    return true;
                }
                cache.Remove(primaryKey);
            }

            if (repostKey != "" && cache.TryGetValue(repostKey, out var repost))
            {
                if (utcNow - repost.CachedAtUtc <= RepostCacheTtl)
                {
                    cached = repost.Result.Clone();
                    needsPriceDropRegrade = ad.Price > 0 && repost.CachedPrice > 0 &&
                                            Math.Abs(ad.Price - repost.CachedPrice) > repost.CachedPrice * PriceDropRegradeThreshold;
                    return true;
                }
                cache.Remove(repostKey);
            }
        }

        return false;
    }

    // Returns true ONLY when a cached grade can be reused directly without calling AI (no >15% price drop).
    public bool TryGetCachedGrade(Listing ad, SearchRule rule, out AiGradeResult? cached, DateTime? utcNowOverride = null)
    {
        if (TryLookupCachedGrade(ad, rule, out AiGradeResult? found, out bool needsRegrade, utcNowOverride) && !needsRegrade)
        {
            cached = found;
            return true;
        }

        cached = null;
        return false;
    }

    public void StoreCachedGrade(Listing ad, SearchRule rule, AiGradeResult result, DateTime? utcNowOverride = null)
    {
        var (primaryKey, repostKey) = BuildCacheKeys(ad, rule);
        if (primaryKey == "" && repostKey == "")
        {
            return;
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        AiGradeResult snapshot = result.Clone();
        double priceSnapshot = ad.Price > 0 ? ad.Price : 0;
        lock (cacheLock)
        {
            if (cache.Count >= 5000)
            {
                DateTime cutoff = utcNow - RepostCacheTtl;
                foreach (string k in cache.Where(kv => kv.Value.CachedAtUtc < cutoff).Select(kv => kv.Key).ToList())
                {
                    cache.Remove(k);
                }
                if (cache.Count >= 5000)
                {
                    cache.Clear();
                }
            }

            if (primaryKey != "")
            {
                cache[primaryKey] = (snapshot, utcNow, priceSnapshot);
            }
            if (repostKey != "")
            {
                cache[repostKey] = (snapshot, utcNow, priceSnapshot);
            }
        }
    }

    private bool CheckBudgetUnlocked(int effectiveDailyLimit, AiPriority priority, DateTime nowLocal, out string limitReason)
    {
        limitReason = "";
        if (effectiveDailyLimit <= 0 || callsToday >= effectiveDailyLimit)
        {
            limitReason = "AI: limit reached";
            return false;
        }

        // Urgent / SUPER DEAL / PRICE ERROR bypass hourly pacing & evening reserve up to the hard daily limit
        if (priority == AiPriority.High || effectiveDailyLimit < 20)
        {
            return true;
        }

        int remaining = effectiveDailyLimit - callsToday;
        if (nowLocal.Hour < 17)
        {
            int eveningReserve = (int)Math.Ceiling(effectiveDailyLimit * 0.30);
            int lowPriorityFloor = (int)Math.Ceiling(effectiveDailyLimit * 0.45);
            if (priority == AiPriority.Low && remaining <= lowPriorityFloor)
            {
                limitReason = "AI: limit reached (evening reserve)";
                return false;
            }
            if (priority == AiPriority.Normal && remaining <= eveningReserve)
            {
                limitReason = "AI: limit reached (evening reserve)";
                return false;
            }
        }

        double currentWeight = GetHourWeight(nowLocal.Hour);
        double remainingWeight = GetRemainingDayWeight(nowLocal.Hour);
        int startOfHourRemaining = remaining + callsThisHour;
        int hourlyBudget = Math.Max(2, (int)Math.Ceiling(startOfHourRemaining * currentWeight / remainingWeight));
        int allowedThisHour = priority == AiPriority.Low ? Math.Max(1, hourlyBudget / 2) : hourlyBudget;

        if (callsThisHour >= allowedThisHour)
        {
            limitReason = "AI: limit reached";
            return false;
        }

        return true;
    }

    public bool CanAfford(
        BotSettings settings,
        AiPriority priority,
        bool isOwner,
        out string limitReason,
        DateTime? localNowOverride = null)
    {
        limitReason = "";
        if (!IsReady(settings))
        {
            return false;
        }

        DateTime nowLocal = localNowOverride ?? DateTime.Now;
        int effectiveDailyLimit = GetEffectiveDailyLimit(settings, isOwner);
        lock (cacheLock)
        {
            RolloverDayUnlocked(nowLocal);
            return CheckBudgetUnlocked(effectiveDailyLimit, priority, nowLocal, out limitReason);
        }
    }

    public bool TryReserveQuota(
        BotSettings settings,
        AiPriority priority,
        bool isOwner,
        out string limitReason,
        DateTime? localNowOverride = null)
    {
        limitReason = "";
        DateTime nowLocal = localNowOverride ?? DateTime.Now;
        int effectiveDailyLimit = GetEffectiveDailyLimit(settings, isOwner);
        lock (cacheLock)
        {
            RolloverDayUnlocked(nowLocal);
            if (!CheckBudgetUnlocked(effectiveDailyLimit, priority, nowLocal, out limitReason))
            {
                return false;
            }

            callsToday++;
            callsThisHour++;
            return true;
        }
    }

    public async Task<AiGradeResult?> GradeAsync(
        Listing ad,
        SearchRule rule,
        BotSettings settings,
        IReadOnlyList<(bool Good, string Title, double Price)>? feedbackExamples = null,
        AiPriority priority = AiPriority.Normal,
        bool isOwner = true)
    {
        var (result, _) = await GradeWithStatusAsync(ad, rule, settings, feedbackExamples, priority, isOwner);
        return result;
    }

    public async Task<(AiGradeResult? Result, string LimitNote)> GradeWithStatusAsync(
        Listing ad,
        SearchRule rule,
        BotSettings settings,
        IReadOnlyList<(bool Good, string Title, double Price)>? feedbackExamples = null,
        AiPriority priority = AiPriority.Normal,
        bool isOwner = true,
        DateTime? localNowOverride = null)
    {
        if (!IsReady(settings))
        {
            return (null, "");
        }

        bool foundCache = TryLookupCachedGrade(ad, rule, out AiGradeResult? cached, out bool needsRegrade);
        if (foundCache && !needsRegrade)
        {
            return (cached, "");
        }

        DateTime nowLocal = localNowOverride ?? DateTime.Now;
        int reservedHour = nowLocal.Hour;
        DateOnly reservedDate = DateOnly.FromDateTime(nowLocal);
        if (!TryReserveQuota(settings, priority, isOwner, out string limitNote, nowLocal))
        {
            // When a >15% price drop can't re-grade because quota/pacing is full, reuse the cached verdict instead of empty
            if (foundCache && cached != null)
            {
                return (cached, "");
            }
            return (null, limitNote);
        }

        string provider = settings.AiProvider.ToLowerInvariant();
        string model = string.IsNullOrWhiteSpace(settings.AiModel)
            ? DefaultModelFor(provider)
            : settings.AiModel.Trim();
        string apiKey = GetApiKey(provider);

        bool succeeded = false;
        try
        {
            List<(string MimeType, string Base64)> images = await DownloadPhotosAsync(ad);
            string prompt = BuildPrompt(ad, rule, feedbackExamples);

            string rawResponse = await CallProviderAsync(provider, apiKey, model, settings.AiBaseUrl, prompt, images, maxTokens: 320);
            if (string.IsNullOrWhiteSpace(rawResponse))
            {
                return foundCache && cached != null ? (cached, "") : (null, "");
            }

            succeeded = true;
            AiGradeResult? parsed = ParseGradeJson(rawResponse);
            if (parsed != null)
            {
                StoreCachedGrade(ad, rule, parsed);
                if (!string.IsNullOrWhiteSpace(parsed.KeyboardKey))
                {
                    var (kbEra, kbCue) = ClassifyKeyboardKeyToEra(parsed.KeyboardKey);
                    if (kbEra != "unknown")
                    {
                        StoreCachedKeyboardEra(ad, kbEra, kbCue);
                    }
                }
                return (parsed, "");
            }
            return foundCache && cached != null ? (cached, "") : (null, "");
        }
        catch (Exception ex)
        {
            BotLog.Write($"AI grader ({provider}/{model}) failed for '{ad.Title}': {ex.Message}");
            return foundCache && cached != null ? (cached, "") : (null, "");
        }
        finally
        {
            if (!succeeded)
            {
                lock (cacheLock)
                {
                    if (usageDate == reservedDate && callsToday > 0)
                    {
                        callsToday--;
                        if (currentHour == reservedHour && callsThisHour > 0)
                        {
                            callsThisHour--;
                        }
                    }
                }
            }
        }
    }

    public async Task<Dictionary<string, List<string>>> SuggestDutchAliasesAsync(
        IReadOnlyList<string> searchQueries,
        BotSettings settings)
    {
        Dictionary<string, List<string>> result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (!IsReady(settings) || searchQueries.Count == 0)
        {
            return result;
        }

        lock (cacheLock)
        {
            RolloverDayUnlocked(DateTime.Now);
            if (callsToday >= settings.AiDailyLimit)
            {
                return result;
            }
            callsToday++;
            callsThisHour++;
        }

        string provider = settings.AiProvider.ToLowerInvariant();
        string model = string.IsNullOrWhiteSpace(settings.AiModel)
            ? DefaultModelFor(provider)
            : settings.AiModel.Trim();
        string apiKey = GetApiKey(provider);

        string listText = string.Join("\n", searchQueries.Take(8).Select(q => "- " + q));
        string prompt =
            "You help tune a Dutch Marktplaats search bot.\n" +
            "For each search query below, suggest 2-4 specific Dutch Marktplaats title variants or unambiguous model codes sellers write WITHOUT repeating the exact query words (e.g. for 'lenovo tiny' -> ['m720q', 'm920q', 'm710q']; for 'nintendo switch' -> ['hac-001', 'heg-001']).\n" +
            "Never suggest generic words that fit other products (like 'oled', 'nieuw', 'goed', 'pro', 'mini').\n" +
            $"Queries:\n{listText}\n\n" +
            "Respond with ONLY valid JSON mapping each exact query string to an array of lowercase variant strings.";

        bool succeeded = false;
        try
        {
            string raw = await CallProviderAsync(provider, apiKey, model, settings.AiBaseUrl, prompt, new List<(string, string)>(), maxTokens: 600);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return result;
            }
            succeeded = true;

            int start = raw.IndexOf('{');
            int end = raw.LastIndexOf('}');
            if (start < 0 || end <= start)
            {
                return result;
            }

            using JsonDocument doc = JsonDocument.Parse(raw.Substring(start, end - start + 1));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                List<string> variants = new List<string>();
                foreach (JsonElement item in prop.Value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string v = (item.GetString() ?? "").Trim().ToLowerInvariant();
                        if (v.Length >= 3 && v.Length <= 24)
                        {
                            variants.Add(v);
                        }
                    }
                }

                if (variants.Count > 0)
                {
                    result[prop.Name] = variants.Distinct().Take(4).ToList();
                }
            }
        }
        catch (Exception ex)
        {
            BotLog.Write($"Weekly AI alias suggestion failed: {ex.Message}");
        }
        finally
        {
            if (!succeeded)
            {
                lock (cacheLock)
                {
                    if (callsToday > 0) callsToday--;
                    if (callsThisHour > 0) callsThisHour--;
                }
            }
        }

        return result;
    }

    // Determines if a listing is a Windows laptop candidate for keyboard-photo era detection (excludes MacBook & Chromebook).
    public static bool IsWindowsLaptopCandidate(Listing ad, SearchRule? rule = null)
    {
        if (Filters.ClassifyProductType(ad, rule) != Filters.ProductCategoryType.WindowsLaptop)
        {
            return false;
        }

        string text = ((ad.Title ?? "") + " " + (rule?.Query ?? "")).ToLowerInvariant();
        if (text.Contains("chromebook", StringComparison.Ordinal) ||
            text.Contains("macbook", StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    // Returns true when the CPU class/generation is stated in title/description (including Celeron/Pentium/Atom,
    // whose class is already known and must not be overridden by a keyboard-era check), a 4-digit year appears
    // in the title, or a 4-digit year appears next to an explicit model/build-year keyword in the description
    // (ignores unrelated description years like "gekocht in 2023" or "accu vervangen 2024").
    public static bool HasKnownLaptopAgeInText(Listing ad)
    {
        string title = (ad.Title ?? "").Trim();
        string desc = (ad.Description ?? "").Trim();
        if (VariantClassifier.HasLowEndLaptopCpu(title, desc))
        {
            return true;
        }
        if (title.Length > 0 && (KnownLaptopCpuGenRegex.IsMatch(title) || TitleYearRegex.IsMatch(title)))
        {
            return true;
        }
        return desc.Length > 0 && (KnownLaptopCpuGenRegex.IsMatch(desc) || DescriptionModelYearRegex.IsMatch(desc));
    }

    // Maps observed Windows/Copilot key styling to a laptop era ("new" | "mid" | "old" | "unknown").
    // Win11 flat 4-square key or dedicated Copilot key => era="new".
    public static (string Era, string Cue) ClassifyKeyboardKeyToEra(string rawKey)
    {
        string k = (rawKey ?? "").Trim().ToLowerInvariant();
        if (k == "" || k is "none" or "unknown" or "n/a" or "not_visible" or "hidden")
        {
            return ("unknown", "");
        }

        if (k.Contains("copilot", StringComparison.Ordinal))
        {
            return ("new", "Copilot key");
        }

        if (k.Contains("win11", StringComparison.Ordinal) ||
            k.Contains("windows 11", StringComparison.Ordinal) ||
            k.Contains("windows11", StringComparison.Ordinal) ||
            k.Contains("flat", StringComparison.Ordinal) ||
            k.Contains("square", StringComparison.Ordinal))
        {
            return ("new", "Win11 key");
        }

        if (k.Contains("win10", StringComparison.Ordinal) ||
            k.Contains("windows 10", StringComparison.Ordinal) ||
            k.Contains("windows10", StringComparison.Ordinal) ||
            k.Contains("win8", StringComparison.Ordinal) ||
            k.Contains("windows 8", StringComparison.Ordinal) ||
            k.Contains("angled", StringComparison.Ordinal) ||
            k.Contains("slanted", StringComparison.Ordinal) ||
            k.Contains("perspective", StringComparison.Ordinal))
        {
            return ("mid", "Win10 key");
        }

        if (k.Contains("win7", StringComparison.Ordinal) ||
            k.Contains("windows 7", StringComparison.Ordinal) ||
            k.Contains("vista", StringComparison.Ordinal) ||
            k.Contains("xp", StringComparison.Ordinal) ||
            k.Contains("orb", StringComparison.Ordinal) ||
            k.Contains("round", StringComparison.Ordinal) ||
            k.Contains("wavy", StringComparison.Ordinal) ||
            k.Contains("flag", StringComparison.Ordinal))
        {
            return ("old", "Win7/old key");
        }

        return ("unknown", "");
    }

    private static string BuildKeyboardEraCacheKey(Listing ad)
    {
        string id = (ad.Id ?? "").Trim().ToLowerInvariant();
        if (id != "") return "kb|" + id;
        string photo = (ad.Photo ?? "").Trim().ToLowerInvariant();
        return photo != "" ? "kburl|" + photo : "";
    }

    public bool TryGetCachedKeyboardEra(Listing ad, out string era, out string cue, DateTime? utcNowOverride = null)
    {
        era = "";
        cue = "";
        string key = BuildKeyboardEraCacheKey(ad);
        if (key == "")
        {
            return false;
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (cacheLock)
        {
            if (keyboardEraCache.TryGetValue(key, out var entry))
            {
                if (utcNow - entry.CachedAtUtc <= RepostCacheTtl)
                {
                    era = entry.Era;
                    cue = entry.Cue;
                    return true;
                }
                keyboardEraCache.Remove(key);
            }
        }

        return false;
    }

    public void StoreCachedKeyboardEra(Listing ad, string era, string cue, DateTime? utcNowOverride = null)
    {
        string key = BuildKeyboardEraCacheKey(ad);
        if (key == "")
        {
            return;
        }

        DateTime utcNow = utcNowOverride ?? DateTime.UtcNow;
        lock (cacheLock)
        {
            if (keyboardEraCache.Count >= 5000)
            {
                DateTime cutoff = utcNow - RepostCacheTtl;
                foreach (string k in keyboardEraCache.Where(kv => kv.Value.CachedAtUtc < cutoff).Select(kv => kv.Key).ToList())
                {
                    keyboardEraCache.Remove(k);
                }
                if (keyboardEraCache.Count >= 5000)
                {
                    keyboardEraCache.Clear();
                }
            }
            keyboardEraCache[key] = (era, cue, utcNow);
        }
    }

    public static string BuildKeyboardEraPrompt(Listing ad)
    {
        return
            "Inspect the attached laptop photo(s) and look at the bottom row of the keyboard (Windows key and right-side Copilot key).\n" +
            $"Title: {ad.Title}\n" +
            "Classify the key icon into ONE value:\n" +
            "- \"copilot\" if a dedicated Microsoft Copilot key icon is visible\n" +
            "- \"win11\" if the Windows key has the modern flat 4-square grid logo (Windows 11 era, 2021+)\n" +
            "- \"win10\" if the Windows key has the angled/perspective 4-pane logo (Windows 8/10 era)\n" +
            "- \"win7\" if the Windows key has the older wavy flag or round orb logo\n" +
            "- \"none\" if the keyboard or Windows key is not clearly visible\n" +
            "Respond with ONLY valid JSON: {\"keyboard_key\":\"copilot|win11|win10|win7|none\"}";
    }

    public static (string Era, string Cue) ParseKeyboardEraJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return ("unknown", "");
        }

        int start = raw.IndexOf('{');
        int end = raw.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return ClassifyKeyboardKeyToEra(raw);
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw.Substring(start, end - start + 1));
            JsonElement root = doc.RootElement;
            string rawKey = ReadJsonString(root, "keyboard_key");
            if (rawKey == "")
            {
                rawKey = ReadJsonString(root, "key");
            }
            if (rawKey != "")
            {
                return ClassifyKeyboardKeyToEra(rawKey);
            }

            string rawEra = ReadJsonString(root, "era").ToLowerInvariant();
            if (rawEra is "new" or "mid" or "old")
            {
                return (rawEra, ReadJsonString(root, "cue"));
            }
        }
        catch (JsonException)
        {
        }

        return ("unknown", "");
    }

    // Detects Windows laptop era from the keyboard photo (Win11 / Copilot key => era="new"),
    // cached per ad and capped at settings.KeyboardEraDailyLimit per day.
    public async Task<(string Era, string Cue)> DetectLaptopKeyboardEraAsync(
        Listing ad,
        SearchRule rule,
        BotSettings settings,
        bool isOwner = true,
        DateTime? localNowOverride = null,
        Func<string, List<(string MimeType, string Base64)>, Task<string>>? providerOverride = null)
    {
        if (!IsWindowsLaptopCandidate(ad, rule) || HasKnownLaptopAgeInText(ad))
        {
            return ("", "");
        }

        if (TryGetCachedKeyboardEra(ad, out string cachedEra, out string cachedCue))
        {
            ad.LaptopKeyboardEra = cachedEra;
            ad.LaptopKeyboardCue = cachedCue;
            return (cachedEra, cachedCue);
        }

        bool hasPhotos = ad.PhotoUrls.Count > 0 || !string.IsNullOrWhiteSpace(ad.Photo);
        if (!hasPhotos && providerOverride == null)
        {
            return ("", "");
        }

        if (providerOverride == null && !IsReady(settings))
        {
            return ("", "");
        }

        DateTime nowLocal = localNowOverride ?? DateTime.Now;
        DateOnly reservedDate = DateOnly.FromDateTime(nowLocal);
        int dailyCap = Math.Max(0, settings.KeyboardEraDailyLimit);
        int effectiveAiLimit = GetEffectiveDailyLimit(settings, isOwner);

        lock (cacheLock)
        {
            RolloverDayUnlocked(nowLocal);
            if (dailyCap <= 0 || keyboardEraChecksToday >= dailyCap)
            {
                return ("", "");
            }
            if (providerOverride == null && (effectiveAiLimit <= 0 || callsToday >= effectiveAiLimit))
            {
                return ("", "");
            }
            keyboardEraChecksToday++;
            if (providerOverride == null)
            {
                callsToday++;
                callsThisHour++;
            }
        }

        bool succeeded = false;
        try
        {
            List<(string MimeType, string Base64)> images = providerOverride != null
                ? new List<(string, string)>()
                : await DownloadPhotosAsync(ad, MaxKeyboardPhotosToSend);
            if (providerOverride == null && images.Count == 0)
            {
                return ("", "");
            }

            string prompt = BuildKeyboardEraPrompt(ad);
            string rawResponse;
            if (providerOverride != null)
            {
                rawResponse = await providerOverride(prompt, images);
            }
            else
            {
                string provider = settings.AiProvider.ToLowerInvariant();
                string model = string.IsNullOrWhiteSpace(settings.AiModel)
                    ? DefaultModelFor(provider)
                    : settings.AiModel.Trim();
                string apiKey = GetApiKey(provider);
                rawResponse = await CallProviderAsync(provider, apiKey, model, settings.AiBaseUrl, prompt, images, maxTokens: 80);
            }

            if (string.IsNullOrWhiteSpace(rawResponse))
            {
                return ("", "");
            }

            succeeded = true;
            var (era, cue) = ParseKeyboardEraJson(rawResponse);
            StoreCachedKeyboardEra(ad, era, cue);
            ad.LaptopKeyboardEra = era;
            ad.LaptopKeyboardCue = cue;
            return (era, cue);
        }
        catch (Exception ex)
        {
            BotLog.WriteConsoleOnly($"Laptop keyboard era check failed for '{ad.Title}': {ex.Message}");
            return ("", "");
        }
        finally
        {
            if (!succeeded)
            {
                lock (cacheLock)
                {
                    if (usageDate == reservedDate)
                    {
                        if (keyboardEraChecksToday > 0) keyboardEraChecksToday--;
                        if (providerOverride == null)
                        {
                            if (callsToday > 0) callsToday--;
                            if (callsThisHour > 0) callsThisHour--;
                        }
                    }
                }
            }
        }
    }

    private Task<string> CallProviderAsync(
        string provider,
        string apiKey,
        string model,
        string baseUrl,
        string prompt,
        List<(string MimeType, string Base64)> images,
        int maxTokens = 320)
    {
        return provider switch
        {
            "gemini" => CallGeminiAsync(apiKey, model, prompt, images),
            "claude" => CallClaudeAsync(apiKey, model, prompt, images, maxTokens),
            "ollama" => CallOllamaAsync(baseUrl, model, prompt, images),
            "openai" => CallOpenAiCompatibleAsync(
                "https://api.openai.com/v1/chat/completions", apiKey, model, prompt, images, maxTokens),
            "openrouter" => CallOpenAiCompatibleAsync(
                "https://openrouter.ai/api/v1/chat/completions", apiKey, model, prompt, images, maxTokens),
            "groq" => CallOpenAiCompatibleAsync(
                "https://api.groq.com/openai/v1/chat/completions", apiKey, model, prompt, images, maxTokens),
            _ => Task.FromResult("")
        };
    }

    private async Task<List<(string MimeType, string Base64)>> DownloadPhotosAsync(Listing ad, int maxPhotos = MaxPhotosToSend)
    {
        List<(string MimeType, string Base64)> results = new List<(string, string)>();
        List<string> urls = ad.PhotoUrls.Count > 0
            ? ad.PhotoUrls
            : (ad.Photo != "" ? new List<string> { ad.Photo } : new List<string>());

        foreach (string url in urls.Take(Math.Max(1, maxPhotos)))
        {
            try
            {
                using HttpResponseMessage resp = await imageClient.GetAsync(url);
                if (!resp.IsSuccessStatusCode)
                {
                    continue;
                }

                byte[] bytes = await resp.Content.ReadAsByteArrayAsync();
                if (bytes.Length == 0 || bytes.Length > MaxImageBytes)
                {
                    continue;
                }

                string mime = resp.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
                if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    mime = "image/jpeg";
                }

                results.Add((mime, Convert.ToBase64String(bytes)));
            }
            catch
            {
            }
        }

        return results;
    }

    public static string BuildPrompt(
        Listing ad,
        SearchRule rule,
        IReadOnlyList<(bool Good, string Title, double Price)>? feedbackExamples = null)
    {
        string variantNote = ad.TypicalVariantLabel != "" ? $"{ad.TypicalVariantLabel}, " : "";
        string typical = ad.TypicalPrice > 0
            ? $"{Listing.FormatEuro(ad.TypicalPrice)} ({variantNote}{ad.TypicalCount} similar listings)"
            : "unknown";
        string shipStr = ad.Source.Equals("eBay.de", StringComparison.OrdinalIgnoreCase)
            ? (ad.EstimatedShipping > 0 ? $"{Listing.FormatEuro(ad.EstimatedShipping)} (already included in price)" : "included in price")
            : (ad.Source.Equals("Coolblue Tweedekans", StringComparison.OrdinalIgnoreCase)
                ? "€0 (free)"
                : (ad.EstimatedShipping > 0
                    ? Listing.FormatEuro(ad.EstimatedShipping)
                    : (ad.CanShip ? "€6.95" : "€0 (pickup)")));
        string repairStr = ad.EstimatedRepairCost > 0
            ? $" · Repair reserve: −{Listing.FormatEuro(ad.EstimatedRepairCost)}" + (ad.RepairCostSummary != "" ? $" ({ad.RepairCostSummary})" : "")
            : "";
        string batteryStr = ad.BatteryHealthPct > 0
            ? $" · Battery health: {ad.BatteryHealthPct}%" + (ad.BatteryHealthPct < 80 ? " (degraded <80%)" : "")
            : "";
        string maxBuyStr = ad.ComputedMaxBuy > 0
            ? $" · Formula maxBuy: {Listing.FormatEuro(ad.ComputedMaxBuy)}"
            : "";
        string profitStr = ad.EstimatedProfit.HasValue
            ? $" · Grounded est. profit (typical*0.85 - price - ship - repair): {FlipTracker.FormatSignedEuro(ad.EstimatedProfit.Value)}"
            : "";
        string desc = ad.Description.Length > 1200 ? ad.Description.Substring(0, 1200) : ad.Description;

        string intentLine = string.IsNullOrWhiteSpace(rule.Intent)
            ? $"Buyer wants: the actual \"{rule.Query}\" hardware/item itself, NOT accessories, cables, boxes, manuals, games, or unrelated parts.\n"
            : $"Buyer intent: {rule.Intent}\n";

        string auctionInstruction = ad.IsAuction
            ? "IMPORTANT: This is an eBay AUCTION — the listed price is ONLY the current/opening bid (NOT a buy-it-now price) and will climb before closing. NEVER return verdict \"BUY\" on an auction; use \"MAYBE\" (with a realistic max_bid) or \"SKIP\".\n"
            : "";
        string stockInstruction = ad.IsStockPhoto
            ? "Note: Local photo check flagged a likely stock/catalog photo (" + ad.StockPhotoWarning + ") — verify if real seller photos exist and never give BUY if condition is unseen.\n"
            : "";

        StringBuilder fbBlock = new StringBuilder();
        if (feedbackExamples != null && feedbackExamples.Count > 0)
        {
            fbBlock.AppendLine("Past buyer feedback on this search (calibrate match & verdict):");
            foreach (var ex in feedbackExamples)
            {
                string tag = ex.Good ? "GOOD (wanted)" : "JUNK (skip)";
                string p = ex.Price > 0 ? $" ({Listing.FormatEuro(ex.Price)})" : "";
                fbBlock.AppendLine($"- {tag}: \"{ex.Title}\"{p}");
            }
        }

        bool isCar = rule.IsCarRule || ad.CategoryId == 91;
        string carInstruction = isCar
            ? "If a Dutch license plate (kenteken) is visible in any photo or text, include it in \"plate\" (e.g. \"AB-123-C\"), otherwise \"\".\n"
            : "";
        string plateSchema = isCar ? ",\"plate\":\"Dutch plate like AB-123-C or empty\"" : "";

        bool isWinLaptop = IsWindowsLaptopCandidate(ad, rule);
        string laptopCpuRule = (isWinLaptop || Filters.RuleRequiresEighthGenOrNewer(rule))
            ? "LAPTOP CPU RULE: \"8th gen or newer\" strictly means Intel Core i3/i5/i7/i9 8th gen+ (or Core Ultra) or AMD Ryzen. Celeron, Pentium, and Atom (including N4000/N4120/N5000/N5030/N100/N200) NEVER meet it, whatever the release year or keyboard key — NEVER return verdict \"BUY\" when the buyer asks for 8th gen+ and the laptop uses Celeron, Pentium, or Atom. The keyboard-era result must NEVER override a known CPU class.\n"
            : "";
        string keyboardInstruction = laptopCpuRule + (isWinLaptop
            ? "If any photo clearly shows the laptop keyboard's bottom row, identify the Windows/Copilot key icon and set \"keyboard_key\" to \"copilot\" (dedicated Copilot key), \"win11\" (flat 4-square Windows 11 grid), \"win10\" (slanted/angled Windows 8/10 panes), \"win7\" (older wavy/round logo), or \"none\". ONLY when the text omits the CPU class/generation and model year may a flat square Win11 or Copilot key (2021+) be treated as a newer-era hint (and it still never overrides Celeron/Pentium/Atom or an older Core generation).\n"
            : "");
        string keyboardSchema = isWinLaptop ? ",\"keyboard_key\":\"copilot|win11|win10|win7|none\"" : "";

        string underBudgetInstruction = ad.Price > 0 && rule.MaxPrice > 0 && ad.Price <= rule.MaxPrice
            ? $"IMPORTANT PRICE RULE: The asking price ({Listing.FormatEuro(ad.Price)}) is at or under the buyer's configured max budget (€{rule.MaxPrice}). NEVER return verdict \"SKIP\" based on price or resale estimate alone — use \"BUY\" or \"MAYBE\". Only return \"SKIP\" under budget for genuine non-price red flags (scam, wrong product, accessory/empty box, iCloud/BIOS lock, or broken/damaged item on a working search).\n"
            : "";

        return
            "You are grading a Dutch second-hand listing for a repair-and-resell buyer.\n" +
            "First decide if this listing actually matches what the buyer wants (match: true/false). Set match=false for accessories, brackets, cables, empty boxes, games, manuals, wrong products, OR when photos clearly show a different product/model than the title.\n" +
            "Set stock_photo=true if the photos are manufacturer/retailer stock renders, catalog cutouts on white background, or webshop screenshots instead of real seller photos (do NOT give BUY when stock_photo=true).\n" +
            "Also inspect the text AND attached photos for damage (cracked LCD panels, vertical lines, ink bleed, water damage, bent pins, degraded battery <80%, missing parts).\n" +
            "Ground your resale estimate and verdict in the observed Dutch typical market price, formula maxBuy, shipping, and repair reserve below (do not invent inflated retail prices, and do not say BUY if asking price exceeds formula maxBuy).\n" +
            underBudgetInstruction +
            (HardwareLot.Detect(ad.Title, ad.Description) is { } lot
                ? $"{lot.Notice(ad, false)}. Assess each identifiable unit separately. Never compare a lot total with one unit or multiply a guessed single-unit value. If quantity, condition or total cost is unclear, flag it and use MAYBE instead of BUY.\n"
                : "") +
            auctionInstruction +
            stockInstruction +
            carInstruction +
            keyboardInstruction +
            $"Search: {rule.Query} (buyer max budget: €{rule.MaxPrice})\n" +
            intentLine +
            fbBlock +
            $"Title: {ad.Title}\n" +
            $"Price: {ad.PriceText} (Highest bid: {(ad.HighestBid > 0 ? Listing.FormatEuro(ad.HighestBid) : "none")}, Typical: {typical}, Shipping: {shipStr}{repairStr}{batteryStr}{maxBuyStr}{profitStr})\n" +
            $"Condition: {ad.Condition}\n" +
            $"Description:\n{desc}\n\n" +
            "Respond with ONLY valid JSON (no markdown fences) with these exact keys:\n" +
            "{\"match\":true,\"stock_photo\":false,\"type\":\"short item type like monitor|gpu|console|pc|car|accessory|game|part\",\"verdict\":\"BUY|MAYBE|SKIP\",\"reason\":\"max 18 words in English explaining match/damage/value\",\"resale\":\"grounded Dutch resale like €120-150\",\"max_bid\":\"suggested max buy price like €55\",\"opener\":\"1 short natural Dutch message to send seller\"" + plateSchema + keyboardSchema + "}";
    }

    private async Task<string> CallGeminiAsync(
        string apiKey, string model, string prompt, List<(string MimeType, string Base64)> images)
    {
        List<object> parts = new List<object> { new { text = prompt } };
        foreach (var img in images)
        {
            parts.Add(new
            {
                inline_data = new { mime_type = img.MimeType, data = img.Base64 }
            });
        }

        object payload = new
        {
            contents = new[] { new { parts } },
            generationConfig = new { temperature = 0.2, responseMimeType = "application/json" }
        };

        string payloadJson = JsonSerializer.Serialize(payload);
        string url =
            $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";

        HttpResponseMessage? response = null;
        string json;
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Add("x-goog-api-key", apiKey);
                req.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
                response = await aiClient.SendAsync(req);
                if (response.StatusCode == HttpStatusCode.ServiceUnavailable && attempt == 0)
                {
                    response.Dispose();
                    response = null;
                    BotLog.WriteConsoleOnly($"Gemini returned 503 ServiceUnavailable — retrying once in {gemini503RetryDelayMs} ms.");
                    if (gemini503RetryDelayMs > 0)
                    {
                        await Task.Delay(gemini503RetryDelayMs);
                    }
                    continue;
                }
                break;
            }

            response!.EnsureSuccessStatusCode();
            json = await response.Content.ReadAsStringAsync();
        }
        finally
        {
            response?.Dispose();
        }
        using JsonDocument doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("candidates", out JsonElement candidates) ||
            candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0)
        {
            return "";
        }

        if (!candidates[0].TryGetProperty("content", out JsonElement contentEl) ||
            !contentEl.TryGetProperty("parts", out JsonElement partsEl) ||
            partsEl.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        // Skip thinking parts (thought: true) so Gemini 2.5 Flash returns the actual JSON output part
        string fallback = "";
        foreach (JsonElement part in partsEl.EnumerateArray())
        {
            if (!part.TryGetProperty("text", out JsonElement textEl) || textEl.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string text = textEl.GetString() ?? "";
            bool isThought = part.TryGetProperty("thought", out JsonElement thEl) && thEl.ValueKind == JsonValueKind.True;
            if (!isThought && !string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
            if (fallback == "")
            {
                fallback = text;
            }
        }

        return fallback;
    }

    private async Task<string> CallClaudeAsync(
        string apiKey, string model, string prompt, List<(string MimeType, string Base64)> images, int maxTokens)
    {
        List<object> content = new List<object>();
        foreach (var img in images)
        {
            string mime = img.MimeType.ToLowerInvariant() switch
            {
                "image/jpg" => "image/jpeg",
                "image/jpeg" or "image/png" or "image/gif" or "image/webp" => img.MimeType.ToLowerInvariant(),
                _ => ""
            };
            if (mime == "")
            {
                continue;
            }
            content.Add(new
            {
                type = "image",
                source = new { type = "base64", media_type = mime, data = img.Base64 }
            });
        }
        content.Add(new { type = "text", text = prompt });

        object payload = new
        {
            model,
            max_tokens = maxTokens,
            temperature = 0.2,
            messages = new[] { new { role = "user", content } }
        };

        using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages");
        req.Headers.Add("x-api-key", apiKey);
        req.Headers.Add("anthropic-version", "2023-06-01");
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await aiClient.SendAsync(req);
        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync();
        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("content", out JsonElement blocks) && blocks.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement block in blocks.EnumerateArray())
            {
                if (block.ValueKind == JsonValueKind.Object &&
                    block.TryGetProperty("type", out JsonElement typeEl) &&
                    typeEl.ValueKind == JsonValueKind.String &&
                    typeEl.GetString() == "text" &&
                    block.TryGetProperty("text", out JsonElement textEl) &&
                    textEl.ValueKind == JsonValueKind.String)
                {
                    return textEl.GetString() ?? "";
                }
            }
        }
        return "";
    }

    private async Task<string> CallOpenAiCompatibleAsync(
        string endpoint, string apiKey, string model, string prompt, List<(string MimeType, string Base64)> images, int maxTokens)
    {
        List<object> content = new List<object> { new { type = "text", text = prompt } };
        foreach (var img in images)
        {
            content.Add(new
            {
                type = "image_url",
                image_url = new { url = $"data:{img.MimeType};base64,{img.Base64}" }
            });
        }

        object payload = new
        {
            model,
            max_tokens = maxTokens,
            temperature = 0.2,
            messages = new[] { new { role = "user", content } }
        };

        using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await aiClient.SendAsync(req);
        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync();
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString() ?? "";
    }

    private async Task<string> CallOllamaAsync(
        string baseUrl, string model, string prompt, List<(string MimeType, string Base64)> images)
    {
        string endpoint = (string.IsNullOrWhiteSpace(baseUrl) ? "http://localhost:11434" : baseUrl.TrimEnd('/')) + "/api/chat";
        object message = images.Count > 0
            ? new { role = "user", content = prompt, images = images.Select(i => i.Base64).ToArray() }
            : (object)new { role = "user", content = prompt };

        object payload = new
        {
            model,
            stream = false,
            format = "json",
            messages = new[] { message }
        };

        using StringContent body = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await aiClient.PostAsync(endpoint, body);
        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync();
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("message").GetProperty("content").GetString() ?? "";
    }

    public static AiGradeResult? ParseGradeJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        int start = raw.IndexOf('{');
        int end = raw.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }

        string json = raw.Substring(start, end - start + 1);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            bool match = true;
            bool hasMatch = false;
            if (root.TryGetProperty("match", out JsonElement mEl))
            {
                if (mEl.ValueKind == JsonValueKind.True) { match = true; hasMatch = true; }
                else if (mEl.ValueKind == JsonValueKind.False) { match = false; hasMatch = true; }
                else if (mEl.ValueKind == JsonValueKind.String && bool.TryParse(mEl.GetString(), out bool parsedMatch))
                {
                    match = parsedMatch;
                    hasMatch = true;
                }
            }

            string verdict = ReadJsonString(root, "verdict").ToUpperInvariant();
            if (verdict != "BUY" && verdict != "MAYBE" && verdict != "SKIP")
            {
                if (!hasMatch)
                {
                    return null;
                }
                verdict = match ? "MAYBE" : "SKIP";
            }

            bool stockPhoto = false;
            if (root.TryGetProperty("stock_photo", out JsonElement spEl))
            {
                if (spEl.ValueKind == JsonValueKind.True) stockPhoto = true;
                else if (spEl.ValueKind == JsonValueKind.String && bool.TryParse(spEl.GetString(), out bool parsedSp))
                {
                    stockPhoto = parsedSp;
                }
            }

            return new AiGradeResult
            {
                Match = match,
                StockPhoto = stockPhoto,
                ItemType = ReadJsonString(root, "type"),
                Verdict = verdict,
                Reason = ReadJsonString(root, "reason"),
                Resale = ReadJsonString(root, "resale"),
                MaxBid = ReadJsonString(root, "max_bid"),
                Plate = ReadJsonString(root, "plate"),
                Opener = ReadJsonString(root, "opener"),
                KeyboardKey = ReadJsonString(root, "keyboard_key")
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ReadJsonString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement el))
        {
            return "";
        }

        return el.ValueKind switch
        {
            JsonValueKind.String => (el.GetString() ?? "").Trim(),
            JsonValueKind.Number => el.GetRawText().Trim(),
            _ => ""
        };
    }

    private void RolloverDayUnlocked(DateTime nowLocal)
    {
        DateOnly today = DateOnly.FromDateTime(nowLocal);
        if (today != usageDate)
        {
            usageDate = today;
            currentHour = nowLocal.Hour;
            callsToday = 0;
            callsThisHour = 0;
            keyboardEraChecksToday = 0;
        }
        else if (nowLocal.Hour != currentHour)
        {
            currentHour = nowLocal.Hour;
            callsThisHour = 0;
        }
    }
}
