using System.Text;

namespace MarktplaatsNotifier;

public partial class CommandHandler
{
    private async Task HandleDiscordCommand(string text, long messageId)
    {
        string arg = text.Length > 8 ? text.Substring(8).Trim() : "";
        if (arg == "")
        {
            await SendDiscordMenu();
            return;
        }

        string lower = arg.ToLowerInvariant();
        if (lower == "off" || lower == "disable")
        {
            if (!session.ConfigureChannels(out string err, discordEnabled: false))
            {
                await ui.SendText($"❌ {err}");
                return;
            }
            await ui.SendText("🔇 Discord alerts paused (webhook kept). Use <code>/discord on</code> to resume.", parseMode: "HTML");
            return;
        }

        if (lower == "on" || lower == "enable")
        {
            if (string.IsNullOrWhiteSpace(session.Channels.DiscordWebhookUrl))
            {
                await ui.SendText("❌ No Discord webhook set yet. Paste it with:\n<code>/discord https://discord.com/api/webhooks/...</code>", parseMode: "HTML");
                return;
            }
            if (!session.ConfigureChannels(out string err, discordEnabled: true))
            {
                await ui.SendText($"❌ {err}");
                return;
            }
            await ui.SendText($"✅ Discord alerts enabled ({Encode(DiscordWebhookNotifier.MaskWebhookUrl(session.Channels.DiscordWebhookUrl))}).", parseMode: "HTML");
            return;
        }

        if (lower == "remove" || lower == "clear" || lower == "delete")
        {
            if (!session.ConfigureChannels(out string err, discordWebhookUrl: "", discordEnabled: false))
            {
                await ui.SendText($"❌ {err}");
                return;
            }
            await ui.SendText("🗑️ Discord webhook removed.", parseMode: "HTML");
            return;
        }

        if (lower == "test")
        {
            await SendDiscordTestEmbed();
            return;
        }

        if (lower == "telegram off" || lower == "tg off")
        {
            if (!session.ConfigureChannels(out string err, telegramEnabled: false))
            {
                await ui.SendText($"❌ {err}");
                return;
            }
            await ui.SendText("🔕 Telegram listing alerts turned OFF (sending to Discord only). Use <code>/discord telegram on</code> to re-enable.", parseMode: "HTML");
            return;
        }

        if (lower == "telegram on" || lower == "tg on")
        {
            if (!session.ConfigureChannels(out string err, telegramEnabled: true))
            {
                await ui.SendText($"❌ {err}");
                return;
            }
            await ui.SendText($"✅ Telegram listing alerts turned ON ({Encode(session.Channels.FormatSummary())}).", parseMode: "HTML");
            return;
        }

        if (lower.StartsWith("ping ", StringComparison.Ordinal))
        {
            string mentionArg = arg.Substring(5).Trim();
            string normalized = DiscordWebhookNotifier.NormalizePingMention(mentionArg);
            bool isOff = mentionArg.Equals("off", StringComparison.OrdinalIgnoreCase) ||
                         mentionArg.Equals("none", StringComparison.OrdinalIgnoreCase);
            if (!isOff && normalized == "")
            {
                await ui.SendText(
                    "❌ Invalid ping target. Use <code>@here</code>, <code>&lt;@&amp;ROLE_ID&gt;</code>, a numeric role ID, or <code>off</code>.",
                    parseMode: "HTML");
                return;
            }

            if (!session.ConfigureChannels(out string err, discordPingMention: normalized))
            {
                await ui.SendText($"❌ {err}");
                return;
            }

            string desc = normalized == "" ? "OFF (never ping)" : Encode(normalized);
            await ui.SendText($"✅ Discord Steal/Bargain ping set to: <b>{desc}</b>", parseMode: "HTML");
            return;
        }

        if (lower.StartsWith("adduser ", StringComparison.Ordinal))
        {
            bool deleted = messageId > 0 && await ui.DeleteMessage(messageId);
            if (!session.IsOwner)
            {
                await ui.SendText("🔒 Only the bot owner can add Discord-only users.");
                return;
            }

            string[] parts = arg.Substring(8).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3)
            {
                await ui.SendText(
                    "Usage: <code>/discord adduser Name 1011AB https://discord.com/api/webhooks/...</code>",
                    parseMode: "HTML");
                return;
            }

            string userName = parts[0];
            string postcode = parts[1];
            string webhook = parts[2];
            string ping = parts.Length >= 4 ? parts[3] : "@here";
            if (!userManager.AddDiscordUser(userName, webhook, postcode, pickupKm: 25, ping, out UserSession? created, out string addMsg))
            {
                await ui.SendText(addMsg);
                return;
            }

            string delNote = deleted ? "\n🔒 Deleted your message to keep the webhook URL out of chat history." : "";
            await ui.SendText(
                $"{Encode(addMsg)}\nFolder: <code>users/{Encode(created!.ChatId)}/searches.txt</code>{delNote}",
                parseMode: "HTML");
            return;
        }

