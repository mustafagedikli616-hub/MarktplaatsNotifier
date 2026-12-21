using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace MarktplaatsNotifier;

public class MissedTitleEntry
{
    public string RuleKey { get; set; } = "";
    public string Query { get; set; } = "";
    public string Title { get; set; } = "";
    public double Price { get; set; }
    public DateTime SeenAt { get; set; } = DateTime.Now;
}

public class TuneUpSuggestion
{
    public int Id { get; set; }
    public string Kind { get; set; } = ""; // "price", "alias", "rmskip", "addskip"
    public string RuleKey { get; set; } = "";
    public string Query { get; set; } = "";
    public string TargetWord { get; set; } = "";
    public string AliasValue { get; set; } = "";
    public int OldPrice { get; set; }
    public int NewPrice { get; set; }
    public double MedianPrice { get; set; }
    public int SampleCount { get; set; }
    public string Summary { get; set; } = "";
    public string Status { get; set; } = "pending"; // "pending", "applied", "dismissed"
}

public class TuneUpStateData
{
    public string LastSentWeek { get; set; } = "";
    public int NextSuggestionId { get; set; } = 1;
    public List<TuneUpSuggestion> Suggestions { get; set; } = new List<TuneUpSuggestion>();
    public List<MissedTitleEntry> MissedTitles { get; set; } = new List<MissedTitleEntry>();
}

