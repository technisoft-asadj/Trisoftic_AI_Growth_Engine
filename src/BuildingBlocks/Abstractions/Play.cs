namespace TriSoftic.GrowthEngine.BuildingBlocks.Abstractions;

/// <summary>The text of a Google Play store listing in one language.</summary>
public sealed record PlayListingText(string Title, string ShortDescription, string FullDescription);

/// <summary>Reads and updates an app's store listing through the Google Play Developer API. Replaceable in tests.</summary>
public interface IPlayConsole
{
    /// <summary>True when a Google Play service account is configured.</summary>
    bool IsConfigured { get; }
    /// <summary>The live listing, or null with the reason when Google refuses (no access to the app, no such app, no such language).</summary>
    Task<(PlayListingText? Listing, string? Error)> GetAsync(string packageName, string language, CancellationToken ct);
    /// <summary>Replaces the listing text and publishes it. Error is set when Google refuses; nothing is changed then.</summary>
    Task<string?> UpdateAsync(string packageName, string language, PlayListingText text, CancellationToken ct);
}
