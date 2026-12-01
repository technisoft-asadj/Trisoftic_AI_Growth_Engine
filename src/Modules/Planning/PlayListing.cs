using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TriSoftic.GrowthEngine.BuildingBlocks.Abstractions;
using TriSoftic.GrowthEngine.BuildingBlocks.Persistence;
using TriSoftic.GrowthEngine.BuildingBlocks.Security;

namespace TriSoftic.GrowthEngine.Modules.Planning;

/// <summary>
/// One app's Google Play store listing as the AI wrote it, whether it is live, and what was live before so it can be put back.
/// Status: Draft (written, not on Google Play), Applied (live), Failed (Google refused it), Reverted (the earlier text was put back).
/// </summary>
public sealed class PlayListing : IOrganizationScoped
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid ProductId { get; set; }
    public string PackageName { get; set; } = "";
    public string Language { get; set; } = PlayLogic.DefaultLanguage;
    public string Title { get; set; } = "";
    public string ShortDescription { get; set; } = "";
    public string FullDescription { get; set; } = "";
    public string Status { get; set; } = "Draft";
    public int ProfileVersion { get; set; }
    /// <summary>When on, the autopilot puts a new listing on Google Play by itself. Turned off when a person reverts.</summary>
    public bool AutoApply { get; set; } = true;
    public string? Note { get; set; }
    /// <summary>What Google Play showed just before the last apply, as JSON. Used by Revert.</summary>
    public string? PreviousJson { get; set; }
    public int Attempts { get; set; }
    public string Model { get; set; } = "";
    public decimal CostUsd { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? GeneratedAt { get; set; }
    public DateTimeOffset? AppliedAt { get; set; }
    public DateTimeOffset? LastTriedAt { get; set; }
}

public sealed record PlayDraft(string Title, string ShortDescription, string FullDescription, List<PlayClaim> Claims);
public sealed record PlayClaim(string Text, string FactRef);

public static partial class PlayLogic
{
    public const string DefaultLanguage = "en-US";
    public const int TitleMax = 30, ShortMax = 80, FullMax = 4000, FullMin = 300;
    public static readonly TimeSpan MinBetweenChanges = TimeSpan.FromDays(30);
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(6);
    public const int MaxAttempts = 3;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The Google Play package name from the product's identifiers, or from its store link.</summary>
    public static string? PackageOf(ApprovedKnowledge k)
    {
        if (k.Identifiers is null) return null;
        if (k.Identifiers.TryGetValue("googlePlayId", out var id) && PackageName().IsMatch(id.Trim())) return id.Trim();
        foreach (var key in new[] { "googlePlayUrl", "storeUrl" })
            if (k.Identifiers.TryGetValue(key, out var url) && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host.Contains("play.google.com", StringComparison.OrdinalIgnoreCase))
            {
                var q = global::System.Web.HttpUtility.ParseQueryString(u.Query)["id"];
                if (q is not null && PackageName().IsMatch(q)) return q;
            }
        return null;
    }

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+$")] private static partial Regex PackageName();
    [GeneratedRegex(@"(https?://|www\.)", RegexOptions.IgnoreCase)] private static partial Regex Url();
    [GeneratedRegex(@"\p{L}{5,}")] private static partial Regex LongWord();
    // Google Play's metadata policy rules out ranking, price and performance wording and misleading promises; a store listing is also read by people deciding to install.
    [GeneratedRegex(@"(#\s?1\b|\bno\.?\s?1\b|number one|\bbest\b|top[- ]rated|top[- ]ranked|\bguaranteed?\b|download now|install now|limited time|\bdiscount|earn money|\bad[- ]free\b|\bno ads\b|without ads|\bviral\b)", RegexOptions.IgnoreCase)]
    private static partial Regex Banned();
    [GeneratedRegex(@"\b(best|top|new|free|sale|popular|trending|hot|download|install|official)\b", RegexOptions.IgnoreCase)] private static partial Regex BannedInTitle();

    private static bool HasEmoji(string s) => s.Any(c => char.IsSurrogate(c) || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.OtherSymbol);

