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
            Cleanup(keepDays);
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
        string suffix = Guid.NewGuid().ToString("N")[..8];
        string zipPath = Path.Combine(Path.GetTempPath(), $"events_{DateTime.Now:yyyyMMdd_HHmmss}_{suffix}.zip");
        lock (WriteLock)
        {
            using ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            if (!string.IsNullOrEmpty(folder))
            {
                for (int i = 0; i < days; i++)
                {
                    string file = Path.Combine(folder, $"{DateTime.Now.AddDays(-i):yyyy-MM-dd}.jsonl");
                    if (File.Exists(file))
                    {
                        zip.CreateEntryFromFile(file, Path.GetFileName(file), CompressionLevel.Optimal);
                    }
                }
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
        List<string> lines = new List<string>();

        lock (WriteLock)
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                return records;
            }

            for (int i = days - 1; i >= 0; i--)
            {
                string file = Path.Combine(folder, $"{DateTime.Now.AddDays(-i):yyyy-MM-dd}.jsonl");
                if (!File.Exists(file))
                {
                    continue;
                }

                try
                {
                    lines.AddRange(File.ReadAllLines(file));
                }
                catch
                {
                }
            }
        }

        foreach (string line in lines)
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
                if (root.TryGetProperty("t", out JsonElement tsEl) && tsEl.ValueKind == JsonValueKind.String)
                {
                    DateTime.TryParse(tsEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out ts);
                }

                records.Add(new EventRecord(ts, type, dataEl.Clone()));
            }
            catch
            {
            }
        }

        return records;
    }

    // Looks up metadata for a previously sent alert ID from recent JSONL logs (fallback for feedback buttons after restart).
    // Scans files newest-first and pre-filters raw lines before JSON parsing so Telegram callbacks never stall.
    public static (string Title, string Search, double Price, int Category, string Source)? FindRecentSent(string itemId, int days = 14)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return null;
        }

        days = Math.Clamp(days, 1, 60);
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
            string file = Path.Combine(dir, $"{DateTime.Now.AddDays(-i):yyyy-MM-dd}.jsonl");
            if (!File.Exists(file))
            {
                continue;
            }

            string[] lines;
            try
            {
                lock (WriteLock)
                {
                    lines = File.ReadAllLines(file);
                }
            }
            catch
            {
                continue;
            }

            for (int j = lines.Length - 1; j >= 0; j--)
            {
                string line = lines[j];
                if (line.Length == 0 ||
                    !line.Contains("\"sent\"", StringComparison.Ordinal) ||
                    !line.Contains(itemId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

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

    private static DateTime feedbackCacheTime = DateTime.MinValue;
    private static List<(string Search, bool Good, string Title, double Price)> feedbackCache = new();

    public static void InvalidateFeedbackCache()
    {
        lock (WriteLock)
        {
            feedbackCacheTime = DateTime.MinValue;
        }
    }

    // Returns recent 👍/👎 examples for a search so AiGrader can use few-shot learning
    public static List<(bool Good, string Title, double Price)> GetFeedbackExamples(
        string searchQuery,
        int maxGood = 3,
        int maxBad = 3,
        int days = 30)
    {
        List<(string Search, bool Good, string Title, double Price)> snapshot;
        bool needsRefresh;
        lock (WriteLock)
        {
            needsRefresh = DateTime.Now - feedbackCacheTime > TimeSpan.FromMinutes(10);
            snapshot = feedbackCache;
        }

        if (needsRefresh)
        {
            List<EventRecord> recs = ReadRecent(days);
            List<(string Search, bool Good, string Title, double Price)> loaded = new();
            for (int i = recs.Count - 1; i >= 0; i--)
            {
                if (recs[i].Type != "feedback")
                {
                    continue;
                }

                string s = ReadStr(recs[i].Data, "search");
                string t = ReadStr(recs[i].Data, "title");
                string vote = ReadStr(recs[i].Data, "vote");
                double p = ReadDouble(recs[i].Data, "price");
                if (s == "" || t == "")
                {
                    continue;
                }

                loaded.Add((s, vote.Equals("good", StringComparison.OrdinalIgnoreCase), t, p));
            }

            lock (WriteLock)
            {
                feedbackCache = loaded;
                feedbackCacheTime = DateTime.Now;
                snapshot = loaded;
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
