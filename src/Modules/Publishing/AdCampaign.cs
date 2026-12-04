using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TriSoftic.GrowthEngine.BuildingBlocks.Abstractions;
using TriSoftic.GrowthEngine.BuildingBlocks.Persistence;
using TriSoftic.GrowthEngine.BuildingBlocks.Security;

namespace TriSoftic.GrowthEngine.Modules.Publishing;

/// <summary>
/// A paid campaign that sends people to the app's Google Play page. The AI writes it, a person starts it.
/// Status: Draft (written, nothing at Meta, nothing spent), Starting, Active, Completed, Stopped, Failed, Discarded.
/// </summary>
public sealed class AdCampaign : IOrganizationScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid ProductId { get; set; }
    public string AdAccountId { get; set; } = "";
    public string Currency { get; set; } = "";
    public int DailyBudgetMinor { get; set; }
    public int Days { get; set; }
    public string Countries { get; set; } = "";
    public string LinkUrl { get; set; } = "";
    public string Strategy { get; set; } = "";
    /// <summary>The ads, as JSON (a list of <see cref="CampaignAd"/>).</summary>
    public string AdsJson { get; set; } = "[]";
    public string Status { get; set; } = "Draft";
    public string CampaignId { get; set; } = "";
    public string AdSetId { get; set; } = "";
    public DateTimeOffset? StartsAt { get; set; }
    public DateTimeOffset? EndsAt { get; set; }
    public long? SpendMinor { get; set; }
    public long? Impressions { get; set; }
    public long? Clicks { get; set; }
    public string? Note { get; set; }
    public string Model { get; set; } = "";
    public decimal CostUsd { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastSyncedAt { get; set; }

    public long TotalMinor => (long)DailyBudgetMinor * Days;
}

public sealed class CampaignAd
{
    public int Number { get; set; }
    public string Angle { get; set; } = "";
    public string Headline { get; set; } = "";
    public string PrimaryText { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> FactRefs { get; set; } = [];
    public string ImageBrief { get; set; } = "";
    public Guid? ImageAssetId { get; set; }
    public string AdId { get; set; } = "";
    /// <summary>True once the tool has paused this ad because the others were clicked far more.</summary>
    public bool Paused { get; set; }
    public long Spend { get; set; }
    public long Impressions { get; set; }
    public long Clicks { get; set; }
}

public sealed record CampaignCreative(int Number, string Headline, string PrimaryText, string Description, string LinkUrl, byte[] Image);
public sealed record CampaignRequest(string AdAccountId, string PageId, string? InstagramUserId, string Name, long LifetimeBudgetMinor, DateTimeOffset StartsAt, DateTimeOffset EndsAt,
    IReadOnlyList<string> Countries, string CallToAction, IReadOnlyList<CampaignCreative> Ads);
public sealed record CampaignIds(string CampaignId, string AdSetId, IReadOnlyDictionary<int, string> AdIds);
public sealed record AdResult(string AdId, long SpendMinor, long Impressions, long Clicks);

public sealed record AiCampaign(string Strategy, List<AiAd> Ads);
public sealed record AiAd(string Angle, string Headline, string PrimaryText, string? Description, List<string>? FactRefs, string? ImageBrief);

public static partial class CampaignLogic
{
    public const int MinAds = 2, MaxAds = 4, HeadlineMax = 40, TextMin = 20, TextMax = 300, DescriptionMax = 60, MaxDays = 30;
    public const long JudgeAfterImpressions = 1000;
    public static readonly TimeSpan JudgeAfter = TimeSpan.FromHours(48);
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+$")] private static partial Regex PackageName();
    [GeneratedRegex(@"(#\s?1\b|number one|\bbest\b|top[- ]rated|\bguaranteed?\b|earn money|real money|win cash|\bcash prize|\bad[- ]free\b|\bno ads\b|without ads|\bviral\b|limited time)", RegexOptions.IgnoreCase)]
    private static partial Regex Banned();
    [GeneratedRegex(@"\d+(?:[.,]\d+)*")] private static partial Regex Number();
    [GeneratedRegex(@"(https?://|www\.)", RegexOptions.IgnoreCase)] private static partial Regex Url();

    public static string? PackageOf(IReadOnlyDictionary<string, string>? identifiers)
        => identifiers is not null && identifiers.TryGetValue("googlePlayId", out var id) && PackageName().IsMatch(id.Trim()) ? id.Trim() : null;

