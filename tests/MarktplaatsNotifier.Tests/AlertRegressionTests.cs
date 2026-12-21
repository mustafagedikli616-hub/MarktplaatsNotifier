using MarktplaatsNotifier;
using System.Net;
using System.Text.Json;

internal static class AlertRegressionTests
{
    internal static async Task Run(string root, UserSession user, Action<string, bool, string> check)
    {
        void Test(string name, bool pass) => check(name, pass, "");
        string dir = Path.Combine(root, "alert_regressions");
        Directory.CreateDirectory(dir);
        var monitor = new Listing {
            Id = "m1234567", CategoryId = 336, Price = 199, PriceType = "MIN_BID",
            Title = "Samsung Odyssey OLED G7 S27DG702EU - 27 inch 4K Gaming Monit",
            Description = "Een gaming monitor in de doos"
        };
        var oled = new SearchRule { Query = "oled monitor", Category = "322", SubCategory = 336, MaxPrice = 220 };
        bool matched = Filters.MatchesListing(oled.Query, monitor, out string via);
        monitor.MatchedVia = via;
        var sent = SearchScheduler.BuildSentEventData("test", monitor, oled, "feed", "", 0, "", "");
        Test("Truncated OLED monitor reaches candidate expansion and records title+desc",
            matched && via == "title+desc" && (string?)sent["matchedVia"] == via &&
            SearchScheduler.OrderCandidateRulesForListing(monitor, [oled], []).Contains(oled.Key));
        monitor.Description = "";
        Test("Feed search also accepts missing words cut at an ellipsis",
            Filters.MatchesSearch(oled.Query, monitor) &&
            Filters.MatchesSearch(oled.Query, new Listing { Title = "Samsung OLED monit…" }));
        Test("Terminal four-letter prefix works without snippet",
            Filters.MatchesListing(oled.Query, monitor) && Filters.MatchesTitle(oled.Query, monitor.Title) &&
            Filters.MatchesListing(oled.Query, new Listing { Title = "Samsung OLED moni" }));
        monitor.Title = "Samsung OLED TV";
        monitor.Description = "televisie in prima staat";
        Test("Unrelated TV, internal partial word, very short suffix and incomplete model are rejected",
            !Filters.MatchesListing(oled.Query, monitor) &&
            !Filters.MatchesListing(oled.Query, new Listing { Title = "Samsung OLED monit TV" }) &&
            !Filters.MatchesListing(oled.Query, new Listing { Title = "OLED mon" }) &&
            !Filters.MatchesListing("latitude 54900", new Listing { Title = "Latitude 5490" }));
        monitor.Title = "Samsung OLED";
        monitor.Description = "Met krassen, gaming monit";
        Test("Description trailing prefix match keeps skip filters and requires all missing words",
            Filters.MatchesListing(oled.Query, monitor, out via) && via == "title+desc" &&
            !Filters.MatchesListing("oled monitor ultrawide", monitor) &&
            Filters.FindSkipWord(monitor.Title, monitor.Description, ["krassen"], oled.Query) != "");
        Test("Description-only model mentions, upgrade notes, and interior 4-letter prefixes do not match",
            !Filters.MatchesListing("rtx 3070", new Listing { Title = "GTX 1060 6GB", Description = "Verkoop wegens upgrade naar RTX 3070" }) &&
            !Filters.MatchesListing("rtx 4070", new Listing { Title = "RTX 3060 12GB", Description = "Overgestapt naar RTX 4070" }) &&
            !Filters.MatchesListing("oled monitor", new Listing { Title = "AOC 24 inch TN monitor", Description = "Wegens overstap naar OLED monitor" }) &&
            !Filters.MatchesListing("i5 13600k", new Listing { Title = "Core i3-12100F", Description = "Geüpgraded naar i5 13600K" }) &&
            !Filters.MatchesListing("ssd", new Listing { Title = "HDD 500GB", Description = "Vervangen door een SSD" }) &&
            !Filters.MatchesListing("macbook", new Listing { Title = "Laptop tas 13 inch", Description = "Past perfect voor MacBook" }) &&
            !Filters.MatchesListing("oled monitor", new Listing { Title = "Samsung OLED", Description = "Goede moni voor gaming" }) &&
            !Filters.MatchesListing("videokaart", new Listing { Title = "PC onderdelen", Description = "Leuke video van de bouw" }) &&
            !Filters.MatchesListing("playstation", new Listing { Title = "TV 55 inch", Description = "Plug and play televisie" }));
        Test("Normal descriptions with 'geen', 'geschikt voor', or an earlier sentence upgrade still match",
            Filters.MatchesListing("oled monitor", new Listing { Title = "Samsung OLED", Description = "Geen krassen. Mooie OLED monitor in doos" }) &&
            Filters.MatchesListing("oled monitor", new Listing { Title = "Samsung OLED", Description = "Geen dode pixels, top gaming monitor" }) &&
            Filters.MatchesListing("oled monitor", new Listing { Title = "Samsung OLED", Description = "Geschikt voor gaming, 240Hz monitor" }) &&
            Filters.MatchesListing("oled monitor", new Listing { Title = "Samsung OLED", Description = "Wegens upgrade. Mooie gaming monitor" }));
        monitor.Description = "Gaming monitor";
        Test("Full description token supplements a short title", Filters.MatchesListing(oled.Query, monitor));
        monitor.Title = "Samsung OLED monitor";
        Test("Full title keeps plain title attribution after cache invalidation",
            Filters.MatchesListing(oled.Query, monitor, out via) && via == "title");

        Test("SSD-only rules need real product evidence",
            !Filters.MatchesListing("ssd", new Listing { Title = "Samsung monitor" }) &&
            Filters.MatchesListing("ssd", new Listing { Title = "NVMe", Description = "Samsung SSD" }, out via) &&
            via == "title+desc");
        var hi = new FirehoseBucket("322/339#hi", "322", 339, true, 600, 300);
        var both = new HashSet<string> { "322/339", "322/339#hi" };
        Test("Healthy low buckets with an API cap below the planned split leave no gap",
            SearchScheduler.GetEffectiveBucketMinPriceEuros(hi, both, 180) == 180 &&
            SearchScheduler.GetEffectiveBucketMinPriceEuros(hi, both, 400) == 300 &&
            SearchScheduler.GetEffectiveBucketMinPriceEuros(hi, new HashSet<string>(), 180) == 0);

        var history = new ListingHistory(dir);
        var catalog = new ProductCatalog(dir);
        var rule = new SearchRule { Query = "laptop", MaxPrice = 200, Category = "322", SubCategory = 339 };
        for (int i = 0; i < 12; i++)
            history.Remember(new Listing { Id = $"test-{i}", Title = $"HP laptop Intel Core i5 8GB #{i}", Price = 150, CategoryId = 339 }, rule.Key, true);
        var lot = new Listing { Id = "m2000001", Title = "4x Gebruikte laptops HP en Dell - i5 en i7", Price = 150, PriceType = "FIXED", CategoryId = 339 };
        history.Remember(lot, rule.Key, true);
        var single = new Listing { Title = "HP laptop Intel Core i5", Price = 150, CategoryId = 339 };
        var normal = catalog.ResolveForListing(single, rule, history, null);
        Test("Four-laptop lot bypasses the single-laptop €38 saving check, single still uses it",
            catalog.ResolveForListing(lot, rule, history, null) == null &&
            history.TypicalPrice(rule.Key, 339, out _, null, lot.Title, "", out _) == 0 &&
            normal?.NormalPrice == 150 && normal.SampleCount >= 8 &&
            !DealGrader.PassesMinimumSaving(single, rule, 150, 40, out _));
        history.Save();
        var reload = new ListingHistory(dir);
        reload.Load();
        double median = reload.TypicalPrice(rule.Key, 339, out int sampleCount, null, single.Title, "", out _);
        Test("Historical lots stay out of single-unit pricing after reload", sampleCount == 12 && median == 150);
        string lotTg = Telegram.BuildListingMessageBody(lot, "", dutch: true);
        Test("Lot unit cost is conditional, keeps literal 📦 in Telegram, and is shown in both notification formats",
            lotTg.Contains("📦 Partij") && lotTg.Contains("€37.50") &&
            DiscordWebhookNotifier.BuildListingEmbedDescription(lot, "", dutch: false).Contains("€37.50"));
        lot.Description = "Prijs per stuk";
        Test("Never divide an explicit per-piece offer by the lot count",
            !Telegram.BuildListingMessageBody(lot, "", dutch: true).Contains("€37.50") &&
            HardwareLot.Detect(lot.Title, lot.Description)?.PerUnit == true);
        Test("Desktop lots and ambiguous quantities stay separate from a single computer",
            HardwareLot.Detect("Partij Dell Optiplex desktops")?.Kind == "computers" &&
            HardwareLot.Detect("3x Lenovo ThinkPad T490")?.Count == 3 &&
            HardwareLot.Detect("Partij laptops Del HP Acer")?.Count == 0 &&
            HardwareLot.Detect("MacBook Dell en HP laptops collectie goede prijs")?.Kind == "computers" &&
            HardwareLot.Detect("HP laptop met 2x 8GB DDR4 en 1TB SSD") == null &&
            HardwareLot.Detect("Gaming PC 2x SSD 1TB") == null);
        Test("DDR4 kit math covers uneven kits and preserves the form factor",
            VariantClassifier.Extract("Samsung 3x8GB SO-DIMM DDR4", "ddr4")?.Key == "ram-ddr4-24gb-sodimm" &&
            VariantClassifier.Extract("Samsung 3×8 GB SO-DIMM", "ram", "DDR4 3200")?.Key == "ram-ddr4-24gb-sodimm" &&
            VariantClassifier.Extract("Samsung 2x4GB SO-DIMM DDR4", "ddr4")?.Key == "ram-ddr4-8gb-sodimm" &&
            VariantClassifier.Extract("Corsair Vengeance 2x16GB DDR4", "ddr4")?.Key == "ram-ddr4-32gb");
        var drives = new Listing { Id = "m2000002", Price = 65, PriceType = "FIXED",
            Title = "3x SSD m.2 256GB, 512GB en 1TB", Description = "Alles in 1 koop",
            PriceText = "€65", Link = "https://example.invalid/listing" };
        var lotInfo = HardwareLot.Detect(drives.Title);
        Test("Mixed SSD listing retains all sizes without borrowing a single-drive valuation",
            lotInfo?.Count == 3 && lotInfo.Capacities == "256GB + 512GB + 1TB" &&
            lotInfo.Notice(drives, false).Contains("€21.67") &&
            VariantClassifier.Extract(drives.Title, "ssd")?.Family == "lot" &&
            ProductCatalog.MatchStrict("3x Samsung 980 Pro SSD 1TB", "ssd") == null);
        Test("Storage multipliers represent drives, peripheral ports and hardware specs do not represent computers",
            HardwareLot.Detect("3x1TB Samsung 980 Pro SSD") is { Count: 3, Capacities: "1TB" } &&
            HardwareLot.Detect("2x HDMI laptop") == null &&
            HardwareLot.Detect("2x Thunderbolt Dell laptop") == null &&
            HardwareLot.Detect("2x M.2 slot Gaming PC") == null &&
            HardwareLot.Detect("2x 2.5Gbe LAN Mini PC") == null &&
            HardwareLot.Detect("3x 120mm RGB Gaming PC") == null &&
            HardwareLot.Detect("2x DDR4 8GB voor laptop") == null &&
            HardwareLot.Detect("2x USB-C ThinkPad") == null);
        Test("Individual OEM SSDs are isolated by model and capacity",
            VariantClassifier.Extract("Samsung PM9A1 1TB NVMe", "ssd")?.Key == "ssd-pm9a1-1tb" &&
            VariantClassifier.Extract("Samsung PM991a 256GB SSD", "ssd")?.Key == "ssd-pm991a-256gb" &&
            VariantClassifier.Extract("Intel 660p 512GB", "ssd")?.Key == "ssd-660p-512gb");

        var now = DateTime.UtcNow;
        var processed = new ProcessedIdStore(dir);
        processed.MarkProcessed("cat:322/336", monitor.Id, now, 300, true);
        processed.MarkProcessed("cat:322/336", "m1234568", now, 220, false);
        processed.MarkProcessed("cat:322/336", "m1234568", now, 220, true);
        processed.Save();
        processed = new ProcessedIdStore(dir);
        processed.Load();
        monitor.PriceType = "FIXED";
        monitor.Price = 180;
        var diag = SearchScheduler.BuildSafetyMissDiagnostics(monitor, "322/336", 1234599, 300, processed, null, now);
        Test("First firehose decision survives duplicate polls and disk reload",
            diag.InitiallyOld == true && processed.InitiallyOld("cat:322/336", "m1234568") == false);
        Test("A €300 to €180 safety catch counts as a drop, an auction or an already eligible value does not",
            SearchScheduler.HasObservedSafetyDrop(monitor, diag, 200) &&
            !SearchScheduler.HasObservedSafetyDrop(monitor, diag, 350) &&
            !SearchScheduler.HasObservedSafetyDrop(new Listing { Price = 180, PriceType = "MIN_BID" }, diag, 200));
        string Cause(object data) => WeeklyTuneUp.ClassifySafetyMiss(JsonSerializer.SerializeToElement(data));
        Test("Safety classification prioritizes price evidence and distinguishes first-poll decisions",
            Cause(new { firehoseSeen = true, firehoseSeenPrice = 300, price = 180, firehoseInitiallyOld = true }) == "price lowered" &&
            Cause(new { firehoseSeen = true, firehoseInitiallyOld = true }) == "marked old" &&
            Cause(new { firehoseSeen = true, idVsWatermark = -100 }) == "seen, unclear");
        Test("Weekly diagnostics distinguish stale ads, plausible overflow, races and incomplete data",
            Cause(new { firehoseSeen = false, hoursSincePosted = 9 }) == "never seen + old" &&
            Cause(new { firehoseSeen = false, hoursSincePosted = 1, lastOverflowMinAgo = 5, idVsWatermark = -3 }) == "possible overflow" &&
            Cause(new { firehoseSeen = false, hoursSincePosted = 0.1 }) == "possible race" &&
            Cause(new { firehoseSeen = false, hoursSincePosted = 1, lastOverflowMinAgo = (int?)null }) == "unknown" &&
            Cause(new { price = 1 }) == "unknown");
        EventLog.Init(dir);
        var owner = EventLog.HashUser(user.ChatId);
        EventLog.Write("sent", SearchScheduler.BuildSentEventData(owner, monitor, oled, "safety", "", 180, "", "", diag));
        EventLog.Write("sent", new { user = owner, foundVia = "safety", firehoseSeen = false, hoursSincePosted = 12, delayMin = -1 });
        EventLog.Write("sent", new { user = owner, foundVia = "feed", firehoseSeen = true, firehoseInitiallyOld = true });
        EventLog.Write("sent", new { user = "unrelated", foundVia = "safety", firehoseSeen = true, firehoseInitiallyOld = true });
        var report = await user.TuneUp.BuildSundayTuneUpAsync(user, false, false);
        Test("Weekly report counts safety events only for the intended user, even without a valid delay",
            report.Html.Contains("Safety misses by cause") && report.Html.Contains("price lowered 1") &&
            report.Html.Contains("never seen + old 1") && !report.Html.Contains("marked old 1"));

        await TestRecovery(dir, drives, Test);
        var gate = new RequestGate();
        await gate.WaitAsync(true);
        var optional = gate.WaitAsync(true);
        var scan1 = gate.WaitAsync(false);
        var scan2 = gate.WaitAsync(false);
        var scan3 = gate.WaitAsync(false);
        gate.Release();
        await scan1.WaitAsync(TimeSpan.FromSeconds(2));
        Test("A fresh scan moves ahead of a queued optional detail", !optional.IsCompleted && !scan2.IsCompleted);
        gate.Release();
        await scan2.WaitAsync(TimeSpan.FromSeconds(2));
        gate.Release();
        await optional.WaitAsync(TimeSpan.FromSeconds(2));
        Test("Optional checks get a turn under continuous polling", !scan3.IsCompleted);
        gate.Release();
        await scan3.WaitAsync(TimeSpan.FromSeconds(2));
        using var cts = new CancellationTokenSource();
        var canceled = gate.WaitAsync(false, cts.Token);
        cts.Cancel();
        try { await canceled; } catch (OperationCanceledException) { }
        gate.Release();
        await gate.WaitAsync(false).WaitAsync(TimeSpan.FromSeconds(2));
        gate.Release();
        Test("Canceled request does not leak the single lane", canceled.IsCanceled);
    }

