using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TriSoftic.GrowthEngine.BuildingBlocks.Abstractions;
using TriSoftic.GrowthEngine.BuildingBlocks.Persistence;
using TriSoftic.GrowthEngine.BuildingBlocks.Security;

namespace TriSoftic.GrowthEngine.Modules.Publishing;

/// <summary>A product's paid-boost settings. Spending is off until a person turns it on and gives a budget.</summary>
public sealed class BoostSettings : IOrganizationScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid ProductId { get; set; }
    public bool Enabled { get; set; }
    /// <summary>The Meta ad account, digits only (without "act_").</summary>
    public string AdAccountId { get; set; } = "";
    /// <summary>The most one boost may spend in a day, in the smallest unit of the ad account's currency (cents).</summary>
    public int DailyBudgetMinor { get; set; }
    public int Days { get; set; } = 2;
    /// <summary>Two-letter country codes the ad is shown in, comma separated.</summary>
    public string Countries { get; set; } = "US";
    public string Currency { get; set; } = "";
    public string? LastError { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One paid boost of one published Facebook post. SpendCapMinor is set at Meta as the ad set's lifetime budget, so Meta itself stops the spend.</summary>
public sealed class Boost : IOrganizationScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid ProductId { get; set; }
    public Guid ContentItemId { get; set; }
    public Guid PublishedPostId { get; set; }
    public string ProviderPostId { get; set; } = "";
    public string AdAccountId { get; set; } = "";
    public string CampaignId { get; set; } = "";
    public string AdSetId { get; set; } = "";
    public string AdId { get; set; } = "";
    public int DailyBudgetMinor { get; set; }
    public int Days { get; set; }
    public long SpendCapMinor { get; set; }
    public string Currency { get; set; } = "";
    /// <summary>The post's reach when the boost started, so the boost's effect can be told apart from what it reached on its own.</summary>
    public long? ReachBefore { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset EndsAt { get; set; }
    /// <summary>Active, Completed or Stopped.</summary>
    public string Status { get; set; } = "Active";
    public long? SpendMinor { get; set; }
    public long? Reach { get; set; }
    public long? Impressions { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastSyncedAt { get; set; }
}

public sealed record AdAccountInfo(string Currency, bool Active, string Name, int MinDailyBudgetMinor = 0);
public sealed record BoostRequest(string AdAccountId, string PageId, string ObjectStoryId, string Name, int DailyBudgetMinor, long SpendCapMinor, DateTimeOffset StartsAt, DateTimeOffset EndsAt, IReadOnlyList<string> Countries);
public sealed record BoostIds(string CampaignId, string AdSetId, string AdId);
public sealed record AdInsights(long SpendMinor, long? Reach, long? Impressions);

/// <summary>Meta's Marketing API. Replaceable in tests.</summary>
public interface IMarketingApi
{
    bool IsConfigured { get; }
    Task<(AdAccountInfo? Info, string? Error)> GetAccountAsync(string adAccountId, CancellationToken ct);
    Task<(BoostIds? Ids, string? Error)> CreateBoostAsync(BoostRequest request, CancellationToken ct);
    Task<(AdInsights? Insights, string? Error)> GetInsightsAsync(string campaignId, CancellationToken ct);
    /// <summary>Pauses the campaign. Null when done, otherwise the reason.</summary>
    Task<string?> StopAsync(string campaignId, CancellationToken ct);
    /// <summary>The app with this Google Play package that the ad account may advertise; both values null when there is none.</summary>
    Task<(MetaApp? App, string? Error)> FindAppAsync(string adAccountId, string packageName, CancellationToken ct);
    /// <summary>Ads Meta refuses to show. It accepts an ad when it is created and may reject it afterwards.</summary>
    Task<(IReadOnlyList<AdProblem>? Problems, string? Error)> GetAdProblemsAsync(string campaignId, CancellationToken ct);
    /// <summary>Creates an app-promotion campaign with several ads. All or nothing: on any refusal the campaign is left paused.</summary>
    Task<(CampaignIds? Ids, string? Error)> CreateCampaignAsync(CampaignRequest request, CancellationToken ct);
    Task<(IReadOnlyList<AdResult>? Results, string? Error)> GetAdResultsAsync(string campaignId, CancellationToken ct);
}

public sealed record BoostCandidate(Guid PublishedPostId, Guid ContentItemId, string ProviderPostId, DateTimeOffset PublishedAt, long? Reach);

public static class BoostLogic
{
    public static readonly string[] ZeroDecimalCurrencies = ["JPY", "KRW", "VND", "CLP", "ISK", "UGX", "XAF", "XOF", "PYG", "RWF", "KMF", "GNF", "BIF", "DJF", "VUV", "XPF"];
    public const int MinMeasured = 4;
    public const double Stands = 1.25;       // a post is boosted only when it reached at least this many times the page's typical post
    public const int MaxDays = 7;
    public static readonly TimeSpan MinAge = TimeSpan.FromHours(3), MaxAge = TimeSpan.FromHours(72);

    public static string CleanAdAccount(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (s.StartsWith("act_", StringComparison.OrdinalIgnoreCase)) s = s[4..];
        return s.Length is >= 5 and <= 20 && s.All(char.IsAsciiDigit) ? s : "";
    }

    public static List<string> CleanCountries(string? raw) => (raw ?? "").Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries)
        .Select(c => c.Trim().ToUpperInvariant()).Where(c => c.Length == 2 && c.All(char.IsAsciiLetterUpper)).Distinct().Take(10).ToList();

    /// <summary>The post worth putting money behind: one that people already reached well beyond the page's typical post, recent enough that boosting is still useful, never boosted before.</summary>
    public static BoostCandidate? Pick(IReadOnlyList<BoostCandidate> measuredLastMonth, IReadOnlySet<Guid> alreadyBoosted, DateTimeOffset now)
    {
        var measured = measuredLastMonth.Where(c => c.Reach is not null).ToList();
        if (measured.Count < MinMeasured) return null;
        var recent = measured.OrderByDescending(c => c.PublishedAt).Take(10).Select(c => c.Reach!.Value).OrderBy(x => x).ToList();
        var median = recent.Count % 2 == 1 ? recent[recent.Count / 2] : (recent[recent.Count / 2 - 1] + recent[recent.Count / 2]) / 2.0;
        return measured.Where(c => !alreadyBoosted.Contains(c.PublishedPostId) && now - c.PublishedAt >= MinAge && now - c.PublishedAt <= MaxAge && c.Reach!.Value >= median * Stands && c.Reach.Value > 0)
            .OrderByDescending(c => c.Reach).FirstOrDefault();
    }
}

/// <summary>Puts a small, capped budget behind the Facebook post that is working best, and keeps a record of what it cost and reached.</summary>
public sealed class BoostService(PublishingDbContext db, IMarketingApi api, IClock clock, IAuditWriter audit, IConfiguration cfg)
{
    /// <summary>An optional ceiling on the daily budgets of all active boosts together, in the same currency unit. Unset means no ceiling beyond each product's own budget.</summary>
    private long? Ceiling => long.TryParse(cfg["Boost:MaxDailyTotalMinor"], CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;

    public async Task RunAsync(CancellationToken ct)
    {
        if (!api.IsConfigured) return;
        var now = clock.UtcNow;
        await SyncAsync(now, ct);
        var settings = await db.BoostSettings.Where(s => s.Enabled && s.DailyBudgetMinor > 0 && s.AdAccountId != "").ToListAsync(ct);
        foreach (var s in settings)
        {
            try { await StartForAsync(s, now, ct); }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException) { s.LastError = "Could not reach Meta: " + ex.Message; await db.SaveChangesAsync(ct); }
        }
    }

    private async Task StartForAsync(BoostSettings s, DateTimeOffset now, CancellationToken ct)
    {
        if (await db.Boosts.AnyAsync(b => b.ProductId == s.ProductId && (b.Status == "Active" || b.Status == "Starting"), ct)) return;
        if (await db.AdCampaigns.AnyAsync(c => c.ProductId == s.ProductId && (c.Status == "Active" || c.Status == "Starting"), ct)) return;   // never two kinds of spend on one product
        if (Ceiling is { } cap)
        {
            var active = await db.Boosts.Where(b => b.Status == "Active").SumAsync(b => (long)b.DailyBudgetMinor, ct)
                + await db.AdCampaigns.Where(c => c.Status == "Active" || c.Status == "Starting").SumAsync(c => (long)c.DailyBudgetMinor, ct);
            if (active + s.DailyBudgetMinor > cap) { s.LastError = "The total daily boost budget would pass the server's ceiling, so no boost was started."; await db.SaveChangesAsync(ct); return; }
        }
        var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.ProductId == s.ProductId && a.Provider == "facebook-page" && a.Status == AccountStatus.Connected, ct);
        if (account is null) return;
        var since = now.AddDays(-30);
        var posts = await db.Posts.AsNoTracking().Where(p => p.ProductId == s.ProductId && p.AccountId == account.Id && p.Source == PostSource.Provider && p.PublishedAt >= since).ToListAsync(ct);
        var ids = posts.Select(p => p.Id).ToList();
        var latest = (await db.Snapshots.AsNoTracking().Where(x => ids.Contains(x.PublishedPostId)).ToListAsync(ct)).GroupBy(x => x.PublishedPostId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.TakenAt).First());
        var candidates = posts.Select(p => new BoostCandidate(p.Id, p.ContentItemId, p.ProviderPostId, p.PublishedAt, latest.TryGetValue(p.Id, out var sn) ? sn.Reach : null)).ToList();
        var done = (await db.Boosts.AsNoTracking().Where(b => b.ProductId == s.ProductId).Select(b => b.PublishedPostId).ToListAsync(ct)).ToHashSet();
        var pick = BoostLogic.Pick(candidates, done, now);
        if (pick is null) return;

        var countries = BoostLogic.CleanCountries(s.Countries);
        if (countries.Count == 0) { s.LastError = "No country is set for the boost."; await db.SaveChangesAsync(ct); return; }
        var story = pick.ProviderPostId.Contains('_') ? pick.ProviderPostId : $"{account.ExternalId}_{pick.ProviderPostId}";
        var days = Math.Clamp(s.Days, 1, BoostLogic.MaxDays);
        var starts = now.AddMinutes(5); var ends = starts.AddDays(days);
        var spendCap = (long)s.DailyBudgetMinor * days;
        var boost = new Boost
        {
            ProductId = s.ProductId, ContentItemId = pick.ContentItemId, PublishedPostId = pick.PublishedPostId, ProviderPostId = story, AdAccountId = s.AdAccountId,
            DailyBudgetMinor = s.DailyBudgetMinor, Days = days, SpendCapMinor = spendCap, Currency = s.Currency, ReachBefore = pick.Reach, StartsAt = starts, EndsAt = ends, CreatedAt = now,
        };
        // the row is written first: if the call to Meta is cut off, a person can see that a boost may exist
        boost.Status = "Starting";
        db.Boosts.Add(boost); await db.SaveChangesAsync(ct);
        var (created, error) = await api.CreateBoostAsync(new BoostRequest(s.AdAccountId, account.ExternalId, story, $"Boost {now:yyyy-MM-dd} {pick.ContentItemId.ToString()[..8]}", s.DailyBudgetMinor, spendCap, starts, ends, countries), ct);
        if (created is null)
        {
            boost.Status = "Stopped"; boost.Note = error; s.LastError = error;
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(new AuditEntry("boost.failed", "Boost", boost.Id.ToString(), s.ProductId, error ?? "Meta refused the boost"), ct);
            return;
        }
        boost.CampaignId = created.CampaignId; boost.AdSetId = created.AdSetId; boost.AdId = created.AdId; boost.Status = "Active"; s.LastError = null;
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("boost.started", "Boost", boost.Id.ToString(), s.ProductId, $"Boosting a post for {days} day(s), up to {spendCap} (minor units) in total", After: new { boost.DailyBudgetMinor, days, countries, post = story }), ct);
    }

    /// <summary>Reads what each active boost has spent and reached; ends it when its time is up or when it has spent its cap.</summary>
    private async Task SyncAsync(DateTimeOffset now, CancellationToken ct)
    {
        var active = await db.Boosts.Where(b => b.Status == "Active" && b.CampaignId != "").ToListAsync(ct);
        foreach (var b in active)
        {
            var (ins, _) = await api.GetInsightsAsync(b.CampaignId, ct);
            if (ins is not null) { b.SpendMinor = ins.SpendMinor; b.Reach = ins.Reach; b.Impressions = ins.Impressions; b.LastSyncedAt = now; }
            if (b.SpendMinor is { } spent && spent >= b.SpendCapMinor)
            {
                var stop = await api.StopAsync(b.CampaignId, ct);
                b.Status = "Stopped"; b.Note = stop is null ? "It spent its whole budget and was stopped." : "It spent its whole budget; stopping it failed: " + stop;
            }
            else if (now >= b.EndsAt.AddHours(6)) b.Status = "Completed";
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>Stops a running boost at once.</summary>
    public async Task<(bool Ok, string? Error)> StopAsync(Guid productId, Guid boostId, CancellationToken ct)
    {
        var b = await db.Boosts.FirstOrDefaultAsync(x => x.Id == boostId && x.ProductId == productId, ct);
        if (b is null) return (false, "No such boost.");
        if (b.Status != "Active") return (false, "That boost is not running.");
        var err = await api.StopAsync(b.CampaignId, ct);
        if (err is not null) return (false, err);
        b.Status = "Stopped"; b.Note = "Stopped by a person.";
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("boost.stopped", "Boost", b.Id.ToString(), productId, "Boost stopped by a person"), ct);
        return (true, null);
    }
}

