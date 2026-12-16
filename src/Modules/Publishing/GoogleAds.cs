using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace TriSoftic.GrowthEngine.Modules.Publishing;

public sealed record GoogleAccountInfo(string Currency, bool Active, string TimeZone);

/// <summary>A Google App campaign for installs of one Android app. Dates are calendar days in the ad account's time zone, both included.</summary>
public sealed record GoogleCampaignRequest(string CustomerId, string Name, string PackageName, long DailyBudgetMinor, DateOnly StartDate, DateOnly EndDate,
    IReadOnlyList<string> Countries, IReadOnlyList<string> Headlines, IReadOnlyList<string> Descriptions);
public sealed record GoogleCampaignIds(string CampaignId, string AdGroupId);
public sealed record GoogleCampaignResult(long SpendMinor, long Impressions, long Clicks, long Conversions);

public interface IGoogleAdsApi
{
    bool IsConfigured { get; }
    Task<(GoogleAccountInfo? Info, string? Error)> GetAccountAsync(string customerId, CancellationToken ct);
    /// <summary>Creates the campaign and switches it on. All or nothing: on any refusal nothing is left running.</summary>
    Task<(GoogleCampaignIds? Ids, string? Error)> CreateAppCampaignAsync(GoogleCampaignRequest request, CancellationToken ct);
    Task<(GoogleCampaignResult? Result, string? Error)> GetResultAsync(string customerId, string campaignId, CancellationToken ct);
    /// <summary>Pauses the campaign. Null when done, otherwise the reason.</summary>
    Task<string?> StopAsync(string customerId, string campaignId, CancellationToken ct);
}

/// <summary>
/// The Google Ads REST API. Sign-in is an OAuth refresh token (GoogleAds:ClientId, ClientSecret, RefreshToken), all server configuration and never stored in the database.
/// The access level belongs to the Google Cloud project that owns the OAuth client, so no developer token is sent.
/// </summary>
public sealed class GoogleAdsApi(IHttpClientFactory http, IConfiguration cfg) : IGoogleAdsApi
{
    private string? _accessToken;
    private string Setting(string name) => cfg["GoogleAds:" + name] ?? "";
    private string Base => $"https://googleads.googleapis.com/{(Setting("ApiVersion") is { Length: > 0 } v ? v : "v26")}";
    public bool IsConfigured => Setting("ClientId").Length > 0 && Setting("ClientSecret").Length > 0 && Setting("RefreshToken").Length > 0;

    /// <summary>A customer ID is ten digits, often written 123-456-7890. Empty when it is not one.</summary>
    public static string CleanCustomerId(string? raw)
    {
        var s = (raw ?? "").Trim().Replace("-", "", StringComparison.Ordinal);
        return s.Length == 10 && s.All(char.IsAsciiDigit) ? s : "";
    }

    private static string ErrorOf(string body)
    {
        try
        {
            using var d = JsonDocument.Parse(body);
            var root = d.RootElement.ValueKind == JsonValueKind.Array ? d.RootElement[0] : d.RootElement;
            if (root.TryGetProperty("error", out var e))
            {
                if (e.ValueKind == JsonValueKind.String) return root.TryGetProperty("error_description", out var ed) ? $"{e.GetString()}: {ed.GetString()}" : e.GetString()!;
                // the useful reason is in details[].errors[]; the outer message only says the request was bad
                if (e.TryGetProperty("details", out var details))
                    foreach (var detail in details.EnumerateArray())
                        if (detail.TryGetProperty("errors", out var errors))
                        {
                            var all = errors.EnumerateArray().Select(x => x.TryGetProperty("message", out var m) ? m.GetString() : null).Where(m => m is not null).Distinct().Take(3).ToList();
                            if (all.Count > 0) return string.Join(" ", all);
                        }
                if (e.TryGetProperty("message", out var msg)) return msg.GetString() ?? body;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        return body.Length > 300 ? body[..300] : body;
    }

    private async Task<(JsonElement? Json, string? Error)> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var res = await http.CreateClient("google-ads").SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) return (null, ErrorOf(body));
        using var doc = JsonDocument.Parse(body);
        return (doc.RootElement.Clone(), null);
    }

