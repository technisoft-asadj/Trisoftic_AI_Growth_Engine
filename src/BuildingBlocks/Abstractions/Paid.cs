namespace TriSoftic.GrowthEngine.BuildingBlocks.Abstractions;

/// <summary>One paid campaign as it was set up and how it did. Money is in the ad account's currency; null figures were not measured.</summary>
public sealed record PaidRun(string Platform, string Status, DateTimeOffset CreatedAt, DateTimeOffset? StartsAt, int Days, decimal DailyBudget, string Currency, string Countries,
    decimal? Spend, long? Impressions, long? Clicks, IReadOnlyList<string> Angles);

/// <summary>What stands between a product and a paid campaign, and what has been run before.</summary>
public sealed record PaidState(bool AdsConfigured, bool PageConnected, bool GoogleAdsConfigured, bool Running, IReadOnlyList<PaidRun> Runs);

/// <summary>Implemented by the publishing module.</summary>
public interface IPaidState
{
    Task<PaidState> GetAsync(Guid productId, CancellationToken ct = default);
}
