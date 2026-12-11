using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

// Reads hints.txt and finds repair tips + estimated repair costs (€) for a listing.
// A line in hints.txt looks like: words;hint;question to ask the seller;estimated cost in euro (optional)
public class RepairHint
{
    public string[] Words { get; set; } = Array.Empty<string>();
    public string Text { get; set; } = "";
    public string Question { get; set; } = "";
    public int EstimatedCost { get; set; } = 0;
}

public class RepairHints
{
    private static readonly char[] ClauseSeparators = { '.', ',', '!', '?', '\n', '\r', ';', ':' };

    private static readonly Regex NegationBeforeWord = new Regex(
        @"\b(?:geen|zonder|niet|nooit)\s+(?:(?:enkele|enige|zichtbare)\s+|[\p{L}\d]+\s+of\s+)?$",
        RegexOptions.Compiled);

    private readonly List<RepairHint> rules = new List<RepairHint>();
    private readonly object syncLock = new object();
    private readonly string? customDataDir;
    private DateTime lastFileWriteUtc = DateTime.MinValue;

    public RepairHints(string? dataDir = null)
    {
        customDataDir = dataDir;
    }

    private string HintsFilePath => string.IsNullOrWhiteSpace(customDataDir)
        ? AppFiles.PathFor("hints.txt")
        : Path.Combine(customDataDir, "hints.txt");

    public int Count
    {
        get { lock (syncLock) { return rules.Count; } }
    }

    // Used the first time, when hints.txt doesn't exist yet
    private static readonly string[] DefaultLines =
    {
        "# Repair hints: words;hint;question to ask the seller;estimated repair cost in euro (optional)",
        "# Words are separated by commas. Use + when ALL parts must be there, like: ps5+geen beeld",
        "# Rules are checked from top to bottom. The first rule gives the tip/question; distinct fault costs are subtracted from est. profit.",
        "scherm is gebroken,scherm gebroken,gebroken scherm,barst,glas kapot;💡 Broken screen: for monitors and TVs a new panel usually costs more than it's worth, for phones check the price of a new screen first;Is er achter de barst nog beeld te zien?;90",
        "ps5+geen beeld,playstation+geen beeld,xbox+geen beeld;💡 Console without picture: often the HDMI port or the HDMI chip;Kun je een foto sturen van de HDMI-poort?;45",
        "hdmi poort,hdmi-poort,hdmi kapot,hdmi defect;💡 Broken HDMI port: needs hot air to replace, check the photos for bent pins;Kun je een foto sturen van de HDMI-poort?;40",
        "geen beeld+geluid,zwart scherm+geluid,donker scherm+geluid;💡 Sound but no picture: usually the backlight or the power board;Als je met een zaklamp op het scherm schijnt, zie je dan iets?;35",
        "geen beeld,zwart scherm,blijft zwart;💡 No picture: try another cable, then test the backlight with a flashlight;Hoor je geluid, of brandt er een lampje?;40",
        "stickdrift,stick drift;💡 Stick drift: swap the stick module (through-hole soldering), cheap part;Werken alle knoppen en het opladen nog?;12",
        "oververhit,te heet,wordt heet;💡 Overheating: often dried thermal paste or a dusty fan;Hoe lang blijft hij aan voordat hij uitvalt?;10",
        "laadt niet,laad niet,oplaadpoort,oplaad poort;💡 Not charging: often the charging port or the battery, cheap parts;Heb je een andere kabel en lader geprobeerd?;25",
        "gaat niet aan,gaat niet meer aan,start niet,doet niets,geen stroom;💡 Dead: check the charger first, then the battery or the power board;Hoe lang heeft hij ongebruikt gelegen, en brandt er een lampje als je hem aansluit?;45",
        "bootloop,blijft opnieuw opstarten,herstart steeds,blijft hangen;💡 Keeps restarting: can be software (reset) or the main board;Heb je een fabrieksreset geprobeerd?;25",
        "knippert,flikkert,flikkering;💡 Flickering: try another cable first, then the backlight or the power board;Gebeurt het ook met een andere kabel?;30",
        "accu kapot,accu slecht,accu defect,batterij kapot,batterij slecht,batterij defect;💡 Bad battery: usually an easy, cheap swap;Werkt hij wel als hij aan de lader zit?;35",
        "geen signaal,no signal;💡 \"No signal\": often the cable or the source, sometimes the main board;Heb je hem met een andere kabel en een ander apparaat geprobeerd?;25",
        "ventilator+lawaai,maakt lawaai,veel herrie;💡 Loud fan: usually dust, clean it and use new thermal paste;Is hij ooit schoongemaakt?;15"
    };