public sealed class BoostHandler(BoostService boosts) : IJobHandler
{
    public const string BoostJob = "publishing.boost";
    public string Type => BoostJob;
    public PauseScope? PauseScope => BuildingBlocks.Abstractions.PauseScope.Publishing;   // the emergency pause stops new boosts from starting
    public async Task HandleAsync(JobContext c, CancellationToken ct) => await boosts.RunAsync(ct);
}

/// <summary>Watches what campaigns spend. It has no pause scope on purpose: it can only reduce spend, and it is what holds a Google campaign to its total.</summary>
public sealed class CampaignSyncHandler(CampaignSync campaigns) : IJobHandler
{
    public const string SyncJob = "publishing.campaigns";
    public string Type => SyncJob;
    public PauseScope? PauseScope => null;
    public async Task HandleAsync(JobContext c, CancellationToken ct) => await campaigns.RunAsync(ct);
}

public static class BoostEndpoints
{
    public sealed record SettingsBody(bool Enabled, string? AdAccountId, decimal DailyBudget, int Days, string? Countries);

    public static void Map(RouteGroupBuilder g)
    {
        bool Allowed(ICurrentUser u) => u.HasPermission(Permissions.PublishingManage);

        g.MapGet("/products/{productId:guid}/boost", async (Guid productId, PublishingDbContext db, IMarketingApi api, IConfiguration cfg, ICurrentUser u, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var s = await db.BoostSettings.AsNoTracking().FirstOrDefaultAsync(x => x.ProductId == productId, ct);
            var boosts = await db.Boosts.AsNoTracking().Where(b => b.ProductId == productId).OrderByDescending(b => b.CreatedAt).Take(10).ToListAsync(ct);
            return Results.Ok(new
            {
                configured = api.IsConfigured,
                ceilingMinor = long.TryParse(cfg["Boost:MaxDailyTotalMinor"], CultureInfo.InvariantCulture, out var c) && c > 0 ? c : (long?)null,
                enabled = s?.Enabled ?? false, adAccountId = s?.AdAccountId ?? "", dailyBudget = (s?.DailyBudgetMinor ?? 0) / 100m, days = s?.Days ?? 2, countries = s?.Countries ?? "US",
                currency = s?.Currency ?? "", lastError = s?.LastError,
                boosts = boosts.Select(b => new { b.Id, b.Status, b.StartsAt, b.EndsAt, b.Days, dailyBudget = b.DailyBudgetMinor / 100m, spend = b.SpendMinor / 100m, b.Currency, b.Reach, b.ReachBefore, b.Impressions, b.Note, post = b.ProviderPostId }),
            });
        });

        g.MapPut("/products/{productId:guid}/boost", async (Guid productId, SettingsBody body, PublishingDbContext db, IMarketingApi api, IConfiguration cfg, IClock clock, IAuditWriter audit, ICurrentUser u, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var account = BoostLogic.CleanAdAccount(body.AdAccountId);
            var countries = BoostLogic.CleanCountries(body.Countries);
            var minor = (int)Math.Round(body.DailyBudget * 100m, MidpointRounding.AwayFromZero);
            if (body.DailyBudget < 0 || minor > 100_000) return Results.Problem(title: "The daily budget must be between 0 and 1000.", statusCode: 400);
            if (body.Days is < 1 or > BoostLogic.MaxDays) return Results.Problem(title: $"A boost runs 1 to {BoostLogic.MaxDays} days.", statusCode: 400);
            if (body.Enabled)
            {
                if (account == "") return Results.Problem(title: "Enter the ad account number (digits, with or without act_).", statusCode: 400);
                if (minor <= 0) return Results.Problem(title: "Give a daily budget above zero before turning boosting on.", statusCode: 400);
                if (countries.Count == 0) return Results.Problem(title: "Give at least one country code, for example US or PK.", statusCode: 400);
                if (!api.IsConfigured) return Results.Problem(title: "Meta ad access is not set up on the server yet.", statusCode: 409);
                if (long.TryParse(cfg["Boost:MaxDailyTotalMinor"], CultureInfo.InvariantCulture, out var ceiling) && ceiling > 0 && minor > ceiling) return Results.Problem(title: "That is more than the server's daily ceiling for boosts.", statusCode: 400);
            }
            var row = await db.BoostSettings.FirstOrDefaultAsync(x => x.ProductId == productId, ct);
            if (row is null) { row = new BoostSettings { ProductId = productId }; db.BoostSettings.Add(row); }
            if (body.Enabled)
            {
                var (info, error) = await api.GetAccountAsync(account, ct);
                if (info is null) return Results.Problem(title: "Meta would not give access to that ad account: " + error, statusCode: 409);
                if (!info.Active) return Results.Problem(title: "That ad account is not active (check its payment method in Meta).", statusCode: 409);
                if (BoostLogic.ZeroDecimalCurrencies.Contains(info.Currency, StringComparer.OrdinalIgnoreCase)) return Results.Problem(title: $"The ad account uses {info.Currency}, which this version does not support.", statusCode: 409);
                row.Currency = info.Currency;
            }
            row.Enabled = body.Enabled; row.AdAccountId = account; row.DailyBudgetMinor = minor; row.Days = body.Days; row.Countries = string.Join(',', countries); row.UpdatedAt = clock.UtcNow; row.LastError = null;
            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(new AuditEntry("boost.settings", "Product", productId.ToString(), productId, body.Enabled ? $"Boosting on: {body.DailyBudget} a day for {body.Days} day(s)" : "Boosting off", After: new { row.Enabled, row.DailyBudgetMinor, row.Days, row.Countries, row.Currency }), ct);
            return Results.NoContent();
        });

        g.MapPost("/products/{productId:guid}/boost/{boostId:guid}/stop", async (Guid productId, Guid boostId, BoostService svc, ICurrentUser u, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var r = await svc.StopAsync(productId, boostId, ct);
            return r.Ok ? Results.NoContent() : Results.Problem(title: r.Error, statusCode: 409);
        });
    }
}

