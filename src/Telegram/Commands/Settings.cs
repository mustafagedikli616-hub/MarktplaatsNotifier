using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

public partial class CommandHandler
{
    public async Task HandleDocument(string fileId, string fileName)
    {
        if (!session.OnboardingComplete)
        {
            return;
        }

        string lowerName = fileName.Trim().ToLowerInvariant();
        if (!lowerName.EndsWith(".zip") && lowerName != "searches.txt")
        {
            await ui.SendText(
                L("ℹ️ Send a <code>marktplaats-backup-*.zip</code> or <code>searches.txt</code> file to restore it.",
                  "ℹ️ Stuur een <code>marktplaats-backup-*.zip</code> of <code>searches.txt</code> bestand om te herstellen."),
                parseMode: "HTML");
            return;
        }

        try
        {
            byte[]? bytes = await ui.DownloadFileAsync(fileId);
            if (bytes == null || bytes.Length == 0)
            {
                await ui.SendText("❌ Couldn't download that file from Telegram.");
                return;
            }

            if (lowerName == "searches.txt")
            {
                string content = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
                string err = SearchList.ValidateContent(content);
                if (err != "")
                {
                    await ui.SendText($"❌ Invalid searches.txt:\n{err}\n\nKept your previous searches.");
                    return;
                }

                List<string> oldKeys = session.SearchList.GetKeysSnapshot();
                string target = Path.Combine(session.DataDir, "searches.txt");
                string tempPath = target + ".upload.tmp";
                await File.WriteAllTextAsync(tempPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tempPath, target, overwrite: true);
                session.SearchList.Load();

                foreach (string oldKey in oldKeys)
                {
                    if (!session.SearchList.ContainsKey(oldKey))
                    {
                        session.RemoveWatermark(oldKey);
                        session.Scheduler.Remove(oldKey);
                        session.Stats.Remove(oldKey);
                        session.AutoPrices.RemoveOverride(oldKey);
                    }
                }

                await ui.SendText(
                    $"✅ Restored <b>searches.txt</b> ({session.SearchList.Count} searches loaded)!",
                    Telegram.InlineKeyboard(new[] { new[] { Telegram.CallbackButton("🏠 Menu", "menu:home") } }),
                    parseMode: "HTML");
                return;
            }

            if (session.RestoreFromBackupZip(bytes, out List<string> restored, out string zipError))
            {
                if (restored.Contains("hints.txt", StringComparer.OrdinalIgnoreCase))
                {
                    reloadHints();
                }

                await ui.SendText(
                    $"✅ <b>Backup restored!</b>\nRestored files: <code>{Encode(string.Join(", ", restored))}</code>\n🔎 {session.SearchList.Count} searches active.",
                    Telegram.InlineKeyboard(new[] { new[] { Telegram.CallbackButton("🏠 Menu", "menu:home") } }),
                    parseMode: "HTML");
            }
            else
            {
                await ui.SendText("❌ " + zipError);
            }
        }
        catch (Exception ex)
        {
            await ui.SendText($"❌ Restore failed: {ex.Message}");
        }
    }
    private async Task HandleSettingsCallback(string callbackId, long messageId, string settingAction)
    {
        if (settingAction == "lang")
        {
            session.Settings.Language = session.Settings.IsDutch ? "en" : "nl";
            session.Settings.Save();
            await ui.AnswerCallbackQuery(callbackId, session.Settings.IsDutch ? "Taal: Nederlands 🇳🇱" : "Language: English 🇬🇧");
            await SendSettingsMenu(messageId);
        }
        else if (settingAction == "postcode")
        {
            step = "set_postcode";
            await ui.AnswerCallbackQuery(callbackId);
            await ui.SendText($"📍 Send your new Dutch postcode (currently {session.Postcode}), like 1234AB. (or /cancel)");
        }
        else if (settingAction == "km")
        {
            step = "set_km";
            await ui.AnswerCallbackQuery(callbackId);
            await ui.SendText($"🚗 Send your max pickup distance in km (currently {session.PickupKm} km, 0 = shipping only). (or /cancel)");
        }
        else if (settingAction == "night_toggle")
        {
            session.Settings.QuietNightsEnabled = !session.Settings.QuietNightsEnabled;
            session.Settings.Save();
            await ui.AnswerCallbackQuery(callbackId, session.Settings.QuietNightsEnabled ? "Quiet nights ON" : "Quiet nights OFF");
            await SendSettingsMenu(messageId);
        }
        else if (settingAction == "night_hours")
        {
            step = "set_night_hours";
            await ui.AnswerCallbackQuery(callbackId);
            await ui.SendText("🕐 Send quiet night hours as <code>start-end</code>, e.g. <code>23-7</code> or <code>22-8</code>. (or /cancel)", parseMode: "HTML");
        }
        else if (settingAction == "biz")
        {
            session.Settings.SkipLikelyBusinesses = !session.Settings.SkipLikelyBusinesses;
            session.Settings.Save();
            await ui.AnswerCallbackQuery(callbackId, session.Settings.SkipLikelyBusinesses ? "Skipping likely businesses" : "Showing likely businesses");
            await SendSettingsMenu(messageId);
        }
        else if (settingAction == "descprice")
        {
            session.Settings.SkipHighDescriptionPrice = !session.Settings.SkipHighDescriptionPrice;
            session.Settings.Save();
            await ui.AnswerCallbackQuery(callbackId, session.Settings.SkipHighDescriptionPrice ? "Skipping high desc. prices" : "Showing all desc. prices");
            await SendSettingsMenu(messageId);
        }
        else if (settingAction == "digest")
        {
            session.Settings.MorningDigestEnabled = !session.Settings.MorningDigestEnabled;
            session.Settings.Save();
            await ui.AnswerCallbackQuery(callbackId, session.Settings.MorningDigestEnabled ? "Morning digest ON" : "Morning digest OFF");
            await SendSettingsMenu(messageId);
        }
        else if (settingAction == "fastcat")
        {
            session.Settings.FastCategoryMode = !session.Settings.FastCategoryMode;
            session.Settings.Save();
            await ui.AnswerCallbackQuery(callbackId, session.Settings.FastCategoryMode ? "Fast 35s category mode ON" : "Fast category mode OFF");
            await SendSettingsMenu(messageId);
        }
        else if (settingAction == "tweakers")
        {
            session.Settings.EnableTweakers = !session.Settings.EnableTweakers;
            session.Settings.Save();
            await ui.AnswerCallbackQuery(callbackId, session.Settings.EnableTweakers ? "Tweakers V&A ON" : "Tweakers V&A OFF");
            await SendSettingsMenu(messageId);
        }
        else if (settingAction == "2dehands")
        {
            session.Settings.EnableTweedehands = !session.Settings.EnableTweedehands;
            session.Settings.Save();
            await ui.AnswerCallbackQuery(callbackId, session.Settings.EnableTweedehands ? "2dehands.be ON" : "2dehands.be OFF");
            await SendSettingsMenu(messageId);
        }
        else if (settingAction == "coolblue")
        {
            session.Settings.EnableCoolblue = !session.Settings.EnableCoolblue;
            session.Settings.Save();
            await ui.AnswerCallbackQuery(callbackId, session.Settings.EnableCoolblue ? "Coolblue Tweedekans ON" : "Coolblue Tweedekans OFF");
            await SendSettingsMenu(messageId);
        }
        else if (settingAction == "vinted")
        {
            session.Settings.EnableVinted = !session.Settings.EnableVinted;
            session.Settings.Save();
            await ui.AnswerCallbackQuery(callbackId, session.Settings.EnableVinted ? "Vinted ON" : "Vinted OFF");
            await SendSettingsMenu(messageId);
        }
        else if (settingAction == "vinted_nlbe")
        {
            session.Settings.VintedNlBeOnly = !session.Settings.VintedNlBeOnly;
            session.Settings.Save();
            await ui.AnswerCallbackQuery(callbackId, session.Settings.VintedNlBeOnly ? "Vinted NL/BE only ON" : "Vinted all EU");
            await SendSettingsMenu(messageId);
        }
        else if (settingAction == "ebay")
        {
            session.Settings.EnableEbay = !session.Settings.EnableEbay;
            session.Settings.Save();
            await ui.AnswerCallbackQuery(callbackId, session.Settings.EnableEbay ? "eBay.de ON" : "eBay.de OFF");
            await SendSettingsMenu(messageId);
        }
        else if (settingAction == "autoprice")
        {
            session.Settings.AutoApplyPrices = !session.Settings.AutoApplyPrices;
            session.Settings.Save();
            await ui.AnswerCallbackQuery(callbackId, session.Settings.AutoApplyPrices ? "Auto-apply prices ON" : "Suggest-only prices");
            await SendSettingsMenu(messageId);
        }
        else if (settingAction == "minsaving")
        {
            step = "set_min_saving";
            await ui.AnswerCallbackQuery(callbackId);
            await ui.SendText(
                $"💶 Send the max minimum saving in euros for catalog deals (currently €{session.Settings.MinSavingEuros}, default €40; automatically scales to 25% of normal price down to €15 for cheaper items, 0 = off; defect searches exempt; override per search with minsave=N). (or /cancel)");
        }
        else
        {
            await ui.AnswerCallbackQuery(callbackId);
        }
    }
    private async Task SendBackupZip()
    {
        byte[] zipBytes = session.CreateBackupZip();
        string fileName = $"marktplaats-backup-{DateTime.Now:yyyy-MM-dd}.zip";
        await ui.SendDocument(
            zipBytes,
            fileName,
            L("📦 Backup (no secrets). Send this .zip back here anytime to restore.",
              "📦 Back-up (zonder sleutels). Stuur dit .zip bestand terug om te herstellen."));
    }

