using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MarktplaatsNotifier;

public class AiGradeResult
{
    public bool Match { get; set; } = true;
    public bool StockPhoto { get; set; } = false;
    public string ItemType { get; set; } = "";
    public string Verdict { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Resale { get; set; } = "";
    public string MaxBid { get; set; } = "";
    public string Plate { get; set; } = "";
    public string Opener { get; set; } = "";
}

public class AiGrader
{
    public static readonly (string Id, string Name, string DefaultModel, string Note)[] Providers =
    {
        ("gemini", "✨ Gemini (Recommended)", "gemini-3.5-flash-lite", "Free tier + generous limits · aistudio.google.com/apikey"),
        ("groq", "⚡ Groq", "meta-llama/llama-4-scout-17b-16e-instruct", "Fast free tier · console.groq.com"),
        ("openrouter", "🌐 OpenRouter (100+ models)", "google/gemini-3.5-flash-lite", "Gemini, Claude, GPT, Llama, Qwen · openrouter.ai/keys"),
        ("claude", "🧠 Claude", "claude-haiku-4-5", "Anthropic API · console.anthropic.com"),
        ("openai", "🤖 OpenAI", "gpt-4o-mini", "GPT-4o / GPT-4.1 · platform.openai.com"),
        ("ollama", "🏠 Ollama (Local / Mini PC)", "llama3.2-vision", "100% free & offline · no API key needed")
    };

    private const int MaxPhotosToSend = 2;
    private const int MaxImageBytes = 2 * 1024 * 1024;

    private readonly HttpClient aiClient;
    private readonly HttpClient imageClient;
    private readonly string keyFilePath;
    private readonly object keyFileLock = new object();
    private readonly object cacheLock = new object();
    private readonly Dictionary<string, AiGradeResult> cache = new Dictionary<string, AiGradeResult>(StringComparer.OrdinalIgnoreCase);

    private DateOnly usageDate = DateOnly.FromDateTime(DateTime.Now);
    private int callsToday = 0;

    public int CallsToday
    {
        get
        {
            lock (cacheLock)
            {
                RolloverDayUnlocked();
                return callsToday;
            }
        }
    }

    public AiGrader(HttpClient imageClient, string? dataDir = null)
    {
        this.imageClient = imageClient;
        aiClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        string dir = dataDir ?? AppFiles.DataDirectory;
        keyFilePath = Path.Combine(dir, "ai_key.txt");
    }

    public static string DefaultModelFor(string provider)
    {
        foreach (var p in Providers)
        {
            if (p.Id.Equals(provider, StringComparison.OrdinalIgnoreCase))
            {
                return p.DefaultModel;
            }
        }

        return "gemini-3.5-flash-lite";
    }

    public string GetApiKey(string provider)
    {
        lock (keyFileLock)
        {
            if (File.Exists(keyFilePath))
            {
                try
                {
                    string saved = File.ReadAllText(keyFilePath).Trim();
                    if (saved != "")
                    {
                        return saved;
                    }
                }
                catch
                {
                }
            }
        }

        string? generic = Environment.GetEnvironmentVariable("AI_API_KEY");
        if (!string.IsNullOrWhiteSpace(generic))
        {
            return generic.Trim();
        }

        string envVar = provider.ToLowerInvariant() switch
        {
            "gemini" => "GEMINI_API_KEY",
            "claude" => "ANTHROPIC_API_KEY",
            "openai" => "OPENAI_API_KEY",
            "openrouter" => "OPENROUTER_API_KEY",
            "groq" => "GROQ_API_KEY",
            _ => ""
        };

        return envVar != "" ? (Environment.GetEnvironmentVariable(envVar) ?? "").Trim() : "";
    }

