using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using TriSoftic.GrowthEngine.BuildingBlocks.Abstractions;
using TriSoftic.GrowthEngine.BuildingBlocks.Security;

namespace TriSoftic.GrowthEngine.Modules.Planning;

/// <summary>
/// What the AI worked out for growing a product's pages: hashtag sets, search keywords and the kinds of communities worth taking part in.
/// It comes from the AI's general knowledge and the approved profile, not from live trend data, so a person can edit it.
/// </summary>
public sealed class GrowthPlaybook : IOrganizationScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid ProductId { get; set; }
    public string HashtagsJson { get; set; } = "{}";
    public string KeywordsJson { get; set; } = "[]";
    public string CommunitiesJson { get; set; } = "[]";
    /// <summary>When the AI last produced a usable set. Null if it never did.</summary>
    public DateTimeOffset? GeneratedAt { get; set; }
    public DateTimeOffset? LastTriedAt { get; set; }
    public string? Model { get; set; }
    public decimal CostUsd { get; set; }
}

/// <summary>One thing for a person to do today to grow the pages. Meta does not let a tool do these, so the tool lists them and keeps score.</summary>
public sealed class GrowthTask : IOrganizationScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid ProductId { get; set; }
    public DateOnly Day { get; set; }
    /// <summary>invite-reactors or community.</summary>
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    /// <summary>Text ready to paste (a comment for a community). Never contains a link.</summary>
    public string? Draft { get; set; }
    public bool Done { get; set; }
    public DateTimeOffset? DoneAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class HashtagSets
{
    public List<string> Core { get; set; } = [];
    public List<string> Niche { get; set; } = [];
    public List<string> Local { get; set; } = [];
    public bool IsEmpty => Core.Count + Niche.Count + Local.Count == 0;
}

public sealed class Community
{
    public string Kind { get; set; } = "other";
    public string Name { get; set; } = "";
    public string SearchTerm { get; set; } = "";
    public string Why { get; set; } = "";
    public string HowToEngage { get; set; } = "";
    public string? SampleComment { get; set; }
}

public sealed class GrowthDraft
{
    public HashtagSets Hashtags { get; set; } = new();
    public List<string> Keywords { get; set; } = [];
    public List<Community> Communities { get; set; } = [];
}

public static partial class GrowthLogic
{
    public const int MaxTagsPerSet = 15;
    public const int MaxKeywords = 20;
    public const int MaxCommunities = 8;
    public const int TagsPerPost = 8;
    public const int InstagramHashtagCap = 12;
    public const int FacebookTagsPerPost = 3;

    /// <summary>Tags that ask for follows or likes. Instagram treats them as spam, so they are never used.</summary>
    private static readonly HashSet<string> Banned = new(StringComparer.OrdinalIgnoreCase)
    {
        "#follow4follow", "#followforfollow", "#f4f", "#like4like", "#likeforlike", "#l4l", "#followback", "#followme", "#likeforfollow", "#sub4sub", "#follow", "#like", "#likes", "#followers", "#instalike", "#instafollow", "#spam", "#tagsforlikes", "#likesforlikes",
    };

