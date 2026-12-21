using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

public class Telegram : IAlertNotifier, ICommandTransport
{
    public string ChannelName => "telegram";

    private const int MaxMessageLength = 4000;
    private const int MaxCaptionLength = 1024;
    private static readonly Regex HtmlTags = new Regex("<[^>]+>", RegexOptions.Compiled);

    private readonly HttpClient client;
    private HttpClient pollClient;
    private readonly string token;
    private readonly string chatId;

    public Telegram(HttpClient client, string token, string chatId, HttpClient? pollClient = null)
    {
        this.client = client;
        this.pollClient = pollClient ?? client;
        this.token = token;
        this.chatId = chatId;
    }

    public void SetPollClient(HttpClient customPollClient)
    {
        pollClient = customPollClient ?? client;
    }

    public static string InlineKeyboard(IEnumerable<IEnumerable<object>> rows)
    {
        return JsonSerializer.Serialize(new { inline_keyboard = rows });
    }

    public static object CallbackButton(string text, string callbackData)
    {
        return new { text, callback_data = callbackData };
    }

    public static object UrlButton(string text, string url)
    {
        return new { text, url };
    }

    public static string ListingButtons(string fullUrl, string itemId, bool watching, bool dutch = false, string source = "Marktplaats", bool isAuction = false)
    {
        string openLabel = source.ToLowerInvariant() switch
        {
            "tweakers" => "🔗 Bekijk op Tweakers",
            "2dehands.be" => "🔗 Bekijk op 2dehands.be",
            "coolblue tweedekans" => "🔗 Bekijk op Coolblue",
            "vinted" => "🔗 Bekijk op Vinted",
            "ebay.de" => "🔗 Bekijk op eBay.de",
            _ => "🔗 Bekijk op Marktplaats"
        };

        bool isMarktplaats = source.Equals("Marktplaats", StringComparison.OrdinalIgnoreCase);
        bool isRetailOutlet = source.Equals("Coolblue Tweedekans", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(itemId) || Encoding.UTF8.GetByteCount(itemId) > 50)
        {
            return InlineKeyboard(new[]
            {
                new[] { UrlButton(openLabel, fullUrl) }
            });
        }

        List<object> feedbackButtons = new List<object>();
        if (!isRetailOutlet && !isAuction)
        {
            feedbackButtons.Add(CallbackButton(dutch ? "💬 Bericht" : "💬 Copy msg", $"msg:{itemId}"));
        }
        feedbackButtons.Add(CallbackButton(dutch ? "👍 Goed" : "👍 Good", $"fb:good:{itemId}"));
        feedbackButtons.Add(CallbackButton(dutch ? "👎 Rommel" : "👎 Junk", $"fb:bad:{itemId}"));
        object[] feedbackRow = feedbackButtons.ToArray();

        if (!isMarktplaats)
        {
            return InlineKeyboard(new[]
            {
                new[] { UrlButton(openLabel, fullUrl) },
                feedbackRow
            });
        }

        string watchLabel = dutch
            ? (watching ? "✅ Gevolgd" : "👀 Volgen")
            : (watching ? "✅ Watching" : "👀 Watch");
        return InlineKeyboard(new[]
        {
            new[]
            {
                UrlButton(openLabel, fullUrl),
                CallbackButton(watchLabel, $"w:{itemId}")
            },
            feedbackRow
        });
    }

    public async Task SetCommands(object commands)
    {
        string commandsJson = JsonSerializer.Serialize(commands);
        await PostAsync("setMyCommands", new Dictionary<string, string>
        {
            ["commands"] = commandsJson
        });
    }

    public async Task<string> GetUpdatesJson(long offset, int timeoutSeconds = 0)
    {
        Dictionary<string, string> fields = new Dictionary<string, string>
        {
            ["offset"] = offset.ToString()
        };
        if (timeoutSeconds > 0)
        {
            fields["timeout"] = timeoutSeconds.ToString();
        }
        return await PostAsync("getUpdates", fields, pollClient);
    }

    public async Task SendText(string text, string replyMarkup = "", string parseMode = "", bool silent = false)
    {
        List<string> chunks = SplitIntoChunks(text, MaxMessageLength, isHtml: parseMode.Equals("HTML", StringComparison.OrdinalIgnoreCase));
        for (int i = 0; i < chunks.Count; i++)
        {
            Dictionary<string, string> fields = new Dictionary<string, string>
            {
                ["chat_id"] = chatId,
                ["text"] = chunks[i]
            };

            if (parseMode != "")
            {
                fields["parse_mode"] = parseMode;
            }

            if (silent)
            {
                fields["disable_notification"] = "true";
            }

            if (replyMarkup != "" && i == chunks.Count - 1)
            {
                fields["reply_markup"] = replyMarkup;
            }

            await PostAsync("sendMessage", fields);
        }
    }

    public async Task SendDocument(byte[] fileBytes, string fileName, string caption = "")
    {
        string mediaType = fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
            ? "text/plain"
            : "application/zip";
        for (int attempt = 0; attempt < 3; attempt++)
        {
            using MultipartFormDataContent form = new MultipartFormDataContent();
            form.Add(new StringContent(chatId), "chat_id");
            if (caption != "")
            {
                form.Add(new StringContent(caption), "caption");
            }

            ByteArrayContent fileContent = new ByteArrayContent(fileBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            form.Add(fileContent, "document", fileName);

            using HttpResponseMessage response =
                await pollClient.PostAsync($"https://api.telegram.org/bot{token}/sendDocument", form);
            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 2)
            {
                string body = await response.Content.ReadAsStringAsync();
                int retryAfter = ExtractRetryAfterSeconds(body);
                await Task.Delay(TimeSpan.FromSeconds(retryAfter));
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                string errBody = await response.Content.ReadAsStringAsync();
                throw new HttpRequestException($"Telegram sendDocument HTTP {(int)response.StatusCode}: {ExtractErrorDescription(errBody)}");
            }
            return;
        }
    }