    /// <summary>The Play page with a referrer tag, so Play Console can tell these visitors (and installs) apart.</summary>
    public static string StoreLink(string package, Guid campaignId, int? ad = null)
    {
        var referrer = $"utm_source=meta&utm_medium=paid&utm_campaign={campaignId:N}" + (ad is null ? "" : $"&utm_content=ad{ad}");
        return $"https://play.google.com/store/apps/details?id={package}&referrer={Uri.EscapeDataString(referrer)}";
    }

    public static List<string> Check(AiCampaign c, ApprovedKnowledge k)
    {
        var p = new List<string>();
        if (c.Ads is null || c.Ads.Count < MinAds || c.Ads.Count > MaxAds) { p.Add($"Write {MinAds} to {MaxAds} ads."); return p; }
        var known = k.Facts.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var allowedNumbers = Number().Matches(k.Summary + " " + string.Join(' ', k.Facts.Select(f => f.Text)) + " " + k.ProductName).Select(m => m.Value).ToHashSet();
        for (var i = 0; i < c.Ads.Count; i++)
        {
            var a = c.Ads[i]; var n = $"Ad {i + 1}: ";
            var all = $"{a.Headline} {a.PrimaryText} {a.Description}";
            if (string.IsNullOrWhiteSpace(a.Headline) || a.Headline.Length > HeadlineMax) p.Add(n + $"the headline must be 1 to {HeadlineMax} characters.");
            if (a.PrimaryText is null || a.PrimaryText.Length < TextMin || a.PrimaryText.Length > TextMax) p.Add(n + $"the main text must be {TextMin} to {TextMax} characters.");
            if ((a.Description?.Length ?? 0) > DescriptionMax) p.Add(n + $"the description must be at most {DescriptionMax} characters.");
            if (a.FactRefs is not { Count: > 0 } || a.FactRefs.Any(f => !known.Contains(f))) p.Add(n + "factRefs must list the ids of the facts the ad relies on, using only the ids given.");
            if (Banned().Match(all) is { Success: true } m) p.Add(n + $"\"{m.Value}\" is not allowed.");
            if (Url().IsMatch(all)) p.Add(n + "do not put an address in the text.");
            foreach (Match num in Number().Matches(all)) if (!allowedNumbers.Contains(num.Value)) p.Add(n + $"the figure {num.Value} is not in the verified facts.");
            foreach (var claim in k.Claims.Where(x => x.Prohibited)) if (all.Contains(claim.Text, StringComparison.OrdinalIgnoreCase)) p.Add(n + $"it states the prohibited claim \"{claim.Text}\".");
        }
        if (c.Ads.Select(a => (a.Headline ?? "").Trim().ToLowerInvariant()).Distinct().Count() < c.Ads.Count) p.Add("Every ad needs its own headline.");
        return p;
    }

    public static AiCampaign? Parse(string raw)
    {
        var start = raw.IndexOf('{'); var end = raw.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try { return JsonSerializer.Deserialize<AiCampaign>(raw[start..(end + 1)], Json); }
        catch (JsonException) { return null; }
    }

    /// <summary>The ads to pause: shown enough to judge and clicked less than half as often as the best one. The best one is never paused.</summary>
    public static List<CampaignAd> Weak(IReadOnlyList<CampaignAd> ads)
    {
        var judged = ads.Where(a => !a.Paused && a.Impressions >= JudgeAfterImpressions).ToList();
        if (judged.Count < 2) return [];
        static double Rate(CampaignAd a) => (double)a.Clicks / a.Impressions;
        var best = judged.Max(Rate);
        return best <= 0 ? [] : judged.Where(a => Rate(a) < best / 2).ToList();
    }

