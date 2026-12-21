using MarktplaatsNotifier;
using System.Net;
using System.Text;
using System.Text.Json;

internal static class Roadmap24To37Tests
{
    internal static async Task Run(string root, string repoRoot, Action<string, bool, string> check)
    {
        string dir = Path.Combine(root, "roadmap_24_37");
        Directory.CreateDirectory(dir);
        RunPhase1(dir, repoRoot, check);
        RunPhase2(dir, check);
        RunPhase3(dir, check);
        await RunFixes38To41Async(dir, repoRoot, check);
    }

    private static void RunPhase3(string dir, Action<string, bool, string> rawCheck)
    {
        void check(string name, bool ok, string detail = "") => rawCheck(name, ok, detail);
        Console.WriteLine("\n=== Phase 3 (#34-#37): Repost Linking, Inventory Ledger, Search Attribution & Build Advisor ===");
        ProductCatalog catalog = new ProductCatalog(dir);

        // #34: Detect likely reposts under new listing ID
        ListingHistory repostHist = new ListingHistory(dir);
        var origListing = new Listing
        {
            Id = "m5000001",
            Title = "Lenovo ThinkPad T14 Gen 2 i5-1135G7 16GB 512GB",
            Description = "Nette laptop, accu goed",
            SellerName = "JanB",
            Price = 240,
            CategoryId = 339,
            PhotoHash = "0123456789abcdef"
        };
        repostHist.Remember(origListing, "thinkpad|322/339", uncapped: true);
        repostHist.SetPhotoHash(origListing.Id, origListing.PhotoHash);

        var sameSellerRepost = new Listing
        {
            Id = "m5000002",
            Title = "Lenovo ThinkPad T14 Gen 2 i5-1135G7 16GB 512GB",
            Description = "Nette laptop, accu goed",
            SellerName = "JanB",
            Price = 240,
            CategoryId = 339,
            PhotoHash = "0123456789abcdef"
        };
        var assessSame = repostHist.AssessLikelyRepost(sameSellerRepost);

        var otherSellerSameTitle = new Listing
        {
            Id = "m5000003",
            Title = "PS5 Slim 1TB",
            Description = "Compleet in doos",
            SellerName = "PietK",
            Price = 350,
            CategoryId = 2954,
            PhotoHash = "ffffffff00000000"
        };
        repostHist.Remember(new Listing
        {
            Id = "m5000000",
            Title = "PS5 Slim 1TB",
            Description = "Andere tekst helemaal",
            SellerName = "KeesM",
            Price = 350,
            CategoryId = 2954,
            PhotoHash = "00000000ffffffff"
        }, "ps5|356/2954", uncapped: true);
        repostHist.SetPhotoHash("m5000000", "00000000ffffffff");
        var assessOther = repostHist.AssessLikelyRepost(otherSellerSameTitle);

        var secondUnit = new Listing
        {
            Id = "m5000004",
            Title = "Lenovo ThinkPad T14 Gen 2 i5-1135G7 16GB 512GB (2e stuk)",
            Description = "Nog een exemplaar beschikbaar",
            SellerName = "JanB",
            Price = 240,
            CategoryId = 339,
            PhotoHash = "0123456789abcdef"
        };
        var assessSecond = repostHist.AssessLikelyRepost(secondUnit);

        var relistedPriceDrop = new Listing
        {
            Id = "m5000005",
            Title = "Lenovo ThinkPad T14 Gen 2 i5-1135G7 16GB 512GB",
            Description = "Nette laptop, accu goed",
            SellerName = "JanB",
            Price = 195,
            CategoryId = 339,
            PhotoHash = "0123456789abcdef"
        };
        var assessDrop = repostHist.AssessLikelyRepost(relistedPriceDrop);

        check("#34 Same seller+photo+specs+price -> silent likely repost; different seller title+price -> separate ad; 2nd unit & genuine price drop allowed visibly",
            assessSame.Kind == ListingHistory.RepostKind.LikelyRepostSameSeller && assessSame.ShouldTagSilently && assessSame.PreviousEntry?.Id == "m5000001" &&
            assessOther.Kind == ListingHistory.RepostKind.None &&
            assessSecond.Kind == ListingHistory.RepostKind.ExpandedOrSecondUnit && !assessSecond.ShouldTagSilently &&
            assessDrop.Kind == ListingHistory.RepostKind.GenuinePriceDrop && !assessDrop.ShouldTagSilently,
            $"same={assessSame.Kind} other={assessOther.Kind} second={assessSecond.Kind} drop={assessDrop.Kind}");

        // #35: Telegram inventory & profit ledger
        string invDir = Path.Combine(dir, "inv_test");
        Directory.CreateDirectory(invDir);
        InventoryLedger ledger = new InventoryLedger(invDir);
        ledger.SetStartingCash(500);

        // 3 SSDs bought for €65 -> allocated costs total €65 exact
        List<InventoryItem> ssdLot = ledger.RecordLotPurchase(
            65,
            new[] { "NVMe 256GB SSD", "NVMe 512GB SSD", "NVMe 1TB SSD" },
            weights: new[] { 15.0, 25.0, 45.0 },
            listingId: "m2479360048",
            ruleKey: "m.2 ssd 1tb|322/333");
        double lotAllocSum = Math.Round(ssdLot.Sum(i => i.PurchasePrice), 2);

        // Use one SSD inside a PC build -> cost transfers ONCE, total inventory cost unchanged (zero duplicate cost)
        InventoryItem pcBuild = ledger.RecordPurchase("Gaming PC build (B450 + 5600)", 120);
        double invCostBeforeTransfer = ledger.GetFinancialSnapshot().InventoryCost;
        bool transferred = ledger.TransferStockItemToBuild(ssdLot[0].Id, pcBuild.Id, out string transferErr);
        double invCostAfterTransfer = ledger.GetFinancialSnapshot().InventoryCost;

        // Pending €35 RAM bid leaves cash unchanged
        double cashBeforeBid = ledger.GetFinancialSnapshot().CashBalance;
        ledger.AddPendingBid("DDR4 16GB RAM", 35);
        InventoryFinancialSnapshot snapAfterBid = ledger.GetFinancialSnapshot();

        // €30 Switch marked listed at €179 creates €0 profit; €160 sale with €5 expenses -> €125 realised profit
        InventoryItem sw = ledger.RecordPurchase("Nintendo Switch V2", 30, listingId: "m2479445050", ruleKey: "switch defect|356/2943");
        ledger.MarkListed(sw.Id, 179);
        double profitWhileListed = ledger.GetFinancialSnapshot().RealisedProfit;
        ledger.MarkSold(sw.Id, 160, extraExpenses: 5);
        double profitAfterSale = ledger.GetFinancialSnapshot().RealisedProfit;

        // Persistence round-trip
        InventoryLedger reloadedLedger = new InventoryLedger(invDir);
        reloadedLedger.Load();
        check("#35 3 SSDs alloc=€65 exact; SSD transfer into PC has zero duplicate cost; €35 pending bid leaves cash unchanged; Listed €179 = €0 profit; €160 sale - €5 exp = €125 profit",
            lotAllocSum == 65.0 &&
            transferred && transferErr == "" &&
            Math.Abs(invCostBeforeTransfer - invCostAfterTransfer) < 0.001 &&
            snapAfterBid.CashBalance == cashBeforeBid && snapAfterBid.PendingBidsTotal == 35 &&
            profitWhileListed == 0 &&
            profitAfterSale == 125.0 &&
            reloadedLedger.GetFinancialSnapshot().RealisedProfit == 125.0,
            $"sum={lotAllocSum} before={invCostBeforeTransfer} after={invCostAfterTransfer} listedP={profitWhileListed} soldP={profitAfterSale}");

        // #36: Search attribution & weekly reporting
        SearchAttributionStore attr = new SearchAttributionStore(dir);
        attr.RecordDiscovery("u1", "Marktplaats", "m2477352364", "pc|322/328", new[] { "pc|322/328", "partij pc|322/328" }, "cfgA");
        attr.RecordAlertSent("u1", "Marktplaats", "m2477352364", "partij pc|322/328", new[] { "pc|322/328", "partij pc|322/328" }, "", false, "cfgA");
        // Duplicate alert call must not double-count FirstAlertCount
        attr.RecordAlertSent("u1", "Marktplaats", "m2477352364", "partij pc|322/328", new[] { "pc|322/328", "partij pc|322/328" }, "", false, "cfgA");
        ListingAttributionRecord? npb6 = attr.Get("u1", "Marktplaats", "m2477352364");

        // Two rules matching one purchase -> count profit ONCE; probably_sold never books a sale
        attr.RecordDiscovery("u1", "Marktplaats", "m2479445050", "switch defect|356/2943", new[] { "switch defect|356/2943", "nintendo switch|356/2943" }, "cfgA");
        attr.RecordAlertSent("u1", "Marktplaats", "m2479445050", "switch defect|356/2943", new[] { "switch defect|356/2943", "nintendo switch|356/2943" }, "", false, "cfgA");
        attr.LinkPurchaseAndProfit("u1", "Marktplaats", "m2479445050", sw.Id, 125.0, isRealisedSale: true);
        attr.ObserveProbablySold("u1", "Marktplaats", "m2477352364");

        List<SearchRule> attrRules = SearchList.ParseRulesFromText(string.Join("\n", new[]
        {
            "pc;100;322/328;;defect",
            "partij pc;250;322/328;;slow",
            "switch defect;60;356/2943;;defect",
            "nintendo switch;110;356/2943;;",
            "new rule;80;322/353;;slow",
            "old quiet rule;80;322/353;;slow"
        }), out _);
        Dictionary<string, DateTime> trackedDates = new(StringComparer.OrdinalIgnoreCase)
        {
            ["new rule|322/353"] = DateTime.UtcNow.AddDays(-2),
            ["old quiet rule|322/353"] = DateTime.UtcNow.AddDays(-20)
        };
        List<RuleAttributionSummary> attrReport = attr.BuildRuleReport(attrRules, trackedDates, ledger);
        double totalBookedProfit = attrReport.Sum(r => r.RealisedProfitEuros);
        RuleAttributionSummary newRuleRow = attrReport.First(r => r.RuleKey == "new rule|322/353");
        RuleAttributionSummary oldQuietRow = attrReport.First(r => r.RuleKey == "old quiet rule|322/353");
        check("#36 m2477352364 retains both pc & partij pc with 1 first alert; 2 rules matching 1 purchase count €125 profit once; probably_sold books €0; new vs old quiet separated",
            npb6 != null && npb6.DiscoveryRuleKey == "pc|322/328" && npb6.WinningAlertRuleKey == "partij pc|322/328" &&
            npb6.FirstAlertCount == 1 && !npb6.SaleBooked &&
            totalBookedProfit == 125.0 &&
            newRuleRow.IsRecentlyAdded && !newRuleRow.HasNoSendsAndOld &&
            !oldQuietRow.IsRecentlyAdded && oldQuietRow.HasNoSendsAndOld,
            $"disc={npb6?.DiscoveryRuleKey} win={npb6?.WinningAlertRuleKey} first={npb6?.FirstAlertCount} totalP={totalBookedProfit}");

        // #37: Compatible parts advisor for unfinished PC builds
        InventoryItem b450Item = new InventoryItem { Id = 1, Name = "MSI B450 Tomahawk Max", PurchasePrice = 20 };
        InventoryItem r3600Item = new InventoryItem { Id = 2, Name = "AMD Ryzen 5 3600", PurchasePrice = 40 };
        InventoryItem ddr4Item = new InventoryItem { Id = 3, Name = "Corsair 16GB DDR4 DIMM", PurchasePrice = 35 };
        InventoryItem sodimmItem = new InventoryItem { Id = 4, Name = "Samsung 16GB DDR4 SO-DIMM laptop RAM", PurchasePrice = 30 };
        InventoryItem lga1200Cpu = new InventoryItem { Id = 5, Name = "Intel Core i5-10400F", PurchasePrice = 45 };
        InventoryItem unknownPsu = new InventoryItem { Id = 6, Name = "600W Voeding onbekend merk", PurchasePrice = 20 };

        ParsedHardwareSpec sBoard = PcBuildAdvisor.ParseItemSpec(b450Item, catalog);
        ParsedHardwareSpec s3600 = PcBuildAdvisor.ParseItemSpec(r3600Item, catalog);
        ParsedHardwareSpec sDdr4 = PcBuildAdvisor.ParseItemSpec(ddr4Item, catalog);
        ParsedHardwareSpec sSoDimm = PcBuildAdvisor.ParseItemSpec(sodimmItem, catalog);
        ParsedHardwareSpec s10400 = PcBuildAdvisor.ParseItemSpec(lga1200Cpu, catalog);
        ParsedHardwareSpec sUnkPsu = PcBuildAdvisor.ParseItemSpec(unknownPsu, catalog);

        BuildCompatibilityCheck compatGood = PcBuildAdvisor.CheckCompatibility(new[] { sBoard, s3600, sDdr4 });
        BuildCompatibilityCheck compatSoDimm = PcBuildAdvisor.CheckCompatibility(new[] { sBoard, s3600, sSoDimm });
        BuildCompatibilityCheck compatLga1200 = PcBuildAdvisor.CheckCompatibility(new[] { sBoard, s10400, sDdr4 });
        BuildCompatibilityCheck compatUnkPsu = PcBuildAdvisor.CheckCompatibility(new[] { sBoard, s3600, sDdr4, sUnkPsu });

        // Complete build adding only €60 against €75 configured target -> suggest keeping combo listed
        BuildSuggestion belowTarget = PcBuildAdvisor.EvaluateCandidateBuild(
            new[] { sBoard, s3600, sDdr4 },
            targetExtraProfitEuros: 75,
            comboResaleOverride: 270,
            remainingSpendOverride: 120,
            completeResaleLowOverride: 450,
            completeResaleHighOverride: 450);

        check("#37 B450+3600+DDR4 compatible; SO-DIMM & LGA1200 incompatible; unknown PSU flagged to verify; +€60 vs €75 target -> keep combo listed",
            compatGood.IsCompatible &&
            !compatSoDimm.IsCompatible &&
            !compatLga1200.IsCompatible &&
            compatUnkPsu.IsCompatible && compatUnkPsu.VerificationWarnings.Any(w => w.Contains("PSU", StringComparison.OrdinalIgnoreCase)) &&
            belowTarget.ExtraProfitVsCombo == 60 && belowTarget.Recommendation == "keep_combo_listed",
            $"good={compatGood.IsCompatible} sodimm={compatSoDimm.IsCompatible} lga={compatLga1200.IsCompatible} psuWarns={compatUnkPsu.VerificationWarnings.Count} rec={belowTarget.Recommendation}({belowTarget.ExtraProfitVsCombo})");
    }