    private static async Task TestRecovery(string dir, Listing ad, Action<string, bool> test)
    {
        DateTime now = DateTime.UtcNow;
        int attempts = 0;
        using var http = new HttpClient(new MockHandler(_ =>
        {
            attempts++;
            return Task.FromResult(attempts == 1
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("test outage") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true,"result":{"message_id":321}}""") });
        }));
        var notifier = new CompositeAlertNotifier([new Telegram(http, "TEST", "123")]);
        var queue = new AlertRetryQueue(dir);
        var ids = new ProcessedIdStore();
        async Task Poll()
        {
            await SearchScheduler.RunFirehoseWithCatchUpAsync(
                _ => Task.FromResult((new List<Listing>{ad.Clone()}, false)), 2000001,
                async (listing, _, old) =>
                {
                    if (old) return;
                    try
                    {
                        await queue.DeliverAsync(listing, "ssd", "", () => notifier.SendListingAlertAsync(listing, false, "URGENT"), now);
                    }
                    catch (AlertDeliveryFailedException) { }
                }, processedIds: ids, scopeKey: "cat:test");
        }
        await Poll();
        await Poll();
        test("Telegram failure is queued once despite repeated scans", attempts == 1 && queue.Due(now).Count == 0);
        queue = new AlertRetryQueue(dir);
        var pending = queue.Due(now.AddSeconds(5)).Single();
        var result = await queue.DeliverAsync(pending.Ad, pending.RuleKey, pending.ForcedAlert,
            () => notifier.SendListingAlertAsync(pending.Ad, false, "URGENT"), now.AddSeconds(5));
        test("Reload and retry succeeds independently of processed IDs, then clears disk state",
            attempts == 2 && result.TelegramMessageId == 321 && pending.Ad.Price == 65 &&
            !queue.IsCurrent(pending) && new AlertRetryQueue(dir).Due(now.AddMinutes(1)).Count == 0);
        async Task Fail(DateTime time)
        {
            try { await queue.DeliverAsync(ad, "ssd", "PRICE DROP", () => Task.FromResult(AlertSendResult.Empty), time); }
            catch (AlertDeliveryFailedException) { }
        }
        await Fail(now);
        var item = queue.Due(now.AddSeconds(5)).Single();
        await Fail(item.DueUtc);
        queue.Complete(ad.Id, item);
        test("Older callbacks cannot clear a newer retry and backoff increases",
            queue.Due(now.AddSeconds(24)).Count == 0 && queue.Due(now.AddSeconds(25)).Single().Failures == 2);
        foreach (int seconds in new[] {25, 85, 265, 565}) await Fail(now.AddSeconds(seconds));
        test("Retry attempts are bounded", queue.Due(now.AddMinutes(11)).Count == 0);
        await Fail(now);
        test("Expired alerts are removed", queue.Due(now.AddMinutes(16)).Count == 0);
        await Fail(now);
        await queue.DeliverAsync(ad, "ssd", "", () => Task.FromResult(new AlertSendResult([new SentAlertReceipt("discord", "1")])));
        test("A successful channel receipt prevents duplicate retry", queue.Due(now.AddSeconds(10)).Count == 0);
    }
}