    public void Load()
    {
        string filePath = HintsFilePath;
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (!File.Exists(filePath))
        {
            File.WriteAllLines(filePath, DefaultLines);
        }

        List<RepairHint> loaded = new List<RepairHint>();
        foreach (string line in File.ReadAllLines(filePath))
        {
            string trimmed = line.Trim();
            if (trimmed == "" || trimmed.StartsWith("#"))
            {
                continue;
            }

            string[] parts = line.Split(';', 4);
            if (parts.Length < 2)
            {
                continue;
            }

            string[] words = parts[0].ToLowerInvariant().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                continue;
            }

            int cost;
            if (parts.Length > 3 && !string.IsNullOrWhiteSpace(parts[3]))
            {
                string rawCost = parts[3].Trim().Replace("€", "").Replace("−", "").Replace("-", "").Trim();
                cost = int.TryParse(rawCost, out int parsedCost) && parsedCost >= 0 ? parsedCost : InferDefaultRepairCost(words);
            }
            else
            {
                // Older 3-column hints.txt lines still get sensible built-in repair estimates until overridden with ;cost or ;0
                cost = InferDefaultRepairCost(words);
            }

            RepairHint rule = new RepairHint
            {
                Words = words,
                Text = parts[1].Trim(),
                Question = parts.Length > 2 ? parts[2].Trim() : "",
                EstimatedCost = cost
            };

            loaded.Add(rule);
        }