    private static void RunPhase2(string dir, Action<string, bool, string> rawCheck)
    {
        void check(string name, bool ok, string detail = "") => rawCheck(name, ok, detail);
        Console.WriteLine("\n=== Phase 2 (#30-#33): Lot Pricing, Bundle Valuation, Seller-Risk Split & Accessories ===");
        ProductCatalog catalog = new ProductCatalog(dir);

        // #30: Lot detection & price per unit
        var fourDells = new Listing
        {
            Id = "m2477462698",
            Title = "4X Dell optiplex 3080 micro intel i5-10500T/16GB Ram",
            Description = "Netjes getest, 280 euro per stuk",
            Price = 280,
            PriceType = "FIXED",
            PriceText = "€280"
        };
        HardwareLot? dellsLot = HardwareLot.Detect(fourDells.Title, fourDells.Description, fourDells.PriceType);
        string dellsNotice = dellsLot?.Notice(fourDells, dutch: false) ?? "";

        var threeHp = new Listing
        {
            Id = "m2478175686",
            Title = "3x HP laptop | EliteBook 840 G8, 830 G6 & ProBook 450 G3",
            Description = "Prijzen staan per laptop: G8 €250, G6 €180, ProBook €150",
            Price = 150,
            PriceType = "FIXED",
            PriceText = "€150"
        };
        HardwareLot? hpLot = HardwareLot.Detect(threeHp.Title, threeHp.Description, threeHp.PriceType);
        string hpNotice = hpLot?.Notice(threeHp, dutch: true) ?? "";

        var threeNvme = new Listing
        {
            Id = "m2479360048",
            Title = "3x SSD m.2 256GB, 512GB en 1TB",
            Description = "Alles in 1 koop 65 euro",
            Price = 65,
            PriceType = "MIN_BID",
            PriceText = "Bieden vanaf €65"
        };
        HardwareLot? nvmeLot = HardwareLot.Detect(threeNvme.Title, threeNvme.Description, threeNvme.PriceType);
        string nvmeNotice = nvmeLot?.Notice(threeNvme, dutch: false) ?? "";

        var vanafLotAd = new Listing
        {
            Id = "m9900010",
            Title = "3x Lenovo ThinkPad T14",
            Description = "Los te koop vanaf €150",
            Price = 150,
            PriceType = "FIXED"
        };
        HardwareLot? vanafLot = HardwareLot.Detect(vanafLotAd.Title, vanafLotAd.Description, vanafLotAd.PriceType);

        check("#30 4 Dells @ €280 each -> €1120 for 4; 3 HP laptops per laptop -> no €50 claim; 3x NVMe alles in 1 koop -> €65 total; vanaf/los suppresses bonus",
            dellsLot is { PriceBasis: LotPriceBasis.PerUnit, Count: 4 } &&
            dellsLot.EstimateTotalPrice(fourDells) == 1120 &&
            dellsNotice.Contains("€1120") && !dellsNotice.Contains("€70") &&
            hpLot is { PerUnit: true, Count: 3 } && !hpNotice.Contains("€50") &&
            nvmeLot is { PriceBasis: LotPriceBasis.Total, Count: 3 } &&
            nvmeLot.EstimateTotalPrice(threeNvme) == 65 && nvmeNotice.Contains("€65 total") &&
            vanafLot is { PriceBasis: LotPriceBasis.Unknown, SuppressesLotBonus: true } &&
            !vanafLot.Notice(vanafLotAd, false).Contains("€50"),
            $"dells={dellsNotice} | hp={hpNotice} | nvme={nvmeNotice}");

        check("#30 Hardware specs never misdetected as computer lots",
            HardwareLot.Detect("2x Thunderbolt Dell laptop") == null &&
            HardwareLot.Detect("3x 120mm RGB Gaming PC") == null &&
            HardwareLot.Detect("2x DDR4 8GB voor laptop") == null);

        // #31: Component-level valuation for CPU bundles and complete PCs
        BundleStrategyComparison comp = BundleValuator.CompareStrategies(
            comboPurchasePrice: 270, extraPartsCost: 100 + 20, completePcResaleEstimate: 450);
        BundleValuationResult boardCompatOnly = BundleValuator.EvaluateListing(
            new Listing { Title = "MSI B450 Tomahawk moederbord", Description = "Ondersteunt Ryzen 5600X met laatste BIOS", CategoryId = 335, Price = 55 },
            catalog);
        BundleValuationResult unknownGpuPc = BundleValuator.EvaluateListing(
            new Listing { Title = "Gaming PC Ryzen 5 5600 16GB DDR4 met snelle videokaart", CategoryId = 328, Price = 300 },
            catalog);
        BundleValuationResult knownCombo = BundleValuator.EvaluateListing(
            new Listing { Title = "Asus prime A520M-E met een Amd rijzen 5 5600 en 16gig ddr4", CategoryId = 335, Price = 50 },
            catalog);
        check("#31 €270 combo + €100 GPU + €20 SSD -> €450 sale = €60 extra; compat board gets no CPU value; unknown GPU -> no confident whole-PC estimate; each slot counted once",
            comp.FinishPcProfit == 60 && comp.ExtraProfitVsCombo == 60 &&
            !boardCompatOnly.Components.Any(c => c.Slot == "cpu") &&
            boardCompatOnly.Components.Any(c => c.Slot == "motherboard") &&
            unknownGpuPc.HasUnknownGpu && !unknownGpuPc.HasConfidentWholePcEstimate &&
            knownCombo.Components.Count(c => c.Slot == "cpu") == 1 &&
            knownCombo.Components.Count(c => c.Slot == "motherboard") == 1 &&
            knownCombo.Components.Count(c => c.Slot == "ram") == 1 &&
            knownCombo.HasThinData,
            $"extra={comp.ExtraProfitVsCombo} compatCpu={boardCompatOnly.Components.Any(c => c.Slot == "cpu")} unkGpu={unknownGpuPc.HasUnknownGpu} conf={unknownGpuPc.HasConfidentWholePcEstimate}");

        // #32: Show seller risk separately from deal quality
        var switchRule = new SearchRule { Query = "switch defect", MaxPrice = 60, Category = "356", SubCategory = 2943, Defect = true };
        var riskySwitch = new Listing
        {
            Id = "m2479445050",
            Title = "Nintendo Switch V2 met opbergcase en 3 populaire games",
            Price = 30,
            PriceText = "Bieden vanaf €30",
            PriceType = "MIN_BID",
            CategoryId = 2943,
            SellerName = "NewUser",
            SellerYears = 0,
            SellerReviewCount = 0,
            SellerVerified = false,
            CanShip = true
        };
        DealGradeEvaluation switchEval = DealGrader.Evaluate(riskySwitch, switchRule, 129.99);
        riskySwitch.CatalogNormalPrice = 129.99;
        riskySwitch.CatalogProductName = "Switch v1/v2";
        riskySwitch.CatalogSampleCount = 135;
        riskySwitch.TypicalPrice = 129.99;
        riskySwitch.TypicalCount = 135;
        riskySwitch.DealGrade = switchEval.Grade;
        riskySwitch.PriceDealGrade = switchEval.PriceGrade;
        riskySwitch.DealPctUnder = switchEval.PctUnder;
        riskySwitch.DealSavingEuros = switchEval.SavingEuros;
        riskySwitch.DealGradeReason = switchEval.Reason;
        riskySwitch.SellerRiskWarning = switchEval.SellerRiskReason;
        string switchTg = Telegram.BuildListingMessageBody(riskySwitch, "⚠️ CHECK SELLER", dutch: false);
        string switchDc = DiscordWebhookNotifier.BuildListingEmbedDescription(riskySwitch, "⚠️ CHECK SELLER", dutch: false);

        var unknownSellerAd = new Listing
        {
            Id = "m9900011",
            Title = "Nintendo Switch V2",
            Price = 110,
            PriceText = "€110",
            PriceType = "FIXED",
            CategoryId = 2943,
            SellerName = "Someone"
            // SellerYears=-1, SellerReviewCount=-1, SellerVerificationKnown=false
        };
        DealGradeEvaluation unknownSellerEval = DealGrader.Evaluate(unknownSellerAd, switchRule, 160);
        string unknownSellerTg = Telegram.BuildListingMessageBody(unknownSellerAd, "", dutch: false);
        var blocklist = new Blocklist(dir);
        blocklist.AddSeller("ScammerJan");

        check("#32 Valuable Switch shows BOTH deal estimate (STEAL/save) AND seller risk warning; blocked seller skipped; missing seller details stays unknown",
            switchEval.Grade == DealGrade.Check && switchEval.PriceGrade == DealGrade.Steal &&
            switchEval.SellerRisk == SellerRiskLevel.High &&
            switchTg.Contains("STEAL") && switchTg.Contains("CHECK") && switchTg.Contains("€30") &&
            switchDc.Contains("STEAL") && switchDc.Contains("CHECK") &&
            !unknownSellerAd.SellerDataKnown && unknownSellerEval.SellerRisk == SellerRiskLevel.Unknown &&
            unknownSellerTg.Contains("reviews unknown") && !unknownSellerTg.Contains("0 reviews") &&
            blocklist.IsSellerBlocked("ScammerJan"),
            $"grade={switchEval.Grade} priceGrade={switchEval.PriceGrade} risk={switchEval.SellerRisk}");

        // #33: Accessory low-priority & multilingual empty-box detection + phrase hit counter
        Filters.ResetPhraseHitCounts();
        string milwaukeeAcc = Filters.FindAccessoryOnlyLowPriorityPhrase("Korte blaasbuis geschikt voor Milwaukee M18", "milwaukee");
        string milwaukeeBundle = Filters.FindAccessoryOnlyLowPriorityPhrase("Milwaukee M18 boormachine met koffer", "milwaukee");
        string boiteVide = Filters.FindEmptyBoxPhrase("Boîte vide RTX 9060 XT");
        string leereVerp = Filters.FindEmptyBoxPhrase("Leere Verpackung RTX 4070");
        string soloScatola = Filters.FindEmptyBoxPhrase("Solo scatola RTX 3080");
        string legeDoos = Filters.FindEmptyBoxPhrase("Lege doos PS5");
        string withOrigBox = Filters.FindEmptyBoxPhrase("RTX 3080 met originele doos");
        Dictionary<string, int> phraseHits = Filters.GetPhraseHitCountsSnapshot();
        var lpListing = new Listing { Title = "Korte blaasbuis geschikt voor Milwaukee M18", LowPriorityAccessory = true, LowPriorityReason = milwaukeeAcc };
        check("#33 Accessory-only Milwaukee -> low priority & silent; complete tool bundle kept; multilingual empty boxes skipped; 'met originele doos' kept; phrase counts recorded",
            milwaukeeAcc == "geschikt voor" &&
            milwaukeeBundle == "" &&
            boiteVide == "boîte vide" &&
            leereVerp == "leere verpackung" &&
            soloScatola == "solo scatola" &&
            legeDoos == "lege doos" &&
            withOrigBox == "" &&
            Telegram.ShouldSendSilently(lpListing, night: false, alert: "") &&
            phraseHits.GetValueOrDefault("geschikt voor") >= 1 &&
            phraseHits.GetValueOrDefault("boîte vide") >= 1,
            $"acc={milwaukeeAcc} bundle={milwaukeeBundle} boite={boiteVide} orig={withOrigBox}");
    }

