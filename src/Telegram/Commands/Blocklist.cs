using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace MarktplaatsNotifier;

public partial class CommandHandler
{
    private async Task HandleBlockCommand(string text)
    {
        string rest = text.Length > 6 ? text.Substring(6).Trim() : "";
        if (rest == "")
        {
            await SendBlocklistMenu();
            return;
        }

        if (rest.Equals("word", StringComparison.OrdinalIgnoreCase) ||
            rest.Equals("seller", StringComparison.OrdinalIgnoreCase))
        {
            await session.Telegram.SendText(
                "Use <code>/block word waterschade</code> or <code>/block seller SellerName</code>, or send <code>/block</code> for buttons.",
                parseMode: "HTML");
            return;
        }

        if (rest.StartsWith("word ", StringComparison.OrdinalIgnoreCase))
        {
            string[] words = ParseSkipWords(rest.Substring(5));
            if (words.Length == 0)
            {
                await session.Telegram.SendText("❌ Include at least one word, e.g. <code>/block word waterschade</code>.", parseMode: "HTML");
                return;
            }
            int added = session.Blocklist.AddGlobalSkipWords(words);
            await session.Telegram.SendText(added > 0
                ? $"🚫 Added {added} global skip word(s)."
                : "ℹ️ Those word(s) were already in your global skip list.");
            return;
        }

        string seller = rest.StartsWith("seller ", StringComparison.OrdinalIgnoreCase)
            ? rest.Substring(7).Trim()
            : rest;
        if (seller == "")
        {
            await session.Telegram.SendText("❌ Include a seller name, e.g. <code>/block seller ShopBV</code>.", parseMode: "HTML");
            return;
        }

        bool addedSeller = session.Blocklist.AddSeller(seller);
        await session.Telegram.SendText(addedSeller
            ? $"🚫 Blocked seller \"{seller}\"."
            : $"ℹ️ \"{seller}\" is already blocked.");
    }
    private async Task HandleBlockCallback(string callbackId, long messageId, string[] parts)
    {
        string sub = parts[1];
        if (sub == "addseller")
        {
            step = "block_seller";
            await session.Telegram.AnswerCallbackQuery(callbackId);
            await session.Telegram.SendText("🚫 Send the exact seller name to block. (or /cancel)");
        }
        else if (sub == "addword")
        {
            step = "block_word";
            await session.Telegram.AnswerCallbackQuery(callbackId);
            await session.Telegram.SendText("🚫 Send global skip word(s), comma-separated (e.g. <code>waterschade,alleen doos</code>). (or /cancel)",
                parseMode: "HTML");
        }
        else if (sub == "preset")
        {
            int added = session.Blocklist.AddGlobalSkipWords(JunkGlobalPreset);
            await session.Telegram.AnswerCallbackQuery(callbackId, added > 0 ? $"Added {added} words" : "Already added");
            await SendBlocklistMenu(messageId);
        }
        else if (sub == "rmseller" && parts.Length >= 3 && int.TryParse(parts[2], out int sIdx))
        {
            List<string> sellers = session.Blocklist.BlockedSellers;
            if (sIdx >= 0 && sIdx < sellers.Count)
            {
                string name = sellers[sIdx];
                session.Blocklist.RemoveSeller(name);
                await session.Telegram.AnswerCallbackQuery(callbackId, $"Unblocked {name}");
                await SendBlocklistMenu(messageId);
            }
            else
            {
                await session.Telegram.AnswerCallbackQuery(callbackId, "Already removed");
                await SendBlocklistMenu(messageId);
            }
        }
        else if (sub == "rmword" && parts.Length >= 3 && int.TryParse(parts[2], out int wIdx))
        {
            List<string> words = session.Blocklist.GlobalSkipWords;
            if (wIdx >= 0 && wIdx < words.Count)
            {
                string word = words[wIdx];
                session.Blocklist.RemoveGlobalSkipWord(word);
                await session.Telegram.AnswerCallbackQuery(callbackId, $"Removed '{word}'");
                await SendBlocklistMenu(messageId);
            }
            else
            {
                await session.Telegram.AnswerCallbackQuery(callbackId, "Already removed");
                await SendBlocklistMenu(messageId);
            }
        }
        else
        {
            await session.Telegram.AnswerCallbackQuery(callbackId);
        }
    }
    private async Task SendBlocklistMenu(long? editMessageId = null)
    {
        List<string> words = session.Blocklist.GlobalSkipWords;
        List<string> sellers = session.Blocklist.BlockedSellers;

        StringBuilder sb = new StringBuilder();
        sb.AppendLine("🚫 <b>Blocklist &amp; Global Skip Words</b>\n");
        string wordsPreview = Telegram.SafeTruncate(string.Join(", ", words), 1200);
        string sellersPreview = Telegram.SafeTruncate(string.Join(", ", sellers), 1200);
        sb.AppendLine(words.Count > 0
            ? $"Global skip words ({words.Count}): <code>{Encode(wordsPreview)}</code>"
            : "Global skip words: <i>none</i>");
        sb.AppendLine(sellers.Count > 0
            ? $"Blocked sellers ({sellers.Count}): <code>{Encode(sellersPreview)}</code>"
            : "Blocked sellers: <i>none</i>");
        sb.Append("\n💡 You can also swipe-reply <code>block</code> on any listing to block its seller.");

        List<object[]> rows = new List<object[]>
        {
            new[]
            {
                Telegram.CallbackButton("➕ Block seller", "blk:addseller"),
                Telegram.CallbackButton("➕ Global skip word", "blk:addword")
            },
            new[] { Telegram.CallbackButton("🧹 Add junk preset (waterschade, lege doos...)", "blk:preset") }
        };

        for (int i = 0; i < Math.Min(sellers.Count, 5); i++)
        {
            rows.Add(new[] { Telegram.CallbackButton($"❌ Unblock seller: {sellers[i]}", $"blk:rmseller:{i}") });
        }

        for (int i = 0; i < Math.Min(words.Count, 5); i++)
        {
            rows.Add(new[] { Telegram.CallbackButton($"❌ Remove word: {words[i]}", $"blk:rmword:{i}") });
        }

        rows.Add(new[] { Telegram.CallbackButton("🏠 Menu", "menu:home") });
        string markup = Telegram.InlineKeyboard(rows);
        if (editMessageId.HasValue)
        {
            await session.Telegram.EditMessage(editMessageId.Value, sb.ToString(), markup, parseMode: "HTML");
        }
        else
        {
            await session.Telegram.SendText(sb.ToString(), markup, parseMode: "HTML");
        }
    }
}