    [GeneratedRegex(@"[^\p{L}\p{N}_]")] private static partial Regex NotTagChar();
    [GeneratedRegex(@"https?://|www\.", RegexOptions.IgnoreCase)] private static partial Regex LinkLike();
    [GeneratedRegex(@"(?<!\w)#\w+")] private static partial Regex TagInText();

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>"AI Tools", "#ai tools" and "#AITools" all become "#AITools". Anything that cannot be a safe tag becomes null.</summary>
    public static string? NormalizeTag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var core = NotTagChar().Replace(raw.Trim().TrimStart('#'), "");
        if (core.Length is < 3 or > 30 || core.All(char.IsDigit)) return null;
        var tag = "#" + core;
        return Banned.Contains(tag) ? null : tag;
    }

    public static List<string> CleanTags(IEnumerable<string?>? tags, int max = MaxTagsPerSet)
        => [.. (tags ?? []).Select(NormalizeTag).Where(t => t is not null).Select(t => t!).Distinct(StringComparer.OrdinalIgnoreCase).Take(max)];

    public static string Short(string? s, int max)
    {
        var t = Regex.Replace((s ?? "").Replace('\n', ' ').Replace('\r', ' '), @"\s+", " ").Trim();
        return t.Length <= max ? t : t[..max].TrimEnd();
    }

    public static HashtagSets CleanSets(HashtagSets? s)
    {
        var core = CleanTags(s?.Core);
        var niche = CleanTags(s?.Niche).Where(t => !core.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();
        var local = CleanTags(s?.Local).Where(t => !core.Contains(t, StringComparer.OrdinalIgnoreCase) && !niche.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();
        return new HashtagSets { Core = core, Niche = niche, Local = local };
    }

    private static readonly HashSet<string> Kinds = new(StringComparer.OrdinalIgnoreCase) { "facebook-group", "reddit", "forum", "whatsapp", "linkedin-group", "other" };

    public static GrowthDraft? Parse(string text, out string? error)
    {
        var start = text.IndexOf('{'); var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) { error = "The answer was not a JSON object."; return null; }
        GrowthDraft? d;
        try { d = JsonSerializer.Deserialize<GrowthDraft>(text[start..(end + 1)], Json); }
        catch (JsonException ex) { error = "The answer was not valid JSON: " + ex.Message; return null; }
        if (d is null) { error = "The answer was empty."; return null; }
        d.Hashtags = CleanSets(d.Hashtags);
        d.Keywords = [.. d.Keywords.Select(k => Short(k, 60)).Where(k => k.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxKeywords)];
        d.Communities = [.. d.Communities.Select(Clean).Where(c => c is not null).Select(c => c!).Take(MaxCommunities)];
        if (d.Hashtags.IsEmpty) { error = "No usable hashtags were returned."; return null; }
        error = null; return d;
    }

    private static Community? Clean(Community c)
    {
        var name = Short(c.Name, 100); var search = Short(c.SearchTerm, 100);
        if (name.Length < 3 && search.Length < 3) return null;
        // a sample comment never carries a link, and anything that looks promotional with one is dropped
        var comment = Short(c.SampleComment, 280);
        return new Community
        {
            Kind = Kinds.Contains(c.Kind ?? "") ? c.Kind!.ToLowerInvariant() : "other", Name = name, SearchTerm = search,
            Why = Short(c.Why, 240), HowToEngage = Short(c.HowToEngage, 300),
            SampleComment = comment.Length < 20 || LinkLike().IsMatch(comment) ? null : comment,
        };
    }

    /// <summary>Which hashtags go on one post: a few broad, several specific and a few local, rotated from post to post, never one the text already has.</summary>
    public static List<string> Pick(HashtagSets s, string body, int seed, int total = TagsPerPost)
    {
        var used = TagInText().Matches(body).Select(m => m.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var chosen = new List<string>();
        List<string> Take(List<string> pool, int n)
        {
            var got = new List<string>();
            if (pool.Count == 0) return got;
            var start = Math.Abs(seed) % pool.Count;
            for (var i = 0; i < pool.Count && got.Count < n; i++)
            {
                var t = pool[(start + i) % pool.Count];
                if (used.Contains(t) || chosen.Contains(t, StringComparer.OrdinalIgnoreCase)) continue;
                got.Add(t);
            }
            return got;
        }
        var wantCore = Math.Min(2, total); var wantLocal = s.Local.Count == 0 ? 0 : Math.Min(2, total - wantCore);
        chosen.AddRange(Take(s.Core, wantCore));
        chosen.AddRange(Take(s.Local, wantLocal));
        chosen.AddRange(Take(s.Niche, total - chosen.Count));
        if (chosen.Count < total) chosen.AddRange(Take(s.Core, total - chosen.Count));
        if (chosen.Count < total) chosen.AddRange(Take(s.Local, total - chosen.Count));
        return chosen;
    }

    public static string System(ApprovedKnowledge k)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are a social media growth strategist for a small business with new pages that have almost no followers. Your answer is used as written, so be careful and honest.");
        sb.AppendLine("Return ONLY one JSON object, no other text, in this shape:");
        sb.AppendLine("{\"hashtags\":{\"core\":[\"#...\"],\"niche\":[\"#...\"],\"local\":[\"#...\"]},\"keywords\":[\"...\"],\"communities\":[{\"kind\":\"facebook-group|reddit|forum|whatsapp|linkedin-group|other\",\"name\":\"...\",\"searchTerm\":\"...\",\"why\":\"...\",\"howToEngage\":\"...\",\"sampleComment\":\"...\"}]}");
        sb.AppendLine("Rules:");
        sb.AppendLine("1. hashtags.core: 5 broad tags people really follow. hashtags.niche: 10 specific tags for this product's topic and audience. hashtags.local: 5 tags for the product's markets and cities. Letters and digits only, no spaces.");
        sb.AppendLine("2. Never use tags that ask for follows or likes (follow4follow, like4like and similar), and never tags that are unrelated to the product.");
        sb.AppendLine("3. keywords: up to 15 phrases a real customer would type when searching for this product or its problem. Use them in language, not as tags.");
        sb.AppendLine("4. communities: up to 8 kinds of places where this product's audience talks. You cannot browse the internet, so do NOT invent exact names. Give a searchTerm a person can type into Facebook, Reddit or Google to find them, and put a likely name in name only if you are confident it exists.");
        sb.AppendLine("5. sampleComment: a short, genuinely helpful comment or answer (under 250 characters) a person could post there. No link, no hard sell, no claim that is not in the facts below. If it mentions the company, it must say so openly.");
        sb.AppendLine("6. Use only the facts below about the product. Write in English unless the markets clearly need another language for hashtags.");
        sb.AppendLine();
        sb.AppendLine($"PRODUCT: {k.ProductName} ({k.Kind}). Stage: {k.Lifecycle}.");
        sb.AppendLine($"SUMMARY: {k.Summary}");
        sb.AppendLine("FACTS:");
        foreach (var f in k.Facts.Where(f => !f.Text.StartsWith("[NEWS", StringComparison.Ordinal)).Take(40)) sb.AppendLine($"- [{f.Category}] {f.Text}");
        if (k.Markets.Count > 0) sb.AppendLine("MARKETS: " + string.Join("; ", k.Markets.Select(m => $"{m.Country} ({string.Join(", ", m.Languages)})")));
        if (k.Platforms.Count > 0) sb.AppendLine("PLATFORMS: " + string.Join(", ", k.Platforms));
        return sb.ToString();
    }
}

