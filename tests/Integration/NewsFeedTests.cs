using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace TriSoftic.GrowthEngine.Tests.Integration;

/// <summary>Followed news feeds: a person picks the sources, real articles are saved, and only fresh saved articles reach the AI, as dated facts that name their publisher.</summary>
[Collection("host")]
public sealed class NewsFeedTests(TestHost host)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static string Uniq() => Guid.NewGuid().ToString("N")[..8];
    private static string Letters() => new(Uniq().Select(c => (char)('a' + Convert.ToInt32(c.ToString(), 16))).ToArray());
    private FakeClock Clock => host.Services.GetRequiredService<FakeClock>();

    private async Task<HttpClient> UserAsync(HttpClient admin, string role)
    {
        var email = $"op-{Uniq()}@test.local";
        (await admin.PostAsJsonAsync("/api/v1/users", new { email, displayName = role, password = "Some-Strong-Pass-123", roles = new[] { role }, allProducts = true })).EnsureSuccessStatusCode();
        return await host.LoginAsync(email, "Some-Strong-Pass-123");
    }

    private async Task<Guid> ProductAsync(HttpClient admin, HttpClient approver)
    {
        var cats = await admin.GetFromJsonAsync<JsonElement>("/api/v1/product-categories", Json);
        var catId = cats.EnumerateArray().First(c => c.GetProperty("name").GetString() == "Software development company").GetProperty("id").GetGuid();
        var pid = (await (await admin.PostAsJsonAsync("/api/v1/products", new { name = "News " + Uniq(), categoryId = catId })).Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("id").GetGuid();
        await admin.PostAsync($"/api/v1/products/{pid}/profile/versions", null);
        await admin.PutAsJsonAsync($"/api/v1/products/{pid}/profile/versions/1", new
        {
            content = new
            {
                summary = "A software company",
                facts = new object[] { new { id = "f-web", category = "Feature", text = "Builds web applications", evidence = "Site", verified = true } },
                claims = Array.Empty<object>(), markets = new[] { new { country = "PK", languages = new[] { "en" } } },
            },
        });
        (await admin.PostAsync($"/api/v1/products/{pid}/profile/versions/1/submit", null)).EnsureSuccessStatusCode();
        var ap = (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/approvals?status=Pending&subjectId={pid}", Json)).EnumerateArray().Single().GetProperty("id").GetGuid();
        (await approver.PostAsJsonAsync($"/api/v1/approvals/{ap}/decision", new { decision = "Approved" })).EnsureSuccessStatusCode();
        return pid;
    }

    private string Feed(params (string Title, string Url, DateTimeOffset At)[] items)
        => "<rss version=\"2.0\"><channel><title>t</title>" + string.Concat(items.Select(i =>
            $"<item><title>{i.Title}</title><link>{i.Url}</link><description>A short description of {i.Title} that is long enough to be kept.</description><pubDate>{i.At.ToString("ddd, dd MMM yyyy HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture)}</pubDate></item>")) + "</channel></rss>";

    [Fact]
    public async Task Sources_are_chosen_by_a_person_refreshed_without_duplicates_and_a_broken_feed_does_not_stop_the_others()
    {
        var admin = await host.LoginAdminAsync(); var approver = await UserAsync(admin, "Approver");
        var pid = await ProductAsync(admin, approver);
        var good = $"https://feed.test/{Uniq()}.xml"; var broken = $"https://broken.test/{Uniq()}.xml";
        var now = Clock.UtcNow;
        // real feeds carry local offsets such as -05:00; PostgreSQL only accepts UTC
        FakeFeedFetcher.Feeds[good] = Feed(("First story", "https://good.test/1", now.AddHours(-3).ToOffset(TimeSpan.FromHours(-5))), ("Second story", "https://good.test/2", now.AddHours(-2).ToOffset(TimeSpan.FromHours(2))));
        FakeFeedFetcher.Failing[broken] = true;

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/v1/products/{pid}/news/sources", new { name = "", url = good })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/v1/products/{pid}/news/sources", new { name = "Bad", url = "ftp://x.test/feed" })).StatusCode);
        (await admin.PostAsJsonAsync($"/api/v1/products/{pid}/news/sources", new { name = "Good Feed", url = good })).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync($"/api/v1/products/{pid}/news/sources", new { name = "Broken Feed", url = broken })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/v1/products/{pid}/news/sources", new { name = "Again", url = good })).StatusCode);

        var first = await (await admin.PostAsync($"/api/v1/products/{pid}/news/refresh", null)).Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal(2, first.GetProperty("added").GetInt32());
        var second = await (await admin.PostAsync($"/api/v1/products/{pid}/news/refresh", null)).Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal(0, second.GetProperty("added").GetInt32());                                   // the same articles are not saved twice

        var view = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/news", Json);
        Assert.Equal(2, view.GetProperty("items").GetArrayLength());
        var bad = view.GetProperty("sources").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "Broken Feed");
        Assert.Contains("could not be reached", bad.GetProperty("lastError").GetString());
        Assert.Equal(JsonValueKind.Null, view.GetProperty("sources").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "Good Feed").GetProperty("lastError").ValueKind);

        var id = view.GetProperty("sources").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "Good Feed").GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/v1/products/{pid}/news/sources/{id}")).StatusCode);
        Assert.Equal(0, (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/news", Json)).GetProperty("items").GetArrayLength());   // its articles go with it
    }

    [Fact]
    public async Task The_planner_is_given_fresh_saved_articles_as_news_facts_and_never_old_ones()
    {
        var admin = await host.LoginAdminAsync(); var approver = await UserAsync(admin, "Approver");
        var pid = await ProductAsync(admin, approver);
        var url = $"https://feed.test/{Uniq()}.xml"; var now = Clock.UtcNow;
        FakeFeedFetcher.Feeds[url] = Feed(("Fresh chip announced", "https://fresh.test/chip", now.AddHours(-5)), ("Ancient browser released", "https://old.test/browser", now.AddDays(-20)));
        (await admin.PostAsJsonAsync($"/api/v1/products/{pid}/news/sources", new { name = "Daily Tech", url })).EnsureSuccessStatusCode();
        (await admin.PostAsync($"/api/v1/products/{pid}/news/refresh", null)).EnsureSuccessStatusCode();

        FakeAiProvider.Script.Clear();
        FakeAiProvider.Script.Enqueue(JsonSerializer.Serialize(new { rationale = "One post.", measures = new[] { new { name = "Reactions", why = "interest" } }, slots = new[] { new { angle = "Angle " + Letters(), brief = "Cover a verified fact.", hookType = "Question" } } }));
        FakeAiProvider.OutputTokens = 500; FakeAiProvider.Prompts.Clear();
        var created = await admin.PostAsJsonAsync($"/api/v1/products/{pid}/plans", new { name = "News run", goal = "Share useful tech news", startDate = DateOnly.FromDateTime(now.UtcDateTime).AddDays(1), days = 3, everyDays = 3, timeUtc = "13:00", channel = "Facebook" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var prompt = string.Join("\n", FakeAiProvider.Prompts);
        Assert.Contains("[NEWS from Daily Tech, published", prompt);
        Assert.Contains("Fresh chip announced", prompt);
        Assert.Contains("https://fresh.test/chip", prompt);
        Assert.DoesNotContain("Ancient browser released", prompt);                                 // older than ten days
        Assert.Contains("Builds web applications", prompt);                                         // the approved profile is still there
    }

    [Fact]
    public async Task A_product_without_followed_feeds_sees_no_change_and_the_suggested_list_can_be_added_in_one_step()
    {
        var admin = await host.LoginAdminAsync(); var approver = await UserAsync(admin, "Approver");
        var pid = await ProductAsync(admin, approver);
        var empty = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/news", Json);
        Assert.Equal(0, empty.GetProperty("sources").GetArrayLength());
        Assert.True(empty.GetProperty("suggested").GetArrayLength() >= 5);

        var added = await (await admin.PostAsync($"/api/v1/products/{pid}/news/sources/suggested", null)).Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.True(added.GetProperty("added").GetInt32() >= 5);
        var again = await (await admin.PostAsync($"/api/v1/products/{pid}/news/sources/suggested", null)).Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal(0, again.GetProperty("added").GetInt32());
    }
}
