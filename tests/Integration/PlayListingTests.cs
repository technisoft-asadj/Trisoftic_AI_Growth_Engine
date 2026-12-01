using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TriSoftic.GrowthEngine.BuildingBlocks.Abstractions;

namespace TriSoftic.GrowthEngine.Tests.Integration;

/// <summary>The Google Play listing: the AI writes it from verified facts, the checks refuse anything Google Play's rules or an honest listing forbid, it goes live through the API and can be put back.</summary>
[Collection("host")]
public sealed class PlayListingTests(TestHost host)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static string Uniq() => Guid.NewGuid().ToString("N")[..8];

    private async Task<HttpClient> UserAsync(HttpClient admin, string role)
    {
        var email = $"pl-{Uniq()}@test.local";
        (await admin.PostAsJsonAsync("/api/v1/users", new { email, displayName = role, password = "Some-Strong-Pass-123", roles = new[] { role }, allProducts = true })).EnsureSuccessStatusCode();
        return await host.LoginAsync(email, "Some-Strong-Pass-123");
    }

    private async Task<(Guid Pid, string Name, string Package)> ProductAsync(HttpClient admin, HttpClient approver)
    {
        var cats = await admin.GetFromJsonAsync<JsonElement>("/api/v1/product-categories", Json);
        var catId = cats.EnumerateArray().First(c => c.GetProperty("name").GetString() == "Software development company").GetProperty("id").GetGuid();
        var name = "Chess" + Uniq();
        var package = "com.test.chess" + Uniq();
        var pid = (await (await admin.PostAsJsonAsync("/api/v1/products", new { name, categoryId = catId, identifiers = new Dictionary<string, string> { ["googlePlayId"] = package } })).Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("id").GetGuid();
        await admin.PostAsync($"/api/v1/products/{pid}/profile/versions", null);
        await admin.PutAsJsonAsync($"/api/v1/products/{pid}/profile/versions/1", new
        {
            content = new
            {
                summary = "A 3D chess game for Android",
                facts = new object[]
                {
                    new { id = "f-3d", category = "Feature", text = "The game is played on a 3D board with smooth piece animations.", evidence = "Store", verified = true },
                    new { id = "f-lessons", category = "Feature", text = "The game includes 24 short interactive lessons.", evidence = "Store", verified = true },
                    new { id = "f-friends", category = "Feature", text = "Two players can play on a single phone using pass-and-play mode.", evidence = "Store", verified = true },
                    new { id = "f-ads", category = "Pricing", text = "The game is free to play with ads.", evidence = "Store", verified = true },
                },
                claims = Array.Empty<object>(), markets = new[] { new { country = "US", languages = new[] { "en" } } },
            },
        });
        (await admin.PostAsync($"/api/v1/products/{pid}/profile/versions/1/submit", null)).EnsureSuccessStatusCode();
        var ap = (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/approvals?status=Pending&subjectId={pid}", Json)).EnumerateArray().Single().GetProperty("id").GetGuid();
        (await approver.PostAsJsonAsync($"/api/v1/approvals/{ap}/decision", new { decision = "Approved" })).EnsureSuccessStatusCode();
        return (pid, name, package);
    }

    private static string Full => "Play chess in full 3D with smooth piece animations. Learn the game with 24 short interactive lessons that explain how each piece moves, then try what you learned straight away.\n\n" +
        "Share one phone with a friend in pass-and-play mode, or practise on your own whenever you like.\n\n- A 3D board with smooth piece animations\n- 24 short interactive lessons\n- Pass-and-play on a single phone\n\nThe game is free to play with ads.";

    private static string Answer(string name, string? title = null, string? full = null) => JsonSerializer.Serialize(new
    {
        title = title ?? name + ": 3D Chess Game",
        shortDescription = "Learn chess with short lessons and play on a 3D board.",
        fullDescription = full ?? Full,
        claims = new[] { new { text = "3D board", factRef = "f-3d" }, new { text = "24 lessons", factRef = "f-lessons" }, new { text = "pass-and-play", factRef = "f-friends" } },
    });

    private static void Script(params string[] r) { FakeAiProvider.Script.Clear(); foreach (var x in r) FakeAiProvider.Script.Enqueue(x); FakeAiProvider.OutputTokens = 500; FakeAiProvider.Prompts.Clear(); }

    [Fact]
    public async Task The_listing_is_written_from_the_facts_goes_live_through_the_API_and_can_be_put_back()
    {
        FakePlayConsole.Configured = true; FakePlayConsole.RefuseUpdate = null;
        var admin = await host.LoginAdminAsync(); var approver = await UserAsync(admin, "Approver");
        var (pid, name, pkg) = await ProductAsync(admin, approver);
        var oldText = new PlayListingText(name, "The old short text", "The old full text.");
        FakePlayConsole.Live[pkg] = oldText;

        var s0 = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/play-listing", Json);
        Assert.True(s0.GetProperty("configured").GetBoolean());
        Assert.Equal(pkg, s0.GetProperty("package").GetString());
        Assert.Equal(JsonValueKind.Null, s0.GetProperty("status").ValueKind);

        Script(Answer(name));
        (await admin.PostAsync($"/api/v1/products/{pid}/play-listing/generate", null)).EnsureSuccessStatusCode();
        var draft = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/play-listing", Json);
        Assert.Equal("Draft", draft.GetProperty("status").GetString());
        Assert.Equal(name + ": 3D Chess Game", draft.GetProperty("title").GetString());
        Assert.Equal(oldText, FakePlayConsole.Live[pkg]);   // nothing is live until it is applied

        (await admin.PostAsync($"/api/v1/products/{pid}/play-listing/apply", null)).EnsureSuccessStatusCode();
        Assert.Equal(name + ": 3D Chess Game", FakePlayConsole.Live[pkg].Title);
        var live = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/play-listing", Json);
        Assert.Equal("Applied", live.GetProperty("status").GetString());
        Assert.True(live.GetProperty("canRevert").GetBoolean());

        (await admin.PostAsync($"/api/v1/products/{pid}/play-listing/revert", null)).EnsureSuccessStatusCode();
        Assert.Equal(oldText, FakePlayConsole.Live[pkg]);
        var back = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/play-listing", Json);
        Assert.Equal("Reverted", back.GetProperty("status").GetString());
        Assert.False(back.GetProperty("autoApply").GetBoolean());   // a person put the old text back, so the autopilot leaves it alone
    }

    [Fact]
    public async Task A_listing_that_breaks_the_rules_is_refused_and_never_stored()
    {
        FakePlayConsole.Configured = true; FakePlayConsole.RefuseUpdate = null;
        var admin = await host.LoginAdminAsync(); var approver = await UserAsync(admin, "Approver");
        var (pid, name, pkg) = await ProductAsync(admin, approver);
        FakePlayConsole.Live[pkg] = new PlayListingText(name, "x", "y");

        // the rules: title length, banned words, claims that point at no fact
        Script(Answer(name, title: name + ": The Best Chess Game Ever Made"), Answer(name, full: Full + " It is the best chess app."));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await admin.PostAsync($"/api/v1/products/{pid}/play-listing/generate", null)).StatusCode);
        Assert.Equal("", (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/play-listing", Json)).GetProperty("title").GetString());   // a refused answer is never stored

        var badClaims = JsonSerializer.Serialize(new { title = name + ": 3D Chess", shortDescription = "Learn chess.", fullDescription = Full, claims = new[] { new { text = "a", factRef = "f-nothing" }, new { text = "b", factRef = "f-3d" }, new { text = "c", factRef = "f-ads" } } });
        Script(badClaims, badClaims);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await admin.PostAsync($"/api/v1/products/{pid}/play-listing/generate", null)).StatusCode);

        // the first answer is refused, the second (with the reasons fed back) is accepted
        Script(Answer(name, title: "Totally Different Name"), Answer(name));
        (await admin.PostAsync($"/api/v1/products/{pid}/play-listing/generate", null)).EnsureSuccessStatusCode();
        Assert.Equal("Draft", (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/play-listing", Json)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task The_autopilot_writes_and_applies_the_listing_once_then_leaves_it_alone_and_a_person_can_switch_it_off()
    {
        FakePlayConsole.Configured = true; FakePlayConsole.RefuseUpdate = null;
        var admin = await host.LoginAdminAsync(); var approver = await UserAsync(admin, "Approver");
        var (pid, name, pkg) = await ProductAsync(admin, approver);
        FakePlayConsole.Live[pkg] = new PlayListingText(name, "old", "old");
        async Task<List<string>> PassAsync()
        {
            using var scope = host.Services.CreateScope();
            var k = await scope.ServiceProvider.GetRequiredService<IProductKnowledge>().GetApprovedAsync(pid);
            var notes = new List<string>();
            await scope.ServiceProvider.GetRequiredService<TriSoftic.GrowthEngine.Modules.Planning.PlayListingService>().RunAsync(new TriSoftic.GrowthEngine.Modules.Planning.AutopilotSettings { ProductId = pid }, k!, notes, default);
            return notes;
        }
        Script(Answer(name));
        var first = await PassAsync();
        Assert.Contains(first, n => n.Contains("Wrote a new Google Play listing")); Assert.Contains(first, n => n.Contains("live on Google Play"));
        Assert.Equal(name + ": 3D Chess Game", FakePlayConsole.Live[pkg].Title);
        Script();
        Assert.Empty(await PassAsync());                                  // the same profile version: nothing to do, no model call
        Assert.Empty(FakeAiProvider.Prompts);

        // a person switches it off before a second product is touched
        var (pid2, name2, pkg2) = await ProductAsync(admin, approver);
        FakePlayConsole.Live[pkg2] = new PlayListingText(name2, "old", "old");
        (await admin.PutAsJsonAsync($"/api/v1/products/{pid2}/play-listing/settings", new { autoApply = false })).EnsureSuccessStatusCode();
        using var scope2 = host.Services.CreateScope();
        var k2 = await scope2.ServiceProvider.GetRequiredService<IProductKnowledge>().GetApprovedAsync(pid2);
        var notes2 = new List<string>();
        await scope2.ServiceProvider.GetRequiredService<TriSoftic.GrowthEngine.Modules.Planning.PlayListingService>().RunAsync(new TriSoftic.GrowthEngine.Modules.Planning.AutopilotSettings { ProductId = pid2 }, k2!, notes2, default);
        Assert.Empty(notes2); Assert.Equal("old", FakePlayConsole.Live[pkg2].ShortDescription);
    }

    [Fact]
    public async Task Google_refusing_the_update_leaves_the_live_listing_alone_and_says_why()
    {
        FakePlayConsole.Configured = true;
        var admin = await host.LoginAdminAsync(); var approver = await UserAsync(admin, "Approver");
        var (pid, name, pkg) = await ProductAsync(admin, approver);
        var old = new PlayListingText(name, "old short", "old full");
        FakePlayConsole.Live[pkg] = old;
        Script(Answer(name));
        (await admin.PostAsync($"/api/v1/products/{pid}/play-listing/generate", null)).EnsureSuccessStatusCode();
        FakePlayConsole.RefuseUpdate = "Google Play: the app is in review";
        try
        {
            var r = await admin.PostAsync($"/api/v1/products/{pid}/play-listing/apply", null);
            Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
            Assert.Contains("in review", await r.Content.ReadAsStringAsync());
            Assert.Equal(old, FakePlayConsole.Live[pkg]);
            var row = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/play-listing", Json);
            Assert.Equal("Failed", row.GetProperty("status").GetString());
            Assert.Contains("in review", row.GetProperty("note").GetString());
        }
        finally { FakePlayConsole.RefuseUpdate = null; }
    }

    [Fact]
    public async Task Without_a_Google_Play_account_the_listing_is_still_written_but_cannot_go_live()
    {
        FakePlayConsole.Configured = false;
        try
        {
            var admin = await host.LoginAdminAsync(); var approver = await UserAsync(admin, "Approver");
            var (pid, name, _) = await ProductAsync(admin, approver);
            Script(Answer(name));
            (await admin.PostAsync($"/api/v1/products/{pid}/play-listing/generate", null)).EnsureSuccessStatusCode();
            Assert.False((await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/play-listing", Json)).GetProperty("configured").GetBoolean());
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/v1/products/{pid}/play-listing/apply", null)).StatusCode);
        }
        finally { FakePlayConsole.Configured = true; }
    }
}
