using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TriSoftic.GrowthEngine.Modules.Publishing;

namespace TriSoftic.GrowthEngine.Tests.Integration;

/// <summary>The download campaign: the AI writes it and nothing is spent; a person starts it once; the budget is capped; weak ads are paused.</summary>
[Collection("host")]
public sealed class CampaignTests(TestHost host)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private FakeClock Clock => host.Services.GetRequiredService<FakeClock>();

    private static string Ad(string headline, string text, string fact = "f-friends") => $$"""{"angle":"friends","headline":"{{headline}}","primaryText":"{{text}}","description":"Free to play with ads","factRefs":["{{fact}}"],"imageBrief":"a colourful cartoon board game on a table"}""";
    private static string Good() => $$"""{"strategy":"Too little data yet, so three angles are tested.","ads":[{{Ad("Play Ludo with friends", "Two players can play on a single phone using pass-and-play.")}},{{Ad("Ludo without waiting", "Pass one phone around and play Ludo together.")}},{{Ad("One phone, one board", "Start a game of Ludo on the phone you already have.")}}]}""";

    private async Task<(Guid Pid, HttpClient Admin)> ProductAsync()
    {
        FakeMarketingApi.Configured = true; FakeMarketingApi.FailCreate = null; FakeMarketingApi.Currency = "PKR"; FakeMarketingApi.MinDaily = 27763;
        var admin = await host.LoginAdminAsync();
        var email = $"cp-{Guid.NewGuid():N}@test.local";
        (await admin.PostAsJsonAsync("/api/v1/users", new { email, displayName = "Approver", password = "Some-Strong-Pass-123", roles = new[] { "Approver" }, allProducts = true })).EnsureSuccessStatusCode();
        var approver = await host.LoginAsync(email, "Some-Strong-Pass-123");
        var cats = await admin.GetFromJsonAsync<JsonElement>("/api/v1/product-categories", Json);
        var catId = cats.EnumerateArray().First(c => c.GetProperty("name").GetString() == "Software development company").GetProperty("id").GetGuid();
        var pid = (await (await admin.PostAsJsonAsync("/api/v1/products", new { name = "Ludo" + Guid.NewGuid().ToString("N")[..6], categoryId = catId, identifiers = new Dictionary<string, string> { ["googlePlayId"] = "com.test.ludo" } })).Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("id").GetGuid();
        await admin.PostAsync($"/api/v1/products/{pid}/profile/versions", null);
        await admin.PutAsJsonAsync($"/api/v1/products/{pid}/profile/versions/1", new
        {
            content = new
            {
                summary = "A Ludo board game for Android",
                facts = new object[] { new { id = "f-friends", category = "Feature", text = "Two players can play on a single phone using pass-and-play.", evidence = "Store", verified = true } },
                claims = Array.Empty<object>(), markets = new[] { new { country = "PK", languages = new[] { "en" } } },
            },
        });
        (await admin.PostAsync($"/api/v1/products/{pid}/profile/versions/1/submit", null)).EnsureSuccessStatusCode();
        var ap = (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/approvals?status=Pending&subjectId={pid}", Json)).EnumerateArray().Single().GetProperty("id").GetGuid();
        (await approver.PostAsJsonAsync($"/api/v1/approvals/{ap}/decision", new { decision = "Approved" })).EnsureSuccessStatusCode();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
        db.Accounts.Add(new ChannelAccount { Id = Guid.NewGuid(), ProductId = pid, Provider = "facebook-page", Channel = "Facebook", ExternalId = "page" + Guid.NewGuid().ToString("N")[..10], DisplayName = "Page", Status = AccountStatus.Connected, ConnectedAt = Clock.UtcNow });
        await db.SaveChangesAsync();
        return (pid, admin);
    }

    private static Task<HttpResponseMessage> WriteAsync(HttpClient admin, Guid pid, decimal daily = 300m)
        => admin.PostAsJsonAsync($"/api/v1/publishing/products/{pid}/campaigns", new { adAccountId = "act_1527041687150153", dailyBudget = daily, days = 7, countries = "pk" });

    private async Task<JsonElement> LatestAsync(HttpClient admin, Guid pid)
        => (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/publishing/products/{pid}/campaigns", Json)).GetProperty("campaigns")[0];

    [Fact]
    public async Task Written_by_the_AI_then_started_once_with_a_capped_total_and_weak_ads_are_paused()
    {
        var (pid, admin) = await ProductAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await WriteAsync(admin, pid, 100m)).StatusCode);   // below Meta's minimum for the account

        FakeAiProvider.Script.Clear();
        FakeAiProvider.Script.Enqueue($$"""{"strategy":"x","ads":[{{Ad("The best Ludo", "Guaranteed fun with 5000 players every day.")}},{{Ad("Two", "Two players can play on a single phone.", "f-invented")}}]}""");
        FakeAiProvider.Script.Enqueue(Good());
        var res = await WriteAsync(admin, pid);
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        var draft = await LatestAsync(admin, pid);
        var id = draft.GetProperty("id").GetGuid();
        Assert.Equal("Draft", draft.GetProperty("status").GetString()); Assert.Equal(2100m, draft.GetProperty("total").GetDecimal()); Assert.Equal(3, draft.GetProperty("ads").GetArrayLength());
        string pageId;
        using (var scope = host.Services.CreateScope()) pageId = scope.ServiceProvider.GetRequiredService<PublishingDbContext>().Accounts.Single(a => a.ProductId == pid).ExternalId;
        Assert.DoesNotContain(FakeMarketingApi.Campaigns, c => c.PageId == pageId);   // nothing at Meta yet

        // a game Meta does not know as an Android app cannot be advertised: say so and keep the draft
        FakeMarketingApi.AppRegistered = false;
        try
        {
            var refused = await admin.PostAsync($"/api/v1/publishing/products/{pid}/campaigns/{id}/start", null);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode); Assert.Contains("com.test.ludo", await refused.Content.ReadAsStringAsync());
        }
        finally { FakeMarketingApi.AppRegistered = true; }
        Assert.Equal("Draft", (await LatestAsync(admin, pid)).GetProperty("status").GetString());

        var start = await admin.PostAsync($"/api/v1/publishing/products/{pid}/campaigns/{id}/start", null);
        Assert.True(start.IsSuccessStatusCode, await start.Content.ReadAsStringAsync());
        var sent = FakeMarketingApi.Campaigns.Single(c => c.PageId == pageId);
        Assert.Equal(210000, sent.LifetimeBudgetMinor); Assert.Equal("INSTALL_MOBILE_APP", sent.CallToAction); Assert.Equal("555", sent.App.Id); Assert.Equal(new[] { "PK" }, sent.Countries);
        Assert.All(sent.Ads, a => { Assert.Equal(sent.App.StoreUrl, a.LinkUrl); Assert.NotEmpty(a.Image); });
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/v1/publishing/products/{pid}/campaigns/{id}/start", null)).StatusCode);

        string campaignId; List<CampaignAd> ads;
        using (var scope = host.Services.CreateScope())
        {
            var row = scope.ServiceProvider.GetRequiredService<PublishingDbContext>().AdCampaigns.Single(c => c.Id == id);
            campaignId = row.CampaignId; ads = CampaignService.Ads(row);
        }
        FakeMarketingApi.AdResults[campaignId] = [new(ads[0].AdId, 10000, 2000, 60), new(ads[1].AdId, 9000, 2000, 10), new(ads[2].AdId, 500, 100, 0)];
        Clock.Advance(TimeSpan.FromHours(49));
        using (var scope = host.Services.CreateScope()) await scope.ServiceProvider.GetRequiredService<CampaignSync>().RunAsync(default);
        var now = await LatestAsync(admin, pid);
        Assert.Equal(70, now.GetProperty("clicks").GetInt64()); Assert.Equal(195m, now.GetProperty("spend").GetDecimal());
        Assert.Equal(new[] { false, true, false }, now.GetProperty("ads").EnumerateArray().Select(a => a.GetProperty("paused").GetBoolean()).ToArray());   // the third was not shown enough to judge
        Assert.Contains(ads[1].AdId, FakeMarketingApi.Stopped);

        // Meta may refuse ads after accepting them; the card has to say so
        FakeMarketingApi.Problems[campaignId] = ads.Select(a => new AdProblem(a.AdId, "The creative needs a different objective")).ToList();
        using (var scope = host.Services.CreateScope()) await scope.ServiceProvider.GetRequiredService<CampaignSync>().RunAsync(default);
        Assert.StartsWith("Meta rejected every ad", (await LatestAsync(admin, pid)).GetProperty("note").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/v1/publishing/products/{pid}/campaigns/{id}/stop", null)).StatusCode);
        Assert.Equal("Stopped", (await LatestAsync(admin, pid)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Advice_uses_only_real_outside_items_and_waits_while_a_campaign_runs()
    {
        var (pid, admin) = await ProductAsync();
        var start = DateOnly.FromDateTime(Clock.UtcNow.UtcDateTime).AddDays(9).ToString("yyyy-MM-dd");
        string Answer(string factor) => $$"""{"verdict":"Prepare","headline":"Start the day before the holiday","why":["Too little data yet"],"startDate":"{{start}}","days":7,"countries":["PK"],"angle":"family play","factors":[{"id":"{{factor}}","effect":"People have free time"}],"beforeYouStart":[]}""";
        FakeAiProvider.Script.Clear(); FakeAiProvider.Script.Enqueue(Answer("o999")); FakeAiProvider.Script.Enqueue(Answer("o1"));
        var res = await admin.PostAsync($"/api/v1/products/{pid}/campaign-advice", null);
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        var advice = (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/campaign-advice", Json)).GetProperty("advice");
        Assert.Equal("Prepare", advice.GetProperty("verdict").GetString());
        Assert.Equal("Test Holiday", advice.GetProperty("factors")[0].GetProperty("title").GetString());   // the title comes from the source, not from the AI

        FakeAiProvider.Script.Clear(); FakeAiProvider.Script.Enqueue(Good());
        (await WriteAsync(admin, pid)).EnsureSuccessStatusCode();
        var id = (await LatestAsync(admin, pid)).GetProperty("id").GetGuid();
        (await admin.PostAsync($"/api/v1/publishing/products/{pid}/campaigns/{id}/start", null)).EnsureSuccessStatusCode();
        (await admin.PostAsync($"/api/v1/products/{pid}/campaign-advice", null)).EnsureSuccessStatusCode();   // no AI call needed
        Assert.Equal("Wait", (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/campaign-advice", Json)).GetProperty("advice").GetProperty("verdict").GetString());
        (await admin.PostAsync($"/api/v1/publishing/products/{pid}/campaigns/{id}/stop", null)).EnsureSuccessStatusCode();
    }

    private static string GoogleAnswer(string headline) => $$"""{"strategy":"Three angles.","headlines":["{{headline}}","Ludo on one phone"],"descriptions":["Two players can play on a single phone using pass-and-play."],"factRefs":["f-friends"]}""";

    [Fact]
    public async Task A_Google_campaign_is_paused_by_the_tool_when_it_reaches_its_total()
    {
        var (pid, admin) = await ProductAsync();
        FakeGoogleAdsApi.Configured = true;
        try
        {
            FakeAiProvider.Script.Clear();
            FakeAiProvider.Script.Enqueue(GoogleAnswer("A headline that is far too long for Google"));
            FakeAiProvider.Script.Enqueue(GoogleAnswer("Play Ludo with friends"));
            var res = await admin.PostAsJsonAsync($"/api/v1/publishing/products/{pid}/campaigns", new { platform = "Google", adAccountId = "123-456-7890", dailyBudget = 300m, days = 7, countries = "pk" });
            Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
            var draft = await LatestAsync(admin, pid);
            var id = draft.GetProperty("id").GetGuid();
            Assert.Equal("Google", draft.GetProperty("platform").GetString());
            Assert.Equal("Play Ludo with friends", draft.GetProperty("ads")[0].GetProperty("headlines")[0].GetString());

            var start = await admin.PostAsync($"/api/v1/publishing/products/{pid}/campaigns/{id}/start", null);
            Assert.True(start.IsSuccessStatusCode, await start.Content.ReadAsStringAsync());
            var sent = FakeGoogleAdsApi.Campaigns.Single(c => c.Headlines.Contains("Play Ludo with friends"));
            Assert.Equal(30000, sent.DailyBudgetMinor); Assert.Equal("com.test.ludo", sent.PackageName); Assert.Equal("1234567890", sent.CustomerId);
            Assert.Equal(sent.StartDate.AddDays(6), sent.EndDate);

            string campaignId;
            using (var scope = host.Services.CreateScope()) campaignId = scope.ServiceProvider.GetRequiredService<PublishingDbContext>().AdCampaigns.Single(c => c.Id == id).CampaignId;
            FakeGoogleAdsApi.Results[campaignId] = new(210000, 5000, 100, 12);

            // a pause that Google does not confirm must not be recorded as done
            FakeGoogleAdsApi.FailStop = true;
            using (var scope = host.Services.CreateScope()) await scope.ServiceProvider.GetRequiredService<CampaignSync>().RunAsync(default);
            Assert.Equal("Active", (await LatestAsync(admin, pid)).GetProperty("status").GetString());

            FakeGoogleAdsApi.FailStop = false;
            using (var scope = host.Services.CreateScope()) await scope.ServiceProvider.GetRequiredService<CampaignSync>().RunAsync(default);
            var done = await LatestAsync(admin, pid);
            Assert.Equal("Completed", done.GetProperty("status").GetString()); Assert.Equal(12, done.GetProperty("conversions").GetInt64());
            Assert.Contains(campaignId, FakeGoogleAdsApi.Stopped);
        }
        finally { FakeGoogleAdsApi.Configured = false; FakeGoogleAdsApi.FailStop = false; }
    }

    [Fact]
    public async Task A_refusal_by_Meta_leaves_the_draft_with_the_reason()
    {
        var (pid, admin) = await ProductAsync();
        FakeAiProvider.Script.Clear(); FakeAiProvider.Script.Enqueue(Good());
        (await WriteAsync(admin, pid)).EnsureSuccessStatusCode();
        var id = (await LatestAsync(admin, pid)).GetProperty("id").GetGuid();
        FakeMarketingApi.FailCreate = "Creative of ad 1: the app is in development mode";
        try { Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/v1/publishing/products/{pid}/campaigns/{id}/start", null)).StatusCode); }
        finally { FakeMarketingApi.FailCreate = null; }
        var after = await LatestAsync(admin, pid);
        Assert.Equal("Draft", after.GetProperty("status").GetString()); Assert.Contains("development mode", after.GetProperty("note").GetString());
    }
}
