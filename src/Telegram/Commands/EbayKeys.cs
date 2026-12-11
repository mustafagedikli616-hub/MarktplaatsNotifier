using System.Net;

namespace MarktplaatsNotifier;

public partial class CommandHandler
{
    // /ebaykeys                     -> status + how to use
    // /ebaykeys <App ID> <Cert ID>  -> test with eBay, save to secrets.txt, apply without restart
    // /ebaykeys clear               -> remove the keys (eBay.de stops)
    // The message with the keys is deleted from the chat straight away.
    private async Task HandleEbayKeysCommand(string text, long messageId)
    {
        if (!session.IsOwner)
        {
            await session.Telegram.SendText(L("🔒 Only the bot owner can set eBay keys.", "🔒 Alleen de eigenaar kan eBay-sleutels instellen."));
            return;
        }

        if (applyEbayKeys == null)
        {
            await session.Telegram.SendText(L("⚠️ eBay keys can't be changed from here.", "⚠️ eBay-sleutels kunnen hier niet worden aangepast."));
            return;
        }

        string[] args = text.Substring("/ebaykeys".Length)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (args.Length == 0)
        {
            string status = ebayKeyStatus?.Invoke() ?? "";
            await session.Telegram.SendText(
                L("🇩🇪 <b>eBay.de keys</b>\n", "🇩🇪 <b>eBay.de-sleutels</b>\n") +
                (status != "" ? status + "\n\n" : "\n") +
                L("Set them with:\n<code>/ebaykeys APP_ID CERT_ID</code>\n" +
                  "Use the <b>Production</b> keyset (App ID + Cert ID). I'll delete your message right away.\n" +
                  "Remove them with <code>/ebaykeys clear</code>.",
                  "Instellen met:\n<code>/ebaykeys APP_ID CERT_ID</code>\n" +
                  "Gebruik de <b>Production</b>-keyset (App ID + Cert ID). Ik verwijder je bericht meteen.\n" +
                  "Verwijderen met <code>/ebaykeys clear</code>."),
                parseMode: "HTML");
            return;
        }

        // From here on the message may contain a secret: get it out of the chat first.
        bool deleted = messageId > 0 && await session.Telegram.DeleteMessage(messageId);
        string deleteNote = deleted
            ? ""
            : L("\n⚠️ I couldn't delete your message, delete it yourself.", "\n⚠️ Ik kon je bericht niet verwijderen, verwijder het zelf.");

        if (args.Length == 1 && args[0].Equals("clear", StringComparison.OrdinalIgnoreCase))
        {
            var (_, clearMsg) = await applyEbayKeys("", "");
            await session.Telegram.SendText(L("🗑️ eBay keys removed. eBay.de checks are off.", "🗑️ eBay-sleutels verwijderd. eBay.de staat uit.") +
                                            (clearMsg != "" ? "\n" + clearMsg : "") + deleteNote);
            return;
        }

        if (args.Length != 2)
        {
            await session.Telegram.SendText(
                L("❌ Send exactly two values: <code>/ebaykeys APP_ID CERT_ID</code>",
                  "❌ Stuur precies twee waarden: <code>/ebaykeys APP_ID CERT_ID</code>") + deleteNote,
                parseMode: "HTML");
            return;
        }

        await session.Telegram.SendText(L("🔑 Checking the keys with eBay…", "🔑 Sleutels controleren bij eBay…"));
        var (ok, message) = await applyEbayKeys(args[0], args[1]);
        if (ok)
        {
            await session.Telegram.SendText(
                L("✅ eBay keys work and are saved. eBay.de is live, no restart needed.\nApp ID: ",
                  "✅ eBay-sleutels werken en zijn opgeslagen. eBay.de draait, geen herstart nodig.\nApp ID: ") +
                WebUtility.HtmlEncode(EbaySource.MaskKey(args[0])) +
                (message != "" ? "\n" + WebUtility.HtmlEncode(message) : "") + deleteNote,
                parseMode: "HTML");
        }
        else
        {
            await session.Telegram.SendText(
                L("❌ eBay rejected the keys, nothing was changed.\n", "❌ eBay keurde de sleutels af, er is niks veranderd.\n") +
                WebUtility.HtmlEncode(message) + "\n" +
                L("Check that you used the <b>Production</b> App ID + Cert ID (not Sandbox) and that the keyset is enabled.",
                  "Check of je de <b>Production</b> App ID + Cert ID gebruikt (niet Sandbox) en of de keyset actief is.") + deleteNote,
                parseMode: "HTML");
        }
    }
}
