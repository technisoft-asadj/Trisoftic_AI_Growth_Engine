namespace TriSoftic.GrowthEngine.BuildingBlocks.Abstractions;

/// <summary>A news feed could not be read (unreachable, an error answer, not a feed, too large). The message is safe to show.</summary>
public sealed class FeedFetchException(string message) : Exception(message);

/// <summary>Downloads the text of a public feed (RSS or Atom). Never reaches private or internal addresses. Replaceable in tests.</summary>
public interface IFeedFetcher
{
    Task<string> FetchAsync(string url, CancellationToken ct);
}
