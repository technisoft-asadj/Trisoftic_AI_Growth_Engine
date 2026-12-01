using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TriSoftic.GrowthEngine.Modules.Publishing;

namespace TriSoftic.GrowthEngine.Tests.Integration;

/// <summary>Automatic paid boost: off until a person gives a budget; puts a capped budget behind the one post that clearly beat the page's typical reach, never twice, and records what it cost.</summary>
[Collection("host")]
public sealed class BoostTests(TestHost host)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private FakeClock Clock => host.Services.GetRequiredService<FakeClock>();

    private static void Reset() { FakeMarketingApi.Configured = true; FakeMarketingApi.FailCreate = null; FakeMarketingApi.Currency = "USD"; }

    private static object Body(bool enabled = true, string account = "act_1234567890", decimal budget = 3m, int days = 2, string countries = "US, pk") => new { enabled, adAccountId = account, dailyBudget = budget, days, countries };

    [Fact]
    public async Task Boosting_is_off_by_default_and_refuses_unsafe_or_unusable_settings()
    {
        Reset();
        var admin = await host.LoginAdminAsync(); var pid = Guid.NewGuid();
        var s = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/publishing/products/{pid}/boost", Json);
        Assert.False(s.GetProperty("enabled").GetBoolean()); Assert.Equal(0m, s.GetProperty("dailyBudget").GetDecimal());

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/v1/publishing/products/{pid}/boost", Body(budget: 0m))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/v1/publishing/products/{pid}/boost", Body(account: "not a number"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/v1/publishing/products/{pid}/boost", Body(days: 30))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/v1/publishing/products/{pid}/boost", Body(countries: "United States"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"/api/v1/publishing/products/{pid}/boost", Body(account: "99999999"))).StatusCode);   // Meta gives no access to it
        FakeMarketingApi.Currency = "JPY";
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"/api/v1/publishing/products/{pid}/boost", Body())).StatusCode);                          // a currency without cents is not supported
        Reset(); FakeMarketingApi.Configured = false;
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"/api/v1/publishing/products/{pid}/boost", Body())).StatusCode);                          // no Meta access on the server
        Reset();

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/api/v1/publishing/products/{pid}/boost", Body())).StatusCode);
        var saved = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/publishing/products/{pid}/boost", Json);
        Assert.True(saved.GetProperty("enabled").GetBoolean()); Assert.Equal("1234567890", saved.GetProperty("adAccountId").GetString());
        Assert.Equal(3m, saved.GetProperty("dailyBudget").GetDecimal()); Assert.Equal("US,PK", saved.GetProperty("countries").GetString()); Assert.Equal("USD", saved.GetProperty("currency").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/api/v1/publishing/products/{pid}/boost", Body(enabled: false))).StatusCode);
        Assert.False((await admin.GetFromJsonAsync<JsonElement>($"/api/v1/publishing/products/{pid}/boost", Json)).GetProperty("enabled").GetBoolean());
    }

    private async Task<(Guid Pid, Guid Account, List<Guid> Posts)> SeedAsync(IReadOnlyList<(double HoursOld, long? Reach)> posts)
    {
        var pid = Guid.NewGuid(); var accountId = Guid.NewGuid(); var ids = new List<Guid>();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PublishingDbContext>();
        db.Accounts.Add(new ChannelAccount { Id = accountId, ProductId = pid, Provider = "facebook-page", Channel = "Facebook", ExternalId = "1410649605473588", DisplayName = "Test page", Status = AccountStatus.Connected, ConnectedAt = Clock.UtcNow });
        foreach (var (hours, reach) in posts)
        {
            var post = new PublishedPost { ContentItemId = Guid.NewGuid(), Version = 1, ProductId = pid, AccountId = accountId, ProviderPostId = "1410649605473588_" + Guid.NewGuid().ToString("N")[..12], Source = PostSource.Provider, PublishedAt = Clock.UtcNow.AddHours(-hours) };
            db.Posts.Add(post); ids.Add(post.Id);
            if (reach is not null) db.Snapshots.Add(new PostMetricSnapshot { PublishedPostId = post.Id, ProductId = pid, TakenAt = Clock.UtcNow, Reach = reach });
        }
        await db.SaveChangesAsync();
        return (pid, accountId, ids);
    }

    private async Task RunAsync() { using var scope = host.Services.CreateScope(); await scope.ServiceProvider.GetRequiredService<BoostService>().RunAsync(default); }

    private async Task EnableAsync(HttpClient admin, Guid pid, decimal budget = 3m, int days = 2)
        => (await admin.PutAsJsonAsync($"/api/v1/publishing/products/{pid}/boost", Body(budget: budget, days: days))).EnsureSuccessStatusCode();

    [Fact]
    public async Task The_post_that_clearly_beat_the_page_is_boosted_once_with_a_hard_spend_cap_and_the_cost_is_recorded()
    {
        Reset();
        var admin = await host.LoginAdminAsync();
        // five ordinary posts reaching about 10 people and one, five hours old, reaching 40
        var (pid, _, posts) = await SeedAsync([(100, 9), (80, 11), (60, 10), (40, 8), (20, 12), (5, 40)]);
        string story;
        using (var scope0 = host.Services.CreateScope()) story = scope0.ServiceProvider.GetRequiredService<PublishingDbContext>().Posts.Single(p => p.Id == posts[5]).ProviderPostId;
        await EnableAsync(admin, pid, budget: 3m, days: 2);
        FakeMarketingApi.Created.Clear();

        await RunAsync();
        var made = FakeMarketingApi.Created.Single(c => c.ObjectStoryId == story);
        Assert.Equal(600, made.SpendCapMinor);                                   // 3 a day for 2 days, and Meta enforces the same ceiling on the campaign
        Assert.Equal("1410649605473588", made.PageId);
        Assert.Equal(new[] { "US", "PK" }, made.Countries);
        var state = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/publishing/products/{pid}/boost", Json);
        var boost = state.GetProperty("boosts").EnumerateArray().Single();
        Assert.Equal("Active", boost.GetProperty("status").GetString()); Assert.Equal(40, boost.GetProperty("reachBefore").GetInt64());

        await RunAsync();
        Assert.Single(FakeMarketingApi.Created, c => c.ObjectStoryId == story);   // one boost at a time per product: no second call

        // Meta reports spending; when the whole budget is spent the boost is stopped
        var campaign = state.GetProperty("boosts")[0].GetProperty("id").GetGuid();
        string camp;
        using (var scope = host.Services.CreateScope()) camp = scope.ServiceProvider.GetRequiredService<PublishingDbContext>().Boosts.Single(b => b.Id == campaign).CampaignId;
        FakeMarketingApi.Insights[camp] = new AdInsights(250, 900, 1500);
        await RunAsync();
        var mid = (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/publishing/products/{pid}/boost", Json)).GetProperty("boosts")[0];
        Assert.Equal("Active", mid.GetProperty("status").GetString()); Assert.Equal(2.5m, mid.GetProperty("spend").GetDecimal()); Assert.Equal(900, mid.GetProperty("reach").GetInt64());
        FakeMarketingApi.Insights[camp] = new AdInsights(600, 2000, 3500);
        await RunAsync();
        var end = (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/publishing/products/{pid}/boost", Json)).GetProperty("boosts")[0];
        Assert.Equal("Stopped", end.GetProperty("status").GetString()); Assert.Contains(camp, FakeMarketingApi.Stopped);

        // the same post is never boosted again, and nothing else qualifies
        await RunAsync();
        Assert.Single(FakeMarketingApi.Created, c => c.ObjectStoryId == story);
    }

    [Fact]
    public async Task No_post_stands_out_means_no_money_is_spent_and_a_refusal_from_Meta_is_recorded_and_stops_nothing_else()
    {
        Reset();
        var admin = await host.LoginAdminAsync();
        var (pid, _, _) = await SeedAsync([(100, 9), (80, 11), (60, 10), (40, 10), (20, 12), (5, 11)]);   // nothing is 1.25 times the typical post
        await EnableAsync(admin, pid);
        FakeMarketingApi.Created.Clear();
        await RunAsync();
        Assert.Empty((await admin.GetFromJsonAsync<JsonElement>($"/api/v1/publishing/products/{pid}/boost", Json)).GetProperty("boosts").EnumerateArray());

        var (pid2, _, _) = await SeedAsync([(100, 9), (80, 11), (60, 10), (40, 8), (20, 12), (5, 40)]);
        await EnableAsync(admin, pid2);
        FakeMarketingApi.FailCreate = "Meta: the ad account has no payment method";
        try
        {
            await RunAsync();
            var s = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/publishing/products/{pid2}/boost", Json);
            Assert.Contains("payment method", s.GetProperty("lastError").GetString());
            Assert.Equal("Stopped", s.GetProperty("boosts")[0].GetProperty("status").GetString());
        }
        finally { FakeMarketingApi.FailCreate = null; }
    }

    [Fact]
    public async Task A_running_boost_can_be_stopped_by_a_person()
    {
        Reset();
        var admin = await host.LoginAdminAsync();
        var (pid, _, _) = await SeedAsync([(100, 9), (80, 11), (60, 10), (40, 8), (20, 12), (5, 40)]);
        await EnableAsync(admin, pid);
        await RunAsync();
        var boost = (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/publishing/products/{pid}/boost", Json)).GetProperty("boosts")[0];
        var id = boost.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/v1/publishing/products/{pid}/boost/{id}/stop", null)).StatusCode);
        Assert.Equal("Stopped", (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/publishing/products/{pid}/boost", Json)).GetProperty("boosts")[0].GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/v1/publishing/products/{pid}/boost/{id}/stop", null)).StatusCode);
    }
}
