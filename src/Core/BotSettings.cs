using System.Text.Json;
using System.Text.Json.Serialization;

namespace MarktplaatsNotifier;

public class BotSettings
{
    public const int DefaultMaxSearchesPerNonOwner = 25;
    public const int DefaultNonOwnerMaxRequestsPerHour = 60;
    public const int DefaultNonOwnerSharedAiDailyLimit = 25;

    public string Language { get; set; } = "en";
    public int PickupKm { get; set; } = 25;
    public bool QuietNightsEnabled { get; set; } = true;
    public int NightStartHour { get; set; } = 23;
    public int NightEndHour { get; set; } = 7;
    public bool SkipLikelyBusinesses { get; set; } = false;
    public bool SkipHighDescriptionPrice { get; set; } = true;
    public bool FastCategoryMode { get; set; } = true;
    public bool EnableTweakers { get; set; } = false;
    public bool EnableTweedehands { get; set; } = true;
    public bool EnableCoolblue { get; set; } = true;
    public bool EnableVinted { get; set; } = false;
    public bool VintedNlBeOnly { get; set; } = true;
    public bool EnableEbay { get; set; } = true;
    public bool MorningDigestEnabled { get; set; } = true;
    public int MorningDigestHour { get; set; } = 7;

    // Weekly tune-up & budget awareness
    public bool WeeklyTuneUpEnabled { get; set; } = true;
    public bool AutoApplyPrices { get; set; } = false;
    public bool WeeklyAiAliases { get; set; } = true;
    public bool BudgetEnabled { get; set; } = false;
    public double BudgetEuros { get; set; } = 0;
    public int MinSavingEuros { get; set; } = 40;

    // Marktplaats single-lane pacing ceiling (~720 req/hr = ~5s between requests; 403 auto-halving protects against blocks)
    public int MarktplaatsMaxRequestsPerHour { get; set; } = 720;

    // AI photo + description grader settings (Gemini recommended: free tier + high limits)
    public bool AiEnabled { get; set; } = false;
    public string AiProvider { get; set; } = "gemini";
    public string AiModel { get; set; } = "gemini-3.5-flash-lite";
    public string AiBaseUrl { get; set; } = "http://localhost:11434";
    public int AiDailyLimit { get; set; } = 300;
    public int KeyboardEraDailyLimit { get; set; } = 60;
    public bool AiAutoSkip { get; set; } = false;

    [JsonIgnore]
    public string FilePath { get; set; } = AppFiles.PathFor("settings.json");

    [JsonIgnore]
    public bool IsDutch => string.Equals(Language, "nl", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsBudgetActive => BudgetEnabled || BudgetEuros > 0;

    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        WriteIndented = true
    };

    private readonly object fileLock = new object();

    public static BotSettings Load(string? dataDir = null)
    {
        string path = Path.Combine(dataDir ?? AppFiles.DataDirectory, "settings.json");
        if (!File.Exists(path))
        {
            BotSettings defaults = new BotSettings { FilePath = path };
            string? envProvider = Environment.GetEnvironmentVariable("AI_PROVIDER");
            if (!string.IsNullOrWhiteSpace(envProvider))
            {
                defaults.AiProvider = envProvider.Trim().ToLowerInvariant();
                defaults.AiModel = AiGrader.DefaultModelFor(defaults.AiProvider);
                defaults.AiEnabled = true;
            }

            string? envModel = Environment.GetEnvironmentVariable("AI_MODEL");
            if (!string.IsNullOrWhiteSpace(envModel))
            {
                defaults.AiModel = envModel.Trim();
            }

            defaults.Save();
            return defaults;
        }

        try
        {
            string json = File.ReadAllText(path);
            BotSettings? loaded = JsonSerializer.Deserialize<BotSettings>(json);
            if (loaded != null)
            {
                loaded.FilePath = path;
                loaded.Clamp();
                return loaded;
            }
        }
        catch (Exception ex)
        {
            BotLog.Write($"Couldn't read settings.json ({ex.Message}), using defaults.");
        }

        return new BotSettings { FilePath = path };
    }