/// <summary>Meta's Marketing API with a system user token (the key is server configuration, Boost:Meta:AccessToken, never stored in the database).</summary>
public sealed class MetaMarketingApi(IHttpClientFactory http, IConfiguration cfg) : IMarketingApi
{
    private string Token => cfg["Boost:Meta:AccessToken"] ?? "";
    private string Base => $"https://graph.facebook.com/{cfg["Publishing:Facebook:GraphVersion"] ?? "v21.0"}";
    public bool IsConfigured => Token.Length > 0;

    private static string ErrorOf(string body)
    {
        try { using var d = JsonDocument.Parse(body); if (d.RootElement.TryGetProperty("error", out var e)) return (e.TryGetProperty("error_user_msg", out var um) ? um.GetString() : null) ?? (e.TryGetProperty("message", out var m) ? m.GetString() : null) ?? body; }
        catch (JsonException) { }
        return body.Length > 300 ? body[..300] : body;
    }

    private async Task<(JsonElement? Json, string? Error)> CallAsync(HttpMethod method, string path, Dictionary<string, string>? form, CancellationToken ct)
    {
        try
        {
            var client = http.CreateClient("facebook");
            using var req = new HttpRequestMessage(method, method == HttpMethod.Get ? $"{Base}/{path}{(path.Contains('?') ? "&" : "?")}access_token={Uri.EscapeDataString(Token)}" : $"{Base}/{path}");
            if (method != HttpMethod.Get) { var f = new Dictionary<string, string>(form ?? []) { ["access_token"] = Token }; req.Content = new FormUrlEncodedContent(f); }
            var res = await client.SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode) return (null, ErrorOf(body));
            return (JsonDocument.Parse(body).RootElement.Clone(), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException) { return (null, "Meta could not be reached: " + ex.Message); }
    }

