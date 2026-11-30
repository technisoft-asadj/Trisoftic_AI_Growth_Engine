using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using TriSoftic.GrowthEngine.BuildingBlocks.Abstractions;
using TriSoftic.GrowthEngine.BuildingBlocks.Security;

namespace TriSoftic.GrowthEngine.Modules.Planning;

/// <summary>One planned post with what it achieved on Facebook and on its Instagram copy together. A figure the network did not report stays null.</summary>
public sealed record TopicResult(int Position, string Angle, string? HookType, DateTimeOffset PublishedAt, long? Reach, long? Views, int? Engagements, bool OnInstagram);

public sealed record TopicRanking(IReadOnlyList<TopicResult> Best, IReadOnlyList<TopicResult> Weakest, int Measured);

public static class TopicResults
{
    /// <summary>Below this many measured posts a ranking is noise, so the planner is not steered by it.</summary>
    public const int MinMeasured = 6;
    public const int Top = 4;
    public const int Bottom = 3;
    /// <summary>A post this young has not had time to reach people, so it is not judged yet.</summary>
    public static readonly TimeSpan MinAge = TimeSpan.FromHours(24);

    public static TopicRanking? Rank(IReadOnlyList<TopicResult> rows)
    {
        var measured = rows.Where(r => r.Reach is not null).OrderByDescending(r => r.Reach).ThenByDescending(r => r.Views ?? 0).ToList();
        if (measured.Count < MinMeasured) return null;
        var best = measured.Take(Top).ToList();
        var weakest = measured.Skip(Math.Max(Top, measured.Count - Bottom)).Reverse().ToList();
        return new TopicRanking(best, weakest, measured.Count);
    }

    /// <summary>Ranks only, never figures: the planner may name an angle that did well, but it must not quote a number or compute one.</summary>
    public static string ForPrompt(TopicRanking r)
    {
        static string Line(TopicResult t) => $"- \"{t.Angle}\"{(t.HookType is null ? "" : $" (opened with: {t.HookType})")}{(t.OnInstagram ? ", also on Instagram" : "")}";
        var sb = new StringBuilder();
        sb.AppendLine($"WHICH POSTS REACHED THE MOST PEOPLE (Facebook and Instagram together, {r.Measured} posts measured, ranked, small samples: indications, not proof; do not quote or compute any figure from this list):");
        sb.AppendLine("Reached the most people:");
        foreach (var t in r.Best) sb.AppendLine(Line(t));
        sb.AppendLine("Reached the fewest people:");
        foreach (var t in r.Weakest) sb.AppendLine(Line(t));
        sb.AppendLine("Plan more posts on the angles and openings that reached the most people, in fresh wording and never a repeat, and fewer like the ones that reached the fewest. Keep testing at least one new angle.");
        return sb.ToString();
    }

    public static async Task<IReadOnlyList<TopicResult>> LoadAsync(PlanningDbContext db, IPostPerformanceReader perf, IClock clock, Guid productId, CancellationToken ct)
    {
        var slots = await (from s in db.Slots.AsNoTracking() join p in db.Plans.AsNoTracking() on s.PlanId equals p.Id
                           where p.ProductId == productId && s.ContentItemId != null
                           orderby s.ScheduledFor descending select new { s.Position, s.Angle, s.HookType, ItemId = s.ContentItemId!.Value }).Take(80).ToListAsync(ct);
        if (slots.Count == 0) return [];
        var mirrors = (await db.Mirrors.AsNoTracking().Where(m => m.ProductId == productId && m.MirrorItemId != null).Select(m => new { m.SourceItemId, Mirror = m.MirrorItemId!.Value }).ToListAsync(ct)).ToDictionary(m => m.SourceItemId, m => m.Mirror);
        var ids = slots.Select(s => s.ItemId).Concat(mirrors.Values).Distinct().ToList();
        var figures = (await perf.GetAsync(ids, ct)).ToDictionary(p => p.ContentItemId);
        var cutoff = clock.UtcNow - MinAge;
        var rows = new List<TopicResult>();
        foreach (var s in slots)
        {
            if (!figures.TryGetValue(s.ItemId, out var fb) || fb.PublishedAt > cutoff) continue;
            figures.TryGetValue(mirrors.TryGetValue(s.ItemId, out var m) ? m : Guid.Empty, out var ig);
            long? Sum(long? a, long? b) => a is null && b is null ? null : (a ?? 0) + (b ?? 0);
            int? Eng(PostPerformance? p) => Leaderboard.Engagements(p);
            var eng = Eng(fb) is null && Eng(ig) is null ? (int?)null : (Eng(fb) ?? 0) + (Eng(ig) ?? 0);
            rows.Add(new TopicResult(s.Position, s.Angle, s.HookType, fb.PublishedAt, Sum(fb.Reach, ig?.Reach), Sum(fb.Views, ig?.Views), eng, ig is not null));
        }
        return rows;
    }
}

public static class ResultsEndpoint
{
    public static void Map(RouteGroupBuilder g)
        => g.MapGet("/products/{productId:guid}/growth/results", async (Guid productId, PlanningDbContext db, IPostPerformanceReader perf, IClock clock, ICurrentUser u, CancellationToken ct) =>
        {
            if (!u.HasPermission(Permissions.CampaignsManage) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var rows = await TopicResults.LoadAsync(db, perf, clock, productId, ct);
            var ranking = TopicResults.Rank(rows);
            return Results.Ok(new
            {
                measured = rows.Count(r => r.Reach is not null), minMeasured = TopicResults.MinMeasured, steering = ranking is not null,
                best = (ranking?.Best ?? []).Select(Out), weakest = (ranking?.Weakest ?? []).Select(Out),
                note = "Reach is people who saw a post, Facebook and its Instagram copy added together. Posts less than a day old are not judged yet.",
            });
        });

    private static object Out(TopicResult t) => new { t.Angle, t.HookType, t.PublishedAt, t.Reach, t.Views, t.Engagements, t.OnInstagram };
}