    public const string System = """
        You write paid Facebook and Instagram ads whose single goal is that people install an Android app from Google Play.
        Use ONLY the verified facts given. Never invent features, figures, ratings, prizes or user numbers. Never promise money.
        Never use: best, number one, top rated, guaranteed, viral, limited time, no ads, ad-free. Do not assert anything about the reader's personal traits. No web addresses.
        Write ads that differ clearly in angle (for example: play with friends, play without the internet, voice chat), so the results show which angle people click.
        Learn from the results given: lean towards the messages that got more clicks and reach, but say so only in "strategy", never in an ad.
        Answer with JSON only:
        {"strategy":"3 to 5 plain sentences: who the ads speak to, why these angles, what the past results showed or that there is too little data",
         "ads":[{"angle":"short label","headline":"max 40 characters","primaryText":"20 to 300 characters","description":"max 60 characters","factRefs":["fact id"],
                 "imageBrief":"a cartoon illustration with no people, no text, no logos, no screens"}]}
        Write exactly 3 ads.
        """;
}

/// <summary>Writes a campaign with the AI and, when a person says so, runs it at Meta.</summary>
public sealed class CampaignService(PublishingDbContext db, IMarketingApi api, IProductKnowledge knowledge, IAiGenerator ai, IImageMaker maker, IAssetCatalog assets,
    IContentPublishSource content, IPauseSwitch pause, IClock clock, IAuditWriter audit, IConfiguration cfg)
{
    public sealed record Settings(string? AdAccountId, decimal DailyBudget, int Days, string? Countries);

    private string? AiProviderName => (cfg["Campaigns:AiProvider"] ?? "Bedrock") is { Length: > 0 } p ? p : null;
    private long? Ceiling => long.TryParse(cfg["Boost:MaxDailyTotalMinor"], CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;

    private async Task<(AdAccountInfo? Info, string? Error)> CheckBudgetAsync(string account, int dailyMinor, CancellationToken ct)
    {
        if (!api.IsConfigured) return (null, "Meta ad access is not set up on the server yet.");
        var (info, error) = await api.GetAccountAsync(account, ct);
        if (info is null) return (null, "Meta would not give access to that ad account: " + error);
        if (!info.Active) return (null, "That ad account is not active (check its payment method in Meta).");
        if (BoostLogic.ZeroDecimalCurrencies.Contains(info.Currency, StringComparer.OrdinalIgnoreCase)) return (null, $"The ad account uses {info.Currency}, which this version does not support.");
        if (dailyMinor < info.MinDailyBudgetMinor) return (null, $"Meta's lowest daily budget for this account is {info.MinDailyBudgetMinor / 100m} {info.Currency}.");
        if (Ceiling is { } cap && dailyMinor > cap) return (null, "That is more than the server's daily ceiling for paid campaigns.");
        return (info, null);
    }

    /// <summary>Writes a new draft. Nothing is created at Meta and nothing is spent on ads.</summary>
    public async Task<(AdCampaign? Campaign, string? Error)> DraftAsync(Guid productId, Settings s, CancellationToken ct)
    {
        var account = BoostLogic.CleanAdAccount(s.AdAccountId);
        if (account == "") return (null, "Enter the ad account number (digits, with or without act_).");
        var minor = (int)Math.Round(s.DailyBudget * 100m, MidpointRounding.AwayFromZero);
        if (minor <= 0 || minor > 100_000) return (null, "The daily budget must be above 0 and at most 1000.");
        if (s.Days < 1 || s.Days > CampaignLogic.MaxDays) return (null, $"A campaign runs 1 to {CampaignLogic.MaxDays} days.");
        var countries = BoostLogic.CleanCountries(s.Countries);
        if (countries.Count == 0) return (null, "Give at least one country code, for example PK.");
        var k = await knowledge.GetApprovedAsync(productId, ct);
        if (k is null) return (null, "The product has no approved profile yet.");
        k = k with { Facts = k.Facts.Where(f => !f.Text.StartsWith("[NEWS", StringComparison.Ordinal)).ToList() };   // ads are about the app, never about news articles
        var package = CampaignLogic.PackageOf(k.Identifiers);
        if (package is null) return (null, "The product has no Google Play package name (identifier googlePlayId).");
        var (info, budgetError) = await CheckBudgetAsync(account, minor, ct);
        if (info is null) return (null, budgetError);

        var prompt = await PromptAsync(productId, k, countries, minor / 100m, info.Currency, s.Days, ct);
        AiCampaign? written = null; var problems = new List<string>(); var cost = 0m; var model = "";
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var user = attempt == 0 ? prompt : prompt + "\n\nYour previous answer was refused. Fix all of these:\n- " + string.Join("\n- ", problems);
            AiResult res;
            try { res = await ai.GenerateAsync(new AiRequest("campaign.write", AiTier.Strategy, CampaignLogic.System, user, productId, "campaign", 1, 4000, AiProviderName), ct); }
            catch (AiException ex) { return (null, ex.Message); }
            cost += res.EstimatedCostUsd; model = res.Model;
            var parsed = CampaignLogic.Parse(res.Text);
            problems = parsed is null ? ["The answer was not the JSON asked for."] : CampaignLogic.Check(parsed, k);
            if (problems.Count == 0) { written = parsed; break; }
        }
        if (written is null) return (null, "The AI's ads did not pass the checks: " + string.Join(' ', problems.Take(4)));

        var ads = written.Ads.Select((a, i) => new CampaignAd
        {
            Number = i + 1, Angle = a.Angle ?? "", Headline = a.Headline.Trim(), PrimaryText = a.PrimaryText.Trim(), Description = (a.Description ?? "").Trim(),
            FactRefs = a.FactRefs!, ImageBrief = a.ImageBrief ?? "",
        }).ToList();
        cost += await IllustrateAsync(productId, ads, ct);
        if (ads.Any(a => a.ImageAssetId is null)) return (null, "No picture could be made or found for the ads. Upload a picture to the product's library and try again.");

        foreach (var old in await db.AdCampaigns.Where(c => c.ProductId == productId && c.Status == "Draft").ToListAsync(ct)) old.Status = "Discarded";
        var campaign = new AdCampaign
        {
            ProductId = productId, AdAccountId = account, Currency = info.Currency, DailyBudgetMinor = minor, Days = s.Days, Countries = string.Join(',', countries),
            Strategy = written.Strategy is { Length: > 4000 } long_ ? long_[..4000] : written.Strategy ?? "", Model = model, CostUsd = cost, CreatedAt = clock.UtcNow,
        };
        campaign.LinkUrl = CampaignLogic.StoreLink(package, campaign.Id);
        campaign.AdsJson = JsonSerializer.Serialize(ads, CampaignLogic.Json);
        db.AdCampaigns.Add(campaign);
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("campaign.drafted", "AdCampaign", campaign.Id.ToString(), productId, $"The AI wrote {ads.Count} ads"), ct);
        return (campaign, null);
    }