    public void ReloadFromDisk()
    {
        lock (fileLock)
        {
            if (!File.Exists(FilePath))
            {
                return;
            }

            try
            {
                BotSettings? loaded = JsonSerializer.Deserialize<BotSettings>(File.ReadAllText(FilePath));
                if (loaded == null)
                {
                    return;
                }

                Language = loaded.Language;
                PickupKm = loaded.PickupKm;
                QuietNightsEnabled = loaded.QuietNightsEnabled;
                NightStartHour = loaded.NightStartHour;
                NightEndHour = loaded.NightEndHour;
                SkipLikelyBusinesses = loaded.SkipLikelyBusinesses;
                SkipHighDescriptionPrice = loaded.SkipHighDescriptionPrice;
                FastCategoryMode = loaded.FastCategoryMode;
                EnableTweakers = loaded.EnableTweakers;
                EnableTweedehands = loaded.EnableTweedehands;
                EnableCoolblue = loaded.EnableCoolblue;
                EnableVinted = loaded.EnableVinted;
                VintedNlBeOnly = loaded.VintedNlBeOnly;
                EnableEbay = loaded.EnableEbay;
                MorningDigestEnabled = loaded.MorningDigestEnabled;
                MorningDigestHour = loaded.MorningDigestHour;
                WeeklyTuneUpEnabled = loaded.WeeklyTuneUpEnabled;
                AutoApplyPrices = loaded.AutoApplyPrices;
                WeeklyAiAliases = loaded.WeeklyAiAliases;
                BudgetEnabled = loaded.BudgetEnabled || loaded.BudgetEuros > 0;
                BudgetEuros = loaded.BudgetEuros;
                MarktplaatsMaxRequestsPerHour = loaded.MarktplaatsMaxRequestsPerHour;
                AiEnabled = loaded.AiEnabled;
                AiProvider = loaded.AiProvider;
                AiModel = loaded.AiModel;
                AiBaseUrl = loaded.AiBaseUrl;
                AiDailyLimit = loaded.AiDailyLimit;
                KeyboardEraDailyLimit = loaded.KeyboardEraDailyLimit;
                AiAutoSkip = loaded.AiAutoSkip;
                Clamp();
            }
            catch
            {
            }
        }
    }

    public void Save()
    {
        lock (fileLock)
        {
            Clamp();
            string? dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string tempPath = FilePath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(tempPath, FilePath, overwrite: true);
        }
    }

    private void Clamp()
    {
        Language = string.Equals(Language, "nl", StringComparison.OrdinalIgnoreCase) ? "nl" : "en";
        PickupKm = Math.Clamp(PickupKm, 0, 500);
        NightStartHour = Math.Clamp(NightStartHour, 0, 23);
        NightEndHour = Math.Clamp(NightEndHour, 0, 23);
        MorningDigestHour = Math.Clamp(MorningDigestHour, 0, 23);
        BudgetEuros = double.IsFinite(BudgetEuros) ? Math.Max(0, Math.Round(BudgetEuros, 2)) : 0;
        if (BudgetEuros > 0)
        {
            BudgetEnabled = true;
        }
        MarktplaatsMaxRequestsPerHour = Math.Clamp(MarktplaatsMaxRequestsPerHour, 60, 1200);
        AiDailyLimit = Math.Clamp(AiDailyLimit, 1, 2000);
        KeyboardEraDailyLimit = Math.Clamp(KeyboardEraDailyLimit, 0, 500);
        if (string.IsNullOrWhiteSpace(AiProvider))
        {
            AiProvider = "gemini";
        }
        if (string.IsNullOrWhiteSpace(AiModel))
        {
            AiModel = AiGrader.DefaultModelFor(AiProvider);
        }
        if (string.IsNullOrWhiteSpace(AiBaseUrl))
        {
            AiBaseUrl = "http://localhost:11434";
        }
    }
}
