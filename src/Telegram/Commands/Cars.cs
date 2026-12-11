using System.Globalization;
using System.Text;

namespace MarktplaatsNotifier;

public partial class CommandHandler
{
    private static readonly string[] PopularCarBrands =
    {
        "Volkswagen", "Toyota", "BMW", "Audi",
        "Mercedes", "Peugeot", "Renault", "Opel",
        "Ford", "Seat", "Skoda", "Hyundai",
        "Kia", "Volvo", "Fiat", "Suzuki"
    };

    private static readonly int[] CarPricePresets = { 2500, 3500, 5000, 7500, 10000, 15000, 20000 };
    private static readonly int[] CarMileagePresets = { 100000, 150000, 180000, 200000, 250000 };
    private static readonly int[] CarYearPresets = { 2008, 2010, 2012, 2015, 2018, 2020 };
    private static readonly int[] CarDistancePresets = { 25, 50, 100, 150 };

    private SearchRule? draftCarRule;
    private int editCarRuleId;

    private SearchRule? GetActiveCarRule(out bool isNew)
    {
        if (editCarRuleId > 0)
        {
            isNew = false;
            return session.SearchList.FindById(editCarRuleId);
        }

        if (draftCarRule != null)
        {
            isNew = true;
            return draftCarRule;
        }

        isNew = false;
        return null;
    }

    private bool PersistEditedCarRule(SearchRule rule, out string errorMsg)
    {
        errorMsg = "";
        if (!session.SearchList.UpdateRule(rule, out string previousKey))
        {
            errorMsg = L(
                "⚠️ Couldn't save — a car search with that exact brand/model already exists.",
                "⚠️ Opslaan mislukt — er bestaat al een auto-zoekopdracht met exact dat merk/model.");
            return false;
        }

        if (previousKey != "" && !previousKey.Equals(rule.Key, StringComparison.OrdinalIgnoreCase))
        {
            session.RemoveWatermark(previousKey);
            session.Scheduler.Remove(previousKey);
            session.Stats.Remove(previousKey);
            session.AutoPrices.RemoveOverride(previousKey);
        }

        return true;
    }

    private async Task SendCarsMenu(long? editMessageId = null)
    {
        step = "";
        draftCarRule = null;
        editCarRuleId = 0;

        List<SearchRule> carRules = session.SearchList.GetRulesSnapshot()
            .Where(r => r.IsCarRule)
            .OrderBy(r => r.Query, StringComparer.OrdinalIgnoreCase)
            .ToList();

        StringBuilder sb = new StringBuilder();
        sb.AppendLine($"🚗 <b>{L("Car Searches &amp; Settings", "Auto-zoekopdrachten &amp; Instellingen")}</b>\n");

        List<object[]> rows = new List<object[]>();
        if (carRules.Count == 0)
        {
            sb.AppendLine(L(
                "No car searches yet. Tap <b>➕ Add car search</b> below to pick brand, max price, km, fuel, and APK/NAP with buttons!",
                "Nog geen auto-zoekopdrachten. Tik op <b>➕ Auto toevoegen</b> om merk, max prijs, km, brandstof en APK/NAP met knoppen in te stellen!"));
        }
        else
        {
            sb.AppendLine(L("Tap a car search to edit its filters:", "Tik op een auto om de filters aan te passen:"));
            sb.AppendLine();
            foreach (SearchRule r in carRules.Take(20))
            {
                string summary = FormatCarRuleShortSummary(r);
                string tierIcon = r.Urgent ? "🚨 " : (r.Slow ? "🐢 " : "");
                sb.AppendLine($"• {tierIcon}<b>{Encode(r.Query)}</b> — {Encode(summary)}");
                string btnLabel = Telegram.SafeTruncate($"🚗 {r.Query} (€{r.MaxPrice})", 46);
                rows.Add(new[] { Telegram.CallbackButton(btnLabel, $"car:edit:{r.Id}") });
            }
            if (carRules.Count > 20)
            {
                sb.AppendLine($"\n…and {carRules.Count - 20} more (use /find to jump to others).");
            }
        }

        rows.Add(new[]
        {
            Telegram.CallbackButton(L("➕ Add car search", "➕ Auto toevoegen"), "car:new"),
            Telegram.CallbackButton("🏠 Menu", "menu:home")
        });

        string markup = Telegram.InlineKeyboard(rows);
        if (editMessageId.HasValue)
        {
            await session.Telegram.EditMessage(editMessageId.Value, sb.ToString().TrimEnd(), markup, parseMode: "HTML");
        }
        else
        {
            await session.Telegram.SendText(sb.ToString().TrimEnd(), markup, parseMode: "HTML");
        }
    }

