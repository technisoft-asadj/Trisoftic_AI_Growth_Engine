using TriSoftic.GrowthEngine.BuildingBlocks.Abstractions;
using TriSoftic.GrowthEngine.Modules.Planning;

namespace TriSoftic.GrowthEngine.Tests.Unit;

public sealed class StoreLinkTests
{
    private const string Page = "https://play.google.com/store/apps/details?id=com.example.chess";

    private static ApprovedKnowledge Knowledge(string summary, Dictionary<string, string>? ids) =>
        new(Guid.NewGuid(), "Chess", "Game", "Live", 1, summary, [], [], [], [], [], null, [], [], ids);

    [Fact]
    public void The_saved_package_name_gives_the_link_when_the_profile_states_none()
    {
        var k = Knowledge("A chess game.", new() { ["googlePlayId"] = "com.example.chess" });
        Assert.Equal(Page, AutopilotGates.StoreLink(k));
        Assert.Contains(Page, AutopilotGates.ProfileUrls(k));
        Assert.All(AutopilotGates.Check("Play chess. " + Page, k, []).Where(g => g.Name == "links are the product's own"), g => Assert.True(g.Passed));
    }

    [Fact]
    public void The_link_stated_in_the_profile_wins()
        => Assert.Equal(Page + "2", AutopilotGates.StoreLink(Knowledge("Get it: " + Page + "2.", new() { ["googlePlayId"] = "com.example.chess" })));

    [Fact]
    public void No_link_is_made_up_without_a_package_name_or_a_store_address()
        => Assert.Null(AutopilotGates.StoreLink(Knowledge("A point of sale.", new() { ["googlePlayUrl"] = "https://example.com/app" })));
}