    public async Task<(AdAccountInfo? Info, string? Error)> GetAccountAsync(string adAccountId, CancellationToken ct)
    {
        var (j, e) = await CallAsync(HttpMethod.Get, $"act_{adAccountId}?fields=name,currency,account_status,min_daily_budget", null, ct);
        if (j is not { } r) return (null, e);
        return (new AdAccountInfo(r.TryGetProperty("currency", out var c) ? c.GetString() ?? "" : "", r.TryGetProperty("account_status", out var st) && st.GetInt32() == 1, r.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
            r.TryGetProperty("min_daily_budget", out var min) && min.TryGetInt32(out var mv) ? mv : 0), null);
    }

    public async Task<(BoostIds? Ids, string? Error)> CreateBoostAsync(BoostRequest q, CancellationToken ct)
    {
        var act = $"act_{q.AdAccountId}";
        // Everything is created paused and switched on only once the ad exists, so a half-built boost never spends.
        var (camp, e1) = await CallAsync(HttpMethod.Post, $"{act}/campaigns", new()
        {
            ["name"] = q.Name, ["objective"] = "OUTCOME_ENGAGEMENT", ["status"] = "PAUSED", ["special_ad_categories"] = "[]", ["buying_type"] = "AUCTION", ["is_adset_budget_sharing_enabled"] = "false",
        }, ct);
        if (camp is not { } c || !c.TryGetProperty("id", out var cid)) return (null, "Campaign: " + e1);
        var campaignId = cid.GetString()!;

        async Task<(BoostIds? Ids, string? Error)> Fail(string step, string? err) { await StopAsync(campaignId, ct); return (null, $"{step}: {err}"); }

        var targeting = JsonSerializer.Serialize(new { geo_locations = new { countries = q.Countries }, age_min = 18, age_max = 65, targeting_automation = new { advantage_audience = 0 }, publisher_platforms = new[] { "facebook" }, facebook_positions = new[] { "feed" } });
        var (set, e2) = await CallAsync(HttpMethod.Post, $"{act}/adsets", new()
        {
            // a campaign spend_cap cannot be below 100 USD, so the ceiling lives here
            ["name"] = q.Name, ["campaign_id"] = campaignId, ["lifetime_budget"] = q.SpendCapMinor.ToString(CultureInfo.InvariantCulture),
            ["billing_event"] = "IMPRESSIONS", ["optimization_goal"] = "POST_ENGAGEMENT",
            ["bid_strategy"] = "LOWEST_COST_WITHOUT_CAP", ["destination_type"] = "ON_POST", ["promoted_object"] = JsonSerializer.Serialize(new { page_id = q.PageId }), ["targeting"] = targeting,
            ["start_time"] = q.StartsAt.ToString("yyyy-MM-ddTHH:mm:ssK", CultureInfo.InvariantCulture), ["end_time"] = q.EndsAt.ToString("yyyy-MM-ddTHH:mm:ssK", CultureInfo.InvariantCulture), ["status"] = "PAUSED",
        }, ct);
        if (set is not { } s || !s.TryGetProperty("id", out var sid)) return await Fail("Ad set", e2);
        var (cr, e3) = await CallAsync(HttpMethod.Post, $"{act}/adcreatives", new() { ["name"] = q.Name, ["object_story_id"] = q.ObjectStoryId }, ct);
        if (cr is not { } cre || !cre.TryGetProperty("id", out var crid)) return await Fail("Creative", e3);
        var (ad, e4) = await CallAsync(HttpMethod.Post, $"{act}/ads", new() { ["name"] = q.Name, ["adset_id"] = sid.GetString()!, ["creative"] = JsonSerializer.Serialize(new { creative_id = crid.GetString() }), ["status"] = "ACTIVE" }, ct);
        if (ad is not { } a || !a.TryGetProperty("id", out var aid)) return await Fail("Ad", e4);
        var (on1, e5) = await CallAsync(HttpMethod.Post, sid.GetString()!, new() { ["status"] = "ACTIVE" }, ct);
        if (on1 is null) return await Fail("Switching the ad set on", e5);
        var (on2, e6) = await CallAsync(HttpMethod.Post, campaignId, new() { ["status"] = "ACTIVE" }, ct);
        if (on2 is null) return await Fail("Switching the campaign on", e6);
        return (new BoostIds(campaignId, sid.GetString()!, aid.GetString()!), null);
    }

