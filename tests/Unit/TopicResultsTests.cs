using TriSoftic.GrowthEngine.Modules.Planning;

namespace TriSoftic.GrowthEngine.Tests.Unit;

/// <summary>The planner is steered by which posts reached the most people, but only once there is enough to compare, and it is never handed a figure to quote.</summary>
public sealed class TopicResultsTests
{
    private static TopicResult R(int n, long? reach, string? hook = "Question", bool ig = true)
        => new(n, $"Angle {n}", hook, new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.Zero), reach, reach * 3, 2, ig);

    [Fact]
    public void Too_few_measured_posts_give_no_ranking()
        => Assert.Null(TopicResults.Rank([R(1, 10), R(2, 20), R(3, 5), R(4, null), R(5, 8)]));      // only four have a reach figure

    [Fact]
    public void Posts_are_ranked_by_people_reached_and_a_post_with_no_figure_is_never_ranked_as_zero()
    {
        var rows = new[] { R(1, 5), R(2, 50), R(3, 20), R(4, null), R(5, 35), R(6, 1), R(7, 12), R(8, 7) };
        var rank = TopicResults.Rank(rows)!;
        Assert.Equal(7, rank.Measured);
        Assert.Equal([2, 5, 3, 7], rank.Best.Select(t => t.Position));
        Assert.Equal([6, 1, 8], rank.Weakest.Select(t => t.Position));
        Assert.DoesNotContain(rank.Weakest, t => t.Position == 4);
    }

    [Fact]
    public void The_prompt_names_angles_and_openings_but_carries_no_reach_or_view_figures()
    {
        var text = TopicResults.ForPrompt(TopicResults.Rank([R(1, 5), R(2, 50), R(3, 20), R(4, 41), R(5, 35), R(6, 1), R(7, 12)])!);
        Assert.Contains("\"Angle 2\"", text); Assert.Contains("opened with: Question", text); Assert.Contains("also on Instagram", text);
        Assert.DoesNotContain("50", text.Replace("7 posts", "")); Assert.DoesNotContain("150", text);
        Assert.Contains("do not quote or compute", text);
    }
}