    public void SaveApiKey(string key)
    {
        lock (keyFileLock)
        {
            string? dir = Path.GetDirectoryName(keyFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string tmp = keyFilePath + ".tmp";
            File.WriteAllText(tmp, key.Trim());
            File.Move(tmp, keyFilePath, overwrite: true);
        }
    }

    public bool IsReady(BotSettings settings)
    {
        if (!settings.AiEnabled)
        {
            return false;
        }

        if (settings.AiProvider.Equals("ollama", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return GetApiKey(settings.AiProvider) != "";
    }

    public async Task<AiGradeResult?> GradeAsync(
        Listing ad,
        SearchRule rule,
        BotSettings settings,
        IReadOnlyList<(bool Good, string Title, double Price)>? feedbackExamples = null)
    {
        if (!IsReady(settings))
        {
            return null;
        }

        string cacheKey = $"{ad.Id}|{Math.Round(ad.Price, 2).ToString(System.Globalization.CultureInfo.InvariantCulture)}|{rule.Key.ToLowerInvariant()}|{rule.MaxPrice}|{rule.Intent.ToLowerInvariant()}";
        lock (cacheLock)
        {
            RolloverDayUnlocked();
            if (!string.IsNullOrEmpty(ad.Id) && cache.TryGetValue(cacheKey, out AiGradeResult? cached))
            {
                return cached;
            }

            if (callsToday >= settings.AiDailyLimit)
            {
                return null;
            }

            // Reserve daily quota slot atomically before HTTP so parallel alert workers cannot burst past AiDailyLimit
            callsToday++;
        }

        string provider = settings.AiProvider.ToLowerInvariant();
        string model = string.IsNullOrWhiteSpace(settings.AiModel)
            ? DefaultModelFor(provider)
            : settings.AiModel.Trim();
        string apiKey = GetApiKey(provider);

        bool succeeded = false;
        try
        {
            List<(string MimeType, string Base64)> images = await DownloadPhotosAsync(ad);
            string prompt = BuildPrompt(ad, rule, feedbackExamples);

            string rawResponse = await CallProviderAsync(provider, apiKey, model, settings.AiBaseUrl, prompt, images, maxTokens: 320);
            if (string.IsNullOrWhiteSpace(rawResponse))
            {
                return null;
            }

            succeeded = true;
            AiGradeResult? parsed = ParseGradeJson(rawResponse);
            if (parsed != null && !string.IsNullOrEmpty(ad.Id))
            {
                lock (cacheLock)
                {
                    if (cache.Count >= 5000)
                    {
                        cache.Clear();
                    }
                    cache[cacheKey] = parsed;
                }
            }
            return parsed;
        }
        catch (Exception ex)
        {
            BotLog.Write($"AI grader ({provider}/{model}) failed for '{ad.Title}': {ex.Message}");
            return null;
        }
        finally
        {
            if (!succeeded)
            {
                lock (cacheLock)
                {
                    if (callsToday > 0) callsToday--;
                }
            }
        }
    }

    public async Task<Dictionary<string, List<string>>> SuggestDutchAliasesAsync(
        IReadOnlyList<string> searchQueries,
        BotSettings settings)
    {
        Dictionary<string, List<string>> result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (!IsReady(settings) || searchQueries.Count == 0)
        {
            return result;
        }

        lock (cacheLock)
        {
            RolloverDayUnlocked();
            if (callsToday >= settings.AiDailyLimit)
            {
                return result;
            }
            callsToday++;
        }

        string provider = settings.AiProvider.ToLowerInvariant();
        string model = string.IsNullOrWhiteSpace(settings.AiModel)
            ? DefaultModelFor(provider)
            : settings.AiModel.Trim();
        string apiKey = GetApiKey(provider);

        string listText = string.Join("\n", searchQueries.Take(8).Select(q => "- " + q));
        string prompt =
            "You help tune a Dutch Marktplaats search bot.\n" +
            "For each search query below, suggest 2-4 specific Dutch Marktplaats title variants or unambiguous model codes sellers write WITHOUT repeating the exact query words (e.g. for 'lenovo tiny' -> ['m720q', 'm920q', 'm710q']; for 'nintendo switch' -> ['hac-001', 'heg-001']).\n" +
            "Never suggest generic words that fit other products (like 'oled', 'nieuw', 'goed', 'pro', 'mini').\n" +
            $"Queries:\n{listText}\n\n" +
            "Respond with ONLY valid JSON mapping each exact query string to an array of lowercase variant strings.";

        bool succeeded = false;
        try
        {
            string raw = await CallProviderAsync(provider, apiKey, model, settings.AiBaseUrl, prompt, new List<(string, string)>(), maxTokens: 600);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return result;
            }
            succeeded = true;

            int start = raw.IndexOf('{');
            int end = raw.LastIndexOf('}');
            if (start < 0 || end <= start)
            {
                return result;
            }

            using JsonDocument doc = JsonDocument.Parse(raw.Substring(start, end - start + 1));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                List<string> variants = new List<string>();
                foreach (JsonElement item in prop.Value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string v = (item.GetString() ?? "").Trim().ToLowerInvariant();
                        if (v.Length >= 3 && v.Length <= 24)
                        {
                            variants.Add(v);
                        }
                    }
                }

                if (variants.Count > 0)
                {
                    result[prop.Name] = variants.Distinct().Take(4).ToList();
                }
            }
        }
        catch (Exception ex)
        {
            BotLog.Write($"Weekly AI alias suggestion failed: {ex.Message}");
        }
        finally
        {
            if (!succeeded)
            {
                lock (cacheLock)
                {
                    if (callsToday > 0) callsToday--;
                }
            }
        }

        return result;
    }

