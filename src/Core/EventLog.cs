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
}
