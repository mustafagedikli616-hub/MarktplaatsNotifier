using System.Text.Json;

namespace MarktplaatsNotifier;

public sealed record PendingAlert(Listing Ad, string RuleKey, string ForcedAlert,
    int Failures, DateTime DueUtc, DateTime ExpiresUtc);

public sealed class AlertDeliveryFailedException(string message, Exception? inner = null)
    : Exception(message, inner);

// Per-user delivery failures, independent of feed watermarks. Replayed through the
// normal alert worker so current blocklists, price limits and channel settings apply.
public sealed class AlertRetryQueue
{
    private static readonly int[] Delays = [5, 20, 60, 180, 300];
    private const int Capacity = 256;
    private readonly Dictionary<string, PendingAlert> pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly object sync = new();
    private readonly string path;

    public AlertRetryQueue(string dataDir)
    {
        path = Path.Combine(dataDir, "pending_alerts.json");
        if (!File.Exists(path)) return;
        try
        {
            foreach (var item in JsonSerializer.Deserialize<PendingAlert[]>(File.ReadAllText(path)) ?? [])
            {
                if (item?.Ad != null && !string.IsNullOrWhiteSpace(item.Ad.Id) &&
                    !string.IsNullOrWhiteSpace(item.RuleKey) && item.Failures > 0 &&
                    item.Failures <= Delays.Length && pending.Count < Capacity)
                {
                    pending[item.Ad.Id] = item;
                }
            }
        }
        catch (Exception ex)
        {
            BotLog.Write($"Cannot load pending alerts: {ex.Message}");
        }
    }

    private void Save()
    {
        try
        {
            if (pending.Count == 0)
            {
                File.Delete(path);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(pending.Values));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            BotLog.Write($"Pending alerts retained in memory, disk write failed: {ex.Message}");
        }
    }

    public int Count
    {
        get { lock (sync) return pending.Count; }
    }

    public bool IsCurrent(PendingAlert item)
    {
        lock (sync) return ReferenceEquals(pending.GetValueOrDefault(item.Ad.Id), item);
    }

    public void Complete(string id, PendingAlert? expected = null)
    {
        lock (sync)
        {
            if (expected != null && !IsCurrent(expected)) return;
            if (pending.Remove(id)) Save();
        }
    }

    public IReadOnlyList<PendingAlert> Due(DateTime now)
    {
        lock (sync)
        {
            if (pending.Count == 0) return [];
            bool changed = false;
            foreach (var item in pending.Values.ToArray())
            {
                if (item.ExpiresUtc <= now) changed |= pending.Remove(item.Ad.Id);
            }
            if (changed) Save();
            return pending.Values.Where(item => item.DueUtc <= now).OrderBy(item => item.DueUtc).ToList();
        }
    }

    private bool Schedule(Listing ad, string key, string forced, DateTime now)
    {
        lock (sync)
        {
            PendingAlert? prev = pending.GetValueOrDefault(ad.Id);
            int attempts = prev?.Failures ?? 0;
            DateTime expires = prev?.ExpiresUtc ?? now.AddMinutes(15);
            if (ad.IsAuction && ad.AuctionEndsAtUtc != DateTime.MinValue && ad.AuctionEndsAtUtc < expires)
                expires = ad.AuctionEndsAtUtc;
            if (attempts >= Delays.Length || now.AddSeconds(Delays[attempts]) >= expires)
            {
                Complete(ad.Id);
                return false;
            }
            if (prev == null && pending.Count >= Capacity)
            {
                PendingAlert oldest = pending.Values.MinBy(item => item.ExpiresUtc)!;
                pending.Remove(oldest.Ad.Id);
                BotLog.Write($"Pending alert limit reached, expired {oldest.Ad.Id}");
            }
            var copy = ad.Clone();
            copy.PageDetailsLoaded = false;
            if (copy.IsStockPhoto) copy.PhotoHash = ""; // Repeat the image check after a failed delivery.
            pending[ad.Id] = new PendingAlert(copy, key, forced, attempts + 1,
                now.AddSeconds(Delays[attempts]), expires);
            Save();
            return true;
        }
    }

    public async Task<AlertSendResult> DeliverAsync(Listing ad, string key, string forced,
        Func<Task<AlertSendResult>> send, DateTime? nowOverride = null)
    {
        Exception? error = null;
        try
        {
            var result = await send();
            if (result.AnySucceeded)
            {
                Complete(ad.Id);
                return result;
            }
        }
        catch (Exception ex)
        {
            error = ex;
        }

        bool scheduled = Schedule(ad, key, forced, nowOverride ?? DateTime.UtcNow);
        string outcome = scheduled ? "retry scheduled" : "retry limit reached or listing expired";
        throw new AlertDeliveryFailedException($"Delivery failed for {ad.Id}, {outcome}", error);
    }
}