    public static List<string> Check(PlayDraft d, ApprovedKnowledge k)
    {
        var p = new List<string>();
        var name = k.ProductName.Trim();
        if (d.Title.Length is 0 or > TitleMax) p.Add($"The title must be 1 to {TitleMax} characters (it is {d.Title.Length}).");
        if (!d.Title.StartsWith(name, StringComparison.OrdinalIgnoreCase)) p.Add($"The title must start with the app's name, \"{name}\".");
        else if (BannedInTitle().IsMatch(d.Title[name.Length..])) p.Add("The title must not contain ranking, price or promotion words (best, top, new, free, sale, download...).");
        if (d.ShortDescription.Length is 0 or > ShortMax) p.Add($"The short description must be 1 to {ShortMax} characters (it is {d.ShortDescription.Length}).");
        if (d.FullDescription.Length < FullMin || d.FullDescription.Length > FullMax) p.Add($"The full description must be {FullMin} to {FullMax} characters (it is {d.FullDescription.Length}).");
        var parts = new[] { ("title", d.Title), ("short description", d.ShortDescription), ("full description", d.FullDescription) };
        foreach (var (label, text) in parts)
        {
            if (Url().IsMatch(text)) p.Add($"The {label} must not contain a web address.");
            if (Banned().Match(text) is { Success: true } m) p.Add($"The {label} contains \"{m.Value}\", which Google Play's policy or an honest listing does not allow.");
            if (HasEmoji(text)) p.Add($"The {label} must not contain emoji or symbols.");
        }
        var nameWords = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w.ToUpperInvariant()).ToHashSet();
        foreach (var (label, text) in parts)
            if (LongWord().Matches(text).Select(m => m.Value).FirstOrDefault(w => w == w.ToUpperInvariant() && !nameWords.Contains(w)) is { } shout) p.Add($"The {label} has \"{shout}\" in capital letters.");
        var top = LongWord().Matches(d.FullDescription.ToLowerInvariant()).GroupBy(m => m.Value).Where(g => !nameWords.Contains(g.Key.ToUpperInvariant())).OrderByDescending(g => g.Count()).FirstOrDefault();
        if (top is not null && top.Count() > 8) p.Add($"The word \"{top.Key}\" is repeated {top.Count()} times; that looks like keyword stuffing.");
        var facts = k.Facts.Where(f => !f.Text.StartsWith("[NEWS", StringComparison.Ordinal)).Select(f => f.Id).ToHashSet();
        if (d.Claims.Count < 3) p.Add("Give at least three claims, each tied to a fact.");
        foreach (var c in d.Claims.Where(c => !facts.Contains(c.FactRef))) p.Add($"The claim \"{Short(c.Text)}\" names a fact ({c.FactRef}) that does not exist.");
        foreach (var prohibited in k.Claims.Where(c => c.Prohibited && c.Text.Length > 6))
            if (d.FullDescription.Contains(prohibited.Text, StringComparison.OrdinalIgnoreCase) || d.ShortDescription.Contains(prohibited.Text, StringComparison.OrdinalIgnoreCase)) p.Add($"It says \"{Short(prohibited.Text)}\", which is a prohibited claim.");
        return p;
    }

    private static string Short(string s) => s.Length > 60 ? s[..60] + "…" : s;

    public static PlayDraft? Parse(string text, ApprovedKnowledge k, out string? error)
    {
        error = null;
        var start = text.IndexOf('{'); var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) { error = "no JSON object"; return null; }
        try
        {
            var raw = JsonSerializer.Deserialize<RawDraft>(text[start..(end + 1)], Json);
            if (raw is null || raw.Title is null || raw.ShortDescription is null || raw.FullDescription is null) { error = "missing title or descriptions"; return null; }
            var d = new PlayDraft(raw.Title.Trim(), raw.ShortDescription.Trim(), raw.FullDescription.Trim().Replace("\r\n", "\n"),
                (raw.Claims ?? []).Where(c => c.Text is not null && c.FactRef is not null).Select(c => new PlayClaim(c.Text!, c.FactRef!)).ToList());
            var problems = Check(d, k);
            if (problems.Count > 0) { error = string.Join(" ", problems.Take(6)); return null; }
            return d;
        }
        catch (JsonException) { error = "not valid JSON"; return null; }
    }

    private sealed record RawDraft(string? Title, string? ShortDescription, string? FullDescription, List<RawClaim>? Claims);
    private sealed record RawClaim(string? Text, string? FactRef);

    public static string System(ApprovedKnowledge k, string? live)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You write the Google Play store listing for a mobile app, to help the right people find it and decide to install it. Your answer is published as written, so be accurate and plain.");
        sb.AppendLine("Return ONLY one JSON object, no other text, in this shape:");
        sb.AppendLine("{\"title\":\"...\",\"shortDescription\":\"...\",\"fullDescription\":\"...\",\"claims\":[{\"text\":\"a statement the listing makes\",\"factRef\":\"the id of the fact that supports it\"}]}");
        sb.AppendLine("Rules:");
        sb.AppendLine($"1. title: at most {TitleMax} characters and it MUST start with the app name \"{k.ProductName}\", optionally followed by a short plain description of what it is (for example \"{k.ProductName}: 3D Board Game\"). No words like best, top, new, free, sale, download.");
        sb.AppendLine($"2. shortDescription: at most {ShortMax} characters, one clear sentence about what the app does for the player. No emoji.");
        sb.AppendLine($"3. fullDescription: {FullMin} to {FullMax} characters, plain text with short paragraphs and lines starting with \"- \" for feature lists. Say what the app is, who it is for, then the main features, then a calm closing line. No emoji, no web addresses, no capital-letter shouting.");
        sb.AppendLine("4. Use words real players search for, naturally, in sentences. Never repeat a word to rank. This is policy: no keyword stuffing.");
        sb.AppendLine("5. Use ONLY the verified facts below. Every statement about the app must come from one of them. Never claim rankings, ratings, downloads, prices or awards, never write \"#1\", \"best\", \"top\" or \"guaranteed\", and never say there are no ads unless a fact says so.");
        sb.AppendLine("6. If a fact says the app shows ads, you may say it is free to play with ads. Do not mention what data the app shares.");
        sb.AppendLine("7. claims: list at least three statements from your text, each with the id of the fact that supports it.");
        if (k.Dos.Count + k.Donts.Count > 0) sb.AppendLine("Brand voice - do: " + string.Join("; ", k.Dos) + ". Do not: " + string.Join("; ", k.Donts) + ".");
        sb.AppendLine();
        sb.AppendLine($"APP: {k.ProductName} ({k.Kind}). Stage: {k.Lifecycle}.");
        sb.AppendLine($"SUMMARY: {k.Summary}");
        sb.AppendLine("FACTS (id, category, text):");
        foreach (var f in k.Facts.Where(f => !f.Text.StartsWith("[NEWS", StringComparison.Ordinal)).Take(50)) sb.AppendLine($"- {f.Id} [{f.Category}] {f.Text}");
        if (k.Personas.Count > 0) sb.AppendLine("PLAYERS: " + string.Join("; ", k.Personas.Select(p => $"{p.Name}: {p.Description}")));
        if (live is not null) { sb.AppendLine(); sb.AppendLine("THE LISTING THAT IS LIVE NOW (improve it, keep what is true and good):"); sb.AppendLine(live); }
        return sb.ToString();
    }
}