    private static void RunPhase1(string dir, string repoRoot, Action<string, bool, string> rawCheck)
    {
        void check(string name, bool ok, string detail = "") => rawCheck(name, ok, detail);
        Console.WriteLine("\n=== Phase 1 (#24-#29): Missed Deals, Aliases, Cross-Category, Lifecycle & Replay ===");

        // #24: Stop minimum prices blocking cheap, identifiable hardware + require CPU-included evidence
        List<SearchRule> additions = SearchList.ParseRulesFromText(string.Join("\n", SearchList.BudgetPcGapAdditions), out List<string> addWarnings);
        check("#26 All 8 budget PC / combo / bundle additions parse with zero warnings",
            additions.Count == 8 && addWarnings.Count == 0,
            $"count={additions.Count} warnings={string.Join("; ", addWarnings)}");

        SearchRule combo5600 = additions.First(r => r.Key.Equals("5600|322/335", StringComparison.OrdinalIgnoreCase));
        SearchRule broadRyzen = SearchList.ParseRulesFromText(
            "ryzen;230;322/335;gezocht,defect,kapot;slow,min=70", out _)[0];
        ProductCatalog catalog = new ProductCatalog(dir);

        var a520Combo = new DecisionSnapshot
        {
            TimestampUtc = new DateTime(2026, 12, 20, 14, 32, 0, DateTimeKind.Utc),
            Id = "m2479070068",
            Title = "Asus prime A520M-E met een Amd rijzen 5 5600 en 16gig ddr4",
            Snippet = "Werkende Ryzen 5 5600 met fan en 16 GB DDR4",
            CategoryId = 335,
            Price = 50,
            PriceType = "FIXED",
            CanShip = true
        };
        ReplayRuleDecision decA520 = OfflineReplayEngine.EvaluateSingleSnapshot(
            a520Combo, new[] { broadRyzen, combo5600 }, new ReplayOptions { Catalog = catalog });
        check("#24 €50 A520M-E + 5600 + RAM reaches review via 5600|322/335 while broad ryzen keeps min=70",
            decA520.Alerted && decA520.WinningRuleKey == "5600|322/335" &&
            !OfflineReplayEngine.EvaluateSingleSnapshot(a520Combo, new[] { broadRyzen }, new ReplayOptions { Catalog = catalog }).Alerted,
            $"alerted={decA520.Alerted} rule={decA520.WinningRuleKey} reason={decA520.FirstRejectionReason}");

        var b450Combo = new Listing
        {
            Id = "m2478303935",
            Title = "Asrock B450 Pro4 + AMD Ryzen 5 5600X + Cooler",
            CategoryId = 335,
            Price = 90,
            PriceType = "MIN_BID",
            CanShip = true
        };
        check("#24 €90 B450 + 5600X combo passes saving check on minsave=20 combo rule (€112.50 normal -> €22.50 saving)",
            DealGrader.PassesMinimumSaving(b450Combo, combo5600, 112.50, 40, out _) &&
            !DealGrader.PassesMinimumSaving(b450Combo, broadRyzen, 112.50, 40, out _));

        var compatBoard = new Listing
        {
            Id = "m9900001",
            Title = "A520M-E geschikt voor Ryzen 5600",
            Description = "Alleen moederbord, bios update voor Ryzen 5000",
            CategoryId = 335,
            Price = 45,
            PriceType = "FIXED",
            CanShip = true
        };
        check("#24 'A520M-E geschikt voor Ryzen 5600' gets no CPU/combo valuation and fails CPU-included check",
            !Filters.HasCpuIncludedEvidence(compatBoard, combo5600, out _) &&
            VariantClassifier.Extract(compatBoard.Title, "5600", compatBoard.Description) == null &&
            catalog.ResolveForListing(compatBoard, combo5600, null, null) == null);

        var emptyBox = new DecisionSnapshot
        {
            Id = "m9900002",
            Title = "Lege doos Ryzen 5 5600 + A520M-E",
            CategoryId = 335,
            Price = 10,
            PriceType = "FIXED",
            CanShip = true
        };
        ReplayRuleDecision decEmptyBox = OfflineReplayEngine.EvaluateSingleSnapshot(
            emptyBox, new[] { combo5600 }, new ReplayOptions { Catalog = catalog });
        check("#24 €10 empty box is skipped", !decEmptyBox.Alerted, decEmptyBox.FirstRejectionReason);

        // #25: Spelling aliases + spacing normalization + strict #23 guards
        var rijzenAd = new Listing
        {
            Id = "m2479070068",
            Title = "Asus prime A520M-E met een Amd rijzen 5 5600 en 16gig ddr4",
            CategoryId = 335
        };
        bool rijzenMatched = Filters.MatchesListing("ryzen", rijzenAd, out _, out string rijzenAlias);
        bool rysenMatched = Filters.MatchesListing("ryzen", new Listing { Title = "AMD rysen 5 5600 AM4" }, out _, out string rysenAlias);
        bool ryznMatched = Filters.MatchesListing("ryzen", new Listing { Title = "AMD ryzn 5 5600 CPU" }, out _, out string ryznAlias);
        bool nonHwRijzen = Filters.MatchesListing("ryzen", new Listing { Title = "Deeg laten rijzen in kom" }, out _, out _);
        bool mbTypo1 = Filters.MatchesListing("moederbord", new Listing { Title = "MSI B550 moederbod AM4" }, out _, out string mbAlias1);
        bool mbTypo2 = Filters.MatchesListing("moederbord", new Listing { Title = "Asus B450 moederboard" }, out _, out string mbAlias2);
        bool spacing1 = Filters.MatchesListing("rtx 3070", new Listing { Title = "MSI RTX3070 Gaming X Trio" });
        bool spacing2 = Filters.MatchesListing("ddr4 16gb", new Listing { Title = "Corsair DDR4 16 GB 3200MHz" });
        bool spacing3 = Filters.MatchesListing("ddr4 16gb", new Listing { Title = "16gig DDR4 geheugen" });
        check("#25 Spelling aliases (rijzen/rysen/ryzn with HW context, moederbod/moederboard), spacing norm & alias logging",
            rijzenMatched && rijzenAlias == "ryzen<-rijzen" &&
            rysenMatched && rysenAlias == "ryzen<-rysen" &&
            ryznMatched && ryznAlias == "ryzen<-ryzn" &&
            !nonHwRijzen &&
            mbTypo1 && mbAlias1 == "moederbord<-moederbod" &&
            mbTypo2 && mbAlias2 == "moederbord<-moederboard" &&
            spacing1 && spacing2 && spacing3 &&
            rijzenAd.Title == "Asus prime A520M-E met een Amd rijzen 5 5600 en 16gig ddr4" &&
            VariantClassifier.Extract(rijzenAd.Title, "5600")?.Key == "cpu-ryzen-5600",
            $"rijzen={rijzenMatched}({rijzenAlias}) nonHw={nonHwRijzen} var={VariantClassifier.Extract(rijzenAd.Title, "5600")?.Key}");

        check("#25 Keeps #23 tight: no upgrade-mention 4070 match, no 'video'->videokaart match, 'OLED Gaming Monit' still matches",
            !Filters.MatchesListing("rtx 4070", new Listing { Title = "RTX 3060 12GB", Description = "overgestapt naar RTX 4070" }) &&
            !Filters.MatchesListing("videokaart", new Listing { Title = "GTX 1060", Description = "video" }) &&
            !Filters.MatchesListing("gtx 1060 videokaart", new Listing { Title = "GTX 1060", Description = "video" }) &&
            !Filters.MatchesListing("videokaart", new Listing { Title = "GTX 1060 video" }) &&
            Filters.MatchesListing("oled monitor", new Listing { Title = "OLED Gaming Monit" }));

        // #26: Budget PC gaps + 238 + 8 = 246 distinct keys
        SearchRule rtx2060Rule = additions.First(r => r.Key.Equals("rtx 2060|322/353", StringComparison.OrdinalIgnoreCase));
        SearchRule rx6600Rule = additions.First(r => r.Key.Equals("rx 6600|322/353", StringComparison.OrdinalIgnoreCase));
        var msi2060 = new DecisionSnapshot
        {
            Id = "m2479397561",
            Title = "MSI RTX 2060 6GB",
            CategoryId = 353,
            Price = 100,
            PriceType = "FIXED",
            CanShip = true
        };
        ReplayRuleDecision dec2060 = OfflineReplayEngine.EvaluateSingleSnapshot(msi2060, additions, new ReplayOptions { Catalog = catalog });
        var completePc2060 = new DecisionSnapshot
        {
            Id = "m9900003",
            Title = "Gaming PC met MSI RTX 2060 6GB en Ryzen 5",
            CategoryId = 328,
            Price = 110,
            PriceType = "FIXED",
            CanShip = true
        };
        ReplayRuleDecision decPc2060 = OfflineReplayEngine.EvaluateSingleSnapshot(completePc2060, additions, new ReplayOptions { Catalog = catalog });
        var looseCooler = new DecisionSnapshot
        {
            Id = "m9900004",
            Title = "RTX 2060 koeler ventilator los",
            CategoryId = 353,
            Price = 45,
            PriceType = "FIXED",
            CanShip = true
        };
        ReplayRuleDecision decCooler = OfflineReplayEngine.EvaluateSingleSnapshot(looseCooler, additions, new ReplayOptions { Catalog = catalog });
        var soyo6600m = new Listing { Id = "m2479364323", Title = "Soyo AMD Radeon RX 6600M 8GB GDDR6 videokaart", CategoryId = 353, Price = 100, PriceType = "MIN_BID" };
        var bareMxm6600m = new Listing { Id = "m9900005", Title = "AMD RX 6600M MXM mobile module", CategoryId = 353, Price = 100, PriceType = "FIXED" };
        check("#26 RTX 2060 matches without 'videokaart', complete PC stays in 328, loose cooler skipped, 6600M PCIe vs MXM checked",
            dec2060.Alerted && dec2060.WinningRuleKey == rtx2060Rule.Key &&
            !decPc2060.Alerted &&
            !decCooler.Alerted &&
            !Filters.IsIncompleteRx6600M(soyo6600m, rx6600Rule) &&
            Filters.IsIncompleteRx6600M(bareMxm6600m, rx6600Rule),
            $"2060={dec2060.Alerted}({dec2060.WinningRuleKey}) pc={decPc2060.Alerted} cooler={decCooler.Alerted}");

        // Verify deploy/budget-pc-additions.txt + a 238-rule snapshot containing overlapping-name rules in other
        // categories (rx 6600|322/328, 5600|322/343, ryzen|322/335, partij laptops|322/339) yields 246 distinct keys.
        string additionsFile = Path.Combine(repoRoot, "deploy", "budget-pc-additions.txt");
        string additionsText = File.Exists(additionsFile)
            ? File.ReadAllText(additionsFile)
            : string.Join("\n", SearchList.BudgetPcGapAdditions);
        List<string> snapshot238 = new()
        {
            "rx 6600;420;322/328;defect;slow",
            "5600;75;322/343;defect;min=35",
            "ryzen;230;322/335;defect;slow,min=70",
            "partij laptops;250;322/339;gezocht;slow,min=40",
            "videokaart;90;322/353;waterschade;defect,bieden"
        };
        for (int i = snapshot238.Count; i < 238; i++)
        {
            snapshot238.Add($"item{i};100;322/328;;slow");
        }
        List<SearchRule> combinedRules = SearchList.ParseRulesFromText(
            string.Join("\n", snapshot238) + "\n" + additionsText, out List<string> combWarns);
        check("#26 238-rule baseline snapshot + 8 deploy/budget-pc-additions.txt rules = 246 distinct rule keys",
            combinedRules.Count == 246 && combWarns.Count == 0,
            $"count={combinedRules.Count} warnings={string.Join("; ", combWarns)}");

        // #27: Recover hardware listed in the wrong category
        SearchRule bundelLaptops = additions.First(r => r.Key.Equals("bundel laptops|322/328", StringComparison.OrdinalIgnoreCase));
        SearchRule partijLaptops339 = SearchList.ParseRulesFromText(
            "partij laptops;250;322/339;gezocht,tassen,hoezen,laders,waterschade;slow,bieden,min=40", out _)[0];
        SearchRule cpu7600Rule = SearchList.ParseRulesFromText(
            "7600;65;322/343;waterschade,defect,kapot,7600 xt,rx 7600;min=35", out _)[0];

        var laptopBundleWrongCat = new DecisionSnapshot
        {
            Id = "m2478549420",
            Title = "Bundel van 3 gebruikte laptops (Fujitsu & Dell)",
            CategoryId = 328,
            Price = 25,
            PriceType = "FIXED",
            CanShip = true
        };
        ReplayRuleDecision decLaptopBundle = OfflineReplayEngine.EvaluateSingleSnapshot(
            laptopBundleWrongCat, new[] { bundelLaptops, partijLaptops339 }, new ReplayOptions { Catalog = catalog });

        var cpuInGpuCat = new DecisionSnapshot
        {
            Id = "m2478719902",
            Title = "amd ryzen 5 7600 am5",
            CategoryId = 353,
            Price = 85,
            PriceType = "FIXED",
            CanShip = true
        };
        ReplayRuleDecision decCpuWrongCat85 = OfflineReplayEngine.EvaluateSingleSnapshot(
            cpuInGpuCat, new[] { cpu7600Rule }, new ReplayOptions { Catalog = catalog });
        var cpuInGpuCatCheap = new DecisionSnapshot
        {
            Id = "m2478719902b",
            Title = "amd ryzen 5 7600 am5",
            CategoryId = 353,
            Price = 60,
            PriceType = "FIXED",
            CanShip = true
        };
        ReplayRuleDecision decCpuWrongCat60 = OfflineReplayEngine.EvaluateSingleSnapshot(
            cpuInGpuCatCheap, new[] { cpu7600Rule }, new ReplayOptions { Catalog = catalog });
        var gamePc7600 = new DecisionSnapshot
        {
            Id = "m9900006",
            Title = "Game PC met Ryzen 7600",
            CategoryId = 328,
            Price = 60,
            PriceType = "FIXED",
            CanShip = true
        };
        ReplayRuleDecision decGamePc7600 = OfflineReplayEngine.EvaluateSingleSnapshot(
            gamePc7600, new[] { cpu7600Rule }, new ReplayOptions { Catalog = catalog });
        check("#27 Cross-category recovery: laptop bundle offered once, Ryzen 7600 in 353 recognized as CPU & respects €65 cap, Game PC never triggers CPU alert",
            decLaptopBundle.Alerted && decLaptopBundle.WinningRuleKey == "bundel laptops|322/328" &&
            !decCpuWrongCat85.Alerted && decCpuWrongCat85.FirstRejectionRuleKey == "7600|322/343" &&
            decCpuWrongCat85.FirstRejectionReason.Contains("Over max price", StringComparison.OrdinalIgnoreCase) &&
            decCpuWrongCat60.Alerted && decCpuWrongCat60.CrossCategoryAlternateRule == "7600|322/343" &&
            !decGamePc7600.Alerted,
            $"bundle={decLaptopBundle.Alerted} cpu85={decCpuWrongCat85.FirstRejectionReason} cpu60={decCpuWrongCat60.Alerted} pc7600={decGamePc7600.Alerted}");

        // #28: Separate delays after rejection from feed misses + same-pass multi-rule evaluation
        SearchRule genericGpu90 = SearchList.ParseRulesFromText("videokaart;90;322/353;waterschade;defect,bieden", out _)[0];
        var soyoSnap = new DecisionSnapshot
        {
            TimestampUtc = new DateTime(2026, 12, 21, 13, 21, 51, DateTimeKind.Utc),
            Id = "m2479364323",
            Title = "Soyo AMD Radeon RX 6600M 8GB GDDR6 videokaart",
            CategoryId = 353,
            Price = 100,
            PriceType = "MIN_BID",
            CanShip = true
        };
        ReplayRuleDecision decSoyoSamePass = OfflineReplayEngine.EvaluateSingleSnapshot(
            soyoSnap, new[] { genericGpu90, rx6600Rule }, new ReplayOptions { Catalog = catalog });
        SearchRule rx6600Rule2 = SearchList.ParseRulesFromText("radeon rx 6600;130;322/353;waterschade;min=45", out _)[0];
        ReplayReport twoRulesReport = OfflineReplayEngine.Compare(
            new[] { soyoSnap }, new[] { genericGpu90 }, new[] { genericGpu90, rx6600Rule, rx6600Rule2 },
            new ReplayOptions { Catalog = catalog });

        ListingLifecycleTracker lifecycle = new ListingLifecycleTracker(dir);
        DateTime t0 = new DateTime(2026, 12, 21, 13, 21, 51, DateTimeKind.Utc);
        lifecycle.RecordDiscovery(soyo6600m, genericGpu90.Key, "feed", "cfg1", new[] { genericGpu90.Key }, t0);
        lifecycle.RecordSkip(soyo6600m, genericGpu90.Key, "feed", "Over max price (€100 > €90)", "cfg1", t0);
        ListingLifecycleRecord sentRec = lifecycle.RecordSent(soyo6600m, "partij videokaarten|322/353", "safety", "cfg2", utcNowOverride: t0.AddMinutes(64));
        lifecycle.Save();
        ListingLifecycleTracker reloadedLifecycle = new ListingLifecycleTracker(dir);
        reloadedLifecycle.Load();
        ListingLifecycleRecord? persistedRec = reloadedLifecycle.Get("m2479364323");

        var sentWithPriorSkip = SearchScheduler.BuildSentEventData("u1", soyo6600m, rx6600Rule, "safety", "", -1, "", "",
            new SearchScheduler.SafetyMissDiagnostics("322/353", -25155, true, 100, 1125, null, null, null),
            configVersion: "cfg2", lifecycle: sentRec);
        var sentNeverFetched = SearchScheduler.BuildSentEventData("u1", soyo6600m, rx6600Rule, "safety", "", -1, "", "",
            new SearchScheduler.SafetyMissDiagnostics("322/353", -50, false, null, 1125, 5, 0.2, null),
            configVersion: "cfg2");
        check("#28 Same-pass exact GPU rule beats generic €90 rule, two matching rules emit 1 alert, lifecycle persists & separates post-rejection from feed miss, unknown age stays -1",
            decSoyoSamePass.Alerted && decSoyoSamePass.WinningRuleKey == rx6600Rule.Key &&
            twoRulesReport.NewAlertCount == 1 &&
            persistedRec != null && persistedRec.HadPriorSkipBeforeSend && persistedRec.SkipToSendMinutes == 64.0 &&
            (double)sentWithPriorSkip["delayMin"]! == -1 &&
            WeeklyTuneUp.ClassifySafetyMiss(JsonSerializer.SerializeToElement(sentWithPriorSkip)) == "delayed after rejection" &&
            WeeklyTuneUp.ClassifySafetyMiss(JsonSerializer.SerializeToElement(sentNeverFetched)) == "possible overflow",
            $"samePass={decSoyoSamePass.WinningRuleKey} skipToSend={persistedRec?.SkipToSendMinutes} cause1={WeeklyTuneUp.ClassifySafetyMiss(JsonSerializer.SerializeToElement(sentWithPriorSkip))}");

        // #29: Offline replay preserves Switch €30, 3x NVMe €65, B450 Tomahawk €20; gains €50 combo, €100 RTX 2060, €25 laptop bundle; deterministic twice
        List<SearchRule> baselineRules = SearchList.ParseRulesFromText(string.Join("\n", new[]
        {
            "switch defect;60;356/2943;gezocht,lite;slow,defect,bieden,min=20",
            "m.2 ssd 1tb;110;322/333;sata,defect;vinted",
            "b450;45;322/335;defect,kapot;slow,min=20",
            "videokaart;90;322/353;waterschade;defect,bieden",
            "ryzen;230;322/335;gezocht,defect;slow,min=70",
            "pc;100;322/328;waterschade;defect,bieden"
        }), out _);
        List<SearchRule> expandedRules = baselineRules.Concat(additions).ToList();

        List<DecisionSnapshot> replaySet = new()
        {
            new DecisionSnapshot
            {
                TimestampUtc = new DateTime(2026, 12, 21, 16, 33, 0, DateTimeKind.Utc),
                Id = "m2479445050",
                Title = "Nintendo Switch V2 met opbergcase en 3 populaire games",
                Snippet = "Laadt niet meer op, scherm netjes",
                CategoryId = 2943,
                Price = 30,
                PriceType = "MIN_BID",
                CanShip = true
            },
            new DecisionSnapshot
            {
                TimestampUtc = new DateTime(2026, 12, 21, 13, 11, 0, DateTimeKind.Utc),
                Id = "m2479360048",
                Title = "3x SSD m.2 256GB, 512GB en 1TB",
                Snippet = "Alles in 1 koop 65 euro",
                CategoryId = 333,
                Price = 65,
                PriceType = "MIN_BID",
                CanShip = true
            },
            new DecisionSnapshot
            {
                TimestampUtc = new DateTime(2026, 12, 19, 12, 3, 0, DateTimeKind.Utc),
                Id = "m2478594992",
                Title = "MSI B450 TOMAHAWK MAX Moederbord",
                Snippet = "Werkend uit PC gehaald",
                CategoryId = 335,
                Price = 20,
                PriceType = "MIN_BID",
                CanShip = true
            },
            a520Combo,
            msi2060,
            laptopBundleWrongCat
        };

        ReplayOptions rOpts = new ReplayOptions { Catalog = catalog };
        ReplayReport run1 = OfflineReplayEngine.Compare(replaySet, baselineRules, expandedRules, rOpts);
        ReplayReport run2 = OfflineReplayEngine.Compare(replaySet, baselineRules, expandedRules, rOpts);

        bool preserved3 = run1.NewById["m2479445050"].Alerted &&
                          run1.NewById["m2479360048"].Alerted &&
                          run1.NewById["m2478594992"].Alerted &&
                          run1.Lost.Count == 0;
        HashSet<string> gainedIds = run1.Gained.Select(g => g.ListingId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool gained3 = gainedIds.Contains("m2479070068") &&
                       gainedIds.Contains("m2479397561") &&
                       gainedIds.Contains("m2478549420");
        bool deterministic = run1.FormatSummary() == run2.FormatSummary() &&
                             run1.OldAlertCount == run2.OldAlertCount &&
                             run1.NewAlertCount == run2.NewAlertCount;
        // Verify sanitization strips emails/phones
        DecisionSnapshot sanitized = DecisionSnapshot.FromListing(
            new Listing { Id = "m1", Title = "Test", Description = "Mail test@example.com of bel 06-12345678", SellerName = "SecretUser" },
            "feed", "v1");
        check("#29 Offline replay preserves Switch/3xNVMe/B450, gains €50 combo/RTX 2060/€25 bundle, runs deterministically & sanitizes personal data",
            preserved3 && gained3 && deterministic &&
            !sanitized.Snippet.Contains("test@example.com") && !sanitized.Snippet.Contains("06-12345678"),
            $"preserved={preserved3} gained=[{string.Join(",", gainedIds)}] lost={run1.Lost.Count} det={deterministic}");
    }

    private sealed class StubTelegramHttpHandler : HttpMessageHandler
    {
        public List<string> SentPayloads { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content != null)
            {
                SentPayloads.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true,"result":{"message_id":42}}""", Encoding.UTF8, "application/json")
            };
        }
    }

    private static async Task RunFixes38To41Async(string dir, string repoRoot, Action<string, bool, string> rawCheck)
    {
        void check(string name, bool ok, string detail = "") => rawCheck(name, ok, detail);
        Console.WriteLine("\n=== Fixes #38-#41, Small (a)-(c) & Optional #hi Under-Floor Safeguard ===");

        // #38: Empty-box check must not skip normal ads via description or "doos zonder <accessory>"
        string keep1 = Filters.FindEmptyBoxPhrase("PlayStation 5 disc", "Compleet in originele doos zonder controller", recordHit: false);
        string keep2 = Filters.FindEmptyBoxPhrase("PlayStation 5 disc", "De lege doos zit er ook bij", recordHit: false);
        string keep3 = Filters.FindEmptyBoxPhrase("PlayStation 5 disc", "Alleen doos ontbreekt", recordHit: false);
        string keep4 = Filters.FindEmptyBoxPhrase("PlayStation 5 disc", "Alleen de doos heb ik niet meer", recordHit: false);
        string keep5 = Filters.FindEmptyBoxPhrase("RTX 3080 in doos zonder kabels", "", recordHit: false);
        string skipTitle = Filters.FindEmptyBoxPhrase("Lege doos PS5", "", recordHit: false);
        string skipTitleWithAcc = Filters.FindEmptyBoxPhrase("Lege doos PS5 zonder controller", "", recordHit: false);
        string skipDesc = Filters.FindEmptyBoxPhrase("PlayStation 5", "Let op: je koopt alleen de doos", recordHit: false);
        string skipDesc2 = Filters.FindEmptyBoxPhrase("RTX 4070", "Alleen de doos te koop, zonder kaart", recordHit: false);
        check("#38 Empty-box keeps all 5 normal ads (doos zonder controller/kabels, lege doos zit er bij, alleen doos ontbreekt) & still skips real empty boxes",
            keep1 == "" && keep2 == "" && keep3 == "" && keep4 == "" && keep5 == "" &&
            skipTitle != "" && skipTitleWithAcc != "" && skipDesc != "" && skipDesc2 != "",
            $"keep=[{keep1}|{keep2}|{keep3}|{keep4}|{keep5}] skip=[{skipTitle}|{skipTitleWithAcc}|{skipDesc}|{skipDesc2}]");

        // #39: Accessory-only low-priority check keeps real products when query precedes "geschikt voor"/"voor"
        string accKeep1 = Filters.FindAccessoryOnlyLowPriorityPhrase("Gaming PC geschikt voor Fortnite", "gaming pc", recordHit: false);
        string accKeep2 = Filters.FindAccessoryOnlyLowPriorityPhrase("Dell Optiplex geschikt voor thuiswerk", "optiplex", recordHit: false);
        string accKeep3 = Filters.FindAccessoryOnlyLowPriorityPhrase("ThinkPad T14 geschikt voor school", "thinkpad", recordHit: false);
        string accKeep4 = Filters.FindAccessoryOnlyLowPriorityPhrase("Samsung SSD 1TB geschikt voor PS5", "ssd 1tb", recordHit: false);
        string accKeep5 = Filters.FindAccessoryOnlyLowPriorityPhrase("Set 2x16GB DDR4 3200 ram voor desktop", "ddr4 32gb", recordHit: false);
        string accHit1 = Filters.FindAccessoryOnlyLowPriorityPhrase("Korte blaasbuis geschikt voor Milwaukee M18", "milwaukee", recordHit: false);
        string accHitPs5 = Filters.FindAccessoryOnlyLowPriorityPhrase("Samsung SSD 1TB geschikt voor PS5", "ps5", recordHit: false);
        check("#39 Accessory low-priority returns empty for all 5 real products and flags accessory when query follows 'geschikt voor'",
            accKeep1 == "" && accKeep2 == "" && accKeep3 == "" && accKeep4 == "" && accKeep5 == "" &&
            accHit1 == "geschikt voor" && accHitPs5 == "geschikt voor",
            $"keep=[{accKeep1}|{accKeep2}|{accKeep3}|{accKeep4}|{accKeep5}] hit=[{accHit1}|{accHitPs5}]");

        // #43: Bare "voor" before the searched product must NOT mute real devices — only when an accessory word comes first
        string keep43a = Filters.FindAccessoryOnlyLowPriorityPhrase("Nette laptop voor school Lenovo Thinkpad T14", "thinkpad", recordHit: false);
        string keep43b = Filters.FindAccessoryOnlyLowPriorityPhrase("Krachtige pc voor gaming met RTX 3070", "rtx 3070", recordHit: false);
        string keep43c = Filters.FindAccessoryOnlyLowPriorityPhrase("Mooie laptop met oplader voor school Lenovo Thinkpad T14", "thinkpad", recordHit: false);
        string keep43d = Filters.FindAccessoryOnlyLowPriorityPhrase("Nette laptop geschikt voor school Lenovo Thinkpad T14", "thinkpad", recordHit: false);
        string keep43e = Filters.FindAccessoryOnlyLowPriorityPhrase("Te koop voor 150 euro Nintendo Switch OLED", "switch", recordHit: false);
        string hit43a = Filters.FindAccessoryOnlyLowPriorityPhrase("Oplader voor Macbook", "macbook", recordHit: false);
        string hit43b = Filters.FindAccessoryOnlyLowPriorityPhrase("Hoesje voor Nintendo Switch", "switch", recordHit: false);
        string hit43c = Filters.FindAccessoryOnlyLowPriorityPhrase("HDMI kabel voor PS5", "ps5", recordHit: false);
        string hit43d = Filters.FindAccessoryOnlyLowPriorityPhrase("Laptop tas voor ThinkPad T14", "thinkpad", recordHit: false);
        string hit43e = Filters.FindAccessoryOnlyLowPriorityPhrase("Korte blaasbuis voor Milwaukee M18", "milwaukee", recordHit: false);
        check("#43 Bare 'voor' before product keeps real devices unmuted (ThinkPad/RTX 3070/Switch) and only mutes when an accessory word leads (Oplader/Hoesje/Kabel/Tas/Blaasbuis)",
            keep43a == "" && keep43b == "" && keep43c == "" && keep43d == "" && keep43e == "" &&
            hit43a == "voor" && hit43b == "voor" && hit43c == "voor" && hit43d == "voor" && hit43e == "voor",
            $"keep=[{keep43a}|{keep43b}|{keep43c}|{keep43d}|{keep43e}] hit=[{hit43a}|{hit43b}|{hit43c}|{hit43d}|{hit43e}]");

        // #40: FlipTracker + InventoryLedger FlipId sync, legacy import, /cash, MatchedSearchKey, button & dashboard paths
        string syncDir = Path.Combine(dir, "fix40_sync");
        if (Directory.Exists(syncDir)) Directory.Delete(syncDir, recursive: true);
        Directory.CreateDirectory(syncDir);

        // Seed 1 pre-existing old flip in flips.json (with NO inventory.json yet)
        FlipTracker legacyTracker = new FlipTracker(syncDir);
        FlipItem oldFlip = legacyTracker.AddPurchase("Old GTX 1070", 80); // Flip #1

        using StubTelegramHttpHandler tgStub = new StubTelegramHttpHandler();
        using HttpClient tgHttp = new HttpClient(tgStub);
        using HttpClient mpHttp = new HttpClient(tgStub);
        UserSession sess = new UserSession("990040", true, "Owner40", syncDir, "tok", "1234AB", 25, true, tgHttp, mpHttp);
        sess.LoadData(); // Imports legacy flip #1 once into inventory.json with FlipId=1

        UserManager mgr = new UserManager(sess, "tok", tgHttp, mpHttp, (s, m) =>
        {
            s.Commands = new CommandHandler(
                s, m, new Dictionary<int, string>(),
                _ => "ok",
                (_, _) => Task.FromResult<Listing?>(null),
                (_, _) => Task.FromResult("ok"),
                (_, q) => Task.FromResult(PriceLookup.Compute(q, Array.Empty<double>(), Array.Empty<double>())),
                () => { });
        });
        CommandHandler cmd = sess.Commands!;

        // Buy IdeaPad (#2, €100) and Switch (#3, €30), then sell #2 for €240 -> IdeaPad sold (+€140), Switch untouched!
        await cmd.HandleMessage("/bought IdeaPad 5;100", null);
        await cmd.HandleMessage("/bought Nintendo Switch;30", null);
        await cmd.HandleMessage("/sold #2;240", null);

        FlipItem? flipIdeaPad = sess.FlipTracker.GetById(2);
        FlipItem? flipSwitch = sess.FlipTracker.GetById(3);
        InventoryItem? invOld = sess.Inventory.GetByFlipId(1);
        InventoryItem? invIdeaPad = sess.Inventory.GetByFlipId(2);
        InventoryItem? invSwitch = sess.Inventory.GetByFlipId(3);
        var snapBeforeCash = sess.Inventory.GetFinancialSnapshot();
        string htmlNoCash = sess.Inventory.BuildInventorySummaryHtml();

        // /cash 500 enables cash tracking; /cash off disables it
        await cmd.HandleMessage("/cash 500", null);
        var snapCash500 = sess.Inventory.GetFinancialSnapshot();
        string htmlWithCash = sess.Inventory.BuildInventorySummaryHtml();
        await cmd.HandleMessage("/cash off", null);
        var snapCashOff = sess.Inventory.GetFinancialSnapshot();
        await cmd.HandleMessage("/cash 500", null);

        check("#40 Legacy flip import + /sold #2;240 updates IdeaPad (+€140) in both FlipTracker & InventoryLedger without touching Switch, and hides cash until /cash set",
            oldFlip.Id == 1 && invOld != null && invOld.Name == "Old GTX 1070" &&
            flipIdeaPad is { SellPrice: 240, Profit: 140 } &&
            invIdeaPad is { Status: InventoryStatus.Sold, RealisedSalePrice: 240, RealisedProfit: 140 } &&
            flipSwitch is { SellPrice: null } &&
            invSwitch is { Status: InventoryStatus.InStock, RealisedSalePrice: null } &&
            !snapBeforeCash.CashConfigured && htmlNoCash.Contains("not set", StringComparison.OrdinalIgnoreCase) && !htmlNoCash.Contains("-€", StringComparison.Ordinal) &&
            snapCash500.CashConfigured && Math.Abs(snapCash500.CashBalance - 500) < 0.01 &&
            htmlWithCash.Contains("€500", StringComparison.OrdinalIgnoreCase) &&
            !snapCashOff.CashConfigured,
            $"ideaPadFlip={flipIdeaPad?.Profit} ideaPadInv={invIdeaPad?.RealisedProfit} switchInv={invSwitch?.Status} cashBefore={snapBeforeCash.CashConfigured} cash500={snapCash500.CashBalance} cashOff={snapCashOff.CashConfigured}");

        // Inline button wizard flow (Searches.cs) + Undo (Menus.cs): add #4, parts, sold
        await cmd.HandleCallback("cb1", 101, "flip:new");
        await cmd.HandleMessage("ThinkPad T14", null);
        await cmd.HandleMessage("120", null);
        await cmd.HandleCallback("cb2", 102, "flip:parts:4");
        await cmd.HandleMessage("20", null);
        await cmd.HandleCallback("cb3", 103, "flip:sold:4");
        await cmd.HandleMessage("220", null);
        FlipItem? btnFlip = sess.FlipTracker.GetById(4);
        InventoryItem? btnInv = sess.Inventory.GetByFlipId(4);

        // Reply shortcut in Onboarding.cs passes MatchedSearchKey (not bare MatchedSearch)
        Listing sentCombo = new Listing
        {
            Id = "m4040404",
            Title = "B450 + Ryzen 5 5600",
            Link = "/v/m4040404",
            Price = 90,
            MatchedSearch = "5600",
            MatchedSearchKey = "5600|322/335",
            CategoryId = 335,
            Source = "Marktplaats"
        };
        sess.RememberSentMessage(sentCombo, 777);
        await cmd.HandleMessage("bought 90", replyToMessageId: 777);
        InventoryItem? replyInv = sess.Inventory.GetByFlipId(5);

        // WebDashboard HTTP API flow: POST /api/flips, parts, sold, DELETE
        Environment.SetEnvironmentVariable("WEB_PORT", "15059");
        Environment.SetEnvironmentVariable("WEB_PASSWORD", "");
        using WebDashboard web40 = new WebDashboard(
            sess, new RepairHints(syncDir), new RequestLimiter(), DateTime.Now,
            (_, _) => Task.FromResult("ok"),
            (_, q) => Task.FromResult(PriceLookup.Compute(q, Array.Empty<double>(), Array.Empty<double>())));
        web40.Start();
        using HttpClient webClient = new HttpClient { BaseAddress = new Uri("http://localhost:15059") };
        var rAdd = await webClient.PostAsync("/api/flips", new StringContent("""{"name":"RTX 3060","buyPrice":110}""", Encoding.UTF8, "application/json"));
        var rParts = await webClient.PostAsync("/api/flips/6/parts", new StringContent("""{"cost":10}""", Encoding.UTF8, "application/json"));
        var rSold = await webClient.PostAsync("/api/flips/6/sold", new StringContent("""{"sellPrice":190}""", Encoding.UTF8, "application/json"));
        FlipItem? dashFlip = sess.FlipTracker.GetById(6);
        InventoryItem? dashInv = sess.Inventory.GetByFlipId(6);
        var rDel = await webClient.DeleteAsync("/api/flips/6");
        FlipItem? dashFlipAfterDel = sess.FlipTracker.GetById(6);
        InventoryItem? dashInvAfterDel = sess.Inventory.GetByFlipId(6);

        check("#40 Button wizard, WebDashboard API & reply shortcut (MatchedSearchKey) stay 100% synced between FlipTracker and InventoryLedger",
            btnFlip is { BuyPrice: 120, PartsCost: 20, SellPrice: 220, Profit: 80 } &&
            btnInv is { PurchasePrice: 120, PartsCost: 20, RealisedSalePrice: 220, RealisedProfit: 80 } &&
            sess.TryGetRecentByMessageId(777, out SentListingRef? recRef) && recRef?.MatchedSearchKey == "5600|322/335" &&
            replyInv != null && replyInv.RuleKey == "5600|322/335" &&
            rAdd.IsSuccessStatusCode && rParts.IsSuccessStatusCode && rSold.IsSuccessStatusCode && rDel.IsSuccessStatusCode &&
            dashFlip is { BuyPrice: 110, PartsCost: 10, SellPrice: 190, Profit: 70 } &&
            dashInv is { PurchasePrice: 110, PartsCost: 10, RealisedSalePrice: 190, RealisedProfit: 70 } &&
            dashFlipAfterDel == null && dashInvAfterDel == null,
            $"btn={btnInv?.RealisedProfit} replyKey={replyInv?.RuleKey} dash={dashInv?.RealisedProfit} del={dashInvAfterDel == null}");

        // #41: 5600;150;322/335 combo rule uses BundleValuator sum (board + CPU + RAM) as normal price
        ProductCatalog catalog = new ProductCatalog(dir);
        List<SearchRule> additions = SearchList.ParseRulesFromText(string.Join("\n", SearchList.BudgetPcGapAdditions), out _);
        SearchRule combo5600Rule = additions.First(r => r.Key.Equals("5600|322/335", StringComparison.OrdinalIgnoreCase));

        var tomahawkCombo = new DecisionSnapshot
        {
            Id = "m4100001",
            Title = "B450 Tomahawk + Ryzen 5 5600 + koeler",
            CategoryId = 335,
            Price = 100,
            PriceType = "FIXED",
            CanShip = true
        };
        var b550Combo = new DecisionSnapshot
        {
            Id = "m4100002",
            Title = "MSI B550 Ryzen 5600X bundel",
            CategoryId = 335,
            Price = 100,
            PriceType = "FIXED",
            CanShip = true
        };
        var compatBoard = new DecisionSnapshot
        {
            Id = "m4100003",
            Title = "A520M-E geschikt voor Ryzen 5600",
            CategoryId = 335,
            Price = 40,
            PriceType = "FIXED",
            CanShip = true
        };
        CatalogPriceResolution? tomahawkRes = catalog.ResolveForListing(tomahawkCombo.ToListing(), combo5600Rule, null, null);
        CatalogPriceResolution? b550Res = catalog.ResolveForListing(b550Combo.ToListing(), combo5600Rule, null, null);
        ReplayRuleDecision decTomahawk = OfflineReplayEngine.EvaluateSingleSnapshot(tomahawkCombo, new[] { combo5600Rule }, new ReplayOptions { Catalog = catalog });
        ReplayRuleDecision decB550 = OfflineReplayEngine.EvaluateSingleSnapshot(b550Combo, new[] { combo5600Rule }, new ReplayOptions { Catalog = catalog });
        ReplayRuleDecision decCompat = OfflineReplayEngine.EvaluateSingleSnapshot(compatBoard, new[] { combo5600Rule }, new ReplayOptions { Catalog = catalog });
        BundleValuationResult compatBundle = BundleValuator.EvaluateListing(compatBoard.ToListing(), catalog);

        check("#41 5600|322/335 combos use bundle normal price (€135 / €170) & alert at €100; 'geschikt voor Ryzen 5600' gets no CPU value",
            decTomahawk.Alerted && tomahawkRes != null && tomahawkRes.Source == "bundle components" && Math.Abs(tomahawkRes.NormalPrice - 135) < 0.01 &&
            decB550.Alerted && b550Res != null && b550Res.Source == "bundle components" && Math.Abs(b550Res.NormalPrice - 170) < 0.01 &&
            !decCompat.Alerted && !compatBundle.Components.Any(c => c.Slot == "cpu"),
            $"tomahawk={decTomahawk.Alerted}(norm={tomahawkRes?.NormalPrice},rej={decTomahawk.FirstRejectionReason}) b550={decB550.Alerted}(norm={b550Res?.NormalPrice}) compat={decCompat.Alerted}");

        // Small (a): WeeklyTuneUp passes ruleFirstTrackedUtc so older rules with 0 sends actually appear
        string weekDir = Path.Combine(dir, "fix_small_a");
        if (Directory.Exists(weekDir)) Directory.Delete(weekDir, recursive: true);
        Directory.CreateDirectory(weekDir);
        File.WriteAllText(Path.Combine(weekDir, "searches.txt"), "oldgpu;150;322/353;;\n");
        string oldStatsJson = JsonSerializer.Serialize(new List<SearchStatEntry>
        {
            new SearchStatEntry
            {
                Query = "oldgpu|322/353",
                Checks = 50,
                FoundNew = 0,
                Sent = 0,
                FirstTrackedAt = DateTime.Now.AddDays(-21)
            }
        });
        File.WriteAllText(Path.Combine(weekDir, "stats.json"), oldStatsJson);
        UserSession weekSess = new UserSession("990041", true, "WeekOwner", weekDir, "tok", "1234AB", 25, true, tgHttp, mpHttp);
        weekSess.LoadData();
        Dictionary<string, DateTime> trackedMap = weekSess.Stats.GetRuleFirstTrackedUtcMap();
        var (weeklyHtml, _) = await weekSess.TuneUp.BuildSundayTuneUpAsync(weekSess, markWeekSent: false, includeAiAliases: false);
        check("Small (a) WeeklyTuneUp passes ruleFirstTrackedUtc so older 0-send rules appear (and unconfigured cash stays hidden)",
            trackedMap.ContainsKey("oldgpu|322/353") &&
            weeklyHtml.Contains("1 older rules with 0 sends", StringComparison.OrdinalIgnoreCase) &&
            !weeklyHtml.Contains("Cash:", StringComparison.OrdinalIgnoreCase),
            $"mapCount={trackedMap.Count} hasLine={weeklyHtml.Contains("1 older rules with 0 sends", StringComparison.OrdinalIgnoreCase)}");

        // Small (b): Same seller + same title with different description specs (16GB/512GB vs 32GB/1TB) is NOT a repost
        string repDir = Path.Combine(dir, "fix_small_b");
        if (Directory.Exists(repDir)) Directory.Delete(repDir, recursive: true);
        Directory.CreateDirectory(repDir);
        ListingHistory specHist = new ListingHistory(repDir);
        Listing lat16 = new Listing
        {
            Id = "m6100001",
            Title = "Dell Latitude 5420",
            Description = "Nette zakelijke laptop, Intel Core i5, 16GB/512GB SSD",
            SellerName = "LaptopShopNL",
            Price = 250,
            CategoryId = 339,
            PhotoHash = "1122334455667788"
        };
        specHist.Remember(lat16, "latitude|322/339", uncapped: true);
        specHist.SetPhotoHash(lat16.Id, lat16.PhotoHash);
        specHist.Save();

        ListingHistory specHistReloaded = new ListingHistory(repDir);
        specHistReloaded.Load();
        Listing lat32 = new Listing
        {
            Id = "m6100002",
            Title = "Dell Latitude 5420",
            Description = "Nette zakelijke laptop, Intel Core i5, 32GB/1TB SSD",
            SellerName = "LaptopShopNL",
            Price = 250,
            CategoryId = 339,
            PhotoHash = "1122334455667788"
        };
        Listing lat16Again = new Listing
        {
            Id = "m6100003",
            Title = "Dell Latitude 5420",
            Description = "Nette zakelijke laptop, Intel Core i5, 16GB/512GB SSD",
            SellerName = "LaptopShopNL",
            Price = 250,
            CategoryId = 339,
            PhotoHash = "1122334455667788"
        };
        var assessDiffSpecs = specHistReloaded.AssessLikelyRepost(lat32);
        var assessSameSpecs = specHistReloaded.AssessLikelyRepost(lat16Again);
        check("Small (b) Same seller+title with different description specs (16GB/512GB vs 32GB/1TB) persists in history.txt & is NOT a silent repost",
            assessDiffSpecs.Kind == ListingHistory.RepostKind.None && !assessDiffSpecs.ShouldTagSilently &&
            assessSameSpecs.Kind == ListingHistory.RepostKind.LikelyRepostSameSeller && assessSameSpecs.ShouldTagSilently,
            $"diff={assessDiffSpecs.Kind} same={assessSameSpecs.Kind}");

        // Small (c): New CPU rules drop "cooler" skip word while keeping "koeler"
        SearchRule r3600 = additions.First(r => r.Key.Equals("ryzen 3600|322/343", StringComparison.OrdinalIgnoreCase));
        SearchRule r10400 = additions.First(r => r.Key.Equals("10400|322/343", StringComparison.OrdinalIgnoreCase));
        SearchRule r11400 = additions.First(r => r.Key.Equals("11400|322/343", StringComparison.OrdinalIgnoreCase));
        string deployAddText = File.ReadAllText(Path.Combine(repoRoot, "deploy", "budget-pc-additions.txt"));
        List<SearchRule> deployAddRules = SearchList.ParseRulesFromText(deployAddText, out _);
        bool cpuRulesClean = new[] { r3600, r10400, r11400 }
            .Concat(deployAddRules.Where(r => r.SubCategory == 343))
            .All(r => !r.SkipWords.Contains("cooler", StringComparer.OrdinalIgnoreCase) &&
                      r.SkipWords.Contains("koeler", StringComparer.OrdinalIgnoreCase));
        var cpuWithStockCooler = new DecisionSnapshot
        {
            Id = "m6200001",
            Title = "Ryzen 5 3600 incl. stock cooler",
            CategoryId = 343,
            Price = 35,
            PriceType = "FIXED",
            CanShip = true
        };
        var looseKoeler = new DecisionSnapshot
        {
            Id = "m6200002",
            Title = "Ryzen 5 3600 koeler",
            CategoryId = 343,
            Price = 20,
            PriceType = "FIXED",
            CanShip = true
        };
        ReplayRuleDecision decStockCooler = OfflineReplayEngine.EvaluateSingleSnapshot(cpuWithStockCooler, new[] { r3600 }, new ReplayOptions { Catalog = catalog });
        ReplayRuleDecision decLooseKoeler = OfflineReplayEngine.EvaluateSingleSnapshot(looseKoeler, new[] { r3600 }, new ReplayOptions { Catalog = catalog });
        check("Small (c) CPU rules drop 'cooler' (keep 'koeler') so 'Ryzen 5 3600 incl. stock cooler' alerts while loose koeler stays skipped",
            cpuRulesClean && decStockCooler.Alerted && !decLooseKoeler.Alerted,
            $"clean={cpuRulesClean} stockCooler={decStockCooler.Alerted}({decStockCooler.FirstRejectionReason}) looseKoeler={decLooseKoeler.Alerted}");

        // Optional: Orphan #hi bucket without healthy low sibling drops floor to 0 and enables focused under-floor pass
        var orphanHi = new FirehoseBucket("322/339#hi", "322", 339, IsHotSubCategory: true, MaxRulePriceEuros: 650, MinRulePriceEuros: 200);
        var onlyHiHealthy = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "322/339#hi" };
        var bothHealthy = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "322/339", "322/339#hi" };
        var lowIsBlind = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "322/339" };
        check("Optional orphan #hi bucket drops min floor to 0 and triggers under-floor pass only when no low bucket exists (and low isn't blind)",
            SearchScheduler.GetEffectiveBucketMinPriceEuros(orphanHi, onlyHiHealthy) == 0 &&
            SearchScheduler.ShouldPollUnderFloorPass(orphanHi, onlyHiHealthy, blindFeedKeys: null) &&
            SearchScheduler.GetEffectiveBucketMinPriceEuros(orphanHi, bothHealthy) == 200 &&
            !SearchScheduler.ShouldPollUnderFloorPass(orphanHi, bothHealthy, blindFeedKeys: null) &&
            SearchScheduler.GetEffectiveBucketMinPriceEuros(orphanHi, onlyHiHealthy) == 0 &&
            !SearchScheduler.ShouldPollUnderFloorPass(orphanHi, onlyHiHealthy, blindFeedKeys: lowIsBlind));
    }
}