    public async Task<byte[]?> DownloadFileAsync(string fileId)
    {
        string json = await PostAsync("getFile", new Dictionary<string, string>
        {
            ["file_id"] = fileId
        });
        using JsonDocument doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("result", out JsonElement result) ||
            !result.TryGetProperty("file_path", out JsonElement pathEl))
        {
            return null;
        }

        string filePath = pathEl.GetString() ?? "";
        if (filePath == "")
        {
            return null;
        }

        return await pollClient.GetByteArrayAsync($"https://api.telegram.org/file/bot{token}/{filePath}");
    }

    public async Task EditMessage(long messageId, string text, string replyMarkup = "", string parseMode = "")
    {
        if (text.Length > MaxMessageLength)
        {
            if (parseMode.Equals("HTML", StringComparison.OrdinalIgnoreCase))
            {
                text = SafeTruncate(WebUtility.HtmlDecode(HtmlTags.Replace(text, "")), MaxMessageLength - 4);
                parseMode = "";
            }
            else
            {
                text = SafeTruncate(text, MaxMessageLength - 4);
            }
        }

        Dictionary<string, string> fields = new Dictionary<string, string>
        {
            ["chat_id"] = chatId,
            ["message_id"] = messageId.ToString(),
            ["text"] = text
        };

        if (parseMode != "")
        {
            fields["parse_mode"] = parseMode;
        }

        if (replyMarkup != "")
        {
            fields["reply_markup"] = replyMarkup;
        }

        try
        {
            await PostAsync("editMessageText", fields);
        }
        catch (HttpRequestException ex)
        {
            if (!ex.Message.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
            {
                BotLog.Write($"Telegram editMessageText failed: {ex.Message}");
            }
        }
    }

    public async Task EditMessageCaption(long messageId, string caption, string replyMarkup = "", string parseMode = "")
    {
        Dictionary<string, string> fields = new Dictionary<string, string>
        {
            ["chat_id"] = chatId,
            ["message_id"] = messageId.ToString(),
            ["caption"] = caption
        };

        if (parseMode != "")
        {
            fields["parse_mode"] = parseMode;
        }

        if (replyMarkup != "")
        {
            fields["reply_markup"] = replyMarkup;
        }

        try
        {
            await PostAsync("editMessageCaption", fields);
        }
        catch (HttpRequestException ex)
        {
            if (!ex.Message.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
            {
                BotLog.Write($"Telegram editMessageCaption failed: {ex.Message}");
            }
        }
    }

    // Returns false if Telegram refused (e.g. message older than 48h).
    public async Task<bool> DeleteMessage(long messageId)
    {
        try
        {
            await PostAsync("deleteMessage", new Dictionary<string, string>
            {
                ["chat_id"] = chatId,
                ["message_id"] = messageId.ToString()
            });
            return true;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    public async Task EditReplyMarkup(long messageId, string replyMarkup)
    {
        Dictionary<string, string> fields = new Dictionary<string, string>
        {
            ["chat_id"] = chatId,
            ["message_id"] = messageId.ToString(),
            ["reply_markup"] = replyMarkup
        };

        try
        {
            await PostAsync("editMessageReplyMarkup", fields);
        }
        catch (HttpRequestException ex)
        {
            if (!ex.Message.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
            {
                BotLog.Write($"Telegram editMessageReplyMarkup failed: {ex.Message}");
            }
        }
    }

    public async Task AnswerCallbackQuery(string callbackQueryId, string text = "")
    {
        Dictionary<string, string> fields = new Dictionary<string, string>
        {
            ["callback_query_id"] = callbackQueryId
        };
        if (text != "")
        {
            fields["text"] = text;
        }

        try
        {
            await PostAsync("answerCallbackQuery", fields);
        }
        catch
        {
        }
    }

    public async Task<long> SendListing(Listing ad, bool night, string alert, bool isWatched = false, bool dutch = false)
    {
        var result = await SendListingDetailed(ad, night, alert, isWatched, dutch, aiPending: false);
        return result.MessageId;
    }

    public async Task<AlertSendResult> SendListingAlertAsync(
        Listing ad,
        bool night,
        string alert,
        bool isWatched = false,
        bool dutch = false,
        bool aiPending = false)
    {
        var (msgId, isPhoto) = await SendListingDetailed(ad, night, alert, isWatched, dutch, aiPending);
        return new AlertSendResult(new[]
        {
            new SentAlertReceipt(ChannelName, msgId.ToString(System.Globalization.CultureInfo.InvariantCulture), isPhoto)
        });
    }

    public async Task EditListingAlertAsync(
        AlertSendResult receipt,
        Listing ad,
        string alert,
        bool isWatched = false,
        bool dutch = false)
    {
        foreach (SentAlertReceipt r in receipt.Receipts)
        {
            if (r.Channel.Equals(ChannelName, StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(r.MessageId, out long msgId) && msgId > 0)
            {
                await EditListingMessage(msgId, r.IsPhoto, ad, alert, isWatched, dutch);
            }
        }
    }

    public Task SendPlainTextAsync(string text, bool silent = false)
    {
        return SendText(text, silent: silent);
    }

    // Notification sound policy:
    // - AI MAYBE / SKIP are always silent 24/7.
    // - Catalog-graded deals: ONLY Steal and Bargain ping loudly; Good, Check, and Bidding arrive silently 24/7.
    // - Ungraded/unknown products (DealGrade.None): loud during daytime, silent at night unless alert header is set.
    public static bool ShouldSendSilently(Listing ad, bool night, string alert)
    {
        if (!string.IsNullOrEmpty(ad.FarPickupNotice) || ad.LowPriorityAccessory || ad.IsLikelyRepostSilent)
        {
            return true;
        }

        if (ad.AiVerdict.Equals("MAYBE", StringComparison.OrdinalIgnoreCase) ||
            ad.AiVerdict.Equals("SKIP", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (ad.DealGrade != DealGrade.None)
        {
            if (!DealGrader.ShouldPingLoudly(ad.DealGrade))
            {
                return true;
            }

            return night && alert == "";
        }

        return night && alert == "";
    }

    public async Task<(long MessageId, bool IsPhoto)> SendListingDetailed(
        Listing ad,
        bool night,
        string alert,
        bool isWatched = false,
        bool dutch = false,
        bool aiPending = false)
    {
        string message = BuildListingMessageBody(ad, alert, dutch, aiPending);
        string fullUrl = FullListingUrl(ad);
        string replyMarkup = ListingButtons(fullUrl, ad.Id, isWatched, dutch, ad.Source, ad.IsAuction);

        bool silent = ShouldSendSilently(ad, night, alert);
        string photoCaption = message;
        if (ad.Photo != "" && PlainTextLength(photoCaption) > MaxCaptionLength)
        {
            photoCaption = BuildListingMessageBody(ad, alert, dutch, aiPending, maxDescriptionLength: 60);
        }
        if (ad.Photo != "" && PlainTextLength(photoCaption) > MaxCaptionLength)
        {
            photoCaption = BuildListingMessageBody(ad, alert, dutch, aiPending, maxDescriptionLength: 0);
        }
        if (ad.Photo != "" && PlainTextLength(photoCaption) > MaxCaptionLength)
        {
            photoCaption = BuildListingMessageBody(ad, alert, dutch, aiPending, maxDescriptionLength: 0, compact: true);
        }

        if (ad.Photo != "" && PlainTextLength(photoCaption) <= MaxCaptionLength)
        {
            try
            {
                Dictionary<string, string> photoFields = new Dictionary<string, string>
                {
                    ["chat_id"] = chatId,
                    ["photo"] = ad.Photo,
                    ["caption"] = photoCaption,
                    ["parse_mode"] = "HTML",
                    ["reply_markup"] = replyMarkup
                };
                if (silent)
                {
                    photoFields["disable_notification"] = "true";
                }

                string photoJson = await PostAsync("sendPhoto", photoFields);
                return (ExtractMessageId(photoJson), true);
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException)
            {
                BotLog.Write($"Photo message failed ({ex.Message}), sending as text instead.");
            }
        }

        string textParseMode = "HTML";
        if (PlainTextLength(message) > MaxMessageLength)
        {
            message = SafeTruncate(WebUtility.HtmlDecode(HtmlTags.Replace(message, "")), MaxMessageLength - 4);
            textParseMode = "";
        }

        Dictionary<string, string> textFields = new Dictionary<string, string>
        {
            ["chat_id"] = chatId,
            ["text"] = message,
            ["reply_markup"] = replyMarkup
        };
        if (textParseMode != "")
        {
            textFields["parse_mode"] = textParseMode;
        }
        if (silent)
        {
            textFields["disable_notification"] = "true";
        }

        string textJson = await PostAsync("sendMessage", textFields);
        return (ExtractMessageId(textJson), false);
    }

    public async Task EditListingMessage(
        long messageId,
        bool isPhotoMessage,
        Listing ad,
        string alert,
        bool isWatched = false,
        bool dutch = false)
    {
        if (messageId <= 0)
        {
            return;
        }

        string fullUrl = FullListingUrl(ad);
        string replyMarkup = ListingButtons(fullUrl, ad.Id, isWatched, dutch, ad.Source, ad.IsAuction);
        string message = BuildListingMessageBody(ad, alert, dutch, aiPending: false);

        if (isPhotoMessage)
        {
            string parseMode = "HTML";
            if (PlainTextLength(message) > MaxCaptionLength)
            {
                message = BuildListingMessageBody(ad, alert, dutch, aiPending: false, maxDescriptionLength: 60);
            }
            if (PlainTextLength(message) > MaxCaptionLength)
            {
                message = BuildListingMessageBody(ad, alert, dutch, aiPending: false, maxDescriptionLength: 0);
            }
            if (PlainTextLength(message) > MaxCaptionLength)
            {
                message = BuildListingMessageBody(ad, alert, dutch, aiPending: false, maxDescriptionLength: 0, compact: true);
            }
            if (PlainTextLength(message) > MaxCaptionLength)
            {
                message = SafeTruncate(WebUtility.HtmlDecode(HtmlTags.Replace(message, "")), MaxCaptionLength - 4);
                parseMode = "";
            }
            await EditMessageCaption(messageId, message, replyMarkup, parseMode);
        }
        else
        {
            await EditMessage(messageId, message, replyMarkup, parseMode: "HTML");
        }
    }

    public static string BuildListingMessageBody(
        Listing ad,
        string alert,
        bool dutch,
        bool aiPending = false,
        int maxDescriptionLength = 150,
        bool compact = false)
    {
        string place = ad.City;
        if (ad.DistanceKm >= 0)
        {
            place += $" ({ad.DistanceKm} km)";
        }

        StringBuilder sb = new StringBuilder();
        bool isCheckSellerAlert = alert.Contains("CHECK SELLER", StringComparison.OrdinalIgnoreCase);
        if (alert != "")
        {
            sb.Append(alert.StartsWith("⚠", StringComparison.Ordinal)
                ? $"<b>{Encode(alert)}</b>\n\n"
                : $"🚨 <b>{Encode(alert)}</b> 🚨\n\n");
        }

        string sourceHeader = ad.Source.ToLowerInvariant() switch
        {
            "tweakers" => "🔧 <b>Tweakers V&amp;A</b>\n",
            "2dehands.be" => "🇧🇪 <b>2dehands.be</b>\n",
            "coolblue tweedekans" => "🔵 <b>Coolblue Tweedekans</b>\n",
            "vinted" => "🛍️ <b>Vinted</b>" + (ad.CountryCode != "" ? $" ({Encode(ad.CountryCode)})" : "") + "\n",
            "ebay.de" when ad.IsAuction => "🔨 <b>eBay.de Auction</b>\n",
            "ebay.de" => "🇩🇪 <b>eBay.de</b>\n",
            _ => ""
        };
        if (sourceHeader != "")
        {
            sb.Append(sourceHeader);
        }

        sb.Append($"<b>{Encode(ad.Title)}</b>\n");

        if (HardwareLot.Detect(ad.Title, ad.Description, ad.PriceType) is { } lot)
        {
            string lotNotice = lot.Notice(ad, dutch);
            string formattedLot = lotNotice.StartsWith("📦 ", StringComparison.Ordinal)
                ? $"📦 {Encode(lotNotice.Substring("📦 ".Length))}"
                : Encode(lotNotice);
            sb.Append(formattedLot).Append('\n');
        }
        if (ad.LowPriorityAccessory)
        {
            string lpDetail = ad.LowPriorityReason != "" ? $" ({Encode(ad.LowPriorityReason)})" : "";
            sb.Append(dutch
                ? $"📎 <b>Lage prioriteit</b> — lijkt accessoire{lpDetail}\n"
                : $"📎 <b>Low priority</b> — accessory-only phrasing{lpDetail}\n");
        }
        if (!string.IsNullOrEmpty(ad.SafetyOldPostNote))
        {
            string oldNote = ad.SafetyOldPostNote.StartsWith("🔁 ", StringComparison.Ordinal)
                ? $"🔁 {Encode(ad.SafetyOldPostNote.Substring("🔁 ".Length))}"
                : Encode(ad.SafetyOldPostNote);
            sb.Append($"<b>{oldNote}</b>\n");
        }
        else if (ad.IsPushedUp)
        {
            sb.Append(dutch
                ? "🔁 <b>pushed up</b> (oudere advertentie)\n"
                : "🔁 <b>pushed up</b> (older listing)\n");
        }

        if (!string.IsNullOrEmpty(ad.FarPickupNotice))
        {
            string notice = ad.FarPickupNotice.StartsWith("📦 ", StringComparison.Ordinal)
                ? $"📦 {Encode(ad.FarPickupNotice.Substring("📦 ".Length))}"
                : Encode(ad.FarPickupNotice);
            sb.Append($"<b>{notice}</b>\n");
        }

        if (ad.OverBudget && ad.UserBudget > 0)
        {
            sb.Append($"💸 <b>Over budget</b> (budget: {Listing.FormatEuro(ad.UserBudget)})\n");
        }

        if (Filters.IsRiskyNewAccount(ad))
        {
            sb.Append(dutch
                ? "🚨 <b>NIEUW ONGEVERIFIEERD ACCOUNT</b> (0 jr · 0 reviews) — let op!\n"
                : "🚨 <b>NEW UNVERIFIED ACCOUNT</b> (0 yr · 0 reviews) — verify seller!\n");
        }

        if (ad.UsedFallbackParse)
        {
            string note = ad.FallbackParseNote != "" ? $" ({Encode(ad.FallbackParseNote)})" : "";
            sb.Append(dutch
                ? $"⚠️ <b>Fallback-parse{note}</b> — controleer prijs op de site\n"
                : $"⚠️ <b>Fallback parse{note}</b> — verify price on site\n");
        }

        if (ad.IsStockPhoto)
        {
            string stockDetail = ad.StockPhotoWarning != "" ? $" ({Encode(ad.StockPhotoWarning)})" : "";
            sb.Append(dutch
                ? $"🖼️ <b>Stock/catalogusfoto{stockDetail}</b> — vraag om echte foto's\n"
                : $"🖼️ <b>Stock/catalog photo{stockDetail}</b> — ask for real photos\n");
        }

        bool reliableTypical = Filters.HasReliableLaptopTypical(ad);
        if (ad.DealGrade != DealGrade.None)
        {
            string gradeBadge = DealGrader.FormatGradeBadge(ad.DealGrade, dutch);
            if (reliableTypical && ad.DealGrade is DealGrade.Steal or DealGrade.Bargain or DealGrade.Good && ad.CatalogNormalPrice > 0)
            {
                int pctDisplay = (int)Math.Round(ad.DealPctUnder);
                string prodTag = ad.CatalogProductName != "" ? $"{Encode(ad.CatalogProductName)} " : "";
                string srcTag = ad.CatalogIsFallback ? "catalog" : $"{ad.CatalogSampleCount} ads";
                sb.Append($"<b>{gradeBadge}</b> · {pctDisplay}% under {prodTag}normal {Listing.FormatEuro(ad.CatalogNormalPrice)} ({srcTag}) · save <b>{Listing.FormatEuro(ad.DealSavingEuros)}</b>\n");
            }
            else if (ad.DealGrade == DealGrade.Check)
            {
                // #32: keep the deal estimate and seller risk warning visible together as separate signals.
                if (reliableTypical && ad.CatalogNormalPrice > 0 &&
                    ad.PriceDealGrade is DealGrade.Steal or DealGrade.Bargain or DealGrade.Good)
                {
                    string priceBadge = DealGrader.FormatGradeBadge(ad.PriceDealGrade, dutch);
                    int pctDisplay = (int)Math.Round(ad.DealPctUnder);
                    string prodTag = ad.CatalogProductName != "" ? $"{Encode(ad.CatalogProductName)} " : "";
                    string srcTag = ad.CatalogIsFallback ? "catalog" : $"{ad.CatalogSampleCount} ads";
                    sb.Append($"<b>{priceBadge}</b> · {pctDisplay}% under {prodTag}normal {Listing.FormatEuro(ad.CatalogNormalPrice)} ({srcTag}) · save <b>{Listing.FormatEuro(ad.DealSavingEuros)}</b>\n");
                }
                string whyText = !string.IsNullOrEmpty(ad.SellerRiskWarning) ? ad.SellerRiskWarning : ad.DealGradeReason;
                string why = whyText != "" ? $" · {Encode(whyText)}" : "";
                sb.Append($"<b>{gradeBadge}</b>{why}\n");
            }
            else if (ad.DealGrade == DealGrade.Bidding)
            {
                string normTag = reliableTypical && ad.CatalogNormalPrice > 0 ? $" · normal {Listing.FormatEuro(ad.CatalogNormalPrice)}" : "";
                sb.Append($"<b>{gradeBadge}</b>{normTag}\n");
            }
        }
        else if (reliableTypical && ad.Price > 0 && ad.TypicalPrice > 0 && !ad.IsAuction && !ad.IsStockPhoto && !ad.UsedFallbackParse && !ad.LikelyBusiness &&
            ad.SellerType != "TRADER" && !Filters.IsRiskyNewAccount(ad) && !ad.CrossSellerRepost &&
            !isCheckSellerAlert && !Filters.IsTooGoodToBeTrue(ad))
        {
            int pctUnder = (int)Math.Round((ad.TypicalPrice - ad.Price) / ad.TypicalPrice * 100);
            if (pctUnder >= 30)
            {
                string privateTag = ad.SellerType == "CONSUMER" ? " · private seller" : "";
                sb.Append($"⭐ <b>Great deal</b> · {pctUnder}% under typical{privateTag}\n");
            }
            else if (pctUnder >= 20)
            {
                sb.Append($"👍 <b>Good price</b> · {pctUnder}% under typical\n");
            }
        }

        sb.Append($"💶 {Encode(ad.PriceText)}");
        if (ad.Condition != "")
        {
            sb.Append($" · 🏷️ {Encode(ad.Condition)}");
        }
        sb.Append('\n');

        if (ad.IsAuction && ad.AuctionEndsAtUtc > DateTime.MinValue)
        {
            DateTime localEnd = ad.AuctionEndsAtUtc.ToLocalTime();
            TimeSpan left = ad.AuctionEndsAtUtc - DateTime.UtcNow;
            string leftText = left.TotalMinutes <= 0
                ? (dutch ? "afgelopen" : "ended")
                : (left.TotalHours >= 1
                    ? $"{(int)left.TotalHours}h {left.Minutes}m" + (dutch ? " resterend" : " left")
                    : $"{Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))}m" + (dutch ? " resterend" : " left"));
            sb.Append(dutch
                ? $"⏳ Eindigt om <b>{localEnd:HH:mm}</b> ({leftText})\n"
                : $"⏳ Ends at <b>{localEnd:HH:mm}</b> ({leftText})\n");
        }

        if (ad.BonusInfo != "")
        {
            sb.Append($"🎁 <b>Bonus:</b> {Encode(ad.BonusInfo)}\n");
        }
        if (!string.IsNullOrEmpty(ad.BundleValuationSummary))
        {
            string bvs = ad.BundleValuationSummary.StartsWith("🧩 ", StringComparison.Ordinal)
                ? $"🧩 {Encode(ad.BundleValuationSummary.Substring("🧩 ".Length))}"
                : Encode(ad.BundleValuationSummary);
            sb.Append($"{bvs}\n");
        }

        string carLine = ad.FormatCarSummaryLine();
        if (carLine != "")
        {
            sb.Append($"{Encode(carLine)}\n");
        }

        if (ad.RdwInfo != null)
        {
            RdwVehicleInfo rdw = ad.RdwInfo;
            List<string> rdwParts = new List<string>();
            if (rdw.Brand != "" || rdw.Model != "") rdwParts.Add($"{rdw.Brand} {rdw.Model}".Trim());
            if (rdw.FirstRegistration != "") rdwParts.Add($"1st reg {rdw.FirstRegistration}");
            if (rdw.ApkExpiry != "") rdwParts.Add(rdw.ApkExpired ? $"⚠️ APK EXPIRED ({rdw.ApkExpiry})" : $"APK {rdw.ApkExpiry}");
            if (rdw.Insured != "") rdwParts.Add(rdw.Insured.Equals("Nee", StringComparison.OrdinalIgnoreCase) ? "⚠️ NOT INSURED" : $"Insured: {rdw.Insured}");
            if (rdw.OdometerJudgment != "") rdwParts.Add(rdw.OdometerJudgment.Contains("Onlogisch", StringComparison.OrdinalIgnoreCase) ? $"⚠️ KM: {rdw.OdometerJudgment}" : $"KM: {rdw.OdometerJudgment}");
            if (rdw.WaitingForInspection) rdwParts.Add("⚠️ WOK");
            if (rdw.Exported) rdwParts.Add("⚠️ Exported");
            sb.Append($"🪪 <b>RDW [{Encode(rdw.Plate)}]:</b> {Encode(string.Join(" · ", rdwParts))}\n");
            if (rdw.TitleMismatchWarning != "")
            {
                sb.Append($"🚨 <b>PLATE MISMATCH:</b> {Encode(rdw.TitleMismatchWarning)}\n");
            }
        }

        if (ad.Price == 0 && ad.MentionedPrice > 0)
        {
            sb.Append($"💬 Mentions {Listing.FormatEuro(ad.MentionedPrice)} in description\n");
        }

        if (ad.OldPrice > 0)
        {
            sb.Append($"📉 Price drop: {Listing.FormatEuro(ad.OldPrice)} → {Listing.FormatEuro(ad.Price)}\n");
        }

        bool gradeShowedNormalPrice =
            (ad.DealGrade is DealGrade.Steal or DealGrade.Bargain or DealGrade.Good or DealGrade.Bidding) &&
            ad.CatalogNormalPrice > 0;

        if (gradeShowedNormalPrice)
        {
            if (ad.ComputedMaxBuy > 0)
            {
                sb.Append($"🎯 Max buy {Listing.FormatEuro(ad.ComputedMaxBuy)}\n");
            }
        }
        else if (reliableTypical && ad.TypicalPrice > 0)
        {
            int difference = (int)Math.Round((ad.Price - ad.TypicalPrice) / ad.TypicalPrice * 100);
            string compared = difference <= 0 ? $"{-difference}% under" : $"{difference}% over";
            string poolDesc = ad.TypicalVariantLabel != ""
                ? $"{Encode(ad.TypicalVariantLabel)}, {ad.TypicalCount} ads"
                : $"{ad.TypicalCount} similar listings";
            string maxBuyTag = ad.ComputedMaxBuy > 0 ? $" · 🎯 Max buy {Listing.FormatEuro(ad.ComputedMaxBuy)}" : "";
            sb.Append($"📊 Typical {Listing.FormatEuro(ad.TypicalPrice)} ({poolDesc}) · {compared}{maxBuyTag}\n");
        }

        if (!string.IsNullOrEmpty(ad.LaptopKeyboardEra) &&
            !ad.LaptopKeyboardEra.Equals("unknown", StringComparison.OrdinalIgnoreCase))
        {
            string cueNote = ad.LaptopKeyboardCue != "" ? $" ({Encode(ad.LaptopKeyboardCue)})" : "";
            sb.Append($"⌨️ Laptop era: <b>{Encode(ad.LaptopKeyboardEra)}</b>{cueNote}\n");
        }

        if (ad.EstimatedProfit.HasValue)
        {
            bool ebayShipIncluded = ad.Source.Equals("eBay.de", StringComparison.OrdinalIgnoreCase);
            string shipNote = !ebayShipIncluded && ad.EstimatedShipping > 0 ? $" − {Listing.FormatEuro(ad.EstimatedShipping)} ship" : "";
            string repairNote = ad.EstimatedRepairCost > 0 ? $" − {Listing.FormatEuro(ad.EstimatedRepairCost)} repair" : "";
            sb.Append($"💵 Est. profit: <b>{FlipTracker.FormatSignedEuro(ad.EstimatedProfit.Value)}</b> (85% typical{shipNote}{repairNote})\n");
        }
        else if (ad.EstimatedRepairCost > 0)
        {
            string repairDetail = ad.RepairCostSummary != "" ? $" ({Encode(ad.RepairCostSummary)})" : "";
            sb.Append($"🔧 Repair reserve: <b>−{Listing.FormatEuro(ad.EstimatedRepairCost)}</b>{repairDetail}\n");
        }

        if (ad.BatteryHealthPct > 0)
        {
            if (ad.BatteryHealthPct < 80)
            {
                string penNote = ad.BatteryPenalty > 0 ? $" · −{Listing.FormatEuro(ad.BatteryPenalty)} reserve" : "";
                sb.Append(dutch
                    ? $"🔋 <b>Accu: {ad.BatteryHealthPct}%</b> (onder 80%{penNote})\n"
                    : $"🔋 <b>Battery: {ad.BatteryHealthPct}%</b> (under 80%{penNote})\n");
            }
            else
            {
                sb.Append(dutch
                    ? $"🔋 Accu: {ad.BatteryHealthPct}%\n"
                    : $"🔋 Battery: {ad.BatteryHealthPct}%\n");
            }
        }

        if (!compact && ad.LiquidityNote != "")
        {
            sb.Append($"{Encode(ad.LiquidityNote)}\n");
        }

        if (!compact && ad.RepostInfo != "")
        {
            string icon = ad.CrossSellerRepost ? "⚠️ <b>REPOST:</b> " : "🔁 ";
            sb.Append($"{icon}{Encode(ad.RepostInfo)}\n");
        }
        if (ad.FaultReason != "")
        {
            sb.Append($"{Encode(ad.FaultReason)}\n");
        }

        sb.Append($"📍 {Encode(place)}");
        if (ad.Delivery != "")
        {
            sb.Append($" · 📦 {Encode(ad.Delivery)}");
        }
        sb.Append('\n');

        sb.Append($"⏱️ {Encode(FormatAlertAge(ad, dutch))}");

        if (ad.Views >= 0)
        {
            sb.Append($" · 👀 {ad.Views}");
            if (ad.Saves >= 0)
            {
                sb.Append($" · ❤️ {ad.Saves}");
            }
        }
        sb.Append('\n');

        if (ad.BidCount > 0)
        {
            sb.Append($"💰 {ad.BidCount} bids, highest {Listing.FormatEuro(ad.HighestBid)}\n");
        }

        sb.Append($"👤 {Encode(ad.SellerName)}");
        if (ad.SellerVerified)
        {
            sb.Append(" ✓");
        }
        if (ad.SellerRating >= 0)
        {
            string rev = ad.SellerReviewCount >= 0 ? $" ({ad.SellerReviewCount})" : "";
            sb.Append($" · ⭐ {ad.SellerRating.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}{rev}");
        }
        else if (ad.SellerReviewCount >= 0)
        {
            sb.Append($" · {ad.SellerReviewCount} reviews");
        }
        else if (ad.Source.Equals("Marktplaats", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append(dutch ? " · beoordelingen onbekend" : " · reviews unknown");
        }
        if (ad.SellerYears >= 0)
        {
            sb.Append($" · {ad.SellerYears} yr on Marktplaats");
        }
        if (ad.SellerType == "CONSUMER")
        {
            sb.Append(" · private");
        }
        else if (ad.SellerType != "")
        {
            sb.Append(" · business");
        }
        if (ad.PhotoCount > 0)
        {
            sb.Append($" · 📸 {ad.PhotoCount}");
        }
        sb.Append('\n');

        if (ad.ScamWarning != "")
        {
            sb.Append($"⚠️ <b>Scam check:</b> {Encode(ad.ScamWarning)}\n");
        }
        else
        {
            double effectivePrice = ad.Price > 0 ? ad.Price : ad.HighestBid;
            if (Filters.IsRiskyNewAccount(ad) && ad.CanShip && effectivePrice >= 50)
            {
                sb.Append(dutch
                    ? "⚠️ Nieuw ongeverifieerd account (0 jr, 0 reviews) - pas op bij verzenden\n"
                    : "⚠️ New unverified account (0 yr, 0 reviews) - watch out with shipping\n");
            }
        }

        if (ad.Description != "" && maxDescriptionLength > 0)
        {
            string snippet = SafeTruncate(ad.Description, maxDescriptionLength);
            sb.Append($"📝 <i>{Encode(snippet)}</i>\n");
        }

        if (ad.AiVerdict != "")
        {
            string icon = ad.AiVerdict switch
            {
                "BUY" => "🟢 BUY",
                "MAYBE" => "🟡 MAYBE",
                "SKIP" => "🔴 SKIP",
                "MISMATCH" => "⚠️ AI MISMATCH",
                _ => Encode(ad.AiVerdict)
            };
            sb.Append($"🤖 <b>AI: {icon}</b>");
            if (ad.AiReason != "")
            {
                sb.Append($" · {Encode(ad.AiReason)}");
            }
            if (ad.AiResale != "")
            {
                sb.Append($" · Resale {Encode(ad.AiResale)}");
            }
            if (ad.AiMaxBid != "")
            {
                sb.Append($" (max {Encode(ad.AiMaxBid)})");
            }
            sb.Append('\n');
        }
        else if (aiPending)
        {
            sb.Append(dutch ? "🤖 <i>⚡ AI beoordeelt...</i>\n" : "🤖 <i>⚡ Grading with AI...</i>\n");
        }
        else if (ad.AiLimitNote != "")
        {
            sb.Append($"🤖 <i>{Encode(ad.AiLimitNote)}</i>\n");
        }

        if (!compact && ad.Hint != "")
        {
            sb.Append($"{Encode(ad.Hint)}\n");
            if (ad.HintQuestion != "")
            {
                sb.Append($"💬 Ask: <code>{Encode(ad.HintQuestion)}</code>\n");
            }
        }

        if (!compact && ad.RedFlagLine != "")
        {
            sb.Append($"🚩 <b>Check:</b> {Encode(ad.RedFlagLine)}\n");
        }

        sb.Append($"🔍 via: {Encode(ad.MatchedSearch)}");
        if (ad.CategoryName != "")
        {
            sb.Append($" · 📂 {Encode(ad.CategoryName)} ({ad.CategoryId})");
        }
        sb.Append('\n');

        if (ad.IsBumped)
        {
            sb.Append("🔁 Dagtopper (paid to the top, may be an old listing)\n");
        }
        if (ad.LikelyBusiness)
        {
            sb.Append("🏢 Probably a business\n");
        }

        return sb.ToString().TrimEnd();
    }

    public static string FormatAlertAge(Listing ad, bool dutch = false, DateTime? nowOverride = null)
    {
        if (ad.PostedAt != DateTime.MinValue)
        {
            DateTime now = nowOverride ?? DateTime.Now;
            TimeSpan age = now - ad.PostedAt;
            if (age < TimeSpan.Zero)
            {
                age = TimeSpan.Zero;
            }

            if (age.TotalMinutes < 1)
            {
                return dutch ? "<1 min geleden geplaatst" : "posted <1 min ago";
            }

            if (age.TotalMinutes < 60)
            {
                int mins = (int)age.TotalMinutes;
                return dutch ? $"{mins} min geleden geplaatst" : $"posted {mins} min ago";
            }

            if (age.TotalHours < 24)
            {
                int hours = (int)age.TotalHours;
                int mins = age.Minutes;
                if (mins == 0)
                {
                    return dutch ? $"{hours}u geleden geplaatst" : $"posted {hours}h ago";
                }
                return dutch ? $"{hours}u {mins}m geleden geplaatst" : $"posted {hours}h {mins}m ago";
            }

            int days = (int)age.TotalDays;
            return dutch ? $"{days}d geleden geplaatst" : $"posted {days}d ago";
        }

        if (!string.IsNullOrWhiteSpace(ad.Date))
        {
            return dutch ? $"geplaatst: {ad.Date}" : $"posted: {ad.Date}";
        }

        return dutch ? "zojuist gespot" : "posted: just spotted";
    }

    public static string FullListingUrl(Listing ad)
    {
        string raw = (ad.Link ?? "").Trim();
        if (raw == "")
        {
            return "https://www.marktplaats.nl";
        }

        if (raw.StartsWith("//", StringComparison.Ordinal))
        {
            raw = "https:" + raw;
        }

        if (Uri.TryCreate(raw, UriKind.Absolute, out Uri? abs) &&
            (abs.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             abs.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return abs.AbsoluteUri;
        }

        string baseHost = ad.Source.ToLowerInvariant() switch
        {
            "2dehands.be" => "https://www.2dehands.be",
            "tweakers" => "https://tweakers.net",
            "coolblue tweedekans" => "https://www.coolblue.nl",
            "vinted" => "https://www.vinted.nl",
            "ebay.de" => "https://www.ebay.de",
            _ => "https://www.marktplaats.nl"
        };
        return raw.StartsWith("/", StringComparison.Ordinal) ? baseHost + raw : baseHost + "/" + raw;
    }

    private static int PlainTextLength(string html) =>
        WebUtility.HtmlDecode(HtmlTags.Replace(html, "")).Length;

    private static long ExtractMessageId(string responseJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseJson);
            if (doc.RootElement.TryGetProperty("result", out JsonElement result) &&
                result.TryGetProperty("message_id", out JsonElement idEl) &&
                idEl.ValueKind == JsonValueKind.Number &&
                idEl.TryGetInt64(out long msgId))
            {
                return msgId;
            }
        }
        catch
        {
        }

        return 0;
    }

    private async Task<string> PostAsync(string method, Dictionary<string, string> fields, HttpClient? overrideClient = null)
    {
        HttpClient targetClient = overrideClient ?? client;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            using FormUrlEncodedContent content = new FormUrlEncodedContent(fields);
            using HttpResponseMessage response =
                await targetClient.PostAsync($"https://api.telegram.org/bot{token}/{method}", content);

            string body = await response.Content.ReadAsStringAsync();
            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 2)
            {
                int retryAfter = ExtractRetryAfterSeconds(body);
                BotLog.Write($"Telegram 429 on {method}: waiting {retryAfter}s before retrying...");
                await Task.Delay(TimeSpan.FromSeconds(retryAfter));
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"Telegram {method} HTTP {(int)response.StatusCode}: {ExtractErrorDescription(body)}",
                    null,
                    response.StatusCode);
            }

            return body;
        }

        throw new HttpRequestException($"Telegram {method} failed after retries.");
    }

    private static string ExtractErrorDescription(string body)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("description", out JsonElement descEl) &&
                descEl.ValueKind == JsonValueKind.String)
            {
                return descEl.GetString() ?? body;
            }
        }
        catch
        {
        }

        return body.Length > 200 ? body.Substring(0, 200) : body;
    }

    private static int ExtractRetryAfterSeconds(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("parameters", out JsonElement p) &&
                p.TryGetProperty("retry_after", out JsonElement ra) &&
                ra.ValueKind == JsonValueKind.Number &&
                ra.TryGetInt32(out int secs) && secs > 0)
            {
                return Math.Clamp(secs, 1, 120);
            }
        }
        catch
        {
        }

        return 5;
    }

    private static string Encode(string value) => WebUtility.HtmlEncode(value);

    public static string SafeTruncate(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
        {
            return text;
        }

        int cut = Math.Max(0, maxLength);
        if (cut > 0 && cut < text.Length && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return text.Substring(0, cut) + "...";
    }

    private static List<string> SplitIntoChunks(string text, int maxLength, bool isHtml = false)
    {
        List<string> chunks = new List<string>();
        if (text.Length <= maxLength)
        {
            chunks.Add(text);
            return chunks;
        }

        int start = 0;
        while (start < text.Length)
        {
            int remaining = text.Length - start;
            if (remaining <= maxLength)
            {
                chunks.Add(text.Substring(start));
                break;
            }

            int cut = text.LastIndexOf('\n', start + maxLength, maxLength);
            if (cut <= start)
            {
                cut = start + maxLength;
                if (isHtml)
                {
                    // Avoid splitting mid-HTML tag or entity
                    int lastLt = text.LastIndexOf('<', cut - 1, Math.Min(cut - start, 80));
                    int lastGt = text.LastIndexOf('>', cut - 1, Math.Min(cut - start, 80));
                    if (lastLt > start && lastLt > lastGt)
                    {
                        cut = lastLt;
                    }
                }
            }

            if (cut > start && cut < text.Length && char.IsHighSurrogate(text[cut - 1]))
            {
                cut--;
            }

            if (cut <= start)
            {
                cut = Math.Min(text.Length, start + maxLength);
            }

            chunks.Add(text.Substring(start, cut - start));
            start = cut;
            if (start < text.Length && text[start] == '\n')
            {
                start++;
            }
        }

        return chunks;
    }
}
