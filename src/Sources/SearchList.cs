using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MarktplaatsNotifier;

public class SearchRule
{
    public int Id { get; set; }
    public string Query { get; set; } = "";
    public int MaxPrice { get; set; }
    public string Category { get; set; } = "";
    public int SubCategory { get; set; }
    public string[] SkipWords { get; set; } = Array.Empty<string>();
    public bool Urgent { get; set; }
    public bool Slow { get; set; }
    public bool Defect { get; set; }
    public bool Vinted { get; set; }
    public bool Tweedehands { get; set; }
    public bool Ebay { get; set; }
    public bool EbayAuction { get; set; }
    public int EbayAuctionHours { get; set; }
    public bool Bieden { get; set; }
    public bool Locked { get; set; }
    public int MinPrice { get; set; }
    public int MinSave { get; set; } = -1; // -1 = default price-scaled setting; 0 = disabled; >0 = exact € minimum saving
    public int MaxKm { get; set; }
    public int MaxMileage { get; set; }
    public int MinYear { get; set; }
    public string Fuel { get; set; } = "";
    public string Gearbox { get; set; } = "";
    public bool RequireApk { get; set; }
    public bool RequireNap { get; set; }
    public string Intent { get; set; } = "";

    public string Key => SearchList.MakeKey(Query, Category, SubCategory);
    public string Tier => Urgent ? "urgent" : (Slow ? "slow" : "normal");
    public bool IsCarRule => Category == "91" || MaxMileage > 0 || MinYear > 0 || Fuel != "" || Gearbox != "" || RequireApk || RequireNap;

    // Canonical fingerprint of every filter/behavior field on this rule so edits in searches.txt can be detected reliably.
    public string ContentSignature()
    {
        string skips = SkipWords != null && SkipWords.Length > 0
            ? string.Join(",", SkipWords.Select(w => w.Trim().ToLowerInvariant()).OrderBy(w => w, StringComparer.Ordinal))
            : "";
        return string.Join("|",
            Key.ToLowerInvariant(),
            MaxPrice.ToString(CultureInfo.InvariantCulture),
            MinPrice.ToString(CultureInfo.InvariantCulture),
            MinSave.ToString(CultureInfo.InvariantCulture),
            MaxKm.ToString(CultureInfo.InvariantCulture),
            skips,
            Urgent ? "1" : "0",
            Slow ? "1" : "0",
            Defect ? "1" : "0",
            Vinted ? "1" : "0",
            Tweedehands ? "1" : "0",
            Ebay ? "1" : "0",
            EbayAuction ? "1" : "0",
            EbayAuctionHours.ToString(CultureInfo.InvariantCulture),
            Bieden ? "1" : "0",
            Locked ? "1" : "0",
            MaxMileage.ToString(CultureInfo.InvariantCulture),
            MinYear.ToString(CultureInfo.InvariantCulture),
            (Fuel ?? "").Trim().ToLowerInvariant(),
            (Gearbox ?? "").Trim().ToLowerInvariant(),
            RequireApk ? "1" : "0",
            RequireNap ? "1" : "0",
            (Intent ?? "").Trim().ToLowerInvariant());
    }

    public SearchRule Clone()
    {
        return new SearchRule
        {
            Id = Id,
            Query = Query,
            MaxPrice = MaxPrice,
            Category = Category,
            SubCategory = SubCategory,
            SkipWords = SkipWords != null ? SkipWords.ToArray() : Array.Empty<string>(),
            Urgent = Urgent,
            Slow = Slow,
            Defect = Defect,
            Vinted = Vinted,
            Tweedehands = Tweedehands,
            Ebay = Ebay,
            EbayAuction = EbayAuction,
            EbayAuctionHours = EbayAuctionHours,
            Bieden = Bieden,
            Locked = Locked,
            MinPrice = MinPrice,
            MinSave = MinSave,
            MaxKm = MaxKm,
            MaxMileage = MaxMileage,
            MinYear = MinYear,
            Fuel = Fuel,
            Gearbox = Gearbox,
            RequireApk = RequireApk,
            RequireNap = RequireNap,
            Intent = Intent
        };
    }
}

public class SearchList
{
    private readonly string filePath;
    private readonly object rulesLock = new object();
    private int nextRuleId = 1;

    public Dictionary<string, SearchRule> Rules { get; } =
        new Dictionary<string, SearchRule>(StringComparer.OrdinalIgnoreCase);

    public DateTime LastFileWriteUtc { get; private set; } = DateTime.MinValue;
    public bool LastReloadKeptPrevious { get; private set; } = false;
    private List<string> lastLoadWarnings = new List<string>();