    private async Task SendEventExportZip(int days)
    {
        string zipPath = EventLog.ExportZip(days);
        try
        {
            byte[] zipBytes = File.ReadAllBytes(zipPath);
            string fileName = $"events-last-{days}d-{DateTime.Now:yyyy-MM-dd}.zip";
            await ui.SendDocument(
                zipBytes,
                fileName,
                $"📊 Event logs for the last {days} day(s) (JSONL, user IDs hashed).");
        }
        finally
        {
            try { File.Delete(zipPath); } catch { }
        }
    }
    private async Task SendSettingsMenu(long? editMessageId = null)
    {
        BotSettings s = session.Settings;
        string langLabel = s.IsDutch ? "🇳🇱 Nederlands" : "🇬🇧 English";
        string nightText = s.QuietNightsEnabled ? $"{s.NightStartHour:00}:00–{s.NightEndHour:00}:00" : "Off";
        string bizText = s.SkipLikelyBusinesses ? "ON (auto-skip)" : "OFF (show warning)";
        string descPriceText = s.SkipHighDescriptionPrice ? "ON (skip high € in text)" : "OFF (show note only)";
        string digestText = s.MorningDigestEnabled ? $"ON ({s.MorningDigestHour:00}:00)" : "OFF";

        string text =
            $"⚙️ <b>{L("Settings", "Instellingen")}</b>\n\n" +
            $"🌐 {L("Language", "Taal")}: <b>{langLabel}</b>\n" +
            $"📍 Postcode: <b>{Encode(session.Postcode)}</b>\n" +
            $"🚗 {L("Pickup distance", "Ophaalafstand")}: <b>{session.PickupKm} km</b>\n" +
            $"🌙 {L("Quiet nights", "Stille nachten")}: <b>{nightText}</b>\n" +
            $"🏢 {L("Skip likely businesses", "Bedrijven overslaan")}: <b>{bizText}</b>\n" +
            $"💬 {L("Skip high price in description", "Hoge prijs in tekst overslaan")}: <b>{descPriceText}</b>\n" +
            $"⚡ {L("Fast 35s category feed", "Snelle 35s categorie-check")}: <b>{(s.FastCategoryMode ? "ON" : "OFF")}</b>\n" +
            $"🔧 Tweakers V&amp;A: <b>{(s.EnableTweakers ? "ON" : "OFF")}</b> · 🇧🇪 2dehands: <b>{(s.EnableTweedehands ? "ON" : "OFF")}</b>\n" +
            $"🔵 Coolblue: <b>{(s.EnableCoolblue ? "ON" : "OFF")}</b> · 🛍️ Vinted: <b>{(s.EnableVinted ? "ON" : "OFF")}</b> {(s.VintedNlBeOnly ? "(NL/BE)" : "(EU)")}\n" +
            $"🇩🇪 eBay.de: <b>{(s.EnableEbay ? "ON" : "OFF")}</b> · 💶 Auto-prices: <b>{(s.AutoApplyPrices ? "AUTO" : "Suggest")}</b>\n" +
            $"💰 {L("Min saving (catalog)", "Min besparing (catalogus)")}: <b>{(s.MinSavingEuros > 0 ? $"€{s.MinSavingEuros}" : "OFF")}</b>\n" +
            $"📣 {L("Alert channels", "Meldingen via")}: <b>{Encode(session.FormatActiveChannels())}</b> (/discord)\n" +
            $"☀️ {L("Morning digest", "Ochtendoverzicht")}: <b>{digestText}</b>";

        string markup = Telegram.InlineKeyboard(new[]
        {
            new[] { Telegram.CallbackButton($"🌐 {langLabel}", "set:lang") },
            new[]
            {
                Telegram.CallbackButton("📍 Postcode", "set:postcode"),
                Telegram.CallbackButton(L("🚗 Pickup km", "🚗 Afstand km"), "set:km")
            },
            new[]
            {
                Telegram.CallbackButton(s.QuietNightsEnabled ? "🌙 Quiet nights: ON" : "🌙 Quiet nights: OFF", "set:night_toggle"),
                Telegram.CallbackButton("🕐 Night hours", "set:night_hours")
            },
            new[] { Telegram.CallbackButton(s.SkipLikelyBusinesses ? "🏢 Skip businesses: ON" : "🏢 Skip businesses: OFF", "set:biz") },
            new[] { Telegram.CallbackButton(s.SkipHighDescriptionPrice ? "💬 Skip high desc €: ON" : "💬 Skip high desc €: OFF", "set:descprice") },
            new[]
            {
                Telegram.CallbackButton(s.FastCategoryMode ? "⚡ Fast 35s: ON" : "⚡ Fast 35s: OFF", "set:fastcat"),
                Telegram.CallbackButton(s.EnableTweakers ? "🔧 Tweakers: ON" : "🔧 Tweakers: OFF", "set:tweakers")
            },
            new[]
            {
                Telegram.CallbackButton(s.EnableTweedehands ? "🇧🇪 2dehands: ON" : "🇧🇪 2dehands: OFF", "set:2dehands"),
                Telegram.CallbackButton(s.EnableCoolblue ? "🔵 Coolblue: ON" : "🔵 Coolblue: OFF", "set:coolblue")
            },
            new[]
            {
                Telegram.CallbackButton(s.EnableVinted ? "🛍️ Vinted: ON" : "🛍️ Vinted: OFF", "set:vinted"),
                Telegram.CallbackButton(s.VintedNlBeOnly ? "🇳🇱 Vinted: NL/BE" : "🇪🇺 Vinted: All EU", "set:vinted_nlbe")
            },
            new[]
            {
                Telegram.CallbackButton(s.EnableEbay ? "🇩🇪 eBay.de: ON" : "🇩🇪 eBay.de: OFF", "set:ebay"),
                Telegram.CallbackButton(s.AutoApplyPrices ? "💶 Prices: AUTO" : "💶 Prices: Suggest", "set:autoprice")
            },
            new[]
            {
                Telegram.CallbackButton($"💰 Min saving: {(s.MinSavingEuros > 0 ? $"€{s.MinSavingEuros}" : "OFF")}", "set:minsaving"),
                Telegram.CallbackButton(s.MorningDigestEnabled ? "☀️ Digest: ON" : "☀️ Digest: OFF", "set:digest")
            },
            new[]
            {
                Telegram.CallbackButton(L("🚗 Car settings", "🚗 Auto's"), "menu:cars"),
                Telegram.CallbackButton("🏠 Menu", "menu:home")
            }
        });

        if (editMessageId.HasValue)
        {
            await ui.EditMessage(editMessageId.Value, text, markup, parseMode: "HTML");
        }
        else
        {
            await ui.SendText(text, markup, parseMode: "HTML");
        }
    }
    private async Task SendUsersMenu(long? editMessageId = null)
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine($"👥 <b>Connected Users ({userManager.AllUsers.Count})</b>\n");
        List<object[]> rows = new List<object[]>();

        foreach (UserSession u in userManager.AllUsers)
        {
            string role = u.IsOwner ? "👑 Owner" : "👤 Member";
            sb.AppendLine($"• {role}: <b>{Encode(u.Name)}</b> — {u.SearchList.Count} searches, {Encode(u.Postcode)} ({u.PickupKm} km) · {Encode(u.FormatActiveChannels())}");
            if (!u.IsOwner)
            {
                rows.Add(new[] { Telegram.CallbackButton($"🗑️ Remove {u.Name}", $"usr:del:{u.ChatId}") });
            }
        }

        sb.Append("\nUse /invite to generate a one-time invite code for a friend.");
        rows.Add(new[] { Telegram.CallbackButton("🏠 Menu", "menu:home") });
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
}
