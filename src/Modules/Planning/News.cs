using System.Net;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TriSoftic.GrowthEngine.BuildingBlocks.Abstractions;
using TriSoftic.GrowthEngine.BuildingBlocks.Security;

namespace TriSoftic.GrowthEngine.Modules.Planning;

/// <summary>A news feed (RSS or Atom) a product follows. Chosen by a person, never by the AI.</summary>
public sealed class NewsSource : IOrganizationScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid ProductId { get; set; }
    /// <summary>Shown as the publisher in posts, for example "TechCrunch".</summary>
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public DateTimeOffset? LastFetchedAt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>One real article from a followed feed: its headline, publisher, date and address, exactly as the feed gave them.</summary>
public sealed class NewsItem : IOrganizationScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid ProductId { get; set; }
    public Guid SourceId { get; set; }
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string? Summary { get; set; }
    public DateTimeOffset PublishedAt { get; set; }
    public DateTimeOffset FetchedAt { get; set; }
}

public sealed record FeedEntry(string Title, string Url, string? Summary, DateTimeOffset? Published);

/// <summary>Reads RSS and Atom. Feed text is untrusted: it is cleaned (no markup, no addresses inside the text, no control characters) and cut short before anything uses it.</summary>
public static partial class FeedParser
{
    public const int MaxTitle = 200, MaxSummary = 280, MaxUrl = 500;

    [GeneratedRegex(@"<[^>]*>")] private static partial Regex Tags();
    [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase)] private static partial Regex Urls();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"[\p{Cc}\p{Cf}]")] private static partial Regex Controls();

    public static string Clean(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var t = Tags().Replace(WebUtility.HtmlDecode(text), " ");
        t = WebUtility.HtmlDecode(t);                                  // feeds often escape twice
        t = Urls().Replace(t, " "); t = Controls().Replace(t, " "); t = Spaces().Replace(t, " ").Trim();
        return t.Length <= max ? t : t[..(max - 1)].TrimEnd() + "…";
    }

    public static List<FeedEntry> Parse(string xml, int max = 20)
    {
        XDocument doc;
        try { using var r = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersFromEntities = 1024 }); doc = XDocument.Load(r); }
        catch (XmlException) { throw new FeedFetchException("The address did not return a valid RSS or Atom feed."); }
        var root = doc.Root ?? throw new FeedFetchException("The address did not return a valid RSS or Atom feed.");
        var result = new List<FeedEntry>();

        IEnumerable<XElement> items = root.Name.LocalName switch
        {
            "rss" or "RDF" => root.Descendants().Where(e => e.Name.LocalName == "item"),
            "feed" => root.Elements().Where(e => e.Name.LocalName == "entry"),
            _ => throw new FeedFetchException("The address did not return an RSS or Atom feed."),
        };
        foreach (var e in items)
        {
            string? Child(string name) => e.Elements().FirstOrDefault(x => x.Name.LocalName == name)?.Value;
            var title = Clean(Child("title"), MaxTitle);
            string? link = null;
            if (root.Name.LocalName == "feed")
            {
                var links = e.Elements().Where(x => x.Name.LocalName == "link").ToList();
                link = (links.FirstOrDefault(l => (string?)l.Attribute("rel") is null or "alternate") ?? links.FirstOrDefault())?.Attribute("href")?.Value;
            }
            else link = Child("link");
            link = link?.Trim();
            if (title.Length == 0 || link is null || link.Length > MaxUrl || !Uri.TryCreate(link, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(u.UserInfo)) continue;
            var raw = Child("description") ?? Child("summary") ?? Child("content");
            string? summary = null;
            if (raw is not null && !raw.Contains("Comments URL", StringComparison.OrdinalIgnoreCase))         // link-aggregator feeds put no real summary here
            {
                var c = Clean(raw, MaxSummary);
                if (c.Length >= 40) summary = c;
            }
            DateTimeOffset? at = null;
            var date = Child("pubDate") ?? Child("published") ?? Child("updated") ?? Child("date");
            if (date is not null && (DateTimeOffset.TryParse(date.Trim(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var d))) at = d;
            result.Add(new FeedEntry(title, u.ToString(), summary, at));
            if (result.Count >= 600) break;                                 // a long archive feed is not read to the end
        }
        // the newest first, whatever order the feed lists them in; entries with no date come after the dated ones
        return [.. result.OrderByDescending(e => e.Published ?? DateTimeOffset.MinValue).Take(max)];
    }
}

/// <summary>How a saved article is shown to the planner, the writer and the reviewer: as a dated fact that names its publisher, so a post can say what the article says and no more.</summary>
public static class NewsFacts
{
    public const int MaxAgeDays = 10, MaxItems = 12;