/// <summary>Builds and keeps each product's growth playbook, hands hashtags to Instagram copies and makes the day's task list.</summary>
public sealed class GrowthService(PlanningDbContext db, IAiGenerator ai, IContentCatalog catalog, IClock clock, IAuditWriter audit)
{
    public const int RefreshAfterDays = 14;
    private const int TasksPerDay = 3;
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(6);

    public async Task RunAsync(AutopilotSettings s, ApprovedKnowledge k, List<string> notes, CancellationToken ct)
    {
        // the first playbook is made when a person asks for it (it costs an AI call); after that it refreshes itself
        var book = await db.GrowthPlaybooks.AsNoTracking().FirstOrDefaultAsync(x => x.ProductId == s.ProductId, ct);
        if (book?.GeneratedAt is not { } generated) return;
        var now = clock.UtcNow;
        if (now - generated >= TimeSpan.FromDays(RefreshAfterDays) && (book.LastTriedAt is null || now - book.LastTriedAt >= RetryAfterFailure))
        {
            var r = await GenerateAsync(s.ProductId, k, ct);
            notes.Add(r.Ok ? "Refreshed the growth playbook (hashtags, keywords, communities)." : "Could not refresh the growth playbook: " + r.Error);
            db.ChangeTracker.Clear();
        }
        if (await EnsureTasksAsync(s.ProductId, ct) is > 0 and var made) notes.Add($"Made {made} growth task(s) for today.");
    }

    public async Task<(bool Ok, string? Error)> GenerateAsync(Guid productId, ApprovedKnowledge k, CancellationToken ct)
    {
        var book = await db.GrowthPlaybooks.FirstOrDefaultAsync(x => x.ProductId == productId, ct);
        if (book is null) { book = new GrowthPlaybook { ProductId = productId }; db.GrowthPlaybooks.Add(book); }
        book.LastTriedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);

        GrowthDraft? draft = null; string? err = null; decimal cost = 0; var model = "";
        for (var attempt = 1; attempt <= 2 && draft is null; attempt++)
        {
            var prompt = "Write the growth playbook for this product." + (attempt == 1 ? "" : $" Your previous answer was unusable ({err}). Return the JSON again.");
            var res = await ai.GenerateAsync(new AiRequest("growth.playbook", AiTier.Strategy, GrowthLogic.System(k), prompt, productId, "growth.playbook", 1, MaxTokens: 3500), ct);
            cost += res.EstimatedCostUsd; model = res.Model;
            draft = GrowthLogic.Parse(res.Text, out err);
        }
        book.CostUsd += cost;
        if (draft is null) { await db.SaveChangesAsync(ct); return (false, err); }

