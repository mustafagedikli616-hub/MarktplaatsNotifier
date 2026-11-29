namespace MarktplaatsNotifier;

public class WatermarkData
{
    public Dictionary<string, long> Categories { get; set; } = new();
    public Dictionary<string, Dictionary<string, long>> Searches { get; set; } = new();
}