    public static string Text(NewsItem i)
        => $"[NEWS from {i.Publisher}, published {i.PublishedAt:d MMM yyyy}] \"{i.Title}\"{(string.IsNullOrWhiteSpace(i.Summary) ? "" : " — " + i.Summary)} Source link: {i.Url}";
}

public sealed class NewsService(PlanningDbContext db, IFeedFetcher fetcher, IClock clock)
{
    private static readonly TimeSpan Every = TimeSpan.FromHours(3);
    private const int PerSource = 15;

    /// <summary>Reads the product's followed feeds that are due (or all of them with <paramref name="force"/>). A feed that fails is noted on its source and never stops the others.</summary>
    public async Task<int> RefreshAsync(Guid productId, bool force, CancellationToken ct)
    {
        var now = clock.UtcNow; var added = 0;
        var sources = await db.NewsSources.Where(s => s.ProductId == productId && s.Enabled).ToListAsync(ct);
        foreach (var s in sources.Where(s => force || s.LastFetchedAt is null || now - s.LastFetchedAt >= Every))
        {
            try
            {
                var entries = FeedParser.Parse(await fetcher.FetchAsync(s.Url, ct), PerSource);
                var known = (await db.NewsItems.AsNoTracking().Where(i => i.ProductId == productId && i.SourceId == s.Id).Select(i => i.Url).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var e in entries.Where(e => !known.Contains(e.Url)))
                {
                    var at = e.Published is { } p && p <= now.AddHours(1) ? p : now;     // a date in the future is not believed
                    db.NewsItems.Add(new NewsItem { ProductId = productId, SourceId = s.Id, Title = e.Title, Url = e.Url, Publisher = s.Name, Summary = e.Summary, PublishedAt = at.ToUniversalTime(), FetchedAt = now });
                    added++;
                }
                s.LastError = entries.Count == 0 ? "The feed had no readable articles." : null;
            }
            catch (FeedFetchException ex) { s.LastError = ex.Message; }
            s.LastFetchedAt = now;
            await db.SaveChangesAsync(ct);
        }
        // old articles are not kept
        var old = await db.NewsItems.Where(i => i.ProductId == productId && i.PublishedAt < now.AddDays(-30)).ToListAsync(ct);
        if (old.Count > 0) { db.NewsItems.RemoveRange(old); await db.SaveChangesAsync(ct); }
        return added;
    }

    public static IQueryable<NewsItem> Fresh(IQueryable<NewsItem> items, Guid productId, DateTimeOffset now)
        => items.Where(i => i.ProductId == productId && i.PublishedAt >= now.AddDays(-NewsFacts.MaxAgeDays));
}

/// <summary>Puts the product's recent saved articles in front of the AI as dated "NEWS" facts, next to the approved profile. Everything that plans, writes or reviews gets them through this one place.</summary>
public sealed class NewsAwareKnowledge(IProductKnowledge inner, PlanningDbContext db, IClock clock) : IProductKnowledge
{
    public async Task<ApprovedKnowledge?> GetApprovedAsync(Guid productId, CancellationToken ct = default)
    {
        var k = await inner.GetApprovedAsync(productId, ct);
        if (k is null) return null;
        var items = await NewsService.Fresh(db.NewsItems.AsNoTracking(), productId, clock.UtcNow).OrderByDescending(i => i.PublishedAt).Take(NewsFacts.MaxItems).ToListAsync(ct);
        if (items.Count == 0) return k;
        return k with { Facts = [.. k.Facts, .. items.Select(i => new KnowledgeFact("news-" + i.Id.ToString("N"), "News", NewsFacts.Text(i)))] };
    }
}

public static class NewsModule
{
    /// <summary>Wraps whatever provides the approved profile, so the saved articles reach the planner, the writer and the reviewer. Call after the profile module is registered.</summary>
    public static IServiceCollection AddNewsAwareKnowledge(this IServiceCollection s)
    {
        var inner = s.LastOrDefault(d => d.ServiceType == typeof(IProductKnowledge) && d.ImplementationType is not null)
            ?? throw new InvalidOperationException("Register the profile module before the news feed wrapper.");
        s.Remove(inner);
        var implementation = inner.ImplementationType!;
        s.AddScoped<IProductKnowledge>(sp => new NewsAwareKnowledge((IProductKnowledge)ActivatorUtilities.CreateInstance(sp, implementation), sp.GetRequiredService<PlanningDbContext>(), sp.GetRequiredService<IClock>()));
        return s;
    }

    /// <summary>Feeds suggested for a tech page. A person can remove any of them.</summary>
    public static readonly (string Name, string Url)[] Suggested =
    [
        ("Hacker News", "https://hnrss.org/frontpage"),
        ("TechCrunch", "https://techcrunch.com/feed/"),
        ("The Verge", "https://www.theverge.com/rss/index.xml"),
        ("Ars Technica", "https://feeds.arstechnica.com/arstechnica/index"),
        ("DEV Community", "https://dev.to/feed"),
        ("AWS News Blog", "https://aws.amazon.com/blogs/aws/feed/"),
        ("Google Cloud Blog", "https://cloudblog.withgoogle.com/rss/"),
        ("Microsoft Azure Blog", "https://azure.microsoft.com/en-us/blog/feed/"),
        ("OpenAI News", "https://openai.com/news/rss.xml"),
    ];