        // a person's own edits to the hashtag sets are kept: only fill the sets they left empty
        var current = JsonSerializer.Deserialize<HashtagSets>(book.HashtagsJson, GrowthLogic.Json) ?? new();
        book.HashtagsJson = JsonSerializer.Serialize(book.Model == "edited" && !current.IsEmpty ? current : draft.Hashtags, GrowthLogic.Json);
        book.KeywordsJson = JsonSerializer.Serialize(draft.Keywords, GrowthLogic.Json);
        book.CommunitiesJson = JsonSerializer.Serialize(draft.Communities, GrowthLogic.Json);
        if (book.Model != "edited") book.Model = model;
        book.GeneratedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("growth.playbook", "Product", productId.ToString(), productId, "Growth playbook updated", After: new { tags = draft.Hashtags.Core.Count + draft.Hashtags.Niche.Count + draft.Hashtags.Local.Count, communities = draft.Communities.Count }), ct);
        return (true, null);
    }

    public async Task<HashtagSets> GetSetsAsync(Guid productId, CancellationToken ct)
    {
        var json = await db.GrowthPlaybooks.AsNoTracking().Where(x => x.ProductId == productId).Select(x => x.HashtagsJson).FirstOrDefaultAsync(ct);
        return json is null ? new() : JsonSerializer.Deserialize<HashtagSets>(json, GrowthLogic.Json) ?? new();
    }

    /// <summary>The hashtags for one Instagram post, or none if the playbook has no set yet. The picker rotates them from post to post.</summary>
    public async Task<List<string>> TagsForAsync(Guid productId, string body, int seed, CancellationToken ct, int total = GrowthLogic.TagsPerPost)
    {
        var sets = await GetSetsAsync(productId, ct);
        return sets.IsEmpty ? [] : GrowthLogic.Pick(sets, body, seed, total);
    }

    public async Task SaveSetsAsync(Guid productId, HashtagSets sets, CancellationToken ct)
    {
        var book = await db.GrowthPlaybooks.FirstOrDefaultAsync(x => x.ProductId == productId, ct);
        if (book is null) { book = new GrowthPlaybook { ProductId = productId }; db.GrowthPlaybooks.Add(book); }
        book.HashtagsJson = JsonSerializer.Serialize(GrowthLogic.CleanSets(sets), GrowthLogic.Json);
        book.Model = "edited"; book.GeneratedAt ??= clock.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Makes today's list once: invite the people who reacted to recent posts, then a couple of communities, rotating through the playbook's list.</summary>
    public async Task<int> EnsureTasksAsync(Guid productId, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        if (await db.GrowthTasks.AnyAsync(x => x.ProductId == productId && x.Day == today, ct)) return 0;
        var made = new List<GrowthTask>();
        var recent = (await catalog.GetPublishedAsync(productId, "Facebook", ct)).Count(p => p.PublishedAt >= clock.UtcNow.AddDays(-7));
        if (recent > 0)
            made.Add(new GrowthTask
            {
                ProductId = productId, Day = today, Kind = "invite-reactors", CreatedAt = clock.UtcNow, Title = "Invite the people who reacted to your recent Facebook posts to follow the page",
                Detail = $"{recent} post(s) went out on Facebook in the last 7 days. Open the page as its admin, open a post, click the reactions count (the little icons and number), and press \"Invite\" next to each person who has not followed yet. Facebook limits how many invites you can send, so do a few each day.",
            });
        var book = await db.GrowthPlaybooks.AsNoTracking().FirstOrDefaultAsync(x => x.ProductId == productId, ct);
        var communities = book is null ? [] : JsonSerializer.Deserialize<List<Community>>(book.CommunitiesJson, GrowthLogic.Json) ?? [];
        for (var i = 0; i < communities.Count && made.Count < TasksPerDay; i++)
        {
            var c = communities[(today.DayNumber * 2 + i) % communities.Count];
            var where = c.Name.Length >= 3 ? c.Name : c.SearchTerm;
            made.Add(new GrowthTask
            {
                ProductId = productId, Day = today, Kind = "community", CreatedAt = clock.UtcNow, Title = $"Take part in a community: {where}",
                Detail = $"Search \"{(c.SearchTerm.Length > 0 ? c.SearchTerm : c.Name)}\" on {KindLabel(c.Kind)}. The AI cannot check that this community exists or what its rules are, so look first. {c.Why} {c.HowToEngage} Join and be useful before you mention the product, and say openly that you work for the company when you do.".Trim(),
                Draft = c.SampleComment,
            });
            if (communities.Count == 1) break;
        }
        if (made.Count == 0) return 0;
        db.GrowthTasks.AddRange(made);
        await db.SaveChangesAsync(ct);
        return made.Count;
    }

    private static string KindLabel(string kind) => kind switch
    {
        "facebook-group" => "Facebook (Groups)", "reddit" => "Reddit", "whatsapp" => "Facebook or Google (WhatsApp communities)", "linkedin-group" => "LinkedIn (Groups)", "forum" => "Google (forums)", _ => "Facebook, Reddit or Google",
    };
}

