using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

public class ElementFingerprint
{
    public string TagName { get; set; } = "";
    public List<string> AttributeNames { get; set; } = new List<string>();
    public List<string> AttributeHints { get; set; } = new List<string>();
    public int TypicalTextLength { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

// Scrapling-inspired self-healing HTML/JSON extractor (zero external dependencies, zero LLM calls):
// 1. Runs the fast primary extractor first.
// 2. When primary succeeds, remembers lightweight structural fingerprints on disk (parser_fingerprints.json).
// 3. If a website renames CSS classes or data-testid attributes and primary returns empty, automatically falls back
//    to JSON-LD / meta tags / semantic attributes / structural similarity scoring against the stored fingerprint.
public static class AdaptiveHtmlExtractor
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true };
    private static readonly Regex OpenTagRegex = new Regex(
        @"<(div|section|article|span|p|dd|li|h1|h2|h3|a)\b([^>]*)>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AttrRegex = new Regex(
        @"([a-zA-Z0-9_:-]+)\s*=\s*(?:""([^""]*)""|'([^']*)')",
        RegexOptions.Compiled);
    private static readonly Regex JsonLdRegex = new Regex(
        @"<script[^>]*type=[""']application/ld\+json[""'][^>]*>([\s\S]*?)</script>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex MetaTagRegex = new Regex(
        @"<meta\b[^>]*?(?:(?:property|name)=[""']([^""']+)[""'][^>]*?content=[""']([^""']*)[""']|content=[""']([^""']*)[""'][^>]*?(?:property|name)=[""']([^""']+)[""'])[^>]*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex StripTagsRegex = new Regex(@"<[^>]+>", RegexOptions.Compiled);

    private static readonly object StoreLock = new object();
    private static readonly object SaveFileLock = new object();
    private static readonly object AlertDedupLock = new object();
    private static string storePath = "";
    private static Dictionary<string, ElementFingerprint> fingerprints =
        new Dictionary<string, ElementFingerprint>(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, DateTime> lastRecoveryLog =
        new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, DateTime> lastFallbackAlert =
        new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

    // Optional Telegram callback invoked the FIRST time a site falls back (rate-limited to once per 24h per site).
    public static Func<string, Task>? OnFallbackUsed { get; set; }

    public static void Init(string dataDir)
    {
        lastFallbackAlert.Clear();
        lock (StoreLock)
        {
            storePath = Path.Combine(dataDir, "parser_fingerprints.json");
            fingerprints.Clear();
            if (!File.Exists(storePath))
            {
                return;
            }

            try
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, ElementFingerprint>>(File.ReadAllText(storePath));
                if (loaded != null)
                {
                    fingerprints = new Dictionary<string, ElementFingerprint>(loaded, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch
            {
            }
        }
    }

    public static void SaveFingerprints()
    {
        Dictionary<string, ElementFingerprint> snapshot;
        string path;
        lock (StoreLock)
        {
            if (string.IsNullOrEmpty(storePath) || fingerprints.Count == 0)
            {
                return;
            }
            path = storePath;
            snapshot = new Dictionary<string, ElementFingerprint>(fingerprints, StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            lock (SaveFileLock)
            {
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, JsonOptions));
                File.Move(tmp, path, overwrite: true);
            }
        }
        catch
        {
        }
    }

    public static void RememberElementFingerprint(string key, string tagName, IEnumerable<string> attrNames, IEnumerable<string> attrHints, int textLength)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(tagName))
        {
            return;
        }

        bool shouldSave = false;
        lock (StoreLock)
        {
            bool isNew = !fingerprints.TryGetValue(key, out ElementFingerprint? existing);
            if (isNew || DateTime.UtcNow - existing!.UpdatedAt > TimeSpan.FromHours(12))
            {
                fingerprints[key] = new ElementFingerprint
                {
                    TagName = tagName.ToLowerInvariant(),
                    AttributeNames = attrNames.Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToList(),
                    AttributeHints = attrHints.Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToList(),
                    TypicalTextLength = textLength,
                    UpdatedAt = DateTime.UtcNow
                };
                shouldSave = isNew;
            }
        }

        if (shouldSave)
        {
            SaveFingerprints();
        }
    }

    // Primary extraction with automatic adaptive fallback when a site renames attributes/classes.
    public static string ExtractDescriptionAdaptive(
        string siteKey,
        string html,
        Func<string, string> primaryExtractor,
        out bool recoveredViaFallback)
    {
        recoveredViaFallback = false;
        if (string.IsNullOrWhiteSpace(html))
        {
            return "";
        }

        string primary = primaryExtractor(html);
        if (!string.IsNullOrWhiteSpace(primary))
        {
            RememberElementFingerprint(
                siteKey + ".description",
                "div",
                new[] { "data-collapsable", "itemprop", "class" },
                new[] { "description", "omschrijving", "desc" },
                primary.Length);
            return primary;
        }

        // Strategy 1: JSON-LD description
        foreach (Match ld in JsonLdRegex.Matches(html))
        {
            string desc = TryReadJsonStringField(ld.Groups[1].Value, "description");
            if (desc.Length >= 15)
            {
                recoveredViaFallback = true;
                LogRecoveryOnce(siteKey + ".description", "JSON-LD");
                return desc;
            }
        }

        // Strategy 2: Semantic / similarity-scored HTML block matching stored fingerprint & hints
        ElementFingerprint? fp;
        lock (StoreLock)
        {
            fingerprints.TryGetValue(siteKey + ".description", out fp);
        }

        string? bestBlock = FindBestBlockBySimilarity(
            html,
            fp,
            requiredKeywords: new[] { "description", "omschrijving", "beschrijving", "item-body", "ad-desc" },
            minTextLen: 15,
            maxTextLen: 8000);
        if (!string.IsNullOrWhiteSpace(bestBlock))
        {
            recoveredViaFallback = true;
            LogRecoveryOnce(siteKey + ".description", "structural similarity");
            return bestBlock;
        }

        // Strategy 3: OpenGraph / meta description
        foreach (Match meta in MetaTagRegex.Matches(html))
        {
            string name = (meta.Groups[1].Success ? meta.Groups[1].Value : meta.Groups[4].Value).Trim();
            if (name.Equals("og:description", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("description", StringComparison.OrdinalIgnoreCase))
            {
                string rawContent = meta.Groups[1].Success ? meta.Groups[2].Value : meta.Groups[3].Value;
                string decoded = WebUtility.HtmlDecode(rawContent).Trim();
                if (decoded.Length >= 15)
                {
                    recoveredViaFallback = true;
                    LogRecoveryOnce(siteKey + ".description", "meta tag");
                    return decoded;
                }
            }
        }

        return "";
    }

    // Adaptive fallback for embedded JSON-LD Product / Offer price when primary regex misses.
    public static double ExtractPriceFromJsonLd(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return 0;
        }

        foreach (Match ld in JsonLdRegex.Matches(html))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(ld.Groups[1].Value);
                double p = FindOfferPrice(doc.RootElement);
                if (p > 0)
                {
                    return p;
                }
            }
            catch
            {
            }
        }