    /// <summary>Real pictures from the library first, then earlier AI illustrations, and only then new ones.</summary>
    private async Task<decimal> IllustrateAsync(Guid productId, List<CampaignAd> ads, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var usable = (await assets.ListAsync(productId, ct)).Where(a => MediaRules.IsImage(a) && MediaRules.Validate("Post", [a], productId, now).Count == 0)
            .OrderBy(a => a.IsSynthetic).ThenByDescending(a => a.Id).ToList();
        var cost = 0m;
        for (var i = 0; i < ads.Count; i++)
        {
            if (i < usable.Count) { ads[i].ImageAssetId = usable[i].Id; continue; }
            if (maker.CheckBrief(ads[i].ImageBrief) is null)
            {
                try
                {
                    var made = await maker.MakeAsync(productId, ads[i].ImageBrief, "1:1", ct);
                    ads[i].ImageAssetId = made.AssetId; cost += made.CostUsd;
                }
                catch (AiException) { }
            }
            if (ads[i].ImageAssetId is null && usable.Count > 0) ads[i].ImageAssetId = usable[i % usable.Count].Id;
        }
        return cost;
    }

    private async Task<string> PromptAsync(Guid productId, ApprovedKnowledge k, List<string> countries, decimal daily, string currency, int days, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"App: {k.ProductName} ({k.Kind}). {k.Summary}");
        sb.AppendLine($"Campaign: people in {string.Join(", ", countries)} on Android phones; {daily} {currency} a day for {days} days; the ad opens the Google Play page.");
        if (k.Tone is { Length: > 0 }) sb.AppendLine("Tone: " + k.Tone);
        if (k.Dos.Count > 0) sb.AppendLine("Do: " + string.Join("; ", k.Dos));
        if (k.Donts.Count > 0) sb.AppendLine("Don't: " + string.Join("; ", k.Donts));
        sb.AppendLine("Verified facts:");
        foreach (var f in k.Facts) sb.AppendLine($"- [{f.Id}] {f.Text}");