/// <summary>Writes each app's Google Play listing with the AI and, when a Google Play account is connected, puts it live and can put the old text back.</summary>
public sealed class PlayListingService(PlanningDbContext db, IAiGenerator ai, IPlayConsole play, IClock clock, IAuditWriter audit)
{
    public async Task RunAsync(AutopilotSettings s, ApprovedKnowledge k, List<string> notes, CancellationToken ct)
    {
        if (!play.IsConfigured || PlayLogic.PackageOf(k) is null) return;
        var now = clock.UtcNow;
        var row = await db.PlayListings.AsNoTracking().FirstOrDefaultAsync(x => x.ProductId == s.ProductId, ct);
        if (row is { AutoApply: false }) return;
        var due = row is null
                  || (row.Title.Length == 0 && row.Attempts < PlayLogic.MaxAttempts && now - (row.LastTriedAt ?? row.CreatedAt) >= PlayLogic.RetryAfterFailure)
                  || (row.Status == "Applied" && k.ProfileVersion > row.ProfileVersion && now - (row.AppliedAt ?? row.CreatedAt) >= PlayLogic.MinBetweenChanges);
        if (due)
        {
            var g = await GenerateAsync(s.ProductId, k, ct);
            notes.Add(g.Ok ? "Wrote a new Google Play listing." : "Could not write the Google Play listing: " + g.Error);
            db.ChangeTracker.Clear();
            if (!g.Ok) return;
            row = await db.PlayListings.AsNoTracking().FirstAsync(x => x.ProductId == s.ProductId, ct);
        }
        var retry = row is { Status: "Failed", Title.Length: > 0 } && row.Attempts < PlayLogic.MaxAttempts && now - (row.LastTriedAt ?? row.CreatedAt) >= PlayLogic.RetryAfterFailure;
        if (row is { Status: "Draft" } || retry)
        {
            var a = await ApplyAsync(s.ProductId, ct);
            notes.Add(a.Ok ? "Put the new listing live on Google Play." : "Google Play did not accept the listing: " + a.Error);
            db.ChangeTracker.Clear();
        }
    }