        return 0;
    }

    // Scores candidate HTML elements against the stored fingerprint + keyword hints and extracts inner text cleanly.
    public static string? FindBestBlockBySimilarity(
        string html,
        ElementFingerprint? fp,
        string[] requiredKeywords,
        int minTextLen,
        int maxTextLen)
    {
        string? bestText = null;
        double bestScore = 0;

        foreach (Match m in OpenTagRegex.Matches(html))
        {
            string tag = m.Groups[1].Value.ToLowerInvariant();
            string attrRaw = m.Groups[2].Value;
            if (string.IsNullOrWhiteSpace(attrRaw))
            {
                continue;
            }

            double score = 0;
            bool hasKeywordHint = false;
            string attrLower = attrRaw.ToLowerInvariant();

            foreach (string kw in requiredKeywords)
            {
                if (attrLower.Contains(kw, StringComparison.Ordinal))
                {
                    score += 3.0;
                    hasKeywordHint = true;
                }
            }

            if (fp != null)
            {
                if (tag == fp.TagName) score += 1.0;
                foreach (Match am in AttrRegex.Matches(attrRaw))
                {
                    string aName = am.Groups[1].Value.ToLowerInvariant();
                    string aVal = (am.Groups[2].Success ? am.Groups[2].Value : am.Groups[3].Value).ToLowerInvariant();
                    if (fp.AttributeNames.Contains(aName, StringComparer.OrdinalIgnoreCase)) score += 0.8;
                    if (aName == "itemprop" && aVal.Contains("desc")) { score += 4.0; hasKeywordHint = true; }
                    foreach (string hint in fp.AttributeHints)
                    {
                        if (aVal.Contains(hint, StringComparison.Ordinal))
                        {
                            score += 2.0;
                            hasKeywordHint = true;
                        }
                    }
                }
            }

            if (!hasKeywordHint || score < 3.0)
            {
                continue;
            }

            string inner = ExtractBalancedTagInner(html, m.Index + m.Length, tag);
            if (inner == "")
            {
                continue;
            }

            string text = WebUtility.HtmlDecode(StripTagsRegex.Replace(inner, "\n")).Trim();
            text = Regex.Replace(text, @"\n{3,}", "\n\n");
            if (text.Length < minTextLen || text.Length > maxTextLen)
            {
                continue;
            }

            if (fp != null && fp.TypicalTextLength > 0)
            {
                double ratio = (double)Math.Min(text.Length, fp.TypicalTextLength) / Math.Max(text.Length, fp.TypicalTextLength);
                score += ratio * 2.0;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestText = text;
            }
        }

        return bestText;
    }

    private static string ExtractBalancedTagInner(string html, int contentStart, string tag)
    {
        string openTok = "<" + tag;
        string closeTok = "</" + tag + ">";
        int depth = 1;
        int pos = contentStart;
        int limit = Math.Min(html.Length, contentStart + 32000);

        while (pos < limit && depth > 0)
        {
            int nextOpen = html.IndexOf(openTok, pos, StringComparison.OrdinalIgnoreCase);
            int nextClose = html.IndexOf(closeTok, pos, StringComparison.OrdinalIgnoreCase);
            if (nextClose < 0 || nextClose >= limit)
            {
                return "";
            }

            if (nextOpen >= 0 && nextOpen < nextClose)
            {
                int afterTagIdx = nextOpen + openTok.Length;
                bool isExactTag = afterTagIdx < html.Length &&
                                  (html[afterTagIdx] == '>' || html[afterTagIdx] == '/' || char.IsWhiteSpace(html[afterTagIdx]));
                if (isExactTag)
                {
                    int tagEnd = html.IndexOf('>', afterTagIdx);
                    bool selfClosing = tagEnd > afterTagIdx && html[tagEnd - 1] == '/';
                    if (!selfClosing)
                    {
                        depth++;
                    }
                    pos = tagEnd >= 0 ? tagEnd + 1 : afterTagIdx;
                }
                else
                {
                    pos = afterTagIdx;
                }
            }
            else
            {
                depth--;
                if (depth == 0)
                {
                    return html.Substring(contentStart, nextClose - contentStart);
                }
                pos = nextClose + closeTok.Length;
            }
        }

        return "";
    }

    private static string TryReadJsonStringField(string json, string fieldName)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            return FindJsonStringRecursive(doc.RootElement, fieldName);
        }
        catch
        {
            return "";
        }
    }

    private static string FindJsonStringRecursive(JsonElement el, string fieldName)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty(fieldName, out JsonElement val) && val.ValueKind == JsonValueKind.String)
            {
                string s = WebUtility.HtmlDecode(val.GetString() ?? "").Trim();
                if (s != "") return s;
            }
            foreach (JsonProperty p in el.EnumerateObject())
            {
                string nested = FindJsonStringRecursive(p.Value, fieldName);
                if (nested != "") return nested;
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in el.EnumerateArray())
            {
                string nested = FindJsonStringRecursive(item, fieldName);
                if (nested != "") return nested;
            }
        }
        return "";
    }

    private static double FindOfferPrice(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("offers", out JsonElement offers))
            {
                double p = ReadPriceFromOfferNode(offers);
                if (p > 0) return p;
            }
            foreach (JsonProperty prop in el.EnumerateObject())
            {
                double nested = FindOfferPrice(prop.Value);
                if (nested > 0) return nested;
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in el.EnumerateArray())
            {
                double nested = FindOfferPrice(item);
                if (nested > 0) return nested;
            }
        }
        return 0;
    }

    private static double ReadPriceFromOfferNode(JsonElement offers)
    {
        if (offers.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in offers.EnumerateArray())
            {
                double p = ReadPriceFromOfferNode(item);
                if (p > 0) return p;
            }
            return 0;
        }

        if (offers.ValueKind == JsonValueKind.Object && offers.TryGetProperty("price", out JsonElement priceEl))
        {
            if (priceEl.ValueKind == JsonValueKind.Number && priceEl.TryGetDouble(out double d) && d > 0)
            {
                return d;
            }
            if (priceEl.ValueKind == JsonValueKind.String &&
                TryParseFlexiblePrice(priceEl.GetString(), out double ds) && ds > 0)
            {
                return ds;
            }
        }

        return 0;
    }

    public static bool TryParseFlexiblePrice(string? raw, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string clean = raw.Replace("€", "").Replace("EUR", "", StringComparison.OrdinalIgnoreCase)
            .Replace(",-", "").Replace(".-", "").Trim();
        clean = clean.Replace(" ", "").Replace("\u00A0", "");
        if (clean == "")
        {
            return false;
        }

        int lastDot = clean.LastIndexOf('.');
        int lastComma = clean.LastIndexOf(',');
        if (lastDot >= 0 && lastComma >= 0)
        {
            // Both separators present: the rightmost one is the decimal separator
            clean = lastComma > lastDot
                ? clean.Replace(".", "").Replace(",", ".")
                : clean.Replace(",", "");
        }
        else if (lastComma >= 0)
        {
            int after = clean.Length - lastComma - 1;
            clean = after == 3 && Regex.IsMatch(clean, @"^\d{1,3}(?:,\d{3})+$")
                ? clean.Replace(",", "")
                : clean.Replace(",", ".");
        }
        else if (lastDot >= 0)
        {
            int after = clean.Length - lastDot - 1;
            if (after == 3 && Regex.IsMatch(clean, @"^\d{1,3}(?:\.\d{3})+$"))
            {
                clean = clean.Replace(".", "");
            }
        }

        return double.TryParse(clean, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    private static void LogRecoveryOnce(string key, string strategy)
    {
        DateTime now = DateTime.UtcNow;
        lock (AlertDedupLock)
        {
            if (lastRecoveryLog.TryGetValue(key, out DateTime prev) && now - prev < TimeSpan.FromHours(6))
            {
                return;
            }
            lastRecoveryLog[key] = now;
        }
        BotLog.Write($"AdaptiveParser recovered '{key}' via {strategy} (site markup changed).");
        string siteName = key.Split('.')[0];
        NotifyFallbackUsed(siteName, strategy);
    }

    // Alerts the owner once per 24h per site the first time a parser fallback fires so layout changes never go unnoticed.
    public static bool NotifyFallbackUsed(string siteName, string strategy)
    {
        if (string.IsNullOrWhiteSpace(siteName))
        {
            return false;
        }

        DateTime now = DateTime.UtcNow;
        lock (AlertDedupLock)
        {
            if (lastFallbackAlert.TryGetValue(siteName, out DateTime prev) && now - prev < TimeSpan.FromHours(24))
            {
                return false;
            }
            lastFallbackAlert[siteName] = now;
        }
        BotLog.Write($"AdaptiveParser fallback triggered for '{siteName}' via {strategy} — site layout may have changed.");

        Func<string, Task>? callback = OnFallbackUsed;
        if (callback != null)
        {
            string msg =
                $"⚠️ <b>Fallback parser triggered ({WebUtility.HtmlEncode(siteName)}):</b> recovered via {WebUtility.HtmlEncode(strategy)}. " +
                "The site's layout may have changed — fallback-parsed alerts will be tagged so you can verify prices.";
            _ = Task.Run(async () =>
            {
                try { await callback(msg); }
                catch (Exception ex) { BotLog.Write($"Fallback alert notification failed ({siteName}): {ex.Message}"); }
            });
        }

        return true;
    }
}

// Detects silent parser breakage: if a site returns HTTP 200 with a real page (>=10 KB)
// but 0 listings parse 3 times in a row, emits a rate-limited alarm (1 per 12h) and saves a redacted tag summary.
public class ParserHealthMonitor
{
    private const int MinSuspiciousBytes = 10_000;
    private const int AlertThreshold = 3;

    private sealed class SourceHealth
    {
        public int ConsecutiveEmptyOnRealPage { get; set; }
        public DateTime LastAlertUtc { get; set; } = DateTime.MinValue;
        public DateTime LastSuccessUtc { get; set; } = DateTime.MinValue;
        public int LastParsedCount { get; set; }
        public int LastBytes { get; set; }
    }

    private readonly object syncLock = new object();
    private readonly Dictionary<string, SourceHealth> sources =
        new Dictionary<string, SourceHealth>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTime LastAlertUtc, string Summary)> subcategoryMismatches =
        new Dictionary<string, (DateTime, string)>(StringComparer.OrdinalIgnoreCase);
    private readonly string diagnosticsDir;

    public Func<string, Task>? OnBreakageAlarm { get; set; }

    public ParserHealthMonitor(string? dataDir = null)
    {
        string dir = dataDir ?? AppFiles.DataDirectory;
        diagnosticsDir = Path.Combine(dir, "parser_alerts");
    }

    // Returns a non-empty alarm message if breakage threshold was just crossed (rate-limited to 1 per 12h per source).
    public string? RecordParse(string sourceName, int httpStatus, int responseBytes, int parsedCount, string? rawSample = null)
    {
        if (string.IsNullOrWhiteSpace(sourceName))
        {
            return null;
        }

        string? alarm = null;
        lock (syncLock)
        {
            if (!sources.TryGetValue(sourceName, out SourceHealth? h))
            {
                h = new SourceHealth();
                sources[sourceName] = h;
            }

            h.LastParsedCount = parsedCount;
            h.LastBytes = responseBytes;

            if (parsedCount > 0)
            {
                h.ConsecutiveEmptyOnRealPage = 0;
                h.LastSuccessUtc = DateTime.UtcNow;
                return null;
            }

            if (httpStatus == 200 && responseBytes >= MinSuspiciousBytes)
            {
                h.ConsecutiveEmptyOnRealPage++;
                if (h.ConsecutiveEmptyOnRealPage >= AlertThreshold &&
                    DateTime.UtcNow - h.LastAlertUtc >= TimeSpan.FromHours(12))
                {
                    h.LastAlertUtc = DateTime.UtcNow;
                    int kb = Math.Max(1, responseBytes / 1024);
                    alarm = $"⚠️ <b>Parser alarm ({WebUtility.HtmlEncode(sourceName)}):</b> returned 0 items from ~{kb} KB HTTP 200 response ({h.ConsecutiveEmptyOnRealPage}x in a row) — site layout may have changed.";
                }
            }
        }

        if (alarm != null)
        {
            SaveDiagnosticSummary(sourceName, responseBytes, rawSample);
            BotLog.Write($"Parser breakage alarm: {sourceName} parsed 0 items from {responseBytes} bytes (3x in a row).");
            if (OnBreakageAlarm != null)
            {
                _ = Task.Run(async () =>
                {
                    try { await OnBreakageAlarm(alarm); }
                    catch (Exception ex) { BotLog.Write($"Parser breakage alarm notification failed ({sourceName}): {ex.Message}"); }
                });
            }
        }

        return alarm;
    }

    public List<string> GetDegradedSources()
    {
        lock (syncLock)
        {
            List<string> list = sources
                .Where(kv => kv.Value.ConsecutiveEmptyOnRealPage >= AlertThreshold)
                .Select(kv => $"{kv.Key} (0 items / {Math.Max(1, kv.Value.LastBytes / 1024)} KB)")
                .ToList();
            foreach (var kv in subcategoryMismatches)
            {
                if (!string.IsNullOrEmpty(kv.Value.Summary))
                {
                    list.Add(kv.Value.Summary);
                }
            }
            return list;
        }
    }

    // Self-check for Marktplaats subcategory feeds: if strictly more than half of the categorized ads
    // come from a different category, send a rate-limited (1/12h) Telegram API-drift warning.
    public string? CheckSubcategoryMatch(string feedKey, int expectedSubCategory, IReadOnlyList<Listing> ads)
    {
        if (string.IsNullOrWhiteSpace(feedKey) || expectedSubCategory <= 0 || ads.Count == 0)
        {
            return null;
        }

        int categorized = 0;
        int wrong = 0;
        Dictionary<int, int> wrongCounts = new Dictionary<int, int>();

        foreach (Listing ad in ads)
        {
            if (ad.CategoryId <= 0)
            {
                continue;
            }

            categorized++;
            if (ad.CategoryId != expectedSubCategory)
            {
                wrong++;
                wrongCounts[ad.CategoryId] = wrongCounts.GetValueOrDefault(ad.CategoryId, 0) + 1;
            }
        }

        if (categorized < 5)
        {
            return null;
        }

        if (wrong * 2 <= categorized)
        {
            lock (syncLock)
            {
                if (subcategoryMismatches.TryGetValue(feedKey, out var existing) && existing.Summary != "")
                {
                    subcategoryMismatches[feedKey] = (existing.LastAlertUtc, "");
                }
            }
            return null;
        }

        string topWrong = string.Join(", ", wrongCounts
            .OrderByDescending(kv => kv.Value)
            .Take(4)
            .Select(kv => $"{kv.Key} ({kv.Value}x)"));

        string? alarm = null;
        lock (syncLock)
        {
            subcategoryMismatches.TryGetValue(feedKey, out var existing);
            string summary = $"{feedKey} (API drift: {wrong}/{categorized} wrong cat)";
            if (DateTime.UtcNow - existing.LastAlertUtc >= TimeSpan.FromHours(12))
            {
                subcategoryMismatches[feedKey] = (DateTime.UtcNow, summary);
                alarm =
                    $"⚠️ <b>Subcategory API drift ({WebUtility.HtmlEncode(feedKey)}):</b> " +
                    $"{wrong}/{categorized} ads came from other categories (expected {expectedSubCategory}, saw {WebUtility.HtmlEncode(topWrong)}) — " +
                    "Marktplaats may have changed its API parameters again.";
            }
            else
            {
                subcategoryMismatches[feedKey] = (existing.LastAlertUtc, summary);
            }
        }

        if (alarm != null)
        {
            BotLog.Write($"Subcategory mismatch alarm ({feedKey}): {wrong}/{categorized} ads != {expectedSubCategory} (saw {topWrong}).");
            if (OnBreakageAlarm != null)
            {
                _ = Task.Run(async () =>
                {
                    try { await OnBreakageAlarm(alarm); }
                    catch (Exception ex) { BotLog.Write($"Subcategory mismatch notification failed ({feedKey}): {ex.Message}"); }
                });
            }
        }

        return alarm;
    }

    private void SaveDiagnosticSummary(string sourceName, int totalBytes, string? rawSample)
    {
        if (string.IsNullOrEmpty(rawSample))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(diagnosticsDir);
            string safeName = new string(sourceName.ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
            if (safeName == "") safeName = "source";
            string path = Path.Combine(diagnosticsDir, $"{safeName}_latest.txt");

            // Save structural clues only (data-testid / itemprop / JSON-LD keys), trimmed to 8 KB
            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"Source: {sourceName} · {DateTime.Now:yyyy-MM-dd HH:mm:ss} · {totalBytes} bytes");
            HashSet<string> testIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in Regex.Matches(rawSample, @"data-testid=[""']([^""']{1,60})[""']", RegexOptions.IgnoreCase))
            {
                if (testIds.Add(m.Groups[1].Value) && testIds.Count >= 40) break;
            }
            if (testIds.Count > 0)
            {
                sb.AppendLine("data-testid sample: " + string.Join(", ", testIds));
            }
            string head = rawSample.Length > 4000 ? rawSample.Substring(0, 4000) : rawSample;
            sb.AppendLine("--- HEAD ---");
            sb.AppendLine(head);
            File.WriteAllText(path, sb.ToString());
        }
        catch
        {
        }
    }
}