        lock (syncLock)
        {
            rules.Clear();
            rules.AddRange(loaded);
            lastFileWriteUtc = File.GetLastWriteTimeUtc(filePath);
        }
    }

    private static int InferDefaultRepairCost(string[] words)
    {
        string joined = string.Join(",", words);
        if (joined.Contains("scherm gebroken") || joined.Contains("gebroken scherm") || joined.Contains("barst") || joined.Contains("glas kapot")) return 90;
        if (joined.Contains("ps5+geen beeld") || joined.Contains("xbox+geen beeld") || joined.Contains("playstation+geen beeld")) return 45;
        if (joined.Contains("hdmi")) return 40;
        if (joined.Contains("geen beeld+geluid") || joined.Contains("zwart scherm+geluid")) return 35;
        if (joined.Contains("geen beeld") || joined.Contains("zwart scherm")) return 40;
        if (joined.Contains("stickdrift") || joined.Contains("stick drift")) return 12;
        if (joined.Contains("oververhit") || joined.Contains("te heet")) return 10;
        if (joined.Contains("laadt niet") || joined.Contains("oplaadpoort")) return 25;
        if (joined.Contains("gaat niet aan") || joined.Contains("start niet") || joined.Contains("geen stroom")) return 45;
        if (joined.Contains("bootloop") || joined.Contains("herstart")) return 25;
        if (joined.Contains("knippert") || joined.Contains("flikkert")) return 30;
        if (joined.Contains("accu") || joined.Contains("batterij")) return 35;
        if (joined.Contains("geen signaal") || joined.Contains("no signal")) return 25;
        if (joined.Contains("ventilator") || joined.Contains("lawaai")) return 15;
        return 0;
    }

    private static string ClassifyFaultGroup(RepairHint rule)
    {
        string joined = string.Join(",", rule.Words);
        if (joined.Contains("barst") || joined.Contains("scherm gebroken") || joined.Contains("gebroken scherm") || joined.Contains("glas kapot")) return "screen";
        if (joined.Contains("hdmi") || joined.Contains("ps5+geen beeld") || joined.Contains("xbox+geen beeld") || joined.Contains("playstation+geen beeld")) return "display_or_hdmi";
        if (joined.Contains("geen beeld") || joined.Contains("zwart scherm") || joined.Contains("blijft zwart") || joined.Contains("geen signaal") || joined.Contains("no signal") || joined.Contains("knippert") || joined.Contains("flikkert")) return "display_or_hdmi";
        if (joined.Contains("accu") || joined.Contains("batterij")) return "battery";
        if (joined.Contains("oververhit") || joined.Contains("te heet") || joined.Contains("ventilator") || joined.Contains("lawaai")) return "cooling";
        if (joined.Contains("gaat niet aan") || joined.Contains("start niet") || joined.Contains("geen stroom") || joined.Contains("laadt niet") || joined.Contains("oplaadpoort")) return "power";
        if (joined.Contains("stickdrift") || joined.Contains("stick drift")) return "stick";
        if (joined.Contains("bootloop") || joined.Contains("herstart")) return "boot";
        return joined;
    }

    public bool ReloadIfChanged()
    {
        string filePath = HintsFilePath;
        if (!File.Exists(filePath))
        {
            return false;
        }

        DateTime writeUtc = File.GetLastWriteTimeUtc(filePath);
        lock (syncLock)
        {
            if (writeUtc <= lastFileWriteUtc)
            {
                return false;
            }
        }

        try
        {
            Load();
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    // Gives back the first rule that fits the text, or null if none fits
    public RepairHint? Find(string text)
    {
        List<RepairHint> all = FindAll(text);
        return all.Count > 0 ? all[0] : null;
    }

    // Returns all matching repair hint rules (deduplicated per fault group so overlapping rules like
    // "geen beeld+geluid" and "geen beeld" never double-count repair cost).
    public List<RepairHint> FindAll(string text)
    {
        List<RepairHint> matched = new List<RepairHint>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return matched;
        }

        string lowerText = text.ToLowerInvariant();
        List<RepairHint> snapshot;
        lock (syncLock)
        {
            snapshot = rules.ToList();
        }

        HashSet<string> seenGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (RepairHint rule in snapshot)
        {
            if (!MatchesRule(lowerText, rule))
            {
                continue;
            }

            string group = ClassifyFaultGroup(rule);
            if (seenGroups.Add(group))
            {
                matched.Add(rule);
            }
        }

        return matched;
    }

    public int EstimateRepairCost(string text, out List<RepairHint> matched, out bool includesBattery)
    {
        matched = FindAll(text);
        includesBattery = false;
        int total = 0;
        foreach (RepairHint hint in matched)
        {
            if (ClassifyFaultGroup(hint) == "battery")
            {
                includesBattery = true;
            }
            if (hint.EstimatedCost > 0)
            {
                total += hint.EstimatedCost;
            }
        }
        return total;
    }

    private static bool MatchesRule(string lowerText, RepairHint rule)
    {
        foreach (string option in rule.Words)
        {
            // "geen beeld+geluid" means: "geen beeld" AND "geluid" must both be there
            bool allFound = true;
            foreach (string part in option.Split('+'))
            {
                if (!HasWord(lowerText, part.Trim()))
                {
                    allFound = false;
                    break;
                }
            }

            if (allFound)
            {
                return true;
            }
        }

        return false;
    }

    // True if the word is in the text with clean word boundaries, not followed by -vrij/-loos,
    // and not right after a whole-word negation ("geen", "zonder", "niet", "nooit").
    private static bool HasWord(string text, string word)
    {
        if (word == "")
        {
            return false;
        }

        string[] clauses = text.Split(ClauseSeparators, StringSplitOptions.RemoveEmptyEntries);
        foreach (string clause in clauses)
        {
            int index = clause.IndexOf(word, StringComparison.Ordinal);
            while (index >= 0)
            {
                int end = index + word.Length;
                bool startOk = index == 0 || !char.IsLetterOrDigit(clause[index - 1]);
                string after = end < clause.Length ? clause.Substring(end) : "";
                bool isPositiveSuffix = after.StartsWith("vrij", StringComparison.Ordinal) ||
                                        after.StartsWith("loos", StringComparison.Ordinal) ||
                                        after.StartsWith("loze", StringComparison.Ordinal);

                if (startOk && !isPositiveSuffix)
                {
                    string before = clause.Substring(0, index);
                    if (!NegationBeforeWord.IsMatch(before))
                    {
                        return true;
                    }
                }

                index = clause.IndexOf(word, index + 1, StringComparison.Ordinal);
            }
        }

        return false;
    }
}