    private Task<string> CallProviderAsync(
        string provider,
        string apiKey,
        string model,
        string baseUrl,
        string prompt,
        List<(string MimeType, string Base64)> images,
        int maxTokens = 320)
    {
        return provider switch
        {
            "gemini" => CallGeminiAsync(apiKey, model, prompt, images),
            "claude" => CallClaudeAsync(apiKey, model, prompt, images, maxTokens),
            "ollama" => CallOllamaAsync(baseUrl, model, prompt, images),
            "openai" => CallOpenAiCompatibleAsync(
                "https://api.openai.com/v1/chat/completions", apiKey, model, prompt, images, maxTokens),
            "openrouter" => CallOpenAiCompatibleAsync(
                "https://openrouter.ai/api/v1/chat/completions", apiKey, model, prompt, images, maxTokens),
            "groq" => CallOpenAiCompatibleAsync(
                "https://api.groq.com/openai/v1/chat/completions", apiKey, model, prompt, images, maxTokens),
            _ => Task.FromResult("")
        };
    }

    private async Task<List<(string MimeType, string Base64)>> DownloadPhotosAsync(Listing ad)
    {
        List<(string MimeType, string Base64)> results = new List<(string, string)>();
        List<string> urls = ad.PhotoUrls.Count > 0
            ? ad.PhotoUrls
            : (ad.Photo != "" ? new List<string> { ad.Photo } : new List<string>());

        foreach (string url in urls.Take(MaxPhotosToSend))
        {
            try
            {
                using HttpResponseMessage resp = await imageClient.GetAsync(url);
                if (!resp.IsSuccessStatusCode)
                {
                    continue;
                }

                byte[] bytes = await resp.Content.ReadAsByteArrayAsync();
                if (bytes.Length == 0 || bytes.Length > MaxImageBytes)
                {
                    continue;
                }

                string mime = resp.Content.Headers.ContentType?.MediaType ?? "image/jpeg";
                if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    mime = "image/jpeg";
                }

                results.Add((mime, Convert.ToBase64String(bytes)));
            }
            catch
            {
            }
        }

        return results;
    }