        var since = clock.UtcNow.AddDays(-30);
        var posts = await db.Posts.AsNoTracking().Where(p => p.ProductId == productId && p.PublishedAt >= since).ToListAsync(ct);
        var ids = posts.Select(p => p.Id).ToList();
        var latest = (await db.Snapshots.AsNoTracking().Where(x => ids.Contains(x.PublishedPostId)).ToListAsync(ct)).GroupBy(x => x.PublishedPostId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.TakenAt).First());
        var ranked = posts.Where(p => latest.ContainsKey(p.Id)).OrderByDescending(p => latest[p.Id].Clicks ?? 0).ThenByDescending(p => latest[p.Id].Reach ?? 0).Take(8).ToList();
        sb.AppendLine($"Organic posts of the last 30 days that did best ({latest.Count} measured; the numbers are small, treat them as hints):");
        foreach (var p in ranked)
        {
            var c = await content.GetAsync(p.ContentItemId, p.Version, ct);
            if (c is null) continue;
            var body = c.Body.ReplaceLineEndings(" ");
            sb.AppendLine($"- clicks {latest[p.Id].Clicks?.ToString() ?? "unknown"}, reach {latest[p.Id].Reach?.ToString() ?? "unknown"}: {(body.Length > 160 ? body[..160] : body)}");
        }

        var earlier = await db.AdCampaigns.AsNoTracking().Where(c => c.ProductId == productId && c.Impressions > 0).OrderByDescending(c => c.CreatedAt).Take(3).ToListAsync(ct);
        sb.AppendLine(earlier.Count == 0 ? "Earlier paid campaigns: none." : "Earlier paid campaigns, ad by ad:");
        foreach (var a in earlier.SelectMany(Ads).Where(a => a.Impressions > 0)) sb.AppendLine($"- angle \"{a.Angle}\", headline \"{a.Headline}\": shown {a.Impressions}, clicked {a.Clicks}");
        return sb.ToString();
    }

    public static List<CampaignAd> Ads(AdCampaign c) => JsonSerializer.Deserialize<List<CampaignAd>>(c.AdsJson, CampaignLogic.Json) ?? [];

    /// <summary>Spends money: creates the campaign at Meta and switches it on. The total is the ad set's lifetime budget, which Meta enforces.</summary>
    public async Task<(bool Ok, string? Error)> StartAsync(Guid productId, Guid id, CancellationToken ct)
    {
        var c = await db.AdCampaigns.FirstOrDefaultAsync(x => x.Id == id && x.ProductId == productId, ct);
        if (c is null) return (false, "No such campaign.");
        if (c.Status != "Draft") return (false, "Only a draft can be started.");
        if (await pause.IsPausedAsync(PauseScope.Publishing, ct)) return (false, "Publishing is paused by an administrator.");
        var (info, budgetError) = await CheckBudgetAsync(c.AdAccountId, c.DailyBudgetMinor, ct);
        if (info is null) return (false, budgetError);
        if (await db.AdCampaigns.AnyAsync(x => x.ProductId == productId && (x.Status == "Active" || x.Status == "Starting"), ct)) return (false, "This product already has a running campaign. Stop it first.");
        if (await db.Boosts.AnyAsync(x => x.ProductId == productId && (x.Status == "Active" || x.Status == "Starting"), ct)) return (false, "A post boost is running for this product. Stop it first.");
        if (Ceiling is { } cap)
        {
            var running = await db.AdCampaigns.Where(x => x.Status == "Active" || x.Status == "Starting").SumAsync(x => (long)x.DailyBudgetMinor, ct)
                + await db.Boosts.Where(x => x.Status == "Active" || x.Status == "Starting").SumAsync(x => (long)x.DailyBudgetMinor, ct);
            if (running + c.DailyBudgetMinor > cap) return (false, "The total daily budget would pass the server's ceiling.");
        }
        var page = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.ProductId == productId && a.Provider == "facebook-page" && a.Status == AccountStatus.Connected, ct);
        if (page is null) return (false, "Connect the product's Facebook Page first.");
        var instagram = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.ProductId == productId && a.Provider.StartsWith("instagram") && a.Status == AccountStatus.Connected, ct);
        var k = await knowledge.GetApprovedAsync(productId, ct);
        var package = CampaignLogic.PackageOf(k?.Identifiers);
        if (k is null || package is null) return (false, "The product needs an approved profile and a Google Play package name.");

        var ads = Ads(c);
        var creatives = new List<CampaignCreative>();
        foreach (var a in ads)
        {
            await using var stream = a.ImageAssetId is { } aid ? await assets.OpenAsync(aid, ct) : null;
            if (stream is null) return (false, $"The picture of ad {a.Number} is no longer available. Write the ads again.");
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes, ct);
            creatives.Add(new CampaignCreative(a.Number, a.Headline, a.PrimaryText, a.Description, CampaignLogic.StoreLink(package, c.Id, a.Number), bytes.ToArray()));
        }

        // claim the draft first, so two clicks can never create two campaigns
        if (await db.AdCampaigns.Where(x => x.Id == c.Id && x.Status == "Draft").ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, "Starting"), ct) == 0) return (false, "It is already being started.");
        await db.Entry(c).ReloadAsync(ct);
        var starts = clock.UtcNow.AddMinutes(10); var ends = starts.AddDays(c.Days);
        var (made, error) = await api.CreateCampaignAsync(new CampaignRequest(c.AdAccountId, page.ExternalId, instagram?.ExternalId, $"{k.ProductName} installs {starts:yyyy-MM-dd}", c.TotalMinor, starts, ends,
            BoostLogic.CleanCountries(c.Countries), k.Kind.Equals("Game", StringComparison.OrdinalIgnoreCase) ? "PLAY_GAME" : "DOWNLOAD", creatives), CancellationToken.None);   // not cut off half way by a closed browser
        if (made is null)
        {
            c.Status = "Draft"; c.Note = error is { Length: > 2000 } ? error[..2000] : error;
            await db.SaveChangesAsync(CancellationToken.None);
            await audit.WriteAsync(new AuditEntry("campaign.failed", "AdCampaign", c.Id.ToString(), productId, error ?? "Meta refused the campaign"), CancellationToken.None);
            return (false, error);
        }
        foreach (var a in ads) a.AdId = made.AdIds.GetValueOrDefault(a.Number) ?? "";
        c.AdsJson = JsonSerializer.Serialize(ads, CampaignLogic.Json);
        c.CampaignId = made.CampaignId; c.AdSetId = made.AdSetId; c.StartsAt = starts; c.EndsAt = ends; c.Status = "Active"; c.Note = null;
        await db.SaveChangesAsync(CancellationToken.None);
        await audit.WriteAsync(new AuditEntry("campaign.started", "AdCampaign", c.Id.ToString(), productId, $"Started: {c.DailyBudgetMinor / 100m} {c.Currency} a day for {c.Days} day(s)",
            After: new { c.DailyBudgetMinor, c.Days, c.Countries }), CancellationToken.None);
        return (true, null);
    }

    public async Task<(bool Ok, string? Error)> StopAsync(Guid productId, Guid id, CancellationToken ct)
    {
        var c = await db.AdCampaigns.FirstOrDefaultAsync(x => x.Id == id && x.ProductId == productId, ct);
        if (c is null) return (false, "No such campaign.");
        if (c.Status != "Active") return (false, "That campaign is not running.");
        if (await api.StopAsync(c.CampaignId, ct) is { } err) return (false, err);
        c.Status = "Stopped"; c.Note = "Stopped by a person.";
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("campaign.stopped", "AdCampaign", c.Id.ToString(), productId, "Campaign stopped by a person"), ct);
        return (true, null);
    }
}