    public async Task<(CampaignIds? Ids, string? Error)> CreateCampaignAsync(CampaignRequest q, CancellationToken ct)
    {
        var act = $"act_{q.AdAccountId}";
        var (camp, e1) = await CallAsync(HttpMethod.Post, $"{act}/campaigns", new()
        {
            ["name"] = q.Name, ["objective"] = "OUTCOME_APP_PROMOTION", ["status"] = "PAUSED", ["special_ad_categories"] = "[]", ["buying_type"] = "AUCTION", ["is_adset_budget_sharing_enabled"] = "false",
        }, ct);
        if (camp is not { } c || !c.TryGetProperty("id", out var cid)) return (null, "Campaign: " + e1);
        var campaignId = cid.GetString()!;

        async Task<(CampaignIds? Ids, string? Error)> Fail(string step, string? err) { await StopAsync(campaignId, ct); return (null, $"{step}: {err}"); }

        var instagram = !string.IsNullOrEmpty(q.InstagramUserId);
        var targeting = new Dictionary<string, object>
        {
            ["geo_locations"] = new { countries = q.Countries }, ["age_min"] = 18, ["age_max"] = 65, ["user_os"] = new[] { "Android" }, ["device_platforms"] = new[] { "mobile" },
            ["publisher_platforms"] = instagram ? new[] { "facebook", "instagram" } : ["facebook"], ["facebook_positions"] = new[] { "feed" },
            ["targeting_automation"] = new { advantage_audience = 0 },
        };
        if (instagram) targeting["instagram_positions"] = new[] { "stream" };
        var (set, e2) = await CallAsync(HttpMethod.Post, $"{act}/adsets", new()
        {
            ["name"] = q.Name, ["campaign_id"] = campaignId, ["lifetime_budget"] = q.LifetimeBudgetMinor.ToString(CultureInfo.InvariantCulture), ["billing_event"] = "IMPRESSIONS", ["optimization_goal"] = "LINK_CLICKS",
            // Meta shows an ad that leads to Google Play only when the ad set names the app it promotes
            ["promoted_object"] = JsonSerializer.Serialize(new { application_id = q.App.Id, object_store_url = q.App.StoreUrl }),
            ["bid_strategy"] = "LOWEST_COST_WITHOUT_CAP", ["targeting"] = JsonSerializer.Serialize(targeting),
            ["start_time"] = q.StartsAt.ToString("yyyy-MM-ddTHH:mm:ssK", CultureInfo.InvariantCulture), ["end_time"] = q.EndsAt.ToString("yyyy-MM-ddTHH:mm:ssK", CultureInfo.InvariantCulture), ["status"] = "PAUSED",
        }, ct);
        if (set is not { } s || !s.TryGetProperty("id", out var sid)) return await Fail("Ad set", e2);

        var adIds = new Dictionary<int, string>();
        foreach (var ad in q.Ads)
        {
            var (img, e3) = await CallAsync(HttpMethod.Post, $"{act}/adimages", new() { ["bytes"] = Convert.ToBase64String(ad.Image) }, ct);
            var hash = img is { } i && i.TryGetProperty("images", out var images) ? images.EnumerateObject().Select(x => x.Value.TryGetProperty("hash", out var h) ? h.GetString() : null).FirstOrDefault() : null;
            if (hash is null) return await Fail($"Picture of ad {ad.Number}", e3);
            var story = new Dictionary<string, object>
            {
                ["page_id"] = q.PageId,
                ["link_data"] = new { link = ad.LinkUrl, message = ad.PrimaryText, name = ad.Headline, description = ad.Description, image_hash = hash, call_to_action = new { type = q.CallToAction, value = new { link = ad.LinkUrl } } },
            };
            if (instagram) story["instagram_user_id"] = q.InstagramUserId!;
            var (cr, e4) = await CallAsync(HttpMethod.Post, $"{act}/adcreatives", new() { ["name"] = $"{q.Name} {ad.Number}", ["object_story_spec"] = JsonSerializer.Serialize(story) }, ct);
            if (cr is not { } cre || !cre.TryGetProperty("id", out var crid)) return await Fail($"Creative of ad {ad.Number}", e4);
            var (made, e5) = await CallAsync(HttpMethod.Post, $"{act}/ads", new() { ["name"] = $"{q.Name} {ad.Number}", ["adset_id"] = sid.GetString()!, ["creative"] = JsonSerializer.Serialize(new { creative_id = crid.GetString() }), ["status"] = "ACTIVE" }, ct);
            if (made is not { } m || !m.TryGetProperty("id", out var aid)) return await Fail($"Ad {ad.Number}", e5);
            adIds[ad.Number] = aid.GetString()!;
        }
        var (on1, e6) = await CallAsync(HttpMethod.Post, sid.GetString()!, new() { ["status"] = "ACTIVE" }, ct);
        if (on1 is null) return await Fail("Switching the ad set on", e6);
        var (on2, e7) = await CallAsync(HttpMethod.Post, campaignId, new() { ["status"] = "ACTIVE" }, ct);
        if (on2 is null) return await Fail("Switching the campaign on", e7);
        return (new CampaignIds(campaignId, sid.GetString()!, adIds), null);
    }