    public List<string> GetLoadWarningsSnapshot()
    {
        lock (rulesLock)
        {
            return new List<string>(lastLoadWarnings);
        }
    }

    public List<string> ConsumeLoadWarnings()
    {
        lock (rulesLock)
        {
            List<string> copy = new List<string>(lastLoadWarnings);
            lastLoadWarnings.Clear();
            return copy;
        }
    }

    public int Count
    {
        get { lock (rulesLock) { return Rules.Count; } }
    }

    public SearchList(string? dataDir = null)
    {
        string dir = dataDir ?? AppFiles.DataDirectory;
        filePath = Path.Combine(dir, "searches.txt");
    }

    public static string MakeKey(string query, string category, int subCategory = 0)
    {
        string q = (query ?? "").Trim();
        string cat = (category ?? "").Trim();
        if (cat == "")
        {
            return q;
        }

        return subCategory > 0 ? $"{q}|{cat}/{subCategory}" : $"{q}|{cat}";
    }

    public bool ContainsKey(string key)
    {
        lock (rulesLock)
        {
            return Rules.ContainsKey(key);
        }
    }

    public bool ContainsQuery(string query, string category = "", int subCategory = 0)
    {
        string key = MakeKey(query, category, subCategory);
        lock (rulesLock)
        {
            return Rules.ContainsKey(key);
        }
    }

    public bool TryGetRule(string keyOrQuery, out SearchRule? rule)
    {
        lock (rulesLock)
        {
            if (Rules.TryGetValue(keyOrQuery, out SearchRule? found))
            {
                rule = found.Clone();
                return true;
            }

            if (!keyOrQuery.Contains('|'))
            {
                foreach (SearchRule candidate in Rules.Values)
                {
                    if (string.Equals(candidate.Query, keyOrQuery, StringComparison.OrdinalIgnoreCase))
                    {
                        rule = candidate.Clone();
                        return true;
                    }
                }
            }

            rule = null;
            return false;
        }
    }

    public List<string> GetKeysSnapshot()
    {
        lock (rulesLock)
        {
            return Rules.Keys.ToList();
        }
    }

    public List<SearchRule> GetRulesSnapshot()
    {
        lock (rulesLock)
        {
            return Rules.Values.Select(r => r.Clone()).ToList();
        }
    }

    // Short deterministic fingerprint of the active ruleset for lifecycle, replay, and attribution logs.
    public string ComputeConfigVersion()
    {
        lock (rulesLock)
        {
            return ComputeConfigVersion(Rules.Values);
        }
    }

    public static string ComputeConfigVersion(IEnumerable<SearchRule> rules)
    {
        string joined = string.Join("\n", rules
            .Select(r => r.ContentSignature())
            .OrderBy(s => s, StringComparer.Ordinal));
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }

    // Parses a searches.txt text snapshot completely in memory (used by offline replay & verification tests).
    public static List<SearchRule> ParseRulesFromText(string content, out List<string> warnings)
    {
        warnings = new List<string>();
        List<SearchRule> parsed = new List<SearchRule>();
        HashSet<string> seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int id = 1;
        string[] lines = (content ?? "").Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line == "" || line.StartsWith('#'))
            {
                continue;
            }
            if (!TryParseLine(line, $"Line {i + 1}: ", out SearchRule? rule, out string err) || rule == null)
            {
                warnings.Add(err);
                continue;
            }
            if (!seenKeys.Add(rule.Key))
            {
                warnings.Add($"Line {i + 1}: Duplicate rule key '{rule.Key}' skipped.");
                continue;
            }
            rule.Id = id++;
            parsed.Add(rule);
        }
        return parsed;
    }

    // Eight budget PC / combo / misplaced-laptop additions (#24, #26, #27).
    public static readonly string[] BudgetPcGapAdditions =
    {
        "ryzen 3600;45;322/343;waterschade,defect,kapot,defekt,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook,koeler;slow,min=15,minsave=0,intent=a working standalone AMD Ryzen 5 3600 desktop CPU (bundles with a motherboard or RAM are welcome)",
        "10400;50;322/343;waterschade,defect,kapot,defekt,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook,10400h,koeler;slow,min=20,minsave=0,intent=a working standalone Intel Core i5-10400 or 10400F desktop CPU (bundles with a motherboard or RAM are welcome)",
        "11400;60;322/343;waterschade,defect,kapot,defekt,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook,11400h,koeler;slow,min=25,minsave=0,intent=a working standalone Intel Core i5-11400 or 11400F desktop CPU (bundles with a motherboard or RAM are welcome)",
        "gtx 1660;100;322/353;waterschade,defect,kapot,defekt,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook,koeler,cooler,waterblok,waterblock;slow,min=35,minsave=0,intent=a working standalone GTX 1660, 1660 Super or 1660 Ti desktop graphics card, not a loose cooler or laptop",
        "rtx 2060;120;322/353;waterschade,defect,kapot,defekt,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook,koeler,cooler,waterblok,waterblock;slow,min=45,minsave=10,intent=a working standalone RTX 2060 or RTX 2060 Super desktop graphics card, not a loose cooler or laptop",
        "rx 6600;120;322/353;waterschade,defect,kapot,defekt,gezocht,onderdelen,lege doos,alleen doos,6600 xt,6600xt,laptop,notebook,mxm,koeler,cooler,waterblok,waterblock;slow,min=45,minsave=10,intent=a working standalone RX 6600 or complete PCIe RX 6600M desktop graphics card (not a bare MXM module, loose cooler or laptop)",
        "5600;150;322/335;waterschade,defect,kapot,defekt,kromme pin,gebogen pin,bent pin,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook,5600 xt,5600xt,rx 5600,5600g,5600h,5600u;slow,min=25,minsave=20,intent=a working AM4 motherboard sold together with an AMD Ryzen 5 5600 or 5600X CPU (optionally with RAM), not a board alone",
        "bundel laptops;150;322/328;gezocht,tassen,hoezen,laders,opladers,waterschade;slow,bieden,min=15,maxkm=50,intent=a bundle or lot of multiple laptops listed in desktops (322/328), ideally business laptops or fixable units"
    };

    public SearchRule? FindById(int id)
    {
        lock (rulesLock)
        {
            foreach (SearchRule rule in Rules.Values)
            {
                if (rule.Id == id)
                {
                    return rule.Clone();
                }
            }

            return null;
        }
    }

    public string Add(string line)
    {
        if (!TryParseLine(line, "", out SearchRule? rule, out string error))
        {
            return "❌ " + error;
        }

        return AddRule(rule!);
    }

    // Optional cap on total rules (0 = unlimited for owner; non-owner users are capped to protect request budget)
    public int MaxRules { get; set; } = 0;

    public string AddRule(SearchRule rule)
    {
        SearchRule copy = rule.Clone();
        if (!TryNormalizeRule(copy, out string validationError))
        {
            return "❌ " + validationError;
        }

        string ruleKey = copy.Key;
        lock (rulesLock)
        {
            if (Rules.ContainsKey(ruleKey))
            {
                string catNote = copy.Category != "" ? $" (cat {copy.Category})" : "";
                return $"⚠️ \"{copy.Query}\"{catNote} is already in your list.";
            }

            if (MaxRules > 0 && Rules.Count >= MaxRules)
            {
                return $"⚠️ Limit reached: max {MaxRules} searches per user. Delete one first via /list.";
            }

            copy.Id = nextRuleId++;
            rule.Id = copy.Id;
            Rules.Add(ruleKey, copy);

            string newLine = FormatLine(copy);
            List<string> lines = File.Exists(filePath)
                ? File.ReadAllLines(filePath).ToList()
                : new List<string>();
            lines.Add(newLine);
            WriteLinesAtomic(lines);
            UpdateFileTimestamp();

            string extra = copy.Urgent ? " 🚨 urgent" : (copy.Slow ? " 🐢 slow" : "");
            return $"✅ Added: {copy.Query} (max €{copy.MaxPrice}){extra}";
        }
    }

    public bool UpdateRule(SearchRule rule) => UpdateRule(rule, out _);

    public bool UpdateRule(SearchRule rule, out string previousKey)
    {
        previousKey = "";
        SearchRule copy = rule.Clone();
        if (!TryNormalizeRule(copy, out _))
        {
            return false;
        }

        string newKey = copy.Key;
        lock (rulesLock)
        {
            SearchRule? existing = null;
            string oldKey = "";
            if (copy.Id > 0)
            {
                foreach (var kv in Rules)
                {
                    if (kv.Value.Id == copy.Id)
                    {
                        oldKey = kv.Key;
                        existing = kv.Value;
                        break;
                    }
                }
            }

            if (existing == null && Rules.TryGetValue(newKey, out SearchRule? byKey))
            {
                oldKey = newKey;
                existing = byKey;
            }

            if (existing == null)
            {
                return false;
            }

            if (!string.Equals(oldKey, newKey, StringComparison.OrdinalIgnoreCase) && Rules.ContainsKey(newKey))
            {
                return false;
            }

            previousKey = oldKey;
            copy.Id = existing.Id;
            rule.Id = existing.Id;
            if (!string.Equals(oldKey, newKey, StringComparison.OrdinalIgnoreCase))
            {
                Rules.Remove(oldKey);
            }
            Rules[newKey] = copy;

            if (File.Exists(filePath))
            {
                List<string> updatedLines = new List<string>();
                bool replaced = false;
                foreach (string fileLine in File.ReadAllLines(filePath))
                {
                    if (!replaced && LineMatchesKey(fileLine, oldKey))
                    {
                        updatedLines.Add(FormatLine(copy));
                        replaced = true;
                    }
                    else
                    {
                        updatedLines.Add(fileLine);
                    }
                }

                if (!replaced)
                {
                    updatedLines.Add(FormatLine(copy));
                }

                WriteLinesAtomic(updatedLines);
                UpdateFileTimestamp();
            }

            return true;
        }
    }

    public string Remove(string searchText, out string removedKey)
    {
        lock (rulesLock)
        {
            removedKey = "";
            SearchRule? existing = null;
            if (!Rules.TryGetValue(searchText, out existing))
            {
                List<SearchRule> matches = Rules.Values
                    .Where(r => string.Equals(r.Query, searchText, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (matches.Count == 1)
                {
                    existing = matches[0];
                }
                else if (matches.Count > 1)
                {
                    string options = string.Join(", ", matches.Select(m => m.Key));
                    return $"⚠️ Multiple searches match \"{searchText}\": {options}. Use /remove query|category or /list to delete by button.";
                }
            }

            if (existing == null)
            {
                return $"❌ \"{searchText}\" is not in your list. Send /list to see your searches.";
            }

            removedKey = existing.Key;
            Rules.Remove(removedKey);

            if (File.Exists(filePath))
            {
                List<string> keptLines = new List<string>();
                foreach (string fileLine in File.ReadAllLines(filePath))
                {
                    if (LineMatchesKey(fileLine, removedKey))
                    {
                        continue;
                    }

                    keptLines.Add(fileLine);
                }

                WriteLinesAtomic(keptLines);
                UpdateFileTimestamp();
            }

            return $"🗑️ Removed: {existing.Query}" + (existing.Category != "" ? $" ({existing.Category})" : "");
        }
    }

    private static bool LineMatchesKey(string fileLine, string targetKey)
    {
        string trimmed = fileLine.TrimStart('\uFEFF').Trim();
        if (trimmed == "" || trimmed.StartsWith("#"))
        {
            return false;
        }

        string[] parts = trimmed.Split(';');
        string q = parts[0].Trim();
        string rawCat = parts.Length > 2 ? parts[2].Trim() : "";
        if (!TryParseCategory(rawCat, out string cat, out int sub, out _))
        {
            return false;
        }

        return string.Equals(MakeKey(q, cat, sub), targetKey, StringComparison.OrdinalIgnoreCase);
    }

    public string ListText()
    {
        lock (rulesLock)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append($"📋 Your searches ({Rules.Count}):\n");
            foreach (SearchRule rule in Rules.Values)
            {
                string urgentTag = rule.Urgent ? " 🚨" : "";
                sb.Append($"\n• {rule.Query} (max €{rule.MaxPrice}){urgentTag}");
            }

            return sb.ToString();
        }
    }

    public string Load()
    {
        lock (rulesLock)
        {
            if (!File.Exists(filePath))
            {
                File.WriteAllText(filePath,
                    "# One search per line: search words;max price;category;skip words;urgent\n# Example: defect monitor;60;322;barst,strepen\n");
            }

            ParseLines(File.ReadAllLines(filePath), out Dictionary<string, SearchRule> parsed, out List<string> errors);
            lastLoadWarnings = errors;
            LastReloadKeptPrevious = false;

            Rules.Clear();
            foreach (SearchRule rule in parsed.Values)
            {
                rule.Id = nextRuleId++;
                Rules.Add(rule.Key, rule);
            }

            UpdateFileTimestamp();
            return "";
        }
    }

    public bool ReloadIfChanged(out string error, out List<string> removedKeys)
    {
        return ReloadIfChanged(out error, out removedKeys, out _);
    }

    public bool ReloadIfChanged(out string error, out List<string> removedKeys, out List<SearchRule> tierChangedRules)
    {
        return ReloadIfChanged(out error, out removedKeys, out tierChangedRules, out _);
    }

    public bool ReloadIfChanged(
        out string error,
        out List<string> removedKeys,
        out List<SearchRule> tierChangedRules,
        out List<SearchRule> addedOrEditedRules)
    {
        error = "";
        removedKeys = new List<string>();
        tierChangedRules = new List<SearchRule>();
        addedOrEditedRules = new List<SearchRule>();

        lock (rulesLock)
        {
            if (!File.Exists(filePath))
            {
                return false;
            }

            DateTime writeUtc = File.GetLastWriteTimeUtc(filePath);
            if (writeUtc <= LastFileWriteUtc)
            {
                return false;
            }

            string[] lines;
            try
            {
                lines = File.ReadAllLines(filePath);
            }
            catch
            {
                return false;
            }

            LastFileWriteUtc = writeUtc;

            ParseLines(lines, out Dictionary<string, SearchRule> parsed, out List<string> errors);
            lastLoadWarnings = errors;

            if (errors.Count > 0 && parsed.Count == 0 && Rules.Count > 0)
            {
                LastReloadKeptPrevious = true;
                error = string.Join("\n", errors);
                return true;
            }

            LastReloadKeptPrevious = false;
            if (errors.Count > 0)
            {
                error = string.Join("\n", errors);
            }

            foreach (string existingKey in Rules.Keys)
            {
                if (!parsed.ContainsKey(existingKey))
                {
                    removedKeys.Add(existingKey);
                }
            }

            Dictionary<string, SearchRule> existingByKey = new Dictionary<string, SearchRule>(StringComparer.OrdinalIgnoreCase);
            foreach (SearchRule existing in Rules.Values)
            {
                existingByKey[existing.Key] = existing;
            }

            Rules.Clear();
            foreach (SearchRule rule in parsed.Values)
            {
                if (existingByKey.TryGetValue(rule.Key, out SearchRule? prev))
                {
                    rule.Id = prev.Id;
                    if (prev.Urgent != rule.Urgent || prev.Slow != rule.Slow)
                    {
                        tierChangedRules.Add(rule.Clone());
                    }
                    if (!string.Equals(prev.ContentSignature(), rule.ContentSignature(), StringComparison.Ordinal))
                    {
                        addedOrEditedRules.Add(rule.Clone());
                    }
                }
                else
                {
                    rule.Id = nextRuleId++;
                    addedOrEditedRules.Add(rule.Clone());
                }

                Rules.Add(rule.Key, rule);
            }

            return true;
        }
    }

    public static string ValidateContent(string content)
    {
        string[] lines = content.Replace("\r\n", "\n").Split('\n');
        ParseLines(lines, out _, out List<string> errors);
        return string.Join("\n", errors);
    }

    private static void ParseLines(
        IEnumerable<string> lines,
        out Dictionary<string, SearchRule> parsed,
        out List<string> errors)
    {
        parsed = new Dictionary<string, SearchRule>(StringComparer.OrdinalIgnoreCase);
        errors = new List<string>();
        int lineNumber = 0;

        foreach (string rawLine in lines)
        {
            lineNumber++;
            string line = lineNumber == 1 ? rawLine.TrimStart('\uFEFF') : rawLine;
            string trimmed = line.Trim();
            if (trimmed == "" || trimmed.StartsWith("#"))
            {
                continue;
            }

            if (!TryParseLine(line, $"Line {lineNumber} in searches.txt: ", out SearchRule? rule, out string error))
            {
                errors.Add(error);
                BotLog.Write($"Warning: skipping invalid line in searches.txt — {error.Replace('\n', ' ')}");
                continue;
            }

            string key = rule!.Key;
            if (parsed.ContainsKey(key))
            {
                BotLog.Write($"Warning: line {lineNumber} in searches.txt duplicates \"{key}\" — skipping duplicate.");
                continue;
            }

            parsed.Add(key, rule);
        }
    }

    private void WriteLinesAtomic(IEnumerable<string> lines)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        string tempPath = filePath + ".tmp";
        File.WriteAllLines(tempPath, lines);
        File.Move(tempPath, filePath, overwrite: true);
    }

    private static bool TryNormalizeRule(SearchRule rule, out string error)
    {
        error = "";
        rule.Query = (rule.Query ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        if (rule.Query == "" || rule.Query.Contains(';') || rule.Query.Contains('|'))
        {
            error = "Search text cannot be empty or contain ';' or '|'.";
            return false;
        }

        if (rule.MaxPrice < 0)
        {
            error = "Max price must be 0 or higher.";
            return false;
        }

        if (rule.MinYear != 0 && (rule.MinYear < 1950 || rule.MinYear > 2035))
        {
            error = "Min year must be 0 (off) or between 1950 and 2035.";
            return false;
        }

        string rawCat = (rule.Category ?? "").Trim();
        if (rawCat != "")
        {
            if (!TryParseCategory(rawCat, out string cat, out int sub, out string catErr))
            {
                error = catErr;
                return false;
            }

            rule.Category = cat;
            if (sub > 0)
            {
                rule.SubCategory = sub;
            }
        }
        else
        {
            rule.Category = "";
            rule.SubCategory = 0;
        }

        if (rule.Urgent)
        {
            rule.Slow = false;
        }
        if (rule.EbayAuction)
        {
            rule.Ebay = true;
            rule.EbayAuctionHours = Math.Clamp(rule.EbayAuctionHours, 0, 168);
        }
        else
        {
            rule.EbayAuctionHours = 0;
        }
        rule.SubCategory = Math.Max(0, rule.SubCategory);
        rule.MinPrice = Math.Max(0, rule.MinPrice);
        rule.MinSave = rule.MinSave < 0 ? -1 : Math.Clamp(rule.MinSave, 0, 500);
        rule.MaxKm = Math.Max(0, rule.MaxKm);
        rule.MaxMileage = Math.Max(0, rule.MaxMileage);
        rule.Fuel = (rule.Fuel ?? "").Replace("\r", "").Replace("\n", "").Replace(";", "").Replace(",", "").Trim().ToLowerInvariant();
        rule.Gearbox = (rule.Gearbox ?? "").Replace("\r", "").Replace("\n", "").Replace(";", "").Replace(",", "").Trim().ToLowerInvariant();
        rule.Intent = (rule.Intent ?? "").Replace("\r", " ").Replace("\n", " ").Replace(";", " ").Trim();
        rule.SkipWords = (rule.SkipWords ?? Array.Empty<string>())
            .Select(w => w.Replace("\r", "").Replace("\n", "").Replace(";", "").Replace(",", "").Trim().ToLowerInvariant())
            .Where(w => w != "")
            .Distinct()
            .ToArray();
        return true;
    }

    private void UpdateFileTimestamp()
    {
        if (File.Exists(filePath))
        {
            LastFileWriteUtc = File.GetLastWriteTimeUtc(filePath);
        }
    }

    public static bool TryParseCategory(string raw, out string category, out int subCategory, out string error)
    {
        category = raw.Trim();
        subCategory = 0;
        error = "";

        if (category == "")
        {
            return true;
        }

        if (category.Contains('/'))
        {
            string[] pieces = category.Split('/');
            if (pieces.Length != 2)
            {
                error = $"\"{raw}\" is not a valid category. Use a number like 322 or 356/2954.";
                return false;
            }

            string mainPart = pieces[0].Trim();
            string subPart = pieces[1].Trim();
            if (mainPart == "" || !int.TryParse(mainPart, NumberStyles.None, CultureInfo.InvariantCulture, out int mainNum) || mainNum <= 0)
            {
                error = $"Include the main category before '/', like 356/2954 (got \"{raw}\").";
                return false;
            }

            if (!int.TryParse(subPart, NumberStyles.None, CultureInfo.InvariantCulture, out subCategory) || subCategory <= 0)
            {
                error = $"\"{subPart}\" is not a valid subcategory. Use numbers, like 356/2954.";
                return false;
            }

            category = mainNum.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        if (!int.TryParse(category, NumberStyles.None, CultureInfo.InvariantCulture, out int catNum) || catNum <= 0)
        {
            error = $"\"{category}\" is not a valid category. Use a number like 322, or leave it out.";
            return false;
        }

        category = catNum.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    private static int FindIntentFlagIndex(string flagsPart)
    {
        int searchFrom = 0;
        while (searchFrom < flagsPart.Length)
        {
            int idx = flagsPart.IndexOf("intent=", searchFrom, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return -1;
            }

            // Must be at start of flagsPart (ignoring whitespace) or immediately after a comma (ignoring whitespace)
            int prev = idx - 1;
            while (prev >= 0 && char.IsWhiteSpace(flagsPart[prev]))
            {
                prev--;
            }

            if (prev < 0 || flagsPart[prev] == ',')
            {
                return idx;
            }

            searchFrom = idx + 7;
        }

        return -1;
    }

    private static bool TryParseLine(string line, string prefix, out SearchRule? rule, out string error)
    {
        rule = null;
        error = "";

        string[] parts = line.Split(';');
        if (parts.Length < 2 || parts[0].Trim() == "")
        {
            error = prefix == ""
                ? "Use: /add search words;max price;category;skip words;urgent\nExample: /add rtx 3070;140;322"
                : $"{prefix}wrong format \"{line}\"\nUse: search words;max price (for example: defect monitor;60)";
            return false;
        }

        string searchText = parts[0].Trim();
        if (searchText.Contains('|'))
        {
            error = $"{prefix}search text cannot contain '|'.";
            return false;
        }

        if (!int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int limit) || limit < 0)
        {
            error = $"{prefix}\"{parts[1].Trim()}\" is not a valid price. Use whole euros (0 or higher), like 140.";
            return false;
        }

        string rawCategory = parts.Length > 2 ? parts[2].Trim() : "";
        if (!TryParseCategory(rawCategory, out string category, out int subCategory, out string catError))
        {
            error = prefix + catError;
            return false;
        }

        string[] skipWords = Array.Empty<string>();
        if (parts.Length > 3)
        {
            skipWords = parts[3]
                .ToLowerInvariant()
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        }

        string flagsPart = parts.Length > 4 ? string.Join(";", parts.Skip(4)) : "";
        string intent = "";
        int intentAt = FindIntentFlagIndex(flagsPart);
        if (intentAt >= 0)
        {
            intent = flagsPart.Substring(intentAt + 7).Trim();
            flagsPart = flagsPart.Substring(0, intentAt);
        }

        string[] rawFlags = flagsPart.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        bool urgent = false;
        bool slow = false;
        bool defect = false;
        bool vinted = false;
        bool tweedehands = false;
        bool ebay = false;
        bool ebayAuction = false;
        int ebayAuctionHours = 0;
        bool bieden = false;
        bool locked = false;
        int minPrice = 0;
        int minSave = -1;
        int maxKm = 0;
        int maxMileage = 0;
        int minYear = 0;
        string fuel = "";
        string gearbox = "";
        bool requireApk = false;
        bool requireNap = false;

        foreach (string rawFlag in rawFlags)
        {
            string f = rawFlag.ToLowerInvariant();
            if (f == "urgent") { urgent = true; slow = false; }
            else if (f == "slow") { if (!urgent) slow = true; }
            else if (f == "normal") { urgent = false; slow = false; }
            else if (f == "defect") { defect = true; }
            else if (f == "vinted") { vinted = true; }
            else if (f == "2dehands") { tweedehands = true; }
            else if (f == "ebay") { ebay = true; }
            else if (f == "auction") { ebayAuction = true; ebay = true; }
            else if (f.StartsWith("auction=", StringComparison.Ordinal))
            {
                string hrsPart = f.Substring(8).TrimEnd('h', 'u').Trim();
                if (!int.TryParse(hrsPart, out ebayAuctionHours) || ebayAuctionHours < 1 || ebayAuctionHours > 168)
                {
                    error = $"{prefix}\"{rawFlag}\" is not a valid auction window. Use e.g. auction or auction=6 (1-168 hours).";
                    return false;
                }
                ebayAuction = true;
                ebay = true;
            }
            else if (f == "bieden") { bieden = true; }
            else if (f == "lock") { locked = true; }
            else if (f == "apk") { requireApk = true; }
            else if (f == "nap") { requireNap = true; }
            else if (f.StartsWith("min=", StringComparison.Ordinal))
            {
                if (!int.TryParse(f.Substring(4).Trim(), out minPrice) || minPrice < 0)
                {
                    error = $"{prefix}\"{rawFlag}\" is not a valid min price. Use e.g. min=25.";
                    return false;
                }
            }
            else if (f.StartsWith("minsave=", StringComparison.Ordinal))
            {
                if (!int.TryParse(f.Substring(8).Trim(), out minSave) || minSave < 0 || minSave > 500)
                {
                    error = $"{prefix}\"{rawFlag}\" is not a valid minsave. Use e.g. minsave=20 or minsave=0.";
                    return false;
                }
            }
            else if (f.StartsWith("maxkm=", StringComparison.Ordinal))
            {
                if (!int.TryParse(f.Substring(6).Trim(), out maxKm) || maxKm <= 0)
                {
                    error = $"{prefix}\"{rawFlag}\" is not a valid maxkm. Use e.g. maxkm=15.";
                    return false;
                }
            }
            else if (f.StartsWith("maxmileage=", StringComparison.Ordinal))
            {
                string numPart = f.Substring(11).Replace(".", "").Replace("km", "").Trim();
                if (!int.TryParse(numPart, out maxMileage) || maxMileage <= 0)
                {
                    error = $"{prefix}\"{rawFlag}\" is not a valid maxmileage. Use e.g. maxmileage=180000.";
                    return false;
                }
            }
            else if (f.StartsWith("minyear=", StringComparison.Ordinal))
            {
                if (!int.TryParse(f.Substring(8).Trim(), out minYear) || minYear < 1950 || minYear > 2035)
                {
                    error = $"{prefix}\"{rawFlag}\" is not a valid minyear. Use e.g. minyear=2012.";
                    return false;
                }
            }
            else if (f.StartsWith("fuel=", StringComparison.Ordinal))
            {
                fuel = f.Substring(5).Trim();
                if (fuel == "")
                {
                    error = $"{prefix}\"{rawFlag}\" is not a valid fuel. Use e.g. fuel=benzine.";
                    return false;
                }
            }
            else if (f.StartsWith("gearbox=", StringComparison.Ordinal))
            {
                gearbox = f.Substring(8).Trim();
                if (gearbox == "")
                {
                    error = $"{prefix}\"{rawFlag}\" is not a valid gearbox. Use e.g. gearbox=handgeschakeld or gearbox=automaat.";
                    return false;
                }
            }
            else
            {
                error = $"{prefix}\"{rawFlag}\" is not valid. Use urgent, normal, slow, defect, vinted, 2dehands, ebay, auction, auction=N, bieden, lock, apk, nap, min=N, minsave=N, maxkm=N, maxmileage=N, minyear=N, fuel=..., gearbox=..., intent=..., or leave it out.";
                return false;
            }
        }

        rule = new SearchRule
        {
            Query = searchText,
            MaxPrice = limit,
            Category = category,
            SubCategory = subCategory,
            SkipWords = skipWords,
            Urgent = urgent,
            Slow = slow && !urgent,
            Defect = defect,
            Vinted = vinted,
            Tweedehands = tweedehands,
            Ebay = ebay,
            EbayAuction = ebayAuction,
            EbayAuctionHours = ebayAuctionHours,
            Bieden = bieden,
            Locked = locked,
            MinPrice = minPrice,
            MinSave = minSave,
            MaxKm = maxKm,
            MaxMileage = maxMileage,
            MinYear = minYear,
            Fuel = fuel,
            Gearbox = gearbox,
            RequireApk = requireApk,
            RequireNap = requireNap,
            Intent = intent
        };
        return true;
    }

    private static string FormatLine(SearchRule rule)
    {
        string categoryPart = rule.Category;
        if (rule.Category != "" && rule.SubCategory != 0)
        {
            categoryPart += $"/{rule.SubCategory}";
        }

        string skipPart = string.Join(",", rule.SkipWords);
        List<string> flagList = new List<string>();
        if (rule.Urgent) flagList.Add("urgent");
        else if (rule.Slow) flagList.Add("slow");
        if (rule.Defect) flagList.Add("defect");
        if (rule.Vinted) flagList.Add("vinted");
        if (rule.Tweedehands) flagList.Add("2dehands");
        if (rule.Ebay && !rule.EbayAuction) flagList.Add("ebay");
        if (rule.EbayAuction) flagList.Add(rule.EbayAuctionHours > 0 ? $"auction={rule.EbayAuctionHours}" : "auction");
        if (rule.Bieden) flagList.Add("bieden");
        if (rule.Locked) flagList.Add("lock");
        if (rule.RequireApk) flagList.Add("apk");
        if (rule.RequireNap) flagList.Add("nap");
        if (rule.MinPrice > 0) flagList.Add($"min={rule.MinPrice}");
        if (rule.MinSave >= 0) flagList.Add($"minsave={rule.MinSave}");
        if (rule.MaxKm > 0) flagList.Add($"maxkm={rule.MaxKm}");
        if (rule.MaxMileage > 0) flagList.Add($"maxmileage={rule.MaxMileage}");
        if (rule.MinYear > 0) flagList.Add($"minyear={rule.MinYear}");
        if (!string.IsNullOrWhiteSpace(rule.Fuel)) flagList.Add($"fuel={rule.Fuel}");
        if (!string.IsNullOrWhiteSpace(rule.Gearbox)) flagList.Add($"gearbox={rule.Gearbox}");
        if (!string.IsNullOrWhiteSpace(rule.Intent)) flagList.Add($"intent={rule.Intent.Replace(";", " ").Trim()}");
        if (flagList.Count > 0)
        {
            return $"{rule.Query};{rule.MaxPrice};{categoryPart};{skipPart};{string.Join(",", flagList)}";
        }

        if (skipPart != "")
        {
            return $"{rule.Query};{rule.MaxPrice};{categoryPart};{skipPart}";
        }

        if (categoryPart != "")
        {
            return $"{rule.Query};{rule.MaxPrice};{categoryPart}";
        }

        return $"{rule.Query};{rule.MaxPrice}";
    }
}