        // Otherwise treat the argument as a Discord webhook URL (optionally followed by ping mention)
        string[] tokens = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string candidateUrl = tokens[0];
        string? optionalPing = tokens.Length >= 2 ? tokens[1] : null;
        if (candidateUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            bool deleted = messageId > 0 && await ui.DeleteMessage(messageId);
            if (!session.ConfigureChannels(
                    out string err,
                    discordWebhookUrl: candidateUrl,
                    discordEnabled: true,
                    discordPingMention: optionalPing))
            {
                await ui.SendText($"❌ {err}");
                return;
            }

            string delNote = deleted
                ? "\n🔒 Deleted your message so the webhook secret stays out of chat history."
                : "\n💡 Tip: delete your previous message so the webhook secret isn't left in chat history.";
            string pingLabel = session.Channels.DiscordPingMention == "" ? "OFF" : Encode(session.Channels.DiscordPingMention);
            await ui.SendText(
                $"✅ <b>Discord webhook connected!</b>\n" +
                $"Webhook: <code>{Encode(DiscordWebhookNotifier.MaskWebhookUrl(session.Channels.DiscordWebhookUrl))}</code>\n" +
                $"Active channels: <b>{Encode(session.Channels.FormatSummary())}</b>\n" +
                $"Steal/Bargain ping: <b>{pingLabel}</b>\n" +
                $"Run <code>/discord test</code> to send a test embed.{delNote}",
                parseMode: "HTML");
            return;
        }

