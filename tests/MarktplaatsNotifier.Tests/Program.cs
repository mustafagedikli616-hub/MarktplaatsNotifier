using System.Net;
using System.Text;
using System.Text.Json;
using MarktplaatsNotifier;

int passed = 0;
int failed = 0;

void Check(string name, bool condition, string detail = "")
{
    if (condition)
    {
        passed++;
        Console.WriteLine($"  [PASS] {name}");
    }
    else
    {
        failed++;
        Console.WriteLine($"  [FAIL] {name}" + (detail != "" ? $" -> {detail}" : ""));
    }
}

string repoRoot = FindRepoRoot();
string simDir = Path.Combine(Path.GetTempPath(), "mp_tests_" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(simDir);

try
{
    Console.WriteLine("=== 1. SearchList & Real searches.txt ===");
    string realSearchesPath = Path.Combine(repoRoot, "searches.txt");
    if (File.Exists(realSearchesPath))
    {
        File.Copy(realSearchesPath, Path.Combine(simDir, "searches.txt"));
    }
    SearchList sl = new SearchList(simDir);
    Check("Loads searches.txt cleanly", sl.Load() == "");
    Check("Add full 5-field line preserves skipWords + urgent + subcategory",
        sl.Add("test item;99;356/2954;barst,water;urgent").StartsWith("✅") &&
        sl.TryGetRule("test item", out var r) &&
        r!.Key == "test item|356/2954" &&
        r.SubCategory == 2954 && r.Urgent && !r.Defect && r.SkipWords.Length == 2);
    Check("Add urgent,defect,vinted,2dehands,ebay,lock line round-trips all flags on disk",
        sl.Add("defect gpu;120;322;water;urgent,defect,vinted,2dehands,ebay,lock").StartsWith("✅") &&
        sl.TryGetRule("defect gpu", out var dr) && dr!.Urgent && dr.Defect && dr.Vinted && dr.Tweedehands && dr.Ebay && dr.Locked &&
        File.ReadAllText(Path.Combine(simDir, "searches.txt")).Contains("defect gpu;120;322;water;urgent,defect,vinted,2dehands,ebay,lock"));
    Check("Add bieden,min=25,maxkm=15,intent=... (with comma) round-trip on disk",
        sl.Add("makita boor;90;504;;bieden,min=25,maxkm=15,intent=the drill itself, not batteries").StartsWith("✅") &&
        sl.TryGetRule("makita boor", out var mr) && mr!.Bieden && mr.MinPrice == 25 && mr.MaxKm == 15 && mr.Intent == "the drill itself, not batteries" &&
        File.ReadAllText(Path.Combine(simDir, "searches.txt")).Contains("bieden,min=25,maxkm=15,intent=the drill itself, not batteries"));
    Check("Add car flags maxmileage,minyear,fuel,gearbox,apk,nap round-trips cleanly",
        sl.Add("volkswagen golf;5000;91;;apk,nap,maxmileage=180000,minyear=2013,fuel=benzine,gearbox=automaat").StartsWith("✅") &&
        sl.TryGetRule("volkswagen golf", out var carRule) && carRule!.IsCarRule &&
        carRule.RequireApk && carRule.RequireNap &&
        carRule.MaxMileage == 180000 && carRule.MinYear == 2013 && carRule.Fuel == "benzine" && carRule.Gearbox == "automaat" &&
        File.ReadAllText(Path.Combine(simDir, "searches.txt")).Contains("apk,nap,maxmileage=180000,minyear=2013,fuel=benzine,gearbox=automaat"));
    sl.Remove("volkswagen golf", out _);
    Check("Rejects unknown 5th-column flag", sl.Add("badflag;50;322;;banana").StartsWith("❌"));
    Check("Rejects /2954 without main category", sl.Add("bad;50;/2954").StartsWith("❌"));
    Check("Rejects zero or negative category", sl.Add("badcat;50;0").StartsWith("❌") && sl.Add("badcat2;50;-5").StartsWith("❌"));
    Check("Rejects empty or semicolon query in AddRule (guards stale Telegram buttons)",
        sl.AddRule(new SearchRule { Query = "", MaxPrice = 50 }).StartsWith("❌") &&
        sl.AddRule(new SearchRule { Query = "a;b", MaxPrice = 50 }).StartsWith("❌"));
    Check("AddRule normalizes '356/2954' category string",
        sl.AddRule(new SearchRule { Query = "norm cat test", MaxPrice = 80, Category = "356/2954" }).StartsWith("✅") &&
        sl.TryGetRule("norm cat test", out var normRule) && normRule!.Category == "356" && normRule.SubCategory == 2954);
    sl.Remove("norm cat test", out _);
    Check("ValidateContent catches invalid searches.txt without modifying disk",
        SearchList.ValidateContent("valid item;50;322\n") == "" &&
        SearchList.ValidateContent("broken line without price\n") != "");
    Check("Rejects negative price", sl.Add("neg;-10;322").StartsWith("❌"));
    Check("Case-insensitive duplicate check (same query + same category)", sl.Add("TEST ITEM;50;356/2954").StartsWith("⚠️"));
    Check("Composite key allows same query in two different categories & disambiguates Remove",
        sl.Add("TEST ITEM;50;322").StartsWith("✅") &&
        sl.Remove("TEST ITEM", out _).StartsWith("⚠️") &&
        sl.Remove("test item|322", out string remCatKey).StartsWith("🗑️") && remCatKey.Equals("test item|322", StringComparison.OrdinalIgnoreCase));
    Check("Case-insensitive Remove", sl.Remove("TEST ITEM", out string remKey).StartsWith("🗑️") && remKey == "test item|356/2954");

    // Duplicate lines in searches.txt should warn & skip instead of failing startup
    string dupDir = Path.Combine(simDir, "dup_test");
    Directory.CreateDirectory(dupDir);
    File.WriteAllText(Path.Combine(dupDir, "searches.txt"), "ddr5 32gb;65;322\nDDR5 32GB;90;322\nrtx 4070;300;322\n");
    SearchList dupList = new SearchList(dupDir);
    Check("Duplicate line in searches.txt warns & skips without crashing Load()",
        dupList.Load() == "" && dupList.Rules.Count == 2 && dupList.Rules["ddr5 32gb|322"].MaxPrice == 65);

    Console.WriteLine("\n=== 2. Filters (Negation, MatchesSearch, Description Price) ===");
    string[] monSkip = { "barst", "gebarsten", "strepen", "waterschade" };
    Check("Catches barst after 'geen beeld'", Filters.FindBadFault("Monitor geen beeld met barst in scherm", monSkip) == "barst");
    Check("Catches barst after 'zonder voet'", Filters.FindBadFault("Monitor zonder voet maar barst", monSkip) == "barst");
    Check("Catches barst after 'bijzonder'", Filters.FindBadFault("Bijzonder mooie monitor met barst", monSkip) == "barst");
    Check("Ignores 'geen waterschade'", Filters.FindBadFault("Geen waterschade, werkt prima", monSkip) == "");
    Check("Ignores 'zonder barst'", Filters.FindBadFault("Scherm zonder barst of strepen", monSkip) == "");
    Check("MatchesSearch matches word starts (monitor -> monitoren)",
        Filters.MatchesSearch("defect monitor", new Listing { Title = "Defecte monitoren te koop" }));
    Check("MatchesSearch rejects substring inside word (ram != frame)",
        !Filters.MatchesSearch("ram", new Listing { Title = "Mooi fiets frame" }));
    Check("MatchesSearch matches squashed model numbers (rtx 3070 <-> RTX3070)",
        Filters.MatchesSearch("rtx 3070", new Listing { Title = "MSI RTX3070 Gaming X" }));
    Check("ExtractMentionedPrice reads Vraagprijs €220", Filters.ExtractMentionedPrice("Goede monitor. Vraagprijs €220.") == 220);
    Check("ExtractMentionedPrice ignores nieuwprijs €500", Filters.ExtractMentionedPrice("Nieuwprijs €500, bieden graag") == 0);
    Check("ExtractMentionedPrice parses Dutch thousands separators (1.250 euro / € 1.299,-) & separate-clause vraagprijs",
        Filters.ExtractMentionedPrice("Vraagprijs 1.250 euro") == 1250 &&
        Filters.ExtractMentionedPrice("Mag weg voor € 1.299,-") == 1299 &&
        Filters.ExtractMentionedPrice("Nieuwprijs €1.200, vraagprijs €450") == 450);
    Check("FindFaultWord catches broken condition & fault words, ignores negated",
        Filters.FindFaultWord(new Listing { Condition = "Niet werkend", Title = "Monitor" }) == "niet werkend" &&
        Filters.FindFaultWord(new Listing { Title = "PS5 geeft geen beeld meer" }) == "geen beeld" &&
        Filters.FindFaultWord(new Listing { Title = "Monitor geen defect of barst, werkt top" }) == "");
    Check("FindOldCpu skips 4th-gen Intel / FX on PC searches, allows modern CPUs & non-PC searches",
        Filters.FindOldCpu(new Listing { Title = "Game PC i5-4570 GTX 970" }, "game pc") != "" &&
        Filters.FindOldCpu(new Listing { Title = "Desktop AMD FX-8350" }, "pc defect") != "" &&
        Filters.FindOldCpu(new Listing { Title = "Game PC Ryzen 5 5600 RTX 3060" }, "game pc") == "" &&
        Filters.FindOldCpu(new Listing { Title = "Monitor gebruikt op i5-4570" }, "defect monitor") == "");
    Check("FindScamSigns flags 0yr/0rev unverified shipping & off-platform payment phrases",
        Filters.FindScamSigns(new Listing { Price = 200, SellerYears = 0, SellerReviewCount = 0, SellerVerified = false, CanShip = true }).Contains("0 yr") &&
        Filters.FindScamSigns(new Listing { Price = 100, Description = "Alleen Tikkie vooruit, geen kopersbescherming" }).Contains("tikkie vooruit") &&
        Filters.FindScamSigns(new Listing { Price = 100, SellerYears = 5, SellerReviewCount = 20, SellerVerified = true, CanShip = true }) == "");
    Check("IsSuperDeal requires 8+ typical listings, >=40% under, and >=€15",
        !Filters.IsSuperDeal(new Listing { Price = 4, TypicalPrice = 20, TypicalCount = 15 }) &&
        !Filters.IsSuperDeal(new Listing { Price = 60, TypicalPrice = 40, TypicalCount = 20 }) &&
        !Filters.IsSuperDeal(new Listing { Price = 50, TypicalPrice = 0, TypicalCount = 0 }) &&
        !Filters.IsSuperDeal(new Listing { Price = 50, TypicalPrice = 100, TypicalCount = 5 }) &&
        Filters.IsSuperDeal(new Listing { Price = 100, TypicalPrice = 200, TypicalCount = 10 }));
    Check("MatchesTitle handles aliases, squashed words, and ignores fault words",
        Filters.MatchesTitle("ps5 defect", "PlayStation 5 Disc Edition") &&
        Filters.MatchesTitle("gameboy", "Nintendo Game Boy Advance") &&
        Filters.MatchesTitle("ddr4 16gb", "Corsair DDR4 2 x 8GB") &&
        Filters.MatchesTitle("pc defect", "Desktop Computer i7") &&
        !Filters.MatchesTitle("ps5 defect", "Originele controller kabel") &&
        Filters.MatchesTitle("monitor geen beeld", "Samsung 27 inch monitor"));
    Check("FindAccessoryWord skips standalone accessories but keeps bundles & negations",
        Filters.FindAccessoryWord("Oplader voor iPhone", "iphone") == "oplader" &&
        Filters.FindAccessoryWord("Muurbeugel Sonos", "sonos") == "beugel" &&
        Filters.FindAccessoryWord("Nintendo DS Lite met oplader", "nintendo ds") == "" &&
        Filters.FindAccessoryWord("Xbox + 2 controllers en kabels", "xbox") == "" &&
        Filters.FindAccessoryWord("Switch incl. hoes", "switch") == "" &&
        Filters.FindAccessoryWord("Monitor zonder adapter", "monitor") == "" &&
        Filters.FindAccessoryWord("Dell oplader 65W", "oplader") == "");
    AiGradeResult? aiMismatch = AiGrader.ParseGradeJson("""{"match":false,"type":"accessory","reason":"Just a plastic stand"}""");
    Check("AiGrader parses match/type/reason JSON cleanly",
        aiMismatch != null && !aiMismatch.Match && aiMismatch.ItemType == "accessory");
    AiGradeResult? aiNumeric = AiGrader.ParseGradeJson("""{"match":true,"verdict":"BUY","reason":"Good","resale":150,"max_bid":65}""");
    Check("AiGrader handles numeric resale/max_bid & malformed JSON safely",
        aiNumeric != null && aiNumeric.Resale == "150" && aiNumeric.MaxBid == "65" &&
        AiGrader.ParseGradeJson("{not valid json}") == null);

    Console.WriteLine("\n=== 3. BusinessFilter, RepairHints & PriceLookup ===");
    Check("BVermeer is NOT flagged as BV", BusinessFilter.Score(new Listing { SellerName = "BVermeer", Title = "Monitor", Price = 50 }) == 0);
    Check("Tech BV + cents + link scores >= 2", BusinessFilter.Score(new Listing { SellerName = "Tech BV", Title = "Monitor", Price = 49.95, HasWebsiteLink = true }) >= 2);
    Environment.SetEnvironmentVariable("MARKTPLAATS_DATA_DIR", simDir);
    RepairHints hints = new RepairHints();
    hints.Load();
    Check("RepairHints matches ps5+geen beeld", hints.Find("PS5 geeft geen beeld meer")?.Text.Contains("HDMI") == true);
    Check("RepairHints ignores 'geen stickdrift'", hints.Find("Controller heeft geen stickdrift") == null);

    PriceCheckResult priceCheck = PriceLookup.Compute("rtx 3070", new double[] { 150, 180, 200, 220, 240, 9999 }, new double[] { 190, 210 });
    Check("PriceLookup computes median and buy targets", priceCheck.MedianPrice >= 190 && priceCheck.MedianPrice <= 215 && priceCheck.SuggestedBrokenBuy > 60 && priceCheck.SuggestedWorkingBuy > 100);

    Console.WriteLine("\n=== 4. Tweakers V&A RSS Parsing & ImageHasher ===");
    string sampleRss = """
    <?xml version="1.0" encoding="UTF-8"?>
    <rss version="2.0"><channel><title>Tweakers V&amp;A</title>
      <item>
        <title>MSI GeForce RTX 3070 Ventus 2X - € 135,-</title>
        <link>https://tweakers.net/aanbod/3612345/msi-rtx-3070.html</link>
        <description>&lt;p&gt;Werkt goed, fan maakt wat lawaai.&lt;/p&gt;</description>
        <pubDate>Thu, 26 Nov 2026 18:00:00 +0100</pubDate>
      </item>
      <item>
        <title>Gevraagd: RTX 3070</title>
        <link>https://tweakers.net/aanbod/3612346/gezocht.html</link>
        <description>Gezocht</description>
      </item>
    </channel></rss>
    """;
    List<Listing> twAds = TweakersSource.ParseRss(sampleRss);
    Check("TweakersSource parses RSS and skips Gevraagd", twAds.Count == 1 && twAds[0].Id == "tw3612345" && twAds[0].Price == 135 && twAds[0].Source == "Tweakers");
    string twThousandsRss = """<?xml version="1.0"?><rss version="2.0"><channel><item><title>RTX 5080 - € 1.299,-</title><link>https://tweakers.net/other/abc</link><guid>guid-stable-1</guid><description>Nieuw</description></item></channel></rss>""";
    List<Listing> twTh = TweakersSource.ParseRss(twThousandsRss);
    List<Listing> twTh2 = TweakersSource.ParseRss(twThousandsRss);
    Check("TweakersSource parses € 1.299,- as 1299 (not 1) and produces deterministic fallback IDs",
        twTh.Count == 1 && twTh[0].Price == 1299 && twTh[0].Id == twTh2[0].Id && twTh[0].Id.StartsWith("tw"));

    string sample2dh = """{"listings":[{"itemId":"m2470060087","title":"Gaming Monitor 144Hz","description":"Prima staat","priceInfo":{"priceCents":6500,"priceType":"FIXED"},"location":{"cityName":"Antwerpen"},"vipUrl":"/v/computers/m2470060087","attributes":[{"key":"delivery","value":"Verzenden"}]}]}""";
    List<Listing> beAds = TweedehandsSource.ParseJson(sample2dh);
    Check("TweedehandsSource parses 2dehands.be JSON", beAds.Count == 1 && beAds[0].Id == "2dh-m2470060087" && beAds[0].Price == 65 && beAds[0].Source == "2dehands.be" && beAds[0].CanShip && beAds[0].Link.StartsWith("https://www.2dehands.be/"));
    Check("TweedehandsSource allows GPUs/CPUs/RAM and rejects monitors/PCs",
        TweedehandsSource.IsEligibleRule(new SearchRule { Query = "rtx 4070", MaxPrice = 300 }) &&
        TweedehandsSource.IsEligibleRule(new SearchRule { Query = "5800x3d", MaxPrice = 180 }) &&
        TweedehandsSource.IsEligibleRule(new SearchRule { Query = "ddr5 32gb", MaxPrice = 65 }) &&
        !TweedehandsSource.IsEligibleRule(new SearchRule { Query = "defect monitor", MaxPrice = 100 }) &&
        !TweedehandsSource.IsEligibleRule(new SearchRule { Query = "game pc defect", MaxPrice = 150 }) &&
        TweedehandsSource.StrictMaxPrice(100) == 85);

    string sampleCb = """<script type="application/ld+json">{"@type":"ItemList","itemListElement":[{"productID":895125,"name":"Philips 346E2CUAE/00","image":["https://image.coolblue.nl/500x500/products/1653893"],"offers":{"price":219}}]}</script><a href="https://www.coolblue.nl/product-tweedekans/895125/3100497">Philips 346E2CUAE/00</a><div>Onbeschadigd</div><div>Nieuwprijs 219 ,- 198 ,-</div>""";
    List<Listing> cbAds = CoolblueSource.ParseHtml(sampleCb);
    Check("CoolblueSource parses Tweedekans price, retail discount, and condition", cbAds.Count == 1 && cbAds[0].Id == "cb-3100497" && cbAds[0].Price == 198 && cbAds[0].OldPrice == 219 && cbAds[0].Condition == "Onbeschadigd" && cbAds[0].Source == "Coolblue Tweedekans");
    Check("CoolblueSource rejects normal discounts and allows real price errors",
        !CoolblueSource.IsPriceErrorDeal(new Listing { Price = 198, OldPrice = 219 }, 250) &&
        !CoolblueSource.IsPriceErrorDeal(new Listing { Price = 9, OldPrice = 299 }, 250) &&
        !CoolblueSource.IsPriceErrorDeal(new Listing { Price = 15, OldPrice = 250 }, 250) &&
        CoolblueSource.IsPriceErrorDeal(new Listing { Price = 79, OldPrice = 219 }, 150));
    string sampleCbThousands = """<script type="application/ld+json">{"@type":"ItemList","itemListElement":[{"productID":999,"name":"OLED Monitor 49","offers":{"price":1299}},{"productID":998,"name":"Gaming Monitor 32","offers":{"price":1299}}]}</script><a href="https://www.coolblue.nl/product-tweedekans/999/555">OLED Monitor 49</a><div>Onbeschadigd</div><div>Nieuwprijs 1.299 ,- 999 ,-</div><a href="https://www.coolblue.nl/product-tweedekans/998/556">Gaming Monitor 32</a><div>Onbeschadigd</div><div>Nieuwprijs 1299,- 999,-</div>""";
    List<Listing> cbTh = CoolblueSource.ParseHtml(sampleCbThousands);
    Check("CoolblueSource parses both dotted (1.299,-) and no-dot (1299,-) prices without €9 bug",
        cbTh.Count == 2 &&
        cbTh[0].OldPrice == 1299 && cbTh[0].Price == 999 &&
        cbTh[1].OldPrice == 1299 && cbTh[1].Price == 999);

    string sampleVinted = """<div data-testid="product-item-id-10982054445"><img src="https://images1.vinted.net/t/1.webp" alt="Vendo nintendo switch, Merk: Nintendo, Staat: Heel goed, 100.00 €, 105.70 €" data-testid="product-item-id-10982054445--image--img"/><a href="/items/10982054445-vendo-nintendo-switch?referrer=catalog" data-testid="product-item-id-10982054445--overlay-link"></a></div>""";
    List<Listing> vAds = VintedSource.ParseHtml(sampleVinted);
    Check("VintedSource parses SSR card title, price, condition, and link", vAds.Count == 1 && vAds[0].Id == "vinted-10982054445" && vAds[0].Title == "Vendo nintendo switch" && vAds[0].Price == 100 && vAds[0].Condition == "Heel goed" && vAds[0].Source == "Vinted");
    string vintedThousands = """<div data-testid="product-item-id-20001"><img src="https://images1.vinted.net/t/2.webp" alt="Gaming PC (nieuw 2000 €), Merk: Custom, Staat: Zeer goed, 1.200,00 €, 1.260,70 €" data-testid="product-item-id-20001--image--img"/><a href="/items/20001-gaming-pc" data-testid="product-item-id-20001--overlay-link"></a></div>""";
    List<Listing> vTh = VintedSource.ParseHtml(vintedThousands);
    Check("VintedSource parses 1.200,00 € (not 200) and ignores earlier price in title",
        vTh.Count == 1 && Math.Abs(vTh[0].Price - 1200.0) < 0.01);

    Check("ImageHasher AreSimilar matches close dHash (<= 6 bits)", ImageHasher.AreSimilar("d:000000000000000f", "d:0000000000000000", 6));
    Check("ImageHasher AreSimilar rejects distant dHash", !ImageHasher.AreSimilar("d:ffffffffffffffff", "d:0000000000000000", 6));
    byte[] fakeJpeg1 = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, 0x01, 0x02, 0xFF, 0xDA, 0x00, 0x04, 0x00, 0x00, 0x11, 0x22, 0x33, 0x44, 0xFF, 0xD9 };
    byte[] fakeJpeg2 = new byte[] { 0xFF, 0xD8, 0xFF, 0xE1, 0x00, 0x04, 0x99, 0x88, 0xFF, 0xDA, 0x00, 0x04, 0x00, 0x00, 0x11, 0x22, 0x33, 0x44, 0xFF, 0xD9 };
    Check("ImageHasher strips EXIF metadata on fallback JPEG scan hash", ImageHasher.ComputeHash(fakeJpeg1) == ImageHasher.ComputeHash(fakeJpeg2));
    byte[] badSosJpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x20, 0x00, 0x20, 0x01, 0x01, 0x11, 0x00, 0xFF, 0xDA, 0x00, 0x02, 0xFF, 0xD9 };
    Check("ImageHasher handles malformed 2-byte SOS JPEG without throwing", ImageHasher.ComputeHash(badSosJpeg) != "");

    Console.WriteLine("\n=== 5. Listing.FromJson & ListingHistory (Price drops + Photo Repost + Concurrency) ===");
    string oddJson = """
    {
      "itemId": "m2189999999",
      "title": "RTX 3070 <test> & \"quote\"",
      "description": "Werkt goed",
      "categoryId": 322,
      "priceInfo": { "priceCents": 9999999900, "priceType": "FIXED" },
      "location": { "distanceMeters": 4500, "cityName": null },
      "sellerInformation": { "sellerName": "Jan", "isVerified": true },
      "vipUrl": "/v/computers/m2189999999",
      "attributes": [ { "key": "delivery", "value": "Ophalen of Verzenden" }, { "key": "condition", "value": null } ],
      "imageUrls": [ "//img1_82.jpg", "//img2_82.jpg" ]
    }
    """;
    using (JsonDocument doc = JsonDocument.Parse(oddJson))
    {
        Listing ad = Listing.FromJson(doc.RootElement);
        Check("Handles >int.MaxValue priceCents without overflow", Math.Abs(ad.Price - 99999999.0) < 0.01);
        Check("Handles null cityName & attribute safely", ad.City == "Onbekend" && ad.Condition == "" && ad.PhotoUrls.Count == 2);
    }

    string negDistJson = """{"itemId":"m2189999990","title":"Monitor","location":{"distanceMeters":-500},"attributes":[{"key":"years","value":5}]}""";
    using (JsonDocument doc = JsonDocument.Parse(negDistJson))
    {
        Listing ad = Listing.FromJson(doc.RootElement);
        Check("Listing.FromJson maps negative distanceMeters to -1 and tolerates non-string attributes",
            ad.DistanceKm == -1 && ad.Title == "Monitor");
    }

    string minBidZeroJson = """{"itemId":"m2499999998","title":"DDR5 32GB 6000MHz","priceInfo":{"priceCents":0,"priceType":"MIN_BID"},"location":{"distanceMeters":2000,"cityName":"Utrecht"}}""";
    using (JsonDocument doc = JsonDocument.Parse(minBidZeroJson))
    {
        Listing ad = Listing.FromJson(doc.RootElement);
        Check("MIN_BID with priceCents 0 parses as Price 0 / 'Bieden' (caught after page fetch)",
            ad.PriceType == "MIN_BID" && ad.Price == 0 && ad.PriceText == "Bieden");
    }

    string minBidJson = """{"itemId":"m2499999999","title":"DDR5 32GB 6000MHz","priceInfo":{"priceCents":70000,"priceType":"MIN_BID"},"location":{"distanceMeters":2000,"cityName":"Utrecht"}}""";
    using (JsonDocument doc = JsonDocument.Parse(minBidJson))
    {
        Listing ad = Listing.FromJson(doc.RootElement);
        Check("MIN_BID with priceCents 70000 parses as €700 ('Bieden vanaf €700')",
            ad.PriceType == "MIN_BID" && ad.Price == 700 && ad.PriceText == "Bieden vanaf €700");
    }

    SearchScheduler sched = new SearchScheduler();
    sched.Done("ddr5 32gb", foundNew: false, urgent: true, night: false, quiet: false, coveredByFirehose: true);
    int backupSec = sched.SecondsUntil("ddr5 32gb");
    Check("SearchScheduler spaces firehose-covered searches to ~2h backup (2-4h sweep ±20% jitter)",
        backupSec >= 5700 && backupSec <= 8700);

    ListingHistory hist = new ListingHistory(simDir);
    Listing dropAd = new Listing { Id = "m1001", Title = "Odyssey", SellerName = "Jan", CategoryId = 322, Price = 80 };
    hist.Remember(dropAd, "searchA");
    dropAd.Price = 76; // only 5% drop -> ignored
    Check("Ignores <10% price drop (80 -> 76)", hist.Remember(dropAd, "searchA") == 0);
    dropAd.Price = 55; // >=10% drop -> triggers
    Check("SearchA sees >=10% drop from 80", hist.Remember(dropAd, "searchA") == 80);
    hist.MarkPriceDropChecked("m1001", "searchA");
    Check("SearchA won't re-trigger; SearchB still catches drop", hist.Remember(dropAd, "searchA") == 0 && hist.Remember(dropAd, "searchB") == 80);
    hist.MarkPriceAlerted("m1001");
    Check("SearchC won't duplicate drop", hist.Remember(dropAd, "searchC") == 0);

    // TypicalPrice computed per search + category ID (returns 0 for category 0 or different search, skips accessories)
    for (int i = 0; i < 8; i++)
    {
        hist.Remember(new Listing { Id = $"cat{i}", Title = $"PS5 Console {i}", CategoryId = 2954, Price = 300 + i * 10 }, "ps5");
    }
    hist.Remember(new Listing { Id = "acc1", Title = "PS5 kabel", CategoryId = 2954, Price = 5 }, "ps5");
    Check("TypicalPrice computes per search + category ID and returns 0 for category 0 or other search",
        hist.TypicalPrice("ps5", 2954, out int catCount) >= 330 && catCount == 8 &&
        hist.TypicalPrice("other", 2954, out int otherCount) == 0 && otherCount == 0 &&
        hist.TypicalPrice("ps5", 0, out int zeroCount) == 0 && zeroCount == 0);

    // Photo-hash repost detection with a DIFFERENT title
    hist.SetPhotoHash("m1001", "d:0f0f0f0f0f0f0f0f");
    hist.GetById("m1001")!.FirstSeen = DateTime.Now.AddDays(-3);
    Listing renamedRepost = new Listing { Id = "m2002", Title = "Completely New Title", SellerName = "OtherAccount", CategoryId = 322, PhotoHash = "d:0f0f0f0f0f0f0f0e" };
    HistoryEntry? photoRepost = hist.FindRepost(renamedRepost, out bool byPhoto, out bool photoCrossSeller);
    Check("FindRepost detects reposted photo even when title & seller changed", photoRepost?.Id == "m1001" && byPhoto && photoCrossSeller);

    // Cross-seller normalized title repost detection (new ID + different seller within days)
    hist.Remember(new Listing { Id = "m5001", Title = "Sony PlayStation 5 Disc Edition met 2 controllers!", SellerName = "SellerA", CategoryId = 356, Price = 290 }, "ps5|356");
    hist.GetById("m5001")!.FirstSeen = DateTime.Now.AddHours(-12);
    Listing copiedTitleAd = new Listing { Id = "m5002", Title = "Sony PlayStation 5 Disc Edition met 2 controllers", SellerName = "SellerB", CategoryId = 356, Price = 270 };
    HistoryEntry? titleRepost = hist.FindRepost(copiedTitleAd, out bool titleByPhoto, out bool titleCrossSeller);
    Check("FindRepost detects cross-seller normalized-title repost under new ID",
        titleRepost?.Id == "m5001" && !titleByPhoto && titleCrossSeller);

    // FindStaleListings excludes non-Marktplaats IDs (cb-*, tw*, vinted-*, 2dh-*)
    sl.Add("stale test;100;322");
    Blocklist bl = new Blocklist(simDir);
    hist.Remember(new Listing { Id = "cb-999", Title = "Coolblue stale", CategoryId = 322, Price = 120 }, "stale test");
    hist.Remember(new Listing { Id = "tw999", Title = "Tweakers stale", CategoryId = 322, Price = 120 }, "stale test");
    hist.Remember(new Listing { Id = "m9990001", Title = "Marktplaats stale", CategoryId = 322, Price = 120 }, "stale test");
    hist.GetById("cb-999")!.FirstSeen = DateTime.Now.AddDays(-10);
    hist.GetById("tw999")!.FirstSeen = DateTime.Now.AddDays(-10);
    hist.GetById("m9990001")!.FirstSeen = DateTime.Now.AddDays(-10);
    var staleList = hist.FindStaleListings(sl, bl, 7);
    Check("FindStaleListings returns only Marktplaats IDs (excludes cb-/tw)",
        staleList.Count == 1 && staleList[0].Entry.Id == "m9990001");
    sl.Remove("stale test", out _);

    Console.WriteLine("\n=== 6. URL Parser, Scheduler, Limiter, Telegram Mock & Live WebDashboard + SSE ===");
    Check("MarktplaatsUrlParser extracts search & shared listing URLs and handles malformed % escapes",
        MarktplaatsUrlParser.TryParse("https://www.marktplaats.nl/l/computers-en-software/q/rtx+3070/#PriceCentsTo:14000", out var pUrl, out _) &&
        pUrl!.Query == "rtx 3070" && pUrl.MaxPrice == 140 &&
        MarktplaatsUrlParser.TryParse("https://www.marktplaats.nl/q/rtx+%ZZ/", out var badPctUrl, out _) &&
        badPctUrl!.Query.Contains("rtx") &&
        MarktplaatsUrlParser.TryExtractListingUrl("Monitor https://link.marktplaats.nl/m2189123456", out _, out var lId) && lId == "m2189123456");

    // SafeTruncate must never split UTF-16 surrogate pairs (emojis)
    string emojiText = "1234" + "🔥" + "6789"; // index 4-5 is surrogate pair
    string truncated = Telegram.SafeTruncate(emojiText, 5);
    Check("Telegram.SafeTruncate avoids splitting UTF-16 emoji surrogates",
        !char.IsHighSurrogate(truncated[truncated.Length - 4]) && truncated == "1234...");
    Check("Telegram.ListingButtons omits callback buttons when itemId exceeds 50 bytes",
        !Telegram.ListingButtons("https://example.com", new string('a', 60), false).Contains("callback_data"));

    int tgMessagesSent = 0;
    HttpClient mockClient = new HttpClient(new MockHandler(req =>
    {
        if (req.RequestUri?.AbsolutePath.Contains("sendMessage") == true)
        {
            tgMessagesSent++;
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"result":{"message_id":77}}""", Encoding.UTF8, "application/json")
        });
    }));

    UserSession owner = new UserSession("100", true, "Owner", simDir, "FAKE", "3511AB", 15, true, mockClient, mockClient);
    Check("Owner session loads cleanly", owner.LoadData() == "");

    UserManager um = new UserManager(owner, "FAKE", mockClient, mockClient, (session, manager) =>
    {
        session.Commands = new CommandHandler(
            session,
            manager,
            new Dictionary<int, string>(),
            _ => "status ok",
            (_, _) => Task.FromResult<Listing?>(null),
            (_, r) => Task.FromResult($"Checked {r.Query}"),
            (_, q) => Task.FromResult(PriceLookup.Compute(q, Array.Empty<double>(), Array.Empty<double>())),
            () => { });
    });

    // Test 10: /menu as owner (guards against userManager null regression)
    int beforeMenu = tgMessagesSent;
    await owner.Commands!.HandleMessage("/menu", null);
    Check("Opening /menu as owner succeeds without null userManager", tgMessagesSent > beforeMenu);

    // Stale url:save button with empty pendingRule must not corrupt searches.txt
    int countBeforeStale = owner.SearchList.Count;
    await owner.Commands!.HandleCallback("cb-stale-save", 1, "url:save");
    Check("Stale url:save button with empty pendingRule doesn't add invalid rule",
        owner.SearchList.Count == countBeforeStale);

    // Watermark <= 0 must be ignored so empty initial fetches don't disable quiet baseline
    owner.SetWatermark("empty-search", 0);
    Check("UserSession.SetWatermark ignores 0 to prevent flood on next fetch",
        !owner.HasWatermark("empty-search") && owner.GetWatermark("empty-search") == 0);

    // EventLog init, feedback callback, and back-to-back ExportZip without collision
    EventLog.Init(simDir);
    EventLog.Write("sent", new { id = "m1001", price = 55 });
    await owner.Commands!.HandleCallback("cb-fb", 1, "fb:good:m1001");
    string expZipPath = EventLog.ExportZip(7);
    string expZipPath2 = EventLog.ExportZip(7);
    byte[] expBytes = File.ReadAllBytes(expZipPath);
    File.Delete(expZipPath);
    File.Delete(expZipPath2);
    Check("EventLog writes JSONL, logs feedback callback, and exports collision-free .zip",
        expZipPath != expZipPath2 && expBytes.Length > 50 && expBytes[0] == (byte)'P' && expBytes[1] == (byte)'K' && EventLog.HashUser("100").Length == 10);

    // Test 11a: Telegram 429 retry_after waits and retries cleanly
    int attempts429 = 0;
    HttpClient retryClient = new HttpClient(new MockHandler(_ =>
    {
        attempts429++;
        if (attempts429 == 1)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"ok":false,"error_code":429,"parameters":{"retry_after":1}}""", Encoding.UTF8, "application/json")
            });
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"result":{"message_id":88}}""", Encoding.UTF8, "application/json")
        });
    }));
    Telegram retryTg = new Telegram(retryClient, "FAKE", "100");
    await retryTg.SendText("429 test");
    Check("Telegram 429 respects retry_after and retries cleanly", attempts429 == 2);

    // Test 11b: Telegram timeout (TaskCanceledException) doesn't crash when handled
    HttpClient timeoutClient = new HttpClient(new MockHandler(_ =>
        Task.FromException<HttpResponseMessage>(new TaskCanceledException("Simulated 25s timeout"))));
    Telegram timeoutTg = new Telegram(timeoutClient, "FAKE", "100");
    bool timedOutCaught = false;
    try
    {
        await timeoutTg.SendListing(
            new Listing { Id = "vinted-999", Source = "Vinted", Title = "Test", Price = 50, PriceText = "€50", Photo = "https://example.com/a.jpg", Link = "https://www.vinted.nl/items/999" },
            night: false,
            alert: "");
    }
    catch (TaskCanceledException)
    {
        timedOutCaught = true;
    }
    Check("Telegram SendListing timeout surfaces cleanly for TrySend catch without crashing", timedOutCaught);

    string inv = um.CreateInviteCode();
    Check("Multi-user invite + join works", um.TryRedeemInvite(inv, "200", "Alice", out var alice, out _) && alice != null);

    Environment.SetEnvironmentVariable("WEB_PORT", "15058");
    Environment.SetEnvironmentVariable("WEB_PASSWORD", "");
    RequestLimiter lim = new RequestLimiter();
    lim.LogRequest();
    lim.LogRequest();
    lim.Blocked(403);
    Check("RequestLimiter tracks req/min, 403 blocks today, and 5-min cooldown",
        lim.RequestsPerMinute >= 2.0 && lim.Blocks403Today == 1 && lim.PausedUntil > DateTime.Now.AddMinutes(4));
    using WebDashboard web = new WebDashboard(
        owner, hints, lim, DateTime.Now.AddMinutes(-2),
        (_, rule) => Task.FromResult($"Checked {rule.Query}"),
        (_, q) => Task.FromResult(PriceLookup.Compute(q, new double[] { 100, 120, 140 }, Array.Empty<double>())));
    web.Start();

    using HttpClient webClient = new HttpClient { BaseAddress = new Uri("http://localhost:15058") };
    Check("GET / serves embedded index.html", (await webClient.GetStringAsync("/")).Contains("/api/events"));
    Check("GET /api/state returns live state", (await webClient.GetStringAsync("/api/state")).Contains("fastCategoryMode"));

    var pcResp = await webClient.PostAsync("/api/price-check", new StringContent("""{"query":"rtx 3070"}""", Encoding.UTF8, "application/json"));
    Check("POST /api/price-check returns computed median", pcResp.IsSuccessStatusCode && (await pcResp.Content.ReadAsStringAsync()).Contains("120"));

    var badCatResp = await webClient.PostAsync("/api/searches", new StringContent("""{"query":"webcattest","maxPrice":50,"category":"abc"}""", Encoding.UTF8, "application/json"));
    var badWatchResp = await webClient.PostAsync("/api/watchlist", new StringContent("""{"id":"cb-12345","title":"Coolblue"}""", Encoding.UTF8, "application/json"));
    Check("WebDashboard rejects invalid category and non-Marktplaats watchlist ID with 400",
        badCatResp.StatusCode == HttpStatusCode.BadRequest && badWatchResp.StatusCode == HttpStatusCode.BadRequest);

    // SSE /api/events live push verification (client is registered before ": connected" is written)
    using CancellationTokenSource sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    using HttpResponseMessage sseResp = await webClient.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
    using StreamReader sseReader = new StreamReader(await sseResp.Content.ReadAsStreamAsync(sseCts.Token));
    string? firstLine = await sseReader.ReadLineAsync(sseCts.Token);
    web.BroadcastUpdate();
    bool gotUpdate = false;
    for (int i = 0; i < 6 && !gotUpdate; i++)
    {
        string? line = await sseReader.ReadLineAsync(sseCts.Token);
        if (line == null) break;
        if (line == "event: update") gotUpdate = true;
    }
    Check("GET /api/events streams live SSE update event",
        sseResp.Content.Headers.ContentType?.MediaType == "text/event-stream" &&
        firstLine == ": connected" &&
        gotUpdate);

    byte[] zip = await webClient.GetByteArrayAsync("/api/backup");
    Check("GET /api/backup produces valid .zip", zip.Length > 200 && zip[0] == (byte)'P' && zip[1] == (byte)'K');

    Console.WriteLine("\n=== 7. Quick Fixes (CrashReporter, Gemini 3.5 Flash-Lite, Vinted Feedback, PickupKm) ===");
    string crashDir = Path.Combine(simDir, "crash_test");
    try
    {
        throw new InvalidOperationException("Simulated boom");
    }
    catch (Exception ex)
    {
        CrashReporter.RecordCrash(crashDir, ex, "UnitTest");
    }
    string? crashHtml = CrashReporter.ConsumePendingCrashHtml(crashDir);
    CrashReporter.RecordCrash(crashDir, new InvalidOperationException("Unobserved noise"), "UnobservedTaskException", markPendingRestartAlert: false);
    Check("CrashReporter logs crash with file/line, emits one-time alert, and skips pending alert for UnobservedTaskException",
        crashHtml != null && crashHtml.Contains("Simulated boom") && crashHtml.Contains("InvalidOperationException") &&
        File.Exists(Path.Combine(crashDir, "crash.log")) &&
        File.ReadAllText(Path.Combine(crashDir, "crash.log")).Contains("Unobserved noise") &&
        CrashReporter.ConsumePendingCrashHtml(crashDir) == null);

    BotSettings freshSettings = BotSettings.Load(Path.Combine(simDir, "fresh_settings"));
    Check("Defaults: gemini-3.5-flash-lite, PickupKm=25, VintedNlBeOnly=true",
        freshSettings.AiModel == "gemini-3.5-flash-lite" &&
        AiGrader.DefaultModelFor("gemini") == "gemini-3.5-flash-lite" &&
        freshSettings.PickupKm == 25 &&
        freshSettings.VintedNlBeOnly);

    // Vinted feedback bug: persists recent_sent.json AND falls back to EventLog.FindRecentSent
    string vintedDir = Path.Combine(simDir, "vinted_fb");
    Directory.CreateDirectory(vintedDir);
    EventLog.Init(vintedDir);
    UserSession vSession1 = new UserSession("101", true, "Owner", vintedDir, "FAKE", "3511AB", 25, true, mockClient, mockClient);
    vSession1.LoadData();
    Listing vAd = new Listing
    {
        Id = "vinted-998877",
        Source = "Vinted",
        Title = "Nintendo Switch Lite Grijs",
        MatchedSearch = "switch lite",
        MatchedSearchKey = "switch lite|356",
        Price = 85,
        CategoryId = 356,
        CanShip = true,
        Link = "https://www.vinted.nl/items/998877"
    };
    vSession1.RememberSentMessage(vAd, 555);
    EventLog.Write("sent", new { id = vAd.Id, source = "Vinted", search = "switch lite", title = vAd.Title, price = 85.0, category = 356 });

    // Simulate restart into fresh UserSession — recent_sent.json reloads Vinted metadata cleanly
    UserSession vSession2 = new UserSession("101", true, "Owner", vintedDir, "FAKE", "3511AB", 25, true, mockClient, mockClient);
    vSession2.LoadData();
    UserManager vUm = new UserManager(vSession2, "FAKE", mockClient, mockClient, (s, m) =>
    {
        s.Commands = new CommandHandler(s, m, new Dictionary<int, string>(), _ => "ok", (_, _) => Task.FromResult<Listing?>(null), (_, _) => Task.FromResult("ok"), (_, q) => Task.FromResult(PriceLookup.Compute(q, Array.Empty<double>(), Array.Empty<double>())), () => { });
    });
    await vSession2.Commands!.HandleCallback("cb-vfb", 555, "fb:bad:vinted-998877");
    var fbEvents = EventLog.ReadRecent(1).Where(e => e.Type == "feedback" && EventLog.ReadStr(e.Data, "id") == "vinted-998877").ToList();
    Check("Vinted 👍/👎 feedback preserves title, search, and source across restart",
        fbEvents.Count == 1 &&
        EventLog.ReadStr(fbEvents[0].Data, "title") == "Nintendo Switch Lite Grijs" &&
        EventLog.ReadStr(fbEvents[0].Data, "search") == "switch lite" &&
        EventLog.ReadStr(fbEvents[0].Data, "source") == "Vinted");

    // secrets.txt extra lines (e.g. eBay credentials) must survive SaveProfile()
    File.WriteAllLines(Path.Combine(vintedDir, "secrets.txt"), new[] { "FAKE", "101", "3511AB", "25", "EBAY_CLIENT_ID=myid123", "EBAY_CLIENT_SECRET=mysec456" });
    vSession2.PickupKm = 30;
    vSession2.SaveProfile();
    string secretsAfter = File.ReadAllText(Path.Combine(vintedDir, "secrets.txt"));
    Check("SaveProfile preserves extra secrets.txt lines (eBay credentials)",
        secretsAfter.Contains("EBAY_CLIENT_ID=myid123") && secretsAfter.Contains("EBAY_CLIENT_SECRET=mysec456") && secretsAfter.Contains("\n30\n"));

    Console.WriteLine("\n=== 8. Weekly Tune-Up, AutoPriceStore & Custom Aliases ===");
    string tuDir = Path.Combine(simDir, "tuneup_test");
    Directory.CreateDirectory(tuDir);
    EventLog.Init(tuDir);
    UserSession tuUser = new UserSession("102", true, "Owner", tuDir, "FAKE", "3511AB", 25, true, mockClient, mockClient);
    tuUser.LoadData();
    tuUser.SearchList.Add("lenovo tiny;100;322;adapter");
    tuUser.SearchList.Add("locked item;100;322;;lock");
    // Feed 16 uncapped listings at median €224 PLUS 20 capped cheap listings at €40 -> MarketMedian must ignore capped ones!
    for (int i = 0; i < 16; i++)
    {
        tuUser.History.Remember(new Listing { Id = $"m700{i}", Title = $"Lenovo ThinkCentre Tiny i5 #{i}", CategoryId = 322, Price = 200 + i * 3 }, "lenovo tiny|322", uncapped: true);
        tuUser.History.Remember(new Listing { Id = $"m800{i}", Title = $"Locked Item #{i}", CategoryId = 322, Price = 200 + i * 3 }, "locked item|322", uncapped: true);
    }
    for (int i = 0; i < 20; i++)
    {
        tuUser.History.Remember(new Listing { Id = $"m790{i}", Title = $"Lenovo ThinkCentre Tiny cheap #{i}", CategoryId = 322, Price = 40 }, "lenovo tiny|322", uncapped: false);
    }
    // Verify Uncapped flag survives Save() + Load() on disk
    tuUser.History.Save();
    ListingHistory reloadedHist = new ListingHistory(tuDir);
    reloadedHist.Load();
    double uncappedMed = reloadedHist.MarketMedian("lenovo tiny|322", 0, 15, out int uncappedCnt);
    Check("HistoryEntry.Uncapped persists to disk and MarketMedian ignores capped entries (no downward drift)",
        uncappedCnt == 16 && uncappedMed >= 220 && uncappedMed <= 230);
    // Feed missed titles under max failing only on title words -> should suggest "m720q" alias
    tuUser.TuneUp.RecordMissedTitle("lenovo tiny|322", "lenovo tiny", "ThinkCentre m720q i5 16GB", 80);
    tuUser.TuneUp.RecordMissedTitle("lenovo tiny|322", "lenovo tiny", "Lenovo m720q mini desktop", 85);
    tuUser.TuneUp.RecordMissedTitle("lenovo tiny|322", "lenovo tiny", "Compact m720q 256GB SSD", 75);
    // Feed harmful skip word logs & 👎 junk votes
    for (int i = 0; i < 4; i++)
    {
        EventLog.Write("skipped", new { search = "lenovo tiny", searchKey = "lenovo tiny|322", title = $"Lenovo Tiny met adapter #{i}", reason = "Skip word: adapter" });
        EventLog.Write("feedback", new { vote = "bad", search = "lenovo tiny", title = $"Lenovo Tiny muurbeugel steun #{i}", price = 25.0 });
    }
    var (tuHtml, tuMarkup) = await tuUser.TuneUp.BuildSundayTuneUpAsync(tuUser, markWeekSent: false, includeAiAliases: false);
    Check("Sunday tune-up generates auto-price (with ±12% cap & respects lock), alias, harmful skip & junk skip suggestions",
        tuHtml.Contains("lenovo tiny") && tuHtml.Contains("€112") && !tuHtml.Contains("locked item") &&
        tuHtml.Contains("m720q") && tuHtml.Contains("adapter") && tuHtml.Contains("muurbeugel") &&
        tuMarkup.Contains("tu:ok:"), tuHtml);

    // Apply price override & verify lock respects base price
    tuUser.AutoPrices.SetOverride("lenovo tiny|322", 112, 100, 220, 16);
    tuUser.SearchList.TryGetRule("lenovo tiny|322", out var tinyRule);
    tuUser.SearchList.TryGetRule("locked item|322", out var lockedRule);
    tuUser.AutoPrices.SetOverride("locked item|322", 112, 100, 220, 16);
    Check("AutoPriceStore overrides effective max for unlocked rules and ignores locked rules",
        tuUser.AutoPrices.GetEffectiveMaxPrice(tinyRule!) == 112 &&
        tuUser.AutoPrices.GetEffectiveMaxPrice(lockedRule!) == 100);

    Filters.LoadCustomAliases(tuDir);
    Filters.AddCustomAlias("lenovo tiny", "m720q");
    Check("Custom TitleAlias persists and makes MatchesTitle match 'ThinkCentre M720q'",
        Filters.MatchesTitle("lenovo tiny", "ThinkCentre M720q i5 8GB"));

    Console.WriteLine("\n=== 9. Better Alerts (Grounded Profit, Budget, Buy Message) ===");
    Listing profAd = new Listing { Source = "Marktplaats", Price = 100, TypicalPrice = 200, TypicalCount = 12, CanShip = true };
    double ship = Filters.EstimateShippingCost(profAd);
    double calcProfit = Math.Round(profAd.TypicalPrice * 0.85 - profAd.Price - ship);
    Check("Grounded profit math computes typical*0.85 - price - shipping", ship == 6.95 && calcProfit == 63);
    string buyMsg = Filters.BuildBuyMessage("PS5 Disc Edition", 220, 200, canShip: false, hintQuestion: "Doet de HDMI het nog?");
    Check("BuildBuyMessage creates copy-ready Dutch message with hint question",
        buyMsg.Contains("PS5 Disc Edition") && buyMsg.Contains("€200") && buyMsg.Contains("ophalen") && buyMsg.Contains("Doet de HDMI het nog?"));

    tuUser.Settings.BudgetEuros = 250;
    tuUser.AdjustBudget(-120);
    tuUser.AdjustBudget(-15);
    tuUser.AdjustBudget(220);
    Check("Budget auto-updates from purchases, parts, and sales", Math.Abs(tuUser.Settings.BudgetEuros - 335) < 0.01);

    Console.WriteLine("\n=== 10. Scam Detection (Too Good To Be True + New Account Gate) ===");
    SearchRule phoneRule = new SearchRule { Query = "iphone 15", Category = "820", MaxPrice = 500 };
    Listing tooGoodAd = new Listing { Title = "iPhone 15 Pro", CategoryId = 820, Price = 200, TypicalPrice = 500, TypicalCount = 12, SellerYears = 4, SellerReviewCount = 10, SellerVerified = true };
    Listing newAcctDeal = new Listing { Title = "Lenovo Tiny", CategoryId = 322, Price = 110, TypicalPrice = 200, TypicalCount = 12, SellerYears = 0, SellerReviewCount = 0, SellerVerified = false };
    Listing legitsuper = new Listing { Title = "Samsung Monitor", CategoryId = 322, Price = 110, TypicalPrice = 200, TypicalCount = 12, SellerYears = 5, SellerReviewCount = 18, SellerVerified = true };
    Check("Too-good-to-be-true & new unverified account suppress SUPER DEAL",
        Filters.IsTooGoodToBeTrue(tooGoodAd, phoneRule) && !Filters.IsSuperDeal(tooGoodAd, phoneRule) &&
        Filters.IsRiskyNewAccount(newAcctDeal) && !Filters.IsSuperDeal(newAcctDeal, new SearchRule { Query = "lenovo tiny", Category = "322" }) &&
        Filters.IsSuperDeal(legitsuper, new SearchRule { Query = "monitor", Category = "322" }));

    Console.WriteLine("\n=== 11. Smarter Data (SoldTracker & Few-Shot Feedback) ===");
    SoldTracker soldTracker = new SoldTracker(tuDir);
    DateTime t0 = DateTime.Now;
    List<Listing> batch1 = new()
    {
        new Listing { Id = "m300010", Title = "RTX 3070 A", CategoryId = 322, Price = 160 },
        new Listing { Id = "m300008", Title = "RTX 3070 Fast Sold", CategoryId = 322, Price = 135 },
        new Listing { Id = "m300005", Title = "RTX 3070 B", CategoryId = 322, Price = 190 },
        new Listing { Id = "m300001", Title = "RTX 3070 Scrolled Off", CategoryId = 322, Price = 210 }
    };
    soldTracker.ObserveBatch("cat:322", batch1, _ => "rtx 3070|322", _ => false, t0);
    // 18 min later: m300008 vanished while still ABOVE min ID m300005 -> probably sold! m300001 scrolled off bottom -> NOT sold!
    List<Listing> batch2 = new()
    {
        new Listing { Id = "m300012", Title = "RTX 3070 New", CategoryId = 322, Price = 180 },
        new Listing { Id = "m300010", Title = "RTX 3070 A", CategoryId = 322, Price = 160 },
        new Listing { Id = "m300005", Title = "RTX 3070 B", CategoryId = 322, Price = 190 }
    };
    List<SoldRecord> detectedSold = soldTracker.ObserveBatch("cat:322", batch2, _ => "rtx 3070|322", _ => false, t0.AddMinutes(18));
    Check("SoldTracker catches fast-disappearing ad above page bottom and ignores scrolled-off ad",
        detectedSold.Count == 1 && detectedSold[0].Id == "m300008" && detectedSold[0].Price == 135 && detectedSold[0].MinutesOnline == 18 &&
        soldTracker.GetRecentSoldPrices("rtx 3070|322", 322).Contains(135));

    EventLog.Write("feedback", new { vote = "good", search = "rtx 3070", title = "MSI RTX 3070 Ventus", price = 140.0 });
    EventLog.Write("feedback", new { vote = "bad", search = "rtx 3070", title = "RTX 3070 lege doos", price = 20.0 });
    EventLog.InvalidateFeedbackCache();
    var fewShot = EventLog.GetFeedbackExamples("rtx 3070|322", 3, 3);
    Check("EventLog.GetFeedbackExamples returns recent 👍/👎 examples for few-shot AI",
        fewShot.Any(x => x.Good && x.Title.Contains("Ventus")) && fewShot.Any(x => !x.Good && x.Title.Contains("doos")));

    Console.WriteLine("\n=== 12. Cars (Attributes, Filters, Summary, RDW Kenteken Lookup) ===");
    string carJson = """
    {
      "itemId": "m299000111",
      "title": "Volkswagen Golf 1.4 TSI 2014",
      "description": "Nette auto, altijd onderhouden, kenteken 12-ABC-3.",
      "categoryId": 91,
      "priceInfo": { "priceCents": 495000, "priceType": "FIXED" },
      "location": { "distanceMeters": 8000, "cityName": "Utrecht" },
      "sellerInformation": { "sellerName": "Piet" },
      "vipUrl": "/v/auto-s/m299000111",
      "attributes": [
        { "key": "constructionYear", "value": "2014" },
        { "key": "mileage", "value": "145000" },
        { "key": "fuel", "value": "Benzine" },
        { "key": "transmission", "value": "Handgeschakeld" }
      ]
    }
    """;
    using (JsonDocument cDoc = JsonDocument.Parse(carJson))
    {
        Listing carAd = Listing.FromJson(cDoc.RootElement);
        SearchRule strictCar = new SearchRule { Query = "volkswagen golf", Category = "91", MaxMileage = 160000, MinYear = 2013, Fuel = "benzine", Gearbox = "handgeschakeld" };
        SearchRule dieselCar = new SearchRule { Query = "volkswagen golf", Category = "91", Fuel = "diesel" };
        SearchRule lowKmCar = new SearchRule { Query = "volkswagen golf", Category = "91", MaxMileage = 100000 };
        Check("Listing.FromJson saves raw Attributes, parses car fields, formats summary & enforces car filters",
            carAd.Attributes.Count == 4 &&
            carAd.CarYear == 2014 && carAd.CarMileageKm == 145000 &&
            carAd.FormatCarSummaryLine() == "🚗 2014 · 145.000 km · Benzine · Handgeschakeld" &&
            Filters.CheckCarFilters(carAd, strictCar) == "" &&
            Filters.CheckCarFilters(carAd, dieselCar).Contains("Fuel") &&
            Filters.CheckCarFilters(carAd, lowKmCar).Contains("Mileage"));
    }

    Check("RdwLookup validates Dutch sidecodes, formats plates, and avoids false positives on RTX3070",
        RdwLookup.IsValidDutchPlate("K-123-BB") &&
        RdwLookup.FormatPlate("12abc3") == "12-ABC-3" &&
        !RdwLookup.IsValidDutchPlate("RTX3070") &&
        RdwLookup.ExtractPlateFromText("GeForce RTX3070 gaming") == "" &&
        RdwLookup.ExtractPlateFromText("VW Golf kenteken H-456-KD goed onderhouden") == "H-456-KD");

    string rdwVehicleSample = """[{"kenteken":"H456KD","merk":"VOLKSWAGEN","handelsbenaming":"GOLF","datum_eerste_toelating":"20140512","vervaldatum_apk":"20270512","wam_verzekerd":"Ja","tellerstandoordeel":"Logisch"}]""";
    string rdwFuelSample = """[{"brandstof_omschrijving":"Benzine"}]""";
    RdwVehicleInfo? rdwMatch = RdwLookup.ParseRdwJson("H-456-KD", rdwVehicleSample, rdwFuelSample, "Volkswagen Golf 1.4 TSI");
    RdwVehicleInfo? rdwMismatch = RdwLookup.ParseRdwJson("H-456-KD", rdwVehicleSample, rdwFuelSample, "BMW 320i Touring 2016");
    Check("RdwLookup parses RDW vehicle+fuel JSON and warns when plate doesn't match ad title",
        rdwMatch != null && rdwMatch.Brand == "VOLKSWAGEN" && rdwMatch.Fuel == "Benzine" && rdwMatch.Insured == "Ja" && rdwMatch.TitleMismatchWarning == "" &&
        rdwMismatch != null && rdwMismatch.TitleMismatchWarning.Contains("VOLKSWAGEN"));

    Console.WriteLine("\n=== 13. eBay.de Source & 14. Speed Stats & 15. Vinted NL/BE ===");
    string ebaySecrets = Path.Combine(simDir, "ebay_secrets.txt");
    File.WriteAllLines(ebaySecrets, new[] { "tok", "chat", "3511AB", "25", "EBAY_CLIENT_ID=client-abc", "EBAY_CLIENT_SECRET=secret-xyz" });
    var (eId, eSec) = EbaySource.LoadCredentials(ebaySecrets);
    Check("EbaySource.LoadCredentials reads EBAY_CLIENT_ID/SECRET from secrets.txt", eId == "client-abc" && eSec == "secret-xyz");

    string ebayKeysFile = Path.Combine(simDir, "ebay_keys_secrets.txt");
    File.WriteAllLines(ebayKeysFile, new[] { "tok", "chat", "3511AB", "25", "# note", "OTHER=keep", "old-positional-id", "old-positional-secret", "EBAY_CLIENT_ID=old" });
    EbaySource.SaveCredentials(ebayKeysFile, "Musti-Bot-PRD-1234abcd", "PRD-secret-9999");
    string[] savedKeyLines = File.ReadAllLines(ebayKeysFile);
    var (savedId, savedSecret) = EbaySource.LoadCredentials(ebayKeysFile);
    Check("EbaySource.SaveCredentials keeps lines 1-4 and extras, replaces old keys, and round-trips",
        savedKeyLines.Take(4).SequenceEqual(new[] { "tok", "chat", "3511AB", "25" }) &&
        savedKeyLines.Contains("OTHER=keep") && savedKeyLines.Contains("# note") &&
        !savedKeyLines.Contains("EBAY_CLIENT_ID=old") && !savedKeyLines.Contains("old-positional-id") &&
        savedId == "Musti-Bot-PRD-1234abcd" && savedSecret == "PRD-secret-9999");

    EbaySource.SaveCredentials(ebayKeysFile, "", "");
    var (clearedId, clearedSecret) = EbaySource.LoadCredentials(ebayKeysFile);
    Check("EbaySource.SaveCredentials with empty keys clears them", clearedId == "" && clearedSecret == "" &&
        File.ReadAllLines(ebayKeysFile).Take(4).SequenceEqual(new[] { "tok", "chat", "3511AB", "25" }));

    EbaySource liveEbay = new EbaySource("", "");
    bool wasOff = !liveEbay.IsConfigured;
    liveEbay.UpdateCredentials("Musti-Bot-PRD-1234abcd", "PRD-secret-9999");
    Check("EbaySource.UpdateCredentials switches keys at runtime and MaskKey hides the middle",
        wasOff && liveEbay.IsConfigured && liveEbay.MaskedClientId == "Must…abcd" && !liveEbay.MaskedClientId.Contains("Bot"));

    string ebayJson = """
    {
      "itemSummaries": [
        {
          "itemId": "v1|123456789|0",
          "title": "Lenovo M720q Mainboard Motherboard",
          "price": { "value": "39.50", "currency": "EUR" },
          "shippingOptions": [ { "shippingCost": { "value": "12.50", "currency": "EUR" } } ],
          "condition": "Used",
          "itemWebUrl": "https://www.ebay.de/itm/123456789",
          "itemCreationDate": "2026-12-02T20:00:00Z",
          "seller": { "username": "de_parts_shop", "feedbackPercentage": "99.4", "feedbackScore": 450 },
          "itemLocation": { "city": "Berlin", "country": "DE" },
          "image": { "imageUrl": "https://i.ebayimg.com/1.jpg" }
        }
      ]
    }
    """;
    List<Listing> ebayAds = EbaySource.ParseBrowseJson(ebayJson);
    Check("EbaySource.ParseBrowseJson includes shipping cost in ad.Price and sets eBay.de metadata",
        ebayAds.Count == 1 && ebayAds[0].Source == "eBay.de" && Math.Abs(ebayAds[0].Price - 52.0) < 0.01 &&
        Math.Abs(ebayAds[0].EstimatedShipping - 12.50) < 0.01 && ebayAds[0].PriceText.Contains("verz."));
    Check("EbaySource.ParseBrowseJson never stores the eBay seller username (account-deletion exemption)",
        ebayAds.Count == 1 && ebayAds[0].SellerName == "eBay seller" && ebayAds[0].SellerReviewCount == 450 &&
        !ebayAds.Any(a => (a.SellerName + a.Description + a.City).Contains("de_parts_shop")));

    Check("EbaySource.IsEuCountry keeps EU sellers and drops GB/CH/US/CN (customs)",
        EbaySource.IsEuCountry("DE") && EbaySource.IsEuCountry("nl") && EbaySource.IsEuCountry("PL") &&
        !EbaySource.IsEuCountry("GB") && !EbaySource.IsEuCountry("CH") && !EbaySource.IsEuCountry("US") &&
        !EbaySource.IsEuCountry("CN") && !EbaySource.IsEuCountry(""));
    Check("EbaySource.EbayCategoryFor maps Marktplaats categories to eBay.de categories",
        EbaySource.EbayCategoryFor(new SearchRule { Query = "nintendo ds", Category = "356", SubCategory = 1655 }) == "139971" &&
        EbaySource.EbayCategoryFor(new SearchRule { Query = "nintendo switch", Category = "356" }) == "139971" &&
        EbaySource.EbayCategoryFor(new SearchRule { Query = "rtx 3070 ti", Category = "322", SubCategory = 353 }) == "27386" &&
        EbaySource.EbayCategoryFor(new SearchRule { Query = "5800x3d", Category = "322", SubCategory = 343 }) == "164" &&
        EbaySource.EbayCategoryFor(new SearchRule { Query = "ddr4 sodimm", Category = "322", SubCategory = 344 }) == "170083" &&
        EbaySource.EbayCategoryFor(new SearchRule { Query = "m720q", Category = "322", SubCategory = 328 }) == "179" &&
        EbaySource.EbayCategoryFor(new SearchRule { Query = "airpods pro", Category = "" }) == "112529" &&
        EbaySource.EbayCategoryFor(new SearchRule { Query = "epyc", Category = "322" }) == "" &&
        EbaySource.EbayCategoryFor(new SearchRule { Query = "makita boor", Category = "" }) == "");

    QuerySeenCache seenCache = new QuerySeenCache();
    List<Listing> firstPage = new List<Listing> { new Listing { Id = "ebay-1" }, new Listing { Id = "ebay-2" } };
    bool quietFirst = seenCache.FilterNew("rtx 3070", firstPage).Count == 0;
    string seenFile = Path.Combine(simDir, "seen-ebay.json");
    seenCache.Save(seenFile);
    QuerySeenCache afterRestart = new QuerySeenCache();
    int restoredQueries = afterRestart.Load(seenFile, TimeSpan.FromHours(3));
    List<Listing> afterRestartNew = afterRestart.FilterNew("rtx 3070",
        new List<Listing> { new Listing { Id = "ebay-3" }, new Listing { Id = "ebay-1" }, new Listing { Id = "ebay-2" } });
    Check("QuerySeenCache survives a restart: no quiet round, only the ad posted during downtime is new",
        quietFirst && restoredQueries == 1 && afterRestartNew.Count == 1 && afterRestartNew[0].Id == "ebay-3");

    File.SetLastWriteTime(seenFile, DateTime.Now.AddHours(-5));
    Check("QuerySeenCache ignores a memory file older than 3h (no flood after long downtime)",
        new QuerySeenCache().Load(seenFile, TimeSpan.FromHours(3)) == 0);

    QuerySeenCache bigCache = new QuerySeenCache();
    bigCache.FilterNew("ddr4", new List<Listing> { new Listing { Id = "old-0" } });
    for (int i = 1; i <= 2100; i++)
    {
        bigCache.FilterNew("ddr4", new List<Listing> { new Listing { Id = $"old-{i}" } });
    }
    Check("QuerySeenCache trims oldest IDs instead of clearing, so recent ads don't come back as new",
        bigCache.FilterNew("ddr4", new List<Listing> { new Listing { Id = "old-2100" }, new Listing { Id = "old-2000" } }).Count == 0);

    EbaySource pickEbay = new EbaySource("", "");
    List<SearchRule> pickRules = new List<SearchRule>
    {
        new SearchRule { Query = "rx 7800 xt", Urgent = true },
        new SearchRule { Query = "5800x3d", Urgent = true },
        new SearchRule { Query = "nvme 1tb" },
        new SearchRule { Query = "nvme 2tb" },
        new SearchRule { Query = "ddr4 16gb" }
    };
    List<string> pickOrder = Enumerable.Range(0, 5).Select(_ => pickEbay.PickNextQueryForTest(pickRules, TimeSpan.FromMinutes(8))).ToList();
    Check("EbaySource puts urgent searches first but still gives every 3rd call to a normal search",
        pickOrder[0] == "rx 7800 xt" && pickOrder[1] == "5800x3d" && pickOrder[2] == "nvme 1tb" &&
        pickOrder[3] == "nvme 2tb" && pickOrder[4] == "ddr4 16gb");

    List<SearchRule> slotRules = new List<SearchRule>
    {
        new SearchRule { Query = "rx 7800 xt", MaxPrice = 270, Category = "322", SubCategory = 353, Urgent = true },
        new SearchRule { Query = "rtx 3070 ti", MaxPrice = 190, Category = "322", SubCategory = 353 },
        new SearchRule { Query = "5800x3d", MaxPrice = 160, Category = "322", SubCategory = 343 },
        new SearchRule { Query = "epyc", MaxPrice = 300, Category = "322", Urgent = true },
        new SearchRule { Query = "epyc", MaxPrice = 400, Category = "322", Urgent = false }
    };
    List<SearchRule> slots = EbaySource.BuildFetchSlots(slotRules);
    SearchRule? gpuSlot = slots.FirstOrDefault(s => s.Query == "ebaycat:27386");
    SearchRule? epycSlot = slots.FirstOrDefault(s => s.Query == "epyc");
    Check("EbaySource groups searches into one call per eBay category (+ uncategorized with 1.5x headroom & merged Urgent)",
        slots.Count == 3 && gpuSlot != null && gpuSlot.Urgent && gpuSlot.MaxPrice == 405 &&
        slots.Any(s => s.Query == "ebaycat:164" && !s.Urgent) &&
        epycSlot != null && epycSlot.Urgent && epycSlot.MaxPrice == 600);
    Check("EbaySource.SlotCoversRule routes category results to the right searches only",
        EbaySource.SlotCoversRule("ebaycat:27386", slotRules[0]) && EbaySource.SlotCoversRule("ebaycat:27386", slotRules[1]) &&
        !EbaySource.SlotCoversRule("ebaycat:27386", slotRules[2]) && EbaySource.SlotCoversRule("epyc", slotRules[3]) &&
        !EbaySource.SlotCoversRule("epyc", slotRules[0]));

    // QuerySeenCache persists 600 IDs per slot across restart (safe headroom for limit=200 eBay firehose)
    QuerySeenCache firehoseCache = new QuerySeenCache();
    firehoseCache.FilterNew("ebaycat:27386", Enumerable.Range(1, 550).Select(i => new Listing { Id = $"ebay-{i}" }).ToList());
    string fhCachePath = Path.Combine(simDir, "seen-firehose.json");
    firehoseCache.Save(fhCachePath);
    QuerySeenCache firehoseLoaded = new QuerySeenCache();
    firehoseLoaded.Load(fhCachePath, TimeSpan.FromHours(3));
    Check("QuerySeenCache persists >500 IDs per slot across restart for limit=200 firehose",
        firehoseLoaded.FilterNew("ebaycat:27386", new List<Listing> { new Listing { Id = "ebay-1" }, new Listing { Id = "ebay-550" }, new Listing { Id = "ebay-551" } }).Count == 1);

    SearchStats speedStats = new SearchStats(tuDir);
    speedStats.RecordAlertSpeed("Marktplaats", 1.5);
    speedStats.RecordAlertSpeed("Marktplaats", 3.0);
    speedStats.RecordAlertSpeed("Marktplaats", 10.0);
    speedStats.RecordAlertSpeed("Vinted", 6.5);
    var speedMedians = speedStats.GetSourceSpeedMedians();
    Check("SearchStats tracks median alert speed per source",
        speedMedians.Count == 2 && Math.Abs(speedMedians["Marktplaats"].MedianMin - 3.0) < 0.01 && speedMedians["Vinted"].Samples == 1);

    Check("VintedSource detects NL/BE vs non-NL/BE countries from HTML",
        VintedSource.ParseItemCountryFromHtml("""{"country_iso_code":"NL"}""") == "NL" &&
        VintedSource.IsNlOrBe("NL") && VintedSource.IsNlOrBe("BE") &&
        VintedSource.ParseItemCountryFromHtml("""{"country_title":"Frankrijk"}""") == "FR" &&
        !VintedSource.IsNlOrBe("FR"));

    Console.WriteLine("\n=== 14. Bonus Upgrades (APK/NAP, Tiered Auto-Pricing, Vinted Lang Pre-filter, Liquidity, Web Tune-Up) ===");
    SearchRule apkNapRule = new SearchRule { Query = "vw golf", Category = "91", RequireApk = true, RequireNap = true };
    Listing okCar = new Listing { RdwInfo = new RdwVehicleInfo { ApkExpired = false, OdometerJudgment = "Logisch" } };
    Listing expiredApkCar = new Listing { RdwInfo = new RdwVehicleInfo { ApkExpired = true, ApkExpiry = "01-01-2024", OdometerJudgment = "Logisch" } };
    Listing badNapCar = new Listing { RdwInfo = new RdwVehicleInfo { ApkExpired = false, OdometerJudgment = "Onlogisch" } };
    Check("Filters.CheckRdwFilters enforces apk and nap auto-skip flags cleanly",
        Filters.CheckRdwFilters(okCar, apkNapRule) == "" &&
        Filters.CheckRdwFilters(expiredApkCar, apkNapRule).Contains("APK expired") &&
        Filters.CheckRdwFilters(badNapCar, apkNapRule).Contains("Onlogisch"));

    Check("WeeklyTuneUp.GetAutoPriceRatio scales across price bands and car category",
        Math.Abs(WeeklyTuneUp.GetAutoPriceRatio(new SearchRule { Category = "322" }, 80) - 0.55) < 0.001 &&
        Math.Abs(WeeklyTuneUp.GetAutoPriceRatio(new SearchRule { Category = "322" }, 300) - 0.65) < 0.001 &&
        Math.Abs(WeeklyTuneUp.GetAutoPriceRatio(new SearchRule { Category = "322" }, 750) - 0.75) < 0.001 &&
        Math.Abs(WeeklyTuneUp.GetAutoPriceRatio(new SearchRule { Category = "322", Defect = true }, 80) - 0.35) < 0.001 &&
        Math.Abs(WeeklyTuneUp.GetAutoPriceRatio(new SearchRule { Category = "322", Defect = true }, 750) - 0.45) < 0.001 &&
        Math.Abs(WeeklyTuneUp.GetAutoPriceRatio(new SearchRule { Category = "91" }, 4500) - 0.80) < 0.001);

    Check("VintedSource.DetectNonNlBeLanguage catches FR/ES/IT/PL listings without false-positiving Dutch",
        VintedSource.DetectNonNlBeLanguage("Vendo Nintendo Switch en perfecto estado") == "ES" &&
        VintedSource.DetectNonNlBeLanguage("PS5 comme neuf avec chargeur") == "FR" &&
        VintedSource.DetectNonNlBeLanguage("GPU ottime condizioni") == "IT" &&
        VintedSource.DetectNonNlBeLanguage("Nintendo Switch heel nette staat met oplader") == "");

    // Seed 3 fast sales (15m, 22m, 30m) for "rtx 3070|322" -> Fast mover; 0 fast sales + 15 history -> Slow mover
    SoldTracker liqTracker = new SoldTracker(Path.Combine(simDir, "liq_test"));
    DateTime lt = DateTime.Now;
    liqTracker.ObserveBatch("cat:322", new List<Listing>
    {
        new Listing { Id = "m900010", Title = "GPU 1", CategoryId = 322, Price = 150 },
        new Listing { Id = "m900009", Title = "GPU 2", CategoryId = 322, Price = 155 },
        new Listing { Id = "m900008", Title = "GPU 3", CategoryId = 322, Price = 160 },
        new Listing { Id = "m900001", Title = "Anchor", CategoryId = 322, Price = 200 }
    }, _ => "rtx 3070|322", _ => false, lt);
    liqTracker.ObserveBatch("cat:322", new List<Listing>
    {
        new Listing { Id = "m900012", Title = "New1", CategoryId = 322, Price = 180 },
        new Listing { Id = "m900011", Title = "New2", CategoryId = 322, Price = 185 },
        new Listing { Id = "m900001", Title = "Anchor", CategoryId = 322, Price = 200 }
    }, _ => "rtx 3070|322", _ => false, lt.AddMinutes(22));
    string fastNote = liqTracker.GetLiquidityNote("rtx 3070|322", 322, 15, 30);
    string slowNote = liqTracker.GetLiquidityNote("old monitor|322", 322, 15, 30);
    Check("SoldTracker.GetLiquidityNote labels Fast mover and Slow mover accurately",
        fastNote.Contains("Fast mover") && fastNote.Contains("22m") &&
        slowNote.Contains("Slow mover"));

    // WebDashboard Tune-Up API endpoints: run, apply/dismiss, auto-price override reset
    owner.AutoPrices.SetOverride("web test|322", 95, 80, 145, 18);
    string stateWithTu = await webClient.GetStringAsync("/api/state");
    var tuRunResp = await webClient.PostAsync("/api/tuneup/run", new StringContent("""{"includeAi":false}""", Encoding.UTF8, "application/json"));
    var tuClearResp = await webClient.DeleteAsync("/api/tuneup/autoprices/" + Uri.EscapeDataString("web test|322"));
    Check("WebDashboard serves tuneUp state, runs /api/tuneup/run, and resets auto-price override",
        stateWithTu.Contains("\"tuneUp\"") && stateWithTu.Contains("web test|322") &&
        tuRunResp.IsSuccessStatusCode && tuClearResp.IsSuccessStatusCode &&
        owner.AutoPrices.GetOverride("web test|322") == null);

    Console.WriteLine("\n=== 15. Speed Architecture & Bulletproof eBay Quota Protection ===");
    Check("EbaySource quota day rolls over at US Pacific midnight (08:00 UTC PST), not NL midnight",
        EbaySource.CurrentEbayQuotaDayUtc(new DateTime(2026, 12, 4, 7, 30, 0, DateTimeKind.Utc)) == new DateOnly(2026, 12, 3) &&
        EbaySource.CurrentEbayQuotaDayUtc(new DateTime(2026, 12, 4, 8, 30, 0, DateTimeKind.Utc)) == new DateOnly(2026, 12, 4) &&
        EbaySource.DefaultMaxDailyCalls == 4400);

    string analyticsJson = """
    {
      "rateLimits": [
        {
          "apiContext": "buy",
          "apiName": "Browse",
          "resources": [
            {
              "name": "buy.browse",
              "rates": [
                { "limit": 5000, "remaining": 580, "reset": "2026-12-05T08:00:00.000Z", "timeWindow": 86400 }
              ]
            }
          ]
        }
      ]
    }
    """;
    Check("EbaySource.ParseAnalyticsRateLimitJson extracts live limit, remaining, and UTC reset",
        EbaySource.ParseAnalyticsRateLimitJson(analyticsJson, out int aLim, out int aRem, out DateTime aReset) &&
        aLim == 5000 && aRem == 580 && aReset == new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc));

    // Mock OAuth + Analytics sync when eBay reports 580 remaining (below 600 hard safety floor) -> SafeCallsRemaining MUST be 0
    HttpClient ebayQuotaMock = new HttpClient(new MockHandler(req =>
    {
        if (req.RequestUri!.AbsolutePath.Contains("oauth2/token"))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"access_token":"tok123","expires_in":7200}""", Encoding.UTF8, "application/json")
            });
        }
        string futureReset = DateTime.UtcNow.AddHours(6).ToString("yyyy-MM-ddTHH:mm:ss.000Z");
        string body = $$"""{"rateLimits":[{"apiName":"Browse","resources":[{"name":"buy.browse","rates":[{"limit":5000,"remaining":580,"reset":"{{futureReset}}","timeWindow":86400}]}]}]}""";
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });
    }));
    string quotaFile = Path.Combine(simDir, "ebay_quota.json");
    EbaySource qEbay = new EbaySource("id", "secret");
    qEbay.LoadQuota(quotaFile);
    bool synced = await qEbay.SyncRateLimitAsync(ebayQuotaMock, force: true);
    EbaySource qEbayReloaded = new EbaySource("id", "secret");
    qEbayReloaded.LoadQuota(quotaFile);
    Check("EbaySource persists quota across restarts and hard-stops at 600-call buffer before 5,000",
        synced && qEbay.SafeCallsRemaining == 0 && qEbayReloaded.SafeCallsRemaining == 0 && qEbayReloaded.CallsToday == 4420);

    BotSettings noNightSettings = new BotSettings { QuietNightsEnabled = false };
    BotSettings eightHourNightSettings = new BotSettings { QuietNightsEnabled = true, NightStartHour = 23, NightEndHour = 7 };
    BotSettings fiveHourNightSettings = new BotSettings { QuietNightsEnabled = true, NightStartHour = 1, NightEndHour = 6 };
    int curH = DateTime.Now.Hour;
    BotSettings activeNightSettings = new BotSettings { QuietNightsEnabled = true, NightStartHour = curH, NightEndHour = (curH + 8) % 24 };
    EbaySource paceEbay = new EbaySource("id", "secret");
    Check("EbaySource scales daytime pacing by night window (16s@8h, 18s@5h, 22s@0h) and 60s at night",
        paceEbay.RecommendedDaytimeGapSeconds(eightHourNightSettings) == 16 &&
        paceEbay.RecommendedDaytimeGapSeconds(fiveHourNightSettings) == 18 &&
        paceEbay.RecommendedGlobalGap(noNightSettings).TotalSeconds == 22 &&
        paceEbay.RecommendedGlobalGap(activeNightSettings).TotalSeconds == 60);

    Check("EbaySource infers verified eBay.de categories for un-subcategorized searches",
        EbaySource.EbayCategoryFor(new SearchRule { Query = "rtx 4070", Category = "322" }) == "27386" &&
        EbaySource.EbayCategoryFor(new SearchRule { Query = "ryzen 7 5800x3d", Category = "322" }) == "164" &&
        EbaySource.EbayCategoryFor(new SearchRule { Query = "ddr5 32gb", Category = "322" }) == "170083" &&
        EbaySource.EbayCategoryFor(new SearchRule { Query = "b550 moederbord", Category = "322" }) == "1244" &&
        EbaySource.EbayCategoryFor(new SearchRule { Query = "macbook pro", Category = "322" }) == "177" &&
        EbaySource.EbayCategoryFor(new SearchRule { Query = "iphone 15", Category = "820" }) == "9355" &&
        EbaySource.EbayCategoryFor(new SearchRule { Query = "ps5 dualsense", Category = "" }) == "117042");

    Listing origAd = new Listing { Id = "m1", Title = "GPU", PhotoUrls = new List<string> { "a.jpg" }, Attributes = new Dictionary<string, string> { ["k"] = "v" } };
    Listing clonedAd = origAd.Clone();
    clonedAd.Title = "Modified";
    clonedAd.PhotoUrls.Add("b.jpg");
    clonedAd.Attributes["k"] = "changed";
    Check("Listing.Clone creates isolated copy for parallel alert workers",
        origAd.Title == "GPU" && origAd.PhotoUrls.Count == 1 && origAd.Attributes["k"] == "v");

    Console.WriteLine("\n=== 16. Option C: L2 Firehose, Cached Tokens, Telegram Edit/Long-Poll, Adaptive Parser & AutoThrottle ===");

    // 16.1 Marktplaats L2-only hot-subcategory firehose bucketing (no L1-only DAGTOPPER feeds)
    List<SearchRule> fhRules = new List<SearchRule>
    {
        new SearchRule { Query = "rtx 3070", Category = "322", SubCategory = 353 },
        new SearchRule { Query = "rtx 3080", Category = "322", SubCategory = 353 },
        new SearchRule { Query = "rx 7800 xt", Category = "322", SubCategory = 353 },
        new SearchRule { Query = "displayport kabel", Category = "322", SubCategory = 330 },
        new SearchRule { Query = "gaming pc", Category = "322", SubCategory = 0 },
        new SearchRule { Query = "nintendo ds", Category = "356", SubCategory = 1655 },
        new SearchRule { Query = "nintendo 3ds", Category = "356", SubCategory = 1655 },
        new SearchRule { Query = "gameboy advance", Category = "356", SubCategory = 1655 }
    };
    List<FirehoseBucket> fhBuckets = SearchScheduler.PlanFirehoseBuckets(fhRules, hotSubCategoryThreshold: 3);
    HashSet<string> coveredFeeds = SearchScheduler.GetCoveredFeedKeys(fhRules, hotSubCategoryThreshold: 3);
    Check("SearchScheduler.PlanFirehoseBuckets emits only L2 subcategory buckets (no L1-only DAGTOPPER feeds)",
        fhBuckets.Count == 2 &&
        fhBuckets.All(b => b.L2SubCategory > 0 && b.IsHotSubCategory) &&
        fhBuckets.Any(b => b.FeedKey == "322/353") &&
        fhBuckets.Any(b => b.FeedKey == "356/1655") &&
        !fhBuckets.Any(b => b.L2SubCategory == 0) &&
        SearchScheduler.IsCoveredByFirehose(fhRules[0], coveredFeeds, fastCategoryMode: true) &&
        !SearchScheduler.IsCoveredByFirehose(fhRules[3], coveredFeeds, fastCategoryMode: true) &&
        !SearchScheduler.IsCoveredByFirehose(fhRules[4], coveredFeeds, fastCategoryMode: true));

    // 16.2 Cached tokenization + automatic invalidation on Listing change
    Listing tokAd = new Listing { Title = "Lenovo ThinkCentre M720q", Description = "Met voeding" };
    bool beforeMut = Filters.MatchesSearch("rtx 4070", tokAd);
    tokAd.Title = "MSI RTX 4070 Super 12GB";
    bool afterMut = Filters.MatchesSearch("rtx 4070", tokAd);
    Check("Listing.GetSearchTokens & Filters.MatchesSearch cache tokens and invalidate when Title changes",
        !beforeMut && afterMut);

    // 16.3 eBay adaptive dead-category backoff
    EbaySource backoffEbay = new EbaySource("id", "secret");
    SearchRule normalSlotRule = new SearchRule { Query = "ebaycat:170083", Urgent = false };
    SearchRule urgentSlotRule = new SearchRule { Query = "ebaycat:170083", Urgent = true };
    TimeSpan baseWait = backoffEbay.GetAdaptiveSlotInterval(normalSlotRule, TimeSpan.FromMinutes(1));
    for (int i = 0; i < 6; i++) backoffEbay.RecordSlotActivity("ebaycat:170083", hadNewItems: false);
    TimeSpan quietNormalWait = backoffEbay.GetAdaptiveSlotInterval(normalSlotRule, TimeSpan.FromMinutes(1));
    TimeSpan quietUrgentWait = backoffEbay.GetAdaptiveSlotInterval(urgentSlotRule, TimeSpan.FromMinutes(1));
    backoffEbay.RecordSlotActivity("ebaycat:170083", hadNewItems: true);
    TimeSpan resetWait = backoffEbay.GetAdaptiveSlotInterval(normalSlotRule, TimeSpan.FromMinutes(1));
    Check("EbaySource backs off quiet slots (up to 240s normal / 120s urgent) and resets when new items arrive",
        baseWait.TotalSeconds == 60 &&
        quietNormalWait.TotalSeconds == 240 &&
        quietUrgentWait.TotalSeconds == 120 &&
        resetWait.TotalSeconds == 60);

    // 16.4 Telegram long-polling timeout=20 & instant urgent alert + caption/text edit
    List<(string Method, string Body)> tgCalls = new List<(string, string)>();
    HttpClient tgMockClient = new HttpClient(new MockHandler(async req =>
    {
        string method = req.RequestUri!.AbsolutePath.Split('/').Last();
        string body = req.Content != null ? await req.Content.ReadAsStringAsync() : "";
        tgCalls.Add((method, body));
        string respJson = method == "getUpdates"
            ? """{"ok":true,"result":[]}"""
            : """{"ok":true,"result":{"message_id":777}}""";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(respJson, Encoding.UTF8, "application/json")
        };
    }));
    Telegram mockTg = new Telegram(tgMockClient, "FAKE_TOK", "12345");
    await mockTg.GetUpdatesJson(100, timeoutSeconds: 20);
    Listing urgentPhotoAd = new Listing
    {
        Id = "m999",
        Source = "Marktplaats",
        Title = "RTX 4070 Super",
        Price = 390,
        PriceText = "€ 390",
        City = "Utrecht",
        Photo = "https://img.example/gpu.jpg",
        Link = "/v/m999",
        MatchedSearch = "rtx 4070"
    };
    string pendingBody = Telegram.BuildListingMessageBody(urgentPhotoAd, "URGENT", dutch: false, aiPending: true);
    var sentPhoto = await mockTg.SendListingDetailed(urgentPhotoAd, night: false, "URGENT", isWatched: false, dutch: false, aiPending: true);
    urgentPhotoAd.AiVerdict = "MISMATCH";
    urgentPhotoAd.AiReason = "[BOX] Only empty box";
    string mismatchBody = Telegram.BuildListingMessageBody(urgentPhotoAd, "URGENT", dutch: false, aiPending: false);
    await mockTg.EditListingMessage(sentPhoto.MessageId, sentPhoto.IsPhoto, urgentPhotoAd, "URGENT", isWatched: false, dutch: false);

    Listing urgentTextAd = new Listing
    {
        Id = "m1000",
        Source = "Marktplaats",
        Title = "Ryzen 7 5800X3D",
        Price = 150,
        PriceText = "€ 150",
        City = "Utrecht",
        Photo = "",
        Link = "/v/m1000",
        MatchedSearch = "5800x3d"
    };
    var sentText = await mockTg.SendListingDetailed(urgentTextAd, night: false, "URGENT", isWatched: false, dutch: false, aiPending: true);
    urgentTextAd.AiVerdict = "BUY";
    urgentTextAd.AiReason = "Great price";
    await mockTg.EditListingMessage(sentText.MessageId, sentText.IsPhoto, urgentTextAd, "URGENT", isWatched: false, dutch: false);

    Check("Telegram long-poll sends timeout=20 and EditListingMessage routes photo->editMessageCaption & text->editMessageText",
        tgCalls.Any(c => c.Method == "getUpdates" && c.Body.Contains("timeout=20") && c.Body.Contains("offset=100")) &&
        pendingBody.Contains("Grading with AI") &&
        mismatchBody.Contains("AI MISMATCH") &&
        sentPhoto.MessageId == 777 && sentPhoto.IsPhoto &&
        tgCalls.Any(c => c.Method == "editMessageCaption" && c.Body.Contains("message_id=777")) &&
        sentText.MessageId == 777 && !sentText.IsPhoto &&
        tgCalls.Any(c => c.Method == "editMessageText" && c.Body.Contains("message_id=777")));

    // 16.5 AdaptiveHtmlExtractor self-healing across JSON-LD, structural similarity, and meta tags
    string adaptiveDir = Path.Combine(simDir, "adaptive_test");
    AdaptiveHtmlExtractor.Init(adaptiveDir);
    string origHtml = """<html><body><div data-collapsable="description">Prima werkende RTX 3080 met originele doos en bon.</div></body></html>""";
    string primaryExtracted = AdaptiveHtmlExtractor.ExtractDescriptionAdaptive(
        "testsite",
        origHtml,
        h => h.Contains("data-collapsable=\"description\"") ? "Prima werkende RTX 3080 met originele doos en bon." : "",
        out bool recPrimary);

    string ldHtml = """<html><head><script type="application/ld+json">{"@type":"Product","description":"Recovered from JSON-LD description cleanly","offers":{"price":"249.50"}}</script></head><body><div class="new-abc">short</div></body></html>""";
    string ldRecovered = AdaptiveHtmlExtractor.ExtractDescriptionAdaptive("testsite", ldHtml, _ => "", out bool recLd);
    double ldPrice = AdaptiveHtmlExtractor.ExtractPriceFromJsonLd(ldHtml);

    string simHtml = """<html><body><div class="header-nav">Menu items</div><div class="ad-omschrijving-v2" itemprop="description">Nette Nintendo Switch OLED inclusief dock en twee controllers.</div></body></html>""";
    string simRecovered = AdaptiveHtmlExtractor.ExtractDescriptionAdaptive("testsite", simHtml, _ => "", out bool recSim);

    string metaHtml = """<html><head><meta property="og:description" content="Fallback description recovered from OpenGraph meta tag."></head><body><span>x</span></body></html>""";
    string metaRecovered = AdaptiveHtmlExtractor.ExtractDescriptionAdaptive("testsite", metaHtml, _ => "", out bool recMeta);

    Check("AdaptiveHtmlExtractor remembers fingerprints and recovers descriptions via JSON-LD, similarity, and meta tags",
        !recPrimary && primaryExtracted.Contains("RTX 3080") &&
        File.Exists(Path.Combine(adaptiveDir, "parser_fingerprints.json")) &&
        recLd && ldRecovered.Contains("JSON-LD") && Math.Abs(ldPrice - 249.50) < 0.01 &&
        recSim && simRecovered.Contains("Nintendo Switch OLED") &&
        recMeta && metaRecovered.Contains("OpenGraph"));

    // 16.6 ParserHealthMonitor silent-breakage detection & 12h rate limit
    ParserHealthMonitor healthMon = new ParserHealthMonitor(adaptiveDir);
    string bigBrokenHtml = "<html><div data-testid=\"new-card-v2\">" + new string('x', 12000) + "</div></html>";
    string? a1 = healthMon.RecordParse("TestSite", 200, 500, 0, "small");
    string? a2 = healthMon.RecordParse("TestSite", 200, bigBrokenHtml.Length, 0, bigBrokenHtml);
    string? a3 = healthMon.RecordParse("TestSite", 200, bigBrokenHtml.Length, 0, bigBrokenHtml);
    string? a4 = healthMon.RecordParse("TestSite", 200, bigBrokenHtml.Length, 0, bigBrokenHtml); // 3rd consecutive >=10KB -> ALARM!
    string? a5 = healthMon.RecordParse("TestSite", 200, bigBrokenHtml.Length, 0, bigBrokenHtml); // Rate-limited within 12h
    int degradedBeforeReset = healthMon.GetDegradedSources().Count;
    healthMon.RecordParse("TestSite", 200, bigBrokenHtml.Length, 12);
    int degradedAfterReset = healthMon.GetDegradedSources().Count;
    Check("ParserHealthMonitor alarms on 3rd consecutive >=10KB empty HTTP 200, rate-limits duplicates, and resets on recovery",
        a1 == null && a2 == null && a3 == null &&
        a4 != null && a4.Contains("Parser alarm") &&
        a5 == null &&
        File.Exists(Path.Combine(adaptiveDir, "parser_alerts", "testsite_latest.txt")) &&
        degradedBeforeReset == 1 && degradedAfterReset == 0);

    // 16.7 DomainThrottler latency-aware AutoThrottle & per-domain cooldown isolation
    DomainThrottler throttler = new DomainThrottler();
    throttler.Configure("SiteA", minDelayMs: 500, maxDelayMs: 10000, initialDelayMs: 1000);
    throttler.Configure("SiteB", minDelayMs: 500, maxDelayMs: 10000, initialDelayMs: 1000);
    for (int i = 0; i < 6; i++) throttler.RecordSuccess("SiteA", 120);
    int fastDelayA = throttler.GetDelayMs("SiteA");
    for (int i = 0; i < 12; i++) throttler.RecordSuccess("SiteA", 4000);
    int spikedDelayA = throttler.GetDelayMs("SiteA");
    throttler.RecordFailure("SiteA", 429);
    Check("DomainThrottler speeds up when fast, slows on latency spikes, and isolates cooldowns per domain",
        fastDelayA < 1000 && spikedDelayA > fastDelayA &&
        throttler.IsCoolingDown("SiteA") && !throttler.IsCoolingDown("SiteB") &&
        throttler.GetStatusWarnings().Any(w => w.Contains("SiteA")));

    // 16.8 IListingSource plugin interface + Coolblue & Vinted adaptive fallbacks
    IListingSource[] allSources =
    {
        new EbaySource("id", "sec"),
        new VintedSource(),
        new CoolblueSource(),
        new TweedehandsSource(),
        new TweakersSource()
    };
    BotSettings allOnSettings = new BotSettings
    {
        EnableEbay = true, EnableVinted = true, EnableCoolblue = true, EnableTweedehands = true, EnableTweakers = true
    };
    string cbFallbackHtml = """
    <html><head><script type="application/ld+json">
    {"@type":"ItemList","itemListElement":[{"productID":"945123","name":"LG UltraGear 27 OLED","url":"https://www.coolblue.nl/product/945123","offers":{"price":"429.00"}}]}
    </script></head><body><div class="new-layout-no-old-links"></div></body></html>
    """;
    List<Listing> cbFallbackAds = CoolblueSource.ParseHtml(cbFallbackHtml);

    string vintedFallbackHtml = """
    <html><body><script>window.__DATA__ = {"items":[{"id":5544332211,"title":"Nintendo Switch OLED Wit","price":{"amount":"165.00"},"country_iso_code":"NL"}]};</script></body></html>
    """;
    List<Listing> vintedFallbackAds = VintedSource.ParseHtml(vintedFallbackHtml);

    Check("All 5 sources implement IListingSource and Coolblue/Vinted recover via adaptive fallbacks when markup changes",
        allSources.All(s => !string.IsNullOrWhiteSpace(s.Name) && s.IsEnabledFor(allOnSettings) && !string.IsNullOrWhiteSpace(s.HealthSummary)) &&
        allSources[0].HealthSummary.Contains("safe") &&
        cbFallbackAds.Count == 1 && cbFallbackAds[0].Title == "LG UltraGear 27 OLED" && Math.Abs(cbFallbackAds[0].Price - 429.0) < 0.01 &&
        cbFallbackAds[0].UsedFallbackParse &&
        vintedFallbackAds.Count == 1 && vintedFallbackAds[0].Id == "vinted-5544332211" &&
        Math.Abs(vintedFallbackAds[0].Price - 165.0) < 0.01 && vintedFallbackAds[0].CountryCode == "NL" &&
        vintedFallbackAds[0].UsedFallbackParse);

    // 16.9 Fallback-parse safety: tag alerts, suppress fake SUPER DEAL / PRICE ERROR, notify once per 24h per site
    Listing fallbackSteal = new Listing
    {
        Id = "cb-ld-999",
        Source = "Coolblue Tweedekans",
        Title = "RTX 4080 Super",
        Price = 100,
        OldPrice = 1000,
        TypicalPrice = 900,
        TypicalCount = 15,
        PriceText = "€100",
        City = "Coolblue NL",
        Link = "https://www.coolblue.nl/product/999",
        MatchedSearch = "rtx 4080",
        UsedFallbackParse = true,
        FallbackParseNote = "JSON-LD fallback"
    };
    string fbAlertEn = Telegram.BuildListingMessageBody(fallbackSteal, "", dutch: false);
    string fbAlertNl = Telegram.BuildListingMessageBody(fallbackSteal, "", dutch: true);
    List<string> notifiedMessages = new List<string>();
    TaskCompletionSource<bool> bothNotifiedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    AdaptiveHtmlExtractor.Init(adaptiveDir);
    AdaptiveHtmlExtractor.OnFallbackUsed = msg =>
    {
        lock (notifiedMessages)
        {
            notifiedMessages.Add(msg);
            if (notifiedMessages.Count >= 2)
            {
                bothNotifiedTcs.TrySetResult(true);
            }
        }
        return Task.CompletedTask;
    };
    bool firstFire = AdaptiveHtmlExtractor.NotifyFallbackUsed("Coolblue Tweedekans", "JSON-LD ItemList");
    bool secondFireSameSite = AdaptiveHtmlExtractor.NotifyFallbackUsed("Coolblue Tweedekans", "JSON-LD ItemList");
    bool firstFireOtherSite = AdaptiveHtmlExtractor.NotifyFallbackUsed("Vinted", "embedded SSR JSON");
    await Task.WhenAny(bothNotifiedTcs.Task, Task.Delay(2000));
    AdaptiveHtmlExtractor.OnFallbackUsed = null;
    bool gotCoolblueNotice;
    bool gotVintedNotice;
    lock (notifiedMessages)
    {
        gotCoolblueNotice = notifiedMessages.Any(m => m.Contains("Coolblue Tweedekans"));
        gotVintedNotice = notifiedMessages.Any(m => m.Contains("Vinted"));
    }
    Check("Fallback-parsed alerts suppress SUPER DEAL / PRICE ERROR, display warning tag, and notify once per site",
        !Filters.IsSuperDeal(fallbackSteal) &&
        !CoolblueSource.IsPriceErrorDeal(fallbackSteal, 800) &&
        fbAlertEn.Contains("Fallback parse") && !fbAlertEn.Contains("Great deal") &&
        fbAlertNl.Contains("Fallback-parse") &&
        firstFire && !secondFireSameSite && firstFireOtherSite &&
        gotCoolblueNotice && gotVintedNotice);

    // 16.10 Dedicated Telegram pollClient isolates getUpdates from outbound menu/alert calls
    int outboundHits = 0;
    int pollHits = 0;
    HttpClient outClient = new HttpClient(new MockHandler(_ =>
    {
        outboundHits++;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"result":{"message_id":1}}""", Encoding.UTF8, "application/json")
        });
    }));
    HttpClient dedicatedPoll = new HttpClient(new MockHandler(_ =>
    {
        pollHits++;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"result":[]}""", Encoding.UTF8, "application/json")
        });
    }));
    Telegram splitTg = new Telegram(outClient, "TOK", "123");
    splitTg.SetPollClient(dedicatedPoll);
    await splitTg.GetUpdatesJson(10, 5);
    await splitTg.SendText("hello");
    Check("Telegram.SetPollClient routes getUpdates only to pollClient and outbound calls only to client",
        pollHits == 1 && outboundHits == 1);

    Console.WriteLine("\n=== 17. Single-Lane Marktplaats Limiter, Smart Category Timing, Alert Age & AI 300/day ===");

    // 17.1 Hard-403 RequestLimiter: ~600/h default, halves for rest of day, slow recovery after >=3 clean hours on next day
    RequestLimiter hardLim = new RequestLimiter(600);
    DateTime blockTimeUtc = new DateTime(2026, 12, 5, 22, 30, 0, DateTimeKind.Utc); // 23:30 CET
    hardLim.Blocked(403, blockTimeUtc);
    int afterBlockDelay = hardLim.DelayMs;
    hardLim.Success(blockTimeUtc.AddMinutes(20)); // Same day (23:50 CET) -> MUST stay halved
    int sameDayDelay = hardLim.DelayMs;
    hardLim.Success(blockTimeUtc.AddHours(2)); // Next day (01:30 CET) but only 2h clean (<3h) -> MUST stay halved
    int tooSoonNextDayDelay = hardLim.DelayMs;
    hardLim.Success(blockTimeUtc.AddHours(4)); // Next day & 4h clean -> steps down 15% (12000 -> 10200)
    int firstStepDelay = hardLim.DelayMs;
    hardLim.Success(blockTimeUtc.AddHours(4).AddMinutes(10)); // Same hour -> MUST NOT step twice
    int sameHourDelay = hardLim.DelayMs;
    hardLim.Success(blockTimeUtc.AddHours(5).AddMinutes(1)); // Another clean hour -> steps down again
    int secondStepDelay = hardLim.DelayMs;
    for (int h = 6; h <= 20; h++) hardLim.Success(blockTimeUtc.AddHours(h)); // Never faster than configured ceiling
    Check("RequestLimiter halves rate on 403 for rest of day, recovers slowly after >=3 clean hours, never exceeds cap",
        hardLim.MinDelayMs == 6000 &&
        afterBlockDelay == 12000 &&
        sameDayDelay == 12000 &&
        tooSoonNextDayDelay == 12000 &&
        firstStepDelay == 10200 &&
        sameHourDelay == 10200 &&
        secondStepDelay < firstStepDelay &&
        hardLim.DelayMs == 6000);

    // 17.2 Single-lane serialization: two concurrent callers never overlap
    RequestLimiter laneLim = new RequestLimiter(1200); // 3s spacing ceiling; first acquires immediately, second waits
    int inFlight = 0;
    int maxConcurrent = 0;
    RequestLimiter fastTestLane = new RequestLimiter(1200);
    Task laneT1 = Task.Run(async () =>
    {
        using (await fastTestLane.AcquireSingleLaneAsync())
        {
            int cur = Interlocked.Increment(ref inFlight);
            maxConcurrent = Math.Max(maxConcurrent, cur);
            await Task.Delay(50);
            Interlocked.Decrement(ref inFlight);
        }
    });
    Task laneT2 = Task.Run(async () =>
    {
        await Task.Delay(10);
        using (await fastTestLane.AcquireSingleLaneAsync())
        {
            int cur = Interlocked.Increment(ref inFlight);
            maxConcurrent = Math.Max(maxConcurrent, cur);
            await Task.Delay(20);
            Interlocked.Decrement(ref inFlight);
        }
    });
    await Task.WhenAll(laneT1, laneT2);
    Check("RequestLimiter.AcquireSingleLaneAsync guarantees strictly 1 Marktplaats request in flight at a time",
        maxConcurrent == 1 && laneLim.MinDelayMs == 3000);

    // 17.3 Smart category timing (limit=30 normal ads only, gentle quiet backoff 60->80->120s for urgent, ~2m night for urgent)
    FirehoseBucket gpuBucket = new FirehoseBucket("322/353", "322", 353, IsHotSubCategory: true);
    FirehoseBucket quietBucket = new FirehoseBucket("504/123", "504", 123, IsHotSubCategory: false);
    double gpuUrgentQuiet = SearchScheduler.ComputeFirehoseWaitSeconds(gpuBucket, hasUrgentRule: true, isNight: false, quietFirstRun: false, normalNewCount: 0, normalTotalCount: 22, previousWaitSeconds: 60, out bool ov1);
    double gpuUrgentQuietCap = SearchScheduler.ComputeFirehoseWaitSeconds(gpuBucket, hasUrgentRule: true, isNight: false, quietFirstRun: false, normalNewCount: 0, normalTotalCount: 22, previousWaitSeconds: 110, out _);
    double gpuUrgentActiveSnap = SearchScheduler.ComputeFirehoseWaitSeconds(gpuBucket, hasUrgentRule: true, isNight: false, quietFirstRun: false, normalNewCount: 1, normalTotalCount: 22, previousWaitSeconds: 120, out _);
    double gpuUrgentNight = SearchScheduler.ComputeFirehoseWaitSeconds(gpuBucket, hasUrgentRule: true, isNight: true, quietFirstRun: false, normalNewCount: 0, normalTotalCount: 22, previousWaitSeconds: 60, out bool ov2);
    double gpuUrgentOverflow = SearchScheduler.ComputeFirehoseWaitSeconds(gpuBucket, hasUrgentRule: true, isNight: false, quietFirstRun: false, normalNewCount: 22, normalTotalCount: 22, previousWaitSeconds: 60, out bool ov3);
    double gpuNormalQuiet = SearchScheduler.ComputeFirehoseWaitSeconds(gpuBucket, hasUrgentRule: false, isNight: false, quietFirstRun: false, normalNewCount: 0, normalTotalCount: 22, previousWaitSeconds: 150, out bool ov4);
    double slowDay = SearchScheduler.ComputeFirehoseWaitSeconds(gpuBucket, hasUrgentRule: false, isNight: false, quietFirstRun: false, normalNewCount: 1, normalTotalCount: 22, previousWaitSeconds: 180, out bool ov5, allSlow: true);
    double quietNight = SearchScheduler.ComputeFirehoseWaitSeconds(quietBucket, hasUrgentRule: false, isNight: true, quietFirstRun: false, normalNewCount: 0, normalTotalCount: 20, previousWaitSeconds: 90, out bool ov6);
    Check("SearchScheduler.ComputeFirehoseWaitSeconds ramps urgent quiet buckets gently (60->80->120s), snaps back on activity, and keeps 2m night",
        gpuUrgentQuiet == 80 && !ov1 &&
        gpuUrgentQuietCap == 120 &&
        gpuUrgentActiveSnap == 60 &&
        gpuUrgentNight == 120 && !ov2 &&
        ov3 && gpuUrgentOverflow == 30 &&
        gpuNormalQuiet == 180 && !ov4 &&
        slowDay == 180 && !ov5 &&
        quietNight == 480 && !ov6);

    // 17.4 Alert age formatting + BotSettings defaults (AiDailyLimit=300, MarktplaatsMaxRequestsPerHour=720)
    DateTime refNow = new DateTime(2026, 12, 5, 16, 0, 0);
    Listing freshAd = new Listing { Title = "RTX 4070", Price = 350, PriceText = "€350", City = "Utrecht", Link = "/v/m1", MatchedSearch = "rtx 4070", PostedAt = refNow.AddSeconds(-20) };
    Listing minAd = new Listing { PostedAt = refNow.AddMinutes(-7) };
    Listing hourAd = new Listing { PostedAt = refNow.AddMinutes(-135) };
    Listing fallbackDateAd = new Listing { Date = "Vandaag" };
    Listing noDateAd = new Listing();
    string freshBody = Telegram.BuildListingMessageBody(freshAd, "", dutch: false);
    BotSettings defaultSettings = new BotSettings();
    Check("Telegram.FormatAlertAge formats <1m / X min / Xh Ym / fallback cleanly and BotSettings defaults AiDailyLimit=300",
        Telegram.FormatAlertAge(freshAd, false, refNow) == "posted <1 min ago" &&
        Telegram.FormatAlertAge(minAd, false, refNow) == "posted 7 min ago" &&
        Telegram.FormatAlertAge(minAd, true, refNow) == "7 min geleden geplaatst" &&
        Telegram.FormatAlertAge(hourAd, false, refNow) == "posted 2h 15m ago" &&
        Telegram.FormatAlertAge(fallbackDateAd, false, refNow) == "posted: Vandaag" &&
        Telegram.FormatAlertAge(noDateAd, false, refNow) == "posted: just spotted" &&
        freshBody.Contains("⏱️") &&
        defaultSettings.AiDailyLimit == 300 &&
        defaultSettings.MarktplaatsMaxRequestsPerHour == 720);

    Console.WriteLine("\n=== 18. l2CategoryIds, Subcategory Drift Check, 3 Tiers, /searchstats 14d, Budget Warnings & 2h Alert Age ===");

    // 18.1 MarktplaatsUrlParser supports l2CategoryIds (plural)
    bool parsedPluralL2 = MarktplaatsUrlParser.TryParse(
        "https://www.marktplaats.nl/lrp/api/search?query=rtx+3070&l1CategoryId=322&l2CategoryIds=353,343&PriceCentsTo=18000",
        out ParsedMarktplaatsUrl? pluralUrl, out _);
    Check("MarktplaatsUrlParser reads l2CategoryIds (plural) cleanly",
        parsedPluralL2 && pluralUrl != null && pluralUrl.Category == "322" && pluralUrl.SubCategory == 353 && pluralUrl.MaxPrice == 180);

    // 18.2 Subcategory drift self-check (>50% wrong category triggers rate-limited alarm and clears on recovery)
    ParserHealthMonitor driftMon = new ParserHealthMonitor(adaptiveDir);
    List<Listing> cleanBatch = Enumerable.Range(1, 10).Select(i => new Listing { Id = $"m{i}", CategoryId = i <= 8 ? 353 : 343 }).ToList();
    List<Listing> driftedBatch = Enumerable.Range(1, 10).Select(i => new Listing { Id = $"m{i}", CategoryId = i <= 3 ? 353 : 343 }).ToList();
    string? driftClean = driftMon.CheckSubcategoryMatch("322/353", 353, cleanBatch);
    string? driftAlarm = driftMon.CheckSubcategoryMatch("322/353", 353, driftedBatch);
    string? driftDup = driftMon.CheckSubcategoryMatch("322/353", 353, driftedBatch);
    bool driftDegraded = driftMon.GetDegradedSources().Any(s => s.Contains("322/353") && s.Contains("API drift"));
    driftMon.CheckSubcategoryMatch("322/353", 353, cleanBatch);
    bool driftRecovered = !driftMon.GetDegradedSources().Any(s => s.Contains("322/353"));
    Check("ParserHealthMonitor.CheckSubcategoryMatch alarms when >50% ads have wrong category and resets on clean batch",
        driftClean == null &&
        driftAlarm != null && driftAlarm.Contains("7/10") &&
        driftDup == null &&
        driftDegraded && driftRecovered);

    // 18.3 Three tiers (urgent, normal, slow) across SearchList, SearchScheduler, and EbaySource
    string tierDir = Path.Combine(simDir, "tier_test");
    Directory.CreateDirectory(tierDir);
    SearchList tierList = new SearchList(tierDir);
    string addSlowMsg = tierList.Add("vintage synth;120;31;defect;slow");
    SearchList tierReloaded = new SearchList(tierDir);
    tierReloaded.Load();
    tierReloaded.TryGetRule("vintage synth|31", out SearchRule? loadedSlow);
    SearchScheduler tierSched = new SearchScheduler();
    tierSched.Done("slow_item", foundNew: false, urgent: false, night: false, quiet: true, coveredByFirehose: false, slow: true);
    tierSched.Done("slow_fh", foundNew: false, urgent: false, night: false, quiet: false, coveredByFirehose: true, slow: true);
    int slowDirectSec = tierSched.SecondsUntil("slow_item");
    int slowFhSec = tierSched.SecondsUntil("slow_fh");
    EbaySource tierEbay = new EbaySource("id", "sec");
    TimeSpan ebaySlowWait = tierEbay.GetAdaptiveSlotInterval(new SearchRule { Query = "ebaycat:170083", Slow = true }, TimeSpan.FromMinutes(1));
    List<SearchRule> ebayTierRules = new List<SearchRule>
    {
        new SearchRule { Query = "slow item", Slow = true },
        new SearchRule { Query = "normal item" },
        new SearchRule { Query = "urgent item", Urgent = true }
    };
    string firstPick = tierEbay.PickNextQueryForTest(ebayTierRules, TimeSpan.FromMinutes(1));
    string secondPick = tierEbay.PickNextQueryForTest(ebayTierRules, TimeSpan.FromMinutes(1));
    string thirdPick = tierEbay.PickNextQueryForTest(ebayTierRules, TimeSpan.FromMinutes(1));
    Check("Three tiers (urgent/normal/slow) round-trip on disk and schedule properly in Marktplaats & eBay",
        addSlowMsg.Contains("slow") &&
        loadedSlow != null && loadedSlow.Slow && !loadedSlow.Urgent && loadedSlow.Tier == "slow" &&
        slowDirectSec >= 700 && slowDirectSec <= 1150 &&
        slowFhSec >= 11400 && slowFhSec <= 17400 &&
        ebaySlowWait.TotalSeconds == 180 &&
        firstPick == "urgent item" && secondPick == "normal item" && thirdPick == "slow item");

    // 18.4 /searchstats 14-day silent detection + 2-hour recent alert age window
    SearchStats sStats = new SearchStats(tierDir);
    DateTime nowRef = new DateTime(2026, 12, 6, 20, 0, 0);
    DateTime nowUtcRef = new DateTime(2026, 12, 6, 19, 0, 0, DateTimeKind.Utc);
    List<SearchRule> statRules = new List<SearchRule>
    {
        new SearchRule { Id = 1, Query = "active gpu", MaxPrice = 200, Category = "322", SubCategory = 353 },
        new SearchRule { Id = 2, Query = "stale monitor", MaxPrice = 80, Category = "322", SubCategory = 326 },
        new SearchRule { Id = 3, Query = "never alerted", MaxPrice = 50, Category = "322" }
    };
    sStats.RecordSent("active gpu|322/353", 180, nowRef.AddDays(-2));
    sStats.RecordSent("stale monitor|322/326", 65, nowRef.AddDays(-20));
    sStats.RecordCheck("never alerted|322", nowRef.AddDays(-16));
    for (int i = 0; i < 11; i++) sStats.RecordCheck("never alerted|322", nowRef.AddHours(-i));
    List<QuietSearchInfo> quietList = sStats.GetQuietSearches(statRules, silentDays: 14, nowOverride: nowRef);

    // Record old (6h ago) slow alerts vs fresh (30m ago) fast alerts -> 2h window only sees the fresh ones!
    sStats.RecordAlertSpeed("Marktplaats", 25.0, nowUtcRef.AddHours(-6));
    sStats.RecordAlertSpeed("Marktplaats", 30.0, nowUtcRef.AddHours(-5));
    sStats.RecordAlertSpeed("Marktplaats", 1.5, nowUtcRef.AddMinutes(-45));
    sStats.RecordAlertSpeed("Marktplaats", 2.0, nowUtcRef.AddMinutes(-15));
    var recent2h = sStats.GetRecentSourceSpeedMedians(TimeSpan.FromHours(2), nowUtcRef);
    var allTime = sStats.GetSourceSpeedMedians();
    Check("SearchStats detects 14d+ silent searches for /searchstats and computes 2h alert age window separately",
        quietList.Count == 2 &&
        quietList[0].Rule.Query == "never alerted" && quietList[0].NeverSent &&
        quietList[1].Rule.Query == "stale monitor" && quietList[1].SilentDays == 20 &&
        !quietList.Any(q => q.Rule.Query == "active gpu") &&
        recent2h.ContainsKey("Marktplaats") && recent2h["Marktplaats"].Samples == 2 && recent2h["Marktplaats"].MedianMin <= 2.0 &&
        allTime["Marktplaats"].Samples == 4);

    // 18.5 Budget warning when adding searches (euro /budget + request-rate budget)
    owner.Settings.BudgetEuros = 100;
    owner.Settings.FastCategoryMode = true;
    SearchRule priceyNoSub = new SearchRule { Query = "macbook pro m3", MaxPrice = 450, Category = "322", SubCategory = 0 };
    string budgetWarnText = owner.Commands!.AppendAddBudgetWarning(priceyNoSub, "✅ Added: macbook pro m3 (max €450)");
    owner.Settings.BudgetEuros = 0;
    int estHourly = SearchScheduler.EstimateHourlyMarktplaatsRequests(fhRules, fastCategoryMode: true);
    Check("CommandHandler.AppendAddBudgetWarning warns on over-/budget max price and missing-subcategory request cost",
        budgetWarnText.Contains("Over /budget") &&
        budgetWarnText.Contains("Request budget") &&
        budgetWarnText.Contains("no subcategory") &&
        estHourly > 0);

    // 18.6 Blind-bucket auto-detection (e.g. Monitors 322/336 returning 30/30 DAGTOPPERs) + immediate wake-up + recovery
    BlindBucketTracker blindMon = new BlindBucketTracker();
    bool b1 = blindMon.RecordBatch("322/336", normalAdsCount: 0, totalAdsCount: 30, out bool new1, out _);
    bool b2 = blindMon.RecordBatch("322/336", normalAdsCount: 1, totalAdsCount: 30, out bool new2, out _);
    bool b3 = blindMon.RecordBatch("322/336", normalAdsCount: 0, totalAdsCount: 30, out bool new3, out _); // 3rd consecutive -> BLIND
    bool b4 = blindMon.RecordBatch("322/336", normalAdsCount: 0, totalAdsCount: 30, out bool new4, out _); // already blind -> no duplicate new flag
    List<SearchRule> monitorAndGpuRules = new List<SearchRule>
    {
        new SearchRule { Query = "oled monitor", Category = "322", SubCategory = 336, Urgent = true },
        new SearchRule { Query = "lg ultragear", Category = "322", SubCategory = 336 },
        new SearchRule { Query = "samsung odyssey", Category = "322", SubCategory = 336 },
        new SearchRule { Query = "rtx 4070", Category = "322", SubCategory = 353 },
        new SearchRule { Query = "rtx 4080", Category = "322", SubCategory = 353 },
        new SearchRule { Query = "rx 7800 xt", Category = "322", SubCategory = 353 }
    };
    HashSet<string> coveredAfterBlind = SearchScheduler.GetCoveredFeedKeys(monitorAndGpuRules, 3, blindMon.GetBlindFeedKeys());
    SearchScheduler wakeSched = new SearchScheduler();
    wakeSched.Done("oled monitor|322/336", foundNew: false, urgent: true, night: false, quiet: false, coveredByFirehose: true);
    int sleepingSec = wakeSched.SecondsUntil("oled monitor|322/336");
    wakeSched.WakeUpSearches(new[] { "oled monitor|322/336" });
    int wokenSec = wakeSched.SecondsUntil("oled monitor|322/336");
    string blindSummary = string.Join(", ", blindMon.GetBlindSummaries());
    bool afterRecover = blindMon.RecordBatch("322/336", normalAdsCount: 12, totalAdsCount: 30, out _, out bool recBlind);
    Check("BlindBucketTracker marks 3x <3-normal-ad buckets blind, wakes up searches onto normal schedule, and recovers",
        !b1 && !new1 && !b2 && !new2 &&
        b3 && new3 && b4 && !new4 &&
        !SearchScheduler.IsCoveredByFirehose(monitorAndGpuRules[0], coveredAfterBlind, true) &&
        SearchScheduler.IsCoveredByFirehose(monitorAndGpuRules[3], coveredAfterBlind, true) &&
        sleepingSec > 1000 && wokenSec == 0 &&
        blindSummary.Contains("322/336 (0/30 normal)") &&
        !afterRecover && recBlind);

    Console.WriteLine("\n=== 19. Resilient SearchList, Speed Editor, Bonus Detector, eBay Auctions, Cars Menu & Bug Fixes ===");

    // 19.1 Resilient SearchList.Load() skips invalid lines, collects warnings, and loads the rest
    string badLineDir = Path.Combine(simDir, "resilient_searches");
    Directory.CreateDirectory(badLineDir);
    File.WriteAllText(Path.Combine(badLineDir, "searches.txt"),
        "rtx 4070;300;322/353;;urgent\n" +
        "broken line missing price\n" +
        "ddr5 32gb;75;322/331;;invalidflag\n" +
        "ps5 slim;250;356/2954;;slow\n");
    SearchList resList = new SearchList(badLineDir);
    string resLoadErr = resList.Load();
    List<string> resWarnings = resList.ConsumeLoadWarnings();
    Check("SearchList.Load skips invalid lines, loads valid rules, and collects line-numbered warnings",
        resLoadErr == "" &&
        resList.Count == 2 &&
        resList.TryGetRule("rtx 4070|322/353", out _) &&
        resList.TryGetRule("ps5 slim|356/2954", out _) &&
        resWarnings.Count == 2 &&
        resWarnings[0].Contains("Line 2") &&
        resWarnings[1].Contains("Line 3") &&
        resList.ConsumeLoadWarnings().Count == 0);

    // 19.2 Telegram Edit Speed buttons (espd/sspd) on existing search
    owner.SearchList.Add("speed edit test;150;322");
    owner.SearchList.TryGetRule("speed edit test|322", out SearchRule? speedRule);
    await owner.Commands!.HandleCallback("cb-sspd1", 10, $"sspd:{speedRule!.Id}:urgent:0");
    owner.SearchList.TryGetRule("speed edit test|322", out SearchRule? afterUrgent);
    bool nowUrgent = afterUrgent != null && afterUrgent.Urgent && !afterUrgent.Slow;
    await owner.Commands!.HandleCallback("cb-sspd2", 10, $"sspd:{speedRule.Id}:slow:0");
    owner.SearchList.TryGetRule("speed edit test|322", out SearchRule? afterSlow);
    bool nowSlow = afterSlow != null && !afterSlow.Urgent && afterSlow.Slow;
    await owner.Commands!.HandleCallback("cb-sspd3", 10, $"sspd:{speedRule.Id}:normal:0");
    owner.SearchList.TryGetRule("speed edit test|322", out SearchRule? afterNormal);
    bool nowNormal = afterNormal != null && !afterNormal.Urgent && !afterNormal.Slow;
    owner.SearchList.Remove("speed edit test|322", out _);
    Check("Telegram sspd callback switches existing search between Urgent, Slow, and Normal directly",
        nowUrgent && nowSlow && nowNormal);

    // 19.3 Bonus detector (valuable vs small extras, stock cooler skip, hidden-bonus page fetch eligibility) + Telegram 🎁 Bonus line
    string bonusMobo = Filters.FindBundleBonus("13600KF, gratis moederbord erbij", "i5 13600k", out bool moboBoost);
    string bonusMoboRam = Filters.FindBundleBonus("Ryzen 5 5600 inclusief moederbord en 16gb ram", "ryzen 5 5600", out bool moboRamBoost);
    string bonusPs5Small = Filters.FindBundleBonus("PS5 disc met 2 controllers en 3 games", "ps5", out bool ps5Boost);
    string bonusXboxSmall = Filters.FindBundleBonus("Xbox Series X met controller en kabels", "xbox series x", out bool xboxBoost);
    string bonusStockCooler = Filters.FindBundleBonus("5600 met originele Wraith koeler in doos", "ryzen 5 5600", out bool stockCoolerBoost);
    string bonusAftermarketCooler = Filters.FindBundleBonus("i7-12700k, Noctua koeler erbij", "i7 12700k", out bool coolerBoost);
    string bonusNegated = Filters.FindBundleBonus("Ryzen 5 5600 zonder koeler en geen moederbord", "ryzen 5 5600", out bool negBoost);
    string bonusCliche = Filters.FindBundleBonus("PS5 cadeau gekregen, gratis verzending, doos erbij", "ps5", out _);
    string bonusPcSpecs = Filters.FindBundleBonus("Game PC met 16GB RAM, voeding en moederbord", "game pc", out _);
    string bonusBody = Telegram.BuildListingMessageBody(new Listing
    {
        Title = "Ryzen 5 5600",
        Price = 140,
        PriceText = "€140",
        City = "Utrecht",
        Link = "/v/m1",
        MatchedSearch = "ryzen 5 5600",
        BonusInfo = "moederbord erbij"
    }, "", dutch: false);
    RequestLimiter bonusCapLim = new RequestLimiter(600);
    DateTime bonusT0 = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
    bool first20Ok = Enumerable.Range(0, 20).All(_ => bonusCapLim.TryConsumeBonusPageBudget(20, bonusT0));
    bool twentyFirstBlocked = !bonusCapLim.TryConsumeBonusPageBudget(20, bonusT0.AddMinutes(30));
    bool recoveredAfterHour = bonusCapLim.TryConsumeBonusPageBudget(20, bonusT0.AddMinutes(61));
    Check("Filters.FindBundleBonus boosts only valuable extras, skips stock/Wraith coolers, and scopes speculative fetches to CPU/mobo + 20/h cap",
        bonusMobo == "moederbord erbij" && moboBoost &&
        bonusMoboRam.Contains("moederbord") && bonusMoboRam.Contains("ram") && moboRamBoost &&
        bonusPs5Small.Contains("controller") && bonusPs5Small.Contains("games") && !ps5Boost &&
        bonusXboxSmall == "controller erbij" && !xboxBoost &&
        bonusStockCooler == "" && !stockCoolerBoost &&
        bonusAftermarketCooler == "koeler erbij" && !coolerBoost &&
        bonusNegated == "" && !negBoost &&
        bonusCliche == "" &&
        bonusPcSpecs == "" &&
        Filters.CanHaveHiddenValuableBonus(new SearchRule { Query = "i5 13600k", Category = "322", SubCategory = 343 }) &&
        Filters.CanHaveHiddenValuableBonus(new SearchRule { Query = "b550 moederbord", Category = "322" }) &&
        !Filters.CanHaveHiddenValuableBonus(new SearchRule { Query = "rx 6700 xt", Category = "322", SubCategory = 353 }) &&
        !Filters.CanHaveHiddenValuableBonus(new SearchRule { Query = "ps5", Category = "356", SubCategory = 2954 }) &&
        !Filters.CanHaveHiddenValuableBonus(new SearchRule { Query = "game pc", Category = "322" }) &&
        first20Ok && twentyFirstBlocked && recoveredAfterHour &&
        bonusBody.Contains("🎁") && bonusBody.Contains("moederbord erbij"));

    // 19.4 eBay Auctions-only mode: SearchList flag, fetch slots, URL, JSON parse, Telegram display & 10m reminder
    string aucAddRes = sl.Add("rtx 3080;250;322/353;;auction=4");
    sl.TryGetRule("rtx 3080|322/353", out SearchRule? aucRule);
    List<SearchRule> mixedEbayRules = new List<SearchRule>
    {
        new SearchRule { Query = "rtx 3070", MaxPrice = 200, Category = "322", SubCategory = 353, Ebay = true },
        new SearchRule { Query = "rtx 3080", MaxPrice = 250, Category = "322", SubCategory = 353, Ebay = true, EbayAuction = true, EbayAuctionHours = 4 },
        new SearchRule { Query = "epyc", MaxPrice = 300, Category = "322", Ebay = true, EbayAuction = true }
    };
    List<SearchRule> mixedSlots = EbaySource.BuildFetchSlots(mixedEbayRules);
    SearchRule? aucCatSlot = mixedSlots.FirstOrDefault(s => s.Query == "ebayauccat:27386");
    SearchRule? aucQuerySlot = mixedSlots.FirstOrDefault(s => s.Query == "ebayauc:epyc");
    string aucUrl = EbaySource.BuildSearchRequestUrl(aucCatSlot!, new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc));
    string ebayAuctionJson = """
    {
      "itemSummaries": [
        {
          "itemId": "v1|987654321|0",
          "title": "MSI RTX 3080 Gaming X Trio 10GB",
          "buyingOptions": [ "AUCTION" ],
          "currentBidPrice": { "value": "195.00", "currency": "EUR" },
          "bidCount": 7,
          "itemEndDate": "2026-12-08T15:30:00Z",
          "shippingOptions": [ { "shippingCost": { "value": "15.00", "currency": "EUR" } } ],
          "condition": "Used",
          "itemWebUrl": "https://www.ebay.de/itm/987654321",
          "itemLocation": { "city": "Hamburg", "country": "DE" }
        }
      ]
    }
    """;
    List<Listing> parsedAuctions = EbaySource.ParseBrowseJson(ebayAuctionJson);
    string aucAlertHtml = parsedAuctions.Count == 1
        ? Telegram.BuildListingMessageBody(parsedAuctions[0], "", dutch: false)
        : "";
    EbaySource remEbay = new EbaySource("id", "sec");
    DateTime aucT0 = new DateTime(2026, 12, 8, 14, 0, 0, DateTimeKind.Utc);
    remEbay.TrackAuctionReminder("100", parsedAuctions[0], utcNowOverride: aucT0);
    int dueTooEarly = remEbay.PopDueAuctionReminders(aucT0.AddMinutes(30), leadMinutes: 10).Count;
    List<EbayAuctionReminder> dueAt9Min = remEbay.PopDueAuctionReminders(new DateTime(2026, 12, 8, 15, 21, 0, DateTimeKind.Utc), leadMinutes: 10);
    int dueSecondPop = remEbay.PopDueAuctionReminders(new DateTime(2026, 12, 8, 15, 25, 0, DateTimeKind.Utc), leadMinutes: 10).Count;
    sl.Remove("rtx 3080|322/353", out _);
    Check("eBay auctions-only mode parses auction flag, isolates slots, builds AUCTION/itemEndDate URL, parses bid+endDate, and triggers 10m reminder once",
        aucAddRes.StartsWith("✅") && aucRule != null && aucRule.Ebay && aucRule.EbayAuction && aucRule.EbayAuctionHours == 4 &&
        mixedSlots.Count == 3 && aucCatSlot != null && aucQuerySlot != null &&
        EbaySource.SlotCoversRule("ebayauccat:27386", mixedEbayRules[1]) &&
        !EbaySource.SlotCoversRule("ebayauccat:27386", mixedEbayRules[0]) &&
        !EbaySource.SlotCoversRule("ebaycat:27386", mixedEbayRules[1]) &&
        aucUrl.Contains("AUCTION") && aucUrl.Contains("itemEndDate") && aucUrl.Contains("sort=endingSoonest") &&
        parsedAuctions.Count == 1 && parsedAuctions[0].IsAuction && parsedAuctions[0].BidCount == 7 &&
        Math.Abs(parsedAuctions[0].Price - 210.0) < 0.01 &&
        parsedAuctions[0].AuctionEndsAtUtc == new DateTime(2026, 12, 8, 15, 30, 0, DateTimeKind.Utc) &&
        aucAlertHtml.Contains("eBay.de Auction") && aucAlertHtml.Contains("Ends at") &&
        dueTooEarly == 0 && dueAt9Min.Count == 1 && dueAt9Min[0].ListingId == "ebay-987654321" && dueSecondPop == 0);

    // 19.5 Car settings menu (/cars) creates and edits car searches purely via buttons
    await owner.Commands!.HandleCallback("cb-c1", 20, "car:new");
    await owner.Commands!.HandleCallback("cb-c2", 20, "car:setbrand:toyota");
    await owner.Commands!.HandleCallback("cb-c3", 20, "car:setprice:7500");
    await owner.Commands!.HandleCallback("cb-c4", 20, "car:setkm:150000");
    await owner.Commands!.HandleCallback("cb-c5", 20, "car:setyear:2015");
    await owner.Commands!.HandleCallback("cb-c6", 20, "car:setfuel:benzine");
    await owner.Commands!.HandleCallback("cb-c7", 20, "car:setgear:automaat");
    await owner.Commands!.HandleCallback("cb-c8", 20, "car:save");
    owner.SearchList.TryGetRule("toyota|91", out SearchRule? createdCar);
    bool carCreatedOk = createdCar != null && createdCar.Category == "91" && createdCar.MaxPrice == 7500 &&
                        createdCar.MaxMileage == 150000 && createdCar.MinYear == 2015 &&
                        createdCar.Fuel == "benzine" && createdCar.Gearbox == "automaat" &&
                        createdCar.RequireApk && createdCar.RequireNap;
    await owner.Commands!.HandleCallback("cb-c9", 20, $"car:edit:{createdCar!.Id}");
    await owner.Commands!.HandleCallback("cb-c10", 20, "car:apk"); // toggle OFF
    await owner.Commands!.HandleCallback("cb-c11", 20, "car:setkm:120000");
    owner.SearchList.TryGetRule("toyota|91", out SearchRule? editedCar);
    bool carEditedOk = editedCar != null && !editedCar.RequireApk && editedCar.MaxMileage == 120000;
    owner.SearchList.Remove("toyota|91", out _);
    Check("Telegram /cars menu creates and edits car searches (brand, price, km, year, fuel, gearbox, APK/NAP) via buttons",
        carCreatedOk && carEditedOk);

    // 19.6 Review bug fixes: RDW word boundaries, Vinted escaped RSC JSON & FR-Belgium safety, CHECK SELLER badge, short-title repost, fast EventLog lookup, live limiter update
    string rdwNokia = RdwLookup.CheckTitleAgainstRdw("Nokia telefoon te koop", "KIA", "PICANTO");
    string rdwBmwOnVw = RdwLookup.CheckTitleAgainstRdw("BMW 320i 1.4 TSI", "VOLKSWAGEN", "GOLF 1.4 TSI");
    string vintedEscapedCountry = VintedSource.ParseItemCountryFromHtml("\\\"country_iso_code\\\":\\\"BE\\\"");
    string checkSellerBody = Telegram.BuildListingMessageBody(new Listing
    {
        Title = "RTX 4090",
        Price = 400,
        TypicalPrice = 1500,
        TypicalCount = 15,
        PriceText = "€400",
        City = "Utrecht",
        Link = "/v/m9",
        MatchedSearch = "rtx 4090",
        SellerName = "Jan",
        SellerVerified = true,
        SellerYears = 0,
        SellerReviewCount = 0
    }, "⚠️ CHECK SELLER", dutch: false);
    hist.Remember(new Listing { Id = "m8801", Title = "DDR5 32GB", SellerName = "Scam1", CategoryId = 331, Price = 55 }, "ddr5 32gb|322/331");
    hist.SetPhotoHash("m8801", "d:1010202030304040");
    Listing fastShortNoPhoto = new Listing { Id = "m8802", Title = "ddr5  32gb", SellerName = "Scam2", CategoryId = 331, Price = 50 };
    HistoryEntry? shortNoEvidence = hist.FindRepost(fastShortNoPhoto, out _, out _);
    Listing fastShortRepost = new Listing { Id = "m8803", Title = "ddr5  32gb", SellerName = "Scam2", CategoryId = 331, Price = 50, PhotoHash = "d:1010202030304040" };
    HistoryEntry? shortRepostMatch = hist.FindRepost(fastShortRepost, out _, out bool shortCross);
    EventLog.Write("sent", new { id = "fast-lookup-1", source = "Vinted", search = "ps5", title = "PS5 Slim", price = 240.0, category = 356 });
    var fastFound = EventLog.FindRecentSent("fast-lookup-1");
    var rateResp = await webClient.PostAsync("/api/settings",
        new StringContent("""{"settings":{"marktplaatsMaxRequestsPerHour":450}}""", Encoding.UTF8, "application/json"));
    Check("All review fixes verified (RDW boundaries, Vinted RSC JSON + BE-French, CHECK SELLER suppresses Great deal, generic repost requires photo/desc, fast EventLog, live limiter)",
        rdwNokia != "" && rdwBmwOnVw != "" &&
        vintedEscapedCountry == "BE" &&
        !VintedSource.IsDefinitelyNonNlBeLanguage("FR") && VintedSource.IsDefinitelyNonNlBeLanguage("ES") &&
        !checkSellerBody.Contains("Great deal") && !checkSellerBody.Contains("🚨 ⚠️") && checkSellerBody.Contains("0 reviews") &&
        !Filters.IsScamHeavyCategory(new Listing { Title = "LG Monitor 27", CategoryId = 336 }, new SearchRule { Query = "monitor", Category = "322", SubCategory = 336 }) &&
        Filters.IsScamHeavyCategory(new Listing { Title = "DDR5 32GB", CategoryId = 331 }, new SearchRule { Query = "ddr5 32gb", Category = "322", SubCategory = 331 }) &&
        shortNoEvidence == null && shortRepostMatch?.Id == "m8801" && shortCross &&
        fastFound != null && fastFound.Value.Title == "PS5 Slim" && fastFound.Value.Search == "ps5" &&
        rateResp.IsSuccessStatusCode && lim.MaxRequestsPerHourCeiling == 450);

    Console.WriteLine("\n=== 20. Zero-403 Speed Refinements (Root Grouping, Tier Priority, Hourly Request Breakdown) ===");

    // 20.1 Root-word grouping collapses blind-bucket & uncovered searches into shared limit=30 slots, and splits back if blind
    HashSet<string> blindSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "356/2954", "322/336" };
    List<SearchRule> groupInput = new List<SearchRule>
    {
        new SearchRule { Query = "ps5", Category = "356", SubCategory = 2954, Urgent = true },
        new SearchRule { Query = "ps5 defect", Category = "356", SubCategory = 2954, Defect = true },
        new SearchRule { Query = "ps5 slim", Category = "356", SubCategory = 2954 },
        new SearchRule { Query = "monitor geen beeld", Category = "322", SubCategory = 336 },
        new SearchRule { Query = "monitor gaat niet aan", Category = "322", SubCategory = 336 },
        new SearchRule { Query = "defect monitor", Category = "322", SubCategory = 336 },
        new SearchRule { Query = "rtx 3070", Category = "322", SubCategory = 353, Urgent = true },
        new SearchRule { Query = "rtx 4070", Category = "322", SubCategory = 353 }
    };
    List<KeywordFetchSlot> groupedSlots = SearchScheduler.PlanKeywordSlots(groupInput, fastCategoryMode: true, hotSubCategoryThreshold: 2, blindFeedKeys: blindSet);
    KeywordFetchSlot? ps5Slot = groupedSlots.FirstOrDefault(s => s.FetchQuery == "ps5");
    KeywordFetchSlot? monSlot = groupedSlots.FirstOrDefault(s => s.FetchQuery == "monitor");
    HashSet<string> blindWithGroup = new HashSet<string>(blindSet, StringComparer.OrdinalIgnoreCase) { "grp:322/336:monitor" };
    List<KeywordFetchSlot> splitSlots = SearchScheduler.PlanKeywordSlots(groupInput, fastCategoryMode: true, hotSubCategoryThreshold: 2, blindFeedKeys: blindWithGroup);
    Check("SearchScheduler.PlanKeywordSlots groups blind-bucket PS5/Monitor searches into 1 slot each, keeps healthy L2 separate, and splits blind groups",
        groupedSlots.Count == 4 && // 1 ps5 group (3 rules) + 1 monitor group (3 rules) + 2 healthy-firehose backup slots (322/353)
        ps5Slot != null && ps5Slot.IsGrouped && ps5Slot.Rules.Count == 3 && ps5Slot.Urgent && !ps5Slot.CoveredByFirehose &&
        monSlot != null && monSlot.IsGrouped && monSlot.Rules.Count == 3 && !monSlot.Urgent &&
        groupedSlots.Count(s => s.CoveredByFirehose) == 2 &&
        splitSlots.Count == 6 && !splitSlots.Any(s => s.SlotKey == "grp:322/336:monitor"));

    // 20.2 Tier-prioritized NextDueSlot puts Urgent 2:1 ahead of Normal and Slow last
    SearchScheduler prioSched = new SearchScheduler();
    List<KeywordFetchSlot> prioSlots = new List<KeywordFetchSlot>
    {
        new KeywordFetchSlot("slow1", "synth", "31", 0, new[] { new SearchRule { Query = "synth", Slow = true } }, Urgent: false, Slow: true, CoveredByFirehose: false),
        new KeywordFetchSlot("norm1", "ddr4", "322", 0, new[] { new SearchRule { Query = "ddr4" } }, Urgent: false, Slow: false, CoveredByFirehose: false),
        new KeywordFetchSlot("urg1", "ps5", "356", 2954, new[] { new SearchRule { Query = "ps5", Urgent = true } }, Urgent: true, Slow: false, CoveredByFirehose: false),
        new KeywordFetchSlot("urg2", "rtx", "322", 353, new[] { new SearchRule { Query = "rtx", Urgent = true } }, Urgent: true, Slow: false, CoveredByFirehose: false)
    };
    List<string> prioOrder = new List<string>();
    for (int i = 0; i < 4; i++)
    {
        KeywordFetchSlot? pickedSlot = prioSched.NextDueSlot(prioSlots);
        if (pickedSlot == null) break;
        prioOrder.Add(pickedSlot.SlotKey);
        prioSched.Done(pickedSlot.SlotKey, foundNew: false, pickedSlot.Urgent, night: false, quiet: false, coveredByFirehose: false, slow: pickedSlot.Slow);
    }
    Check("SearchScheduler.NextDueSlot prioritizes Urgent 2:1 over Normal and runs Slow last",
        prioOrder.Count == 4 &&
        prioOrder[0].StartsWith("urg") && prioOrder[1].StartsWith("urg") &&
        prioOrder[2] == "norm1" && prioOrder[3] == "slow1");

    // 20.3 RequestLimiter hourly breakdown tracks firehose, keyword, and detail counts accurately
    RequestLimiter bdLim = new RequestLimiter(600);
    bdLim.LogRequest("firehose");
    bdLim.LogRequest("firehose");
    bdLim.LogRequest("keyword");
    bdLim.LogRequest("detail");
    var bd = bdLim.GetHourlyBreakdown();
    Check("RequestLimiter.GetHourlyBreakdown reports rolling 1h counts per request kind",
        bd.GetValueOrDefault("firehose") == 2 && bd.GetValueOrDefault("keyword") == 1 && bd.GetValueOrDefault("detail") == 1);

    // 20.4 Marktplaats PriceCents:0:max filter (1.5x only for CPU/mobo/GPU; 1.0x for desktops, MacBooks, monitors, consoles, cars)
    int ps5BucketMax = SearchScheduler.ComputeApiMaxPriceEuros(new[]
    {
        (new SearchRule { Query = "ps5 defect", MaxPrice = 180, Category = "356", SubCategory = 2954 }, 180),
        (new SearchRule { Query = "ps5", MaxPrice = 450, Category = "356", SubCategory = 2954 }, 450)
    });
    int cpuBucketMax = SearchScheduler.ComputeApiMaxPriceEuros(new[]
    {
        (new SearchRule { Query = "ryzen 5 5600", MaxPrice = 100, Category = "322", SubCategory = 343 }, 100),
        (new SearchRule { Query = "i5 13600k", MaxPrice = 200, Category = "322", SubCategory = 343 }, 200)
    });
    int gpuBucketMax = SearchScheduler.ComputeApiMaxPriceEuros(new[]
    {
        (new SearchRule { Query = "rtx 3070", MaxPrice = 200, Category = "322", SubCategory = 353 }, 200)
    });
    int desktopBucketMax = SearchScheduler.ComputeApiMaxPriceEuros(new[]
    {
        (new SearchRule { Query = "gaming pc", MaxPrice = 600, Category = "322", SubCategory = 328 }, 600)
    });
    int macbookBucketMax = SearchScheduler.ComputeApiMaxPriceEuros(new[]
    {
        (new SearchRule { Query = "macbook air m1", MaxPrice = 320, Category = "322", SubCategory = 325 }, 320)
    });
    int laptopBucketMax = SearchScheduler.ComputeApiMaxPriceEuros(new[]
    {
        (new SearchRule { Query = "legion rtx", MaxPrice = 500, Category = "322", SubCategory = 339 }, 500),
        (new SearchRule { Query = "xps 15", MaxPrice = 650, Category = "322", SubCategory = 339 }, 650)
    });
    int monitorBucketMax = SearchScheduler.ComputeApiMaxPriceEuros(new[]
    {
        (new SearchRule { Query = "oled monitor", MaxPrice = 250, Category = "322", SubCategory = 336 }, 250)
    });
    int carRuleMax = SearchScheduler.ComputeApiMaxPriceEuros(new[]
    {
        (new SearchRule { Query = "vw golf", MaxPrice = 5000, Category = "91" }, 5000)
    });
    int freeRuleMax = SearchScheduler.ComputeApiMaxPriceEuros(new[]
    {
        (new SearchRule { Query = "gratis bureau", MaxPrice = 0, Category = "504" }, 0)
    });
    Check("SearchScheduler builds PriceCents:0:max correctly (1.5x CPU/mobo/GPU; 1x desktops, laptops, MacBooks, monitors, consoles, cars)",
        ps5BucketMax == 450 &&
        SearchScheduler.BuildPriceRangeQueryParam(ps5BucketMax) == "&attributeRanges[]=PriceCents:0:45000" &&
        cpuBucketMax == 300 &&
        SearchScheduler.BuildPriceRangeQueryParam(cpuBucketMax) == "&attributeRanges[]=PriceCents:0:30000" &&
        gpuBucketMax == 300 &&
        desktopBucketMax == 600 &&
        macbookBucketMax == 320 &&
        laptopBucketMax == 650 &&
        monitorBucketMax == 250 &&
        carRuleMax == 5000 &&
        SearchScheduler.BuildPriceRangeQueryParam(carRuleMax) == "&attributeRanges[]=PriceCents:0:500000" &&
        freeRuleMax == 0 &&
        SearchScheduler.BuildPriceRangeQueryParam(freeRuleMax) == "&attributeRanges[]=PriceCents:0:0");

    // 20.5 Hybrid eBay Auction+BIN parsing & per-rule auction=N window enforcement
    string hybridEbayJson = """
    {
      "itemSummaries": [
        {
          "itemId": "v1|555666777|0",
          "title": "RTX 4070 Founders Edition",
          "buyingOptions": [ "FIXED_PRICE", "AUCTION" ],
          "price": { "value": "450.00", "currency": "EUR" },
          "currentBidPrice": { "value": "12.50", "currency": "EUR" },
          "bidCount": 3,
          "itemEndDate": "2026-12-08T22:00:00Z",
          "shippingOptions": [ { "shippingCost": { "value": "10.00", "currency": "EUR" } } ],
          "itemWebUrl": "https://www.ebay.de/itm/555666777",
          "itemLocation": { "city": "Berlin", "country": "DE" }
        }
      ]
    }
    """;
    List<Listing> hybridAsBin = EbaySource.ParseBrowseJson(hybridEbayJson, auctionMode: false);
    List<Listing> hybridAsAuction = EbaySource.ParseBrowseJson(hybridEbayJson, auctionMode: true);
    SearchRule binRule = new SearchRule { Query = "rtx 4070", Ebay = true, EbayAuction = false };
    SearchRule shortAucRule = new SearchRule { Query = "rtx 4070", Ebay = true, EbayAuction = true, EbayAuctionHours = 2 };
    SearchRule longAucRule = new SearchRule { Query = "rtx 4070", Ebay = true, EbayAuction = true, EbayAuctionHours = 12 };
    DateTime hybridNowUtc = new DateTime(2026, 12, 8, 14, 0, 0, DateTimeKind.Utc); // 8h before 22:00Z
    Check("EbaySource parses hybrid AUCTION+BIN at BIN price for BIN slots, enforces strict mode isolation, and enforces per-rule auction=N window",
        hybridAsBin.Count == 1 && !hybridAsBin[0].IsAuction && Math.Abs(hybridAsBin[0].Price - 460.0) < 0.01 &&
        hybridAsAuction.Count == 1 && hybridAsAuction[0].IsAuction && Math.Abs(hybridAsAuction[0].Price - 22.50) < 0.01 &&
        EbaySource.MatchesRuleModeAndWindow(hybridAsBin[0], binRule, hybridNowUtc) &&
        !EbaySource.MatchesRuleModeAndWindow(hybridAsAuction[0], binRule, hybridNowUtc) &&
        !EbaySource.MatchesRuleModeAndWindow(hybridAsBin[0], shortAucRule, hybridNowUtc) &&
        !EbaySource.MatchesRuleModeAndWindow(hybridAsAuction[0], shortAucRule, hybridNowUtc) &&
        EbaySource.MatchesRuleModeAndWindow(hybridAsAuction[0], longAucRule, hybridNowUtc));

    // 20.6 BlindBucketTracker auto-expiry (grouped slots recover after 6h) & PruneToKeys removes stale entries
    BlindBucketTracker expTracker = new BlindBucketTracker();
    DateTime blindT0 = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    for (int i = 0; i < 3; i++)
    {
        expTracker.RecordBatch("grp:322/336:monitor", 0, 30, out _, out _, autoExpireAfter: TimeSpan.FromHours(6), utcNowOverride: blindT0);
        expTracker.RecordBatch("322/336", 0, 30, out _, out _, utcNowOverride: blindT0);
    }
    bool blindAtStart = expTracker.IsBlind("grp:322/336:monitor", blindT0.AddHours(1)) &&
                        expTracker.IsBlind("322/336", blindT0.AddHours(1));
    bool grpExpiredAfter6h = !expTracker.IsBlind("grp:322/336:monitor", blindT0.AddHours(6).AddMinutes(1)) &&
                             expTracker.IsBlind("322/336", blindT0.AddHours(6).AddMinutes(1));
    int prunedCount = expTracker.PruneToKeys(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "322/353" });
    Check("BlindBucketTracker auto-expires grouped slots after cooldown while keeping firehose buckets blind, and PruneToKeys drops removed keys",
        blindAtStart && grpExpiredAfter6h && prunedCount == 2 && expTracker.GetBlindSummaries(blindT0.AddHours(7)).Count == 0);

    // 20.7 ListingHistory.GetUncappedSurveyStats counts only uncapped non-accessory samples and returns newest timestamp
    ListingHistory surveyHist = new ListingHistory(simDir);
    surveyHist.Remember(new Listing { Id = "sv-1", Title = "RTX 3070 8GB", Price = 260, CategoryId = 353 }, "rtx 3070|322/353", uncapped: true);
    surveyHist.Remember(new Listing { Id = "sv-2", Title = "RTX 3070 8GB Gaming", Price = 280, CategoryId = 353 }, "rtx 3070|322/353", uncapped: true);
    surveyHist.Remember(new Listing { Id = "sv-3", Title = "RTX 3070 8GB Capped", Price = 180, CategoryId = 353 }, "rtx 3070|322/353", uncapped: false);
    surveyHist.Remember(new Listing { Id = "sv-4", Title = "RTX 3070 voedingskabel", Price = 20, CategoryId = 353 }, "rtx 3070|322/353", uncapped: true);
    surveyHist.GetUncappedSurveyStats("rtx 3070|322/353", 353, out int surveySamples, out DateTime surveyNewest);
    surveyHist.GetUncappedSurveyStats("unknown-search|322/353", 353, out int zeroSamples, out DateTime zeroNewest);
    Check("ListingHistory.GetUncappedSurveyStats counts only uncapped non-accessory samples and tracks newest timestamp",
        surveySamples == 2 && surveyNewest > DateTime.MinValue && zeroSamples == 0 && zeroNewest == DateTime.MinValue);

    Console.WriteLine("\n=== 21. Deep Audit Regression Tests (Waves 1-6) ===");

    // 21.1 FindOldCpu never false-positives RTX 4070 / 3060 / 512GB / 750W / 2024 on PC searches
    Check("FindOldCpu ignores RTX 4070/3060, 512GB SSD, 750W PSU, and 2024 year on PC searches",
        Filters.FindOldCpu(new Listing { Title = "Game PC i7 4070Ti 512GB SSD 750W" }, "game pc") == "" &&
        Filters.FindOldCpu(new Listing { Title = "Laptop i5 2024 16GB" }, "laptop") == "" &&
        Filters.FindOldCpu(new Listing { Title = "Desktop PC i5-4590 8GB" }, "pc") != "");

    // 21.2 FindCarFilters: Peugeot 2008 not misread as year 2008; elektrische ramen not misread as EV; hybrid stays hybrid
    Listing peugeotAd = new Listing { Title = "Peugeot 2008 1.2 Benzine 2018 met elektrische ramen", CategoryId = 91, CarMileageKm = 90000 };
    SearchRule benzCarRule = new SearchRule { Query = "peugeot", Category = "91", MinYear = 2016, Fuel = "benzine" };
    string peugeotSkip = Filters.CheckCarFilters(peugeotAd, benzCarRule);
    Check("CheckCarFilters ignores Peugeot 2008 model number as year and 'elektrische ramen' as EV fuel",
        peugeotSkip == "" && peugeotAd.CarYear == 2018 && peugeotAd.CarFuel == "Benzine");

    // 21.3 CommandHandler.TryParseEuro & NormalizeCommand edge cases
    Check("CommandHandler.TryParseEuro parses EU/US formats cleanly and rejects garbage/negative",
        CommandHandler.TryParseEuro("€ 1.250,50", out double euVal) && Math.Abs(euVal - 1250.50) < 0.01 &&
        CommandHandler.TryParseEuro("85", out double simpleVal) && Math.Abs(simpleVal - 85.0) < 0.01 &&
        !CommandHandler.TryParseEuro("-20", out _) &&
        !CommandHandler.TryParseEuro("NaN", out _) &&
        CommandHandler.NormalizeCommand("/menu@MyMarktplaatsBot extra") == "/menu extra");

    // 21.4 FlipTracker.FormatSignedEuro never prints '-€0' and MarkSold reports previousSellPrice on re-sell
    FlipTracker ftReg = new FlipTracker(Path.Combine(simDir, "flip_reg"));
    FlipItem fItem = ftReg.AddPurchase("Test GPU", 100);
    FlipItem? sold1 = ftReg.MarkSold($"#{fItem.Id}", 150, out double? prevSell1);
    FlipItem? sold2 = ftReg.MarkSold($"#{fItem.Id}", 160, out double? prevSell2);
    Check("FlipTracker.FormatSignedEuro avoids '-€0' and MarkSold tracks previousSellPrice for budget delta",
        FlipTracker.FormatSignedEuro(-0.001) == "+€0" &&
        sold1 != null && prevSell1 == null && sold2 != null && prevSell2 == 150);

    // 21.5 SearchStats.GetQuietSearches doesn't falsely flag brand-new searches with <14 days tracked
    SearchStats brandNewStats = new SearchStats(Path.Combine(simDir, "new_stats"));
    DateTime bnNow = new DateTime(2026, 12, 11, 12, 0, 0);
    List<SearchRule> bnRules = new List<SearchRule> { new SearchRule { Id = 1, Query = "fresh rule", MaxPrice = 100, Category = "322" } };
    for (int i = 0; i < 15; i++) brandNewStats.RecordCheck("fresh rule|322", bnNow.AddHours(-2));
    Check("SearchStats.GetQuietSearches does not flag newly added searches (<14d tracked) as 14d silent",
        brandNewStats.GetQuietSearches(bnRules, silentDays: 14, nowOverride: bnNow).Count == 0);

    // 21.6 FindAccessoryWord handles "iPhone 14 Plus hoesje" (skip) and "Switch incl. hoes" (keep)
    Check("FindAccessoryWord catches 'iPhone 14 Plus hoesje' & 'B&O kabel' while keeping 'Switch incl. hoes'",
        Filters.FindAccessoryWord("iPhone 14 Plus hoesje zwart", "iphone") == "hoes" &&
        Filters.FindAccessoryWord("B&O kabel 2m", "beoplay") == "kabel" &&
        Filters.FindAccessoryWord("Switch incl. hoes", "switch") == "");

    Console.WriteLine("\n=== 22. New Features (#2 Variant Split, #4 maxBuy, #8b Repair €, #9 Battery %, #10 Stock Photo, #12 Checklists, #13 Silent MAYBE, eBay Auction Guard) ===");

    // 22.1 #2 Model/chip split: MacBook Intel Air NEVER inherits M1/M2/M3 Pro typical price!
    VariantInfo? vIntelAir = VariantClassifier.Extract("MacBook Air 2018 Intel i5 8GB", "macbook");
    VariantInfo? vIntelNegM1 = VariantClassifier.Extract("MacBook Air 2019 i5", "macbook", "Intel model, geen M1 chip");
    VariantInfo? vIntelM2Ssd = VariantClassifier.Extract("MacBook Pro 2015 i5", "macbook", "met nieuwe M2 SSD en M2 2280 adapter");
    VariantInfo? vDescM2Chip = VariantClassifier.Extract("MacBook Air 13 inch", "macbook", "Met Apple M2 chip en 16GB RAM");
    VariantInfo? vA2918 = VariantClassifier.Extract("MacBook Pro A2918 512GB", "macbook");
    VariantInfo? vM1Air = VariantClassifier.Extract("Apple MacBook Air M1 256GB", "macbook");
    VariantInfo? vM2Air16 = VariantClassifier.Extract("MacBook Air M2 16GB 2022", "macbook");
    VariantInfo? vM1ProLaptop = VariantClassifier.Extract("MacBook Pro 13 inch M1 2020", "macbook");
    VariantInfo? vM1ProChip = VariantClassifier.Extract("MacBook Pro 14 inch M1 Pro 16GB", "macbook");
    VariantInfo? vSwitchOled = VariantClassifier.Extract("Nintendo Switch OLED Wit", "switch");
    VariantInfo? vSwitchLite = VariantClassifier.Extract("Nintendo Switch Lite Grijs", "switch");
    VariantInfo? vSwitchNegOled = VariantClassifier.Extract("Nintendo Switch v2 (geen OLED)", "switch");
    VariantInfo? vPs5Digital = VariantClassifier.Extract("PlayStation 5 Digital Edition", "ps5");
    VariantInfo? vPs5ProNeg = VariantClassifier.Extract("PS5 Slim Disc (geen Pro)", "ps5");
    VariantInfo? vRtx4070 = VariantClassifier.Extract("MSI RTX 4070 Ventus 2X", "rtx 4070");
    VariantInfo? vRtx4070TiS = VariantClassifier.Extract("ASUS RTX 4070 Ti Super 16GB", "rtx 4070");
    VariantInfo? vRam32 = VariantClassifier.Extract("Corsair Vengeance 2x16GB DDR5 6000", "ddr5");
    Check("#2 VariantClassifier accurately splits MacBook chips (with negation & M2 SSD guard), Switch, PS5, GPUs & RAM",
        vIntelAir?.Key == "mac-air-intel" && vIntelNegM1?.Key == "mac-air-intel" &&
        vIntelM2Ssd?.Key == "mac-pro-intel" && vDescM2Chip?.Key == "mac-air-m2" &&
        vA2918?.Key == "mac-pro-m3" && vA2918.Label == "MacBook Pro 14\" M3" &&
        vM1Air?.Key == "mac-air-m1" && vM1Air.Label == "MacBook Air M1" &&
        vM2Air16?.Key == "mac-air-m2" &&
        vM1ProLaptop?.Key == "mac-pro-m1" && vM1ProLaptop.Label == "MacBook Pro M1" &&
        vM1ProChip?.Key == "mac-pro-m1-pro" && vM1ProChip.Label == "MacBook Pro M1 Pro" &&
        vSwitchOled?.Key == "switch-oled" && vSwitchLite?.Key == "switch-lite" && vSwitchNegOled?.Key == "switch-std" &&
        vPs5Digital?.Key == "ps5-digital" && vPs5ProNeg?.Key == "ps5-slim-disc" &&
        vRtx4070?.Key == "gpu-rtx-4070" && vRtx4070TiS?.Key == "gpu-rtx-4070-ti-super" &&
        vRam32?.Key == "ram-ddr5-32gb");

    ListingHistory macHist = new ListingHistory(Path.Combine(simDir, "mac_split"));
    // Add 10 M1 Airs at €550 and only 2 Intel Airs at €180 -> Intel Air MUST NOT inherit €550 M1 Air median!
    for (int i = 0; i < 10; i++)
    {
        macHist.Remember(new Listing { Id = $"mac-m1-{i}", Title = $"MacBook Air M1 256GB #{i}", Price = 550, CategoryId = 325 }, "macbook|322/325", uncapped: true);
    }
    for (int i = 0; i < 2; i++)
    {
        macHist.Remember(new Listing { Id = $"mac-int-{i}", Title = $"MacBook Air 2017 Intel i5 #{i}", Price = 180, CategoryId = 325 }, "macbook|322/325", uncapped: true);
    }
    double m1Typical = macHist.TypicalPrice("macbook|322/325", 325, out int m1Cnt, null, "MacBook Air M1 8GB", "", out string m1Lbl);
    double intelTooFew = macHist.TypicalPrice("macbook|322/325", 325, out int intCntLow, null, "MacBook Air 2018 Intel i5", "", out string intLblLow);
    // Add 4 more Intel Airs (total 6 >= 5 variant threshold) -> now Intel Air gets its OWN €180 typical AND HasMixedStrictVariants flags the mixed rule!
    for (int i = 2; i < 6; i++)
    {
        macHist.Remember(new Listing { Id = $"mac-int-{i}", Title = $"MacBook Air 2018 Intel i5 #{i}", Price = 180, CategoryId = 325 }, "macbook|322/325", uncapped: true);
    }
    double intelOwnTypical = macHist.TypicalPrice("macbook|322/325", 325, out int intCntOwn, null, "MacBook Air 2018 Intel i5", "", out string intLblOwn);
    bool mixedDetected = macHist.HasMixedStrictVariants("macbook|322/325", 325, out string mixedSummary);

    // Description-derived variant cached on HistoryEntry + persisted across Save/Load + SoldTracker VariantKey caching
    macHist.Remember(new Listing { Id = "mac-desc-m1", Title = "MacBook Air 13 inch", Description = "Met Apple M1 chip 256GB", Price = 540, CategoryId = 325 }, "macbook|322/325", uncapped: true);
    macHist.Save();
    ListingHistory macHistReloaded = new ListingHistory(Path.Combine(simDir, "mac_split"));
    macHistReloaded.Load();
    HistoryEntry? reloadedDescM1 = macHistReloaded.GetById("mac-desc-m1");
    SoldTracker macSold = new SoldTracker(Path.Combine(simDir, "mac_sold"));
    DateTime soldT0 = new DateTime(2026, 12, 11, 10, 0, 0);
    macSold.ObserveBatch("cat:325", new List<Listing>
    {
        new Listing { Id = "m90000010", Title = "MacBook Air 13 inch", Description = "Apple M1 chip 8GB", Price = 520, CategoryId = 325 },
        new Listing { Id = "m90000009", Title = "MacBook Air 2018 Intel i5", Price = 175, CategoryId = 325 },
        new Listing { Id = "m90000001", Title = "MacBook Air M1", Price = 560, CategoryId = 325 }
    }, _ => "macbook|322/325", nowOverride: soldT0, uncapped: true);
    macSold.ObserveBatch("cat:325", new List<Listing>
    {
        new Listing { Id = "m90000011", Title = "MacBook Air M2", Price = 680, CategoryId = 325 },
        new Listing { Id = "m90000009", Title = "MacBook Air 2018 Intel i5", Price = 175, CategoryId = 325 },
        new Listing { Id = "m90000001", Title = "MacBook Air M1", Price = 560, CategoryId = 325 }
    }, _ => "macbook|322/325", nowOverride: soldT0.AddMinutes(15), uncapped: true);
    SoldTracker macSoldReloaded = new SoldTracker(Path.Combine(simDir, "mac_sold"));
    macSoldReloaded.Load();
    List<double> soldM1Prices = macSoldReloaded.GetRecentSoldPrices("macbook|322/325", 325, 30, uncappedOnly: true, variantKey: "mac-air-m1");
    List<double> soldIntelPrices = macSoldReloaded.GetRecentSoldPrices("macbook|322/325", 325, 30, uncappedOnly: true, variantKey: "mac-air-intel");

    Check("#2 ListingHistory & SoldTracker precompute/persist VariantKey (incl. description) and isolate MacBook Intel vs M1",
        Math.Abs(m1Typical - 550) < 1 && m1Cnt == 10 && m1Lbl == "MacBook Air M1" &&
        intelTooFew == 0 && intCntLow == 2 && intLblLow == "" &&
        Math.Abs(intelOwnTypical - 180) < 1 && intCntOwn == 6 && intLblOwn == "MacBook Air Intel" &&
        mixedDetected && mixedSummary.Contains("Intel") && mixedSummary.Contains("M1") &&
        reloadedDescM1?.VariantKey == "mac-air-m1" && reloadedDescM1.VariantStrict &&
        soldM1Prices.Count == 1 && Math.Abs(soldM1Prices[0] - 520) < 0.01 &&
        soldIntelPrices.Count == 0);

    // 22.2 #8b Repair cost in € (hints.txt 4th column + fault-group deduplication so overlapping rules never double-count)
    string costHintsDir = Path.Combine(simDir, "hints_cost");
    Directory.CreateDirectory(costHintsDir);
    RepairHints costHints = new RepairHints(costHintsDir);
    costHints.Load();
    int dualDisplayCost = costHints.EstimateRepairCost("Monitor heeft geen beeld wel geluid", out var dualMatched, out bool dualBatt);
    int multiFaultCost = costHints.EstimateRepairCost("Controller met stick drift en accu kapot", out var multiMatched, out bool multiBatt);
    int negFaultCost = costHints.EstimateRepairCost("Controller zonder stick drift, geen waterschade", out _, out _);
    // Custom 4th-column override test
    File.WriteAllText(Path.Combine(costHintsDir, "hints.txt"), "accu kapot;Bad battery;Ask?;30\nscherm defect;Bad screen;Ask?;0\n");
    costHints.Load();
    int customCost = costHints.EstimateRepairCost("Laptop accu kapot en scherm defect", out _, out bool customBatt);
    Check("#8b RepairHints parses € costs, deduplicates overlapping fault groups, and supports custom 4th-column overrides",
        dualDisplayCost == 35 && dualMatched.Count == 1 && !dualBatt &&
        multiFaultCost == 47 && multiMatched.Count == 2 && multiBatt &&
        negFaultCost == 0 &&
        customCost == 30 && customBatt);

    // 22.3 #9 Battery % extraction & <80% penalty (with false-positive guards)
    int b72 = Filters.ExtractBatteryHealthPct("iPhone 13 128GB, accu 72%, verder netjes");
    int b94 = Filters.ExtractBatteryHealthPct("MacBook Air M1 batterijconditie: 94%");
    int b78En = Filters.ExtractBatteryHealthPct("iPad Pro battery health 78%");
    int bBefore = Filters.ExtractBatteryHealthPct("iPhone 12 79% batterij");
    int bFalseGood = Filters.ExtractBatteryHealthPct("Laptop 100% goed en 100% werkend, 50% korting");
    int bFalseLimit = Filters.ExtractBatteryHealthPct("ThinkPad accu laadt op tot 80% voor langere levensduur");
    int bFalseAfter = Filters.ExtractBatteryHealthPct("Accu werkt prima 100% origineel Apple");
    double penMac = Filters.ComputeBatteryPenalty(72, new Listing { Title = "MacBook Air M1" });
    double penPhone = Filters.ComputeBatteryPenalty(75, new Listing { Title = "iPhone 13" });
    double penGood = Filters.ComputeBatteryPenalty(94, new Listing { Title = "MacBook Air M1" });
    Check("#9 Battery % extraction catches Dutch/English battery percentages, penalizes <80%, and ignores false positives",
        b72 == 72 && b94 == 94 && b78En == 78 && bBefore == 79 &&
        bFalseGood == -1 && bFalseLimit == -1 && bFalseAfter == -1 &&
        penMac == 50 && penPhone == 30 && penGood == 0);

    // 22.4 #4 Deterministic maxBuy formula & AI verdict guardrails (over line max -> SKIP, under line max -> MAYBE, never SKIP on price under line max)
    SearchRule macRule = new SearchRule { Query = "macbook", MaxPrice = 320, Category = "322", SubCategory = 325 };
    Listing overpricedMac = new Listing
    {
        Title = "MacBook Air M1 256GB accu 72%",
        Price = 340, // over line max €320 AND > maxBuy*1.25 (335) -> downgraded to SKIP
        TypicalPrice = 500,
        TypicalCount = 10,
        EstimatedShipping = 6.95,
        EstimatedRepairCost = 50,
        AiVerdict = "BUY",
        AiReason = "Good M1 MacBook"
    };
    overpricedMac.ComputedMaxBuy = Filters.ComputeMaxBuy(overpricedMac, macRule); // 500*0.65 - 50 - 6.95 = €268
    overpricedMac.EstimatedProfit = Math.Round(500 * 0.85 - 340 - 6.95 - 50); // +€28
    Filters.ApplyVerdictGuards(overpricedMac, macRule);
    Listing slightlyOverMac = overpricedMac.Clone();
    slightlyOverMac.Price = 295; // under line max €320, > maxBuy*1.05 (281.4) -> downgraded to MAYBE (never SKIP!)
    slightlyOverMac.EstimatedProfit = Math.Round(500 * 0.85 - 295 - 6.95 - 50);
    slightlyOverMac.AiVerdict = "BUY";
    slightlyOverMac.AiReason = "Looks decent";
    Filters.ApplyVerdictGuards(slightlyOverMac, macRule);
    Listing goodBuyMac = overpricedMac.Clone();
    goodBuyMac.Price = 250; // under maxBuy €268 -> stays BUY!
    goodBuyMac.EstimatedProfit = Math.Round(500 * 0.85 - 250 - 6.95 - 50);
    goodBuyMac.AiVerdict = "BUY";
    Filters.ApplyVerdictGuards(goodBuyMac, macRule);
    Check("#4 Deterministic maxBuy subtracts repair+shipping and downgrades over-maxBuy AI BUY to MAYBE/SKIP",
        Math.Abs(overpricedMac.ComputedMaxBuy - 268) < 1 &&
        overpricedMac.AiVerdict == "SKIP" && overpricedMac.AiReason.Contains("maxBuy") &&
        slightlyOverMac.AiVerdict == "MAYBE" && slightlyOverMac.AiReason.Contains("maxBuy") &&
        goodBuyMac.AiVerdict == "BUY" &&
        !Filters.IsSuperDeal(overpricedMac, macRule));

    // 22.5 #10 Stock-photo detection (white studio border Baseline JPEG + History hash reuse + AI stock_photo guard)
    byte[] studioCutoutJpeg = BuildTestBaselineJpeg(whiteBorder: true);
    byte[] realPhotoJpeg = BuildTestBaselineJpeg(whiteBorder: false);
    ImageAnalysis studioAnalysis = ImageHasher.Analyze(studioCutoutJpeg);
    ImageAnalysis realAnalysis = ImageHasher.Analyze(realPhotoJpeg);
    ListingHistory stockHist = new ListingHistory(Path.Combine(simDir, "stock_hist"));
    stockHist.Remember(new Listing { Id = "st1", Title = "Apple AirPods Pro 2 nieuw", Price = 120, CategoryId = 31 }, "airpods|31");
    stockHist.SetPhotoHash("st1", "d:1111222233334444");
    stockHist.Remember(new Listing { Id = "st2", Title = "Originele AirPods geseald", Price = 110, CategoryId = 31 }, "airpods|31");
    stockHist.SetPhotoHash("st2", "d:1111222233334444");
    int reuseCount = stockHist.CountStockPhotoReuse("d:1111222233334444", "st3", "AirPods Pro 2 USB-C");
    AiGradeResult? aiStockParsed = AiGrader.ParseGradeJson("""{"match":true,"stock_photo":true,"type":"earbuds","verdict":"BUY","reason":"Cheap price"}""");
    Listing stockAd = new Listing
    {
        Title = "AirPods Pro 2",
        Price = 80,
        TypicalPrice = 180,
        TypicalCount = 12,
        IsStockPhoto = true,
        StockPhotoWarning = studioAnalysis.StockReason,
        AiVerdict = "BUY",
        AiReason = "Cheap"
    };
    Filters.ApplyVerdictGuards(stockAd, new SearchRule { Query = "airpods pro" });
    Check("#10 Stock-photo check catches pure-white studio cutouts, reused hashes & AI stock_photo, and caps BUY->MAYBE",
        studioAnalysis.Hash.StartsWith("d:") && studioAnalysis.LooksLikeStockPhoto && studioAnalysis.WhiteBorderRatio >= 0.90 &&
        realAnalysis.Hash.StartsWith("d:") && !realAnalysis.LooksLikeStockPhoto &&
        reuseCount == 2 &&
        aiStockParsed != null && aiStockParsed.StockPhoto &&
        stockAd.AiVerdict == "MAYBE" && !Filters.IsSuperDeal(stockAd));

    // 22.6 #12 Category red-flag checklist (AirPods, NVMe, Controller vs PS5 bundle, MacBook with SSD, GPU)
    string rfAirpods = Filters.GetRedFlagChecklist(new Listing { Title = "AirPods Pro 2" }, new SearchRule { Query = "airpods" }, dutch: false);
    string rfNvme = Filters.GetRedFlagChecklist(new Listing { Title = "Samsung 990 Pro 2TB NVMe SSD" }, new SearchRule { Query = "nvme 2tb" }, dutch: false);
    string rfController = Filters.GetRedFlagChecklist(new Listing { Title = "PS5 DualSense Controller Wit" }, new SearchRule { Query = "dualsense" }, dutch: false);
    string rfPs5Bundle = Filters.GetRedFlagChecklist(new Listing { Title = "PS5 Disc Edition met 2 controllers" }, new SearchRule { Query = "ps5", Category = "356" }, dutch: false);
    string rfMacSsd = Filters.GetRedFlagChecklist(new Listing { Title = "MacBook Pro M1 512GB SSD" }, new SearchRule { Query = "macbook" }, dutch: false);
    Check("#12 Category red-flag checklists return tailored warnings without misclassifying MacBook SSD or PS5 controller bundles",
        rfAirpods.Contains("serial", StringComparison.OrdinalIgnoreCase) &&
        rfNvme.Contains("f3", StringComparison.OrdinalIgnoreCase) &&
        rfController.Contains("drift", StringComparison.OrdinalIgnoreCase) &&
        rfPs5Bundle.Contains("HDMI", StringComparison.OrdinalIgnoreCase) && !rfPs5Bundle.Contains("drift", StringComparison.OrdinalIgnoreCase) &&
        rfMacSsd.Contains("battery", StringComparison.OrdinalIgnoreCase) && !rfMacSsd.Contains("f3", StringComparison.OrdinalIgnoreCase));

    // 22.7 #13 Silent MAYBE alerts all day (while BUY / URGENT / SUPER DEAL stay loud during daytime)
    Listing maybeDayAd = new Listing { Title = "RTX 3070", Price = 180, AiVerdict = "MAYBE" };
    Listing buyDayAd = new Listing { Title = "RTX 3070", Price = 120, AiVerdict = "BUY" };
    Listing noAiDayAd = new Listing { Title = "RTX 3070", Price = 120, AiVerdict = "" };
    Check("#13 MAYBE alerts are silent all day (even with URGENT/SUPER DEAL); BUY/normal stay loud during day and silent at night",
        Telegram.ShouldSendSilently(maybeDayAd, night: false, alert: "") &&
        Telegram.ShouldSendSilently(maybeDayAd, night: false, alert: "URGENT") &&
        !Telegram.ShouldSendSilently(buyDayAd, night: false, alert: "") &&
        !Telegram.ShouldSendSilently(noAiDayAd, night: false, alert: "") &&
        Telegram.ShouldSendSilently(noAiDayAd, night: true, alert: "") &&
        !Telegram.ShouldSendSilently(buyDayAd, night: true, alert: "SUPER DEAL"));

    // 22.8 eBay auction BUY guard: €7.25 opening bid RAM NEVER gets BUY or SUPER DEAL or 'Great deal' banner
    Listing ebayAuctionRam = new Listing
    {
        Source = "eBay.de",
        IsAuction = true,
        Title = "32GB DDR5 6000MHz Corsair Vengeance",
        Price = 7.25,
        PriceText = "€7.25 (bod €1 + €6.25 verz.)",
        TypicalPrice = 95,
        TypicalCount = 15,
        AiVerdict = "BUY",
        AiReason = "Amazing €7.25 DDR5!",
        Link = "https://www.ebay.de/itm/123456"
    };
    SearchRule ramAucRule = new SearchRule { Query = "ddr5 32gb", Ebay = true, EbayAuction = true, MaxPrice = 70 };
    string aucPrompt = AiGrader.BuildPrompt(ebayAuctionRam, ramAucRule);
    Filters.ApplyVerdictGuards(ebayAuctionRam, ramAucRule);
    string aucRendered = Telegram.BuildListingMessageBody(ebayAuctionRam, "", dutch: false);
    string mpLinkKeep = Telegram.FullListingUrl(new Listing { Link = "/v/computers/m2189123456" });
    Check("eBay auctions NEVER receive BUY, SUPER DEAL, or Great deal banner; #17 Marktplaats /v/ link preserved",
        aucPrompt.Contains("AUCTION") && aucPrompt.Contains("NEVER return verdict \"BUY\"") &&
        ebayAuctionRam.AiVerdict == "MAYBE" &&
        Telegram.ShouldSendSilently(ebayAuctionRam, night: false, alert: "") &&
        !Filters.IsSuperDeal(ebayAuctionRam, ramAucRule) &&
        !aucRendered.Contains("Great deal") &&
        mpLinkKeep == "https://www.marktplaats.nl/v/computers/m2189123456");

    Console.WriteLine("\n=== 23. 11-Item Speed, Quota, Multi-User, Metrics & Pool-Split Suite ===");

    // 23.1 Item 1: Firehose overflow catch-up page (2 fake pages, page 2 matching ad alerted, DAGTOPPERs skipped, shifted dupes deduped, CatchUpIncomplete accurate, watermark updated ONLY after all pages)
    List<int> fetchedOffsets = new List<int>();
    List<(string Id, int Page)> alertedFromCatchUp = new List<(string, int)>();
    Dictionary<string, int> handledCountsById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    FirehoseCatchUpSummary cuSummary = await SearchScheduler.RunFirehoseWithCatchUpAsync(
        fetchPageAsync: offset =>
        {
            fetchedOffsets.Add(offset);
            if (offset == 0)
            {
                // Page 1: 2 old DAGTOPPERs (must be skipped!) + 6 new normal ads m2020..m2015 (all > watermark 2000 -> overflow!)
                List<Listing> p1 = new List<Listing>
                {
                    new Listing { Id = "m1500", Title = "Promoted Shop Laptop", Price = 100, IsBumped = true },
                    new Listing { Id = "m1499", Title = "Promoted Shop Laptop 2", Price = 100, IsBumped = true }
                };
                for (long id = 2020; id >= 2015; id--)
                {
                    p1.Add(new Listing { Id = $"m{id}", Title = $"Random Laptop {id}", Price = 150, CategoryId = 339 });
                }
                return Task.FromResult((p1, false));
            }
            if (offset == 30)
            {
                // Page 2: shifted duplicate m2015 from page 1 (must be deduped!) + 1 DAGTOPPER + target EliteBook (m2005, new!) + old ad m1998 (<= watermark 2000 -> caught up!)
                List<Listing> p2 = new List<Listing>
                {
                    new Listing { Id = "m2015", Title = "Random Laptop 2015", Price = 150, CategoryId = 339 },
                    new Listing { Id = "m1400", Title = "Promoted EliteBook", Price = 90, IsBumped = true },
                    new Listing { Id = "m2005", Title = "HP EliteBook 840 G7", Price = 140, CategoryId = 339 },
                    new Listing { Id = "m1998", Title = "Older Laptop", Price = 120, CategoryId = 339 }
                };
                return Task.FromResult((p2, false));
            }
            return Task.FromResult((new List<Listing>(), false));
        },
        currentWatermark: 2000,
        onNormalAdAsync: (ad, pageNum, isOld) =>
        {
            handledCountsById[ad.Id] = handledCountsById.GetValueOrDefault(ad.Id, 0) + 1;
            if (!isOld && Filters.MatchesTitle("elitebook", ad.Title))
            {
                alertedFromCatchUp.Add((ad.Id, pageNum));
            }
            return Task.CompletedTask;
        },
        pageSize: 30,
        maxExtraPages: 2);
    // Also verify maxExtraPages=2 cap & CatchUpIncomplete=true when last page still never reached old ads, AND pause abort -> CatchUpIncomplete=true
    List<int> capOffsets = new List<int>();
    FirehoseCatchUpSummary cuMaxCap = await SearchScheduler.RunFirehoseWithCatchUpAsync(
        fetchPageAsync: offset =>
        {
            capOffsets.Add(offset);
            long baseId = offset == 0 ? 3010 : (offset == 30 ? 3099 : 3005);
            List<Listing> page = Enumerable.Range(0, 6)
                .Select(i => new Listing { Id = $"m{baseId - i}", Title = $"Item {offset}-{i}", Price = 50 })
                .ToList();
            return Task.FromResult((page, false));
        },
        currentWatermark: 2900,
        onNormalAdAsync: (_, _, _) => Task.CompletedTask,
        pageSize: 30,
        maxExtraPages: 2);
    FirehoseCatchUpSummary cuPaused = await SearchScheduler.RunFirehoseWithCatchUpAsync(
        fetchPageAsync: offset =>
        {
            if (offset == 0)
            {
                List<Listing> p1 = Enumerable.Range(0, 6)
                    .Select(i => new Listing { Id = $"m{4010 - i}", Title = $"Item {i}", Price = 50 })
                    .ToList();
                return Task.FromResult((p1, false));
            }
            return Task.FromResult((new List<Listing>(), true)); // paused on page 2!
        },
        currentWatermark: 4000,
        onNormalAdAsync: (_, _, _) => Task.CompletedTask,
        pageSize: 30,
        maxExtraPages: 2);
    Check("Item 1: Firehose overflow catch-up fetches page 2, deduplicates shifted page-1 IDs, alerts page-2 match, sets CatchUpIncomplete ONLY when catch-up failed/paused, and updates watermark across all pages",
        cuSummary.Page1Overflowed &&
        !cuSummary.CatchUpIncomplete && // page 2 reached old ad m1998 -> caught up cleanly!
        cuSummary.PagesFetched == 2 &&
        fetchedOffsets.SequenceEqual(new[] { 0, 30 }) &&
        handledCountsById.GetValueOrDefault("m2015", 0) == 1 && // shifted duplicate processed ONCE
        cuSummary.Pages[1].NormalNew == 1 && // only m2005 counted as new on page 2 (m2015 skipped, m1998 old)
        alertedFromCatchUp.Count == 1 && alertedFromCatchUp[0] == ("m2005", 2) &&
        cuSummary.NewWatermark == 2020 &&
        cuMaxCap.PagesFetched == 3 && cuMaxCap.CatchUpIncomplete && capOffsets.SequenceEqual(new[] { 0, 30, 60 }) &&
        cuMaxCap.NewWatermark == 3099 &&
        cuPaused.AbortedDueToPause && cuPaused.CatchUpIncomplete && cuPaused.NewWatermark == 4000);

    // 23.2 Item 2: Price-band split for busy feeds — every rule lands in EXACTLY ONE place (feed OR direct keyword slot)
    List<SearchRule> mixedBandRules = new List<SearchRule>
    {
        new SearchRule { Query = "thinkpad", MaxPrice = 100, Category = "322", SubCategory = 339 },
        new SearchRule { Query = "elitebook", MaxPrice = 120, Category = "322", SubCategory = 339 },
        new SearchRule { Query = "probook", MaxPrice = 140, Category = "322", SubCategory = 339 },
        new SearchRule { Query = "latitude", MaxPrice = 160, Category = "322", SubCategory = 339 },
        new SearchRule { Query = "rtx 4070 laptop", MaxPrice = 650, Category = "322", SubCategory = 339, Urgent = true },
        new SearchRule { Query = "rtx 3070", MaxPrice = 150, Category = "322", SubCategory = 353, Urgent = true },
        new SearchRule { Query = "rtx 3080", MaxPrice = 220, Category = "322", SubCategory = 353 },
        new SearchRule { Query = "sonos beam", MaxPrice = 180, Category = "31", SubCategory = 182 }
    };
    List<FirehoseBucket> bandBuckets = SearchScheduler.PlanFirehoseBuckets(mixedBandRules, hotSubCategoryThreshold: 2);
    Dictionary<string, FirehoseBucket> coveredMap = SearchScheduler.GetCoveredBuckets(mixedBandRules, hotSubCategoryThreshold: 2);
    List<KeywordFetchSlot> bandSlots = SearchScheduler.PlanKeywordSlots(mixedBandRules, fastCategoryMode: true, hotSubCategoryThreshold: 2, sharedCoveredBuckets: coveredMap);
    FirehoseBucket? laptopBucket = bandBuckets.FirstOrDefault(b => b.FeedKey == "322/339");
    SearchRule expensiveLaptop = mixedBandRules[4];
    bool allExactlyOnePlace = true;
    foreach (SearchRule ruleItem in mixedBandRules)
    {
        bool inFeed = bandBuckets.Any(b => b.MatchesRule(ruleItem, hotFeedKeys: null));
        bool inDirectKeyword = bandSlots.Any(s => !s.CoveredByFirehose && s.Rules.Any(sr => sr.Key.Equals(ruleItem.Key, StringComparison.OrdinalIgnoreCase)));
        if (inFeed == inDirectKeyword) // must be XOR (exactly one!)
        {
            allExactlyOnePlace = false;
        }
    }
    int laptopFeedApiMax = SearchScheduler.ComputeApiMaxPriceEuros(
        mixedBandRules.Where(r => laptopBucket != null && laptopBucket.MatchesRule(r, null)).Select(r => (r, r.MaxPrice)));
    Check("Item 2: Price-band split keeps cheap laptops in feed (€160 cap), drops €650 laptop to direct keyword slot, and places EVERY rule in exactly one place",
        laptopBucket != null && laptopBucket.MaxRulePriceEuros <= 300 &&
        !laptopBucket.MatchesRule(expensiveLaptop, null) &&
        !SearchScheduler.IsCoveredByFirehose(expensiveLaptop, coveredMap, fastCategoryMode: true) &&
        laptopFeedApiMax == 160 &&
        allExactlyOnePlace);

    // 23.3 Item 3: Faster safety re-check (15-20 min) ONLY for the overflowing bucket, reverting cleanly once quiet
    SearchScheduler ovSched = new SearchScheduler();
    ovSched.Done("thinkpad|322/339", foundNew: false, urgent: false, night: false, quiet: false, coveredByFirehose: true, slow: false, recentlyOverflowedBucket: true);
    ovSched.Done("rtx 3070|322/353", foundNew: false, urgent: false, night: false, quiet: false, coveredByFirehose: true, slow: false, recentlyOverflowedBucket: false);
    int ovWaitSec = ovSched.SecondsUntil("thinkpad|322/339");
    int healthyWaitSec = ovSched.SecondsUntil("rtx 3070|322/353");
    ovSched.AccelerateFirehoseBackup(new[] { "thinkpad|322/339" });
    int accelOvSec = ovSched.SecondsUntil("thinkpad|322/339");
    int untouchedHealthySec = ovSched.SecondsUntil("rtx 3070|322/353");
    ovSched.Done("thinkpad|322/339", foundNew: false, urgent: false, night: false, quiet: false, coveredByFirehose: true, slow: false, recentlyOverflowedBucket: false);
    int revertedSec = ovSched.SecondsUntil("thinkpad|322/339");
    Check("Item 3: Overflowing bucket safety re-check tightens to 15-20m without speeding up healthy buckets, then reverts to 1-2h",
        ovWaitSec >= 700 && ovWaitSec <= 1500 &&
        healthyWaitSec >= 2800 &&
        accelOvSec <= 1500 && untouchedHealthySec >= 2800 &&
        revertedSec >= 2800);

    // 23.4 Item 4: AI cache (reuses on <=15% drop & same-seller repost; re-grades on >15% drop & different seller; falls back to cached when out of quota), weighted evening pacing, priority tiers, non-owner cap & limit note
    string aiTestDir = Path.Combine(simDir, "ai_quota_test");
    Directory.CreateDirectory(aiTestDir);
    AiGrader quotaGrader = new AiGrader(new HttpClient(), aiTestDir);
    BotSettings aiSettings = new BotSettings { AiEnabled = true, AiProvider = "gemini", AiDailyLimit = 150 };
    SearchRule normalAiRule = new SearchRule { Query = "rtx 3070", MaxPrice = 200, Category = "322", SubCategory = 353 };
    SearchRule urgentAiRule = new SearchRule { Query = "macbook", MaxPrice = 400, Urgent = true };
    SearchRule lowAiRule = new SearchRule { Query = "sonos one", MaxPrice = 100 };
    Listing origAiAd = new Listing { Id = "m555001", Title = "MSI RTX 3070 Ventus 8GB", SellerName = "SellerOne", Price = 200 };
    quotaGrader.StoreCachedGrade(origAiAd, normalAiRule, new AiGradeResult { Match = true, Verdict = "MAYBE", Reason = "Fair price at 200" });

    // Small <=15% drop (€200 -> €180 = 10%) -> reuses cached verdict directly
    Listing smallDropAd = new Listing { Id = "m555001", Title = "MSI RTX 3070 Ventus 8GB", SellerName = "SellerOne", Price = 180 };
    bool cacheHitSmallDrop = quotaGrader.TryGetCachedGrade(smallDropAd, normalAiRule, out AiGradeResult? smallDropCached);

    // Large >15% drop (€200 -> €130 = 35%) -> triggers fresh re-grade (TryGetCachedGrade == false, TryLookupCachedGrade flags needsPriceDropRegrade == true)
    Listing bigDropAd = new Listing { Id = "m555001", Title = "MSI RTX 3070 Ventus 8GB", SellerName = "SellerOne", Price = 130 };
    bool cacheDirectHitBigDrop = quotaGrader.TryGetCachedGrade(bigDropAd, normalAiRule, out _);
    bool lookupBigDrop = quotaGrader.TryLookupCachedGrade(bigDropAd, normalAiRule, out AiGradeResult? bigDropFallback, out bool bigDropNeedsRegrade);

    // Same-seller repost at similar price -> cache hit; DIFFERENT seller with identical title -> cache MISS!
    Listing sameSellerRepost = new Listing { Id = "m555999", Title = "MSI RTX 3070 Ventus 8GB!", SellerName = "SellerOne", Price = 195 };
    Listing diffSellerSameTitle = new Listing { Id = "m555888", Title = "MSI RTX 3070 Ventus 8GB", SellerName = "DifferentPerson", Price = 195 };
    bool cacheHitSameSellerRepost = quotaGrader.TryGetCachedGrade(sameSellerRepost, normalAiRule, out AiGradeResult? repostCached);
    bool cacheHitDiffSeller = quotaGrader.TryGetCachedGrade(diffSellerSameTitle, normalAiRule, out _);

    // Out-of-quota fallback on >15% price drop reuses cached verdict instead of returning null
    AiGrader exhaustedGrader = new AiGrader(new HttpClient(), Path.Combine(simDir, "ai_exhausted"));
    BotSettings zeroQuotaOllama = new BotSettings { AiEnabled = true, AiProvider = "ollama", AiDailyLimit = 0 };
    exhaustedGrader.StoreCachedGrade(origAiAd, normalAiRule, new AiGradeResult { Match = true, Verdict = "MAYBE", Reason = "Cached at 200" });
    var (fallbackBigDropRes, fallbackBigDropNote) = await exhaustedGrader.GradeWithStatusAsync(bigDropAd, normalAiRule, zeroQuotaOllama);

    DateTime morning11 = new DateTime(2026, 12, 13, 11, 0, 0);
    int normalMorningAllowed = 0;
    string normalBlockedReason = "";
    for (int i = 0; i < 30; i++)
    {
        if (quotaGrader.TryReserveQuota(aiSettings, AiPriority.Normal, isOwner: true, out string rsn, morning11))
            normalMorningAllowed++;
        else
        {
            normalBlockedReason = rsn;
            break;
        }
    }
    bool lowBlockedAfterNormal = !quotaGrader.TryReserveQuota(aiSettings, AiPriority.Low, isOwner: true, out _, morning11);
    bool highStillAllowed = quotaGrader.TryReserveQuota(aiSettings, AiPriority.High, isOwner: true, out _, morning11);

    // Evening 18:00 gets higher hourly allowance (2x weight!) than daytime 11:00
    DateTime evening18 = new DateTime(2026, 12, 13, 18, 0, 0);
    int eveningAllowed = 0;
    for (int i = 0; i < 40; i++)
    {
        if (quotaGrader.TryReserveQuota(aiSettings, AiPriority.Normal, isOwner: true, out _, evening18))
            eveningAllowed++;
        else
            break;
    }
    int ownerEffLimit = quotaGrader.GetEffectiveDailyLimit(aiSettings, isOwner: true);
    int nonOwnerEffLimit = quotaGrader.GetEffectiveDailyLimit(aiSettings, isOwner: false);
    string limitBody = Telegram.BuildListingMessageBody(
        new Listing { Title = "RTX 3070", Price = 150, PriceText = "€150", AiLimitNote = "AI: limit reached" }, "", dutch: false);
    Check("Item 4: AI cache scopes reposts to same seller, re-grades >15% price drops (with cached fallback when out of quota), paces for evening, prioritizes High, caps non-owners & renders limit note",
        cacheHitSmallDrop && smallDropCached?.Verdict == "MAYBE" &&
        !cacheDirectHitBigDrop && lookupBigDrop && bigDropNeedsRegrade && bigDropFallback?.Verdict == "MAYBE" &&
        fallbackBigDropRes?.Verdict == "MAYBE" && fallbackBigDropNote == "" &&
        cacheHitSameSellerRepost && repostCached?.Verdict == "MAYBE" &&
        !cacheHitDiffSeller &&
        AiGrader.ClassifyPriority(urgentAiRule, "") == AiPriority.High &&
        AiGrader.ClassifyPriority(normalAiRule, "SUPER DEAL") == AiPriority.High &&
        AiGrader.ClassifyPriority(lowAiRule, "") == AiPriority.Low &&
        normalMorningAllowed is >= 5 and <= 12 && normalBlockedReason.Contains("AI: limit reached") &&
        lowBlockedAfterNormal && highStillAllowed &&
        eveningAllowed > normalMorningAllowed &&
        ownerEffLimit == 150 && nonOwnerEffLimit == BotSettings.DefaultNonOwnerSharedAiDailyLimit &&
        limitBody.Contains("AI: limit reached"));

    // 23.5 Item 5: 24h SellerInfoCache skips detail fetch + missing seller review/verification shows "reviews unknown" (never "0 reviews / unverified")
    SellerInfoCache testSellerCache = new SellerInfoCache();
    DateTime cacheT0 = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
    Listing fetchedSellerAd = new Listing
    {
        SellerName = "JanB",
        SellerYears = 6,
        SellerRating = 4.9,
        SellerReviewCount = 42,
        SellerType = "CONSUMER",
        SellerVerified = true,
        PageDetailsLoaded = true
    };
    testSellerCache.Store(fetchedSellerAd, cacheT0);
    Listing secondAdSameSeller = new Listing
    {
        Source = "Marktplaats",
        Title = "RTX 3070 8GB",
        Description = "Goed werkende kaart, op te halen in Utrecht.",
        Price = 160,
        PriceType = "FIXED",
        SellerName = "JanB"
    };
    bool appliedWithin24h = testSellerCache.TryApply(secondAdSameSeller, cacheT0.AddHours(12));
    bool needDetailsWhenCached = SellerInfoCache.NeedsDetailFetch(secondAdSameSeller, normalAiRule, appliedWithin24h, isSpeculativeBonusCheck: false);
    Listing bietenAdSameSeller = secondAdSameSeller.Clone();
    bietenAdSameSeller.Price = 0;
    bietenAdSameSeller.PriceType = "FAST_BID";
    bool needDetailsForBieden = SellerInfoCache.NeedsDetailFetch(bietenAdSameSeller, normalAiRule, sellerCached: true, isSpeculativeBonusCheck: false);
    Listing expiredSellerAd = new Listing { SellerName = "JanB" };
    bool appliedAfter25h = testSellerCache.TryApply(expiredSellerAd, cacheT0.AddHours(25));

    // Seller unknown bug fix: missing review count (-1) & missing isVerified (SellerVerificationKnown=false) NEVER trigger risky/scam or "0 reviews"
    Listing missingSellerData = new Listing
    {
        Source = "Marktplaats",
        Title = "Nintendo Switch",
        Price = 160,
        PriceText = "€160",
        CanShip = true,
        SellerName = "OwnAccount",
        SellerYears = 0,
        SellerReviewCount = -1
    };
    string missingSellerBody = Telegram.BuildListingMessageBody(missingSellerData, "", dutch: false);
    Listing confirmedRiskyNew = new Listing
    {
        Source = "Marktplaats",
        Title = "Nintendo Switch",
        Price = 160,
        PriceText = "€160",
        CanShip = true,
        SellerName = "BrandNewZero",
        SellerYears = 0,
        SellerReviewCount = 0,
        SellerVerified = false
    };
    Check("Item 5: 24h SellerInfoCache avoids redundant detail fetches and missing review/verification data shows 'reviews unknown' (never false-flags risky)",
        appliedWithin24h && secondAdSameSeller.SellerYears == 6 && secondAdSameSeller.SellerReviewCount == 42 &&
        !needDetailsWhenCached && needDetailsForBieden && !appliedAfter25h &&
        !missingSellerData.SellerVerificationKnown &&
        !Filters.IsRiskyNewAccount(missingSellerData) &&
        Filters.FindScamSigns(missingSellerData) == "" &&
        missingSellerBody.Contains("reviews unknown") && !missingSellerBody.Contains("0 reviews") &&
        Filters.IsRiskyNewAccount(confirmedRiskyNew) &&
        Filters.FindScamSigns(confirmedRiskyNew).Contains("0 reviews"));

    // 23.6 Items 6 & 7: Non-owner max searches cap, 2:1 owner turn priority, non-owner hourly cap, and cross-user merged slots
    string capSearchDir = Path.Combine(simDir, "non_owner_cap");
    Directory.CreateDirectory(capSearchDir);
    SearchList cappedList = new SearchList(capSearchDir) { MaxRules = 3 };
    string capAdd1 = cappedList.AddRule(new SearchRule { Query = "ps5", MaxPrice = 250 });
    string capAdd2 = cappedList.AddRule(new SearchRule { Query = "switch", MaxPrice = 150 });
    string capAdd3 = cappedList.AddRule(new SearchRule { Query = "rtx 3070", MaxPrice = 180 });
    string capAdd4 = cappedList.AddRule(new SearchRule { Query = "macbook", MaxPrice = 300 });

    List<UserSlotInput> multiUserInputs = new List<UserSlotInput>
    {
        new UserSlotInput("owner-1", IsOwner: true, Postcode: "1011AB", FastCategoryMode: false, Rules: new[]
        {
            new SearchRule { Query = "ps5", MaxPrice = 250, Category = "356", SubCategory = 2954 },
            new SearchRule { Query = "macbook", MaxPrice = 350, Category = "322", SubCategory = 325 }
        }),
        new UserSlotInput("friend-1", IsOwner: false, Postcode: "3011AA", FastCategoryMode: false, Rules: new[]
        {
            new SearchRule { Query = "ps5", MaxPrice = 320, Category = "356", SubCategory = 2954, Urgent = true },
            new SearchRule { Query = "racefiets", MaxPrice = 200, Category = "445", SubCategory = 0 }
        })
    };
    List<SharedKeywordSlot> mergedSlots = SearchScheduler.PlanSharedKeywordSlots(multiUserInputs, hotSubCategoryThreshold: 2);
    SharedKeywordSlot? mergedPs5 = mergedSlots.FirstOrDefault(s => s.FetchQuery.Equals("ps5", StringComparison.OrdinalIgnoreCase));

    // Owner 2:1 priority turn picker + non-owner hourly cap test
    OwnerPrioritySlotPicker picker = new OwnerPrioritySlotPicker();
    NonOwnerRequestTracker friendCap = new NonOwnerRequestTracker(maxRequestsPerHour: 2);
    DateTime pickNow = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
    List<SharedKeywordSlot> turnSlots = new List<SharedKeywordSlot>
    {
        new SharedKeywordSlot("own-a", "macbook", "322", 325, false, false, false, false, IncludesOwner: true, "1011AB", 350,
            new[] { new SharedSlotSubscriber("owner-1", true, "1011AB", "own-a", false, Array.Empty<SearchRule>()) }),
        new SharedKeywordSlot("fr-a", "racefiets", "445", 0, false, false, false, false, IncludesOwner: false, "3011AA", 200,
            new[] { new SharedSlotSubscriber("friend-1", false, "3011AA", "fr-a", false, Array.Empty<SearchRule>()) })
    };
    List<bool> turnOwners = new List<bool>();
    for (int t = 0; t < 7; t++)
    {
        SharedKeywordSlot? picked = picker.PickNextDue(turnSlots, _ => pickNow.AddMinutes(-5), friendCap, pickNow);
        if (picked != null)
        {
            turnOwners.Add(picked.IncludesOwner);
            if (!picked.IncludesOwner) friendCap.RecordRequest("friend-1", pickNow);
        }
    }
    // Turns 0..5 = O, O, F(1), O, O, F(2); turn 6: friend capped at 2/hr so owner gets turn 6 too!
    // Also verify split-safe watermark handoff when a merged slot splits back into a single user's slot
    long splitWm = SearchScheduler.ResolveSplitSafeWatermark(userWatermark: 1000, mergedWatermark: 2500);
    string sharedKeyCheck = SearchScheduler.BuildSharedSlotKey("PS5", "356", 2954);
    Check("Items 6 & 7: Non-owner search cap enforced, identical 'ps5' merged across users (highest max, fastest tier, owner postcode, split-safe watermark), and 2:1 owner priority + non-owner hourly cap work",
        capAdd1.StartsWith("✅") && capAdd3.StartsWith("✅") && capAdd4.Contains("Limit reached") && cappedList.Count == 3 &&
        mergedSlots.Count == 3 && // merged ps5 + owner macbook + friend racefiets (3 slots, NOT 4!)
        mergedPs5 != null && mergedPs5.IsMergedAcrossUsers && mergedPs5.Subscribers.Count == 2 &&
        mergedPs5.SlotKey == sharedKeyCheck && splitWm == 2500 &&
        mergedPs5.ApiMaxPriceEuros == 320 && mergedPs5.Urgent && mergedPs5.IncludesOwner && mergedPs5.RequestPostcode == "1011AB" &&
        turnOwners.SequenceEqual(new[] { true, true, false, true, true, false, true }));

    // 23.7 Item 8: Found-via path delay medians & daily feed overflow/blind counters
    SearchStats pathStats = new SearchStats(Path.Combine(simDir, "path_stats"));
    DateTime pNowUtc = DateTime.UtcNow;
    pathStats.RecordPathSpeed("feed", 1.0, pNowUtc.AddMinutes(-10));
    pathStats.RecordPathSpeed("feed", 2.0, pNowUtc.AddMinutes(-5));
    pathStats.RecordPathSpeed("feed", 3.0, pNowUtc.AddMinutes(-1));
    pathStats.RecordPathSpeed("catch-up", 4.5, pNowUtc.AddMinutes(-2));
    pathStats.RecordPathSpeed("safety", 22.0, pNowUtc.AddMinutes(-3));
    pathStats.RecordCategoryOverflow("322/339", new DateTime(2026, 12, 13, 14, 0, 0));
    pathStats.RecordCategoryOverflow("322/339", new DateTime(2026, 12, 13, 15, 0, 0));
    pathStats.RecordCategoryBlind("322/336", new DateTime(2026, 12, 13, 15, 5, 0));
    var recentPathMed = pathStats.GetRecentPathSpeedMedians(TimeSpan.FromHours(2), pNowUtc);
    var healthToday = pathStats.GetTodayCategoryHealth(new DateTime(2026, 12, 13, 16, 0, 0));
    var healthNextDay = pathStats.GetTodayCategoryHealth(new DateTime(2026, 12, 14, 8, 0, 0));
    Check("Item 8: SearchStats tracks median alert delay per foundVia path and daily overflow/blind counters per feed (with day rollover)",
        recentPathMed.ContainsKey("feed") && Math.Abs(recentPathMed["feed"].MedianMin - 2.0) < 0.01 &&
        recentPathMed.ContainsKey("catch-up") && Math.Abs(recentPathMed["catch-up"].MedianMin - 4.5) < 0.01 &&
        recentPathMed.ContainsKey("safety") && Math.Abs(recentPathMed["safety"].MedianMin - 22.0) < 0.01 &&
        healthToday["322/339"].Overflows == 2 && healthToday["322/336"].Blinds == 1 &&
        healthNextDay.Count == 0);

    // 23.8 Item 9: Missed fast sales counter counts ONLY alert-eligible ads (ignores overpriced, accessories, skip-word hits, DAGTOPPERs)
    SoldTracker eligSold = new SoldTracker(Path.Combine(simDir, "elig_sold"));
    SearchRule ps5EligRule = new SearchRule { Query = "ps5", MaxPrice = 220, Category = "356", SubCategory = 2954, SkipWords = new[] { "barst", "controller" } };
    DateTime eligT0 = DateTime.Now.AddMinutes(-25);
    bool CheckElig(Listing ad, string _) =>
        !ad.IsBumped && ad.Price > 0 && ad.Price <= ps5EligRule.MaxPrice &&
        !Filters.IsNotForSale(ad.Title) &&
        Filters.MatchesTitle(ps5EligRule.Query, ad.Title) &&
        Filters.FindAccessoryWord(ad.Title, ps5EligRule.Query) == "" &&
        Filters.FindBadFault(ad.Title + ". " + ad.Description, ps5EligRule.SkipWords) == "";
    eligSold.ObserveBatch("cat:356/2954", new List<Listing>
    {
        new Listing { Id = "m8000010", Title = "PS5 Console Overpriced", Price = 450, CategoryId = 2954 }, // overpriced
        new Listing { Id = "m8000009", Title = "PS5 oplader kabel los", Price = 20, CategoryId = 2954 },   // built-in accessory
        new Listing { Id = "m8000008", Title = "PS5 Controller los", Price = 35, CategoryId = 2954 },      // rule skip word ('controller')
        new Listing { Id = "m8000007", Title = "PS5 Disc Console", Price = 180, CategoryId = 2954 },       // genuinely missed eligible!
        new Listing { Id = "m8000006", Title = "PS5 Promoted Shop", Price = 180, CategoryId = 2954, IsBumped = true }, // DAGTOPPER
        new Listing { Id = "m8000005", Title = "PS5 Console Alerted", Price = 175, CategoryId = 2954 },    // eligible BUT already alerted!
        new Listing { Id = "m8000002", Title = "PS5 Bottom Anchor 1", Price = 300, CategoryId = 2954 },
        new Listing { Id = "m8000001", Title = "PS5 Bottom Anchor 2", Price = 310, CategoryId = 2954 }
    }, _ => ps5EligRule.Key, id => id == "m8000005", nowOverride: eligT0, uncapped: true, isEligibleForAlert: CheckElig);
    eligSold.ObserveBatch("cat:356/2954", new List<Listing>
    {
        new Listing { Id = "m8000011", Title = "PS5 Brand New Anchor", Price = 320, CategoryId = 2954 },
        new Listing { Id = "m8000002", Title = "PS5 Bottom Anchor 1", Price = 300, CategoryId = 2954 },
        new Listing { Id = "m8000001", Title = "PS5 Bottom Anchor 2", Price = 310, CategoryId = 2954 }
    }, _ => ps5EligRule.Key, id => id == "m8000005", nowOverride: eligT0.AddMinutes(15), uncapped: true, isEligibleForAlert: CheckElig);
    List<SoldRecord> allFast = eligSold.GetRecentFastSales(7, 60);
    List<SoldRecord> missedElig = eligSold.GetMissedEligibleFastSales(7, 60);
    Check("Item 9: Missed fast sales counts ONLY unalerted eligible ads (1), filtering out overpriced, accessory, skip-word, DAGTOPPER & alerted sales",
        allFast.Count == 4 && // overpriced + controller skip-word + missed-eligible + alerted-eligible
        missedElig.Count == 1 && missedElig[0].Id == "m8000007");

    // 23.9 Item 10: Auto-pricing & TypicalPrice split pools by model variant (Digital/Disc/Slim/Pro) AND condition (new/sealed vs used)
    VariantInfo? vPs5SlimDig = VariantClassifier.Extract("PS5 Slim Digital Edition 1TB", "ps5");
    VariantInfo? vPs5SlimDisc = VariantClassifier.Extract("PlayStation 5 Slim Disc", "ps5");
    VariantInfo? vPs5Pro = VariantClassifier.Extract("PS5 Pro 2TB", "ps5");
    string cbSealed = VariantClassifier.ClassifyConditionBand("Gebruikt", "PS5 Digital nieuw in doos geseald");
    string cbCondNew = VariantClassifier.ClassifyConditionBand("Nieuw", "PlayStation 5 Digital Edition");
    string cbZgan = VariantClassifier.ClassifyConditionBand("Nieuw", "PS5 Digital zo goed als nieuw");
    string cbUsedPart = VariantClassifier.ClassifyConditionBand("Gebruikt", "MacBook Pro met nieuwe accu");
    ListingHistory ps5PoolHist = new ListingHistory(Path.Combine(simDir, "ps5_pools"));
    for (int i = 0; i < 15; i++)
    {
        ps5PoolHist.Remember(new Listing { Id = $"ps5-dig-new-{i}", Title = $"PS5 Digital nieuw in doos geseald #{i}", Condition = "Nieuw", Price = 460, CategoryId = 2954 }, "ps5 digital|356/2954", uncapped: true);
        ps5PoolHist.Remember(new Listing { Id = $"ps5-dig-used-{i}", Title = $"PS5 Digital Edition gebruikt #{i}", Condition = "Gebruikt", Price = 260, CategoryId = 2954 }, "ps5 digital|356/2954", uncapped: true);
        ps5PoolHist.Remember(new Listing { Id = $"ps5-disc-used-{i}", Title = $"PS5 Disc Edition gebruikt #{i}", Condition = "Gebruikt", Price = 340, CategoryId = 2954 }, "ps5 disc|356/2954", uncapped: true);
    }
    ps5PoolHist.Save();
    ListingHistory ps5PoolReloaded = new ListingHistory(Path.Combine(simDir, "ps5_pools"));
    ps5PoolReloaded.Load();
    double usedDigTypical = ps5PoolReloaded.TypicalPrice("ps5 digital|356/2954", 2954, out int usedDigCnt, null, "PS5 Digital", "", out string usedDigLbl, listingCondition: "Gebruikt");
    double newDigTypical = ps5PoolReloaded.TypicalPrice("ps5 digital|356/2954", 2954, out int newDigCnt, null, "PS5 Digital geseald", "", out string newDigLbl, listingCondition: "Nieuw");
    double digMarketMed = ps5PoolReloaded.MarketMedian("ps5 digital|356/2954", 2954, 15, out int digMedCnt);
    double discMarketMed = ps5PoolReloaded.MarketMedian("ps5 disc|356/2954", 2954, 15, out int discMedCnt);
    Check("Item 10: Variant + condition pools isolate PS5 Digital/Disc/Slim/Pro and new/sealed vs used across Save/Load so Digital (€260) never exceeds Disc (€340)",
        vPs5SlimDig?.Key == "ps5-slim-digital" && vPs5SlimDisc?.Key == "ps5-slim-disc" && vPs5Pro?.Key == "ps5-pro" &&
        cbSealed == "new" && cbCondNew == "new" && cbZgan == "used" && cbUsedPart == "used" &&
        Math.Abs(usedDigTypical - 260) < 1 && usedDigCnt == 15 && usedDigLbl == "PS5 Digital" &&
        Math.Abs(newDigTypical - 460) < 1 && newDigCnt == 15 && newDigLbl.Contains("nieuw/sealed") &&
        Math.Abs(digMarketMed - 260) < 1 && digMedCnt == 15 &&
        Math.Abs(discMarketMed - 340) < 1 && discMedCnt == 15 &&
        digMarketMed < discMarketMed);

    // 23.10 Item 11: Default AI model in BotSettings & AiGrader is up to date (gemini-3.5-flash-lite)
    Check("Item 11: Default AI model in BotSettings & AiGrader is gemini-3.5-flash-lite",
        new BotSettings().AiModel == "gemini-3.5-flash-lite" &&
        AiGrader.DefaultModelFor("gemini") == "gemini-3.5-flash-lite" &&
        AiGrader.DefaultModelFor("openrouter") == "google/gemini-3.5-flash-lite");

    Console.WriteLine("\n=== 24. Fork Port: Product Catalog, Deal Grades, €40 Min Saving & Offline /price ===");

    // 24.1 Strict product matching (3070 vs 3070 Ti, 6800 vs 6800 XT, PS5 CFI-12xx, console vs controller, Sonos, Makita)
    VariantInfo? pm3070 = ProductCatalog.MatchStrict("ASUS RTX 3070 Dual 8GB", "rtx 3070");
    VariantInfo? pm3070Ti = ProductCatalog.MatchStrict("MSI RTX 3070 Ti Gaming X Trio", "rtx 3070");
    VariantInfo? pm6800 = ProductCatalog.MatchStrict("AMD Radeon RX 6800 16GB", "rx 6800");
    VariantInfo? pm6800Xt = ProductCatalog.MatchStrict("Sapphire Nitro+ RX 6800 XT", "rx 6800");
    VariantInfo? pmPs5Cfi12 = ProductCatalog.MatchStrict("Sony PS5 Disc Edition CFI-1216A", "ps5");
    VariantInfo? pmPs5Controller = ProductCatalog.MatchStrict("PS5 DualSense controller wit", "ps5");
    VariantInfo? pmSwitchController = ProductCatalog.MatchStrict("Nintendo Switch Pro Controller", "switch");
    VariantInfo? pmPs5Game = ProductCatalog.MatchStrict("PS5 spel Spider-Man 2", "ps5");
    VariantInfo? pmPs5Bundle = ProductCatalog.MatchStrict("PS5 Disc Edition met 2 controllers", "ps5");
    VariantInfo? pmGpuWaterblock = ProductCatalog.MatchStrict("EKWB RTX 3070 waterblock", "rtx 3070");
    VariantInfo? pmSonosBeam2 = ProductCatalog.MatchStrict("Sonos Beam Gen 2 zwart", "sonos beam");
    VariantInfo? pmSonosOne = ProductCatalog.MatchStrict("Sonos One wit", "sonos");
    VariantInfo? pmSonosOneSl = ProductCatalog.MatchStrict("Sonos One SL zwart", "sonos");
    VariantInfo? pmMakita484 = ProductCatalog.MatchStrict("Makita DDF484 18V accuboormachine", "makita");
    VariantInfo? pmMakita482 = ProductCatalog.MatchStrict("Makita DDF482 body", "makita");
    VariantInfo? pmUnknown = ProductCatalog.MatchStrict("Vintage Houtdraaibank 1978", "houtdraaibank");
    VariantInfo? pmAmbigPs5 = ProductCatalog.MatchStrict("PlayStation 5 gebruikt", "ps5");
    Check("B1/C: Strict product matching isolates 3070 vs 3070 Ti, 6800 vs 6800 XT, PS5 CFI-12xx, Sonos/Makita, rejects controllers/games/waterblocks, and returns null on unknown/ambiguous",
        pm3070?.Key == "gpu-rtx-3070" && pm3070Ti?.Key == "gpu-rtx-3070-ti" && pm3070.Key != pm3070Ti.Key &&
        pm6800?.Key == "gpu-rx-6800" && pm6800Xt?.Key == "gpu-rx-6800-xt" && pm6800.Key != pm6800Xt.Key &&
        pmPs5Cfi12?.Key == "ps5-disc-cfi12" &&
        pmPs5Controller == null && pmSwitchController == null && pmPs5Game == null && pmGpuWaterblock == null &&
        pmPs5Bundle?.Key == "ps5-disc" &&
        pmSonosBeam2?.Key == "sonos-beam-gen2" &&
        pmSonosOne?.Key == "sonos-one" && pmSonosOneSl?.Key == "sonos-one-sl" &&
        pmMakita484?.Key == "makita-ddf484" && pmMakita482?.Key == "makita-ddf482" &&
        pmUnknown == null && pmAmbigPs5 == null);

    // 24.2 ProductCatalog prefers live SoldTracker + History data per (variant, condition) and uses fixed fallback ONLY with <5 samples
    ProductCatalog testCatalog = new ProductCatalog();
    ListingHistory catHist = new ListingHistory(Path.Combine(simDir, "cat_hist"));
    SoldTracker catSold = new SoldTracker(Path.Combine(simDir, "cat_sold"));
    // With 0 live samples -> RTX 3070 Ti uses fixed fallback (used vs new separate)
    CatalogPriceResolution? fbUsed3070Ti = testCatalog.ResolveNormalPrice("gpu-rtx-3070-ti", "used", catHist, catSold);
    CatalogPriceResolution? fbNew3070Ti = testCatalog.ResolveNormalPrice("gpu-rtx-3070-ti", "new", catHist, catSold);
    // Feed 6 uncapped used RTX 3070 listings at €260 (different from fixed fallback €235) + 6 new/sealed RTX 3070 at €390
    for (int i = 0; i < 6; i++)
    {
        catHist.Remember(new Listing { Id = $"cat-3070-u-{i}", Title = $"RTX 3070 8GB #{i}", Condition = "Gebruikt", Price = 260, CategoryId = 353 }, "rtx 3070|322/353", uncapped: true);
        catHist.Remember(new Listing { Id = $"cat-3070-n-{i}", Title = $"RTX 3070 8GB nieuw in doos geseald #{i}", Condition = "Nieuw", Price = 390, CategoryId = 353 }, "rtx 3070|322/353", uncapped: true);
    }
    CatalogPriceResolution? liveUsed3070 = testCatalog.ResolveNormalPrice("gpu-rtx-3070", "used", catHist, catSold);
    CatalogPriceResolution? liveNew3070 = testCatalog.ResolveNormalPrice("gpu-rtx-3070", "new", catHist, catSold);
    CatalogPriceResolution? unknownRes = testCatalog.ResolveForListing(
        new Listing { Title = "Antieke Houtdraaibank 1978", Price = 50 },
        new SearchRule { Query = "houtdraaibank", MaxPrice = 80 },
        catHist, catSold);
    Check("B1/C: ProductCatalog fills normal prices from live data per (variant, condition), falls back ONLY with <5 samples, and returns null for unknown products",
        fbUsed3070Ti != null && fbUsed3070Ti.IsFallback && fbUsed3070Ti.NormalPrice > 0 &&
        fbNew3070Ti != null && fbNew3070Ti.IsFallback && fbNew3070Ti.NormalPrice > fbUsed3070Ti.NormalPrice &&
        liveUsed3070 != null && !liveUsed3070.IsFallback && Math.Abs(liveUsed3070.NormalPrice - 260) < 0.01 && liveUsed3070.SampleCount == 6 &&
        liveNew3070 != null && !liveNew3070.IsFallback && Math.Abs(liveNew3070.NormalPrice - 390) < 0.01 && liveNew3070.SampleCount == 6 &&
        unknownRes == null);

    // 24.3 Deal grade boundaries EXACTLY at 20% / 35% / 50%, Check for warning signs, Bidding for no-price bids, silent Good, downgrade-only AI
    SearchRule sonosRule = new SearchRule { Query = "sonos beam", MaxPrice = 250, Category = "31" };
    Listing BaseSonos(double price) => new Listing
    {
        Title = "Sonos Beam Gen 2",
        Price = price,
        PriceText = Listing.FormatEuro(price),
        SellerName = "EstablishedSeller",
        SellerYears = 5,
        SellerReviewCount = 20,
        SellerVerified = true
    };
    // Normal = €200 -> 19.5% (€161)=None, 20.0% (€160)=Good, 34.5% (€131)=Good, 35.0% (€130)=Bargain, 49.5% (€101)=Bargain, 50.0% (€100)=Steal
    DealGradeEvaluation g195 = DealGrader.Evaluate(BaseSonos(161), sonosRule, 200);
    DealGradeEvaluation g200 = DealGrader.Evaluate(BaseSonos(160), sonosRule, 200);
    DealGradeEvaluation g345 = DealGrader.Evaluate(BaseSonos(131), sonosRule, 200);
    DealGradeEvaluation g350 = DealGrader.Evaluate(BaseSonos(130), sonosRule, 200);
    DealGradeEvaluation g495 = DealGrader.Evaluate(BaseSonos(101), sonosRule, 200);
    DealGradeEvaluation g500 = DealGrader.Evaluate(BaseSonos(100), sonosRule, 200);

    // Warning signs -> Check (new unverified account, WhatsApp scam phrase, too cheap in scam-heavy category)
    Listing newAcctSonos = BaseSonos(100);
    newAcctSonos.SellerYears = 0;
    newAcctSonos.SellerReviewCount = 0;
    newAcctSonos.SellerVerified = false;
    DealGradeEvaluation gCheckNewAcct = DealGrader.Evaluate(newAcctSonos, sonosRule, 200);

    Listing whatsappSonos = BaseSonos(120);
    whatsappSonos.Description = "Stuur een whatsapp voor snelle deal";
    DealGradeEvaluation gCheckWhatsapp = DealGrader.Evaluate(whatsappSonos, sonosRule, 200);

    SearchRule gpuRule = new SearchRule { Query = "rtx 3070", MaxPrice = 200, Category = "322", SubCategory = 353 };
    Listing gpuExact50 = new Listing { Title = "RTX 3070 8GB", Price = 120, CategoryId = 353, SellerYears = 4, SellerReviewCount = 15, SellerVerified = true };
    Listing gpuTooCheap = new Listing { Title = "RTX 3070 8GB", Price = 90, CategoryId = 353, SellerYears = 4, SellerReviewCount = 15, SellerVerified = true };
    DealGradeEvaluation gGpu50 = DealGrader.Evaluate(gpuExact50, gpuRule, 240);      // exactly 50% -> Steal
    DealGradeEvaluation gGpuTooCheap = DealGrader.Evaluate(gpuTooCheap, gpuRule, 240); // <50% in high-scam GPU cat -> Check

    // Bidding ad without fixed price -> Bidding (silent!)
    Listing bidAd = new Listing { Title = "Sonos Beam Gen 2", Price = 0, PriceType = "FAST_BID", PriceText = "Bieden", SellerYears = 3, SellerReviewCount = 10, SellerVerified = true };
    DealGradeEvaluation gBidding = DealGrader.Evaluate(bidAd, sonosRule, 200);

    // Ping policy: ONLY Steal & Bargain ping during daytime; Good, Check, Bidding arrive silently 24/7
    Listing stealAlert = BaseSonos(100); stealAlert.DealGrade = DealGrade.Steal;
    Listing bargainAlert = BaseSonos(130); bargainAlert.DealGrade = DealGrade.Bargain;
    Listing goodAlert = BaseSonos(160); goodAlert.DealGrade = DealGrade.Good; goodAlert.AiVerdict = "BUY";
    Listing checkAlert = BaseSonos(100); checkAlert.DealGrade = DealGrade.Check;
    Listing biddingAlert = bidAd.Clone(); biddingAlert.DealGrade = DealGrade.Bidding;

    // Downgrade-only AI: AI BUY never upgrades Good->Bargain or Check->Steal; AI red flag / SKIP downgrades Steal->Check; AI MAYBE downgrades Steal->Good
    DealGrader.ApplyAiDowngrade(goodAlert); // Good + AI BUY MUST stay Good!
    Listing checkWithBuy = BaseSonos(100); checkWithBuy.DealGrade = DealGrade.Check; checkWithBuy.AiVerdict = "BUY";
    DealGrader.ApplyAiDowngrade(checkWithBuy); // Check + AI BUY MUST stay Check!
    Listing stealWithRedFlag = BaseSonos(100); stealWithRedFlag.DealGrade = DealGrade.Steal; stealWithRedFlag.AiVerdict = "BUY"; stealWithRedFlag.AiReason = "Lijkt op namaak / fake box";
    DealGrader.ApplyAiDowngrade(stealWithRedFlag); // red flag -> Check!
    Listing stealWithMaybe = BaseSonos(100); stealWithMaybe.DealGrade = DealGrade.Steal; stealWithMaybe.AiVerdict = "MAYBE"; stealWithMaybe.AiReason = "Onduidelijke foto";
    DealGrader.ApplyAiDowngrade(stealWithMaybe); // MAYBE -> Good (silent)!

    Check("B2/C: Exact 20/35/50% grade boundaries, Check/Bidding grades, silent Good/Check/Bidding vs loud Steal/Bargain, and downgrade-only AI",
        g195.Grade == DealGrade.None &&
        g200.Grade == DealGrade.Good &&
        g345.Grade == DealGrade.Good &&
        g350.Grade == DealGrade.Bargain &&
        g495.Grade == DealGrade.Bargain &&
        g500.Grade == DealGrade.Steal &&
        gCheckNewAcct.Grade == DealGrade.Check &&
        gCheckWhatsapp.Grade == DealGrade.Check &&
        gGpu50.Grade == DealGrade.Steal &&
        gGpuTooCheap.Grade == DealGrade.Check &&
        gBidding.Grade == DealGrade.Bidding &&
        !Telegram.ShouldSendSilently(stealAlert, night: false, alert: "STEAL") &&
        !Telegram.ShouldSendSilently(bargainAlert, night: false, alert: "BARGAIN") &&
        Telegram.ShouldSendSilently(goodAlert, night: false, alert: "") &&
        Telegram.ShouldSendSilently(checkAlert, night: false, alert: "⚠️ CHECK SELLER") &&
        Telegram.ShouldSendSilently(biddingAlert, night: false, alert: "") &&
        goodAlert.DealGrade == DealGrade.Good &&
        checkWithBuy.DealGrade == DealGrade.Check &&
        stealWithRedFlag.DealGrade == DealGrade.Check &&
        stealWithMaybe.DealGrade == DealGrade.Good);

    // 24.4 Price-scaled minimum saving + per-search minsave=N override (with defect exception + unknown product fallback)
    BotSettings defaultSaveSettings = new BotSettings(); // MinSavingEuros == 40
    SearchRule normalCheapRule = new SearchRule { Query = "ddr4 16gb", MaxPrice = 60, Category = "322" };
    SearchRule nvmeRule = new SearchRule { Query = "nvme 1tb", MaxPrice = 70, Category = "322" };
    SearchRule customMinSaveRule = new SearchRule { Query = "sonos beam", MaxPrice = 200, Category = "31", MinSave = 20 };
    SearchRule disabledMinSaveRule = new SearchRule { Query = "sonos beam", MaxPrice = 200, Category = "31", MinSave = 0 };
    SearchRule defectCheapRule = new SearchRule { Query = "ddr4 16gb", MaxPrice = 20, Category = "322", Defect = true };
    SearchRule faultWordRule = new SearchRule { Query = "ps5 defect", MaxPrice = 150, Category = "356" };
    Listing cheapItem40PctOff = new Listing { Title = "Cheap gadget", Price = 15 };              // normal €25 -> min €15, saving €10 -> BLOCKED!
    Listing nv3SmallFlip = new Listing { Title = "Kingston NV3 1TB NVMe", Price = 50 };          // normal €80 -> scaled min €20, saving €30 -> ALLOWED!
    Listing ramSmallFlip = new Listing { Title = "DDR4 16GB Corsair", Price = 45 };              // normal €80 -> scaled min €20, saving €35 -> ALLOWED!
    Listing ramTooSmall = new Listing { Title = "DDR4 16GB Corsair", Price = 65 };               // normal €80 -> scaled min €20, saving €15 -> BLOCKED!
    Listing boundary39Save = new Listing { Title = "Sonos Beam Gen 2", Price = 161 };            // normal €200 -> min €40, saving €39 -> BLOCKED!
    Listing boundary40Save = new Listing { Title = "Sonos Beam Gen 2", Price = 160 };            // normal €200 -> min €40, saving €40 -> ALLOWED!
    Listing customSave25 = new Listing { Title = "Sonos Beam Gen 2", Price = 175 };              // normal €200, minsave=20 -> saving €25 -> ALLOWED!
    Listing customSave19 = new Listing { Title = "Sonos Beam Gen 2", Price = 181 };              // normal €200, minsave=20 -> saving €19 -> BLOCKED!
    Listing unknownCheapItem = new Listing { Title = "Vintage Houtdraaibank 1978", Price = 15 }; // normal == 0 (unknown)
    bool blockCheap = !DealGrader.PassesMinimumSaving(cheapItem40PctOff, normalCheapRule, normalPrice: 25, defaultSaveSettings.MinSavingEuros, out string cheapSkipRsn);
    bool allowNv3 = DealGrader.PassesMinimumSaving(nv3SmallFlip, nvmeRule, normalPrice: 80, defaultSaveSettings.MinSavingEuros, out _);
    bool allowRam = DealGrader.PassesMinimumSaving(ramSmallFlip, normalCheapRule, normalPrice: 80, defaultSaveSettings.MinSavingEuros, out _);
    bool blockRamSmall = !DealGrader.PassesMinimumSaving(ramTooSmall, normalCheapRule, normalPrice: 80, defaultSaveSettings.MinSavingEuros, out _);
    bool block39 = !DealGrader.PassesMinimumSaving(boundary39Save, sonosRule, normalPrice: 200, defaultSaveSettings.MinSavingEuros, out string skip39Rsn);
    bool allow40 = DealGrader.PassesMinimumSaving(boundary40Save, sonosRule, normalPrice: 200, defaultSaveSettings.MinSavingEuros, out _);
    bool allowCustom25 = DealGrader.PassesMinimumSaving(customSave25, customMinSaveRule, normalPrice: 200, defaultSaveSettings.MinSavingEuros, out _);
    bool blockCustom19 = !DealGrader.PassesMinimumSaving(customSave19, customMinSaveRule, normalPrice: 200, defaultSaveSettings.MinSavingEuros, out _);
    bool allowMinSaveZero = DealGrader.PassesMinimumSaving(customSave19, disabledMinSaveRule, normalPrice: 200, defaultSaveSettings.MinSavingEuros, out _);
    bool allowDefectFlag = DealGrader.PassesMinimumSaving(cheapItem40PctOff, defectCheapRule, normalPrice: 25, defaultSaveSettings.MinSavingEuros, out _);
    bool allowDefectQuery = DealGrader.PassesMinimumSaving(new Listing { Title = "PS5 defect", Price = 100 }, faultWordRule, normalPrice: 120, defaultSaveSettings.MinSavingEuros, out _);
    bool allowUnknownFallback = DealGrader.PassesMinimumSaving(unknownCheapItem, new SearchRule { Query = "houtdraaibank", MaxPrice = 20 }, normalPrice: 0, defaultSaveSettings.MinSavingEuros, out _);
    // Verify minsave=N flag round-trips cleanly through SearchList
    string minSaveDir = Path.Combine(simDir, "minsave_flag_test");
    Directory.CreateDirectory(minSaveDir);
    SearchList minSaveList = new SearchList(minSaveDir);
    string minSaveAdd = minSaveList.AddRule(customMinSaveRule);
    SearchList minSaveReloaded = new SearchList(minSaveDir);
    minSaveReloaded.Load();
    SearchRule? minSaveLoadedRule = minSaveReloaded.GetRulesSnapshot().FirstOrDefault(r => r.Key.Equals(customMinSaveRule.Key, StringComparison.OrdinalIgnoreCase));
    Check("B3/C: Price-scaled min saving (min(€40, max(€15, 25%))) allows NV3/RAM small flips, blocks €15/40%-off & €39-on-€200, supports minsave=N override, exempts defect, and lets unknown products fall back",
        defaultSaveSettings.MinSavingEuros == 40 &&
        blockCheap && cheapSkipRsn.Contains("€15") &&
        allowNv3 && allowRam && blockRamSmall &&
        block39 && skip39Rsn.Contains("€40") && allow40 &&
        allowCustom25 && blockCustom19 && allowMinSaveZero &&
        allowDefectFlag && allowDefectQuery &&
        allowUnknownFallback &&
        minSaveAdd.StartsWith("✅") && minSaveLoadedRule != null && minSaveLoadedRule.MinSave == 20 &&
        !Telegram.ShouldSendSilently(unknownCheapItem, night: false, alert: ""));

    // 24.5 /price <product> makes ZERO network requests (answers strictly from catalog + stored data)
    int unexpectedMarketRequests = 0;
    using HttpClient failingMarketHttp = new HttpClient(new MockHandler(_ =>
    {
        unexpectedMarketRequests++;
        throw new InvalidOperationException("/price must never make a live Marktplaats request!");
    }));
    string offlinePriceDir = Path.Combine(simDir, "offline_price_cmd");
    Directory.CreateDirectory(offlinePriceDir);
    List<string> priceReplies = new List<string>();
    using HttpClient tgPriceCapture = new HttpClient(new MockHandler(async req =>
    {
        string url = req.RequestUri?.ToString() ?? "";
        string reqBody = req.Content != null ? await req.Content.ReadAsStringAsync() : "";
        if (url.Contains("/sendMessage", StringComparison.OrdinalIgnoreCase))
        {
            priceReplies.Add(System.Net.WebUtility.UrlDecode(reqBody));
        }
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"result":{"message_id":1}}""")
        };
    }));
    UserSession offlineSession = new UserSession(
        "999001", true, "Owner", offlinePriceDir, "FAKE_TOKEN", "1011AB", 25, true, tgPriceCapture, failingMarketHttp);
    for (int i = 0; i < 6; i++)
    {
        offlineSession.History.Remember(
            new Listing { Id = $"off-3070-{i}", Title = $"RTX 3070 8GB #{i}", Condition = "Gebruikt", Price = 250, CategoryId = 353 },
            "rtx 3070|322/353",
            uncapped: true);
    }
    UserManager offlineMgr = new UserManager(offlineSession, "FAKE_TOKEN", tgPriceCapture, failingMarketHttp, (_, _) => { });
    CommandHandler offlineCmd = new CommandHandler(
        offlineSession,
        offlineMgr,
        new Dictionary<int, string>(),
        _ => "ok",
        (_, _) => Task.FromResult<Listing?>(null),
        (_, _) => Task.FromResult("ok"),
        (u, q) => Task.FromResult(PriceLookup.LookupOffline(q, u.History, u.SoldTracker, testCatalog)),
        () => { });
    await offlineCmd.HandleMessage("/price rtx 3070", null);
    await offlineCmd.HandleMessage("/price rtx 3070 ti", null);
    await offlineCmd.HandleMessage("/price unknown_gadget_xyz", null);
    PriceCheckResult offlineRtx3070 = PriceLookup.LookupOffline("rtx 3070", offlineSession.History, offlineSession.SoldTracker, testCatalog);
    PriceCheckResult offlineRtx3070Ti = PriceLookup.LookupOffline("rtx 3070 ti", offlineSession.History, offlineSession.SoldTracker, testCatalog);
    PriceCheckResult offlineUnknown = PriceLookup.LookupOffline("unknown_gadget_xyz", offlineSession.History, offlineSession.SoldTracker, testCatalog);
    Check("B4/C: /price <product> makes ZERO network requests and reports catalog/stored price, sample count, and last update",
        unexpectedMarketRequests == 0 &&
        priceReplies.Count == 3 &&
        Math.Abs(offlineRtx3070.CatalogPrice - 250) < 0.01 && !offlineRtx3070.UsedFallbackPrice && offlineRtx3070.SampleCount == 6 && offlineRtx3070.LastUpdated != DateTime.MinValue &&
        offlineRtx3070Ti.CatalogPrice > 250 && offlineRtx3070Ti.UsedFallbackPrice &&
        offlineUnknown.CatalogPrice == 0 && offlineUnknown.SampleCount == 0 &&
        priceReplies[0].Contains("€250") && priceReplies[0].Contains("6 stored samples") && priceReplies[0].Contains("Last update") &&
        priceReplies[1].Contains("catalog fallback") &&
        priceReplies[2].Contains("no live request sent"));

    Console.WriteLine("\n=== 25. ID Order Fix (Bottom Caught-Up + 48h ProcessedIdStore), Review Fixes & Working-First Priority ===");

    // 25.1 ID Order Fix: 1 pushed-up old ad on top + 29 brand-new ads below MUST still trigger catch-up page 2!
    List<int> pushedOffsets = new List<int>();
    List<(string Id, int Page)> pushedAlerts = new List<(string, int)>();
    FirehoseCatchUpSummary pushedSummary = await SearchScheduler.RunFirehoseWithCatchUpAsync(
        fetchPageAsync: offset =>
        {
            pushedOffsets.Add(offset);
            if (offset == 0)
            {
                List<Listing> page1 = new List<Listing>
                {
                    // Pushed-up old ad sitting at index 0 (ID <= watermark 2000!)
                    new Listing { Id = "m1500", Title = "Pushed-up old laptop", Price = 120 }
                };
                // 29 brand-new ads below it (m2050..m2022, all > 2000) -> bottom normal ad is NEW!
                for (int i = 0; i < 29; i++)
                {
                    page1.Add(new Listing { Id = $"m{2050 - i}", Title = $"New Laptop #{i}", Price = 120 });
                }
                return Task.FromResult((page1, false));
            }
            if (offset == 30)
            {
                List<Listing> page2 = new List<Listing>
                {
                    new Listing { Id = "m2021", Title = "Page 2 EliteBook Steal", Price = 95 },
                    new Listing { Id = "m2000", Title = "Watermark ad", Price = 140 },
                    new Listing { Id = "m1990", Title = "Old bottom ad", Price = 150 }
                };
                return Task.FromResult((page2, false));
            }
            return Task.FromResult((new List<Listing>(), false));
        },
        currentWatermark: 2000,
        onNormalAdAsync: (ad, page, isOld) =>
        {
            if (!isOld && ad.Title.Contains("EliteBook"))
            {
                pushedAlerts.Add((ad.Id, page));
            }
            return Task.CompletedTask;
        },
        pageSize: 30,
        maxExtraPages: 2);
    double pushedSpeedWait = SearchScheduler.ComputeFirehoseWaitSeconds(
        new FirehoseBucket("322/339", "322", 339, true),
        hasUrgentRule: true,
        isNight: false,
        quietFirstRun: false,
        normalNewCount: pushedSummary.Page1NormalNew,
        normalTotalCount: pushedSummary.Page1NormalTotal,
        previousWaitSeconds: 60,
        out bool pushedWaitOverflow,
        overflowOverride: pushedSummary.Page1Overflowed);
    Check("25.1 ID Order: 1 pushed-up old ad on top + 29 new ads below still overflows (bottom is new), fetches page 2, alerts page-2 match, stops cleanly on old bottom, and speeds up cadence",
        pushedSummary.Page1Overflowed &&
        !pushedSummary.Pages[0].BottomIsOld &&
        pushedSummary.Pages[1].BottomIsOld &&
        !pushedSummary.CatchUpIncomplete &&
        pushedOffsets.SequenceEqual(new[] { 0, 30 }) &&
        pushedSummary.Page1NormalNew == 29 && pushedSummary.Page1NormalTotal == 30 &&
        pushedAlerts.Count == 1 && pushedAlerts[0] == ("m2021", 2) &&
        pushedSummary.NewWatermark == 2050 &&
        pushedWaitOverflow && Math.Abs(pushedSpeedWait - 30) < 0.01);

    // 25.2 ID Order Fix: 48h ProcessedIdStore catches late-published ads with IDs BELOW watermark (firehose + keyword slots),
    // ignores page-2 slide-up tail after deletions, persists across restart, and expires after 48h.
    string procIdDir = Path.Combine(simDir, "processed_ids_test");
    Directory.CreateDirectory(procIdDir);
    ProcessedIdStore procStore = new ProcessedIdStore(procIdDir);
    DateTime idT0 = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    // Firehose Poll 1 (quiet first run): seeds m2000..m1971 into processedIds, watermark = 2000
    List<string> fhPoll1New = new List<string>();
    FirehoseCatchUpSummary fhSeed = await SearchScheduler.RunFirehoseWithCatchUpAsync(
        fetchPageAsync: _ => Task.FromResult((
            Enumerable.Range(0, 30).Select(i => new Listing { Id = $"m{2000 - i}", Title = $"Seed {i}", Price = 100 }).ToList(),
            false)),
        currentWatermark: 0,
        onNormalAdAsync: (ad, _, isOld) => { if (!isOld) fhPoll1New.Add(ad.Id); return Task.CompletedTask; },
        processedIds: procStore,
        scopeKey: "cat:322/353",
        utcNowOverride: idT0);

    // Firehose Poll 2: late-published ad m1950 (ID < 2000!) appears at top of page 1 -> MUST be detected as NEW!
    List<string> fhPoll2New = new List<string>();
    FirehoseCatchUpSummary fhLate = await SearchScheduler.RunFirehoseWithCatchUpAsync(
        fetchPageAsync: _ =>
        {
            List<Listing> p = new List<Listing>
            {
                new Listing { Id = "m1950", Title = "RTX 3070 Late Published", Price = 150, PostedAtUtc = idT0.AddMinutes(4) }
            };
            p.AddRange(Enumerable.Range(0, 29).Select(i => new Listing { Id = $"m{2000 - i}", Title = $"Seed {i}", Price = 100 }));
            return Task.FromResult((p, false));
        },
        currentWatermark: fhSeed.NewWatermark,
        onNormalAdAsync: (ad, _, isOld) => { if (!isOld) fhPoll2New.Add(ad.Id); return Task.CompletedTask; },
        processedIds: procStore,
        scopeKey: "cat:322/353",
        utcNowOverride: idT0.AddMinutes(5));

    // Firehose Poll 3: m1950 still on page 1 -> MUST be skipped (already processed); plus 3 old ads m1970..m1968 slide up at bottom after deletions -> MUST be skipped (slide-up tail)!
    List<string> fhPoll3New = new List<string>();
    FirehoseCatchUpSummary fhRepeatAndSlide = await SearchScheduler.RunFirehoseWithCatchUpAsync(
        fetchPageAsync: _ =>
        {
            List<Listing> p = new List<Listing>
            {
                new Listing { Id = "m1950", Title = "RTX 3070 Late Published", Price = 150, PostedAtUtc = idT0.AddMinutes(4) }
            };
            p.AddRange(Enumerable.Range(0, 26).Select(i => new Listing { Id = $"m{2000 - i}", Title = $"Seed {i}", Price = 100 }));
            // 3 old page-2 ads sliding up to bottom tail after deletions:
            p.Add(new Listing { Id = "m1970", Title = "Old page-2 ad 1", Price = 100 });
            p.Add(new Listing { Id = "m1969", Title = "Old page-2 ad 2", Price = 100 });
            p.Add(new Listing { Id = "m1968", Title = "Old page-2 ad 3", Price = 100 });
            return Task.FromResult((p, false));
        },
        currentWatermark: fhLate.NewWatermark,
        onNormalAdAsync: (ad, _, isOld) => { if (!isOld) fhPoll3New.Add(ad.Id); return Task.CompletedTask; },
        processedIds: procStore,
        scopeKey: "cat:322/353",
        utcNowOverride: idT0.AddMinutes(10));

    // Keyword slot: same 48h ProcessedIdStore behavior via SearchScheduler.EvaluateKeywordBatch
    List<Listing> kwSeedAds = Enumerable.Range(0, 10)
        .Select(i => new Listing { Id = $"m{3000 - i}", Title = $"MacBook #{i}", Price = 300 }).ToList();
    KeywordBatchEvaluation kw1 = SearchScheduler.EvaluateKeywordBatch(kwSeedAds, 0, procStore, "slot:macbook|322/325", idT0);

    List<Listing> kwPoll2Ads = new List<Listing>
    {
        new Listing { Id = "m2950", Title = "MacBook M1 Late Published", Price = 290, PostedAtUtc = idT0.AddMinutes(4) }
    };
    kwPoll2Ads.AddRange(kwSeedAds.Take(9));
    KeywordBatchEvaluation kw2 = SearchScheduler.EvaluateKeywordBatch(kwPoll2Ads, kw1.HighestNumericId, procStore, "slot:macbook|322/325", idT0.AddMinutes(5));

    List<Listing> kwPoll3Ads = new List<Listing>(kwPoll2Ads.Take(8));
    kwPoll3Ads.Add(new Listing { Id = "m2990", Title = "Old slide-up ad 1", Price = 300 });
    kwPoll3Ads.Add(new Listing { Id = "m2989", Title = "Old slide-up ad 2", Price = 300 });
    KeywordBatchEvaluation kw3 = SearchScheduler.EvaluateKeywordBatch(kwPoll3Ads, kw2.HighestNumericId, procStore, "slot:macbook|322/325", idT0.AddMinutes(10));

    // Verify 48h TTL expiry + persistence
    bool presentAt47h = procStore.Contains("cat:322/353", "m1950", idT0.AddHours(47));
    bool expiredAt49h = !procStore.Contains("cat:322/353", "m1950", idT0.AddHours(49));
    ProcessedIdStore persistStore = new ProcessedIdStore(procIdDir);
    persistStore.MarkProcessed("cat:322/353", "m777777");
    persistStore.Save();
    ProcessedIdStore reloadedStore = new ProcessedIdStore(procIdDir);
    reloadedStore.Load();
    bool survivedReload = reloadedStore.Contains("cat:322/353", "m777777");

    Check("25.2 ID Order: 48h ProcessedIdStore catches late-published lower-ID ads in BOTH firehose & keyword slots, skips repeats & page-2 slide-up tails, persists across restart, and expires at 48h",
        fhPoll1New.Count == 0 && fhSeed.NewWatermark == 2000 &&
        fhPoll2New.SequenceEqual(new[] { "m1950" }) && !fhLate.Page1Overflowed &&
        fhPoll3New.Count == 0 && !fhRepeatAndSlide.Page1Overflowed &&
        kw1.QuietFirstRun && kw1.Items.All(x => x.IsOld) && kw1.HighestNumericId == 3000 &&
        kw2.Items.Where(x => !x.IsOld).Select(x => x.Ad.Id).SequenceEqual(new[] { "m2950" }) &&
        kw3.Items.All(x => x.IsOld) &&
        presentAt47h && expiredAt49h && survivedReload);

    // 25.3 Standalone Review Fix 1: Faster safety re-check flag (CatchUpIncomplete) fires ONLY when catch-up did not reach old ads or was paused
    FirehoseCatchUpSummary rf1CaughtUp = await SearchScheduler.RunFirehoseWithCatchUpAsync(
        fetchPageAsync: offset => Task.FromResult((
            offset == 0
                ? Enumerable.Range(0, 6).Select(i => new Listing { Id = $"m{6010 - i}", Title = $"A{i}", Price = 50 }).ToList()
                : new List<Listing>
                {
                    new Listing { Id = "m6004", Title = "New on p2", Price = 50 },
                    new Listing { Id = "m5995", Title = "Old on p2", Price = 50 }
                },
            false)),
        currentWatermark: 6000,
        onNormalAdAsync: (_, _, _) => Task.CompletedTask,
        pageSize: 30,
        maxExtraPages: 2);
    FirehoseCatchUpSummary rf1Exhausted = await SearchScheduler.RunFirehoseWithCatchUpAsync(
        fetchPageAsync: offset => Task.FromResult((
            Enumerable.Range(0, 6).Select(i => new Listing { Id = $"m{6200 - offset - i}", Title = $"B{i}", Price = 50 }).ToList(),
            false)),
        currentWatermark: 6000,
        onNormalAdAsync: (_, _, _) => Task.CompletedTask,
        pageSize: 30,
        maxExtraPages: 2);
    FirehoseCatchUpSummary rf1Paused = await SearchScheduler.RunFirehoseWithCatchUpAsync(
        fetchPageAsync: offset => Task.FromResult(offset == 0
            ? (Enumerable.Range(0, 6).Select(i => new Listing { Id = $"m{6010 - i}", Title = $"C{i}", Price = 50 }).ToList(), false)
            : (new List<Listing>(), true)),
        currentWatermark: 6000,
        onNormalAdAsync: (_, _, _) => Task.CompletedTask,
        pageSize: 30,
        maxExtraPages: 2);
    Check("25.3 Review Fix 1: CatchUpIncomplete is false when page 2 catches up, and true ONLY when pages exhaust or abort on pause",
        rf1CaughtUp.Page1Overflowed && !rf1CaughtUp.CatchUpIncomplete &&
        rf1Exhausted.Page1Overflowed && rf1Exhausted.CatchUpIncomplete &&
        rf1Paused.Page1Overflowed && rf1Paused.AbortedDueToPause && rf1Paused.CatchUpIncomplete);

    // 25.4 Standalone Review Fix 2: Cross-page shifted duplicate processed strictly once
    Dictionary<string, int> rf2Counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    await SearchScheduler.RunFirehoseWithCatchUpAsync(
        fetchPageAsync: offset => Task.FromResult((
            offset == 0
                ? new List<Listing>
                {
                    new Listing { Id = "m7010", Title = "Ad 1", Price = 50 },
                    new Listing { Id = "m7009", Title = "Ad 2", Price = 50 },
                    new Listing { Id = "m7008", Title = "Ad 3", Price = 50 },
                    new Listing { Id = "m7007", Title = "Ad 4", Price = 50 },
                    new Listing { Id = "m7006", Title = "Shifted Ad", Price = 50 }
                }
                : new List<Listing>
                {
                    new Listing { Id = "m7006", Title = "Shifted Ad", Price = 50 }, // shifted onto page 2!
                    new Listing { Id = "m7005", Title = "New page 2 ad", Price = 50 },
                    new Listing { Id = "m6990", Title = "Old page 2 ad", Price = 50 }
                },
            false)),
        currentWatermark: 7000,
        onNormalAdAsync: (ad, _, _) =>
        {
            rf2Counts[ad.Id] = rf2Counts.GetValueOrDefault(ad.Id, 0) + 1;
            return Task.CompletedTask;
        },
        pageSize: 30,
        maxExtraPages: 2);
    Check("25.4 Review Fix 2: Ad shifted from page 1 onto page 2 during request gap is processed strictly once",
        rf2Counts.GetValueOrDefault("m7006", 0) == 1 &&
        rf2Counts.GetValueOrDefault("m7005", 0) == 1);

    // 25.5 Standalone Review Fix 3: AI repost cache is scoped to the SAME seller (different seller with same title = cache MISS)
    AiGrader rf3Grader = new AiGrader(new HttpClient(), Path.Combine(simDir, "rf3_repost"));
    SearchRule rf3Rule = new SearchRule { Query = "ps5", MaxPrice = 300, Category = "356" };
    rf3Grader.StoreCachedGrade(
        new Listing { Id = "m8100", Title = "PlayStation 5 Disc Edition", SellerName = "Alice", Price = 260 },
        rf3Rule,
        new AiGradeResult { Match = true, Verdict = "BUY", Reason = "Clean console" });
    bool rf3SameSellerHit = rf3Grader.TryGetCachedGrade(
        new Listing { Id = "m8199", Title = "PlayStation 5 Disc Edition!", SellerName = "Alice", Price = 255 },
        rf3Rule, out AiGradeResult? rf3Res);
    bool rf3DiffSellerMiss = !rf3Grader.TryGetCachedGrade(
        new Listing { Id = "m8188", Title = "PlayStation 5 Disc Edition", SellerName = "Bob", Price = 255 },
        rf3Rule, out _);
    Check("25.5 Review Fix 3: AI repost cache hits for same seller's repost and misses for a different seller with identical title",
        rf3SameSellerHit && rf3Res?.Verdict == "BUY" && rf3DiffSellerMiss);

    // 25.6 Standalone Review Fix 4: AI cache reuses verdict on <=15% drop, triggers fresh re-grade on >15% drop, and falls back when out of quota
    AiGrader rf4Grader = new AiGrader(new HttpClient(), Path.Combine(simDir, "rf4_drop"));
    rf4Grader.StoreCachedGrade(
        new Listing { Id = "m8200", Title = "RTX 3070 8GB", SellerName = "SellerA", Price = 200 },
        rf3Rule,
        new AiGradeResult { Match = true, Verdict = "MAYBE", Reason = "Borderline at 200" });
    bool rf4Reuse10Pct = rf4Grader.TryGetCachedGrade(
        new Listing { Id = "m8200", Title = "RTX 3070 8GB", SellerName = "SellerA", Price = 180 },
        rf3Rule, out AiGradeResult? rf4Small);
    bool rf4Miss35Pct = !rf4Grader.TryGetCachedGrade(
        new Listing { Id = "m8200", Title = "RTX 3070 8GB", SellerName = "SellerA", Price = 130 },
        rf3Rule, out _);
    bool rf4LookupFlag = rf4Grader.TryLookupCachedGrade(
        new Listing { Id = "m8200", Title = "RTX 3070 8GB", SellerName = "SellerA", Price = 130 },
        rf3Rule, out AiGradeResult? rf4Fallback, out bool rf4NeedsRegrade);
    var (rf4NoQuotaRes, rf4NoQuotaNote) = await rf4Grader.GradeWithStatusAsync(
        new Listing { Id = "m8200", Title = "RTX 3070 8GB", SellerName = "SellerA", Price = 130 },
        rf3Rule,
        new BotSettings { AiEnabled = true, AiProvider = "ollama", AiDailyLimit = 0 });
    Check("25.6 Review Fix 4: AI cache reuses <=15% price drop, forces re-grade on >15% drop, and gracefully falls back to cache when out of quota",
        rf4Reuse10Pct && rf4Small?.Verdict == "MAYBE" &&
        rf4Miss35Pct && rf4LookupFlag && rf4NeedsRegrade && rf4Fallback?.Verdict == "MAYBE" &&
        rf4NoQuotaRes?.Verdict == "MAYBE" && rf4NoQuotaNote == "");

    // 25.7 Standalone Review Fix 5: Merged-to-split watermark handoff carries forward the merged watermark
    long rf5Forward = SearchScheduler.ResolveSplitSafeWatermark(userWatermark: 1200, mergedWatermark: 2800);
    long rf5KeepHigherUser = SearchScheduler.ResolveSplitSafeWatermark(userWatermark: 3100, mergedWatermark: 2800);
    Check("25.7 Review Fix 5: Merged-to-split watermark handoff starts split user from max(user, merged) watermark",
        rf5Forward == 2800 && rf5KeepHigherUser == 3100);

    // 25.8 Category & slot priority: working hardware runs first, repairs/defect & slow run on leftover budget and defer at >=85% usage
    SearchRule workUrgent = new SearchRule { Query = "rtx 3070", MaxPrice = 200, Category = "322", SubCategory = 353, Urgent = true };
    SearchRule workNormal = new SearchRule { Query = "sonos beam", MaxPrice = 180, Category = "31", SubCategory = 182 };
    SearchRule repairRule = new SearchRule { Query = "ps5 defect", MaxPrice = 150, Category = "356", SubCategory = 2954, Defect = true };
    SearchRule slowWorkRule = new SearchRule { Query = "makita 18v", MaxPrice = 80, Category = "1098", Slow = true };
    int tierWorkUrg = SearchScheduler.GetBucketPriorityTier(new[] { workUrgent, repairRule });
    int tierWorkNorm = SearchScheduler.GetBucketPriorityTier(new[] { workNormal, repairRule });
    int tierRepairOnly = SearchScheduler.GetBucketPriorityTier(new[] { repairRule });
    int tierSlowOnly = SearchScheduler.GetBucketPriorityTier(new[] { slowWorkRule });

    List<SharedKeywordSlot> workingFirstSlots = SearchScheduler.PlanSharedKeywordSlots(
        new[]
        {
            new UserSlotInput("owner-1", IsOwner: true, Postcode: "1011AB", FastCategoryMode: false, Rules: new[]
            {
                repairRule, slowWorkRule, workNormal, workUrgent
            })
        },
        hotSubCategoryThreshold: 2);
    SharedKeywordSlot? repairSlot = workingFirstSlots.FirstOrDefault(s => s.FetchQuery == "ps5 defect");
    SharedKeywordSlot? workUrgSlot = workingFirstSlots.FirstOrDefault(s => s.FetchQuery == "rtx 3070");
    SharedKeywordSlot? workNormSlot = workingFirstSlots.FirstOrDefault(s => s.FetchQuery == "sonos beam");
    SharedKeywordSlot? slowSlot = workingFirstSlots.FirstOrDefault(s => s.FetchQuery == "makita 18v");

    OwnerPrioritySlotPicker prioPicker = new OwnerPrioritySlotPicker();
    DateTime prioNow = new DateTime(2026, 12, 13, 15, 0, 0, DateTimeKind.Utc);
    // Make repair & slow MORE overdue than working slots — working hardware MUST still run first!
    DateTime GetPrioDue(SharedKeywordSlot s) => s.FetchQuery switch
    {
        "ps5 defect" => prioNow.AddMinutes(-30),
        "makita 18v" => prioNow.AddMinutes(-25),
        "sonos beam" => prioNow.AddMinutes(-5),
        "rtx 3070" => prioNow.AddMinutes(-1),
        _ => prioNow
    };
    SharedKeywordSlot? pick1 = prioPicker.PickNextDue(workingFirstSlots, GetPrioDue, utcNowOverride: prioNow, budgetUtilization: 0.40);
    SharedKeywordSlot? pick2 = prioPicker.PickNextDue(workingFirstSlots.Where(s => s != workUrgSlot).ToList(), GetPrioDue, utcNowOverride: prioNow, budgetUtilization: 0.40);
    SharedKeywordSlot? pick3 = prioPicker.PickNextDue(workingFirstSlots.Where(s => s != workUrgSlot && s != workNormSlot).ToList(), GetPrioDue, utcNowOverride: prioNow, budgetUtilization: 0.40);
    // At >=85% hourly budget usage, repair & slow are deferred (null if only those are due), while working still runs!
    SharedKeywordSlot? tightWorking = prioPicker.PickNextDue(workingFirstSlots, GetPrioDue, utcNowOverride: prioNow, budgetUtilization: 0.90);
    SharedKeywordSlot? tightRepairOnly = prioPicker.PickNextDue(new[] { repairSlot!, slowSlot! }, GetPrioDue, utcNowOverride: prioNow, budgetUtilization: 0.90);
    Check("25.8 Working-first priority: working hardware buckets & slots outrank repairs/slow, and repairs/slow defer at >=85% hourly budget usage",
        tierWorkUrg == 0 && tierWorkNorm == 1 && tierRepairOnly == 2 && tierSlowOnly == 2 &&
        repairSlot != null && repairSlot.IsRepairOnly &&
        workUrgSlot != null && !workUrgSlot.IsRepairOnly &&
        pick1?.FetchQuery == "rtx 3070" &&
        pick2?.FetchQuery == "sonos beam" &&
        pick3?.FetchQuery == "ps5 defect" &&
        tightWorking?.FetchQuery == "rtx 3070" &&
        tightRepairOnly == null);

    // 25.9 Pushed-up label when unseen ad's ID is far below watermark (>=1.5M / ~2 days gap) + raised ProcessedIdStore per-scope cap
    ProcessedIdStore pushLabelStore = new ProcessedIdStore();
    DateTime plT0 = new DateTime(2026, 12, 13, 16, 0, 0, DateTimeKind.Utc);
    long realWatermark = 2_300_000_000L;
    // Seed firehose & keyword scopes
    await SearchScheduler.RunFirehoseWithCatchUpAsync(
        fetchPageAsync: _ => Task.FromResult((
            Enumerable.Range(0, 6).Select(i => new Listing { Id = $"m{realWatermark - i}", Title = $"Seed {i}", Price = 100 }).ToList(),
            false)),
        currentWatermark: 0,
        onNormalAdAsync: (_, _, _) => Task.CompletedTask,
        processedIds: pushLabelStore,
        scopeKey: "cat:322/339",
        utcNowOverride: plT0);
    List<Listing> pushedLabelAds = new List<Listing>();
    await SearchScheduler.RunFirehoseWithCatchUpAsync(
        fetchPageAsync: _ => Task.FromResult((
            new List<Listing>
            {
                new Listing { Id = $"m{realWatermark - 2_000_000L}", Title = "Old Pushed-Up ThinkPad", Price = 150, PriceText = "€150" }, // >=1.5M below watermark -> pushed up!
                new Listing { Id = $"m{realWatermark - 840_000L}", Title = "Recent Late-Published ThinkPad", Price = 150, PriceText = "€150" }, // ~1 day below watermark -> genuine new!
                new Listing { Id = $"m{realWatermark}", Title = "Seed 0", Price = 100 }
            },
            false)),
        currentWatermark: realWatermark,
        onNormalAdAsync: (ad, _, isOld) => { if (!isOld) pushedLabelAds.Add(ad); return Task.CompletedTask; },
        processedIds: pushLabelStore,
        scopeKey: "cat:322/339",
        utcNowOverride: plT0.AddMinutes(5));

    // Keyword slot check too
    SearchScheduler.EvaluateKeywordBatch(
        Enumerable.Range(0, 5).Select(i => new Listing { Id = $"m{realWatermark - i}", Title = $"KW {i}", Price = 100 }).ToList(),
        0, pushLabelStore, "slot:thinkpad|322/339", plT0);
    KeywordBatchEvaluation kwPushEval = SearchScheduler.EvaluateKeywordBatch(
        new List<Listing>
        {
            new Listing { Id = $"m{realWatermark - 1_600_000L}", Title = "KW Pushed-Up Laptop", Price = 140, PriceText = "€140" },
            new Listing { Id = $"m{realWatermark - 840_000L}", Title = "KW Late-Published Laptop", Price = 140, PriceText = "€140" },
            new Listing { Id = $"m{realWatermark}", Title = "KW 0", Price = 100 }
        },
        realWatermark, pushLabelStore, "slot:thinkpad|322/339", plT0.AddMinutes(5));
    Listing? fhPushedAd = pushedLabelAds.FirstOrDefault(a => a.Title.Contains("Old Pushed-Up"));
    Listing? fhRecentAd = pushedLabelAds.FirstOrDefault(a => a.Title.Contains("Recent Late-Published"));
    EvaluatedKeywordAd? kwPushedItem = kwPushEval.Items.FirstOrDefault(x => x.Ad.Title.Contains("KW Pushed-Up"));
    EvaluatedKeywordAd? kwRecentItem = kwPushEval.Items.FirstOrDefault(x => x.Ad.Title.Contains("KW Late-Published"));
    string pushedMsgBody = fhPushedAd != null ? Telegram.BuildListingMessageBody(fhPushedAd, "", dutch: false) : "";
    string recentMsgBody = fhRecentAd != null ? Telegram.BuildListingMessageBody(fhRecentAd, "", dutch: false) : "";
    Check("25.9 Pushed-up label & 6k ID cap: unseen ads far below watermark (>=1.5M) get '🔁 pushed up' in firehose & keyword slots, yesterday (~840k) stays normal, and per-scope cap is 6000",
        ProcessedIdStore.MaxIdsPerScope == 6000 &&
        SearchScheduler.PushedUpIdGapThreshold == 1_500_000 &&
        fhPushedAd != null && fhPushedAd.IsPushedUp &&
        fhRecentAd != null && !fhRecentAd.IsPushedUp &&
        kwPushedItem != null && !kwPushedItem.IsOld && kwPushedItem.Ad.IsPushedUp &&
        kwRecentItem != null && !kwRecentItem.IsOld && !kwRecentItem.Ad.IsPushedUp &&
        pushedMsgBody.Contains("🔁 <b>pushed up</b>") &&
        !recentMsgBody.Contains("pushed up"));

    Console.WriteLine("\n=== 26. Multi-Output Notifier Interface & Discord Webhook (Steps 1-4) ===");

    // 26.1 Webhook URL validation, masking, ?wait=true POST URL, PATCH edit URL, and thread_id preservation
    string sampleHook = "https://discord.com/api/webhooks/123456789012345678/AbCdEfGhIjKlMnOpQrStUvWxYz1234567890";
    string threadHook = sampleHook + "?thread_id=987654321098765432";
    DiscordWebhookNotifier hookChecker = new DiscordWebhookNotifier(new HttpClient(), sampleHook);
    DiscordWebhookNotifier threadHookChecker = new DiscordWebhookNotifier(new HttpClient(), threadHook);
    string maskedHook = DiscordWebhookNotifier.MaskWebhookUrl(sampleHook);
    Check("26.1 Discord webhook validation, secret masking, ?wait=true POST URL, and PATCH edit URL (with thread_id)",
        DiscordWebhookNotifier.IsValidWebhookUrl(sampleHook) &&
        DiscordWebhookNotifier.IsValidWebhookUrl(threadHook) &&
        !DiscordWebhookNotifier.IsValidWebhookUrl("http://discord.com/api/webhooks/12345/abcdef123456") &&
        !DiscordWebhookNotifier.IsValidWebhookUrl("https://evil.example/api/webhooks/12345/abcdef123456") &&
        maskedHook.EndsWith("/...7890") && !maskedHook.Contains("AbCdEf") &&
        hookChecker.BuildPostUrl() == sampleHook + "?wait=true" &&
        hookChecker.BuildEditUrl("555666777") == sampleHook + "/messages/555666777" &&
        threadHookChecker.BuildPostUrl() == sampleHook + "?wait=true&thread_id=987654321098765432" &&
        threadHookChecker.BuildEditUrl("555666777") == sampleHook + "/messages/555666777?thread_id=987654321098765432");

    // 26.2 Discord embed payload: DealGrade colors, Steal/Bargain-only pings (reusing ShouldPingLoudly), role mentions, allowed_mentions safety, 4096-char cap
    Listing MakeDiscordAd(DealGrade grade, string aiVerdict = "") => new Listing
    {
        Id = "m900001",
        Source = "Marktplaats",
        Title = "ASUS RTX 3070 Dual 8GB",
        Price = 140,
        PriceText = "€140",
        Link = "/v/computers-en-software/videokaarten/m900001-rtx-3070",
        Photo = "https://images.marktplaats.com/api/v1/listing-mp-p/images/test.jpg",
        City = "Utrecht",
        DistanceKm = 10,
        MatchedSearch = "rtx 3070",
        CatalogNormalPrice = 250,
        CatalogProductName = "RTX 3070",
        CatalogSampleCount = 12,
        DealGrade = grade,
        DealPctUnder = 44,
        DealSavingEuros = 110,
        AiVerdict = aiVerdict,
        PostedAtUtc = new DateTime(2026, 12, 13, 17, 0, 0, DateTimeKind.Utc)
    };
    DiscordWebhookNotifier hereNotifier = new DiscordWebhookNotifier(new HttpClient(), sampleHook, "@here");
    DiscordWebhookNotifier roleNotifier = new DiscordWebhookNotifier(new HttpClient(), sampleHook, "112233445566778899");
    string stealJson = hereNotifier.BuildListingPayloadJson(MakeDiscordAd(DealGrade.Steal), night: false, alert: "STEAL", dutch: false);
    string bargainRoleJson = roleNotifier.BuildListingPayloadJson(MakeDiscordAd(DealGrade.Bargain), night: false, alert: "BARGAIN", dutch: false);
    string goodJson = hereNotifier.BuildListingPayloadJson(MakeDiscordAd(DealGrade.Good), night: false, alert: "", dutch: false);
    string checkJson = hereNotifier.BuildListingPayloadJson(MakeDiscordAd(DealGrade.Check), night: false, alert: "⚠️ CHECK SELLER", dutch: false);
    string bidJson = hereNotifier.BuildListingPayloadJson(MakeDiscordAd(DealGrade.Bidding), night: false, alert: "", dutch: false);
    string maybeStealJson = hereNotifier.BuildListingPayloadJson(MakeDiscordAd(DealGrade.Steal, "MAYBE"), night: false, alert: "STEAL", dutch: false);
    Listing hugeDescAd = MakeDiscordAd(DealGrade.Good);
    hugeDescAd.Hint = new string('X', 5000);
    hugeDescAd.RedFlagLine = new string('Y', 5000);
    string hugeEmbedDesc = DiscordWebhookNotifier.BuildListingEmbedDescription(hugeDescAd, "", dutch: false);
    using JsonDocument stealDoc = JsonDocument.Parse(stealJson);
    using JsonDocument roleDoc = JsonDocument.Parse(bargainRoleJson);
    using JsonDocument goodDoc = JsonDocument.Parse(goodJson);
    using JsonDocument checkDoc = JsonDocument.Parse(checkJson);
    using JsonDocument bidDoc = JsonDocument.Parse(bidJson);
    using JsonDocument maybeDoc = JsonDocument.Parse(maybeStealJson);
    Check("26.2 Discord embed colors, Steal/Bargain-only pings (@here & role mention), allowed_mentions safety, photo/link fields, and 4096-char description cap",
        stealDoc.RootElement.GetProperty("content").GetString() == "@here" &&
        stealDoc.RootElement.GetProperty("embeds")[0].GetProperty("color").GetInt32() == DiscordWebhookNotifier.ColorSteal &&
        stealDoc.RootElement.GetProperty("embeds")[0].GetProperty("image").GetProperty("url").GetString()!.Contains("images.marktplaats.com") &&
        stealDoc.RootElement.GetProperty("embeds")[0].GetProperty("url").GetString()!.StartsWith("https://www.marktplaats.nl/v/") &&
        roleDoc.RootElement.GetProperty("content").GetString() == "<@&112233445566778899>" &&
        roleDoc.RootElement.GetProperty("allowed_mentions").GetProperty("roles")[0].GetString() == "112233445566778899" &&
        roleDoc.RootElement.GetProperty("embeds")[0].GetProperty("color").GetInt32() == DiscordWebhookNotifier.ColorBargain &&
        goodDoc.RootElement.GetProperty("content").GetString() == "" &&
        goodDoc.RootElement.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength() == 0 &&
        goodDoc.RootElement.GetProperty("embeds")[0].GetProperty("color").GetInt32() == DiscordWebhookNotifier.ColorGood &&
        checkDoc.RootElement.GetProperty("content").GetString() == "" &&
        checkDoc.RootElement.GetProperty("embeds")[0].GetProperty("color").GetInt32() == DiscordWebhookNotifier.ColorCheck &&
        bidDoc.RootElement.GetProperty("content").GetString() == "" &&
        bidDoc.RootElement.GetProperty("embeds")[0].GetProperty("color").GetInt32() == DiscordWebhookNotifier.ColorBidding &&
        maybeDoc.RootElement.GetProperty("content").GetString() == "" &&
        hugeEmbedDesc.Length <= DiscordWebhookNotifier.MaxEmbedDescriptionLength);

    // 26.3 Discord POST ?wait=true -> messageId -> PATCH edit on AI verdict, 5/5s rate limiter, and HTTP 429 retry_after handling
    List<(HttpMethod Method, string Url, string Body)> discordCalls = new List<(HttpMethod, string, string)>();
    int discordCallNum = 0;
    using HttpClient mockDiscordHttp = new HttpClient(new MockHandler(async req =>
    {
        string body = req.Content != null ? await req.Content.ReadAsStringAsync() : "";
        discordCalls.Add((req.Method, req.RequestUri?.ToString() ?? "", body));
        discordCallNum++;
        if (discordCallNum == 2)
        {
            // Simulate a 429 Too Many Requests on the PATCH edit to verify retry_after retry!
            return new HttpResponseMessage((System.Net.HttpStatusCode)429)
            {
                Content = new StringContent("""{"message":"You are being rate limited.","retry_after":0.5}""")
            };
        }
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""{"id":"1317200000000000123"}""")
        };
    }));
    DateTime fakeClock = new DateTime(2026, 12, 13, 18, 0, 0, DateTimeKind.Utc);
    List<TimeSpan> recordedDelays = new List<TimeSpan>();
    DiscordWebhookNotifier liveDiscord = new DiscordWebhookNotifier(
        mockDiscordHttp,
        sampleHook,
        "@here",
        utcNowProvider: () => fakeClock,
        delayProvider: ts => { recordedDelays.Add(ts); fakeClock = fakeClock.Add(ts); return Task.CompletedTask; });
    Listing aiEditAd = MakeDiscordAd(DealGrade.Steal);
    AlertSendResult discReceipt = await liveDiscord.SendListingAlertAsync(aiEditAd, night: false, alert: "STEAL", aiPending: true);
    aiEditAd.AiVerdict = "BUY";
    aiEditAd.AiReason = "Clean card, great margin";
    await liveDiscord.EditListingAlertAsync(discReceipt, aiEditAd, "STEAL");
    // Fire 4 more rapid calls to exceed the 5-per-5s rolling window -> must trigger a rate-limit wait!
    for (int i = 0; i < 4; i++)
    {
        await liveDiscord.SendPlainTextAsync($"Ping {i}");
    }
    Check("26.3 Discord POST ?wait=true returns message ID, PATCH edits embed after AI verdict, retries 429 retry_after, and throttles >5 requests per 5s",
        discReceipt.AnySucceeded && discReceipt.DiscordMessageId == "1317200000000000123" &&
        discordCalls[0].Method == HttpMethod.Post && discordCalls[0].Url.EndsWith("?wait=true") &&
        discordCalls[0].Body.Contains("AI grading...") &&
        discordCalls[1].Method == HttpMethod.Patch && discordCalls[1].Url.EndsWith("/messages/1317200000000000123") &&
        discordCalls[2].Method == HttpMethod.Patch && discordCalls[2].Body.Contains("AI: BUY") &&
        recordedDelays.Any(d => Math.Abs(d.TotalSeconds - 0.5) < 0.05) &&
        recordedDelays.Any(d => d >= TimeSpan.FromSeconds(4.0)));

    // 26.4 CompositeAlertNotifier fans out send & AI edit across BOTH Telegram and Discord, and isolates single-channel failure
    int tgSends = 0, tgEdits = 0, discSends = 0, discEdits = 0;
    using HttpClient compTgHttp = new HttpClient(new MockHandler(req =>
    {
        string u = req.RequestUri?.ToString() ?? "";
        if (u.Contains("/sendMessage") || u.Contains("/sendPhoto")) tgSends++;
        if (u.Contains("/editMessage")) tgEdits++;
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"result":{"message_id":4242}}""")
        });
    }));
    using HttpClient compDiscHttp = new HttpClient(new MockHandler(req =>
    {
        if (req.Method == HttpMethod.Post) discSends++;
        if (req.Method == HttpMethod.Patch) discEdits++;
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""{"id":"999888777666"}""")
        });
    }));
    using HttpClient failingTgHttp = new HttpClient(new MockHandler(_ =>
        Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError) { Content = new StringContent("tg down") })));
    Telegram tgChannel = new Telegram(compTgHttp, "FAKE_TOK", "12345");
    DiscordWebhookNotifier discChannel = new DiscordWebhookNotifier(compDiscHttp, sampleHook, "@here");
    CompositeAlertNotifier bothChannels = new CompositeAlertNotifier(new IAlertNotifier[] { tgChannel, discChannel });
    AlertSendResult bothRes = await bothChannels.SendListingAlertAsync(MakeDiscordAd(DealGrade.Steal), night: false, alert: "STEAL", aiPending: true);
    await bothChannels.EditListingAlertAsync(bothRes, MakeDiscordAd(DealGrade.Steal, "BUY"), "STEAL");
    CompositeAlertNotifier resilientChannels = new CompositeAlertNotifier(new IAlertNotifier[]
    {
        new Telegram(failingTgHttp, "FAKE_TOK", "12345"),
        discChannel
    });
    AlertSendResult resilientRes = await resilientChannels.SendListingAlertAsync(MakeDiscordAd(DealGrade.Bargain), night: false, alert: "BARGAIN");
    Check("26.4 CompositeAlertNotifier sends & AI-edits on BOTH Telegram and Discord and still delivers to Discord if Telegram fails",
        bothRes.TelegramMessageId == 4242 && bothRes.DiscordMessageId == "999888777666" &&
        tgSends == 1 && discSends == 2 && tgEdits == 1 && discEdits == 1 &&
        resilientRes.AnySucceeded && resilientRes.TelegramMessageId == 0 && resilientRes.DiscordMessageId == "999888777666");

    // 26.5 Per-user channel routing in UserSession & UserManager (Telegram only, both, Discord-only via AddDiscordUser, reload persistence, backup secret exclusion, /discord command)
    string chUserRoot = Path.Combine(simDir, "channels_user_test");
    Directory.CreateDirectory(chUserRoot);
    List<string> discCmdReplies = new List<string>();
    int discCmdDeletes = 0;
    using HttpClient chTgHttp = new HttpClient(new MockHandler(async req =>
    {
        string u = req.RequestUri?.ToString() ?? "";
        string b = req.Content != null ? await req.Content.ReadAsStringAsync() : "";
        if (u.Contains("/sendMessage")) discCmdReplies.Add(System.Net.WebUtility.UrlDecode(b));
        if (u.Contains("/deleteMessage")) discCmdDeletes++;
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"result":{"message_id":77}}""")
        };
    }));
    string chUsersDir = Path.Combine(chUserRoot, "users");
    UserSession chOwner = new UserSession("111222", true, "Owner", chUserRoot, "FAKE_TOK", "1011AB", 25, true, chTgHttp, new HttpClient());
    bool initTgOnly = chOwner.Channels.HasTelegram && !chOwner.Channels.HasDiscord && chOwner.Notifier.ChannelName == "telegram";
    UserManager chMgr = new UserManager(chOwner, "FAKE_TOK", chTgHttp, new HttpClient(), (_, _) => { }, usersRootDirOverride: chUsersDir);
    CommandHandler chCmd = new CommandHandler(
        chOwner, chMgr, new Dictionary<int, string>(),
        _ => "ok", (_, _) => Task.FromResult<Listing?>(null), (_, _) => Task.FromResult("ok"),
        (_, _) => Task.FromResult(new PriceCheckResult()), () => { });
    // Connect Discord via /discord <webhook> -> deletes secret message, enables Telegram + Discord
    await chCmd.HandleMessage($"/discord {sampleHook}", null, messageId: 901);
    bool bothActive = chOwner.Channels.HasTelegram && chOwner.Channels.HasDiscord && chOwner.Notifier.ChannelName == "telegram+discord";
    // Verify channels.json is NEVER leaked inside CreateBackupZip()!
    byte[] backupBytes = chOwner.CreateBackupZip();
    bool backupContainsChannels = false;
    using (var zipCheck = new System.IO.Compression.ZipArchive(new MemoryStream(backupBytes), System.IO.Compression.ZipArchiveMode.Read))
    {
        backupContainsChannels = zipCheck.Entries.Any(e => e.Name.Equals("channels.json", StringComparison.OrdinalIgnoreCase));
    }
    // Toggle Telegram OFF (Discord-only for owner) -> allowed since Discord is active; disabling BOTH is blocked!
    bool tgOffOk = chMgr.ConfigureUserChannels(chOwner.ChatId, telegramEnabled: false, null, null, null, out _);
    bool discordOnlyActive = !chOwner.Channels.HasTelegram && chOwner.Channels.HasDiscord && chOwner.Notifier.ChannelName == "discord";
    bool disableAllBlocked = !chMgr.ConfigureUserChannels(chOwner.ChatId, telegramEnabled: false, null, discordEnabled: false, null, out _);
    // Add a Discord-only friend via UserManager.AddDiscordUser and verify reload persistence via LoadInvitedUsers()
    bool addedFriend = chMgr.AddDiscordUser("Alex", sampleHook, "3011AA", 20, "@here", out UserSession? discFriend, out _);
    UserManager chMgrReloaded = new UserManager(chOwner, "FAKE_TOK", chTgHttp, new HttpClient(), (_, _) => { }, usersRootDirOverride: chUsersDir);
    chMgrReloaded.LoadInvitedUsers();
    UserSession? reloadedFriend = discFriend != null ? chMgrReloaded.GetByChatId(discFriend.ChatId) : null;
    Check("26.5 Per-user channels support Telegram-only, Telegram+Discord, Discord-only, /discord secret-message deletion, backup exclusion of channels.json, and Discord-only friends across restart",
        initTgOnly &&
        discCmdDeletes == 1 &&
        bothActive &&
        !backupContainsChannels &&
        tgOffOk && discordOnlyActive && disableAllBlocked &&
        addedFriend && discFriend != null && !discFriend.Channels.HasTelegram && discFriend.Channels.HasDiscord && discFriend.Notifier.ChannelName == "discord" &&
        reloadedFriend != null && !reloadedFriend.Channels.HasTelegram && reloadedFriend.Channels.HasDiscord && reloadedFriend.Notifier.ChannelName == "discord");

    Console.WriteLine("\n=== 27. Full Interactive Discord Bot (Nexora Bots / #marktplaats-mustafa + Dual Telegram) ===");

    // 27.1 DiscordBotConfig defaults ("nexora bots" / "marktplaats-mustafa") and secrets.txt loading
    string discCfgSecrets = Path.Combine(simDir, "discord_bot_secrets.txt");
    File.WriteAllLines(discCfgSecrets, new[]
    {
        "FAKE_TG_TOKEN",
        "123456789",
        "1011AB",
        "25",
        "DISCORD_BOT_TOKEN=MTIzNDU2Nzg5MDEyMzQ1Njc4.fake.token_value",
        "DISCORD_PING_MENTION=@here",
        "DISCORD_ALLOWED_USER_IDS=9001,9002"
    });
    DiscordBotConfig loadedDiscCfg = DiscordBotConfig.Load(discCfgSecrets);
    Check("27.1 DiscordBotConfig loads token & allowed users from secrets.txt with default guild 'nexora bots' and channel 'marktplaats-mustafa'",
        loadedDiscCfg.IsConfigured &&
        loadedDiscCfg.GuildName == "nexora bots" &&
        loadedDiscCfg.ChannelName == "marktplaats-mustafa" &&
        loadedDiscCfg.PingMention == "@here" &&
        loadedDiscCfg.AllowedUserIds.Contains("9001") &&
        loadedDiscCfg.AllowedUserIds.Contains("9002"));

    // 27.2 DiscordComponentConverter converts listing buttons & auto-packs tall >5-row menus into <=5x5 grid with unique custom_ids
    string alertButtonsJson = Telegram.ListingButtons("https://www.marktplaats.nl/v/test/m12345", "m12345", watching: false, dutch: false);
    var alertRows = DiscordComponentConverter.ConvertTelegramMarkup(alertButtonsJson);
    List<object[]> tallRows = new List<object[]>();
    for (int rowIdx = 0; rowIdx < 11; rowIdx++)
    {
        tallRows.Add(new[]
        {
            Telegram.CallbackButton($"Option {rowIdx}A", $"set:opt{rowIdx}a"),
            Telegram.CallbackButton($"Option {rowIdx}B", $"set:opt{rowIdx}b")
        });
    }
    var packedRows = DiscordComponentConverter.ConvertTelegramMarkup(Telegram.InlineKeyboard(tallRows));
    int packedTotalBtns = packedRows.Sum(row => ((List<Dictionary<string, object>>)row["components"]).Count);
    HashSet<string> packedUniqueIds = new HashSet<string>(
        packedRows.SelectMany(row => ((List<Dictionary<string, object>>)row["components"]).Select(b => (string)b["custom_id"])));
    var alertRow0Btns = (List<Dictionary<string, object>>)alertRows[0]["components"];
    var alertRow1Btns = (List<Dictionary<string, object>>)alertRows[1]["components"];
    Check("27.2 DiscordComponentConverter maps link/watch/copy/good/junk buttons with proper styles and auto-packs 11-row (22-button) menus into 5 rows without dropping buttons",
        alertRows.Count == 2 &&
        (int)alertRow0Btns[0]["style"] == 5 && ((string)alertRow0Btns[0]["url"]).Contains("m12345") &&
        (string)alertRow0Btns[1]["custom_id"] == "w:m12345" &&
        (int)alertRow1Btns[1]["style"] == 3 && (string)alertRow1Btns[1]["custom_id"] == "fb:good:m12345" &&
        (int)alertRow1Btns[2]["style"] == 4 && (string)alertRow1Btns[2]["custom_id"] == "fb:bad:m12345" &&
        packedRows.Count == 5 && packedTotalBtns == 22 && packedUniqueIds.Count == 22);

    // 27.3-27.5 End-to-end DiscordBotService: READY + GUILD_CREATE ("Nexora Bots" -> #marktplaats-mustafa), slash command registration,
    // slash command /price & /menu, button click (fb:good & w:), plain message /add, and dual Telegram + Discord Bot alerts & AI edits!
    string dualDir = Path.Combine(simDir, "dual_tg_discord_test");
    Directory.CreateDirectory(dualDir);
    List<(HttpMethod Method, string Url, string Body)> botRestCalls = new List<(HttpMethod, string, string)>();
    int dualTgSendCount = 0, dualTgEditCount = 0;
    using HttpClient dualMockHttp = new HttpClient(new MockHandler(async req =>
    {
        string url = req.RequestUri?.ToString() ?? "";
        string body = req.Content != null ? await req.Content.ReadAsStringAsync() : "";
        if (url.Contains("api.telegram.org"))
        {
            if (url.Contains("/sendMessage") || url.Contains("/sendPhoto")) dualTgSendCount++;
            if (url.Contains("/editMessage")) dualTgEditCount++;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true,"result":{"message_id":7001}}""")
            };
        }

        botRestCalls.Add((req.Method, url, body));
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""{"id":"1317200000000008888"}""")
        };
    }));
    UserSession dualOwner = new UserSession("111999", true, "Owner", dualDir, "FAKE_TG", "1011AB", 25, true, dualMockHttp, new HttpClient());
    UserManager dualMgr = new UserManager(dualOwner, "FAKE_TG", dualMockHttp, new HttpClient(), (_, _) => { }, usersRootDirOverride: Path.Combine(dualDir, "users"));
    DiscordBotConfig dualBotCfg = new DiscordBotConfig
    {
        BotToken = "FAKE_BOT_TOKEN",
        GuildName = "nexora bots",
        ChannelName = "marktplaats-mustafa",
        PingMention = "@here",
        AllowedUserIds = new HashSet<string>(StringComparer.Ordinal) { "777111" }
    };
    DateTime dualClock = new DateTime(2026, 12, 13, 18, 30, 0, DateTimeKind.Utc);
    DiscordBotNotifier dualBotNotifier = new DiscordBotNotifier(
        dualMockHttp,
        dualBotCfg.BotToken,
        "",
        pingMention: dualBotCfg.PingMention,
        utcNowProvider: () => dualClock,
        delayProvider: ts => { dualClock = dualClock.Add(ts); return Task.CompletedTask; });
    CommandHandler dualDiscordCmd = new CommandHandler(
        dualOwner,
        dualMgr,
        new Dictionary<int, string>(),
        _ => "Status OK",
        (_, _) => Task.FromResult<Listing?>(null),
        (_, _) => Task.FromResult("ok"),
        (u, q) => Task.FromResult(PriceLookup.LookupOffline(q, u.History, u.SoldTracker, testCatalog)),
        () => { },
        transport: dualBotNotifier);
    bool channelReadyFired = false;
    DiscordBotService dualBotSvc = new DiscordBotService(
        dualBotCfg,
        dualBotNotifier,
        dualDiscordCmd,
        onChannelReady: (_, _) =>
        {
            channelReadyFired = true;
            dualOwner.AttachDiscordBot(dualBotNotifier, dualBotCfg.ChannelName);
        });

    // Simulate Gateway READY + unrelated guild + "Nexora Bots" guild with voice channel + text channel #marktplaats-mustafa
    await dualBotSvc.HandleGatewayDispatchJsonAsync("READY",
        """{"session_id":"sess-1","resume_gateway_url":"wss://gateway.discord.gg","application":{"id":"999000111222"},"user":{"id":"999000111222","username":"MarktplaatsBot"}}""");
    await dualBotSvc.HandleGatewayDispatchJsonAsync("GUILD_CREATE",
        """{"id":"111111","name":"Other Server","channels":[{"id":"222222","name":"marktplaats-mustafa","type":0}]}""");
    bool ignoredOtherGuild = !channelReadyFired && dualBotSvc.ChannelId == "";
    await dualBotSvc.HandleGatewayDispatchJsonAsync("GUILD_CREATE",
        """{"id":"555000111","name":"Nexora Bots","channels":[{"id":"555000199","name":"marktplaats-mustafa","type":2},{"id":"555000222","name":"marktplaats-mustafa","type":0}]}""");

    // Dual Telegram + Discord Bot alert send + delayed AI edit
    Listing dualAd = MakeDiscordAd(DealGrade.Steal);
    dualAd.Id = "m99887766";
    AlertSendResult dualSendRes = await dualOwner.Notifier.SendListingAlertAsync(dualAd, night: false, alert: "STEAL", aiPending: true);
    dualOwner.RememberSentMessage(dualAd, dualSendRes.TelegramMessageId);
    if (long.TryParse(dualSendRes.DiscordMessageId, out long discSnowflake))
    {
        dualOwner.RememberMessageAlias(dualAd, discSnowflake);
    }
    dualAd.AiVerdict = "BUY";
    dualAd.AiReason = "Verified dual AI edit";
    await dualOwner.Notifier.EditListingAlertAsync(dualSendRes, dualAd, "STEAL");

    // Simulate Discord Slash Command: /price item:"rtx 3070"
    await dualBotSvc.HandleGatewayDispatchJsonAsync("INTERACTION_CREATE",
        """{"id":"int-slash-1","type":2,"token":"tok-slash-1","application_id":"999000111222","channel_id":"555000222","member":{"user":{"id":"777111","bot":false}},"data":{"name":"price","options":[{"name":"item","type":3,"value":"rtx 3070"}]}}""");

    // Simulate Discord Button Click: Watch (w:m99887766) & Good feedback (fb:good:m99887766)
    await dualBotSvc.HandleGatewayDispatchJsonAsync("INTERACTION_CREATE",
        """{"id":"int-btn-1","type":3,"token":"tok-btn-1","application_id":"999000111222","channel_id":"555000222","message":{"id":"1317200000000008888"},"member":{"user":{"id":"777111","bot":false}},"data":{"custom_id":"w:m99887766"}}""");
    await dualBotSvc.HandleGatewayDispatchJsonAsync("INTERACTION_CREATE",
        """{"id":"int-btn-2","type":3,"token":"tok-btn-2","application_id":"999000111222","channel_id":"555000222","message":{"id":"1317200000000008888"},"member":{"user":{"id":"777111","bot":false}},"data":{"custom_id":"fb:good:m99887766"}}""");

    // Simulate plain Discord message in #marktplaats-mustafa: /add ps5; 250 (plus verify unauthorized users, bots & wrong channels are ignored)
    await dualBotSvc.HandleGatewayDispatchJsonAsync("MESSAGE_CREATE",
        """{"id":"1317200000000009001","channel_id":"555000222","author":{"id":"777111","bot":false},"content":"/add ps5; 250"}""");
    await dualBotSvc.HandleGatewayDispatchJsonAsync("MESSAGE_CREATE",
        """{"id":"1317200000000009002","channel_id":"999999999","author":{"id":"777111","bot":false},"content":"/add switch; 150"}""");
    await dualBotSvc.HandleGatewayDispatchJsonAsync("MESSAGE_CREATE",
        """{"id":"1317200000000009003","channel_id":"555000222","author":{"id":"999000111222","bot":true},"content":"/add xbox; 150"}""");
    await dualBotSvc.HandleGatewayDispatchJsonAsync("MESSAGE_CREATE",
        """{"id":"1317200000000009004","channel_id":"555000222","author":{"id":"888222","bot":false},"content":"/add intruder; 999"}""");
    await dualBotSvc.HandleGatewayDispatchJsonAsync("INTERACTION_CREATE",
        """{"id":"int-unauth-1","type":2,"token":"tok-unauth-1","application_id":"999000111222","channel_id":"555000222","member":{"user":{"id":"888222","bot":false}},"data":{"name":"add","options":[{"name":"input","type":3,"value":"hacked; 500"}]}}""");

    // Verify fail-closed behavior when DISCORD_ALLOWED_USER_IDS is empty: nobody is allowed + warning logged!
    DiscordBotConfig emptyAllowCfg = new DiscordBotConfig
    {
        BotToken = "FAKE_BOT_TOKEN",
        GuildName = "nexora bots",
        ChannelName = "marktplaats-mustafa",
        ChannelId = "555000222"
    };
    DiscordBotService lockedBotSvc = new DiscordBotService(emptyAllowCfg, dualBotNotifier, dualDiscordCmd);
    await lockedBotSvc.HandleGatewayDispatchJsonAsync("MESSAGE_CREATE",
        """{"id":"1317200000000009005","channel_id":"555000222","author":{"id":"777111","bot":false},"content":"/add shouldblock; 100"}""");
    await lockedBotSvc.HandleGatewayDispatchJsonAsync("INTERACTION_CREATE",
        """{"id":"int-locked-1","type":2,"token":"tok-locked-1","application_id":"999000111222","channel_id":"555000222","member":{"user":{"id":"777111","bot":false}},"data":{"name":"add","options":[{"name":"input","type":3,"value":"shouldblock2; 100"}]}}""");
    string recentDiscordLogs = BotLog.GetRecent(20);
    bool emptyAllowDenied = !lockedBotSvc.IsUserAllowed("777111") &&
                            recentDiscordLogs.Contains("DISCORD_ALLOWED_USER_IDS is empty") &&
                            botRestCalls.Any(c => c.Url.Contains("/interactions/int-locked-1/tok-locked-1/callback") && c.Body.Contains("\"type\":4") && c.Body.Contains("\"flags\":64"));
    bool unauthUserDenied = !dualBotSvc.IsUserAllowed("888222") &&
                            botRestCalls.Any(c => c.Url.Contains("/interactions/int-unauth-1/tok-unauth-1/callback") && c.Body.Contains("\"type\":4") && c.Body.Contains("\"flags\":64"));

    bool registeredSlashCmds = botRestCalls.Any(c => c.Method == HttpMethod.Put && c.Url.Contains("/applications/999000111222/guilds/555000111/commands") && c.Body.Contains("\"menu\"") && c.Body.Contains("\"price\""));
    bool slashAckedAndPatched = botRestCalls.Any(c => c.Url.Contains("/interactions/int-slash-1/tok-slash-1/callback") && c.Body.Contains("\"type\":5")) &&
                                botRestCalls.Any(c => c.Method == HttpMethod.Patch && c.Url.Contains("/webhooks/999000111222/tok-slash-1/messages/@original") && c.Body.Contains("RTX 3070"));
    bool buttonAckedAndEphemeral = botRestCalls.Any(c => c.Url.Contains("/interactions/int-btn-2/tok-btn-2/callback") && c.Body.Contains("\"type\":6")) &&
                                   botRestCalls.Any(c => c.Method == HttpMethod.Post && c.Url.Contains("/webhooks/999000111222/tok-btn-2") && c.Body.Contains("\"flags\":64"));
    bool discordAlertHadButtons = botRestCalls.Any(c => c.Method == HttpMethod.Post && c.Url.Contains("/channels/555000222/messages") && c.Body.Contains("\"custom_id\":\"w:m99887766\"") && c.Body.Contains("@here"));
    bool discordAlertEditedAi = botRestCalls.Any(c => c.Method == HttpMethod.Patch && c.Url.Contains("/channels/555000222/messages/1317200000000008888") && c.Body.Contains("Verified dual AI edit"));

    Check("27.3-27.5 Full Discord Bot resolves 'Nexora Bots' -> #marktplaats-mustafa, registers slash commands, runs dual Telegram+Discord alerts & AI edits, handles /price, Watch/Good buttons & /add, and fails closed when AllowedUserIds is empty or user is unauthorized",
        ignoredOtherGuild && channelReadyFired &&
        dualBotSvc.GuildId == "555000111" && dualBotSvc.ChannelId == "555000222" &&
        dualOwner.FormatActiveChannels() == "Telegram + Discord Bot (#marktplaats-mustafa)" &&
        registeredSlashCmds &&
        dualTgSendCount == 1 && dualTgEditCount == 1 &&
        dualSendRes.TelegramMessageId == 7001 && dualSendRes.DiscordMessageId == "1317200000000008888" &&
        discordAlertHadButtons && discordAlertEditedAi &&
        slashAckedAndPatched && buttonAckedAndEphemeral &&
        emptyAllowDenied && unauthUserDenied &&
        dualOwner.Watchlist.Contains("m99887766") &&
        dualOwner.SearchList.Count == 1 && dualOwner.SearchList.GetRulesSnapshot()[0].Query == "ps5");

    Console.WriteLine("\n=== 28. Bundle Fix, Title-Only Accessories, PS5 Pro/Under-Max AI, Controllers/Games, Repost, Multi-Rule, Deduped Skip, Quiet Discord, Warmup, Sold Detail, Unified Typical & Laptop Keyboard Era ===");

    // 28.1 Bundle bug: German/Dutch/English bundle words (mit/inkl./inklusive/und), past commas, main product before word, and 'HDMI kabel voor PS5' MUST still skip
    string[] ps5BundleSkips = new[] { "controller", "games", "kabel", "hoes", "barst" };
    Check("28.1 Bundle bug: mit/inkl./inklusive/und & past-comma bundles pass both accessory & skip words while 'HDMI kabel voor PS5' and standalone accessories still skip",
        Filters.FindAccessoryWord("HDMI kabel voor PS5", "ps5") == "kabel" &&
        Filters.FindSkipWord("HDMI kabel voor PS5", "", ps5BundleSkips, "ps5") == "kabel" &&
        Filters.FindAccessoryWord("Tasche mit HDMI Kabel für PS5", "ps5") == "kabel" &&
        Filters.FindAccessoryWord("Tasche und HDMI Kabel für PS5", "ps5") == "kabel" &&
        Filters.FindAccessoryWord("Stevige en mooie houder voor iPhone", "iphone") == "houder" &&
        Filters.FindAccessoryWord("PS5 mit 2 Controllern, HDMI Kabel, OVP", "ps5") == "" &&
        Filters.FindSkipWord("PS5 mit 2 Controllern, HDMI Kabel, OVP", "", ps5BundleSkips, "ps5") == "" &&
        Filters.FindAccessoryWord("PlayStation 5 inkl. Controller, Ladestation, HDMI Kabel", "ps5") == "" &&
        Filters.FindSkipWord("PlayStation 5 inkl. Controller, Ladestation, HDMI Kabel", "", ps5BundleSkips, "ps5") == "" &&
        Filters.FindAccessoryWord("Switch OLED inklusive Dock, Tasche, Hülle, Kabel", "switch") == "" &&
        Filters.FindAccessoryWord("Nintendo Switch und 2 Spiele, Hülle, Kabel", "switch") == "" &&
        Filters.FindSkipWord("PS5 Disc Edition 1TB, 2 controllers, 3 games, HDMI kabel", "", ps5BundleSkips, "ps5") == "" &&
        Filters.FindSkipWord("PS5, alleen controller", "", ps5BundleSkips, "ps5") == "controller" &&
        Filters.FindSkipWord("PS5 Controller los", "", ps5BundleSkips, "ps5") == "controller" &&
        Filters.FindSkipWord("PS5 met barst in behuizing", "", ps5BundleSkips, "ps5") == "barst" &&
        ProductCatalog.MatchStrict("PS5 Disc mit 2 Controllern, HDMI Kabel, OVP", "ps5")?.Key == "ps5-disc");

    // 28.2 Accessory skip words checked ONLY in title, never in description (iPad Pro 'hoes' miss) while fault skip words still check description
    string[] ipadSkips = new[] { "hoes", "hoesje", "pencil", "barst", "icloud" };
    Check("28.2 Accessory words (hoes/hoesje/pencil) check title only (iPad Pro description 'altijd in een hoes' passes), while fault words (barst/icloud) still catch description",
        Filters.FindSkipWord("iPad Pro 12.9 M1 256GB", "Altijd in een hoes gezeten, werkt perfect met Apple Pencil.", ipadSkips, "ipad pro") == "" &&
        Filters.FindSkipWord("Hoesje voor iPad Pro 12.9", "Nette staat", ipadSkips, "ipad pro") == "hoes" &&
        Filters.FindSkipWord("iPad Pro 12.9 M1 256GB", "Kleine barst in het glas linksonder", ipadSkips, "ipad pro") == "barst" &&
        Filters.FindSkipWord("iPad Pro 12.9 M1 256GB", "Zit nog een iCloud lock op", ipadSkips, "ipad pro") == "icloud");

    // 28.3 PS5 Pro ~€700 fallback price + AI must not reject (SKIP) purely on price when asking price <= line max
    ProductCatalog emptyPs5Catalog = new ProductCatalog();
    ListingHistory emptyPs5Hist = new ListingHistory(Path.Combine(simDir, "empty_ps5_hist"));
    SoldTracker emptyPs5Sold = new SoldTracker(Path.Combine(simDir, "empty_ps5_sold"));
    SearchRule ps5ProRule = new SearchRule { Query = "ps5 pro", MaxPrice = 550, Category = "356", SubCategory = 2954 };
    Listing ps5ProAd = new Listing { Title = "PlayStation 5 Pro 2TB compleet", Price = 520, CategoryId = 2954, Condition = "Gebruikt" };
    CatalogPriceResolution? ps5ProCat = emptyPs5Catalog.ResolveForListing(ps5ProAd, ps5ProRule, emptyPs5Hist, emptyPs5Sold);
    string ps5PromptUnderMax = AiGrader.BuildPrompt(ps5ProAd, ps5ProRule);

    Listing aiPriceSkipUnderMax = new Listing
    {
        Title = "PS5 Pro 2TB",
        Price = 520,
        TypicalPrice = 700,
        TypicalCount = 10,
        ComputedMaxBuy = 440,
        AiVerdict = "SKIP",
        AiReason = "Overpriced vs €253 max resale margin"
    };
    Filters.ApplyVerdictGuards(aiPriceSkipUnderMax, ps5ProRule, effectiveMaxPrice: 550);

    Listing aiBuyOverMaxBuyUnderLineMax = new Listing
    {
        Title = "PS5 Pro 2TB",
        Price = 520,
        TypicalPrice = 700,
        TypicalCount = 10,
        ComputedMaxBuy = 350,
        EstimatedProfit = 50,
        AiVerdict = "BUY",
        AiReason = "Good condition"
    };
    Filters.ApplyVerdictGuards(aiBuyOverMaxBuyUnderLineMax, ps5ProRule, effectiveMaxPrice: 550);

    Listing aiRealRedFlagUnderMax = new Listing
    {
        Title = "PS5 Pro 2TB",
        Price = 200,
        AiVerdict = "SKIP",
        AiReason = "Empty box only, no console included"
    };
    Filters.ApplyVerdictGuards(aiRealRedFlagUnderMax, ps5ProRule, effectiveMaxPrice: 550);

    Check("28.3 PS5 Pro fallback is ~€700, AI prompt enforces under-max no-SKIP rule, price-only SKIP under max lifts to MAYBE, while real non-price red flags (empty box) stay SKIP",
        ps5ProCat != null && ps5ProCat.NormalPrice == 700 && ps5ProCat.IsFallback &&
        ps5PromptUnderMax.Contains("NEVER return verdict \"SKIP\" based on price") &&
        aiPriceSkipUnderMax.AiVerdict == "MAYBE" && aiPriceSkipUnderMax.AiReason.Contains("under line max") &&
        aiBuyOverMaxBuyUnderLineMax.AiVerdict == "MAYBE" &&
        aiRealRedFlagUnderMax.AiVerdict == "SKIP");

    // 28.4 & 28.5 Controllers & Games as their own product types (no console scam flag or console checklist) + tailored checklists across product types
    SearchRule cat356Rule = new SearchRule { Query = "ps5", Category = "356", SubCategory = 2954 };
    Listing standaloneCtrl = new Listing { Title = "PS5 DualSense Edge controller wit", Price = 40, TypicalPrice = 150, TypicalCount = 12, CategoryId = 356 };
    Listing standaloneGame = new Listing { Title = "PS5 spel Spider-Man 2 nieuw", Price = 15, TypicalPrice = 50, TypicalCount = 12, CategoryId = 356 };
    Listing realConsole = new Listing { Title = "PS5 Disc Edition 1TB met 2 controllers", Price = 140, TypicalPrice = 360, TypicalCount = 12, CategoryId = 356 };
    string clCtrl = Filters.GetRedFlagChecklist(standaloneCtrl, cat356Rule, dutch: false);
    string clGame = Filters.GetRedFlagChecklist(standaloneGame, cat356Rule, dutch: false);
    string clConsole = Filters.GetRedFlagChecklist(realConsole, cat356Rule, dutch: false);
    string clTablet = Filters.GetRedFlagChecklist(new Listing { Title = "iPad Pro 12.9 M2" }, new SearchRule { Query = "ipad pro" }, dutch: false);
    string clMobo = Filters.GetRedFlagChecklist(new Listing { Title = "ASUS ROG B650E-F moederbord" }, new SearchRule { Query = "b650 moederbord" }, dutch: false);
    string clMiniPc = Filters.GetRedFlagChecklist(new Listing { Title = "Lenovo ThinkCentre M720q Tiny" }, new SearchRule { Query = "m720q" }, dutch: false);
    string clSonos = Filters.GetRedFlagChecklist(new Listing { Title = "Sonos Era 100 zwart" }, new SearchRule { Query = "sonos era 100" }, dutch: false);
    string clMakita = Filters.GetRedFlagChecklist(new Listing { Title = "Makita DDF484 18V boormachine" }, new SearchRule { Query = "makita" }, dutch: false);
    Check("28.4-28.5 Controllers & games are isolated product types (no console scam flag or HDMI checklist) and all major product types have tailored checklists",
        Filters.ClassifyProductType(standaloneCtrl, cat356Rule) == Filters.ProductCategoryType.Controller &&
        Filters.ClassifyProductType(standaloneGame, cat356Rule) == Filters.ProductCategoryType.Game &&
        Filters.ClassifyProductType(realConsole, cat356Rule) == Filters.ProductCategoryType.Console &&
        !Filters.IsScamHeavyCategory(standaloneCtrl, cat356Rule) && !Filters.IsTooGoodToBeTrue(standaloneCtrl, cat356Rule) &&
        !Filters.IsScamHeavyCategory(standaloneGame, cat356Rule) && !Filters.IsTooGoodToBeTrue(standaloneGame, cat356Rule) &&
        Filters.IsScamHeavyCategory(realConsole, cat356Rule) && Filters.IsTooGoodToBeTrue(realConsole, cat356Rule) &&
        clCtrl.Contains("drift") && !clCtrl.Contains("HDMI") &&
        clGame.Contains("scratches") && !clGame.Contains("HDMI") &&
        clConsole.Contains("HDMI") &&
        clTablet.Contains("Pencil") &&
        clMobo.Contains("socket pins") &&
        clMiniPc.Contains("Computrace") &&
        clSonos.Contains("S2") &&
        clMakita.Contains("chuck"));

    // 28.6 Repost false positive on generic titles: reject generic title-only, accept photo match, description match, or long unique title
    ListingHistory repHist = new ListingHistory(Path.Combine(simDir, "repost_fp_hist"));
    repHist.Remember(new Listing
    {
        Id = "rp-1",
        Title = "PS5 Slim",
        Description = "Gewone nette staat",
        SellerName = "SellerOne",
        CategoryId = 2954,
        Price = 340
    }, "ps5|356/2954");
    repHist.Remember(new Listing
    {
        Id = "rp-2",
        Title = "PlayStation 5 Disc Edition nieuw in doos",
        Description = "Op te halen in Utrecht centrum bij het station, factuur van Coolblue uit februari aanwezig.",
        SellerName = "SellerTwo",
        CategoryId = 2954,
        Price = 360
    }, "ps5|356/2954");
    repHist.SetPhotoHash("rp-1", "d:abcdef0123456789");

    Listing genericDiffSeller = new Listing { Id = "rp-3", Title = "PS5 Slim", Description = "Hele andere omschrijving van een andere verkoper in Rotterdam", SellerName = "SellerThree", CategoryId = 2954, Price = 350 };
    Listing genericBoilerplateDiffSeller = new Listing { Id = "rp-4", Title = "PlayStation 5 Disc Edition nieuw in doos", Description = "Andere tekst", SellerName = "SellerFour", CategoryId = 2954, Price = 370 };
    Listing genericSamePhoto = new Listing { Id = "rp-5", Title = "PS5 Slim", Description = "Korte tekst", SellerName = "SellerFive", CategoryId = 2954, Price = 320, PhotoHash = "d:abcdef0123456789" };
    Listing genericSameDesc = new Listing { Id = "rp-6", Title = "PlayStation 5 Disc Edition nieuw in doos", Description = "Op te halen in Utrecht centrum bij het station, factuur van Coolblue uit februari aanwezig.", SellerName = "SellerSix", CategoryId = 2954, Price = 310 };
    Check("28.6 Generic titles ('PS5 Slim', 'PlayStation 5 Disc Edition nieuw in doos') do NOT false-positive as cross-seller reposts unless photo, description, or long unique title matches",
        repHist.FindRepost(genericDiffSeller, out _, out _) == null &&
        repHist.FindRepost(genericBoilerplateDiffSeller, out _, out _) == null &&
        repHist.FindRepost(genericSamePhoto, out bool rpByPhoto, out bool rpCrossPhoto) != null && rpByPhoto && rpCrossPhoto &&
        repHist.FindRepost(genericSameDesc, out bool rpByDescPhoto, out bool rpCrossDesc) != null && !rpByDescPhoto && rpCrossDesc &&
        !ListingHistory.IsLongUniqueTitle(ListingHistory.NormalizeTitleForRepost("PS5 Slim")) &&
        !ListingHistory.IsLongUniqueTitle(ListingHistory.NormalizeTitleForRepost("PlayStation 5 Disc Edition nieuw in doos")) &&
        ListingHistory.IsLongUniqueTitle(ListingHistory.NormalizeTitleForRepost("Sony PlayStation 5 Disc Edition met 2 controllers!")));

    // 28.7 Multi-rule matching (M1 Air case): 'macbook air m1; 450' wins over 'macbook air; 250' when €390 M1 Air arrives via the €250 rule
    List<SearchRule> m1UserRules = new List<SearchRule>
    {
        new SearchRule { Query = "macbook air", MaxPrice = 250, Category = "322", SubCategory = 325 },
        new SearchRule { Query = "macbook air m1", MaxPrice = 450, Category = "322", SubCategory = 325 },
        new SearchRule { Query = "ps5", MaxPrice = 300, Category = "356", SubCategory = 2954 }
    };
    Listing m1AirListing = new Listing { Id = "m99001122", Source = "Marktplaats", Title = "Apple MacBook Air M1 256GB 2020", Price = 390, CategoryId = 325 };
    List<string> orderedM1Candidates = SearchScheduler.OrderCandidateRulesForListing(
        m1AirListing,
        m1UserRules,
        new[] { m1UserRules[0].Key }); // seeded ONLY with the cheaper "macbook air; 250" rule!
    Check("28.7 Multi-rule matching expands overlapping rules and prioritizes 'macbook air m1; 450' ahead of 'macbook air; 250' for a €390 M1 Air",
        orderedM1Candidates.Count == 2 &&
        orderedM1Candidates[0] == m1UserRules[1].Key &&
        orderedM1Candidates[1] == m1UserRules[0].Key);

    // 28.8 Skip feed dedupes by ad ID (no duplicate rows or double breakdown counts) and clears stale skipped row once sent
    ActivityFeed dedupeFeed = new ActivityFeed();
    Listing dupSkipAd = new Listing { Id = "m77711122", Title = "MacBook Air M1", Price = 390, PriceText = "€390" };
    dedupeFeed.RecordSkipped(dupSkipAd, "macbook air", "Over max price (€390 > €250)", "price");
    dedupeFeed.RecordSkipped(dupSkipAd, "macbook", "Over max price (€390 > €200)", "price");
    dedupeFeed.RecordSkipped(dupSkipAd, "laptop", "Over max price (€390 > €300)", "price");
    int skippedRowsBeforeSend = dedupeFeed.GetRecent("skipped", 50).Count;
    int priceSkipsCounted = dedupeFeed.GetSkipBreakdown().Price;
    dedupeFeed.RecordSent(dupSkipAd, "BARGAIN");
    int skippedRowsAfterSend = dedupeFeed.GetRecent("skipped", 50).Count;
    int sentRowsAfterSend = dedupeFeed.GetRecent("sent", 50).Count;
    Check("28.8 ActivityFeed dedupes skipped events and daily SkipBreakdown by ad ID and clears stale skipped row on RecordSent",
        skippedRowsBeforeSend == 1 && priceSkipsCounted == 1 &&
        skippedRowsAfterSend == 0 && sentRowsAfterSend == 1);

    // 28.9 Discord reconnect noise kept out of BotLog.RecentLines; alerts only after 3 consecutive failed reconnects and resets on READY/RESUMED
    List<string> discordConnAlerts = new List<string>();
    DiscordBotService quietDiscSvc = new DiscordBotService(
        dualBotCfg,
        dualBotNotifier,
        dualDiscordCmd,
        onConnectionAlert: msg => discordConnAlerts.Add(msg));
    string uniqueReconnMarker = "test-reconn-token-8821";
    bool f1Alert = quietDiscSvc.RecordReconnectFailure($"{uniqueReconnMarker}-1");
    bool f2Alert = quietDiscSvc.RecordReconnectFailure($"{uniqueReconnMarker}-2");
    bool loggedBeforeThree = BotLog.GetRecentLines(50).Any(l => l.Contains(uniqueReconnMarker, StringComparison.Ordinal));
    bool f3Alert = quietDiscSvc.RecordReconnectFailure($"{uniqueReconnMarker}-3");
    bool loggedAtThree = BotLog.GetRecentLines(50).Any(l => l.Contains($"{uniqueReconnMarker}-3", StringComparison.Ordinal));
    await quietDiscSvc.HandleGatewayDispatchJsonAsync("RESUMED", "{}");
    int failuresAfterResume = quietDiscSvc.ConsecutiveReconnectFailures;
    Check("28.9 Routine Discord reconnects stay out of BotLog/Telegram feed; 3rd consecutive failure triggers alert and RESUMED resets failure counter",
        !f1Alert && !f2Alert && !loggedBeforeThree && discordConnAlerts.Count == 1 &&
        f3Alert && loggedAtThree && failuresAfterResume == 0);

    // 28.11 Edited searches.txt lines detected for 1-shot silent warm-up pass (unchanged rules unaffected)
    string warmupDir = Path.Combine(simDir, "warmup_reload_test");
    Directory.CreateDirectory(warmupDir);
    string warmupFile = Path.Combine(warmupDir, "searches.txt");
    File.WriteAllLines(warmupFile, new[]
    {
        "rtx 3070; 220; 322/353",
        "ps5; 300; 356/2954"
    });
    SearchList warmupList = new SearchList(warmupDir);
    warmupList.Load();
    File.SetLastWriteTimeUtc(warmupFile, DateTime.UtcNow.AddSeconds(-5));
    warmupList.ReloadIfChanged(out _, out _, out _, out _);
    // Edit 'ps5' max price from 300 -> 350 and add a new 'ipad pro' line, leaving 'rtx 3070' untouched
    File.WriteAllLines(warmupFile, new[]
    {
        "rtx 3070; 220; 322/353",
        "ps5; 350; 356/2954",
        "ipad pro; 320; 322/326"
    });
    File.SetLastWriteTimeUtc(warmupFile, DateTime.UtcNow.AddSeconds(5));
    bool reloadedWarm = warmupList.ReloadIfChanged(out _, out _, out _, out List<SearchRule> addedOrEdited);
    UserSession warmupUser = new UserSession("991122", true, "WarmOwner", warmupDir, "FAKE", "1011AB", 25, true, dualMockHttp, new HttpClient());
    foreach (SearchRule cr in addedOrEdited) warmupUser.MarkRuleWarmupNeeded(cr.Key);
    bool ps5NeedsWarm = warmupUser.HasRuleWarmupNeeded("ps5|356/2954");
    bool ipadNeedsWarm = warmupUser.HasRuleWarmupNeeded("ipad pro|322/326");
    bool rtxNeedsWarm = warmupUser.HasRuleWarmupNeeded("rtx 3070|322/353");
    bool ps5ConsumedOnce = warmupUser.ConsumeRuleWarmupNeeded("ps5|356/2954") && !warmupUser.HasRuleWarmupNeeded("ps5|356/2954");
    Check("28.11 Edited & newly added searches.txt lines are flagged for a 1-shot silent warm-up pass while unchanged lines keep alerting",
        reloadedWarm && addedOrEdited.Count == 2 &&
        ps5NeedsWarm && ipadNeedsWarm && !rtxNeedsWarm && ps5ConsumedOnce);

    // 28.12 HTTP 200 sold/unavailable/expired/reserved detail-page detection
    bool soldJsonHit = Filters.DetectUnavailableOrSoldDetailPage("""{"listing":{"status":"SOLD","priceCents":15000}}""", out _, out _);
    bool soldLdHit = Filters.DetectUnavailableOrSoldDetailPage("""<script type="application/ld+json">{"offers":{"availability":"https://schema.org/SoldOut"}}</script>""", out _, out _);
    bool unavailBannerHit = Filters.DetectUnavailableOrSoldDetailPage("""<html><body><div class="banner">Deze advertentie is niet meer beschikbaar op Marktplaats.</div></body></html>""", out _, out _);
    bool activeWithDescMention = Filters.DetectUnavailableOrSoldDetailPage("""{"listing":{"status":"ACTIVE","isSold":false},"description":"Ik heb mijn oude monitor verkocht, deze is nog top!"}""", out bool activeRes, out _);
    bool reservedFlagHit = Filters.DetectUnavailableOrSoldDetailPage("""{"listing":{"status":"ACTIVE","reserved":true}}""", out bool resDetected, out _);
    Check("28.12 Detail-page check detects HTTP 200 sold/unavailable/expired/reserved listings without false-positiving on active listings mentioning 'verkocht'",
        soldJsonHit && soldLdHit && unavailBannerHit &&
        !activeWithDescMention && !activeRes &&
        !reservedFlagHit && resDetected);

    // 28.13 One typical price per alert (no duplicate disagreeing '📊 Typical' line when DealGrade already shows normal price)
    Listing unifiedPriceAd = new Listing
    {
        Title = "RTX 3070 Gaming OC",
        Price = 150,
        PriceText = "€150",
        CatalogNormalPrice = 300,
        CatalogProductName = "RTX 3070",
        CatalogSampleCount = 14,
        TypicalPrice = 300,
        TypicalCount = 14,
        TypicalVariantLabel = "RTX 3070",
        ComputedMaxBuy = 195,
        DealGrade = DealGrade.Steal,
        DealPctUnder = 50,
        DealSavingEuros = 150,
        City = "Utrecht"
    };
    string unifiedTgBody = Telegram.BuildListingMessageBody(unifiedPriceAd, "STEAL", dutch: false);
    string unifiedDiscBody = DiscordWebhookNotifier.BuildListingEmbedDescription(unifiedPriceAd, "STEAL", dutch: false);
    Check("28.13 Alerts with a catalog DealGrade show ONE canonical normal price (no duplicate '📊 Typical' line) while preserving '🎯 Max buy'",
        unifiedTgBody.Contains("normal €300") && !unifiedTgBody.Contains("📊 Typical") && unifiedTgBody.Contains("🎯 Max buy €195") &&
        unifiedDiscBody.Contains("normal €300") && !unifiedDiscBody.Contains("📊 Typical") && unifiedDiscBody.Contains("🎯 Max buy €195"));

    // 28.14 Laptop keyboard-photo era detection (Win11 / Copilot => era=new, per-ad cache, daily cap, alert rendering)
    AiGrader kbGrader = new AiGrader(new HttpClient(), Path.Combine(simDir, "kb_grader"));
    BotSettings kbSettings = new BotSettings { AiEnabled = true, KeyboardEraDailyLimit = 2 };
    SearchRule winLaptopRule = new SearchRule { Query = "thinkpad", MaxPrice = 250, Category = "322", SubCategory = 339 };
    Listing win11Laptop = new Listing { Id = "m-kb-1", Title = "Lenovo ThinkPad T14", Photo = "https://img.example/t14.jpg", CategoryId = 339 };
    Listing copilotLaptop = new Listing { Id = "m-kb-2", Title = "HP EliteBook 840", Photo = "https://img.example/eb840.jpg", CategoryId = 339 };
    Listing thirdCapLaptop = new Listing { Id = "m-kb-3", Title = "Dell Latitude 5440", Photo = "https://img.example/lat.jpg", CategoryId = 339 };
    Listing macNotWin = new Listing { Id = "m-kb-4", Title = "MacBook Air M2", Photo = "https://img.example/mba.jpg", CategoryId = 325 };
    int kbProviderCalls = 0;
    var (era1, cue1) = await kbGrader.DetectLaptopKeyboardEraAsync(win11Laptop, winLaptopRule, kbSettings,
        providerOverride: (_, _) => { kbProviderCalls++; return Task.FromResult("""{"keyboard_key":"win11"}"""); });
    // Second call on SAME ad must hit per-ad cache (0 extra provider calls!)
    var (era1Cached, _) = await kbGrader.DetectLaptopKeyboardEraAsync(win11Laptop, winLaptopRule, kbSettings,
        providerOverride: (_, _) => { kbProviderCalls++; return Task.FromResult("""{"keyboard_key":"win7"}"""); });
    var (era2, cue2) = await kbGrader.DetectLaptopKeyboardEraAsync(copilotLaptop, winLaptopRule, kbSettings,
        providerOverride: (_, _) => { kbProviderCalls++; return Task.FromResult("""{"keyboard_key":"copilot"}"""); });
    // Third distinct laptop exceeds daily cap of 2 -> skipped!
    var (era3Capped, _) = await kbGrader.DetectLaptopKeyboardEraAsync(thirdCapLaptop, winLaptopRule, kbSettings,
        providerOverride: (_, _) => { kbProviderCalls++; return Task.FromResult("""{"keyboard_key":"win11"}"""); });
    string kbTgRendered = Telegram.BuildListingMessageBody(win11Laptop, "", dutch: false);
    string kbDiscRendered = DiscordWebhookNotifier.BuildListingEmbedDescription(copilotLaptop, "", dutch: false);
    Check("28.14 Keyboard-photo era detection maps Win11 & Copilot keys to era='new', skips MacBooks, caches per ad, enforces daily cap, tracks count for /status, and renders on alerts",
        AiGrader.IsWindowsLaptopCandidate(win11Laptop, winLaptopRule) &&
        !AiGrader.IsWindowsLaptopCandidate(macNotWin, new SearchRule { Query = "macbook" }) &&
        era1 == "new" && cue1 == "Win11 key" &&
        era1Cached == "new" &&
        era2 == "new" && cue2 == "Copilot key" &&
        era3Capped == "" &&
        kbProviderCalls == 2 &&
        kbGrader.KeyboardEraChecksToday == 2 &&
        kbTgRendered.Contains("⌨️ Laptop era: <b>new</b> (Win11 key)") &&
        kbDiscRendered.Contains("⌨️ Laptop era: **new** (Copilot key)"));

    // 28.15 Updated Dec 2026 ProductCatalog (Core Ultra 200S/Plus, Ryzen 5000/7000/8000/9000, DDR4/DDR5/SODIMM, NVMe)
    ProductCatalog dec26Catalog = new ProductCatalog();
    Check("28.15 VariantClassifier & ProductCatalog support Core Ultra 200S/Plus, Ryzen 8000/9000/X3D2, DDR5/SODIMM isolation, and log-aligned fallbacks",
        ProductCatalog.MatchStrict("Intel Core Ultra 5 245K Boxed", "ultra 245")?.Key == "cpu-intel-ultra-245k" &&
        ProductCatalog.MatchStrict("core ultra 5 245kf processor", "ultra 245")?.Key == "cpu-intel-ultra-245kf" &&
        ProductCatalog.MatchStrict("Intel Core Ultra 5 245 Tray", "ultra 245")?.Key == "cpu-intel-ultra-245" &&
        ProductCatalog.MatchStrict("Intel Ultra 5 235T Processor lga1851", "ultra 235")?.Key == "cpu-intel-ultra-235t" &&
        ProductCatalog.MatchStrict("Intel Core Ultra 5 250K Plus", "ultra 250k")?.Key == "cpu-intel-ultra-250k-plus" &&
        ProductCatalog.MatchStrict("Intel Core Ultra 7 265F", "ultra 265")?.Key == "cpu-intel-ultra-265f" &&
        ProductCatalog.MatchStrict("Intel Core Ultra 7 270K Plus", "ultra 270k")?.Key == "cpu-intel-ultra-270k-plus" &&
        ProductCatalog.MatchStrict("Intel Core Ultra 9 285K BOX", "ultra 285k")?.Key == "cpu-intel-ultra-285k" &&
        ProductCatalog.MatchStrict("Intel Core Ultra 7 265H", "") == null &&
        ProductCatalog.MatchStrict("Samsung Galaxy S24 Ultra 256GB", "") == null &&
        ProductCatalog.MatchStrict("AMD Ryzen 7 8700F AM5 Processor", "")?.Key == "cpu-ryzen-8700f" &&
        ProductCatalog.MatchStrict("AMD Ryzen 9 9950X3D Boxed", "")?.Key == "cpu-ryzen-9950x3d" &&
        ProductCatalog.MatchStrict("AMD Ryzen 9 9950X3D2 Dual Edition", "")?.Key == "cpu-ryzen-9950x3d2" &&
        ProductCatalog.MatchStrict("Crucial 32GB 2x16GB DDR5-6400 UDIMM", "ddr5 32gb")?.Key == "ram-ddr5-32gb" &&
        ProductCatalog.MatchStrict("Crucial 32GB DDR5 SO-DIMM 5600", "ddr5 32gb")?.Key == "ram-ddr5-32gb-sodimm" &&
        ProductCatalog.MatchStrict("RAM Notebook SK hynix 32GB DDR5 4800MHz soddim", "ddr5 32gb")?.Key == "ram-ddr5-32gb-sodimm" &&
        dec26Catalog.GetEntry("cpu-ryzen-5800x3d")?.FallbackUsedPrice == 275 &&
        dec26Catalog.GetEntry("cpu-ryzen-5900x")?.FallbackUsedPrice == 200 &&
        dec26Catalog.GetEntry("cpu-ryzen-5950x")?.FallbackUsedPrice == 290 &&
        dec26Catalog.GetEntry("cpu-ryzen-7800x3d")?.FallbackUsedPrice == 245 &&
        dec26Catalog.GetEntry("cpu-ryzen-7900x")?.FallbackUsedPrice == 230 &&
        dec26Catalog.GetEntry("cpu-ryzen-8700f")?.FallbackUsedPrice == 115 &&
        dec26Catalog.GetEntry("cpu-ryzen-9600x")?.FallbackUsedPrice == 140 &&
        dec26Catalog.GetEntry("cpu-ryzen-9800x3d")?.FallbackUsedPrice == 365 &&
        dec26Catalog.GetEntry("cpu-ryzen-9850x3d")?.FallbackNewPrice == 470 &&
        dec26Catalog.GetEntry("cpu-ryzen-9900x")?.FallbackUsedPrice == 270 &&
        dec26Catalog.GetEntry("cpu-ryzen-9950x3d2")?.FallbackUsedPrice == 680 &&
        dec26Catalog.GetEntry("cpu-intel-12700k")?.FallbackUsedPrice == 185 &&
        dec26Catalog.GetEntry("cpu-intel-13600kf")?.FallbackUsedPrice == 165 &&
        dec26Catalog.GetEntry("cpu-intel-14700kf")?.FallbackUsedPrice == 260 &&
        dec26Catalog.GetEntry("cpu-intel-ultra-245")?.FallbackUsedPrice == 140 &&
        dec26Catalog.GetEntry("cpu-intel-ultra-245kf")?.FallbackUsedPrice == 150 &&
        dec26Catalog.GetEntry("cpu-intel-ultra-265")?.FallbackUsedPrice == 225 &&
        dec26Catalog.GetEntry("cpu-intel-ultra-270k-plus")?.FallbackUsedPrice == 275 &&
        dec26Catalog.GetEntry("ram-ddr4-16gb")?.FallbackUsedPrice == 85 &&
        dec26Catalog.GetEntry("ram-ddr4-32gb")?.FallbackUsedPrice == 185 &&
        dec26Catalog.GetEntry("ram-ddr5-16gb")?.FallbackUsedPrice == 220 &&
        dec26Catalog.GetEntry("ram-ddr5-32gb")?.FallbackUsedPrice == 450 &&
        dec26Catalog.GetEntry("ram-ddr5-32gb-sodimm")?.FallbackUsedPrice == 185 &&
        dec26Catalog.GetEntry("ram-ddr5-64gb")?.FallbackUsedPrice == 840 &&
        dec26Catalog.GetEntry("ssd-990-pro-2tb")?.FallbackUsedPrice == 240);

    // 28.16 Tailored 16 slow new-gen CPU/motherboard lines (no duplicates with existing searches.txt, stays in 322/343 €360 bucket, passes min-saving)
    string[] newGenLines =
    {
        "9600x;100;322/343;waterschade,defect,kapot,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook;slow,min=40,intent=a working standalone AMD Ryzen 5 9600X CPU (bundles with motherboard or RAM are welcome)",
        "9700x;150;322/343;waterschade,defect,kapot,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook;slow,min=60,intent=a working standalone AMD Ryzen 7 9700X CPU (bundles with motherboard or RAM are welcome)",
        "9800x3d;280;322/343;waterschade,defect,kapot,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook;slow,min=110,intent=a working standalone AMD Ryzen 7 9800X3D CPU (bundles with motherboard or RAM are welcome)",
        "9850x3d;310;322/343;waterschade,defect,kapot,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook;slow,min=120,intent=a working standalone AMD Ryzen 7 9850X3D CPU (bundles with motherboard or RAM are welcome)",
        "9900x;210;322/343;waterschade,defect,kapot,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook;slow,min=80,intent=a working standalone AMD Ryzen 9 9900X CPU (bundles with motherboard or RAM are welcome)",
        "9950x;310;322/343;waterschade,defect,kapot,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook;slow,min=120,intent=a working standalone AMD Ryzen 9 9950X or 9950X3D CPU (bundles with motherboard or RAM are welcome)",
        "ultra 245;105;322/343;waterschade,defect,kapot,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook,mini pc,245h,245u,245v;slow,min=40,intent=a working standalone Intel Core Ultra 5 245, 245K or 245KF desktop CPU",
        "ultra 250k;125;322/343;waterschade,defect,kapot,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook,mini pc;slow,min=45,intent=a working standalone Intel Core Ultra 5 250K Plus or 250KF Plus desktop CPU",
        "ultra 265;180;322/343;waterschade,defect,kapot,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook,mini pc,265h,265u,265v;slow,min=70,intent=a working standalone Intel Core Ultra 7 265, 265F, 265K or 265KF desktop CPU",
        "ultra 270k;210;322/343;waterschade,defect,kapot,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook,mini pc;slow,min=80,intent=a working standalone Intel Core Ultra 7 270K Plus desktop CPU",
        "ultra 285k;280;322/343;waterschade,defect,kapot,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook,mini pc;slow,min=110,intent=a working standalone Intel Core Ultra 9 285K desktop CPU",
        "b650;80;322;waterschade,defect,kapot,kromme pin,gebogen pin,bent pin,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook;slow,min=30,intent=a working AM5 B650/B650M/B650E motherboard with no bent socket pins (bundles with CPU or RAM are welcome)",
        "b850;100;322;waterschade,defect,kapot,kromme pin,gebogen pin,bent pin,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook;slow,min=35,intent=a working AM5 B850/B850M/B850I motherboard with no bent socket pins (bundles with CPU or RAM are welcome)",
        "x870;145;322;waterschade,defect,kapot,kromme pin,gebogen pin,bent pin,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook;slow,min=50,intent=a working AM5 X870/X870E motherboard with no bent socket pins (bundles with CPU or RAM are welcome)",
        "b860;90;322;waterschade,defect,kapot,kromme pin,gebogen pin,bent pin,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook;slow,min=30,intent=a working LGA 1851 B860/B860M/B860I motherboard with no bent socket pins (bundles with CPU or RAM are welcome)",
        "z890;150;322;waterschade,defect,kapot,kromme pin,gebogen pin,bent pin,gezocht,onderdelen,lege doos,alleen doos,laptop,notebook;slow,min=50,intent=a working LGA 1851 Z890/Z890M/Z890I motherboard with no bent socket pins (bundles with CPU or RAM are welcome)"
    };
    string existingOverlapCheck = string.Join("\n", new[]
    {
        "7800x3d;200;322/343;waterschade,defekt;slow",
        "ddr5 32gb;350;322/331;waterschade,server,ecc,registered,sodimm,so-dimm,laptop,defekt",
        "ddr5 16gb;150;322/331;waterschade,server,ecc,registered,sodimm,so-dimm,laptop",
        "moederbord;100;322;kapot;slow"
    }.Concat(newGenLines));
    string newGenValErr = SearchList.ValidateContent(existingOverlapCheck);
    int combinedCpuCap = SearchScheduler.ComputeBucketPriceBandCap(
        new[] { 100, 100, 120, 130, 160, 160, 180, 180, 200, 200, 210, 400, 400 }
            .Concat(new[] { 100, 105, 125, 150, 180, 210, 210, 280, 280, 310, 310 }));
    (string Key, int Max)[] cpuMinSaveChecks =
    {
        ("cpu-ryzen-9600x", 100), ("cpu-ryzen-9700x", 150), ("cpu-ryzen-9800x3d", 280),
        ("cpu-ryzen-9850x3d", 310), ("cpu-ryzen-9900x", 210), ("cpu-ryzen-9950x", 310),
        ("cpu-intel-ultra-245", 105), ("cpu-intel-ultra-245kf", 105), ("cpu-intel-ultra-245k", 105),
        ("cpu-intel-ultra-250kf-plus", 125), ("cpu-intel-ultra-250k-plus", 125),
        ("cpu-intel-ultra-265", 180), ("cpu-intel-ultra-265f", 180), ("cpu-intel-ultra-265k", 180),
        ("cpu-intel-ultra-270k-plus", 210), ("cpu-intel-ultra-285k", 280)
    };
    bool allCpuMaxPassMinSave = cpuMinSaveChecks.All(c =>
        DealGrader.PassesMinimumSaving(
            new Listing { Price = c.Max, PriceType = "FIXED" },
            new SearchRule { Query = c.Key, MaxPrice = c.Max, Category = "322", SubCategory = 343 },
            dec26Catalog.GetEntry(c.Key)!.FallbackUsedPrice,
            40,
            out _));
    Check("28.16 Tailored 16 slow searches validate with no duplicates, keep 322/343 cap at €360, pass min-saving at max price, and match real titles",
        newGenValErr == "" &&
        combinedCpuCap == 360 &&
        allCpuMaxPassMinSave &&
        Filters.MatchesTitle("9600x", "AMD Ryzen 5 9600X Processor") &&
        Filters.MatchesTitle("b850", "MSI B850 Gaming Plus WIFI6E – AM5 DDR5") &&
        Filters.MatchesTitle("b850", "ASRock B850M Pro-A | AM5 DDR5 moederbord") &&
        Filters.MatchesTitle("x870", "Gigabyte X870E AORUS ELITE WIFI7 Moederbord") &&
        Filters.MatchesTitle("ultra 245", "core ultra 5 245kf processor met artic mx-7") &&
        Filters.MatchesTitle("ultra 265", "Intel Core Ultra 7 265F LGA1851") &&
        Filters.MatchesTitle("ultra 270k", "Intel Core Ultra 7 270K Plus") &&
        Filters.FindSkipWord("MSI B850", "Geen kromme pinnen, werkt top", new[] { "kromme pin", "gebogen pin" }, "b850") == "" &&
        Filters.FindSkipWord("Gigabyte X870", "1 kromme pin in socket", new[] { "kromme pin", "gebogen pin" }, "x870") == "kromme pin");

    // 28.17 New-gen motherboard classification, bonus headroom, and Non-ECC / on-die ECC skip-word protection
    string[] eccSkip = { "ecc" };
    Check("28.17 Filters classify B850M/B860/X870E/Z890M/cat-335 as Motherboard, skip real ECC only, and allow Non-ECC / on-die ECC",
        Filters.ClassifyProductType(new Listing { Title = "ASRock B850M Pro-A" }) == Filters.ProductCategoryType.Motherboard &&
        Filters.ClassifyProductType(new Listing { Title = "MSI MAG B860 Tomahawk WiFi" }) == Filters.ProductCategoryType.Motherboard &&
        Filters.ClassifyProductType(new Listing { Title = "Gigabyte X870E Aorus Elite" }) == Filters.ProductCategoryType.Motherboard &&
        Filters.ClassifyProductType(new Listing { Title = "ASUS ROG Z890M-Plus" }) == Filters.ProductCategoryType.Motherboard &&
        Filters.ClassifyProductType(new Listing { Title = "Onbekend bord", CategoryId = 335 }) == Filters.ProductCategoryType.Motherboard &&
        SearchScheduler.UsesHardwareBonusHeadroom(new SearchRule { Query = "b860", Category = "322" }) &&
        SearchScheduler.UsesHardwareBonusHeadroom(new SearchRule { Query = "z890", Category = "322" }) &&
        SearchScheduler.UsesHardwareBonusHeadroom(new SearchRule { Query = "ultra 265", Category = "322", SubCategory = 343 }) &&
        Filters.FindSkipWord("SK hynix 32GB DDR5-4800 UDIMM Non-ECC RAM", "", eccSkip, "ddr5 32gb") == "" &&
        Filters.FindSkipWord("Kingston FURY Beast DDR5 32GB", "Met on-die ECC en EXPO", eccSkip, "ddr5 32gb") == "" &&
        Filters.FindSkipWord("Crucial 32GB DDR5", "Niet-ECC desktop geheugen", eccSkip, "ddr5 32gb") == "" &&
        Filters.FindSkipWord("SK Hynix 16GB DDR4 ECC udimm 2666 MT/s", "", eccSkip, "ddr4 16gb") == "ecc" &&
        Filters.FindSkipWord("16GB PC4-2666V DDR4 Registered ECC", "", eccSkip, "ddr4 16gb") == "ecc" &&
        Filters.FindSkipWord("2x 8GB Innodisk DDR4 ECC SODIMM", "", eccSkip, "ram partij") == "ecc");

    // 28.18 False-overflow guard: 1 stray new ad at the bottom of 24 already-seen ads is still processed,
    // without triggering Page1Overflowed or fetching wasted catch-up pages.
    int strayPagesFetched = 0;
    List<string> strayNewIds = new List<string>();
    FirehoseCatchUpSummary straySummary = await SearchScheduler.RunFirehoseWithCatchUpAsync(
        fetchPageAsync: offset =>
        {
            strayPagesFetched++;
            List<Listing> page = Enumerable.Range(0, 24)
                .Select(i => new Listing { Id = $"m{8999 - i}", Title = $"Old {i}", Price = 200 })
                .ToList();
            page.Add(new Listing { Id = "m9050", Title = "Stray bottom new GPU", Price = 200 });
            return Task.FromResult((page, false));
        },
        currentWatermark: 9000,
        onNormalAdAsync: (ad, _, isOld) =>
        {
            if (!isOld)
            {
                strayNewIds.Add(ad.Id);
            }
            return Task.CompletedTask;
        },
        pageSize: 30,
        maxExtraPages: 2);
    Check("28.18 Single stray new ad at bottom of 24 old ads is still alerted without triggering false overflow or catch-up page fetches",
        !straySummary.Page1Overflowed &&
        strayPagesFetched == 1 &&
        straySummary.PagesFetched == 1 &&
        strayNewIds.SequenceEqual(new[] { "m9050" }) &&
        straySummary.NewWatermark == 9050);

    // 28.19 Throughput & starvation fixes: centered jitter, direct-ahead-of-safety rank, >=90m slow escape hatch, 2-4h healthy safety sweep, updated defaults
    RequestLimiter jitterLim = new RequestLimiter(600);
    int[] jitterSamples = Enumerable.Range(0, 400).Select(_ => jitterLim.NextDelayWithJitterMs(extraMinDelayMs: 6000)).ToArray();
    double jitterAvg = jitterSamples.Average();
    int backoffSample = jitterLim.NextDelayWithJitterMs(extraMinDelayMs: 12000);
    bool hasBelow6000 = jitterSamples.Any(x => x < 6000);
    bool hasAbove6000 = jitterSamples.Any(x => x > 6000);
    bool jitterInRange = jitterSamples.All(x => x >= 5100 && x <= 6900) && jitterAvg >= 5700 && jitterAvg <= 6300;
    bool backoffHonored = backoffSample >= 10200 && backoffSample <= 13800;

    SharedKeywordSlot directNorm = new SharedKeywordSlot("direct:ddr5 32gb|322/331", "ddr5 32gb", "322", 331, false, false, CoveredByFirehose: false, false, true, "1012AB", 350, Array.Empty<SharedSlotSubscriber>(), false);
    SharedKeywordSlot safetyNorm = new SharedKeywordSlot("safety:rtx 3060|322/353", "rtx 3060", "322", 353, false, false, CoveredByFirehose: true, false, true, "1012AB", 200, Array.Empty<SharedSlotSubscriber>(), false);
    SharedKeywordSlot starvedSlow = new SharedKeywordSlot("slow:b850|322", "b850", "322", 0, false, true, CoveredByFirehose: false, false, true, "1012AB", 100, Array.Empty<SharedSlotSubscriber>(), false);
    OwnerPrioritySlotPicker tpPicker = new OwnerPrioritySlotPicker();
    DateTime tpNow = new DateTime(2026, 12, 17, 14, 0, 0, DateTimeKind.Utc);
    SharedKeywordSlot? directVsSafety = tpPicker.PickNextDue(
        new[] { safetyNorm, directNorm },
        s => s == safetyNorm ? tpNow.AddMinutes(-30) : tpNow.AddMinutes(-1),
        utcNowOverride: tpNow,
        budgetUtilization: 0.50);
    SharedKeywordSlot? stillDeferredSlow = tpPicker.PickNextDue(
        new[] { starvedSlow },
        _ => tpNow.AddMinutes(-45),
        utcNowOverride: tpNow,
        budgetUtilization: 0.95);
    SharedKeywordSlot? escapedStarvedSlow = tpPicker.PickNextDue(
        new[] { directNorm, starvedSlow },
        s => s == starvedSlow ? tpNow.AddMinutes(-95) : tpNow.AddMinutes(-1),
        utcNowOverride: tpNow,
        budgetUtilization: 0.95);
    SharedKeywordSlot? hotAddedSlow = tpPicker.PickNextDue(
        new[] { starvedSlow },
        _ => DateTime.MinValue,
        utcNowOverride: tpNow,
        budgetUtilization: 0.95);
    SharedKeywordSlot workUrg = new SharedKeywordSlot("urg:ps5|356/2954", "ps5", "356", 2954, true, false, CoveredByFirehose: false, false, true, "1012AB", 500, Array.Empty<SharedSlotSubscriber>(), false);
    SharedKeywordSlot? urgStillBeatsStarved = tpPicker.PickNextDue(
        new[] { workUrg, starvedSlow },
        s => s == starvedSlow ? tpNow.AddMinutes(-120) : tpNow.AddMinutes(-1),
        utcNowOverride: tpNow,
        budgetUtilization: 0.95);
    SearchScheduler sweepSched = new SearchScheduler();
    sweepSched.Done("rtx 3070|322/353", foundNew: false, urgent: false, night: false, quiet: false, coveredByFirehose: true, slow: false, recentlyOverflowedBucket: false);
    int healthySweepSec = sweepSched.SecondsUntil("rtx 3070|322/353");
    Check("28.19 Centered jitter, direct-over-safety ranking, 90m starvation promotion (below urgent), hot-added slow warm-up, 2-4h sweeps, and 720/60 caps",
        hasBelow6000 && hasAbove6000 && jitterInRange && backoffHonored &&
        directVsSafety?.FetchQuery == "ddr5 32gb" &&
        stillDeferredSlow == null &&
        escapedStarvedSlow?.FetchQuery == "b850" &&
        hotAddedSlow?.FetchQuery == "b850" &&
        urgStillBeatsStarved?.FetchQuery == "ps5" &&
        healthySweepSec >= 5700 &&
        BotSettings.DefaultNonOwnerMaxRequestsPerHour == 60 &&
        new NonOwnerRequestTracker().MaxRequestsPerHour == 60 &&
        RequestLimiter.DefaultMaxRequestsPerHour == 720 &&
        new BotSettings().MarktplaatsMaxRequestsPerHour == 720);

    // 28.20 Gemini 503 retry: retries once after delay on 503 ServiceUnavailable (503->200 succeeds, 503->503 stops at 2, 429/400 do not retry)
    string geminiOkPayload = """{"candidates":[{"content":{"parts":[{"text":"{\"match\":true,\"verdict\":\"BUY\",\"reason\":\"Great deal\",\"resale\":350,\"max_bid\":250}"}]}}]}""";
    int g503RecoverCalls = 0;
    using HttpClient g503RecoverClient = new HttpClient(new MockHandler(req =>
    {
        g503RecoverCalls++;
        if (g503RecoverCalls == 1)
        {
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        }
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(geminiOkPayload, System.Text.Encoding.UTF8, "application/json")
        });
    }));
    string gDir1 = Path.Combine(simDir, "gem_503_ok");
    Directory.CreateDirectory(gDir1);
    AiGrader gGrader1 = new AiGrader(new HttpClient(), gDir1, aiClientOverride: g503RecoverClient, gemini503RetryDelayMs: 5);
    gGrader1.SaveApiKey("gemini-test-key");
    BotSettings gSettings = new BotSettings { AiEnabled = true, AiProvider = "gemini", AiModel = "gemini-3.5-flash-lite", AiDailyLimit = 100 };
    SearchRule gRule = new SearchRule { Query = "thinkpad", MaxPrice = 250, Category = "322", SubCategory = 339 };
    var (gResOk, _) = await gGrader1.GradeWithStatusAsync(
        new Listing { Id = "m-g1", Title = "ThinkPad T14", Price = 150 }, gRule, gSettings, priority: AiPriority.High);

    int g503FailCalls = 0;
    using HttpClient g503FailClient = new HttpClient(new MockHandler(_ =>
    {
        g503FailCalls++;
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
    }));
    string gDir2 = Path.Combine(simDir, "gem_503_fail");
    Directory.CreateDirectory(gDir2);
    AiGrader gGrader2 = new AiGrader(new HttpClient(), gDir2, aiClientOverride: g503FailClient, gemini503RetryDelayMs: 5);
    gGrader2.SaveApiKey("gemini-test-key");
    var (gResFail, _) = await gGrader2.GradeWithStatusAsync(
        new Listing { Id = "m-g2", Title = "ThinkPad T14", Price = 150 }, gRule, gSettings, priority: AiPriority.High);

    int g429Calls = 0;
    using HttpClient g429Client = new HttpClient(new MockHandler(_ =>
    {
        g429Calls++;
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests));
    }));
    string gDir3 = Path.Combine(simDir, "gem_429");
    Directory.CreateDirectory(gDir3);
    AiGrader gGrader3 = new AiGrader(new HttpClient(), gDir3, aiClientOverride: g429Client, gemini503RetryDelayMs: 5);
    gGrader3.SaveApiKey("gemini-test-key");
    var (gRes429, _) = await gGrader3.GradeWithStatusAsync(
        new Listing { Id = "m-g3", Title = "ThinkPad T14", Price = 150 }, gRule, gSettings, priority: AiPriority.High);

    int defaultGeminiDelay = AiGrader.DefaultGemini503RetryDelayMs;
    Check("28.20 Gemini 503 retry: 503->200 succeeds in 2 attempts (1 counted call), 503->503 stops after 2 (0 counted), 429 does not retry, default delay is 3-5s",
        defaultGeminiDelay >= 3000 && defaultGeminiDelay <= 5000 &&
        g503RecoverCalls == 2 && gResOk?.Verdict == "BUY" && gGrader1.CallsToday == 1 &&
        g503FailCalls == 2 && gResFail == null && gGrader2.CallsToday == 0 &&
        g429Calls == 1 && gRes429 == null && gGrader3.CallsToday == 0);

    // 28.21 Negative est. profit + AI MAYBE/SKIP filter (item 16) + text-known laptop age skip & slanted key (item 14)
    SearchRule normPcRule = new SearchRule { Query = "pc moet weg", MaxPrice = 400, Urgent = false };
    SearchRule urgPcRule = new SearchRule { Query = "pc moet weg", MaxPrice = 400, Urgent = true };
    Listing negMaybe = new Listing { Title = "HP ProDesk", Price = 250, EstimatedProfit = -134, AiVerdict = "MAYBE" };
    Listing negSkip = new Listing { Title = "HP ProDesk", Price = 250, EstimatedProfit = -134, AiVerdict = "SKIP" };
    Listing negBuy = new Listing { Title = "HP ProDesk", Price = 250, EstimatedProfit = -10, AiVerdict = "BUY" };
    Listing zeroMaybe = new Listing { Title = "HP ProDesk", Price = 150, EstimatedProfit = 0, AiVerdict = "MAYBE" };
    Listing posMaybe = new Listing { Title = "HP ProDesk", Price = 120, EstimatedProfit = 25, AiVerdict = "MAYBE" };
    Listing nullProfitMaybe = new Listing { Title = "HP ProDesk", Price = 200, EstimatedProfit = null, AiVerdict = "MAYBE" };
    Listing negNoAi = new Listing { Title = "HP ProDesk", Price = 250, EstimatedProfit = -134, AiVerdict = "" };

    AiGrader kbAgeGrader = new AiGrader(new HttpClient(), Path.Combine(simDir, "kb_age_skip"));
    int kbAgeCalls = 0;
    var (knownGenEra, _) = await kbAgeGrader.DetectLaptopKeyboardEraAsync(
        new Listing { Id = "m-age-1", Title = "Lenovo ThinkPad T14 i5-1145G7 16GB", CategoryId = 339 },
        winLaptopRule, new BotSettings { AiEnabled = true, KeyboardEraDailyLimit = 10 },
        providerOverride: (_, _) => { kbAgeCalls++; return Task.FromResult("""{"keyboard_key":"win11"}"""); });
    var (knownTitleYearEra, _) = await kbAgeGrader.DetectLaptopKeyboardEraAsync(
        new Listing { Id = "m-age-2", Title = "Dell Latitude 5420 (2022)", CategoryId = 339 },
        winLaptopRule, new BotSettings { AiEnabled = true, KeyboardEraDailyLimit = 10 },
        providerOverride: (_, _) => { kbAgeCalls++; return Task.FromResult("""{"keyboard_key":"win11"}"""); });
    var (knownModelYearEra, _) = await kbAgeGrader.DetectLaptopKeyboardEraAsync(
        new Listing { Id = "m-age-2b", Title = "Dell Latitude 5420", Description = "Bouwjaar: 2021, nette staat", CategoryId = 339 },
        winLaptopRule, new BotSettings { AiEnabled = true, KeyboardEraDailyLimit = 10 },
        providerOverride: (_, _) => { kbAgeCalls++; return Task.FromResult("""{"keyboard_key":"win11"}"""); });
    var (knownRyzenEra, _) = await kbAgeGrader.DetectLaptopKeyboardEraAsync(
        new Listing { Id = "m-age-3", Title = "HP EliteBook 845 Ryzen 5 5650U", CategoryId = 339 },
        winLaptopRule, new BotSettings { AiEnabled = true, KeyboardEraDailyLimit = 10 },
        providerOverride: (_, _) => { kbAgeCalls++; return Task.FromResult("""{"keyboard_key":"win11"}"""); });
    // Purchase/repair years in the description must NOT skip the keyboard photo check
    var (boughtYearEra, _) = await kbAgeGrader.DetectLaptopKeyboardEraAsync(
        new Listing { Id = "m-age-4", Title = "Lenovo ThinkPad T14 i5", Description = "Gekocht in 2023, accu vervangen 2024", CategoryId = 339 },
        winLaptopRule, new BotSettings { AiEnabled = true, KeyboardEraDailyLimit = 10 },
        providerOverride: (_, _) => { kbAgeCalls++; return Task.FromResult("""{"keyboard_key":"slanted"}"""); });

    Check("28.21 Negative est. profit skips non-urgent MAYBE/SKIP (keeps BUY, urgent, >=0, null, empty AI, PRICE ERROR) and text-known laptop age skips keyboard image call without skipping purchase/repair years",
        Filters.ShouldSkipNegativeProfitByAi(negMaybe, normPcRule) &&
        Filters.ShouldSkipNegativeProfitByAi(negSkip, normPcRule) &&
        !Filters.ShouldSkipNegativeProfitByAi(negBuy, normPcRule) &&
        !Filters.ShouldSkipNegativeProfitByAi(negMaybe, urgPcRule) &&
        !Filters.ShouldSkipNegativeProfitByAi(negMaybe, normPcRule, "PRICE ERROR") &&
        !Filters.ShouldSkipNegativeProfitByAi(zeroMaybe, normPcRule) &&
        !Filters.ShouldSkipNegativeProfitByAi(posMaybe, normPcRule) &&
        !Filters.ShouldSkipNegativeProfitByAi(nullProfitMaybe, normPcRule) &&
        !Filters.ShouldSkipNegativeProfitByAi(negNoAi, normPcRule) &&
        knownGenEra == "" && knownTitleYearEra == "" && knownModelYearEra == "" && knownRyzenEra == "" &&
        boughtYearEra == "mid" && kbAgeCalls == 1 && kbAgeGrader.KeyboardEraChecksToday == 1);

    // 28.22 Item 17: High-price second firehose bucket (#hi) when >=2 rules sit above price-band cap
    List<SearchRule> pc328Rules = new List<SearchRule>
    {
        new SearchRule { Query = "pc", MaxPrice = 100, Category = "322", SubCategory = 328 },
        new SearchRule { Query = "pc zonder voeding", MaxPrice = 80, Category = "322", SubCategory = 328 },
        new SearchRule { Query = "pc zonder ssd", MaxPrice = 100, Category = "322", SubCategory = 328 },
        new SearchRule { Query = "zonder ram", MaxPrice = 70, Category = "322", SubCategory = 328 },
        new SearchRule { Query = "dell precision", MaxPrice = 150, Category = "322", SubCategory = 328 },
        new SearchRule { Query = "precision 5820", MaxPrice = 300, Category = "322", SubCategory = 328 },
        new SearchRule { Query = "thinkstation", MaxPrice = 120, Category = "322", SubCategory = 328 },
        new SearchRule { Query = "optiplex", MaxPrice = 80, Category = "322", SubCategory = 328 },
        new SearchRule { Query = "elitedesk", MaxPrice = 80, Category = "322", SubCategory = 328 },
        new SearchRule { Query = "lenovo tiny", MaxPrice = 140, Category = "322", SubCategory = 328 },
        new SearchRule { Query = "m70q", MaxPrice = 140, Category = "322", SubCategory = 328 },
        new SearchRule { Query = "optiplex micro", MaxPrice = 120, Category = "322", SubCategory = 328 },
        new SearchRule { Query = "elitedesk mini", MaxPrice = 80, Category = "322", SubCategory = 328 },
        new SearchRule { Query = "prodesk mini", MaxPrice = 70, Category = "322", SubCategory = 328 },
        new SearchRule { Query = "intel nuc", MaxPrice = 70, Category = "322", SubCategory = 328 },
        new SearchRule { Query = "partij computers", MaxPrice = 250, Category = "322", SubCategory = 328, Slow = true },
        new SearchRule { Query = "partij pc", MaxPrice = 250, Category = "322", SubCategory = 328, Slow = true },
        // 10 expensive PC lines above the €300 cap -> 322/328#hi
        new SearchRule { Query = "gaming pc", MaxPrice = 600, Category = "322", SubCategory = 328 },
        new SearchRule { Query = "pc moet weg", MaxPrice = 400, Category = "322", SubCategory = 328 },
        new SearchRule { Query = "rtx 3060", MaxPrice = 450, Category = "322", SubCategory = 328, Slow = true },
        new SearchRule { Query = "rtx 3070", MaxPrice = 550, Category = "322", SubCategory = 328, Slow = true },
        new SearchRule { Query = "rtx 3080 pc", MaxPrice = 800, Category = "322", SubCategory = 328, Slow = true },
        new SearchRule { Query = "rtx 4060 pc", MaxPrice = 575, Category = "322", SubCategory = 328, Slow = true },
        new SearchRule { Query = "rx 6700 xt pc", MaxPrice = 550, Category = "322", SubCategory = 328, Slow = true },
        new SearchRule { Query = "rx 6600", MaxPrice = 420, Category = "322", SubCategory = 328, Slow = true },
        new SearchRule { Query = "5800x3d pc", MaxPrice = 750, Category = "322", SubCategory = 328, Slow = true },
        new SearchRule { Query = "hp z4", MaxPrice = 350, Category = "322", SubCategory = 328, Slow = true }
    };
    List<SearchRule> ram331Rules = new List<SearchRule>
    {
        new SearchRule { Query = "ddr5 16gb", MaxPrice = 150, Category = "322", SubCategory = 331 },
        new SearchRule { Query = "ddr4 32gb", MaxPrice = 140, Category = "322", SubCategory = 331 },
        new SearchRule { Query = "ddr4 16gb", MaxPrice = 55, Category = "322", SubCategory = 331 },
        new SearchRule { Query = "ram partij", MaxPrice = 60, Category = "322", SubCategory = 331 },
        new SearchRule { Query = "ddr4 sodimm", MaxPrice = 40, Category = "322", SubCategory = 331, Slow = true },
        // Only 1 rule above €200 cap -> MUST stay a direct keyword slot (no 322/331#hi)
        new SearchRule { Query = "ddr5 32gb", MaxPrice = 350, Category = "322", SubCategory = 331 }
    };
    List<SearchRule> combinedHiRules = pc328Rules.Concat(ram331Rules).ToList();
    List<FirehoseBucket> hiPlanned = SearchScheduler.PlanFirehoseBuckets(combinedHiRules, hotSubCategoryThreshold: 2);
    Dictionary<string, FirehoseBucket> hiCovered = SearchScheduler.GetCoveredBuckets(combinedHiRules, hotSubCategoryThreshold: 2);
    List<KeywordFetchSlot> hiSlots = SearchScheduler.PlanKeywordSlots(combinedHiRules, fastCategoryMode: true, hotSubCategoryThreshold: 2, sharedCoveredBuckets: hiCovered);
    FirehoseBucket? pcLow = hiPlanned.FirstOrDefault(b => b.FeedKey == "322/328");
    FirehoseBucket? pcHi = hiPlanned.FirstOrDefault(b => b.FeedKey == "322/328#hi");
    FirehoseBucket? ramHi = hiPlanned.FirstOrDefault(b => b.FeedKey == "322/331#hi");
    int pcLowMatchCount = pc328Rules.Count(r => pcLow != null && pcLow.MatchesRule(r, null));
    int pcHiMatchCount = pc328Rules.Count(r => pcHi != null && pcHi.MatchesRule(r, null));
    int pcDirectCount = hiSlots.Count(s => !s.CoveredByFirehose && s.SubCategory == 328);
    bool pcAllExactlyOneBucket = pc328Rules.All(r =>
        hiPlanned.Count(b => b.MatchesRule(r, null)) == 1 &&
        SearchScheduler.IsCoveredByFirehose(r, hiCovered, fastCategoryMode: true));
    SearchRule ddr532Rule = ram331Rules[^1];
    bool ddr532IsDirect = !SearchScheduler.IsCoveredByFirehose(ddr532Rule, hiCovered, fastCategoryMode: true) &&
                          hiSlots.Any(s => !s.CoveredByFirehose && s.Rules.Any(sr => sr.Query == "ddr5 32gb"));
    // Blind #hi isolation: only the 10 expensive PC rules fall back to direct keyword slots; 17 cheap stay covered
    HashSet<string> hiBlindOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "322/328#hi" };
    Dictionary<string, FirehoseBucket> hiAfterBlind = SearchScheduler.GetCoveredBuckets(pc328Rules, hotSubCategoryThreshold: 2, blindFeedKeys: hiBlindOnly);
    int cheapCoveredWhenHiBlind = pc328Rules.Take(17).Count(r => SearchScheduler.IsCoveredByFirehose(r, hiAfterBlind, true));
    int expCoveredWhenHiBlind = pc328Rules.Skip(17).Count(r => SearchScheduler.IsCoveredByFirehose(r, hiAfterBlind, true));
    // Independent tier: when all #hi rules are slow, #hi tier is 2 while low stays 1
    List<SearchRule> allSlowHiRules = pc328Rules.Skip(17).Select(r => new SearchRule { Query = r.Query, MaxPrice = r.MaxPrice, Category = r.Category, SubCategory = r.SubCategory, Slow = true }).ToList();
    int lowTier = SearchScheduler.GetBucketPriorityTier(pc328Rules.Take(17));
    int slowHiTier = SearchScheduler.GetBucketPriorityTier(allSlowHiRules);
    // Overflow isolation: only 322/328#hi overflowing accelerates gaming pc, not pc
    SearchScheduler hiOvSched = new SearchScheduler();
    hiOvSched.EnsureFirehoseBackupScheduled(pc328Rules, fastCategoryMode: true, sharedCoveredBuckets: hiCovered,
        recentlyOverflowedFeedKeys: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "322/328#hi" });
    int gamingPcOvSec = hiOvSched.SecondsUntil("gaming pc|322/328");
    int cheapPcOvSec = hiOvSched.SecondsUntil("pc|322/328");
    // Separate ProcessedIdStore scopes
    ProcessedIdStore hiScopeStore = new ProcessedIdStore();
    hiScopeStore.MarkProcessed("cat:322/328", "m999001", tpNow);
    bool separateScopes = hiScopeStore.Contains("cat:322/328", "m999001", tpNow) && !hiScopeStore.Contains("cat:322/328#hi", "m999001", tpNow);
    // 17b: 2 all-slow high rules -> NO #hi (both stay keyword); 3 all-slow -> YES #hi; 2 with >=1 non-slow -> YES #hi
    List<SearchRule> twoSlowHiRules = new List<SearchRule>
    {
        new SearchRule { Query = "5700x", MaxPrice = 100, Category = "322", SubCategory = 343, Slow = true },
        new SearchRule { Query = "5800x3d", MaxPrice = 180, Category = "322", SubCategory = 343, Slow = true },
        new SearchRule { Query = "7800x3d", MaxPrice = 180, Category = "322", SubCategory = 343, Slow = true },
        new SearchRule { Query = "epyc", MaxPrice = 400, Category = "322", SubCategory = 343, Slow = true },
        new SearchRule { Query = "threadripper", MaxPrice = 400, Category = "322", SubCategory = 343, Slow = true }
    };
    List<FirehoseBucket> twoSlowBuckets = SearchScheduler.PlanFirehoseBuckets(twoSlowHiRules, hotSubCategoryThreshold: 2);
    Dictionary<string, FirehoseBucket> twoSlowCov = SearchScheduler.GetCoveredBuckets(twoSlowHiRules, hotSubCategoryThreshold: 2);
    List<KeywordFetchSlot> twoSlowSlots = SearchScheduler.PlanKeywordSlots(twoSlowHiRules, true, 2, sharedCoveredBuckets: twoSlowCov);
    bool twoSlowNoHi = twoSlowBuckets.All(b => b.FeedKey != "322/343#hi") &&
                       twoSlowSlots.Any(s => !s.CoveredByFirehose && s.Rules.Any(r => r.Query == "epyc")) &&
                       twoSlowSlots.Any(s => !s.CoveredByFirehose && s.Rules.Any(r => r.Query == "threadripper"));
    List<SearchRule> threeSlowHiRules = new List<SearchRule>(twoSlowHiRules)
    {
        new SearchRule { Query = "12600k", MaxPrice = 100, Category = "322", SubCategory = 343, Slow = true },
        new SearchRule { Query = "12700k", MaxPrice = 120, Category = "322", SubCategory = 343, Slow = true },
        new SearchRule { Query = "9950x3d", MaxPrice = 420, Category = "322", SubCategory = 343, Slow = true }
    };
    bool threeSlowGetsHi = SearchScheduler.PlanFirehoseBuckets(threeSlowHiRules, hotSubCategoryThreshold: 2).Any(b => b.FeedKey == "322/343#hi");
    List<SearchRule> twoMixedHiRules = twoSlowHiRules.Select(r => r.Query == "epyc"
        ? new SearchRule { Query = r.Query, MaxPrice = r.MaxPrice, Category = r.Category, SubCategory = r.SubCategory, Slow = false }
        : r).ToList();
    bool twoMixedGetsHi = SearchScheduler.PlanFirehoseBuckets(twoMixedHiRules, hotSubCategoryThreshold: 2).Any(b => b.FeedKey == "322/343#hi");

    Check("28.22 High-price #hi firehose bucket: 322/328 splits into 2 buckets (17 low + 10 #hi, 0 direct), 1-rule & 2-all-slow stay keyword, 3-slow & 2-mixed get #hi, min/max param, blind/tier/overflow/scope isolated",
        pcLow != null && pcHi != null && ramHi == null &&
        !pcLow.IsHighBand && pcLow.MinRulePriceEuros == 0 && pcLow.MaxRulePriceEuros == 300 &&
        pcHi.IsHighBand && pcHi.MinRulePriceEuros == 300 && pcHi.MaxRulePriceEuros == 800 &&
        pcLowMatchCount == 17 && pcHiMatchCount == 10 && pcDirectCount == 0 && pcAllExactlyOneBucket &&
        ddr532IsDirect &&
        twoSlowNoHi && threeSlowGetsHi && twoMixedGetsHi &&
        SearchScheduler.TryGetCoveringBucket(pc328Rules[0], hiCovered, true)?.FeedKey == "322/328" &&
        SearchScheduler.TryGetCoveringBucket(pc328Rules[17], hiCovered, true)?.FeedKey == "322/328#hi" &&
        SearchScheduler.BuildPriceRangeQueryParam(300, 0) == "&attributeRanges[]=PriceCents:0:30000" &&
        SearchScheduler.BuildPriceRangeQueryParam(800, 300) == "&attributeRanges[]=PriceCents:30000:80000" &&
        cheapCoveredWhenHiBlind == 17 && expCoveredWhenHiBlind == 0 &&
        lowTier == 1 && slowHiTier == 2 &&
        gamingPcOvSec <= 1500 && cheapPcOvSec >= 450 &&
        separateScopes);

    // 28.23 Item 18a: Windows laptop variant isolation (CPU class + business tier), <8 / unknown suppression, and variant-scoped fast-mover stats
    VariantInfo? vLat3190Edu = VariantClassifier.Extract("Dell Latitude 3190 Education Celeron", "latitude");
    VariantInfo? vLat3190NoCpu = VariantClassifier.Extract("Dell Latitude 3190 Education", "latitude");
    VariantInfo? vLat3190N4120 = VariantClassifier.Extract("Dell Latitude 3190 N4120 4GB", "latitude");
    VariantInfo? vLat3420I3 = VariantClassifier.Extract("Dell Latitude 3420 i3-1115G4", "latitude");
    VariantInfo? vLat5490I5 = VariantClassifier.Extract("Dell Latitude 5490 i5-8350U 8GB", "latitude");
    VariantInfo? vLat7490I7 = VariantClassifier.Extract("Dell Latitude 7490 i7-8650U", "latitude");
    VariantInfo? vLatNoSeries = VariantClassifier.Extract("Dell Latitude i5-8350U", "latitude");
    VariantInfo? vTp11e = VariantClassifier.Extract("Lenovo ThinkPad 11e Celeron", "thinkpad");
    VariantInfo? vTpE14Ryzen = VariantClassifier.Extract("Lenovo ThinkPad E14 Ryzen 5 5500U", "thinkpad");
    VariantInfo? vTpT14I5 = VariantClassifier.Extract("Lenovo ThinkPad T14 i5-1145G7", "thinkpad");
    VariantInfo? vProBook = VariantClassifier.Extract("HP ProBook 450 G8 i5", "probook");
    VariantInfo? vEliteBook = VariantClassifier.Extract("HP EliteBook 840 G7 i7", "elitebook");
    VariantInfo? vChromebook = VariantClassifier.Extract("Acer Chromebook 14 Celeron", "laptop");
    VariantInfo? vElevenSix = VariantClassifier.Extract("HP Laptop 11.6 inch i3", "laptop");
    VariantInfo? vUnknownLaptop = VariantClassifier.Extract("Dell Latitude 14 inch", "latitude");
    VariantInfo? vTufGpuNotLaptop = VariantClassifier.Extract("ASUS TUF Gaming RTX 4060 8GB", "rtx 4060");

    ListingHistory lapHist = new ListingHistory(Path.Combine(simDir, "laptop_split"));
    SoldTracker lapSold = new SoldTracker(Path.Combine(simDir, "laptop_sold"));
    SearchRule latRule8th = new SearchRule
    {
        Query = "latitude",
        MaxPrice = 200,
        Category = "322",
        SubCategory = 339,
        Intent = "working laptop 8th gen or newer for resale"
    };
    // Seed 7 Latitude 5490 i5-8350U at €200 (< 8 threshold) -> must still return 0 / null
    for (int i = 0; i < 7; i++)
    {
        lapHist.Remember(new Listing { Id = $"lap-5490-{i}", Title = $"Dell Latitude 5490 i5-8350U 8GB #{i}", Price = 200, CategoryId = 339 }, "latitude|322/339", uncapped: true);
    }
    double lat5490TooFew = lapHist.TypicalPrice("latitude|322/339", 339, out int lat5490Cnt7, null, "Latitude 5490 i5-8350U", "", out _);
    ProductCatalog lapCat = new ProductCatalog();
    CatalogPriceResolution? lat5490Cat7 = lapCat.ResolveForListing(new Listing { Title = "Latitude 5490 i5-8350U", Price = 120, CategoryId = 339 }, latRule8th, lapHist, lapSold);
    // Add 3 more (total 10 >= 8) -> now Latitude 5490 gets its own €200 pool, while 3190 Education Celeron does NOT!
    for (int i = 7; i < 10; i++)
    {
        lapHist.Remember(new Listing { Id = $"lap-5490-{i}", Title = $"Dell Latitude 5490 i5-8350U 8GB #{i}", Price = 200, CategoryId = 339 }, "latitude|322/339", uncapped: true);
    }
    // Also seed 10 unknown laptops at €200 -> unknown variant must NEVER compute a typical price
    for (int i = 0; i < 10; i++)
    {
        lapHist.Remember(new Listing { Id = $"lap-unk-{i}", Title = $"Dell Latitude 14 inch #{i}", Price = 200, CategoryId = 339 }, "latitude|322/339", uncapped: true);
    }
    // Seed 3 fast sales strictly in laptop-lat57-i5i7
    DateTime lapSoldT0 = new DateTime(2026, 12, 18, 10, 0, 0);
    lapSold.ObserveBatch("cat:339", new List<Listing>
    {
        new Listing { Id = "m95000010", Title = "Latitude 5490 i5-8350U", Price = 190, CategoryId = 339 },
        new Listing { Id = "m95000009", Title = "Latitude 5490 i5-8350U", Price = 195, CategoryId = 339 },
        new Listing { Id = "m95000008", Title = "Latitude 5490 i5-8350U", Price = 200, CategoryId = 339 },
        new Listing { Id = "m95000001", Title = "Latitude 5490 i5-8350U", Price = 210, CategoryId = 339 }
    }, _ => "latitude|322/339", nowOverride: lapSoldT0, uncapped: true);
    lapSold.ObserveBatch("cat:339", new List<Listing>
    {
        new Listing { Id = "m95000020", Title = "Latitude 5490 i5-8350U", Price = 205, CategoryId = 339 },
        new Listing { Id = "m95000019", Title = "Latitude 5490 i5-8350U", Price = 205, CategoryId = 339 },
        new Listing { Id = "m95000001", Title = "Latitude 5490 i5-8350U", Price = 210, CategoryId = 339 }
    }, _ => "latitude|322/339", nowOverride: lapSoldT0.AddMinutes(12), uncapped: true);

    double lat5490Typ = lapHist.TypicalPrice("latitude|322/339", 339, out int lat5490Cnt10, null, "Latitude 5490 i5-8350U", "", out string lat5490Lbl);
    double lat3190Typ = lapHist.TypicalPrice("latitude|322/339", 339, out int lat3190Cnt, null, "Dell Latitude 3190 Education Celeron", "", out string lat3190Lbl);
    double latUnkTyp = lapHist.TypicalPrice("latitude|322/339", 339, out int latUnkCnt, null, "Dell Latitude 14 inch", "", out _);
    CatalogPriceResolution? lat5490Cat10 = lapCat.ResolveForListing(new Listing { Title = "Latitude 5490 i5-8350U", Price = 120, CategoryId = 339 }, latRule8th, lapHist, lapSold);
    CatalogPriceResolution? lat3190Cat = lapCat.ResolveForListing(new Listing { Title = "Dell Latitude 3190 Education Celeron", Price = 80, CategoryId = 339 }, latRule8th, lapHist, lapSold);
    string liq5490 = lapSold.GetLiquidityNote("latitude|322/339", 339, 10, 30, variantKey: vLat5490I5?.Key, strictVariant: true);
    string liq3190 = lapSold.GetLiquidityNote("latitude|322/339", 339, 0, 30, variantKey: vLat3190Edu?.Key, strictVariant: true);
    string liqUnk = lapSold.GetLiquidityNote("latitude|322/339", 339, 10, 30, variantKey: vUnknownLaptop?.Key, strictVariant: true);

    Listing celeronAd = new Listing
    {
        Title = "Dell Latitude 3190 Education Celeron",
        Price = 80,
        PriceText = "€80",
        CategoryId = 339,
        TypicalPrice = lat3190Typ,
        TypicalCount = lat3190Cnt,
        TypicalVariantLabel = lat3190Lbl,
        Link = "/v/m-cel"
    };
    // Even if a caller injects TypicalPrice=170 with <8 samples or unknown label, Telegram/Discord & IsSuperDeal suppress % under and SUPER DEAL
    Listing celeronLowSample = new Listing
    {
        Title = "Dell Latitude 3190 Education Celeron",
        Price = 80,
        PriceText = "€80",
        CategoryId = 339,
        TypicalPrice = 170,
        TypicalCount = 5,
        TypicalVariantLabel = "Budget Laptop Celeron/Pentium/Atom",
        Link = "/v/m-cel2"
    };
    Listing lat5490Ad = new Listing
    {
        Title = "Latitude 5490 i5-8350U",
        Price = 120,
        PriceText = "€120",
        CategoryId = 339,
        TypicalPrice = lat5490Typ,
        TypicalCount = lat5490Cnt10,
        TypicalVariantLabel = lat5490Lbl,
        Link = "/v/m-5490"
    };
    string celTg = Telegram.BuildListingMessageBody(celeronLowSample, "", dutch: false);
    string celDisc = DiscordWebhookNotifier.BuildListingEmbedDescription(celeronLowSample, "", dutch: false);
    string lat5490Tg = Telegram.BuildListingMessageBody(lat5490Ad, "", dutch: false);
    DealGradeEvaluation lat5490Grade = DealGrader.Evaluate(lat5490Ad, latRule8th, lat5490Cat10?.NormalPrice ?? 0);

    // 28.23b: AI prompt + Celeron/Pentium/Atom guard + keyboard-era never overriding known CPU class
    string lapPrompt = AiGrader.BuildPrompt(celeronAd, latRule8th);
    Listing celeronAiBuy = new Listing
    {
        Id = "m-cel-ai",
        Title = "Dell Latitude 3190 Education Celeron",
        Price = 80,
        CategoryId = 339,
        LaptopKeyboardEra = "new",
        LaptopKeyboardCue = "Win11 key",
        AiVerdict = "BUY",
        AiReason = "Win11 key visible"
    };
    Filters.ApplyVerdictGuards(celeronAiBuy, latRule8th, effectiveMaxPrice: 200);
    Listing oldCoreAiBuy = new Listing
    {
        Id = "m-6th-ai",
        Title = "Dell Latitude 5470 i5-6200U",
        Price = 90,
        CategoryId = 339,
        LaptopKeyboardEra = "new",
        AiVerdict = "BUY",
        AiReason = "cheap laptop"
    };
    Filters.ApplyVerdictGuards(oldCoreAiBuy, latRule8th, effectiveMaxPrice: 200);
    Listing valid8thAiBuy = new Listing
    {
        Id = "m-8th-ai",
        Title = "Dell Latitude 5490 i5-8350U",
        Price = 120,
        CategoryId = 339,
        AiVerdict = "BUY",
        AiReason = "good 8th gen deal"
    };
    Filters.ApplyVerdictGuards(valid8thAiBuy, latRule8th, effectiveMaxPrice: 200);
    // Celeron skips standalone keyboard-photo era call
    int celKbCalls = 0;
    var (celKbEra, _) = await kbAgeGrader.DetectLaptopKeyboardEraAsync(celeronAiBuy, latRule8th,
        new BotSettings { AiEnabled = true, KeyboardEraDailyLimit = 10 },
        providerOverride: (_, _) => { celKbCalls++; return Task.FromResult("""{"keyboard_key":"win11"}"""); });

    // 28.23c: Bundle bonus words (kast, voeding, koeler...) only in desktop/PC categories (322/328, 322/335, 322/343), never in laptops (322/339, 322/325)
    string lapKast339 = Filters.FindBundleBonus("Dell Latitude 3190 Education, kast erbij", "latitude", out _, "322", 339);
    string lapBareKast339 = Filters.FindBundleBonus("kast erbij", "", out _, "322", 339);
    string lapVoeding339 = Filters.FindBundleBonus("Latitude 5490 met 65W voeding erbij", "latitude", out bool lapVoedBoost, "322", 339);
    string lapGratisKast339 = Filters.FindBundleBonus("Latitude 3190 gratis kast", "latitude", out _, "322", 339);
    string macKast325 = Filters.FindBundleBonus("MacBook Air M1, kast erbij", "macbook", out _, "322", 325);
    string macKoeler325 = Filters.FindBundleBonus("MacBook Pro, koeler erbij", "macbook", out _, "322", 325);
    string gpuKast353 = Filters.FindBundleBonus("RTX 3070, kast erbij", "rtx 3070", out _, "322", 353);
    string cpuKast343 = Filters.FindBundleBonus("i5-13600KF, kast erbij", "i5 13600k", out _, "322", 343);
    string moboKast335 = Filters.FindBundleBonus("B550 moederbord, kast erbij", "b550", out _, "322", 335);
    string pcKoeler328 = Filters.FindBundleBonus("i7-12700K, Noctua koeler erbij", "i7 12700k", out _, "322", 328);

    Check("28.23 Laptop variants (CPU+tier), >=8/unknown suppression, variant-scoped fast-mover, 8th-gen AI guard, and desktop-only bundle bonuses",
        vLat3190Edu?.Key == "laptop-budget-celeron" &&
        vLat3190NoCpu?.Key == "laptop-budget-unknown" && VariantClassifier.IsAmbiguousKey(vLat3190NoCpu.Key) &&
        vLat3190N4120?.Key == "laptop-lat3-celeron" &&
        vLat3420I3?.Key == "laptop-lat3-i3" &&
        vLat5490I5?.Key == "laptop-lat57-i5i7" &&
        vLat7490I7?.Key == "laptop-lat57-i5i7" &&
        vLatNoSeries?.Key == "laptop-unknown-i5i7" && VariantClassifier.IsAmbiguousKey(vLatNoSeries.Key) &&
        vTp11e?.Key == "laptop-budget-celeron" &&
        vTpE14Ryzen?.Key == "laptop-tp-el-ryzen" &&
        vTpT14I5?.Key == "laptop-tp-tx-i5i7" &&
        vProBook?.Key == "laptop-probook-i5i7" &&
        vEliteBook?.Key == "laptop-elitebook-i5i7" &&
        vChromebook?.Key == "laptop-budget-celeron" &&
        vElevenSix?.Key == "laptop-budget-i3" &&
        vUnknownLaptop?.Key == "laptop-unknown" &&
        vTufGpuNotLaptop?.Key == "gpu-rtx-4060" &&
        lat5490TooFew == 0 && lat5490Cnt7 == 7 && lat5490Cat7 == null &&
        Math.Abs(lat5490Typ - 200) < 1 && lat5490Cnt10 == 10 && lat5490Cat10 != null && Math.Abs(lat5490Cat10.NormalPrice - 200) < 1 &&
        lat3190Typ == 0 && lat3190Cnt == 0 && lat3190Cat == null &&
        latUnkTyp == 0 && latUnkCnt == 0 &&
        liq5490.Contains("Fast mover") && liq3190 == "" && liqUnk == "" &&
        !Filters.IsSuperDeal(celeronAd, latRule8th) &&
        !Filters.IsSuperDeal(celeronLowSample, latRule8th) &&
        !celTg.Contains("% under") && !celTg.Contains("Great deal") &&
        !celDisc.Contains("% under") && !celDisc.Contains("Great deal") &&
        Filters.IsSuperDeal(lat5490Ad, latRule8th) &&
        lat5490Tg.Contains("Great deal") &&
        lat5490Grade.Grade == DealGrade.Bargain &&
        lapPrompt.Contains("Celeron", StringComparison.OrdinalIgnoreCase) &&
        lapPrompt.Contains("NEVER override a known CPU class", StringComparison.OrdinalIgnoreCase) &&
        celeronAiBuy.AiVerdict != "BUY" && celeronAiBuy.AiVerdict == "SKIP" &&
        oldCoreAiBuy.AiVerdict == "SKIP" &&
        valid8thAiBuy.AiVerdict == "BUY" &&
        AiGrader.HasKnownLaptopAgeInText(celeronAiBuy) && celKbEra == "" && celKbCalls == 0 &&
        lapKast339 == "" && lapBareKast339 == "" && lapVoeding339 == "" && !lapVoedBoost && lapGratisKast339 == "" &&
        macKast325 == "" && macKoeler325 == "" && gpuKast353 == "" &&
        cpuKast343 == "kast erbij" && moboKast335 == "kast erbij" && pcKoeler328 == "koeler erbij");

    // 28.24 Item 19: Orphan #hi bucket (no low bucket or blind low bucket) drops min_price floor to 0 so cheap ads aren't missed
    FirehoseBucket orphanHiBucket = new FirehoseBucket("322/328#hi", "322", 328, IsHotSubCategory: true, MaxRulePriceEuros: 800, MinRulePriceEuros: 300);
    FirehoseBucket siblingLowBucket = new FirehoseBucket("322/328", "322", 328, IsHotSubCategory: true, MaxRulePriceEuros: 300, MinRulePriceEuros: 0);
    HashSet<string> bothHealthy = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "322/328", "322/328#hi" };
    HashSet<string> hiOnlyHealthy = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "322/328#hi" };
    HashSet<string> lowBlindSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "322/328" };
    Dictionary<string, FirehoseBucket> coveredWhenLowBlind = SearchScheduler.GetCoveredBuckets(pc328Rules, hotSubCategoryThreshold: 2, blindFeedKeys: lowBlindSet);
    HashSet<string> healthyWhenLowBlind = new HashSet<string>(coveredWhenLowBlind.Keys, StringComparer.OrdinalIgnoreCase);

    Check("28.24 Orphan #hi bucket drops API min_price floor to 0 when low sibling is missing or blind, keeping cap when low sibling is healthy",
        SearchScheduler.GetEffectiveBucketMinPriceEuros(orphanHiBucket, bothHealthy) == 300 &&
        SearchScheduler.GetEffectiveBucketMinPriceEuros(orphanHiBucket, hiOnlyHealthy) == 0 &&
        SearchScheduler.GetEffectiveBucketMinPriceEuros(orphanHiBucket, healthyWhenLowBlind) == 0 &&
        SearchScheduler.GetEffectiveBucketMinPriceEuros(orphanHiBucket, null) == 0 &&
        SearchScheduler.GetEffectiveBucketMinPriceEuros(siblingLowBucket, bothHealthy) == 0 &&
        SearchScheduler.BuildPriceRangeQueryParam(800, SearchScheduler.GetEffectiveBucketMinPriceEuros(orphanHiBucket, hiOnlyHealthy)) == "&attributeRanges[]=PriceCents:0:80000");

    // 28.25 Item 20: Far pickup-only ads with big saving (>=€80 or price>=€100 & Great/Super Deal) sent silently with 📦 tag and no urgent
    ProductCatalog farCat = new ProductCatalog();
    SearchRule cpuUrgentRule = new SearchRule { Query = "i9 14900kf", MaxPrice = 350, Category = "322", SubCategory = 343, Urgent = true, MaxKm = 25 };
    SearchRule ramStrictKmRule = new SearchRule { Query = "ddr4 16gb", MaxPrice = 50, Category = "322", SubCategory = 331, MaxKm = 15 };

    Listing i9Steal = new Listing
    {
        Title = "i9-14900KF nieuw verzegeld",
        Price = 200,
        PriceText = "€200",
        CategoryId = 343,
        CanShip = false,
        DistanceKm = 120,
        Link = "/v/m-i9-200"
    };
    CatalogPriceResolution? i9Res = farCat.ResolveForListing(i9Steal, cpuUrgentRule, null, null);
    DealGradeEvaluation i9StealGrade = DealGrader.Evaluate(i9Steal, cpuUrgentRule, i9Res?.NormalPrice ?? 0);
    i9Steal.CatalogNormalPrice = i9Res?.NormalPrice ?? 0;
    i9Steal.CatalogProductName = i9Res?.ProductName ?? "";
    i9Steal.CatalogIsFallback = i9Res?.IsFallback ?? true;
    i9Steal.TypicalPrice = i9Res?.NormalPrice ?? 0;
    i9Steal.DealGrade = i9StealGrade.Grade;
    i9Steal.DealPctUnder = i9StealGrade.PctUnder;
    i9Steal.DealSavingEuros = i9StealGrade.SavingEuros;
    bool i9StealAllowed = Filters.ShouldAllowFarPickupOnly(i9Steal, cpuUrgentRule, "STEAL", out string i9Notice);
    i9Steal.FarPickupNotice = i9Notice;
    string i9Tg = Telegram.BuildListingMessageBody(i9Steal, "STEAL", dutch: false);
    string i9Disc = DiscordWebhookNotifier.BuildListingEmbedDescription(i9Steal, "STEAL", dutch: false);

    Listing i9SmallSave = new Listing
    {
        Title = "i9-14900KF nieuw verzegeld",
        Price = 330,
        PriceText = "€330",
        CategoryId = 343,
        CanShip = false,
        DistanceKm = 120
    };
    CatalogPriceResolution? i9SmallRes = farCat.ResolveForListing(i9SmallSave, cpuUrgentRule, null, null);
    DealGradeEvaluation i9SmallGrade = DealGrader.Evaluate(i9SmallSave, cpuUrgentRule, i9SmallRes?.NormalPrice ?? 0);
    i9SmallSave.CatalogNormalPrice = i9SmallRes?.NormalPrice ?? 0;
    i9SmallSave.TypicalPrice = i9SmallRes?.NormalPrice ?? 0;
    i9SmallSave.DealGrade = i9SmallGrade.Grade;
    i9SmallSave.DealSavingEuros = i9SmallGrade.SavingEuros;
    bool i9SmallAllowed = Filters.ShouldAllowFarPickupOnly(i9SmallSave, cpuUrgentRule, "", out _);

    Listing ramFarCheap = new Listing
    {
        Title = "DDR4 16GB",
        Price = 30,
        PriceText = "€30",
        CategoryId = 331,
        CanShip = false,
        DistanceKm = 80
    };
    CatalogPriceResolution? ramRes = farCat.ResolveForListing(ramFarCheap, ramStrictKmRule, null, null);
    DealGradeEvaluation ramGrade = DealGrader.Evaluate(ramFarCheap, ramStrictKmRule, ramRes?.NormalPrice ?? 0);
    ramFarCheap.CatalogNormalPrice = ramRes?.NormalPrice ?? 0;
    ramFarCheap.TypicalPrice = ramRes?.NormalPrice ?? 0;
    ramFarCheap.DealGrade = ramGrade.Grade;
    ramFarCheap.DealSavingEuros = ramGrade.SavingEuros;
    bool ramFarAllowed = Filters.ShouldAllowFarPickupOnly(ramFarCheap, ramStrictKmRule, "STEAL", out _);

    // Price >= €100 + Great/Super Deal rescues even when saving is slightly under €80 (e.g. RTX 3060 €110 vs €185 = €75)
    Listing rtx3060Far = new Listing
    {
        Title = "RTX 3060 12GB",
        Price = 110,
        PriceText = "€110",
        CategoryId = 353,
        CanShip = false,
        DistanceKm = 65,
        CatalogNormalPrice = 185,
        TypicalPrice = 185,
        DealGrade = DealGrade.Bargain,
        DealSavingEuros = 75
    };
    bool rtx3060FarAllowed = Filters.ShouldAllowFarPickupOnly(rtx3060Far, new SearchRule { Query = "rtx 3060", Category = "322", SubCategory = 353 }, "BARGAIN", out string rtxNotice);

    Check("28.25 Far pickup-only rescues >=€80 saving (or >=€100 Great/Super Deal) silently with exact 📦 tag; skips €330 i9-14900KF and €30 DDR4 16GB",
        VariantClassifier.ClassifyConditionBand("", "i9-14900KF nieuw verzegeld") == VariantClassifier.ConditionNew &&
        i9Res != null && Math.Abs(i9Res.NormalPrice - 400) < 1 &&
        i9StealAllowed &&
        i9Notice == "📦 Alleen ophalen (120 km) – vraag om verzending" &&
        Telegram.ShouldSendSilently(i9Steal, night: false, alert: "STEAL") &&
        Telegram.ShouldSendSilently(i9Steal, night: false, alert: "URGENT") &&
        !DiscordWebhookNotifier.ShouldPing(i9Steal, night: false, alert: "STEAL") &&
        i9Tg.Contains("📦 Alleen ophalen (120 km) – vraag om verzending") &&
        i9Disc.Contains("📦 Alleen ophalen (120 km) – vraag om verzending") &&
        !i9SmallAllowed &&
        !ramFarAllowed &&
        rtx3060FarAllowed && rtxNotice == "📦 Alleen ophalen (65 km) – vraag om verzending");

    // 28.26 Item 21: Far pickup-only rescue fires for high-saving MIN_BID GPU in scam-heavy category (RTX 3070 €120 vs €270, 29 km),
    // skips €230 and €30 DDR4 16GB while returning computed typical + saving for skipped-event logging
    ListingHistory gpu3070Hist = new ListingHistory(Path.Combine(simDir, "gpu3070_far"));
    for (int i = 0; i < 10; i++)
    {
        gpu3070Hist.Remember(new Listing
        {
            Id = $"m247800{i}",
            Title = $"Gigabyte GeForce RTX 3070 8G #{i}",
            Price = 270,
            CategoryId = 353
        }, "rtx 3070|322/353", uncapped: true);
    }
    ProductCatalog farGpuCat = new ProductCatalog();
    SearchRule rtx3070Rule = new SearchRule { Query = "rtx 3070", MaxPrice = 200, Category = "322", SubCategory = 353, Urgent = true };

    Listing rtx3070MinBid120 = new Listing
    {
        Id = "m2478669076",
        Title = "Gigabyte GeForce RTX 3070 Vision OC 8G",
        Price = 120,
        PriceType = "MIN_BID",
        PriceText = "Bieden vanaf €120",
        CategoryId = 353,
        CanShip = false,
        DistanceKm = 29,
        Link = "/v/m2478669076"
    };
    CatalogPriceResolution? rtx3070Res = farGpuCat.ResolveForListing(rtx3070MinBid120, rtx3070Rule, gpu3070Hist, null);
    DealGradeEvaluation rtx3070Grade120 = DealGrader.Evaluate(rtx3070MinBid120, rtx3070Rule, rtx3070Res?.NormalPrice ?? 0);
    rtx3070MinBid120.CatalogNormalPrice = rtx3070Res?.NormalPrice ?? 0;
    rtx3070MinBid120.CatalogProductName = rtx3070Res?.ProductName ?? "";
    rtx3070MinBid120.CatalogSampleCount = rtx3070Res?.SampleCount ?? 0;
    rtx3070MinBid120.CatalogIsFallback = rtx3070Res?.IsFallback ?? false;
    rtx3070MinBid120.TypicalPrice = rtx3070Res?.NormalPrice ?? 0;
    rtx3070MinBid120.TypicalCount = rtx3070Res?.SampleCount ?? 0;
    rtx3070MinBid120.DealGrade = rtx3070Grade120.Grade;
    rtx3070MinBid120.DealPctUnder = rtx3070Grade120.PctUnder;
    rtx3070MinBid120.DealSavingEuros = rtx3070Grade120.SavingEuros;
    bool rtx3070Allowed120 = Filters.ShouldAllowFarPickupOnly(
        rtx3070MinBid120, rtx3070Rule, "⚠️ CHECK SELLER",
        out string rtx3070Notice120, out double rtx3070Typ120, out double rtx3070Sav120);
    rtx3070MinBid120.FarPickupNotice = rtx3070Notice120;
    string rtx3070Tg120 = Telegram.BuildListingMessageBody(rtx3070MinBid120, "⚠️ CHECK SELLER", dutch: false);
    string rtx3070Disc120 = DiscordWebhookNotifier.BuildListingEmbedDescription(rtx3070MinBid120, "⚠️ CHECK SELLER", dutch: false);

    // MIN_BID with priceCents=0 but MentionedPrice=120 also counts as €120
    Listing rtx3070MentionedMinBid = new Listing
    {
        Title = "Gigabyte GeForce RTX 3070 Vision OC 8G",
        Price = 0,
        PriceType = "MIN_BID",
        MentionedPrice = 120,
        CategoryId = 353,
        CanShip = false,
        DistanceKm = 29,
        CatalogNormalPrice = 270,
        TypicalPrice = 270,
        TypicalCount = 10
    };
    bool rtx3070MentionedAllowed = Filters.ShouldAllowFarPickupOnly(
        rtx3070MentionedMinBid, rtx3070Rule, "", out _, out double mentTyp, out double mentSav);

    // Same 3070 at €230 (saving €40 < €80) -> skipped, with typical=270 & saving=40 computed for skipped event
    Listing rtx3070MinBid230 = new Listing
    {
        Id = "m2478669077",
        Title = "Gigabyte GeForce RTX 3070 Vision OC 8G",
        Price = 230,
        PriceType = "MIN_BID",
        PriceText = "Bieden vanaf €230",
        CategoryId = 353,
        CanShip = false,
        DistanceKm = 29,
        CatalogNormalPrice = rtx3070Res?.NormalPrice ?? 0,
        TypicalPrice = rtx3070Res?.NormalPrice ?? 0,
        TypicalCount = rtx3070Res?.SampleCount ?? 0
    };
    bool rtx3070Allowed230 = Filters.ShouldAllowFarPickupOnly(
        rtx3070MinBid230, rtx3070Rule, "", out _, out double rtx3070Typ230, out double rtx3070Sav230);

    // Explicit scam phrase still blocks rescue even with big saving
    Listing rtx3070ScamText = new Listing
    {
        Title = "Gigabyte GeForce RTX 3070 Vision OC 8G",
        Description = "Stuur me een bericht via whatsapp voor snelle deal",
        Price = 120,
        PriceType = "MIN_BID",
        CategoryId = 353,
        CanShip = false,
        DistanceKm = 29,
        CatalogNormalPrice = 270,
        TypicalPrice = 270,
        TypicalCount = 10
    };
    bool rtx3070ScamBlocked = !Filters.ShouldAllowFarPickupOnly(rtx3070ScamText, rtx3070Rule, "", out _, out _, out _);

    // DDR4 16GB €30 at 80 km -> skipped with typical=85, saving=55
    bool ramFarAllowed21 = Filters.ShouldAllowFarPickupOnly(
        ramFarCheap, ramStrictKmRule, "STEAL", out _, out double ramTyp21, out double ramSav21);

    Check("28.26 Item 21: RTX 3070 MIN_BID €120 at 29 km (typical €270, scam-heavy cat 353) rescues silently with 📦 tag; €230 & DDR4 €30 skip with computed typical/saving; scam phrases stay blocked",
        rtx3070Res != null && Math.Abs(rtx3070Res.NormalPrice - 270) < 1 &&
        rtx3070Grade120.Grade == DealGrade.Check &&
        rtx3070Allowed120 &&
        Math.Abs(rtx3070Typ120 - 270) < 1 && Math.Abs(rtx3070Sav120 - 150) < 1 &&
        rtx3070Notice120 == "📦 Alleen ophalen (29 km) – vraag om verzending" &&
        Telegram.ShouldSendSilently(rtx3070MinBid120, night: false, alert: "⚠️ CHECK SELLER") &&
        Telegram.ShouldSendSilently(rtx3070MinBid120, night: false, alert: "URGENT") &&
        !DiscordWebhookNotifier.ShouldPing(rtx3070MinBid120, night: false, alert: "⚠️ CHECK SELLER") &&
        rtx3070Tg120.Contains("📦 Alleen ophalen (29 km) – vraag om verzending") &&
        rtx3070Disc120.Contains("📦 Alleen ophalen (29 km) – vraag om verzending") &&
        rtx3070MentionedAllowed && Math.Abs(mentTyp - 270) < 1 && Math.Abs(mentSav - 150) < 1 &&
        !rtx3070Allowed230 && Math.Abs(rtx3070Typ230 - 270) < 1 && Math.Abs(rtx3070Sav230 - 40) < 1 &&
        !ramFarAllowed21 && Math.Abs(ramTyp21 - 85) < 1 && Math.Abs(ramSav21 - 55) < 1 &&
        rtx3070ScamBlocked);

    // 28.27 Item 22: Safety-miss diagnostics (firehoseSeen + firehoseSeenPrice + idVsWatermark + cap + overflow + age),
    // legacy ProcessedIdStore backward compatibility, zero extra fields on feed/keyword events, and >6h old-post tag
    string diagStoreDir = Path.Combine(simDir, "safety_diag_store");
    Directory.CreateDirectory(diagStoreDir);
    DateTime diagNowUtc = new DateTime(2026, 12, 20, 15, 0, 0, DateTimeKind.Utc);
    // Write a legacy string-only entry to verify seamless migration on Load()
    File.WriteAllText(
        Path.Combine(diagStoreDir, "processed_ids.json"),
        $$$"""{"cat:322/353":{"m2478000100":"{{{diagNowUtc.AddHours(-2):O}}}"}}""");
    ProcessedIdStore diagStore = new ProcessedIdStore(diagStoreDir);
    diagStore.Load();
    bool legacyLoaded = diagStore.TryGetSeenInfo("cat:322/353", "m2478000100", out _, out double legacyPrice, diagNowUtc) &&
                        legacyPrice == 0;

    // Firehose fetches m2478005000 at €300 (rule max €200, bucket cap €350), saves & reloads
    await SearchScheduler.RunFirehoseWithCatchUpAsync(
        fetchPageAsync: _ => Task.FromResult<(List<Listing>, bool)>((new List<Listing>
        {
            new Listing { Id = "m2478005000", Title = "RTX 3070 8GB", Price = 300, CategoryId = 353, PostedAtUtc = diagNowUtc.AddHours(-30) },
            new Listing { Id = "m2478000100", Title = "Old GPU", Price = 250, CategoryId = 353 }
        }, false)),
        currentWatermark: 2478000100L,
        onNormalAdAsync: (_, _, _) => Task.CompletedTask,
        processedIds: diagStore,
        scopeKey: "cat:322/353",
        utcNowOverride: diagNowUtc.AddHours(-1));
    diagStore.Save();

    ProcessedIdStore diagStoreReloaded = new ProcessedIdStore(diagStoreDir);
    diagStoreReloaded.Load();

    Listing safetyPriceDropAd = new Listing
    {
        Id = "m2478005000",
        Title = "RTX 3070 8GB",
        Price = 180,
        PriceText = "€180",
        CategoryId = 353,
        FoundVia = "safety",
        PostedAtUtc = diagNowUtc.AddHours(-30),
        Link = "/v/m2478005000"
    };
    SearchScheduler.SafetyMissDiagnostics seenDropDiag = SearchScheduler.BuildSafetyMissDiagnostics(
        safetyPriceDropAd,
        bucketKey: "322/353",
        bucketWatermark: 2478006000L,
        bucketCapEuros: 350,
        processedIds: diagStoreReloaded,
        lastOverflowUtc: diagNowUtc.AddMinutes(-12.5),
        utcNowOverride: diagNowUtc);
    Dictionary<string, object?> safetySentEvent = SearchScheduler.BuildSentEventData(
        "userhash", safetyPriceDropAd, rtx3070Rule, "safety", "", 1800, "BUY", "gpu", seenDropDiag);
    string safetyLogLine = SearchScheduler.FormatSafetyMissLogLine(safetyPriceDropAd, rtx3070Rule, seenDropDiag);

    // Ad never seen in firehose store with ID far below watermark
    Listing neverSeenOldAd = new Listing
    {
        Id = "m2477100000",
        Title = "RTX 3070 Founders",
        Price = 190,
        PriceText = "€190",
        CategoryId = 353,
        FoundVia = "safety",
        PostedAtUtc = diagNowUtc.AddDays(-3),
        Link = "/v/m2477100000"
    };
    SearchScheduler.SafetyMissDiagnostics neverSeenDiag = SearchScheduler.BuildSafetyMissDiagnostics(
        neverSeenOldAd,
        bucketKey: "322/353",
        bucketWatermark: 2478006000L,
        bucketCapEuros: 350,
        processedIds: diagStoreReloaded,
        lastOverflowUtc: null,
        utcNowOverride: diagNowUtc);

    // Feed and keyword alerts carry NO safety-miss diagnostic fields
    Dictionary<string, object?> feedSentEvent = SearchScheduler.BuildSentEventData(
        "userhash", safetyPriceDropAd, rtx3070Rule, "feed", "", 1.5, "BUY", "gpu", safetyDiag: null);
    Dictionary<string, object?> keywordSentEvent = SearchScheduler.BuildSentEventData(
        "userhash", safetyPriceDropAd, rtx3070Rule, "keyword", "", 2.0, "BUY", "gpu", safetyDiag: null);

    // Old-post tag (>6h on safety alerts only)
    string oldTag3Days = Filters.FormatSafetyOldPostNotice(neverSeenOldAd, diagNowUtc);
    string oldTag10Hours = Filters.FormatSafetyOldPostNotice(
        new Listing { FoundVia = "safety", PostedAtUtc = diagNowUtc.AddHours(-10) }, diagNowUtc);
    string oldTag3Hours = Filters.FormatSafetyOldPostNotice(
        new Listing { FoundVia = "safety", PostedAtUtc = diagNowUtc.AddHours(-3) }, diagNowUtc);
    string oldTagFeed = Filters.FormatSafetyOldPostNotice(
        new Listing { FoundVia = "feed", PostedAtUtc = diagNowUtc.AddDays(-3) }, diagNowUtc);
    neverSeenOldAd.SafetyOldPostNote = oldTag3Days;
    string oldTagTg = Telegram.BuildListingMessageBody(neverSeenOldAd, "", dutch: true);
    string oldTagDisc = DiscordWebhookNotifier.BuildListingEmbedDescription(neverSeenOldAd, "", dutch: true);

    Check("28.27 Item 22: Safety-miss diagnostics capture firehoseSeen+price, negative idVsWatermark, cap/overflow/age, safety_miss BotLog, omit fields on feed/keyword, and tag >6h safety alerts",
        legacyLoaded &&
        seenDropDiag.FirehoseSeen &&
        seenDropDiag.FirehoseSeenPrice.HasValue && Math.Abs(seenDropDiag.FirehoseSeenPrice.Value - 300) < 0.01 &&
        seenDropDiag.IdVsWatermark == -1000L &&
        seenDropDiag.BucketCapEuros == 350 &&
        seenDropDiag.LastOverflowMinAgo.HasValue && Math.Abs(seenDropDiag.LastOverflowMinAgo.Value - 12.5) < 0.1 &&
        seenDropDiag.HoursSincePosted.HasValue && Math.Abs(seenDropDiag.HoursSincePosted.Value - 30.0) < 0.1 &&
        safetySentEvent.ContainsKey("idVsWatermark") &&
        (bool)safetySentEvent["firehoseSeen"]! &&
        Math.Abs((double)safetySentEvent["firehoseSeenPrice"]! - 300) < 0.01 &&
        (int)safetySentEvent["bucketCapEuros"]! == 350 &&
        safetySentEvent.ContainsKey("lastOverflowMinAgo") &&
        safetySentEvent.ContainsKey("hoursSincePosted") &&
        safetyLogLine.StartsWith("safety_miss ", StringComparison.Ordinal) &&
        safetyLogLine.Contains("firehoseSeen=true") &&
        safetyLogLine.Contains("firehoseSeenPrice=€300") &&
        !neverSeenDiag.FirehoseSeen &&
        neverSeenDiag.FirehoseSeenPrice == null &&
        neverSeenDiag.IdVsWatermark == -906000L &&
        neverSeenDiag.LastOverflowMinAgo == null &&
        !feedSentEvent.ContainsKey("firehoseSeen") && !feedSentEvent.ContainsKey("idVsWatermark") &&
        !keywordSentEvent.ContainsKey("firehoseSeen") && !keywordSentEvent.ContainsKey("idVsWatermark") &&
        oldTag3Days == "🔁 ouder bericht (3 dagen)" &&
        oldTag10Hours == "🔁 ouder bericht (10 uur)" &&
        oldTag3Hours == "" &&
        oldTagFeed == "" &&
        oldTagTg.Contains("🔁 ouder bericht (3 dagen)") &&
        oldTagDisc.Contains("🔁 ouder bericht (3 dagen)"));

    await AlertRegressionTests.Run(simDir, tuUser, Check);
    await Roadmap24To37Tests.Run(simDir, repoRoot, Check);
    Console.WriteLine($"\n=== RESULT: {passed} passed, {failed} failed ===");
    Environment.Exit(failed == 0 ? 0 : 1);
}
finally
{
    try { Directory.Delete(simDir, recursive: true); } catch { }
}

static byte[] BuildTestBaselineJpeg(bool whiteBorder)
{
    // Builds a minimal valid 64x64 (8x8 blocks) 1-component Baseline JPEG (SOF0) with DQT q0=16.
    // whiteBorder=true: outer border blocks DC=63 (~lum 254), inner subject blocks DC=-40 (~lum 48).
    // whiteBorder=false: varied room/desk border blocks DC in [-20..10] (~lum 88..148), inner subject DC=-40.
    List<byte> jpg = new List<byte> { 0xFF, 0xD8 };

    // DQT: table 0, 8-bit, q[0]=16, rest=16
    jpg.AddRange(new byte[] { 0xFF, 0xDB, 0x00, 0x43, 0x00 });
    for (int i = 0; i < 64; i++) jpg.Add(16);

    // SOF0: 8-bit, 64x64, 1 component (id=1, 1x1, quant=0)
    jpg.AddRange(new byte[] { 0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x40, 0x00, 0x40, 0x01, 0x01, 0x11, 0x00 });

    // DHT DC table 0: len1->sym 0 (code 0), len2->sym 4 (10), len3->sym 5 (110), len4->sym 6 (1110), len5->sym 7 (11110)
    byte[] dcCounts = new byte[] { 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
    byte[] dcSyms = new byte[] { 0, 4, 5, 6, 7 };
    int dcLen = 2 + 1 + 16 + dcSyms.Length;
    jpg.AddRange(new byte[] { 0xFF, 0xC4, (byte)(dcLen >> 8), (byte)(dcLen & 0xFF), 0x00 });
    jpg.AddRange(dcCounts);
    jpg.AddRange(dcSyms);

    // DHT AC table 0: len1->sym 0x00 EOB (code 0)
    byte[] acCounts = new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
    byte[] acSyms = new byte[] { 0x00 };
    int acLen = 2 + 1 + 16 + acSyms.Length;
    jpg.AddRange(new byte[] { 0xFF, 0xC4, (byte)(acLen >> 8), (byte)(acLen & 0xFF), 0x10 });
    jpg.AddRange(acCounts);
    jpg.AddRange(acSyms);

    // SOS: 1 component (id=1, DC=0 AC=0)
    jpg.AddRange(new byte[] { 0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00 });

    int bitBuf = 0, bitCount = 0;
    void WriteBits(int value, int nBits)
    {
        for (int i = nBits - 1; i >= 0; i--)
        {
            bitBuf = (bitBuf << 1) | ((value >> i) & 1);
            bitCount++;
            if (bitCount == 8)
            {
                byte b = (byte)bitBuf;
                jpg.Add(b);
                if (b == 0xFF) jpg.Add(0x00); // JPEG byte stuffing
                bitBuf = 0;
                bitCount = 0;
            }
        }
    }

    int prevDc = 0;
    for (int by = 0; by < 8; by++)
    {
        for (int bx = 0; bx < 8; bx++)
        {
            bool isBorder = bx == 0 || bx == 7 || by == 0 || by == 7;
            int targetDc = isBorder
                ? (whiteBorder ? 63 : (-16 + ((bx + by) % 2) * 24))
                : -40;
            int diff = targetDc - prevDc;
            prevDc = targetDc;

            if (diff == 0)
            {
                WriteBits(0b0, 1); // sym 0
            }
            else
            {
                int abs = Math.Abs(diff);
                int cat = abs < 16 ? 4 : (abs < 32 ? 5 : (abs < 64 ? 6 : 7));
                if (cat == 4) WriteBits(0b10, 2);
                else if (cat == 5) WriteBits(0b110, 3);
                else if (cat == 6) WriteBits(0b1110, 4);
                else WriteBits(0b11110, 5);

                int enc = diff > 0 ? diff : diff + ((1 << cat) - 1);
                WriteBits(enc, cat);
            }

            WriteBits(0b0, 1); // AC EOB
        }
    }

    if (bitCount > 0)
    {
        byte b = (byte)((bitBuf << (8 - bitCount)) | ((1 << (8 - bitCount)) - 1));
        jpg.Add(b);
        if (b == 0xFF) jpg.Add(0x00);
    }

    jpg.AddRange(new byte[] { 0xFF, 0xD9 });
    return jpg.ToArray();
}

static string FindRepoRoot()
{
    DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
    for (int i = 0; i < 8 && dir != null; i++)
    {
        if (File.Exists(Path.Combine(dir.FullName, "MarktplaatsNotifier.csproj")))
        {
            return dir.FullName;
        }
        dir = dir.Parent;
    }
    return Environment.CurrentDirectory;
}

class MockHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> fn;
    public MockHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) => this.fn = fn;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => fn(request);
}