    public static string BuildPrompt(
        Listing ad,
        SearchRule rule,
        IReadOnlyList<(bool Good, string Title, double Price)>? feedbackExamples = null)
    {
        string variantNote = ad.TypicalVariantLabel != "" ? $"{ad.TypicalVariantLabel}, " : "";
        string typical = ad.TypicalPrice > 0
            ? $"{Listing.FormatEuro(ad.TypicalPrice)} ({variantNote}{ad.TypicalCount} similar listings)"
            : "unknown";
        string shipStr = ad.Source.Equals("eBay.de", StringComparison.OrdinalIgnoreCase)
            ? (ad.EstimatedShipping > 0 ? $"{Listing.FormatEuro(ad.EstimatedShipping)} (already included in price)" : "included in price")
            : (ad.Source.Equals("Coolblue Tweedekans", StringComparison.OrdinalIgnoreCase)
                ? "€0 (free)"
                : (ad.EstimatedShipping > 0
                    ? Listing.FormatEuro(ad.EstimatedShipping)
                    : (ad.CanShip ? "€6.95" : "€0 (pickup)")));
        string repairStr = ad.EstimatedRepairCost > 0
            ? $" · Repair reserve: −{Listing.FormatEuro(ad.EstimatedRepairCost)}" + (ad.RepairCostSummary != "" ? $" ({ad.RepairCostSummary})" : "")
            : "";
        string batteryStr = ad.BatteryHealthPct > 0
            ? $" · Battery health: {ad.BatteryHealthPct}%" + (ad.BatteryHealthPct < 80 ? " (degraded <80%)" : "")
            : "";
        string maxBuyStr = ad.ComputedMaxBuy > 0
            ? $" · Formula maxBuy: {Listing.FormatEuro(ad.ComputedMaxBuy)}"
            : "";
        string profitStr = ad.EstimatedProfit.HasValue
            ? $" · Grounded est. profit (typical*0.85 - price - ship - repair): {FlipTracker.FormatSignedEuro(ad.EstimatedProfit.Value)}"
            : "";
        string desc = ad.Description.Length > 1200 ? ad.Description.Substring(0, 1200) : ad.Description;

        string intentLine = string.IsNullOrWhiteSpace(rule.Intent)
            ? $"Buyer wants: the actual \"{rule.Query}\" hardware/item itself, NOT accessories, cables, boxes, manuals, games, or unrelated parts.\n"
            : $"Buyer intent: {rule.Intent}\n";

        string auctionInstruction = ad.IsAuction
            ? "IMPORTANT: This is an eBay AUCTION — the listed price is ONLY the current/opening bid (NOT a buy-it-now price) and will climb before closing. NEVER return verdict \"BUY\" on an auction; use \"MAYBE\" (with a realistic max_bid) or \"SKIP\".\n"
            : "";
        string stockInstruction = ad.IsStockPhoto
            ? "Note: Local photo check flagged a likely stock/catalog photo (" + ad.StockPhotoWarning + ") — verify if real seller photos exist and never give BUY if condition is unseen.\n"
            : "";

        StringBuilder fbBlock = new StringBuilder();
        if (feedbackExamples != null && feedbackExamples.Count > 0)
        {
            fbBlock.AppendLine("Past buyer feedback on this search (calibrate match & verdict):");
            foreach (var ex in feedbackExamples)
            {
                string tag = ex.Good ? "GOOD (wanted)" : "JUNK (skip)";
                string p = ex.Price > 0 ? $" ({Listing.FormatEuro(ex.Price)})" : "";
                fbBlock.AppendLine($"- {tag}: \"{ex.Title}\"{p}");
            }
        }

        bool isCar = rule.IsCarRule || ad.CategoryId == 91;
        string carInstruction = isCar
            ? "If a Dutch license plate (kenteken) is visible in any photo or text, include it in \"plate\" (e.g. \"AB-123-C\"), otherwise \"\".\n"
            : "";
        string plateSchema = isCar ? ",\"plate\":\"Dutch plate like AB-123-C or empty\"" : "";

        return
            "You are grading a Dutch second-hand listing for a repair-and-resell buyer.\n" +
            "First decide if this listing actually matches what the buyer wants (match: true/false). Set match=false for accessories, brackets, cables, empty boxes, games, manuals, wrong products, OR when photos clearly show a different product/model than the title.\n" +
            "Set stock_photo=true if the photos are manufacturer/retailer stock renders, catalog cutouts on white background, or webshop screenshots instead of real seller photos (do NOT give BUY when stock_photo=true).\n" +
            "Also inspect the text AND attached photos for damage (cracked LCD panels, vertical lines, ink bleed, water damage, bent pins, degraded battery <80%, missing parts).\n" +
            "Ground your resale estimate and verdict in the observed Dutch typical market price, formula maxBuy, shipping, and repair reserve below (do not invent inflated retail prices, and do not say BUY if asking price exceeds formula maxBuy).\n" +
            auctionInstruction +
            stockInstruction +
            carInstruction +
            $"Search: {rule.Query} (buyer max budget: €{rule.MaxPrice})\n" +
            intentLine +
            fbBlock +
            $"Title: {ad.Title}\n" +
            $"Price: {ad.PriceText} (Highest bid: {(ad.HighestBid > 0 ? Listing.FormatEuro(ad.HighestBid) : "none")}, Typical: {typical}, Shipping: {shipStr}{repairStr}{batteryStr}{maxBuyStr}{profitStr})\n" +
            $"Condition: {ad.Condition}\n" +
            $"Description:\n{desc}\n\n" +
            "Respond with ONLY valid JSON (no markdown fences) with these exact keys:\n" +
            "{\"match\":true,\"stock_photo\":false,\"type\":\"short item type like monitor|gpu|console|pc|car|accessory|game|part\",\"verdict\":\"BUY|MAYBE|SKIP\",\"reason\":\"max 18 words in English explaining match/damage/value\",\"resale\":\"grounded Dutch resale like €120-150\",\"max_bid\":\"suggested max buy price like €55\",\"opener\":\"1 short natural Dutch message to send seller\"" + plateSchema + "}";
    }

