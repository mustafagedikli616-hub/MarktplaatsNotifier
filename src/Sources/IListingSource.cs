namespace MarktplaatsNotifier;

// Unified plugin interface for external listing sources (uniform health/status reporting & easy drop-in expansion).
public interface IListingSource
{
    string Name { get; }
    bool IsEnabledFor(BotSettings settings);
    string HealthSummary { get; }
}
