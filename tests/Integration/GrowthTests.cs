using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace TriSoftic.GrowthEngine.Tests.Integration;

/// <summary>The growth playbook (hashtags, keywords, communities) and the daily task list a person works through.</summary>
[Collection("host")]
public sealed class GrowthTests(TestHost host)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static string Uniq() => Guid.NewGuid().ToString("N")[..8];

    private async Task<HttpClient> UserAsync(HttpClient admin, string role)
    {
        var email = $"op-{Uniq()}@test.local";
        (await admin.PostAsJsonAsync("/api/v1/users", new { email, displayName = role, password = "Some-Strong-Pass-123", roles = new[] { role }, allProducts = true })).EnsureSuccessStatusCode();
        return await host.LoginAsync(email, "Some-Strong-Pass-123");
    }

    private async Task<Guid> ProductAsync(HttpClient admin, HttpClient approver, bool approved = true)
    {
        var cats = await admin.GetFromJsonAsync<JsonElement>("/api/v1/product-categories", Json);
        var catId = cats.EnumerateArray().First(c => c.GetProperty("name").GetString() == "Software development company").GetProperty("id").GetGuid();
        var pid = (await (await admin.PostAsJsonAsync("/api/v1/products", new { name = "Growth " + Uniq(), categoryId = catId })).Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("id").GetGuid();
        if (!approved) return pid;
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

    private const string Answer = """
        {"hashtags":{"core":["#Software","#Tech","#Startups"],"niche":["#WebDevelopment","#CloudComputing","#DevOps","#Flutter"],"local":["#Lahore","#PakistanTech"]},
         "keywords":["software company in lahore","hire flutter developers"],
         "communities":[{"kind":"facebook-group","name":"","searchTerm":"software developers pakistan","why":"Founders ask for developers there.","howToEngage":"Answer questions for a week first.","sampleComment":"For a first version, agree the screens before any code is written; it saves weeks of rework."},
                        {"kind":"reddit","name":"r/startups","searchTerm":"startup mvp help","why":"MVP questions.","howToEngage":"Give concrete advice.","sampleComment":"Start with the one workflow customers pay for and leave the rest for version two."}]}
        """;

    [Fact]
    public async Task A_playbook_is_made_on_request_cleaned_editable_and_a_bad_answer_is_reported_not_saved()
    {
        var admin = await host.LoginAdminAsync(); var approver = await UserAsync(admin, "Approver");
        var pid = await ProductAsync(admin, approver);
        var empty = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/growth", Json);
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("generatedAt").ValueKind);
        Assert.Equal(0, empty.GetProperty("tasks").GetArrayLength());

        FakeAiProvider.Script.Clear(); FakeAiProvider.Script.Enqueue("nonsense"); FakeAiProvider.Script.Enqueue("still nonsense"); FakeAiProvider.OutputTokens = 500;
        Assert.Equal(HttpStatusCode.BadGateway, (await admin.PostAsync($"/api/v1/products/{pid}/growth/generate", null)).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/growth", Json)).GetProperty("generatedAt").ValueKind);

        FakeAiProvider.Script.Clear(); FakeAiProvider.Script.Enqueue(Answer);
        (await admin.PostAsync($"/api/v1/products/{pid}/growth/generate", null)).EnsureSuccessStatusCode();
        var g = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/growth", Json);
        Assert.Equal(3, g.GetProperty("hashtags").GetProperty("core").GetArrayLength());
        Assert.Equal(2, g.GetProperty("communities").GetArrayLength());
        Assert.Equal(2, g.GetProperty("keywords").GetArrayLength());
        var tasks = g.GetProperty("tasks").EnumerateArray().ToList();
        Assert.Equal(2, tasks.Count);                                              // no Facebook posts yet, so no invite task: just the communities
        Assert.All(tasks, t => Assert.Equal("community", t.GetProperty("kind").GetString()));
        Assert.All(tasks, t => Assert.Contains("look first", t.GetProperty("detail").GetString()));   // the AI cannot confirm a community exists

        FakeAiProvider.Script.Clear(); FakeAiProvider.Script.Enqueue(Answer);
        (await admin.PostAsync($"/api/v1/products/{pid}/growth/generate", null)).EnsureSuccessStatusCode();   // asking again refreshes the ideas but does not double today's list
        Assert.Equal(2, (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/growth", Json)).GetProperty("tasks").GetArrayLength());

        var id = tasks[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"/api/v1/products/{pid}/growth/tasks/{id}/done", new { done = true })).StatusCode);
        var done = (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/growth", Json)).GetProperty("tasks").EnumerateArray().Single(t => t.GetProperty("id").GetGuid() == id);
        Assert.True(done.GetProperty("done").GetBoolean());

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/v1/products/{pid}/growth/hashtags", new { core = new[] { "#follow4follow" } })).StatusCode);
        (await admin.PutAsJsonAsync($"/api/v1/products/{pid}/growth/hashtags", new { core = new[] { "My Own Tag" }, niche = new[] { "#Niche1" } })).EnsureSuccessStatusCode();
        var edited = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/growth", Json);
        Assert.Equal("#MyOwnTag", edited.GetProperty("hashtags").GetProperty("core")[0].GetString());
        Assert.True(edited.GetProperty("edited").GetBoolean());

        FakeAiProvider.Script.Clear(); FakeAiProvider.Script.Enqueue(Answer);
        (await admin.PostAsync($"/api/v1/products/{pid}/growth/generate", null)).EnsureSuccessStatusCode();   // a refresh never overwrites hashtags a person edited
        Assert.Equal("#MyOwnTag", (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/growth", Json)).GetProperty("hashtags").GetProperty("core")[0].GetString());
    }

    [Fact]
    public async Task Generating_needs_an_approved_profile()
    {
        var admin = await host.LoginAdminAsync(); var approver = await UserAsync(admin, "Approver");
        var noProfile = await ProductAsync(admin, approver, approved: false);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/v1/products/{noProfile}/growth/generate", null)).StatusCode);
    }

    [Fact]
    public async Task Results_say_there_is_not_enough_data_yet_instead_of_steering_on_nothing()
    {
        var admin = await host.LoginAdminAsync(); var approver = await UserAsync(admin, "Approver");
        var pid = await ProductAsync(admin, approver);
        var r = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/products/{pid}/growth/results", Json);
        Assert.False(r.GetProperty("steering").GetBoolean());
        Assert.Equal(0, r.GetProperty("measured").GetInt32());
        Assert.Equal(0, r.GetProperty("best").GetArrayLength());
    }
}