    private async Task<string> CallGeminiAsync(
        string apiKey, string model, string prompt, List<(string MimeType, string Base64)> images)
    {
        List<object> parts = new List<object> { new { text = prompt } };
        foreach (var img in images)
        {
            parts.Add(new
            {
                inline_data = new { mime_type = img.MimeType, data = img.Base64 }
            });
        }

        object payload = new
        {
            contents = new[] { new { parts } },
            generationConfig = new { temperature = 0.2, responseMimeType = "application/json" }
        };

        string url =
            $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";

        using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Add("x-goog-api-key", apiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await aiClient.SendAsync(req);
        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync();
        using JsonDocument doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("candidates", out JsonElement candidates) ||
            candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0)
        {
            return "";
        }

        if (!candidates[0].TryGetProperty("content", out JsonElement contentEl) ||
            !contentEl.TryGetProperty("parts", out JsonElement partsEl) ||
            partsEl.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        // Skip thinking parts (thought: true) so Gemini 2.5 Flash returns the actual JSON output part
        string fallback = "";
        foreach (JsonElement part in partsEl.EnumerateArray())
        {
            if (!part.TryGetProperty("text", out JsonElement textEl) || textEl.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string text = textEl.GetString() ?? "";
            bool isThought = part.TryGetProperty("thought", out JsonElement thEl) && thEl.ValueKind == JsonValueKind.True;
            if (!isThought && !string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
            if (fallback == "")
            {
                fallback = text;
            }
        }

        return fallback;
    }

    private async Task<string> CallClaudeAsync(
        string apiKey, string model, string prompt, List<(string MimeType, string Base64)> images, int maxTokens)
    {
        List<object> content = new List<object>();
        foreach (var img in images)
        {
            string mime = img.MimeType.ToLowerInvariant() switch
            {
                "image/jpg" => "image/jpeg",
                "image/jpeg" or "image/png" or "image/gif" or "image/webp" => img.MimeType.ToLowerInvariant(),
                _ => ""
            };
            if (mime == "")
            {
                continue;
            }
            content.Add(new
            {
                type = "image",
                source = new { type = "base64", media_type = mime, data = img.Base64 }
            });
        }
        content.Add(new { type = "text", text = prompt });

        object payload = new
        {
            model,
            max_tokens = maxTokens,
            temperature = 0.2,
            messages = new[] { new { role = "user", content } }
        };

        using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages");
        req.Headers.Add("x-api-key", apiKey);
        req.Headers.Add("anthropic-version", "2023-06-01");
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await aiClient.SendAsync(req);
        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync();
        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("content", out JsonElement blocks) && blocks.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement block in blocks.EnumerateArray())
            {
                if (block.ValueKind == JsonValueKind.Object &&
                    block.TryGetProperty("type", out JsonElement typeEl) &&
                    typeEl.ValueKind == JsonValueKind.String &&
                    typeEl.GetString() == "text" &&
                    block.TryGetProperty("text", out JsonElement textEl) &&
                    textEl.ValueKind == JsonValueKind.String)
                {
                    return textEl.GetString() ?? "";
                }
            }
        }
        return "";
    }

    private async Task<string> CallOpenAiCompatibleAsync(
        string endpoint, string apiKey, string model, string prompt, List<(string MimeType, string Base64)> images, int maxTokens)
    {
        List<object> content = new List<object> { new { type = "text", text = prompt } };
        foreach (var img in images)
        {
            content.Add(new
            {
                type = "image_url",
                image_url = new { url = $"data:{img.MimeType};base64,{img.Base64}" }
            });
        }

        object payload = new
        {
            model,
            max_tokens = maxTokens,
            temperature = 0.2,
            messages = new[] { new { role = "user", content } }
        };

        using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await aiClient.SendAsync(req);
        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync();
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString() ?? "";
    }

    private async Task<string> CallOllamaAsync(
        string baseUrl, string model, string prompt, List<(string MimeType, string Base64)> images)
    {
        string endpoint = (string.IsNullOrWhiteSpace(baseUrl) ? "http://localhost:11434" : baseUrl.TrimEnd('/')) + "/api/chat";
        object message = images.Count > 0
            ? new { role = "user", content = prompt, images = images.Select(i => i.Base64).ToArray() }
            : (object)new { role = "user", content = prompt };

        object payload = new
        {
            model,
            stream = false,
            format = "json",
            messages = new[] { message }
        };

        using StringContent body = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await aiClient.PostAsync(endpoint, body);
        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync();
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("message").GetProperty("content").GetString() ?? "";
    }

    public static AiGradeResult? ParseGradeJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        int start = raw.IndexOf('{');
        int end = raw.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }

