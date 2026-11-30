using TriSoftic.GrowthEngine.Modules.Planning;

namespace TriSoftic.GrowthEngine.Tests.Unit;

/// <summary>Hashtags and community ideas come from the AI, so everything is cleaned before use, and tag choice is rotated and never repeats a tag already in the text.</summary>
public sealed class GrowthLogicTests
{
    [Theory]
    [InlineData("AI Tools", "#AITools")]
    [InlineData("#ai tools", "#aitools")]
    [InlineData("#LudoFight!", "#LudoFight")]
    public void A_tag_is_made_safe(string raw, string expected) => Assert.Equal(expected, GrowthLogic.NormalizeTag(raw));

    [Theory]
    [InlineData("#follow4follow")]
    [InlineData("like4like")]
    [InlineData("#12345")]
    [InlineData("#ab")]
    [InlineData("")]
    [InlineData(null)]
    public void Spam_numeric_and_too_short_tags_are_dropped(string? raw) => Assert.Null(GrowthLogic.NormalizeTag(raw));

    [Fact]
    public void The_answer_is_cleaned_deduplicated_and_links_are_never_kept_in_a_sample_comment()
    {
        const string json = """
            Here you go: {"hashtags":{"core":["#Gaming","gaming","#follow4follow"],"niche":["#LudoGame","#Gaming"],"local":["#Pakistan"]},
            "keywords":["ludo online","ab","ludo online"],
            "communities":[{"kind":"facebook-group","name":"Ludo Lovers Pakistan","searchTerm":"ludo players pakistan","why":"Players","howToEngage":"Answer questions","sampleComment":"Try asking for a private room so friends can play together."},
                           {"kind":"weird","name":"Mobile games forum","searchTerm":"mobile games","why":"x","howToEngage":"y","sampleComment":"Check https://example.com/now for the best game ever made, honestly."},
                           {"kind":"reddit","name":"","searchTerm":""}]}
            """;
        var d = GrowthLogic.Parse(json, out var err)!;
        Assert.Null(err);
        Assert.Equal(["#Gaming"], d.Hashtags.Core);
        Assert.Equal(["#LudoGame"], d.Hashtags.Niche);                 // already in core, so not repeated
        Assert.Equal(["ludo online"], d.Keywords);
        Assert.Equal(2, d.Communities.Count);                         // the empty one is dropped
        Assert.Equal("other", d.Communities[1].Kind);
        Assert.NotNull(d.Communities[0].SampleComment);
        Assert.Null(d.Communities[1].SampleComment);                   // contained a link
    }

    [Fact]
    public void Nothing_usable_is_an_error_not_an_empty_playbook()
    {
        Assert.Null(GrowthLogic.Parse("no json here", out var e1)); Assert.NotNull(e1);
        Assert.Null(GrowthLogic.Parse("""{"hashtags":{"core":["#follow4follow"]}}""", out var e2)); Assert.NotNull(e2);
    }

    [Fact]
    public void Tags_for_a_post_mix_broad_local_and_specific_tags_rotate_and_skip_what_the_text_already_has()
    {
        var sets = new HashtagSets
        {
            Core = ["#Gaming", "#MobileGames", "#Fun"], Niche = ["#Ludo", "#LudoFight", "#BoardGame", "#DiceGame", "#PlayWithFriends", "#LudoKing"], Local = ["#Pakistan", "#Lahore"],
        };
        var a = GrowthLogic.Pick(sets, "Play now", seed: 0); var b = GrowthLogic.Pick(sets, "Play now", seed: 1);
        Assert.Equal(GrowthLogic.TagsPerPost, a.Count); Assert.Equal(a.Count, a.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.NotEqual(a, b);                                         // the next post gets a different mix
        Assert.Contains(a, t => sets.Core.Contains(t)); Assert.Contains(a, t => sets.Local.Contains(t)); Assert.Contains(a, t => sets.Niche.Contains(t));
        Assert.DoesNotContain("#Gaming", GrowthLogic.Pick(sets, "Time for #Gaming tonight", 0));
        Assert.Single(GrowthLogic.Pick(new HashtagSets { Core = ["#OnlyOne"] }, "x", 5));   // a small set is used as it is
    }
}
