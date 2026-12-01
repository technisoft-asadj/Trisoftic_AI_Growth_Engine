using TriSoftic.GrowthEngine.Modules.Publishing;

namespace TriSoftic.GrowthEngine.Tests.Unit;

public sealed class BoostLogicTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static BoostCandidate C(double hoursOld, long? reach) => new(Guid.NewGuid(), Guid.NewGuid(), "p_" + Guid.NewGuid().ToString("N")[..6], Now.AddHours(-hoursOld), reach);

    [Fact]
    public void The_best_recent_post_that_clearly_beats_the_typical_one_is_picked()
    {
        var best = C(10, 50);
        var pick = BoostLogic.Pick([C(100, 10), C(90, 12), C(80, 9), C(50, 11), C(30, 10), C(20, 30), best], new HashSet<Guid>(), Now);
        Assert.Equal(best.PublishedPostId, pick!.PublishedPostId);
    }

    [Fact]
    public void Too_little_data_nothing_standing_out_too_new_too_old_or_boosted_before_means_no_pick()
    {
        Assert.Null(BoostLogic.Pick([C(10, 50), C(20, 5), C(30, 5)], new HashSet<Guid>(), Now));                                  // fewer than four measured posts
        Assert.Null(BoostLogic.Pick([C(100, 10), C(90, 10), C(80, 10), C(50, 10), C(30, 11), C(20, 12)], new HashSet<Guid>(), Now));   // nothing 1.25 times the typical post
        Assert.Null(BoostLogic.Pick([C(100, 10), C(90, 10), C(80, 10), C(50, 10), C(30, 10), C(1, 60)], new HashSet<Guid>(), Now));    // the best is under three hours old
        Assert.Null(BoostLogic.Pick([C(200, 90), C(190, 10), C(180, 10), C(150, 10), C(130, 10), C(120, 10)], new HashSet<Guid>(), Now));   // the best is older than three days
        var star = C(10, 60); var rows = new List<BoostCandidate> { C(100, 10), C(90, 10), C(80, 10), C(50, 10), C(30, 10), star };
        Assert.Null(BoostLogic.Pick(rows, new HashSet<Guid> { star.PublishedPostId }, Now));                                         // already boosted
        Assert.Null(BoostLogic.Pick([C(100, null), C(90, null), C(80, null), C(50, null), C(30, null), C(10, null)], new HashSet<Guid>(), Now));   // reach unknown is never treated as zero or as good
    }

    [Theory]
    [InlineData("act_1234567890", "1234567890")]
    [InlineData(" 1234567890 ", "1234567890")]
    [InlineData("12ab", "")]
    [InlineData("", "")]
    [InlineData("act_12", "")]
    public void The_ad_account_is_digits_only(string raw, string expected) => Assert.Equal(expected, BoostLogic.CleanAdAccount(raw));

    [Fact]
    public void Countries_are_two_letter_codes_in_capitals_without_repeats() => Assert.Equal(new[] { "US", "PK" }, BoostLogic.CleanCountries("us, PK; us  usa 12"));
}