        string json = raw.Substring(start, end - start + 1);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            bool match = true;
            bool hasMatch = false;
            if (root.TryGetProperty("match", out JsonElement mEl))
            {
                if (mEl.ValueKind == JsonValueKind.True) { match = true; hasMatch = true; }
                else if (mEl.ValueKind == JsonValueKind.False) { match = false; hasMatch = true; }
                else if (mEl.ValueKind == JsonValueKind.String && bool.TryParse(mEl.GetString(), out bool parsedMatch))
                {
                    match = parsedMatch;
                    hasMatch = true;
                }
            }

            string verdict = ReadJsonString(root, "verdict").ToUpperInvariant();
            if (verdict != "BUY" && verdict != "MAYBE" && verdict != "SKIP")
            {
                if (!hasMatch)
                {
                    return null;
                }
                verdict = match ? "MAYBE" : "SKIP";
            }

            bool stockPhoto = false;
            if (root.TryGetProperty("stock_photo", out JsonElement spEl))
            {
                if (spEl.ValueKind == JsonValueKind.True) stockPhoto = true;
                else if (spEl.ValueKind == JsonValueKind.String && bool.TryParse(spEl.GetString(), out bool parsedSp))
                {
                    stockPhoto = parsedSp;
                }
            }

            return new AiGradeResult
            {
                Match = match,
                StockPhoto = stockPhoto,
                ItemType = ReadJsonString(root, "type"),
                Verdict = verdict,
                Reason = ReadJsonString(root, "reason"),
                Resale = ReadJsonString(root, "resale"),
                MaxBid = ReadJsonString(root, "max_bid"),
                Plate = ReadJsonString(root, "plate"),
                Opener = ReadJsonString(root, "opener")
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ReadJsonString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement el))
        {
            return "";
        }

        return el.ValueKind switch
        {
            JsonValueKind.String => (el.GetString() ?? "").Trim(),
            JsonValueKind.Number => el.GetRawText().Trim(),
            _ => ""
        };
    }

    private void RolloverDayUnlocked()
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        if (today != usageDate)
        {
            usageDate = today;
            callsToday = 0;
        }
    }
}