public sealed class PaidStateReader(PublishingDbContext db, IMarketingApi api) : IPaidState
{
    public async Task<PaidState> GetAsync(Guid productId, CancellationToken ct = default)
    {
        var campaigns = await db.AdCampaigns.AsNoTracking().Where(c => c.ProductId == productId).OrderByDescending(c => c.CreatedAt).Take(8).ToListAsync(ct);
        var running = campaigns.Any(c => c.Status is "Active" or "Starting") || await db.Boosts.AnyAsync(b => b.ProductId == productId && (b.Status == "Active" || b.Status == "Starting"), ct);
        var page = await db.Accounts.AnyAsync(a => a.ProductId == productId && a.Provider == "facebook-page" && a.Status == AccountStatus.Connected, ct);
        return new PaidState(api.IsConfigured, page, running, campaigns.Select(c => new PaidRun(c.Status, c.CreatedAt, c.StartsAt, c.Days, c.DailyBudgetMinor / 100m, c.Currency, c.Countries,
            c.SpendMinor / 100m, c.Impressions, c.Clicks, CampaignService.Ads(c).Select(a => a.Angle).ToList())).ToList());
    }
}

/// <summary>Reads what running campaigns spent and got, pauses ads that clearly do worse, and closes finished campaigns. Never raises a budget.</summary>
public sealed class CampaignSync(PublishingDbContext db, IMarketingApi api, IClock clock, IAuditWriter audit)
{
    public async Task RunAsync(CancellationToken ct)
    {
        if (!api.IsConfigured) return;
        var now = clock.UtcNow;
        foreach (var c in await db.AdCampaigns.Where(x => x.Status == "Active").ToListAsync(ct))
        {
            var ads = CampaignService.Ads(c);
            var (results, _) = await api.GetAdResultsAsync(c.CampaignId, ct);
            if (results is not null)
            {
                foreach (var a in ads)
                    if (results.FirstOrDefault(r => r.AdId == a.AdId) is { } r) { a.Spend = r.SpendMinor; a.Impressions = r.Impressions; a.Clicks = r.Clicks; }
                c.SpendMinor = ads.Sum(a => a.Spend); c.Impressions = ads.Sum(a => a.Impressions); c.Clicks = ads.Sum(a => a.Clicks); c.LastSyncedAt = now;
                if (c.StartsAt is { } s && now - s >= CampaignLogic.JudgeAfter)
                    foreach (var weak in CampaignLogic.Weak(ads))
                        if (await api.StopAsync(weak.AdId, ct) is null)
                        {
                            weak.Paused = true;
                            await audit.WriteAsync(new AuditEntry("campaign.ad.paused", "AdCampaign", c.Id.ToString(), c.ProductId, $"Paused ad {weak.Number}: clicked less than half as often as the best ad"), ct);
                        }
                c.AdsJson = JsonSerializer.Serialize(ads, CampaignLogic.Json);
            }
            if (c.SpendMinor >= c.TotalMinor)
            {
                var stop = await api.StopAsync(c.CampaignId, ct);
                c.Status = "Completed"; c.Note = stop is null ? "It spent its whole budget." : "It spent its whole budget; pausing it failed: " + stop;
            }
            else if (c.EndsAt is { } e && now >= e.AddHours(6)) c.Status = "Completed";
            await db.SaveChangesAsync(ct);
        }
    }
}