    public async Task<(bool Ok, string? Error)> GenerateAsync(Guid productId, ApprovedKnowledge k, CancellationToken ct)
    {
        var pkg = PlayLogic.PackageOf(k);
        if (pkg is null) return (false, "The product has no Google Play package name. Add it to the product (identifier googlePlayId).");
        var row = await db.PlayListings.FirstOrDefaultAsync(x => x.ProductId == productId, ct);
        if (row is null) { row = new PlayListing { ProductId = productId, CreatedAt = clock.UtcNow, Status = "Failed" }; db.PlayListings.Add(row); }
        row.PackageName = pkg; row.LastTriedAt = clock.UtcNow;
        string? live = null;
        if (play.IsConfigured) { var cur = await play.GetAsync(pkg, row.Language, ct); if (cur.Listing is { } l) live = $"Title: {l.Title}\nShort: {l.ShortDescription}\nFull:\n{l.FullDescription}"; }
        await db.SaveChangesAsync(ct);

        PlayDraft? draft = null; string? err = null; decimal cost = 0; var model = "";
        for (var attempt = 1; attempt <= 2 && draft is null; attempt++)
        {
            var prompt = "Write the Google Play listing for this app." + (attempt == 1 ? "" : $" Your previous answer was refused for these reasons: {err} Fix them and return the JSON again.");
            var res = await ai.GenerateAsync(new AiRequest("play.listing", AiTier.Strategy, PlayLogic.System(k, live), prompt, productId, "play.listing", 1, MaxTokens: 4500), ct);
            cost += res.EstimatedCostUsd; model = res.Model;
            draft = PlayLogic.Parse(res.Text, k, out err);
        }
        row.CostUsd += cost;
        if (draft is null) { row.Attempts++; row.Note = "The AI's listing was refused by the checks: " + err; await db.SaveChangesAsync(ct); return (false, err); }
        row.Title = draft.Title; row.ShortDescription = draft.ShortDescription; row.FullDescription = draft.FullDescription;
        row.Status = "Draft"; row.ProfileVersion = k.ProfileVersion; row.Model = model; row.GeneratedAt = clock.UtcNow; row.Attempts = 0; row.Note = null;
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("play.listing-written", "Product", productId.ToString(), productId, "Google Play listing written", After: new { row.Title, row.ShortDescription, length = row.FullDescription.Length, claims = draft.Claims.Count }), ct);
        return (true, null);
    }

    public async Task<(bool Ok, string? Error)> ApplyAsync(Guid productId, CancellationToken ct)
    {
        var row = await db.PlayListings.FirstOrDefaultAsync(x => x.ProductId == productId, ct);
        if (row is null || row.Title.Length == 0) return (false, "There is no listing to put live yet.");
        if (!play.IsConfigured) return (false, "No Google Play account is connected to this server yet.");
        row.LastTriedAt = clock.UtcNow; row.Attempts++;
        var cur = await play.GetAsync(row.PackageName, row.Language, ct);
        if (cur.Listing is null) { row.Status = "Failed"; row.Note = cur.Error; await db.SaveChangesAsync(ct); return (false, cur.Error); }
        var err = await play.UpdateAsync(row.PackageName, row.Language, new PlayListingText(row.Title, row.ShortDescription, row.FullDescription), ct);
        if (err is not null) { row.Status = "Failed"; row.Note = err; await db.SaveChangesAsync(ct); await audit.WriteAsync(new AuditEntry("play.listing-failed", "Product", productId.ToString(), productId, err), ct); return (false, err); }
        row.PreviousJson = JsonSerializer.Serialize(cur.Listing, PlayLogic.Json);
        row.Status = "Applied"; row.AppliedAt = clock.UtcNow; row.Note = null; row.Attempts = 0;
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("play.listing-applied", "Product", productId.ToString(), productId, "Google Play listing is live", Before: cur.Listing, After: new PlayListingText(row.Title, row.ShortDescription, row.FullDescription)), ct);
        return (true, null);
    }

    /// <summary>Puts back the text that was live before the last apply, and stops the autopilot from changing the listing again.</summary>
    public async Task<(bool Ok, string? Error)> RevertAsync(Guid productId, CancellationToken ct)
    {
        var row = await db.PlayListings.FirstOrDefaultAsync(x => x.ProductId == productId, ct);
        if (row?.PreviousJson is null) return (false, "There is no earlier listing to put back.");
        if (!play.IsConfigured) return (false, "No Google Play account is connected to this server yet.");
        var previous = JsonSerializer.Deserialize<PlayListingText>(row.PreviousJson, PlayLogic.Json)!;
        var err = await play.UpdateAsync(row.PackageName, row.Language, previous, ct);
        if (err is not null) return (false, err);
        row.Title = previous.Title; row.ShortDescription = previous.ShortDescription; row.FullDescription = previous.FullDescription;
        row.Status = "Reverted"; row.AutoApply = false; row.PreviousJson = null; row.AppliedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("play.listing-reverted", "Product", productId.ToString(), productId, "Earlier Google Play listing put back"), ct);
        return (true, null);
    }
}