    private async Task<(JsonElement? Json, string? Error)> CallAsync(string customerId, string method, object payload, CancellationToken ct)
    {
        try
        {
            if (_accessToken is null)
            {
                using var auth = new HttpRequestMessage(HttpMethod.Post, "https://www.googleapis.com/oauth2/v3/token")
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["grant_type"] = "refresh_token", ["client_id"] = Setting("ClientId"), ["client_secret"] = Setting("ClientSecret"), ["refresh_token"] = Setting("RefreshToken"),
                    }),
                };
                var (token, authError) = await SendAsync(auth, ct);
                if (token is not { } t || !t.TryGetProperty("access_token", out var at)) return (null, "Google sign-in failed: " + authError);
                _accessToken = at.GetString();
            }
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/customers/{customerId}/googleAds:{method}") { Content = JsonContent.Create(payload) };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
            // needed only when the account is reached through a manager account
            if (CleanCustomerId(Setting("LoginCustomerId")) is { Length: > 0 } manager) req.Headers.Add("login-customer-id", manager);
            return await SendAsync(req, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException) { return (null, "Google Ads could not be reached: " + ex.Message); }
    }

    private static List<JsonElement> Rows(JsonElement r) => r.TryGetProperty("results", out var rows) ? rows.EnumerateArray().ToList() : [];
    private static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public async Task<(GoogleAccountInfo? Info, string? Error)> GetAccountAsync(string customerId, CancellationToken ct)
    {
        var (j, e) = await CallAsync(customerId, "search", new { query = "SELECT customer.currency_code, customer.status, customer.time_zone FROM customer" }, ct);
        if (j is not { } r) return (null, e);
        if (Rows(r) is not [var row, ..] || !row.TryGetProperty("customer", out var c)) return (null, "Google returned no account.");
        return (new GoogleAccountInfo(Text(c, "currencyCode") ?? "", Text(c, "status") == "ENABLED", Text(c, "timeZone") ?? "UTC"), null);
    }

    public async Task<(GoogleCampaignIds? Ids, string? Error)> CreateAppCampaignAsync(GoogleCampaignRequest q, CancellationToken ct)
    {
        var geo = await CountryTargetsAsync(q.CustomerId, q.Countries, ct);
        if (geo.Targets is null) return (null, "Countries: " + geo.Error);

        var customer = $"customers/{q.CustomerId}";
        string budget = $"{customer}/campaignBudgets/-1", campaign = $"{customer}/campaigns/-2", group = $"{customer}/adGroups/-3";
        var operations = new List<object>
        {
            // App campaigns take neither shared nor total budgets: this is an average daily amount, and the tool itself stops the campaign at the total
            new { campaignBudgetOperation = new { create = new { resourceName = budget, name = q.Name, amountMicros = (q.DailyBudgetMinor * 10_000).ToString(CultureInfo.InvariantCulture), deliveryMethod = "STANDARD", explicitlyShared = false } } },
            // created paused and switched on in a second step, so a request that is cut off never leaves a campaign spending that the tool does not know about
            new { campaignOperation = new { create = new {
                resourceName = campaign, name = q.Name, status = "PAUSED", advertisingChannelType = "MULTI_CHANNEL", advertisingChannelSubType = "APP_CAMPAIGN", campaignBudget = budget,
                containsEuPoliticalAdvertising = "DOES_NOT_CONTAIN_EU_POLITICAL_ADVERTISING",
                startDateTime = q.StartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " 00:00:00", endDateTime = q.EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " 23:59:59",
                appCampaignSetting = new { appId = q.PackageName, appStore = "GOOGLE_APP_STORE", biddingStrategyGoalType = "OPTIMIZE_INSTALLS_WITHOUT_TARGET_INSTALL_COST" },
                maximizeConversions = new { },
            } } },
        };
        operations.AddRange(geo.Targets.Select(t => (object)new { campaignCriterionOperation = new { create = new { campaign, location = new { geoTargetConstant = t } } } }));
        operations.Add(new { campaignCriterionOperation = new { create = new { campaign, language = new { languageConstant = "languageConstants/1000" } } } });   // English, the language the ads are written in
        operations.Add(new { adGroupOperation = new { create = new { resourceName = group, campaign, name = "Installs", status = "ENABLED" } } });
        operations.Add(new { adGroupAdOperation = new { create = new {
            adGroup = group, status = "ENABLED",
            ad = new { appAd = new { headlines = q.Headlines.Select(text => new { text }), descriptions = q.Descriptions.Select(text => new { text }) } },
        } } });

        var (made, error) = await CallAsync(q.CustomerId, "mutate", new { mutateOperations = operations }, ct);
        if (made is not { } r) return (null, error);
        string? IdOf(string result) => r.TryGetProperty("mutateOperationResponses", out var all)
            ? all.EnumerateArray().Where(x => x.TryGetProperty(result, out _)).Select(x => Text(x.GetProperty(result), "resourceName")?.Split('/')[^1]).FirstOrDefault()
            : null;
        if (IdOf("campaignResult") is not { } campaignId || IdOf("adGroupResult") is not { } groupId) return (null, "Google did not say which campaign it made. Check Google Ads before trying again.");

        if (await SetStatusAsync(q.CustomerId, campaignId, "ENABLED", ct) is { } on)
        {
            var off = await StopAsync(q.CustomerId, campaignId, ct);
            return (null, "Switching the campaign on: " + on + (off is null ? "" : $" It could not be confirmed as paused either: check campaign {campaignId} in Google Ads now."));
        }
        return (new GoogleCampaignIds(campaignId, groupId), null);
    }

    private async Task<(List<string>? Targets, string? Error)> CountryTargetsAsync(string customerId, IReadOnlyList<string> countries, CancellationToken ct)
    {
        // the codes are checked here because they are written into the query
        if (countries.Count == 0 || countries.Any(c => c.Length != 2 || !c.All(char.IsAsciiLetterUpper))) return (null, "Give two-letter country codes.");
        var list = string.Join(", ", countries.Select(c => $"'{c}'"));
        var (j, e) = await CallAsync(customerId, "search", new { query = $"SELECT geo_target_constant.resource_name, geo_target_constant.country_code FROM geo_target_constant WHERE geo_target_constant.country_code IN ({list}) AND geo_target_constant.target_type = 'Country' AND geo_target_constant.status = 'ENABLED'" }, ct);
        if (j is not { } r) return (null, e);
        var found = Rows(r).Select(x => x.GetProperty("geoTargetConstant")).ToList();
        // a country that is silently dropped would widen or move the targeting, so every one must be found
        var missing = countries.Where(c => found.All(f => Text(f, "countryCode") != c)).ToList();
        return missing.Count > 0 ? (null, "Google does not know " + string.Join(", ", missing)) : (found.Select(f => Text(f, "resourceName")!).ToList(), null);
    }

    public async Task<(GoogleCampaignResult? Result, string? Error)> GetResultAsync(string customerId, string campaignId, CancellationToken ct)
    {
        if (!long.TryParse(campaignId, CultureInfo.InvariantCulture, out var id)) return (null, "Not a Google campaign number.");
        var (j, e) = await CallAsync(customerId, "search", new { query = $"SELECT metrics.cost_micros, metrics.impressions, metrics.clicks, metrics.conversions FROM campaign WHERE campaign.id = {id}" }, ct);
        if (j is not { } r) return (null, e);
        if (Rows(r) is not [var row, ..] || !row.TryGetProperty("metrics", out var m)) return (new GoogleCampaignResult(0, 0, 0, 0), null);
        // whole numbers arrive as strings, fractions as numbers
        decimal N(string name) => !m.TryGetProperty(name, out var v) ? 0 : v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : decimal.TryParse(v.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var x) ? x : 0;
        return (new GoogleCampaignResult((long)Math.Round(N("costMicros") / 10_000m), (long)N("impressions"), (long)N("clicks"), (long)Math.Round(N("conversions"))), null);
    }

    public Task<string?> StopAsync(string customerId, string campaignId, CancellationToken ct) => SetStatusAsync(customerId, campaignId, "PAUSED", ct);

    private async Task<string?> SetStatusAsync(string customerId, string campaignId, string status, CancellationToken ct)
    {
        var (j, e) = await CallAsync(customerId, "mutate", new { mutateOperations = new[] { new { campaignOperation = new {
            update = new { resourceName = $"customers/{customerId}/campaigns/{campaignId}", status }, updateMask = "status",
        } } } }, ct);
        return j is null ? e : null;
    }
}
