using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace MarktplaatsNotifier;

public class CrashInfo
{
    public DateTime OccurredAt { get; set; } = DateTime.Now;
    public string Source { get; set; } = "";
    public string ExceptionType { get; set; } = "";
    public string Message { get; set; } = "";
    public string Location { get; set; } = "";
}

// Writes unhandled crash details to disk and formats a one-time Telegram alert on the next restart.
public static class CrashReporter
{
    private static readonly object FileLock = new object();

    public static void RecordCrash(string dataDir, Exception ex, string source, bool markPendingRestartAlert = true)
    {
        try
        {
            Directory.CreateDirectory(dataDir);
            string location = ExtractLocation(ex);
            CrashInfo info = new CrashInfo
            {
                OccurredAt = DateTime.Now,
                Source = source,
                ExceptionType = ex.GetType().FullName ?? ex.GetType().Name,
                Message = ex.Message,
                Location = location
            };

            string logPath = Path.Combine(dataDir, "crash.log");
            string pendingPath = Path.Combine(dataDir, "pending_crash.json");
            StringBuilder logEntry = new StringBuilder();
            logEntry.AppendLine($"=== CRASH {info.OccurredAt:yyyy-MM-dd HH:mm:ss} ({source}) ===");
            logEntry.AppendLine($"{info.ExceptionType}: {info.Message}");
            if (location != "")
            {
                logEntry.AppendLine($"At: {location}");
            }
            logEntry.AppendLine(ex.ToString());
            logEntry.AppendLine();

            lock (FileLock)
            {
                File.AppendAllText(logPath, logEntry.ToString());
                if (markPendingRestartAlert)
                {
                    string tmp = pendingPath + ".tmp";
                    File.WriteAllText(tmp, JsonSerializer.Serialize(info));
                    File.Move(tmp, pendingPath, overwrite: true);
                }
            }
        }
        catch
        {
        }
    }

    public static string? PeekPendingCrashHtml(string dataDir)
    {
        string pendingPath = Path.Combine(dataDir, "pending_crash.json");
        try
        {
            CrashInfo? info;
            lock (FileLock)
            {
                if (!File.Exists(pendingPath))
                {
                    return null;
                }

                string json = File.ReadAllText(pendingPath);
                info = JsonSerializer.Deserialize<CrashInfo>(json);
            }

            if (info == null)
            {
                return null;
            }

            string msgText = info.Message ?? "";
            if (msgText.Length > 1500)
            {
                msgText = msgText.Substring(0, 1500) + "…";
            }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("💥 <b>Bot restarted after a crash</b>");
            sb.AppendLine($"🕒 {info.OccurredAt:yyyy-MM-dd HH:mm:ss} ({System.Net.WebUtility.HtmlEncode(info.Source)})");
            sb.AppendLine($"❌ <code>{System.Net.WebUtility.HtmlEncode(info.ExceptionType)}</code>: {System.Net.WebUtility.HtmlEncode(msgText)}");
            if (!string.IsNullOrWhiteSpace(info.Location))
            {
                sb.AppendLine($"📍 <code>{System.Net.WebUtility.HtmlEncode(info.Location)}</code>");
            }
            sb.Append("Full trace saved to <code>crash.log</code>.");
            return sb.ToString();
        }
        catch
        {
            return null;
        }
    }

    public static void ClearPendingCrash(string dataDir)
    {
        string pendingPath = Path.Combine(dataDir, "pending_crash.json");
        try
        {
            lock (FileLock)
            {
                if (File.Exists(pendingPath))
                {
                    File.Delete(pendingPath);
                }
            }
        }
        catch
        {
        }
    }

    public static string? ConsumePendingCrashHtml(string dataDir)
    {
        string? html = PeekPendingCrashHtml(dataDir);
        if (html != null)
        {
            ClearPendingCrash(dataDir);
        }
        return html;
    }

    public static string ExtractLocation(Exception ex)
    {
        try
        {
            StackTrace st = new StackTrace(ex, fNeedFileInfo: true);
            StackFrame[]? frames = st.GetFrames();
            if (frames != null)
            {
                // Prefer the first frame that has file & line info
                foreach (StackFrame frame in frames)
                {
                    string? file = frame.GetFileName();
                    int line = frame.GetFileLineNumber();
                    if (!string.IsNullOrEmpty(file) && line > 0)
                    {
                        string method = frame.GetMethod()?.Name ?? "";
                        return $"{Path.GetFileName(file)}:{line}" + (method != "" ? $" ({method})" : "");
                    }
                }

                if (frames.Length > 0)
                {
                    var m = frames[0].GetMethod();
                    if (m != null)
                    {
                        return $"{m.DeclaringType?.Name}.{m.Name}";
                    }
                }
            }
        }
        catch
        {
        }

        return "";
    }
}
