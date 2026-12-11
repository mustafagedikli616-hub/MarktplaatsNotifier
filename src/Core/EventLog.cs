using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MarktplaatsNotifier;

// Writes one JSON line per event to <dataDir>/events/yyyy-MM-dd.jsonl
// Event types: "sent", "skipped", "request", "feedback"
public static class EventLog
{
    private static readonly object WriteLock = new object();
    private static string folder = "";
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        WriteIndented = false
    };

    public static void Init(string dataDir, int keepDays = 30)
    {
        lock (WriteLock)
        {
            folder = Path.Combine(dataDir, "events");
            Directory.CreateDirectory(folder);
            feedbackCacheTime = DateTime.MinValue;
            feedbackCacheDays = 0;
            feedbackCache = new();
            CleanupUnlocked(keepDays);
        }
    }

    public static void Write(string type, object data)
    {
        if (string.IsNullOrEmpty(folder))
        {
            return;
        }

        try
        {
            string line = JsonSerializer.Serialize(new
            {
                t = DateTime.UtcNow.ToString("o"),
                type,
                data
            }, JsonOptions);

            lock (WriteLock)
            {
                if (string.IsNullOrEmpty(folder))
                {
                    return;
                }

                string file = Path.Combine(folder, $"{DateTime.Now:yyyy-MM-dd}.jsonl");
                File.AppendAllText(file, line + "\n");
            }
        }
        catch (Exception ex)
        {
            // Logging must never crash the bot
            BotLog.Write($"EventLog write failed: {ex.Message}");
        }
    }

    // Other users' chat ids are hashed so the export never contains real ids
    public static string HashUser(string chatId)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes("mn-events-" + chatId));
        return Convert.ToHexString(hash)[..10];
    }

    public static void Cleanup(int keepDays)
    {
        lock (WriteLock)
        {
            CleanupUnlocked(keepDays);
        }
    }

    private static void CleanupUnlocked(int keepDays)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
        {
            return;
        }

        try
        {
            DateTime cutoff = DateTime.Now.Date.AddDays(-keepDays);
            foreach (string file in Directory.GetFiles(folder, "*.jsonl"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (DateTime.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime day) && day < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception ex)
        {
            BotLog.Write($"EventLog cleanup failed: {ex.Message}");
        }
    }

    // Zips the last N days of event files; returns the zip path (caller deletes it after sending)
    public static string ExportZip(int days)
    {
        days = Math.Clamp(days, 1, 365);
        DateTime baseDate = DateTime.Now.Date;
        string suffix = Guid.NewGuid().ToString("N")[..8];
        string zipPath = Path.Combine(Path.GetTempPath(), $"events_{DateTime.Now:yyyyMMdd_HHmmss}_{suffix}.zip");
        List<string> filesToZip = new List<string>();
        lock (WriteLock)
        {
            if (!string.IsNullOrEmpty(folder))
            {
                for (int i = 0; i < days; i++)
                {
                    string file = Path.Combine(folder, $"{baseDate.AddDays(-i):yyyy-MM-dd}.jsonl");
                    if (File.Exists(file))
                    {
                        filesToZip.Add(file);
                    }
                }
            }
        }

        using ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (string file in filesToZip)
        {
            try
            {
                using FileStream fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                ZipArchiveEntry entry = zip.CreateEntry(Path.GetFileName(file), CompressionLevel.Optimal);
                using Stream entryStream = entry.Open();
                fs.CopyTo(entryStream);
            }
            catch
            {
            }
        }
        return zipPath;
    }

    public record EventRecord(DateTime TimestampUtc, string Type, JsonElement Data);

    // Reads recent event records across the last N days (cloning JsonElements so caller can inspect them safely)
    public static List<EventRecord> ReadRecent(int days)
    {
        List<EventRecord> records = new List<EventRecord>();
        days = Math.Clamp(days, 1, 60);
        DateTime baseDate = DateTime.Now.Date;
        string? dir;
        lock (WriteLock)
        {
            dir = folder;
        }
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            return records;
        }

        for (int i = days - 1; i >= 0; i--)
        {
            string file = Path.Combine(dir, $"{baseDate.AddDays(-i):yyyy-MM-dd}.jsonl");
            if (!File.Exists(file))
            {
                continue;
            }

            try
            {
                using FileStream fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using StreamReader sr = new StreamReader(fs, Encoding.UTF8);
                string? line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    try
                    {
                        using JsonDocument doc = JsonDocument.Parse(line);
                        JsonElement root = doc.RootElement;
                        string type = root.TryGetProperty("type", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String
                            ? tEl.GetString() ?? ""
                            : "";
                        if (type == "" || !root.TryGetProperty("data", out JsonElement dataEl))
                        {
                            continue;
                        }

                        DateTime ts = DateTime.UtcNow;
                        if (root.TryGetProperty("t", out JsonElement tsEl) && tsEl.ValueKind == JsonValueKind.String &&
                            DateTime.TryParse(tsEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out DateTime parsedTs))
                        {
                            ts = parsedTs;
                        }

                        records.Add(new EventRecord(ts, type, dataEl.Clone()));
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        return records;
    }

    // Looks up metadata for a previously sent alert ID from recent JSONL logs (fallback for feedback buttons after restart).
    // Scans files newest-first and pre-filters raw lines before JSON parsing so Telegram callbacks never stall.
    public static (string Title, string Search, double Price, int Category, string Source)? FindRecentSent(
        string itemId, int days = 14, string? userHash = null)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return null;
        }

        days = Math.Clamp(days, 1, 60);
        DateTime baseDate = DateTime.Now.Date;
        string? dir;
        lock (WriteLock)
        {
            dir = folder;
        }
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            return null;
        }

        for (int i = 0; i < days; i++)
        {
            string file = Path.Combine(dir, $"{baseDate.AddDays(-i):yyyy-MM-dd}.jsonl");
            if (!File.Exists(file))
            {
                continue;
            }

            List<string> lines = new List<string>();
            try
            {
                using FileStream fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using StreamReader sr = new StreamReader(fs, Encoding.UTF8);
                string? l;
                while ((l = sr.ReadLine()) != null)
                {
                    if (l.Length > 0 &&
                        l.Contains("\"sent\"", StringComparison.Ordinal) &&
                        l.Contains(itemId, StringComparison.OrdinalIgnoreCase))
                    {
                        lines.Add(l);
                    }
                }
            }
            catch
            {
                continue;
            }

            for (int j = lines.Count - 1; j >= 0; j--)
            {
                string line = lines[j];
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(line);
                    JsonElement root = doc.RootElement;
                    if (!root.TryGetProperty("type", out JsonElement tEl) ||
                        tEl.ValueKind != JsonValueKind.String ||
                        !string.Equals(tEl.GetString(), "sent", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (!root.TryGetProperty("data", out JsonElement dataEl))
                    {
                        continue;
                    }

                    string id = ReadStr(dataEl, "id");
                    if (!id.Equals(itemId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(userHash))
                    {
                        string evUser = ReadStr(dataEl, "user");
                        if (evUser != "" && !evUser.Equals(userHash, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                    }

                    return (
                        ReadStr(dataEl, "title"),
                        ReadStr(dataEl, "search"),
                        ReadDouble(dataEl, "price"),
                        ReadInt(dataEl, "category"),
                        ReadStr(dataEl, "source")
                    );
                }
                catch
                {
                }
            }
        }

        return null;
    }

    private static readonly object FeedbackRefreshLock = new object();
    private static DateTime feedbackCacheTime = DateTime.MinValue;
    private static int feedbackCacheDays = 0;
    private static List<(string UserHash, string Search, bool Good, string Title, double Price)> feedbackCache = new();

    public static void InvalidateFeedbackCache()
    {
        lock (WriteLock)
        {
            feedbackCacheTime = DateTime.MinValue;
        }
    }

    // Streams only raw lines containing "feedback" so 30 days of logs load in milliseconds without blocking EventLog.Write
    private static List<(string UserHash, string Search, bool Good, string Title, double Price)> LoadRecentFeedbackStreaming(int days)
    {
        List<(string UserHash, string Search, bool Good, string Title, double Price)> loaded = new();
        days = Math.Clamp(days, 1, 60);
        DateTime baseDate = DateTime.Now.Date;
        string? dir;
        lock (WriteLock)
        {
            dir = folder;
        }
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            return loaded;
        }

        for (int i = 0; i < days; i++)
        {
            string file = Path.Combine(dir, $"{baseDate.AddDays(-i):yyyy-MM-dd}.jsonl");
            if (!File.Exists(file))
            {
                continue;
            }

            List<string> dayMatches = new List<string>();
            try
            {
                using FileStream fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using StreamReader sr = new StreamReader(fs, Encoding.UTF8);
                string? line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (line.Length > 0 && line.Contains("\"feedback\"", StringComparison.Ordinal))
                    {
                        dayMatches.Add(line);
                    }
                }
            }
            catch
            {
                continue;
            }

            for (int j = dayMatches.Count - 1; j >= 0; j--)
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(dayMatches[j]);
                    JsonElement root = doc.RootElement;
                    if (!root.TryGetProperty("type", out JsonElement tEl) ||
                        tEl.ValueKind != JsonValueKind.String ||
                        !string.Equals(tEl.GetString(), "feedback", StringComparison.Ordinal) ||
                        !root.TryGetProperty("data", out JsonElement dataEl))
                    {
                        continue;
                    }

                    string s = ReadStr(dataEl, "search");
                    string t = ReadStr(dataEl, "title");
                    string vote = ReadStr(dataEl, "vote");
                    double p = ReadDouble(dataEl, "price");
                    string uHash = ReadStr(dataEl, "user");
                    if (s == "" || t == "")
                    {
                        continue;
                    }

                    loaded.Add((uHash, s, vote.Equals("good", StringComparison.OrdinalIgnoreCase), t, p));
                }
                catch
                {
                }
            }
        }

        return loaded;
    }

    // Returns recent 👍/👎 examples for a search so AiGrader can use few-shot learning
    public static List<(bool Good, string Title, double Price)> GetFeedbackExamples(
        string searchQuery,
        int maxGood = 3,
        int maxBad = 3,
        int days = 30,
        string? userHash = null)
    {
        List<(string UserHash, string Search, bool Good, string Title, double Price)> snapshot;
        bool needsRefresh;
        lock (WriteLock)
        {
            needsRefresh = DateTime.UtcNow - feedbackCacheTime > TimeSpan.FromMinutes(10) || days > feedbackCacheDays;
            snapshot = feedbackCache;
        }

        if (needsRefresh)
        {
            lock (FeedbackRefreshLock)
            {
                bool stillNeeds;
                lock (WriteLock)
                {
                    stillNeeds = DateTime.UtcNow - feedbackCacheTime > TimeSpan.FromMinutes(10) || days > feedbackCacheDays;
                    snapshot = feedbackCache;
                }

                if (stillNeeds)
                {
                    int loadDays = Math.Max(days, 30);
                    var loaded = LoadRecentFeedbackStreaming(loadDays);
                    lock (WriteLock)
                    {
                        feedbackCache = loaded;
                        feedbackCacheTime = DateTime.UtcNow;
                        feedbackCacheDays = loadDays;
                        snapshot = loaded;
                    }
                }
            }
        }

        string baseQuery = searchQuery.Contains('|')
            ? searchQuery.Substring(0, searchQuery.IndexOf('|'))
            : searchQuery;

        List<(bool Good, string Title, double Price)> result = new();
        int goodCount = 0;
        int badCount = 0;
        HashSet<string> seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in snapshot)
        {
            if (!string.IsNullOrEmpty(userHash) && item.UserHash != "" &&
                !item.UserHash.Equals(userHash, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string itemBase = item.Search.Contains('|')
                ? item.Search.Substring(0, item.Search.IndexOf('|'))
                : item.Search;
            if (!item.Search.Equals(searchQuery, StringComparison.OrdinalIgnoreCase) &&
                !itemBase.Equals(baseQuery, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!seenTitles.Add(item.Title))
            {
                continue;
            }

            if (item.Good && goodCount < maxGood)
            {
                result.Add((true, item.Title, item.Price));
                goodCount++;
            }
            else if (!item.Good && badCount < maxBad)
            {
                result.Add((false, item.Title, item.Price));
                badCount++;
            }

            if (goodCount >= maxGood && badCount >= maxBad)
            {
                break;
            }
        }

        return result;
    }

    public static string ReadStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out JsonElement p) && p.ValueKind == JsonValueKind.String ? (p.GetString() ?? "").Trim() : "";

    public static double ReadDouble(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out JsonElement p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out double v) ? v : 0;

    public static int ReadInt(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out JsonElement p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v) ? v : 0;
}