    public async Task<(MetaApp? App, string? Error)> FindAppAsync(string adAccountId, string packageName, CancellationToken ct)
    {
        var (j, e) = await CallAsync(HttpMethod.Get, $"act_{adAccountId}/advertisable_applications?fields=id,object_store_urls&limit=200", null, ct);
        if (j is not { } r) return (null, e);
        if (r.TryGetProperty("data", out var data))
            foreach (var app in data.EnumerateArray())
            {
                if (!app.TryGetProperty("id", out var id) || !app.TryGetProperty("object_store_urls", out var urls) || urls.ValueKind != JsonValueKind.Object) continue;
                foreach (var url in urls.EnumerateObject().Select(x => x.Value.ValueKind == JsonValueKind.String ? x.Value.GetString() : null))
                    if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host == "play.google.com" && u.Query.TrimStart('?').Split('&').Contains("id=" + packageName))
                        return (new MetaApp(id.GetString()!, url!), null);
            }
        return (null, null);
    }

    public async Task<(IReadOnlyList<AdProblem>? Problems, string? Error)> GetAdProblemsAsync(string campaignId, CancellationToken ct)
    {
        var (j, e) = await CallAsync(HttpMethod.Get, $"{campaignId}/ads?fields=effective_status,issues_info&limit=50", null, ct);
        if (j is not { } r) return (null, e);
        var list = new List<AdProblem>();
        if (r.TryGetProperty("data", out var data))
            foreach (var ad in data.EnumerateArray())
            {
                if (!ad.TryGetProperty("effective_status", out var st) || st.GetString() is not ("WITH_ISSUES" or "DISAPPROVED")) continue;
                var why = ad.TryGetProperty("issues_info", out var issues) && issues.ValueKind == JsonValueKind.Array && issues.GetArrayLength() > 0 && issues[0].TryGetProperty("error_summary", out var s) ? s.GetString() : null;
                list.Add(new AdProblem(ad.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "", why ?? "Meta's review refused it"));
            }
        return (list, null);
    }

    public async Task<(IReadOnlyList<AdResult>? Results, string? Error)> GetAdResultsAsync(string campaignId, CancellationToken ct)
    {
        var (j, e) = await CallAsync(HttpMethod.Get, $"{campaignId}/insights?level=ad&fields=ad_id,spend,impressions,inline_link_clicks&date_preset=maximum&limit=50", null, ct);
        if (j is not { } r) return (null, e);
        var list = new List<AdResult>();
        if (r.TryGetProperty("data", out var data))
            foreach (var row in data.EnumerateArray())
            {
                string? S(string n) => row.TryGetProperty(n, out var v) ? v.GetString() : null;
                long L(string n) => long.TryParse(S(n), CultureInfo.InvariantCulture, out var x) ? x : 0;
                var spend = decimal.TryParse(S("spend"), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? (long)Math.Round(d * 100m) : 0L;
                list.Add(new AdResult(S("ad_id") ?? "", spend, L("impressions"), L("inline_link_clicks")));
            }
        return (list, null);
    }

    public async Task<(AdInsights? Insights, string? Error)> GetInsightsAsync(string campaignId, CancellationToken ct)
    {
        var (j, e) = await CallAsync(HttpMethod.Get, $"{campaignId}/insights?fields=spend,reach,impressions&date_preset=maximum", null, ct);
        if (j is not { } r) return (null, e);
        if (!r.TryGetProperty("data", out var data) || data.GetArrayLength() == 0) return (new AdInsights(0, null, null), null);
        var row = data[0];
        long? L(string n) => row.TryGetProperty(n, out var v) && long.TryParse(v.GetString(), CultureInfo.InvariantCulture, out var x) ? x : null;
        var spend = row.TryGetProperty("spend", out var sp) && decimal.TryParse(sp.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? (long)Math.Round(d * 100m) : 0L;
        return (new AdInsights(spend, L("reach"), L("impressions")), null);
    }

    public async Task<string?> StopAsync(string campaignId, CancellationToken ct)
    {
        var (j, e) = await CallAsync(HttpMethod.Post, campaignId, new() { ["status"] = "PAUSED" }, ct);
        return j is null ? e : null;
    }
}
