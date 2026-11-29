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
    private static string folder = "events";
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        WriteIndented = false
    };

    public static void Init(string dataDir, int keepDays = 30)
    {
        folder = Path.Combine(dataDir, "events");
        Directory.CreateDirectory(folder);
        Cleanup(keepDays);
    }

    public static void Write(string type, object data)
    {
        try
        {
            string line = JsonSerializer.Serialize(new
            {
                t = DateTime.UtcNow.ToString("o"),
                type,
                data
            }, JsonOptions);

            string file = Path.Combine(folder, $"{DateTime.Now:yyyy-MM-dd}.jsonl");
            lock (WriteLock)
            {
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
        try
        {
            DateTime cutoff = DateTime.Now.Date.AddDays(-keepDays);
            foreach (string file in Directory.GetFiles(folder, "*.jsonl"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (DateTime.TryParse(name, out DateTime day) && day < cutoff)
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
        string zipPath = Path.Combine(Path.GetTempPath(), $"events_{DateTime.Now:yyyyMMdd_HHmmss}.zip");
        lock (WriteLock)
        {
            using ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            for (int i = 0; i < days; i++)
            {
                string file = Path.Combine(folder, $"{DateTime.Now.AddDays(-i):yyyy-MM-dd}.jsonl");
                if (File.Exists(file))
                {
                    zip.CreateEntryFromFile(file, Path.GetFileName(file), CompressionLevel.Optimal);
                }
            }
        }
        return zipPath;
    }
}