    public sealed record SourceRequest(string? Name, string? Url);

    public static void Map(RouteGroupBuilder g)
    {
        bool Allowed(ICurrentUser u) => u.HasPermission(Permissions.CampaignsManage);

        g.MapGet("/products/{productId:guid}/news", async (Guid productId, PlanningDbContext db, ICurrentUser u, IClock clock, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var sources = await db.NewsSources.AsNoTracking().Where(s => s.ProductId == productId).OrderBy(s => s.Name).ToListAsync(ct);
            var items = await NewsService.Fresh(db.NewsItems.AsNoTracking(), productId, clock.UtcNow).OrderByDescending(i => i.PublishedAt).Take(30).ToListAsync(ct);
            return Results.Ok(new
            {
                sources = sources.Select(s => new { s.Id, s.Name, s.Url, s.Enabled, s.LastFetchedAt, s.LastError }),
                items = items.Select(i => new { i.Id, i.Title, i.Publisher, i.Url, i.PublishedAt }),
                usedByAi = Math.Min(items.Count, NewsFacts.MaxItems),
                maxAgeDays = NewsFacts.MaxAgeDays,
                suggested = Suggested.Where(x => sources.All(s => !string.Equals(s.Url, x.Url, StringComparison.OrdinalIgnoreCase))).Select(x => new { name = x.Name, url = x.Url }),
            });
        });

        g.MapPost("/products/{productId:guid}/news/sources", async (Guid productId, SourceRequest req, PlanningDbContext db, ICurrentUser u, IClock clock, IAuditWriter audit, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var name = req.Name?.Trim() ?? "";
            if (name.Length is < 1 or > 80) return Results.Problem(statusCode: 400, title: "Give the source a short name (it is shown as the publisher in posts).");
            if (!Uri.TryCreate(req.Url?.Trim(), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || req.Url!.Length > 500) return Results.Problem(statusCode: 400, title: "Enter the feed address, starting with https://");
            if (await db.NewsSources.CountAsync(s => s.ProductId == productId, ct) >= 20) return Results.Problem(statusCode: 409, title: "A product can follow at most 20 feeds.");
            if (await db.NewsSources.AnyAsync(s => s.ProductId == productId && s.Url == url.ToString(), ct)) return Results.Problem(statusCode: 409, title: "That feed is already followed.");
            var row = new NewsSource { ProductId = productId, Name = name, Url = url.ToString(), CreatedAt = clock.UtcNow };
            db.NewsSources.Add(row); await db.SaveChangesAsync(ct);
            await audit.WriteAsync(new AuditEntry("news.source-added", "NewsSource", row.Id.ToString(), productId, $"{name} {url}"), ct);
            return Results.Created($"/api/v1/products/{productId}/news", new { row.Id });
        });

        g.MapPost("/products/{productId:guid}/news/sources/suggested", async (Guid productId, PlanningDbContext db, ICurrentUser u, IClock clock, IAuditWriter audit, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var have = (await db.NewsSources.Where(s => s.ProductId == productId).Select(s => s.Url).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var made = 0;
            foreach (var (name, url) in Suggested.Where(x => !have.Contains(x.Url))) { db.NewsSources.Add(new NewsSource { ProductId = productId, Name = name, Url = url, CreatedAt = clock.UtcNow }); made++; }
            if (made > 0) { await db.SaveChangesAsync(ct); await audit.WriteAsync(new AuditEntry("news.sources-suggested-added", "Product", productId.ToString(), productId, $"{made} feeds"), ct); }
            return Results.Ok(new { added = made });
        });

        g.MapDelete("/products/{productId:guid}/news/sources/{id:guid}", async (Guid productId, Guid id, PlanningDbContext db, ICurrentUser u, IAuditWriter audit, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var s = await db.NewsSources.FirstOrDefaultAsync(x => x.Id == id && x.ProductId == productId, ct);
            if (s is null) return Results.NotFound();
            db.NewsItems.RemoveRange(db.NewsItems.Where(i => i.SourceId == id));
            db.NewsSources.Remove(s); await db.SaveChangesAsync(ct);
            await audit.WriteAsync(new AuditEntry("news.source-removed", "NewsSource", id.ToString(), productId, s.Name), ct);
            return Results.NoContent();
        });

        g.MapPost("/products/{productId:guid}/news/refresh", async (Guid productId, NewsService news, ICurrentUser u, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            return Results.Ok(new { added = await news.RefreshAsync(productId, force: true, ct) });
        });
    }
}