        await SendDiscordMenu();
    }

    private async Task SendDiscordMenu(long? editMessageId = null)
    {
        UserChannelsConfig ch = session.Channels;
        string tgState = ch.HasTelegram ? "ON" : "OFF";
        string discState = ch.HasDiscord
            ? $"ON ({Encode(DiscordWebhookNotifier.MaskWebhookUrl(ch.DiscordWebhookUrl))})"
            : (!string.IsNullOrWhiteSpace(ch.DiscordWebhookUrl) ? "PAUSED" : "Not set");
        string pingText = ch.DiscordPingMention == "" ? "OFF" : Encode(ch.DiscordPingMention);

        StringBuilder sb = new StringBuilder();
        sb.AppendLine("📣 <b>Alert Channels (Telegram &amp; Discord)</b>\n");
        sb.AppendLine($"• Active: <b>{Encode(session.FormatActiveChannels())}</b>");
        sb.AppendLine($"• Telegram alerts: <b>{tgState}</b>");
        sb.AppendLine($"• Discord Bot: <b>{(session.DiscordBotNotifier != null && !string.IsNullOrWhiteSpace(session.DiscordBotNotifier.ChannelId) ? "ONLINE" : "Not configured")}</b>");
        sb.AppendLine($"• Discord webhook: <b>{discState}</b>");
        sb.AppendLine($"• Steal/Bargain ping: <b>{pingText}</b>\n");
        sb.AppendLine("<b>Commands:</b>");
        sb.AppendLine("• <code>/discord https://discord.com/api/webhooks/...</code> — connect webhook");
        sb.AppendLine("• <code>/discord ping @here</code> or <code>/discord ping &lt;@&amp;ROLE_ID&gt;</code> or <code>off</code>");
        sb.AppendLine("• <code>/discord test</code> — send test embed");
        sb.AppendLine("• <code>/discord on</code> / <code>off</code> / <code>remove</code>");
        sb.AppendLine("• <code>/discord telegram on</code> / <code>off</code>");
        if (session.IsOwner)
        {
            sb.AppendLine("• <code>/discord adduser Name 1011AB https://...</code> — add Discord-only friend");
        }

        List<object[]> rows = new List<object[]>();
        if (!string.IsNullOrWhiteSpace(ch.DiscordWebhookUrl))
        {
            rows.Add(new[]
            {
                Telegram.CallbackButton(ch.HasDiscord ? "🔕 Discord: ON" : "🔔 Discord: OFF", "disc:toggle"),
                Telegram.CallbackButton("🧪 Test Discord", "disc:test")
            });
            rows.Add(new[]
            {
                Telegram.CallbackButton(ch.HasTelegram ? "📱 Telegram: ON" : "📱 Telegram: OFF", "disc:tg"),
                Telegram.CallbackButton("🗑️ Remove Discord", "disc:remove")
            });
        }
        rows.Add(new[] { Telegram.CallbackButton("⚙️ Settings", "menu:settings"), Telegram.CallbackButton("🏠 Menu", "menu:home") });

        string markup = Telegram.InlineKeyboard(rows);
        if (editMessageId.HasValue)
        {
            await ui.EditMessage(editMessageId.Value, sb.ToString(), markup, parseMode: "HTML");
        }
        else
        {
            await ui.SendText(sb.ToString(), markup, parseMode: "HTML");
        }
    }

    private async Task SendDiscordTestEmbed()
    {
        DiscordWebhookNotifier? discord = session.DiscordNotifier;
        if (discord == null)
        {
            await ui.SendText("❌ Discord webhook isn't enabled. Connect one first with <code>/discord https://discord.com/api/webhooks/...</code>.", parseMode: "HTML");
            return;
        }

        Listing sample = new Listing
        {
            Id = "m9999999999",
            Source = "Marktplaats",
            Title = "Test Alert — ASUS RTX 3070 Dual 8GB",
            Price = 150,
            PriceText = "€150",
            Condition = "Gebruikt",
            City = "Utrecht",
            DistanceKm = 12,
            Delivery = "Ophalen of Verzenden",
            SellerName = "TestSeller",
            SellerYears = 5,
            SellerRating = 4.9,
            SellerReviewCount = 24,
            SellerVerified = true,
            MatchedSearch = "rtx 3070",
            CategoryName = "Videokaarten",
            CategoryId = 353,
            Link = "https://www.marktplaats.nl/v/computers-en-software/videokaarten/m9999999999-test",
            PostedAtUtc = DateTime.UtcNow,
            PostedAt = DateTime.Now,
            CatalogNormalPrice = 250,
            CatalogProductName = "RTX 3070",
            CatalogSampleCount = 12,
            DealGrade = DealGrade.Bargain,
            DealPctUnder = 40,
            DealSavingEuros = 100
        };

        try
        {
            AlertSendResult res = await discord.SendListingAlertAsync(sample, night: false, alert: "BARGAIN", dutch: session.Settings.IsDutch);
            await ui.SendText($"✅ Sent test Discord embed (message ID: <code>{Encode(res.DiscordMessageId)}</code>).", parseMode: "HTML");
        }
        catch (Exception ex)
        {
            await ui.SendText($"❌ Discord test failed: {Encode(ex.Message)}", parseMode: "HTML");
        }
    }

    private Task HandleDiscordCallback(string callbackId, long messageId, string action)
    {
        return RunWithCallbackAck(callbackId, async () =>
        {
            if (action == "toggle")
            {
                if (!session.ConfigureChannels(out string err, discordEnabled: !session.Channels.DiscordEnabled))
                {
                    await ui.SendText($"❌ {err}");
                    return;
                }
                await SendDiscordMenu(messageId);
            }
            else if (action == "tg")
            {
                if (!session.ConfigureChannels(out string err, telegramEnabled: !session.Channels.TelegramEnabled))
                {
                    await ui.SendText($"❌ {err}");
                    return;
                }
                await SendDiscordMenu(messageId);
            }
            else if (action == "remove")
            {
                if (!session.ConfigureChannels(out string err, discordWebhookUrl: "", discordEnabled: false))
                {
                    await ui.SendText($"❌ {err}");
                    return;
                }
                await SendDiscordMenu(messageId);
            }
            else if (action == "test")
            {
                await SendDiscordTestEmbed();
            }
        });
    }
}