public static class CampaignEndpoints
{
    public static void Map(RouteGroupBuilder g)
    {
        static bool Allowed(ICurrentUser u) => u.HasPermission(Permissions.PublishingManage);

        g.MapGet("/products/{productId:guid}/campaigns", async (Guid productId, PublishingDbContext db, IMarketingApi api, ICurrentUser u, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var list = await db.AdCampaigns.AsNoTracking().Where(c => c.ProductId == productId && c.Status != "Discarded").OrderByDescending(c => c.CreatedAt).Take(5).ToListAsync(ct);
            return Results.Ok(new
            {
                configured = api.IsConfigured,
                campaigns = list.Select(c => new
                {
                    c.Id, c.Status, c.AdAccountId, c.Currency, dailyBudget = c.DailyBudgetMinor / 100m, total = c.TotalMinor / 100m, c.Days, c.Countries, c.Strategy, c.LinkUrl, c.Model,
                    c.StartsAt, c.EndsAt, spend = c.SpendMinor / 100m, c.Impressions, c.Clicks, c.Note, c.CreatedAt,
                    ads = CampaignService.Ads(c).Select(a => new { a.Number, a.Angle, a.Headline, a.PrimaryText, a.Description, a.ImageAssetId, a.Paused, spend = a.Spend / 100m, a.Impressions, a.Clicks }),
                }),
            });
        });

        g.MapPost("/products/{productId:guid}/campaigns", async (Guid productId, CampaignService.Settings body, CampaignService svc, ICurrentUser u, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var (c, error) = await svc.DraftAsync(productId, body, ct);
            return c is null ? Results.Problem(title: error, statusCode: 409) : Results.Ok(new { c.Id });
        });

        g.MapPost("/products/{productId:guid}/campaigns/{id:guid}/start", async (Guid productId, Guid id, CampaignService svc, ICurrentUser u, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var r = await svc.StartAsync(productId, id, ct);
            return r.Ok ? Results.NoContent() : Results.Problem(title: r.Error, statusCode: 409);
        });

        g.MapPost("/products/{productId:guid}/campaigns/{id:guid}/stop", async (Guid productId, Guid id, CampaignService svc, ICurrentUser u, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var r = await svc.StopAsync(productId, id, ct);
            return r.Ok ? Results.NoContent() : Results.Problem(title: r.Error, statusCode: 409);
        });
    }
}