    private async Task SendCarEditor(SearchRule rule, bool isNew, long? editMessageId = null, string? notice = null)
    {
        string priceText = "€" + rule.MaxPrice.ToString("#,0", CultureInfo.GetCultureInfo("nl-NL"));
        string kmText = rule.MaxMileage > 0
            ? "≤ " + rule.MaxMileage.ToString("#,0", CultureInfo.GetCultureInfo("nl-NL")) + " km"
            : L("Any", "Alles");
        string yearText = rule.MinYear > 0 ? $"{rule.MinYear}+" : L("Any", "Alles");
        string fuelText = rule.Fuel != "" ? CapitalizeFirst(rule.Fuel) : L("Any", "Alles");
        string gearText = rule.Gearbox != "" ? CapitalizeFirst(rule.Gearbox) : L("Any", "Alles");
        string distText = rule.MaxKm > 0 ? $"≤ {rule.MaxKm} km" : L($"Default ({session.PickupKm} km)", $"Standaard ({session.PickupKm} km)");
        string apkText = rule.RequireApk ? "✅ ON" : "❌ OFF";
        string napText = rule.RequireNap ? "✅ ON" : "❌ OFF";
        string speedText = rule.Urgent ? "🚨 Urgent" : (rule.Slow ? "🐢 Slow" : "⚖️ Normal");

        StringBuilder sb = new StringBuilder();
        sb.AppendLine(isNew
            ? $"🚗 <b>{L("New Car Search", "Nieuwe Auto-zoekopdracht")}</b>"
            : $"🚗 <b>{L("Car Settings", "Auto-instellingen")}: {Encode(rule.Query)}</b>");
        sb.AppendLine();
        if (!string.IsNullOrEmpty(notice))
        {
            sb.AppendLine(notice);
            sb.AppendLine();
        }
        sb.AppendLine($"🏷️ {L("Brand / Model", "Merk / Model")}: <b>{Encode(rule.Query)}</b>");
        sb.AppendLine($"💶 {L("Max price", "Max prijs")}: <b>{Encode(priceText)}</b>");
        sb.AppendLine($"🛣️ {L("Max mileage", "Max km-stand")}: <b>{Encode(kmText)}</b>");
        sb.AppendLine($"📅 {L("Min year", "Min bouwjaar")}: <b>{Encode(yearText)}</b>");
        sb.AppendLine($"⛽ {L("Fuel", "Brandstof")}: <b>{Encode(fuelText)}</b>");
        sb.AppendLine($"⚙️ {L("Gearbox", "Transmissie")}: <b>{Encode(gearText)}</b>");
        sb.AppendLine($"✅ {L("Valid APK required", "Geldige APK vereist")}: <b>{apkText}</b>");
        sb.AppendLine($"✅ {L("NAP logical required", "NAP logisch vereist")}: <b>{napText}</b>");
        sb.AppendLine($"📍 {L("Max distance", "Max afstand")}: <b>{Encode(distText)}</b>");
        sb.Append($"⚡ {L("Speed", "Snelheid")}: <b>{speedText}</b>");

        string scopeSuffix = isNew ? "" : $":id{rule.Id}";
        List<object[]> rows = new List<object[]>
        {
            new[]
            {
                Telegram.CallbackButton(L("🏷️ Brand", "🏷️ Merk"), $"car:brand{scopeSuffix}"),
                Telegram.CallbackButton(L("💶 Max price", "💶 Max prijs"), $"car:price{scopeSuffix}")
            },
            new[]
            {
                Telegram.CallbackButton(L("🛣️ Max km", "🛣️ Max km"), $"car:km{scopeSuffix}"),
                Telegram.CallbackButton(L("📅 Min year", "📅 Bouwjaar"), $"car:year{scopeSuffix}")
            },
            new[]
            {
                Telegram.CallbackButton(L("⛽ Fuel", "⛽ Brandstof"), $"car:fuel{scopeSuffix}"),
                Telegram.CallbackButton(L("⚙️ Gearbox", "⚙️ Bak"), $"car:gear{scopeSuffix}")
            },
            new[]
            {
                Telegram.CallbackButton(rule.RequireApk ? "✅ APK: ON" : "❌ APK: OFF", $"car:apk{scopeSuffix}"),
                Telegram.CallbackButton(rule.RequireNap ? "✅ NAP: ON" : "❌ NAP: OFF", $"car:nap{scopeSuffix}")
            },
            new[]
            {
                Telegram.CallbackButton(L("📍 Distance", "📍 Afstand"), $"car:dist{scopeSuffix}"),
                Telegram.CallbackButton($"⚡ {speedText}", $"car:speed{scopeSuffix}")
            }
        };

        if (isNew)
        {
            rows.Add(new[]
            {
                Telegram.CallbackButton(L("💾 Save car search", "💾 Opslaan"), "car:save"),
                Telegram.CallbackButton(L("❌ Cancel", "❌ Annuleer"), "car:home")
            });
        }
        else
        {
            rows.Add(new[]
            {
                Telegram.CallbackButton(L("⚡ Check now", "⚡ Check nu"), $"chk:{rule.Id}:0"),
                Telegram.CallbackButton(L("🗑️ Delete", "🗑️ Verwijder"), $"car:del:{rule.Id}")
            });
            rows.Add(new[]
            {
                Telegram.CallbackButton(L("⬅️ Back to Cars", "⬅️ Terug naar Auto's"), "car:home"),
                Telegram.CallbackButton("🏠 Menu", "menu:home")
            });
        }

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

    private async Task SendCarBrandPicker(long? editMessageId = null)
    {
        List<object[]> rows = new List<object[]>();
        for (int i = 0; i < PopularCarBrands.Length; i += 2)
        {
            if (i + 1 < PopularCarBrands.Length)
            {
                rows.Add(new[]
                {
                    Telegram.CallbackButton(PopularCarBrands[i], $"car:setbrand:{PopularCarBrands[i].ToLowerInvariant()}"),
                    Telegram.CallbackButton(PopularCarBrands[i + 1], $"car:setbrand:{PopularCarBrands[i + 1].ToLowerInvariant()}")
                });
            }
            else
            {
                rows.Add(new[]
                {
                    Telegram.CallbackButton(PopularCarBrands[i], $"car:setbrand:{PopularCarBrands[i].ToLowerInvariant()}")
                });
            }
        }

        rows.Add(new[]
        {
            Telegram.CallbackButton(L("✏️ Type brand/model", "✏️ Typ merk/model"), "car:setbrand:custom"),
            Telegram.CallbackButton(L("⬅️ Back", "⬅️ Terug"), "car:back")
        });

        string text = L(
            "🚗 <b>Pick a car brand</b> (or tap Type brand/model for e.g. <code>volkswagen golf</code>):",
            "🚗 <b>Kies een automerk</b> (of tik op Typ merk/model voor bijv. <code>volkswagen golf</code>):");
        string markup = Telegram.InlineKeyboard(rows);
        if (editMessageId.HasValue)
        {
            await session.Telegram.EditMessage(editMessageId.Value, text, markup, parseMode: "HTML");
        }
        else
        {
            await session.Telegram.SendText(text, markup, parseMode: "HTML");
        }
    }

    private async Task SendCarPricePicker(long? editMessageId = null)
    {
        List<object[]> rows = new List<object[]>();
        for (int i = 0; i < CarPricePresets.Length; i += 2)
        {
            List<object> row = new List<object>();
            for (int j = i; j < Math.Min(i + 2, CarPricePresets.Length); j++)
            {
                int p = CarPricePresets[j];
                string lbl = "€" + p.ToString("#,0", CultureInfo.GetCultureInfo("nl-NL"));
                row.Add(Telegram.CallbackButton(lbl, $"car:setprice:{p}"));
            }
            rows.Add(row.ToArray());
        }
        rows.Add(new[]
        {
            Telegram.CallbackButton(L("✏️ Custom €", "✏️ Eigen prijs"), "car:setprice:custom"),
            Telegram.CallbackButton(L("⬅️ Back", "⬅️ Terug"), "car:back")
        });

        string text = $"💶 <b>{L("Pick max price:", "Kies maximale prijs:")}</b>";
        string markup = Telegram.InlineKeyboard(rows);
        if (editMessageId.HasValue)
        {
            await session.Telegram.EditMessage(editMessageId.Value, text, markup, parseMode: "HTML");
        }
        else
        {
            await session.Telegram.SendText(text, markup, parseMode: "HTML");
        }
    }

    private async Task SendCarMileagePicker(long? editMessageId = null)
    {
        List<object[]> rows = new List<object[]>();
        for (int i = 0; i < CarMileagePresets.Length; i += 2)
        {
            List<object> row = new List<object>();
            for (int j = i; j < Math.Min(i + 2, CarMileagePresets.Length); j++)
            {
                int km = CarMileagePresets[j];
                string lbl = km.ToString("#,0", CultureInfo.GetCultureInfo("nl-NL")) + " km";
                row.Add(Telegram.CallbackButton(lbl, $"car:setkm:{km}"));
            }
            rows.Add(row.ToArray());
        }
        rows.Add(new[]
        {
            Telegram.CallbackButton(L("♾️ Any mileage", "♾️ Geen limiet"), "car:setkm:0"),
            Telegram.CallbackButton(L("✏️ Custom km", "✏️ Eigen km"), "car:setkm:custom")
        });
        rows.Add(new[] { Telegram.CallbackButton(L("⬅️ Back", "⬅️ Terug"), "car:back") });

        string text = $"🛣️ <b>{L("Pick max mileage (km):", "Kies maximale kilometerstand:")}</b>";
        string markup = Telegram.InlineKeyboard(rows);
        if (editMessageId.HasValue)
        {
            await session.Telegram.EditMessage(editMessageId.Value, text, markup, parseMode: "HTML");
        }
        else
        {
            await session.Telegram.SendText(text, markup, parseMode: "HTML");
        }
    }

    private async Task SendCarYearPicker(long? editMessageId = null)
    {
        List<object[]> rows = new List<object[]>();
        for (int i = 0; i < CarYearPresets.Length; i += 3)
        {
            List<object> row = new List<object>();
            for (int j = i; j < Math.Min(i + 3, CarYearPresets.Length); j++)
            {
                int y = CarYearPresets[j];
                row.Add(Telegram.CallbackButton($"{y}+", $"car:setyear:{y}"));
            }
            rows.Add(row.ToArray());
        }
        rows.Add(new[]
        {
            Telegram.CallbackButton(L("♾️ Any year", "♾️ Elk jaar"), "car:setyear:0"),
            Telegram.CallbackButton(L("✏️ Custom year", "✏️ Eigen jaar"), "car:setyear:custom")
        });
        rows.Add(new[] { Telegram.CallbackButton(L("⬅️ Back", "⬅️ Terug"), "car:back") });

        string text = $"📅 <b>{L("Pick minimum year:", "Kies minimaal bouwjaar:")}</b>";
        string markup = Telegram.InlineKeyboard(rows);
        if (editMessageId.HasValue)
        {
            await session.Telegram.EditMessage(editMessageId.Value, text, markup, parseMode: "HTML");
        }
        else
        {
            await session.Telegram.SendText(text, markup, parseMode: "HTML");
        }
    }

    private async Task SendCarFuelPicker(long? editMessageId = null)
    {
        string markup = Telegram.InlineKeyboard(new[]
        {
            new[]
            {
                Telegram.CallbackButton("⛽ Benzine", "car:setfuel:benzine"),
                Telegram.CallbackButton("🛢️ Diesel", "car:setfuel:diesel")
            },
            new[]
            {
                Telegram.CallbackButton("🔋 Hybride", "car:setfuel:hybride"),
                Telegram.CallbackButton("⚡ Elektrisch", "car:setfuel:elektrisch")
            },
            new[]
            {
                Telegram.CallbackButton("💨 LPG", "car:setfuel:lpg"),
                Telegram.CallbackButton(L("♾️ Any fuel", "♾️ Alles"), "car:setfuel:any")
            },
            new[] { Telegram.CallbackButton(L("⬅️ Back", "⬅️ Terug"), "car:back") }
        });

        string text = $"⛽ <b>{L("Pick fuel type:", "Kies brandstof:")}</b>";
        if (editMessageId.HasValue)
        {
            await session.Telegram.EditMessage(editMessageId.Value, text, markup, parseMode: "HTML");
        }
        else
        {
            await session.Telegram.SendText(text, markup, parseMode: "HTML");
        }
    }

    private async Task SendCarGearboxPicker(long? editMessageId = null)
    {
        string markup = Telegram.InlineKeyboard(new[]
        {
            new[]
            {
                Telegram.CallbackButton("🕹️ Handgeschakeld", "car:setgear:handgeschakeld"),
                Telegram.CallbackButton("🅰️ Automaat", "car:setgear:automaat")
            },
            new[]
            {
                Telegram.CallbackButton(L("♾️ Any gearbox", "♾️ Alles"), "car:setgear:any"),
                Telegram.CallbackButton(L("⬅️ Back", "⬅️ Terug"), "car:back")
            }
        });

        string text = $"⚙️ <b>{L("Pick gearbox:", "Kies transmissie:")}</b>";
        if (editMessageId.HasValue)
        {
            await session.Telegram.EditMessage(editMessageId.Value, text, markup, parseMode: "HTML");
        }
        else
        {
            await session.Telegram.SendText(text, markup, parseMode: "HTML");
        }
    }

    private async Task SendCarDistancePicker(long? editMessageId = null)
    {
        List<object[]> rows = new List<object[]>();
        List<object> row1 = new List<object>();
        foreach (int km in CarDistancePresets)
        {
            row1.Add(Telegram.CallbackButton($"{km} km", $"car:setdist:{km}"));
        }
        rows.Add(row1.ToArray());
        rows.Add(new[]
        {
            Telegram.CallbackButton(L("♾️ Default", "♾️ Standaard"), "car:setdist:0"),
            Telegram.CallbackButton(L("⬅️ Back", "⬅️ Terug"), "car:back")
        });

        string text = $"📍 <b>{L("Pick max distance from your postcode:", "Kies maximale afstand vanaf je postcode:")}</b>";
        string markup = Telegram.InlineKeyboard(rows);
        if (editMessageId.HasValue)
        {
            await session.Telegram.EditMessage(editMessageId.Value, text, markup, parseMode: "HTML");
        }
        else
        {
            await session.Telegram.SendText(text, markup, parseMode: "HTML");
        }
    }

    private async Task SendCarSpeedPicker(SearchRule rule, long? editMessageId = null)
    {
        string uMark = rule.Urgent ? " ✓" : "";
        string nMark = !rule.Urgent && !rule.Slow ? " ✓" : "";
        string sMark = rule.Slow ? " ✓" : "";
        string markup = Telegram.InlineKeyboard(new[]
        {
            new[]
            {
                Telegram.CallbackButton($"🚨 Urgent{uMark}", "car:setspeed:urgent"),
                Telegram.CallbackButton($"⚖️ Normal{nMark}", "car:setspeed:normal"),
                Telegram.CallbackButton($"🐢 Slow{sMark}", "car:setspeed:slow")
            },
            new[] { Telegram.CallbackButton(L("⬅️ Back", "⬅️ Terug"), "car:back") }
        });

        string text = $"⚡ <b>{L("Pick check speed:", "Kies controlesnelheid:")}</b>\n" +
                      "• <b>Urgent</b>: fast (~60s day / ~2m night) + loud alerts\n" +
                      "• <b>Normal</b>: standard cadence\n" +
                      "• <b>Slow</b>: low-priority (saves budget)";
        if (editMessageId.HasValue)
        {
            await session.Telegram.EditMessage(editMessageId.Value, text, markup, parseMode: "HTML");
        }
        else
        {
            await session.Telegram.SendText(text, markup, parseMode: "HTML");
        }
    }

    private async Task HandleCarCallback(string callbackId, long messageId, string[] parts)
    {
        string sub = parts.Length >= 2 ? parts[1] : "";

        if (sub == "home")
        {
            await RunWithCallbackAck(callbackId, () => SendCarsMenu(messageId));
            return;
        }

        if (sub == "new")
        {
            step = "";
            editCarRuleId = 0;
            draftCarRule = new SearchRule
            {
                Query = "",
                MaxPrice = 5000,
                Category = "91",
                MaxMileage = 180000,
                RequireApk = true,
                RequireNap = true
            };
            await RunWithCallbackAck(callbackId, () => SendCarBrandPicker(messageId));
            return;
        }

        if (sub == "edit" && parts.Length >= 3 && int.TryParse(parts[2], out int ruleId))
        {
            step = "";
            draftCarRule = null;
            SearchRule? existing = session.SearchList.FindById(ruleId);
            if (existing == null)
            {
                await RunWithCallbackAck(callbackId, () => SendCarsMenu(messageId), "Car search not found");
                return;
            }
            editCarRuleId = existing.Id;
            await RunWithCallbackAck(callbackId, () => SendCarEditor(existing, isNew: false, messageId));
            return;
        }

        if (sub == "del" && parts.Length >= 3 && int.TryParse(parts[2], out int delId))
        {
            step = "";
            draftCarRule = null;
            editCarRuleId = 0;
            SearchRule? existing = session.SearchList.FindById(delId);
            if (existing == null)
            {
                await RunWithCallbackAck(callbackId, () => SendCarsMenu(messageId), "Already removed");
                return;
            }

            lastDeletedRule = existing;
            session.SearchList.Remove(existing.Key, out string removedKey);
            if (removedKey != "")
            {
                session.RemoveWatermark(removedKey);
                session.Scheduler.Remove(removedKey);
                session.Stats.Remove(removedKey);
                session.AutoPrices.RemoveOverride(removedKey);
            }

            await RunWithCallbackAck(callbackId, () => session.Telegram.EditMessage(
                messageId,
                $"🗑️ {L("Removed car search", "Auto-zoekopdracht verwijderd")}: <b>{Encode(existing.Query)}</b>.",
                UndoMarkup("undo:search", "car:home", L("🚗 Back to Cars", "🚗 Terug naar Auto's")),
                parseMode: "HTML"), $"Removed {existing.Query}");
            return;
        }

        // If the button came from a specific saved car card (trailing ":id<N>"), bind to that exact car rule so stale cards can't mutate another car
        if (parts.Length >= 3 && parts[^1].StartsWith("id", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(parts[^1].AsSpan(2), out int scopedCarId) && scopedCarId > 0)
        {
            editCarRuleId = scopedCarId;
            draftCarRule = null;
        }

        SearchRule? active = GetActiveCarRule(out bool isNew);
        if (active == null)
        {
            await RunWithCallbackAck(callbackId, () => SendCarsMenu(messageId), "Session expired");
            return;
        }

        if (sub == "back")
        {
            if (isNew && string.IsNullOrWhiteSpace(active.Query))
            {
                await RunWithCallbackAck(callbackId, () => SendCarsMenu(messageId));
                return;
            }
            await RunWithCallbackAck(callbackId, () => SendCarEditor(active, isNew, messageId));
            return;
        }

        if (sub == "brand")
        {
            await RunWithCallbackAck(callbackId, () => SendCarBrandPicker(messageId));
            return;
        }

        if (sub == "setbrand" && parts.Length >= 3)
        {
            string val = parts[2].Trim();
            if (val == "custom")
            {
                step = "car_brand";
                await session.Telegram.AnswerCallbackQuery(callbackId);
                await session.Telegram.SendText(L(
                    "🚗 Type the car brand or model (e.g. <code>volkswagen golf</code> or <code>toyota aygo</code>). (or /cancel)",
                    "🚗 Typ het merk of model (bijv. <code>volkswagen golf</code> of <code>toyota aygo</code>). (of /cancel)"),
                    parseMode: "HTML");
                return;
            }

            string prevQuery = active.Query;
            active.Query = val;
            if (!isNew && !PersistEditedCarRule(active, out string err))
            {
                active.Query = prevQuery;
                await RunWithCallbackAck(callbackId, () => SendCarEditor(active, false, messageId, err), "Duplicate");
                return;
            }

            await RunWithCallbackAck(callbackId, () => SendCarEditor(active, isNew, messageId), $"Brand: {CapitalizeFirst(val)}");
            return;
        }

        if (sub == "price")
        {
            await RunWithCallbackAck(callbackId, () => SendCarPricePicker(messageId));
            return;
        }

        if (sub == "setprice" && parts.Length >= 3)
        {
            if (parts[2] == "custom")
            {
                step = "car_price";
                await session.Telegram.AnswerCallbackQuery(callbackId);
                await session.Telegram.SendText(L(
                    "💶 Type max price in euros (e.g. <code>6500</code>). (or /cancel)",
                    "💶 Typ de maximale prijs in euro's (bijv. <code>6500</code>). (of /cancel)"),
                    parseMode: "HTML");
                return;
            }

            if (int.TryParse(parts[2], out int p) && p >= 0)
            {
                active.MaxPrice = p;
                if (!isNew)
                {
                    PersistEditedCarRule(active, out _);
                    session.AutoPrices.RemoveOverride(active.Key);
                }
                await RunWithCallbackAck(callbackId, () => SendCarEditor(active, isNew, messageId), $"Max €{p}");
                return;
            }
        }

        if (sub == "km")
        {
            await RunWithCallbackAck(callbackId, () => SendCarMileagePicker(messageId));
            return;
        }

        if (sub == "setkm" && parts.Length >= 3)
        {
            if (parts[2] == "custom")
            {
                step = "car_km";
                await session.Telegram.AnswerCallbackQuery(callbackId);
                await session.Telegram.SendText(L(
                    "🛣️ Type max mileage in km (e.g. <code>160000</code> or <code>0</code> for any). (or /cancel)",
                    "🛣️ Typ maximale km-stand (bijv. <code>160000</code> of <code>0</code> voor geen limiet). (of /cancel)"),
                    parseMode: "HTML");
                return;
            }

            if (int.TryParse(parts[2], out int km) && km >= 0)
            {
                active.MaxMileage = km;
                if (!isNew) PersistEditedCarRule(active, out _);
                string toast = km > 0 ? $"Max {km:N0} km" : "Any mileage";
                await RunWithCallbackAck(callbackId, () => SendCarEditor(active, isNew, messageId), toast);
                return;
            }
        }

        if (sub == "year")
        {
            await RunWithCallbackAck(callbackId, () => SendCarYearPicker(messageId));
            return;
        }

        if (sub == "setyear" && parts.Length >= 3)
        {
            if (parts[2] == "custom")
            {
                step = "car_year";
                await session.Telegram.AnswerCallbackQuery(callbackId);
                await session.Telegram.SendText(L(
                    "📅 Type minimum build year (e.g. <code>2014</code> or <code>0</code> for any). (or /cancel)",
                    "📅 Typ minimaal bouwjaar (bijv. <code>2014</code> of <code>0</code> voor elk jaar). (of /cancel)"),
                    parseMode: "HTML");
                return;
            }

            if (int.TryParse(parts[2], out int yr) && (yr == 0 || (yr >= 1950 && yr <= 2035)))
            {
                active.MinYear = yr;
                if (!isNew) PersistEditedCarRule(active, out _);
                await RunWithCallbackAck(callbackId, () => SendCarEditor(active, isNew, messageId), yr > 0 ? $"{yr}+" : "Any year");
                return;
            }
        }

        if (sub == "fuel")
        {
            await RunWithCallbackAck(callbackId, () => SendCarFuelPicker(messageId));
            return;
        }

        if (sub == "setfuel" && parts.Length >= 3)
        {
            active.Fuel = parts[2] == "any" ? "" : parts[2].Trim().ToLowerInvariant();
            if (!isNew) PersistEditedCarRule(active, out _);
            await RunWithCallbackAck(callbackId, () => SendCarEditor(active, isNew, messageId), active.Fuel != "" ? $"Fuel: {active.Fuel}" : "Any fuel");
            return;
        }

        if (sub == "gear")
        {
            await RunWithCallbackAck(callbackId, () => SendCarGearboxPicker(messageId));
            return;
        }

        if (sub == "setgear" && parts.Length >= 3)
        {
            active.Gearbox = parts[2] == "any" ? "" : parts[2].Trim().ToLowerInvariant();
            if (!isNew) PersistEditedCarRule(active, out _);
            await RunWithCallbackAck(callbackId, () => SendCarEditor(active, isNew, messageId), active.Gearbox != "" ? $"Gearbox: {active.Gearbox}" : "Any gearbox");
            return;
        }

        if (sub == "dist")
        {
            await RunWithCallbackAck(callbackId, () => SendCarDistancePicker(messageId));
            return;
        }

        if (sub == "setdist" && parts.Length >= 3 && int.TryParse(parts[2], out int dist) && dist >= 0)
        {
            active.MaxKm = dist;
            if (!isNew) PersistEditedCarRule(active, out _);
            await RunWithCallbackAck(callbackId, () => SendCarEditor(active, isNew, messageId), dist > 0 ? $"Max {dist} km" : "Default distance");
            return;
        }

        if (sub == "apk")
        {
            active.RequireApk = !active.RequireApk;
            if (!isNew) PersistEditedCarRule(active, out _);
            await RunWithCallbackAck(callbackId, () => SendCarEditor(active, isNew, messageId), active.RequireApk ? "APK required ON" : "APK required OFF");
            return;
        }

        if (sub == "nap")
        {
            active.RequireNap = !active.RequireNap;
            if (!isNew) PersistEditedCarRule(active, out _);
            await RunWithCallbackAck(callbackId, () => SendCarEditor(active, isNew, messageId), active.RequireNap ? "NAP required ON" : "NAP required OFF");
            return;
        }

        if (sub == "speed")
        {
            await RunWithCallbackAck(callbackId, () => SendCarSpeedPicker(active, messageId));
            return;
        }

        if (sub == "setspeed" && parts.Length >= 3)
        {
            string tier = parts[2].ToLowerInvariant();
            active.Urgent = tier == "urgent";
            active.Slow = tier == "slow";
            if (!isNew)
            {
                PersistEditedCarRule(active, out _);
                session.Scheduler.WakeUpRuleAndGroups(active);
            }
            string toast = active.Urgent ? "Speed: Urgent 🚨" : (active.Slow ? "Speed: Slow 🐢" : "Speed: Normal ⚖️");
            await RunWithCallbackAck(callbackId, () => SendCarEditor(active, isNew, messageId), toast);
            return;
        }

        if (sub == "save" && isNew)
        {
            if (string.IsNullOrWhiteSpace(active.Query))
            {
                await RunWithCallbackAck(callbackId, () => SendCarBrandPicker(messageId), "Pick a brand first");
                return;
            }

            string addMsg = session.SearchList.AddRule(active);
            if (!addMsg.StartsWith("✅", StringComparison.Ordinal))
            {
                await RunWithCallbackAck(callbackId, () => SendCarEditor(active, isNew: true, messageId, Encode(addMsg)), "Not saved");
                return;
            }

            draftCarRule = null;
            editCarRuleId = 0;
            string htmlMsg = AppendAddBudgetWarning(active, addMsg);
            string markup = Telegram.InlineKeyboard(new[]
            {
                new[]
                {
                    Telegram.CallbackButton(L("🚗 Back to Cars", "🚗 Terug naar Auto's"), "car:home"),
                    Telegram.CallbackButton("🏠 Menu", "menu:home")
                }
            });
            await RunWithCallbackAck(callbackId, () => session.Telegram.EditMessage(messageId, htmlMsg, markup, parseMode: "HTML"), "Saved!");
            return;
        }

        await session.Telegram.AnswerCallbackQuery(callbackId);
    }

    private async Task<bool> TryHandleCarStepInput(string text)
    {
        if (step != "car_brand" && step != "car_price" && step != "car_km" && step != "car_year")
        {
            return false;
        }

        SearchRule? active = GetActiveCarRule(out bool isNew);
        if (active == null)
        {
            step = "";
            await session.Telegram.SendText("⚠️ Car editor expired. Send /cars to open it again.");
            return true;
        }

        if (step == "car_brand")
        {
            string clean = text.Trim();
            if (clean == "" || clean.Contains(';') || clean.Contains('|'))
            {
                await session.Telegram.SendText("❌ Send a valid car brand/model without ';' or '|', e.g. <code>volkswagen golf</code>. (or /cancel)", parseMode: "HTML");
                return true;
            }

            string prevQuery = active.Query;
            active.Query = clean;
            step = "";
            if (!isNew && !PersistEditedCarRule(active, out string err))
            {
                active.Query = prevQuery;
                await SendCarEditor(active, false, notice: err);
                return true;
            }

            await SendCarEditor(active, isNew);
            return true;
        }

        if (step == "car_price")
        {
            if (!TryParseEuro(text, out double parsedPrice) || parsedPrice < 0 || parsedPrice > 1_000_000)
            {
                await session.Telegram.SendText("❌ Send a whole euro amount like <code>6500</code>. (or /cancel)", parseMode: "HTML");
                return true;
            }

            active.MaxPrice = (int)Math.Round(parsedPrice);
            step = "";
            if (!isNew)
            {
                PersistEditedCarRule(active, out _);
                session.AutoPrices.RemoveOverride(active.Key);
            }
            await SendCarEditor(active, isNew);
            return true;
        }

        if (step == "car_km")
        {
            string clean = text.ToLowerInvariant().Replace("km", "").Replace(".", "").Replace(" ", "").Trim();
            int km;
            if (clean.EndsWith("k", StringComparison.Ordinal) &&
                int.TryParse(clean.Substring(0, clean.Length - 1), out int kVal) && kVal >= 0 && kVal <= 2000)
            {
                km = kVal * 1000;
            }
            else if (!int.TryParse(clean, out km) || km < 0 || km > 2_000_000)
            {
                await session.Telegram.SendText("❌ Send a number like <code>160000</code> (or <code>160k</code>, max 2.000.000, or <code>0</code> for any). (or /cancel)", parseMode: "HTML");
                return true;
            }

            active.MaxMileage = km;
            step = "";
            if (!isNew) PersistEditedCarRule(active, out _);
            await SendCarEditor(active, isNew);
            return true;
        }

        if (step == "car_year")
        {
            string clean = text.Trim().TrimEnd('+');
            if (!int.TryParse(clean, out int yr) || (yr != 0 && (yr < 1950 || yr > 2035)))
            {
                await session.Telegram.SendText("❌ Send a year between 1950 and 2035 (or <code>0</code> for any). (or /cancel)", parseMode: "HTML");
                return true;
            }

            active.MinYear = yr;
            step = "";
            if (!isNew) PersistEditedCarRule(active, out _);
            await SendCarEditor(active, isNew);
            return true;
        }

        return false;
    }

    private static string FormatCarRuleShortSummary(SearchRule r)
    {
        List<string> parts = new List<string>();
        if (r.MaxPrice > 0) parts.Add("max €" + r.MaxPrice.ToString("#,0", CultureInfo.GetCultureInfo("nl-NL")));
        if (r.MaxMileage > 0) parts.Add($"≤{r.MaxMileage / 1000}k km");
        if (r.MinYear > 0) parts.Add($"{r.MinYear}+");
        if (r.Fuel != "") parts.Add(CapitalizeFirst(r.Fuel));
        if (r.Gearbox != "") parts.Add(CapitalizeFirst(r.Gearbox));
        if (r.RequireApk) parts.Add("APK");
        if (r.RequireNap) parts.Add("NAP");
        return parts.Count > 0 ? string.Join(" · ", parts) : "all cars";
    }

    private static string CapitalizeFirst(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        return char.ToUpperInvariant(s[0]) + s.Substring(1);
    }
}