public static class PlayListingModule
{
    public sealed record SettingsBody(bool AutoApply);

    public static void Map(RouteGroupBuilder g)
    {
        bool Allowed(ICurrentUser u) => u.HasPermission(Permissions.CampaignsManage);

        g.MapGet("/products/{productId:guid}/play-listing", async (Guid productId, PlanningDbContext db, IProductKnowledge knowledge, IPlayConsole play, ICurrentUser u, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var k = await knowledge.GetApprovedAsync(productId, ct);
            var row = await db.PlayListings.AsNoTracking().FirstOrDefaultAsync(x => x.ProductId == productId, ct);
            return Results.Ok(new
            {
                configured = play.IsConfigured, package = k is null ? null : PlayLogic.PackageOf(k), language = row?.Language ?? PlayLogic.DefaultLanguage,
                status = row?.Status, title = row?.Title, shortDescription = row?.ShortDescription, fullDescription = row?.FullDescription,
                autoApply = row?.AutoApply ?? true, note = row?.Note, profileVersion = row?.ProfileVersion, generatedAt = row?.GeneratedAt, appliedAt = row?.AppliedAt, canRevert = row?.PreviousJson is not null,
            });
        });

        g.MapPost("/products/{productId:guid}/play-listing/generate", async (Guid productId, PlayListingService svc, IProductKnowledge knowledge, ICurrentUser u, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var k = await knowledge.GetApprovedAsync(productId, ct);
            if (k is null) return Results.Problem(title: "The product has no approved profile yet.", statusCode: 409);
            try { var r = await svc.GenerateAsync(productId, k, ct); return r.Ok ? Results.Ok(new { ok = true }) : Results.Problem(title: "The listing could not be written: " + r.Error, statusCode: 422); }
            catch (AiException ex) { return Results.Problem(title: ex.Message, statusCode: ex.Outcome == AiOutcome.Paused ? 503 : 402); }
        });

        g.MapPost("/products/{productId:guid}/play-listing/apply", async (Guid productId, PlayListingService svc, ICurrentUser u, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var r = await svc.ApplyAsync(productId, ct);
            return r.Ok ? Results.Ok(new { ok = true }) : Results.Problem(title: r.Error, statusCode: 409);
        });

        g.MapPost("/products/{productId:guid}/play-listing/revert", async (Guid productId, PlayListingService svc, ICurrentUser u, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var r = await svc.RevertAsync(productId, ct);
            return r.Ok ? Results.Ok(new { ok = true }) : Results.Problem(title: r.Error, statusCode: 409);
        });

        g.MapPut("/products/{productId:guid}/play-listing/settings", async (Guid productId, SettingsBody body, PlanningDbContext db, IClock clock, ICurrentUser u, CancellationToken ct) =>
        {
            if (!Allowed(u) || !await u.CanAccessProductAsync(productId, ct)) return Results.NotFound();
            var row = await db.PlayListings.FirstOrDefaultAsync(x => x.ProductId == productId, ct);
            if (row is null) { row = new PlayListing { ProductId = productId, CreatedAt = clock.UtcNow, Status = "Failed" }; db.PlayListings.Add(row); }
            row.AutoApply = body.AutoApply;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }
}

/// <summary>The Google Play Developer API with a service account. The key is server configuration (Play:ServiceAccountJson), never stored in the database.</summary>
public sealed class GooglePlayConsole(IHttpClientFactory http, IConfiguration cfg, IClock clock) : IPlayConsole
{
    private const string Scope = "https://www.googleapis.com/auth/androidpublisher";
    private const string Api = "https://androidpublisher.googleapis.com/androidpublisher/v3/applications";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string? _token;
    private static DateTimeOffset _tokenUntil;

    private sealed record ServiceAccount(string ClientEmail, string PrivateKey, string TokenUri);

    private ServiceAccount? Account()
    {
        var json = cfg["Play:ServiceAccountJson"]?.Trim();
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            if (!json.StartsWith('{')) json = Encoding.UTF8.GetString(Convert.FromBase64String(json));
            using var d = JsonDocument.Parse(json);
            var r = d.RootElement;
            return new ServiceAccount(r.GetProperty("client_email").GetString()!, r.GetProperty("private_key").GetString()!, r.TryGetProperty("token_uri", out var t) ? t.GetString()! : "https://oauth2.googleapis.com/token");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { return null; }
    }

    public bool IsConfigured => Account() is not null;

    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async Task<string> TokenAsync(ServiceAccount a, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            if (_token is not null && clock.UtcNow < _tokenUntil) return _token;
            using var rsa = RSA.Create(); rsa.ImportFromPem(a.PrivateKey);
            var now = clock.UtcNow;
            var header = B64(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\",\"typ\":\"JWT\"}"));
            var claims = B64(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["iss"] = a.ClientEmail, ["scope"] = Scope, ["aud"] = a.TokenUri, ["iat"] = now.ToUnixTimeSeconds(), ["exp"] = now.AddMinutes(55).ToUnixTimeSeconds() }));
            var jwt = $"{header}.{claims}.{B64(rsa.SignData(Encoding.UTF8.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";
            var res = await http.CreateClient("play").PostAsync(a.TokenUri, new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer", ["assertion"] = jwt }), ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode) throw new InvalidOperationException("Google refused the service account: " + Short(body));
            _token = JsonDocument.Parse(body).RootElement.GetProperty("access_token").GetString()!; _tokenUntil = now.AddMinutes(50);
            return _token;
        }
        finally { Gate.Release(); }
    }

    private static string Short(string s)
    {
        try { using var d = JsonDocument.Parse(s); if (d.RootElement.TryGetProperty("error", out var e)) return e.ValueKind == JsonValueKind.Object && e.TryGetProperty("message", out var m) ? m.GetString() ?? s : e.ToString(); }
        catch (JsonException) { }
        return s.Length > 300 ? s[..300] : s;
    }

    private async Task<(HttpResponseMessage Res, string Body)> SendAsync(HttpMethod method, string url, object? json, ServiceAccount a, CancellationToken ct)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(a, ct));
        if (json is not null) req.Content = new StringContent(JsonSerializer.Serialize(json, PlayLogic.Json), Encoding.UTF8, "application/json");
        else if (method == HttpMethod.Post) req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        var res = await http.CreateClient("play").SendAsync(req, ct);
        return (res, await res.Content.ReadAsStringAsync(ct));
    }

    public async Task<(PlayListingText? Listing, string? Error)> GetAsync(string packageName, string language, CancellationToken ct)
    {
        if (Account() is not { } a) return (null, "No Google Play account is connected.");
        try
        {
            var (e, eb) = await SendAsync(HttpMethod.Post, $"{Api}/{packageName}/edits", null, a, ct);
            if (!e.IsSuccessStatusCode) return (null, "Google Play: " + Short(eb));
            var edit = JsonDocument.Parse(eb).RootElement.GetProperty("id").GetString()!;
            try
            {
                var (r, rb) = await SendAsync(HttpMethod.Get, $"{Api}/{packageName}/edits/{edit}/listings/{language}", null, a, ct);
                if (!r.IsSuccessStatusCode) return (null, "Google Play: " + Short(rb));
                var l = JsonDocument.Parse(rb).RootElement;
                string S(string n) => l.TryGetProperty(n, out var v) ? v.GetString() ?? "" : "";
                return (new PlayListingText(S("title"), S("shortDescription"), S("fullDescription")), null);
            }
            finally { await SendAsync(HttpMethod.Delete, $"{Api}/{packageName}/edits/{edit}", null, a, CancellationToken.None); }
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException or CryptographicException) { return (null, "Google Play could not be reached: " + ex.Message); }
    }

    public async Task<string?> UpdateAsync(string packageName, string language, PlayListingText text, CancellationToken ct)
    {
        if (Account() is not { } a) return "No Google Play account is connected.";
        try
        {
            var (e, eb) = await SendAsync(HttpMethod.Post, $"{Api}/{packageName}/edits", null, a, ct);
            if (!e.IsSuccessStatusCode) return "Google Play: " + Short(eb);
            var edit = JsonDocument.Parse(eb).RootElement.GetProperty("id").GetString()!;
            var committed = false;
            try
            {
                var (cur, cb) = await SendAsync(HttpMethod.Get, $"{Api}/{packageName}/edits/{edit}/listings/{language}", null, a, ct);
                if (!cur.IsSuccessStatusCode) return "Google Play: " + Short(cb);
                var video = JsonDocument.Parse(cb).RootElement.TryGetProperty("video", out var v) ? v.GetString() : null;
                var (p, pb) = await SendAsync(HttpMethod.Put, $"{Api}/{packageName}/edits/{edit}/listings/{language}", new { language, title = text.Title, shortDescription = text.ShortDescription, fullDescription = text.FullDescription, video }, a, ct);
                if (!p.IsSuccessStatusCode) return "Google Play: " + Short(pb);
                var (c, cmb) = await SendAsync(HttpMethod.Post, $"{Api}/{packageName}/edits/{edit}:commit", null, a, ct);
                if (!c.IsSuccessStatusCode) return "Google Play: " + Short(cmb);
                committed = true;
                return null;
            }
            finally { if (!committed) await SendAsync(HttpMethod.Delete, $"{Api}/{packageName}/edits/{edit}", null, a, CancellationToken.None); }
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException or CryptographicException) { return "Google Play could not be reached: " + ex.Message; }
    }
}