public static class GrowthModule
{
    public sealed record HashtagsBody(List<string>? Core, List<string>? Niche, List<string>? Local);
    public sealed record DoneBody(bool Done);

    public static void Map(RouteGroupBuilder g)
    {
        bool Allowed(ICurrentUser u) => u.HasPermission(Permissions.CampaignsManage);

        g.MapGet("/products/{productId:guid}/growth", async (Guid productId, PlanningDbContext db, ICurrentUser u, IClock clock, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var book = await db.GrowthPlaybooks.AsNoTracking().FirstOrDefaultAsync(x => x.ProductId == productId, ct);
            var since = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime).AddDays(-6);
            var tasks = await db.GrowthTasks.AsNoTracking().Where(x => x.ProductId == productId && x.Day >= since).OrderByDescending(x => x.Day).ThenBy(x => x.CreatedAt).ToListAsync(ct);
            return Results.Ok(new
            {
                generatedAt = book?.GeneratedAt, lastTriedAt = book?.LastTriedAt, edited = book?.Model == "edited",
                hashtags = book is null ? new HashtagSets() : JsonSerializer.Deserialize<HashtagSets>(book.HashtagsJson, GrowthLogic.Json) ?? new(),
                keywords = book is null ? [] : JsonSerializer.Deserialize<List<string>>(book.KeywordsJson, GrowthLogic.Json) ?? [],
                communities = book is null ? [] : JsonSerializer.Deserialize<List<Community>>(book.CommunitiesJson, GrowthLogic.Json) ?? [],
                tasks = tasks.Select(t => new { t.Id, day = t.Day.ToString("yyyy-MM-dd"), t.Kind, t.Title, t.Detail, t.Draft, t.Done, t.DoneAt }),
                tagsPerPost = GrowthLogic.TagsPerPost,
            });
        });

        g.MapPost("/products/{productId:guid}/growth/generate", async (Guid productId, GrowthService growth, IProductKnowledge knowledge, ICurrentUser u, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var k = await knowledge.GetApprovedAsync(productId, ct);
            if (k is null) return Results.Problem(title: "The product has no approved profile yet.", statusCode: 409);
            try
            {
                var r = await growth.GenerateAsync(productId, k, ct);
                if (!r.Ok) return Results.Problem(title: "The AI's answer could not be used: " + r.Error, statusCode: 502);
                await growth.EnsureTasksAsync(productId, ct);
                return Results.Ok(new { ok = true });
            }
            catch (AiException ex) { return Results.Problem(title: ex.Message, statusCode: ex.Outcome == AiOutcome.Paused ? 503 : 402); }
        });

        g.MapPut("/products/{productId:guid}/growth/hashtags", async (Guid productId, HashtagsBody body, GrowthService growth, ICurrentUser u, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var sets = GrowthLogic.CleanSets(new HashtagSets { Core = body.Core ?? [], Niche = body.Niche ?? [], Local = body.Local ?? [] });
            if (sets.IsEmpty) return Results.Problem(title: "Give at least one hashtag.", statusCode: 400);
            await growth.SaveSetsAsync(productId, sets, ct);
            return Results.Ok(sets);
        });

        g.MapPost("/products/{productId:guid}/growth/tasks/{taskId:guid}/done", async (Guid productId, Guid taskId, DoneBody body, PlanningDbContext db, ICurrentUser u, IClock clock, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var t = await db.GrowthTasks.FirstOrDefaultAsync(x => x.Id == taskId && x.ProductId == productId, ct);
            if (t is null) return Results.NotFound();
            t.Done = body.Done; t.DoneAt = body.Done ? clock.UtcNow : null;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }
}