// Builds the weekly Sunday tune-up + report: auto-pricing suggestions (with guardrails),
// missed-title aliases, harmful skip words, 👎 junk skip words, speed stats, and profit.
public class WeeklyTuneUp
{
    private const int MinAutoPriceSamples = 15;
    private const double MaxPriceChangeRatio = 0.12; // ±12% guardrail per weekly change
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true };

    private static readonly HashSet<string> StopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "voor", "met", "zonder", "maar", "niet", "geen", "een", "het", "van", "uit", "ook", "nog",
        "wel", "bij", "aan", "naar", "over", "onder", "door", "tot", "als", "dan", "deze", "dit",
        "die", "dat", "goed", "goede", "mooi", "mooie", "nieuw", "nieuwe", "zoals", "werkt", "werkend",
        "prima", "netjes", "nette", "koop", "tekoop", "aangeboden", "gratis", "bieden", "prijs",
        "euro", "ophalen", "verzenden", "incl", "inclusief", "compleet", "zwart", "zwarte", "wit",
        "witte", "grijs", "grijze", "inch", "with", "from", "good", "very", "used", "like", "state",
        "staat", "defect", "defecte", "kapot", "kapotte", "stuk", "onderdelen"
    };

    private static readonly char[] TokenSeparators =
    {
        ' ', '.', ',', '!', '?', '\n', '\r', '(', ')', '/', '-', ':', ';', '"', '\'', '+', '&', '[', ']', '|'
    };

    private readonly string filePath;
    private readonly object syncLock = new object();
    private TuneUpStateData state = new TuneUpStateData();

    public WeeklyTuneUp(string? dataDir = null)
    {
        string dir = dataDir ?? AppFiles.DataDirectory;
        filePath = Path.Combine(dir, "tuneup_state.json");
    }

    public void Load()
    {
        lock (syncLock)
        {
            if (!File.Exists(filePath))
            {
                state = new TuneUpStateData();
                return;
            }

            try
            {
                TuneUpStateData? loaded = JsonSerializer.Deserialize<TuneUpStateData>(File.ReadAllText(filePath));
                if (loaded != null)
                {
                    state = loaded;
                    state.Suggestions ??= new List<TuneUpSuggestion>();
                    state.MissedTitles ??= new List<MissedTitleEntry>();
                    DateTime cutoff = DateTime.Now.AddDays(-14);
                    state.MissedTitles.RemoveAll(m => m.SeenAt < cutoff);
                }
            }
            catch (Exception ex)
            {
                BotLog.Write($"Couldn't read tuneup_state.json ({ex.Message}), starting fresh.");
                state = new TuneUpStateData();
            }
        }
    }

    public void RecordMissedTitle(string ruleKey, string query, string title, double price)
    {
        if (string.IsNullOrWhiteSpace(ruleKey) || string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        lock (syncLock)
        {
            // Avoid flooding duplicate titles for the same rule within 24h
            DateTime recentCutoff = DateTime.Now.AddHours(-24);
            if (state.MissedTitles.Any(m =>
                    m.RuleKey.Equals(ruleKey, StringComparison.OrdinalIgnoreCase) &&
                    m.Title.Equals(title, StringComparison.OrdinalIgnoreCase) &&
                    m.SeenAt >= recentCutoff))
            {
                return;
            }

            state.MissedTitles.Add(new MissedTitleEntry
            {
                RuleKey = ruleKey,
                Query = query,
                Title = title,
                Price = price,
                SeenAt = DateTime.Now
            });

            if (state.MissedTitles.Count > 1500)
            {
                state.MissedTitles.RemoveRange(0, state.MissedTitles.Count - 1500);
            }
        }
    }

    public void Save()
    {
        lock (syncLock)
        {
            SaveUnlocked();
        }
    }

    public bool IsDueNow(BotSettings settings)
    {
        if (!settings.WeeklyTuneUpEnabled)
        {
            return false;
        }

        DateTime now = DateTime.Now;
        if (now.DayOfWeek != DayOfWeek.Sunday || now.Hour < Math.Max(8, settings.MorningDigestHour))
        {
            return false;
        }

        string weekKey = CurrentIsoWeekKey(now);
        lock (syncLock)
        {
            return !string.Equals(state.LastSentWeek, weekKey, StringComparison.Ordinal);
        }
    }

    public void MarkWeekSent(DateTime? nowOverride = null)
    {
        lock (syncLock)
        {
            state.LastSentWeek = CurrentIsoWeekKey(nowOverride ?? DateTime.Now);
            SaveUnlocked();
        }
    }

    // A prior price or an explicit first-poll decision is stronger evidence
    // than timing. Overflows and races are correlations only.
    public static string ClassifySafetyMiss(JsonElement data)
    {
        static double? Number(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out double n) ? n : null;

        if (!data.TryGetProperty("firehoseSeen", out var seen) ||
            seen.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return "unknown";

        double? price = Number(data, "price");
        double? previous = Number(data, "firehoseSeenPrice");
        if (seen.GetBoolean() && price > 0 && previous > price) return "price lowered";
        if (seen.GetBoolean())
        {
            if (data.TryGetProperty("firehoseInitiallyOld", out var old) && old.ValueKind == JsonValueKind.True)
                return "marked old";
            if (data.TryGetProperty("hadPriorSkip", out var priorSkip) && priorSkip.ValueKind == JsonValueKind.True)
                return "delayed after rejection";
            return "seen, unclear";
        }

        double? hours = Number(data, "hoursSincePosted");
        double? overflow = Number(data, "lastOverflowMinAgo");
        if (hours > 6) return "never seen + old";
        if (overflow is >= 0 and <= 20 && hours * 60 + 3 >= overflow && Number(data, "idVsWatermark") <= 0)
            return "possible overflow";
        if (hours is >= 0 and <= 0.33) return "possible race";
        return "unknown";
    }

    public async Task<(string Html, string ReplyMarkup)> BuildSundayTuneUpAsync(
        UserSession user,
        bool markWeekSent,
        bool includeAiAliases = true,
        bool allowAutoApply = false)
    {
        string userHash = EventLog.HashUser(user.ChatId);
        DateTime weekCutoffUtc = DateTime.UtcNow.AddDays(-7);
        List<EventLog.EventRecord> weekEvents = EventLog.ReadRecent(8)
            .Where(ev => ev.TimestampUtc >= weekCutoffUtc && EventMatchesUser(ev, userHash))
            .ToList();
        List<EventLog.EventRecord> monthEvents = EventLog.ReadRecent(30)
            .Where(ev => EventMatchesUser(ev, userHash))
            .ToList();
        List<SearchRule> rules = user.SearchList.GetRulesSnapshot();
        List<TuneUpSuggestion> newSuggestions = new List<TuneUpSuggestion>();

        // 1. Weekly Report stats (alerts, hit rate, speed per source & path, feed health, missed fast deals, profit)
        Dictionary<string, int> sentBySource = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<double>> delaysBySource = new Dictionary<string, List<double>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<double>> delaysByPath = new Dictionary<string, List<double>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, (int Overflows, int Blinds)> feedHealthWeek = new Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase);
        var safetyCauses = new Dictionary<string, int>();
        int sentTotal = 0;
        int skippedTotal = 0;
        int goodVotes = 0;
        int badVotes = 0;

        foreach (EventLog.EventRecord ev in weekEvents)
        {
            if (ev.Type == "sent")
            {
                sentTotal++;
                if (EventLog.ReadStr(ev.Data, "foundVia").Equals("safety", StringComparison.OrdinalIgnoreCase))
                {
                    string cause = ClassifySafetyMiss(ev.Data);
                    safetyCauses[cause] = safetyCauses.GetValueOrDefault(cause) + 1;
                }
                string src = EventLog.ReadStr(ev.Data, "source");
                if (src == "") src = "Marktplaats";
                sentBySource[src] = sentBySource.GetValueOrDefault(src, 0) + 1;

                string alertType = EventLog.ReadStr(ev.Data, "alert");
                double delay = EventLog.ReadDouble(ev.Data, "delayMin");
                if (!alertType.Equals("PRICE DROP", StringComparison.OrdinalIgnoreCase) &&
                    delay >= 0 && delay < 1440)
                {
                    if (!delaysBySource.TryGetValue(src, out List<double>? list))
                    {
                        list = new List<double>();
                        delaysBySource[src] = list;
                    }
                    list.Add(delay);

                    string foundVia = EventLog.ReadStr(ev.Data, "foundVia");
                    if (foundVia == "") foundVia = src;
                    if (!delaysByPath.TryGetValue(foundVia, out List<double>? pList))
                    {
                        pList = new List<double>();
                        delaysByPath[foundVia] = pList;
                    }
                    pList.Add(delay);
                }
            }
            else if (ev.Type == "skipped")
            {
                skippedTotal++;
            }
            else if (ev.Type == "feedback")
            {
                string vote = EventLog.ReadStr(ev.Data, "vote");
                if (vote.Equals("good", StringComparison.OrdinalIgnoreCase)) goodVotes++;
                else if (vote.Equals("bad", StringComparison.OrdinalIgnoreCase)) badVotes++;
            }
            else if (ev.Type == "feed_health")
            {
                string feed = EventLog.ReadStr(ev.Data, "feed");
                string kind = EventLog.ReadStr(ev.Data, "kind");
                if (feed != "")
                {
                    (int Overflows, int Blinds) cur = feedHealthWeek.GetValueOrDefault(feed);
                    if (kind.Equals("overflow", StringComparison.OrdinalIgnoreCase))
                        feedHealthWeek[feed] = (cur.Overflows + 1, cur.Blinds);
                    else if (kind.Equals("blind", StringComparison.OrdinalIgnoreCase))
                        feedHealthWeek[feed] = (cur.Overflows, cur.Blinds + 1);
                }
            }
        }

        List<SoldRecord> fastSales = user.SoldTracker.GetRecentFastSales(7, 60);
        List<SoldRecord> missedEligibleFast = user.SoldTracker.GetMissedEligibleFastSales(7, 60);

        DateTime weekAgo = DateTime.Now.AddDays(-7);
        List<FlipItem> soldThisWeek = user.FlipTracker.AllItems
            .Where(f => f.SellPrice.HasValue && f.SoldAt.HasValue && f.SoldAt.Value >= weekAgo)
            .ToList();
        double weekProfit = soldThisWeek.Sum(f => f.Profit ?? 0);

        StringBuilder sb = new StringBuilder();
        sb.AppendLine("🛠️ <b>Weekly Report &amp; Tune-Up</b>\n");
        sb.AppendLine($"📨 <b>Alerts (7d):</b> {sentTotal} sent · {skippedTotal} skipped");
        if (sentBySource.Count > 0)
        {
            string bySrc = string.Join(", ", sentBySource.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}: {kv.Value}"));
            sb.AppendLine($"   └ {Encode(bySrc)}");
        }

        int totalVotes = goodVotes + badVotes;
        if (totalVotes > 0)
        {
            int hitPct = (int)Math.Round(goodVotes * 100.0 / totalVotes);
            sb.AppendLine($"🎯 <b>Hit rate:</b> {hitPct}% (👍 {goodVotes} / 👎 {badVotes})");
        }

        if (delaysBySource.Count > 0)
        {
            string speedLine = string.Join(" · ", delaysBySource.OrderBy(kv => kv.Key).Select(kv =>
            {
                kv.Value.Sort();
                double med = kv.Value[kv.Value.Count / 2];
                return $"{kv.Key} {med:0.0}m";
            }));
            sb.AppendLine($"⚡ <b>Median speed:</b> {Encode(speedLine)}");
        }

        if (safetyCauses.Count > 0)
        {
            sb.AppendLine("🔎 <b>Safety misses by cause</b> (7d)");
            sb.AppendLine(Encode(string.Join(" · ", safetyCauses.OrderByDescending(x => x.Value)
                .Select(x => $"{x.Key} {x.Value}"))));
        }

        if (delaysByPath.Count > 0)
        {
            string pathLine = string.Join(" · ", delaysByPath.OrderBy(kv => kv.Key).Select(kv =>
            {
                kv.Value.Sort();
                double med = kv.Value[kv.Value.Count / 2];
                return $"{kv.Key} {med:0.0}m ({kv.Value.Count})";
            }));
            sb.AppendLine($"🛣️ <b>Delay by path:</b> {Encode(pathLine)}");
        }

        if (feedHealthWeek.Count > 0)
        {
            string healthLine = string.Join(" · ", feedHealthWeek
                .OrderByDescending(kv => kv.Value.Overflows + kv.Value.Blinds)
                .Take(6)
                .Select(kv => $"{kv.Key} ({kv.Value.Overflows} ov / {kv.Value.Blinds} blind)"));
            sb.AppendLine($"📡 <b>Feed health (7d):</b> {Encode(healthLine)}");
        }

        if (missedEligibleFast.Count > 0 || fastSales.Count > 0)
        {
            sb.AppendLine($"💨 <b>Missed fast deals (&lt;60m):</b> {missedEligibleFast.Count} eligible ({fastSales.Count} market sales tracked)");
            foreach (SoldRecord mf in missedEligibleFast.Take(3))
            {
                sb.AppendLine($"   • {Encode(Telegram.SafeTruncate(mf.Title, 38))} — {Listing.FormatEuro(mf.Price)} (gone in {mf.MinutesOnline}m)");
            }
        }

        sb.AppendLine($"💰 <b>Weekly flip profit:</b> {FlipTracker.FormatSignedEuro(weekProfit)} ({soldThisWeek.Count} sold)");
        InventoryFinancialSnapshot invSnap = user.Inventory.GetFinancialSnapshot();
        if (invSnap.OpenItemCount > 0 || invSnap.SoldItemCount > 0 || invSnap.ActiveBidCount > 0)
        {
            string cashSegment = invSnap.CashConfigured ? $"Cash {Listing.FormatEuro(invSnap.CashBalance)} · " : "";
            sb.AppendLine($"📦 <b>Ledger:</b> {cashSegment}Stock {Listing.FormatEuro(invSnap.InventoryCost)} · Bids {Listing.FormatEuro(invSnap.PendingBidsTotal)} · Realised {FlipTracker.FormatSignedEuro(invSnap.RealisedProfit)}");
        }
        Dictionary<string, DateTime> ruleFirstTrackedUtc = user.Stats.GetRuleFirstTrackedUtcMap();
        List<RuleAttributionSummary> attrRows = user.Attribution.BuildRuleReport(rules, ruleFirstTrackedUtc, user.Inventory);
        List<RuleAttributionSummary> profitRules = attrRows.Where(r => r.PurchasesCount > 0).OrderByDescending(r => r.RealisedProfitEuros).Take(3).ToList();
        if (profitRules.Count > 0)
        {
            string topProfit = string.Join(" · ", profitRules.Select(r => $"{r.RuleKey}: {FlipTracker.FormatSignedEuro(r.RealisedProfitEuros)} ({r.PurchasesCount})"));
            sb.AppendLine($"📈 <b>Realised profit by rule:</b> {Encode(topProfit)}");
        }
        int newRulesCount = attrRows.Count(r => r.IsRecentlyAdded);
        int oldZeroSendCount = attrRows.Count(r => r.HasNoSendsAndOld);
        if (oldZeroSendCount > 0)
        {
            sb.AppendLine($"🧭 <b>Rule activity:</b> {oldZeroSendCount} older rules with 0 sends · {newRulesCount} added &lt;7d");
        }
        if (user.Settings.IsBudgetActive)
        {
            sb.AppendLine($"👛 <b>Budget left:</b> {Listing.FormatEuro(user.Settings.BudgetEuros)}");
        }

        // 2. Auto-pricing suggestions (uncapped history + uncapped sold prices, 15+ samples, ±12% guardrail, respects 'lock' & MinPrice)
        bool canAutoApplyThisRun = user.Settings.AutoApplyPrices && (markWeekSent || allowAutoApply);
        List<string> autoAppliedNotes = new List<string>();
        List<string> mixedVariantNotes = new List<string>();
        foreach (SearchRule rule in rules)
        {
            if (rule.Locked || rule.MaxPrice <= 0)
            {
                continue;
            }

            if (user.History.HasMixedStrictVariants(rule.Key, rule.SubCategory, out string variantSpread))
            {
                mixedVariantNotes.Add($"{rule.Query} mixes variants ({variantSpread}) — split by model/chip for auto-pricing");
                continue;
            }

            string targetConditionBand = VariantClassifier.QueryWantsNewCondition(rule.Query)
                ? VariantClassifier.ConditionNew
                : VariantClassifier.ConditionUsed;
            VariantInfo? queryVariant = VariantClassifier.Extract(rule.Query, rule.Query);
            string? targetVariantKey = queryVariant != null && !VariantClassifier.IsAmbiguousKey(queryVariant.Key)
                ? queryVariant.Key
                : null;

            List<double> soldPrices = user.SoldTracker.GetRecentSoldPrices(
                rule.Key, rule.SubCategory, 30, uncappedOnly: true,
                variantKey: targetVariantKey, conditionBand: targetConditionBand);
            double median = user.History.MarketMedian(
                rule.Key, rule.SubCategory, MinAutoPriceSamples, out int count, soldPrices,
                conditionBand: targetConditionBand, variantKey: targetVariantKey);
            if (median <= 0 || count < MinAutoPriceSamples)
            {
                continue;
            }

            int currentMax = user.AutoPrices.GetEffectiveMaxPrice(rule);
            double ratio = GetAutoPriceRatio(rule, median);
            int ratioPct = (int)Math.Round(ratio * 100);
            int rawTarget = (int)Math.Round(median * ratio);
            int floorPrice = Math.Max(5, rule.MinPrice);
            int minAllowed = Math.Max(floorPrice, (int)Math.Round(currentMax * (1.0 - MaxPriceChangeRatio)));
            int maxAllowed = Math.Max(minAllowed, (int)Math.Round(currentMax * (1.0 + MaxPriceChangeRatio)));
            int proposed = Math.Clamp(rawTarget, minAllowed, maxAllowed);

            int diff = Math.Abs(proposed - currentMax);
            if (currentMax <= 20 ? diff < 1 : (diff < 3 || diff < currentMax * 0.05))
            {
                continue;
            }

            AutoPriceEntry? existingOverride = user.AutoPrices.GetOverride(rule.Key);
            bool cooledDownForAutoApply = existingOverride == null || (DateTime.Now - existingOverride.UpdatedAt).TotalDays >= 6;
            if (canAutoApplyThisRun && cooledDownForAutoApply)
            {
                user.AutoPrices.SetOverride(rule.Key, proposed, rule.MaxPrice, median, count);
                autoAppliedNotes.Add($"{rule.Query}: €{currentMax} → €{proposed} (median {Listing.FormatEuro(median)} · {ratioPct}%, {count} ads)");
            }
            else
            {
                newSuggestions.Add(new TuneUpSuggestion
                {
                    Kind = "price",
                    RuleKey = rule.Key,
                    Query = rule.Query,
                    OldPrice = currentMax,
                    NewPrice = proposed,
                    MedianPrice = median,
                    SampleCount = count,
                    Summary = $"💶 <b>{Encode(rule.Query)}</b>: €{currentMax} → <b>€{proposed}</b> (median {Listing.FormatEuro(median)} · {ratioPct}%, {count} ads)"
                });
            }
        }

        // 3. Missed titles → alias suggestions
        List<MissedTitleEntry> missedSnapshot;
        lock (syncLock)
        {
            DateTime cutoff = DateTime.Now.AddDays(-14);
            state.MissedTitles.RemoveAll(m => m.SeenAt < cutoff);
            missedSnapshot = state.MissedTitles.ToList();
        }

        var missedByRule = missedSnapshot
            .GroupBy(m => m.RuleKey, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count());

        foreach (var group in missedByRule.Take(4))
        {
            if (group.Count() < 2)
            {
                continue;
            }

            string query = group.First().Query;
            HashSet<string> queryWords = query.ToLowerInvariant()
                .Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            Dictionary<string, int> tokenCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (MissedTitleEntry entry in group)
            {
                HashSet<string> seenInTitle = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string tok in entry.Title.ToLowerInvariant().Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (tok.Length < 3 || tok.Length > 18 || StopWords.Contains(tok) || queryWords.Contains(tok) || tok.All(char.IsDigit))
                    {
                        continue;
                    }

                    if (seenInTitle.Add(tok))
                    {
                        tokenCounts[tok] = tokenCounts.GetValueOrDefault(tok, 0) + 1;
                    }
                }
            }

            var topTok = tokenCounts
                .Where(kv => kv.Value >= 2 && !Filters.HasAlias(query, kv.Key))
                .OrderByDescending(kv => kv.Value)
                .FirstOrDefault();

            if (!string.IsNullOrEmpty(topTok.Key))
            {
                newSuggestions.Add(new TuneUpSuggestion
                {
                    Kind = "alias",
                    RuleKey = group.Key,
                    Query = query,
                    TargetWord = query.ToLowerInvariant(),
                    AliasValue = topTok.Key,
                    SampleCount = topTok.Value,
                    Summary = $"🔤 Alias for <b>{Encode(query)}</b>: add <code>{Encode(topTok.Key)}</code> ({topTok.Value} missed titles under max)"
                });
            }
        }

        // Optional weekly AI alias brainstorm (1 batched call for top missed/active queries)
        if (includeAiAliases && user.Settings.WeeklyAiAliases && user.AiGrader.IsReady(user.Settings))
        {
            List<string> candidateQueries = missedByRule.Select(g => g.First().Query).Take(4).ToList();
            if (candidateQueries.Count == 0)
            {
                candidateQueries = rules.Take(4).Select(r => r.Query).ToList();
            }

            Dictionary<string, List<string>> aiVariants = await user.AiGrader.SuggestDutchAliasesAsync(candidateQueries, user.Settings);
            foreach (var kv in aiVariants)
            {
                string? pick = kv.Value.FirstOrDefault(v =>
                    !Filters.HasAlias(kv.Key, v) &&
                    !newSuggestions.Any(s => s.Kind == "alias" && s.Query.Equals(kv.Key, StringComparison.OrdinalIgnoreCase) && s.AliasValue.Equals(v, StringComparison.OrdinalIgnoreCase)));
                if (!string.IsNullOrEmpty(pick))
                {
                    newSuggestions.Add(new TuneUpSuggestion
                    {
                        Kind = "alias",
                        Query = kv.Key,
                        TargetWord = kv.Key.ToLowerInvariant(),
                        AliasValue = pick,
                        Summary = $"🤖 AI alias for <b>{Encode(kv.Key)}</b>: add <code>{Encode(pick)}</code>"
                    });
                }
            }
        }

        // 4. Harmful skip words (per search: skip word blocking the most ads, with example titles)
        Dictionary<string, Dictionary<string, List<string>>> skipWordHits = new(StringComparer.OrdinalIgnoreCase);
        foreach (EventLog.EventRecord ev in weekEvents)
        {
            if (ev.Type != "skipped")
            {
                continue;
            }

            string reason = EventLog.ReadStr(ev.Data, "reason");
            string matchedWord = "";
            if (reason.StartsWith("Skip word: ", StringComparison.OrdinalIgnoreCase))
            {
                matchedWord = reason.Substring("Skip word: ".Length).Trim();
            }
            else if (reason.StartsWith("Skip word (description): ", StringComparison.OrdinalIgnoreCase))
            {
                matchedWord = reason.Substring("Skip word (description): ".Length).Trim();
            }

            if (matchedWord == "")
            {
                continue;
            }

            string searchName = EventLog.ReadStr(ev.Data, "searchKey");
            if (searchName == "")
            {
                searchName = EventLog.ReadStr(ev.Data, "search");
            }
            string title = EventLog.ReadStr(ev.Data, "title");
            if (searchName == "" || title == "")
            {
                continue;
            }

            if (!skipWordHits.TryGetValue(searchName, out var perWord))
            {
                perWord = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                skipWordHits[searchName] = perWord;
            }
            if (!perWord.TryGetValue(matchedWord, out var titles))
            {
                titles = new List<string>();
                perWord[matchedWord] = titles;
            }
            titles.Add(title);
        }

        HashSet<string> suggestedRemoveSkipWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var searchEntry in skipWordHits.OrderByDescending(kv => kv.Value.Values.Max(l => l.Count)).Take(3))
        {
            var worst = searchEntry.Value.OrderByDescending(kv => kv.Value.Count).First();
            if (worst.Value.Count < 3)
            {
                continue;
            }

            if (!user.SearchList.TryGetRule(searchEntry.Key, out SearchRule? matchedRule) || matchedRule == null)
            {
                continue;
            }

            bool isRuleSkip = matchedRule.SkipWords.Contains(worst.Key, StringComparer.OrdinalIgnoreCase);
            bool isGlobalSkip = user.Blocklist.GlobalSkipWords.Contains(worst.Key, StringComparer.OrdinalIgnoreCase);
            if (!isRuleSkip && !isGlobalSkip)
            {
                continue;
            }

            string rmRuleKey = isRuleSkip ? matchedRule.Key : "GLOBAL";
            if (newSuggestions.Any(s => s.Kind == "rmskip" && s.RuleKey.Equals(rmRuleKey, StringComparison.OrdinalIgnoreCase) && s.TargetWord.Equals(worst.Key, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            suggestedRemoveSkipWords.Add(worst.Key);
            string examples = string.Join(" / ", worst.Value.Distinct().Take(2).Select(t => Telegram.SafeTruncate(t, 28)));
            newSuggestions.Add(new TuneUpSuggestion
            {
                Kind = "rmskip",
                RuleKey = rmRuleKey,
                Query = isRuleSkip ? matchedRule.Query : "Global blocklist",
                TargetWord = worst.Key,
                SampleCount = worst.Value.Count,
                Summary = $"✂️ Remove skip word <code>{Encode(worst.Key)}</code> from <b>{Encode(isRuleSkip ? matchedRule.Query : "Global")}</b> ({worst.Value.Count}x blocked, e.g. <i>{Encode(examples)}</i>)"
            });
        }

        // 5. Skip words from 👎 junk votes
        Dictionary<string, int> junkWordCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> existingGlobal = user.Blocklist.GlobalSkipWords.ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> builtInAccessory = Filters.DefaultAccessorySkipWords.ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> allActiveQueryTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SearchRule activeRule in rules)
        {
            foreach (string qTok in activeRule.Query.ToLowerInvariant().Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries))
            {
                allActiveQueryTokens.Add(qTok);
            }
        }

        foreach (EventLog.EventRecord ev in monthEvents)
        {
            if (ev.Type != "feedback" || !EventLog.ReadStr(ev.Data, "vote").Equals("bad", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string title = EventLog.ReadStr(ev.Data, "title").ToLowerInvariant();
            string rawSearch = EventLog.ReadStr(ev.Data, "search").ToLowerInvariant();
            int pipeIdx = rawSearch.IndexOf('|');
            string baseSearch = pipeIdx >= 0 ? rawSearch.Substring(0, pipeIdx) : rawSearch;
            HashSet<string> searchTokens = baseSearch.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            HashSet<string> seenInJunk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string tok in title.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries))
            {
                if (tok.Length < 4 || tok.Length > 20 || StopWords.Contains(tok) || searchTokens.Contains(tok) ||
                    allActiveQueryTokens.Contains(tok) || existingGlobal.Contains(tok) ||
                    builtInAccessory.Contains(tok) || suggestedRemoveSkipWords.Contains(tok) ||
                    tok.All(char.IsDigit))
                {
                    continue;
                }

                if (seenInJunk.Add(tok))
                {
                    junkWordCounts[tok] = junkWordCounts.GetValueOrDefault(tok, 0) + 1;
                }
            }
        }

        foreach (var kv in junkWordCounts.Where(k => k.Value >= 2).OrderByDescending(k => k.Value).Take(3))
        {
            newSuggestions.Add(new TuneUpSuggestion
            {
                Kind = "addskip",
                RuleKey = "GLOBAL",
                Query = "Global blocklist",
                TargetWord = kv.Key,
                SampleCount = kv.Value,
                Summary = $"👎 Add global skip word <code>{Encode(kv.Key)}</code> (appeared in {kv.Value} junk votes)"
            });
        }

        // Persist suggestions (deduplicating against already-pending suggestions) & week marker
        List<TuneUpSuggestion> capped = new List<TuneUpSuggestion>();
        lock (syncLock)
        {
            if (markWeekSent)
            {
                state.LastSentWeek = CurrentIsoWeekKey(DateTime.Now);
            }

            foreach (TuneUpSuggestion s in newSuggestions)
            {
                if (capped.Count >= 10)
                {
                    break;
                }

                TuneUpSuggestion? existingPending = state.Suggestions.FirstOrDefault(p =>
                    p.Status == "pending" &&
                    p.Kind.Equals(s.Kind, StringComparison.OrdinalIgnoreCase) &&
                    p.RuleKey.Equals(s.RuleKey, StringComparison.OrdinalIgnoreCase) &&
                    p.TargetWord.Equals(s.TargetWord, StringComparison.OrdinalIgnoreCase) &&
                    p.AliasValue.Equals(s.AliasValue, StringComparison.OrdinalIgnoreCase) &&
                    p.NewPrice == s.NewPrice);

                if (existingPending != null)
                {
                    existingPending.Summary = s.Summary;
                    existingPending.SampleCount = s.SampleCount;
                    existingPending.MedianPrice = s.MedianPrice;
                    capped.Add(existingPending);
                    continue;
                }

                s.Id = state.NextSuggestionId++;
                state.Suggestions.Add(s);
                capped.Add(s);
            }

            if (state.Suggestions.Count > 50)
            {
                state.Suggestions.RemoveRange(0, state.Suggestions.Count - 50);
            }

            SaveUnlocked();
        }

        if (autoAppliedNotes.Count > 0)
        {
            sb.AppendLine("\n⚡ <b>Auto-applied prices (auto_prices.json):</b>");
            foreach (string note in autoAppliedNotes.Take(6))
            {
                sb.AppendLine($"• {Encode(note)}");
            }
        }

        if (mixedVariantNotes.Count > 0)
        {
            sb.AppendLine("\n🔀 <b>Mixed model/chip pools skipped from auto-pricing:</b>");
            foreach (string note in mixedVariantNotes.Take(4))
            {
                sb.AppendLine($"• {Encode(note)}");
            }
        }

        List<object[]> rows = new List<object[]>();
        if (capped.Count > 0)
        {
            sb.AppendLine($"\n💡 <b>Suggestions ({capped.Count}):</b>");
            for (int i = 0; i < capped.Count; i++)
            {
                TuneUpSuggestion s = capped[i];
                sb.AppendLine($"{i + 1}. {s.Summary}");
                string shortLbl = s.Kind switch
                {
                    "price" => $"{Telegram.SafeTruncate(s.Query, 14)} → €{s.NewPrice}",
                    "alias" => $"+alias {s.AliasValue}",
                    "rmskip" => $"-skip {s.TargetWord}",
                    "addskip" => $"+skip {s.TargetWord}",
                    _ => $"#{i + 1}"
                };
                rows.Add(new[]
                {
                    Telegram.CallbackButton($"✅ {shortLbl}", $"tu:ok:{s.Id}"),
                    Telegram.CallbackButton("❌ Skip", $"tu:no:{s.Id}")
                });
            }
        }
        else
        {
            sb.AppendLine("\n✨ No tuning suggestions this week — filters and prices look balanced.");
        }

        rows.Add(new[] { Telegram.CallbackButton("🏠 Menu", "menu:home") });
        return (sb.ToString().TrimEnd(), Telegram.InlineKeyboard(rows));
    }

    private static bool EventMatchesUser(EventLog.EventRecord ev, string userHash)
    {
        if (string.IsNullOrEmpty(userHash))
        {
            return true;
        }

        string evUser = EventLog.ReadStr(ev.Data, "user");
        return string.IsNullOrEmpty(evUser) || evUser.Equals(userHash, StringComparison.OrdinalIgnoreCase);
    }

    public string ApplySuggestion(UserSession user, int suggestionId, out bool ok)
    {
        TuneUpSuggestion? suggestion;
        lock (syncLock)
        {
            suggestion = state.Suggestions.FirstOrDefault(s => s.Id == suggestionId);
            if (suggestion == null)
            {
                ok = false;
                return "Suggestion expired.";
            }
            if (suggestion.Status != "pending")
            {
                ok = false;
                return $"Already {suggestion.Status}.";
            }
            suggestion.Status = "applying";
        }

        string msg;
        ok = false;
        try
        {
            if (suggestion.Kind == "price")
            {
                if (!user.SearchList.TryGetRule(suggestion.RuleKey, out SearchRule? r) || r == null)
                {
                    msg = "Search no longer exists.";
                }
                else if (r.Locked)
                {
                    msg = "Search is locked (unlock it first).";
                }
                else
                {
                    int clampedNew = r.MinPrice > 0 ? Math.Max(r.MinPrice, suggestion.NewPrice) : suggestion.NewPrice;
                    user.AutoPrices.SetOverride(r.Key, clampedNew, r.MaxPrice, suggestion.MedianPrice, suggestion.SampleCount);
                    msg = $"✅ Auto-price for {r.Query} set to €{clampedNew} (saved in auto_prices.json).";
                    ok = true;
                }
            }
            else if (suggestion.Kind == "alias")
            {
                if (!user.IsOwner)
                {
                    msg = "Only the bot owner can add global title aliases.";
                }
                else if (Filters.AddCustomAlias(suggestion.TargetWord, suggestion.AliasValue))
                {
                    msg = $"✅ Added title alias: {suggestion.TargetWord} → {suggestion.AliasValue}";
                    ok = true;
                }
                else
                {
                    msg = "Alias already exists or is invalid.";
                }
            }
            else if (suggestion.Kind == "rmskip")
            {
                if (suggestion.RuleKey == "GLOBAL")
                {
                    user.Blocklist.RemoveGlobalSkipWord(suggestion.TargetWord);
                    msg = $"✅ Removed '{suggestion.TargetWord}' from global skip words.";
                    ok = true;
                }
                else if (user.SearchList.TryGetRule(suggestion.RuleKey, out SearchRule? rule) && rule != null)
                {
                    rule.SkipWords = rule.SkipWords
                        .Where(w => !w.Equals(suggestion.TargetWord, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    if (user.SearchList.UpdateRule(rule))
                    {
                        msg = $"✅ Removed '{suggestion.TargetWord}' from '{rule.Query}'.";
                        ok = true;
                    }
                    else
                    {
                        msg = "Couldn't update search.";
                    }
                }
                else
                {
                    msg = "Search no longer exists.";
                }
            }
            else if (suggestion.Kind == "addskip")
            {
                user.Blocklist.AddGlobalSkipWords(new[] { suggestion.TargetWord });
                msg = $"✅ Added '{suggestion.TargetWord}' to global skip words.";
                ok = true;
            }
            else
            {
                msg = "Unknown suggestion.";
            }
        }
        finally
        {
            lock (syncLock)
            {
                suggestion.Status = ok ? "applied" : "pending";
                if (ok)
                {
                    SaveUnlocked();
                }
            }
        }

        return msg;
    }

    public string DismissSuggestion(int suggestionId)
    {
        lock (syncLock)
        {
            TuneUpSuggestion? suggestion = state.Suggestions.FirstOrDefault(s => s.Id == suggestionId);
            if (suggestion == null)
            {
                return "Suggestion expired.";
            }

            if (suggestion.Status != "pending")
            {
                return $"Already {suggestion.Status}.";
            }

            suggestion.Status = "dismissed";
            SaveUnlocked();
            return "❌ Dismissed";
        }
    }

    // Tiered auto-pricing ratio: tighter on cheap items (shipping eats margin), gentler on high-ticket items & cars.
    // If a defect rule's query ALREADY contains fault words (e.g. "defect monitor"), the uncapped median is already
    // measuring defective listings — do not apply a second defect discount on top of it.
    public static double GetAutoPriceRatio(SearchRule rule, double median)
    {
        bool applyDefectDiscount = rule.Defect && !Filters.QueryHasFaultWords(rule.Query);

        if (rule.Category == "91" || rule.IsCarRule)
        {
            return applyDefectDiscount ? 0.50 : 0.80;
        }

        if (applyDefectDiscount)
        {
            if (median < 150) return 0.35;
            if (median <= 500) return 0.40;
            return 0.45;
        }

        if (median < 150) return 0.55;
        if (median <= 500) return 0.65;
        return 0.75;
    }

    public List<TuneUpSuggestion> GetPendingSuggestions()
    {
        lock (syncLock)
        {
            return state.Suggestions
                .Where(s => s.Status == "pending")
                .OrderByDescending(s => s.Id)
                .Take(12)
                .ToList();
        }
    }

    public static string CurrentIsoWeekKey(DateTime dt)
    {
        int week = ISOWeek.GetWeekOfYear(dt);
        int year = ISOWeek.GetYear(dt);
        return $"{year}-W{week:00}";
    }

    private void SaveUnlocked()
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = filePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOptions));
        File.Move(tmp, filePath, overwrite: true);
    }

    private static string Encode(string s) => WebUtility.HtmlEncode(s);
}
