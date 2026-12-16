using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using TriSoftic.GrowthEngine.Modules.Publishing;
using Xunit;

namespace TriSoftic.GrowthEngine.Tests.Unit;

/// <summary>What is actually sent to Google, checked against a stand-in for its server.</summary>
public sealed class GoogleAdsTests
{
    private sealed class Server(Func<string, string, (HttpStatusCode, string)> answer) : HttpMessageHandler, IHttpClientFactory
    {
        public List<(string Url, string Body)> Calls { get; } = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString(); var body = await request.Content!.ReadAsStringAsync(ct);
            Calls.Add((url, body));
            var (status, json) = url.Contains("oauth2") ? (HttpStatusCode.OK, """{"access_token":"at"}""") : answer(url, body);
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static GoogleAdsApi Api(Server server) => new(server, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["GoogleAds:ClientId"] = "id", ["GoogleAds:ClientSecret"] = "secret", ["GoogleAds:RefreshToken"] = "refresh",
    }).Build());

    private static GoogleCampaignRequest Request(params string[] countries) => new("1234567890", "Ludo installs", "com.test.ludo", 30000,
        new DateOnly(2026, 12, 17), new DateOnly(2026, 12, 23), countries, ["Play Ludo", "Ludo on one phone"], ["Pass one phone around and play."]);

    private const string Geo = """{"results":[{"geoTargetConstant":{"resourceName":"geoTargetConstants/2586","countryCode":"PK"}}]}""";
    private const string Made = """{"mutateOperationResponses":[{"campaignBudgetResult":{"resourceName":"customers/1234567890/campaignBudgets/1"}},{"campaignResult":{"resourceName":"customers/1234567890/campaigns/55"}},{"adGroupResult":{"resourceName":"customers/1234567890/adGroups/66"}}]}""";

    [Fact]
    public async Task Created_paused_in_one_request_then_switched_on()
    {
        var server = new Server((url, body) => (HttpStatusCode.OK, url.EndsWith(":search") ? Geo : Made));
        var (ids, error) = await Api(server).CreateAppCampaignAsync(Request("PK"), default);
        Assert.Null(error); Assert.Equal(new GoogleCampaignIds("55", "66"), ids);

        var mutates = server.Calls.Where(c => c.Url == "https://googleads.googleapis.com/v26/customers/1234567890/googleAds:mutate").ToList();
        Assert.Equal(2, mutates.Count);
        var ops = JsonDocument.Parse(mutates[0].Body).RootElement.GetProperty("mutateOperations").EnumerateArray().ToList();
        var budget = ops[0].GetProperty("campaignBudgetOperation").GetProperty("create");
        Assert.Equal("300000000", budget.GetProperty("amountMicros").GetString()); Assert.False(budget.GetProperty("explicitlyShared").GetBoolean());
        var campaign = ops[1].GetProperty("campaignOperation").GetProperty("create");
        Assert.Equal("PAUSED", campaign.GetProperty("status").GetString());
        Assert.Equal("com.test.ludo", campaign.GetProperty("appCampaignSetting").GetProperty("appId").GetString());
        Assert.Equal("2026-12-23 23:59:59", campaign.GetProperty("endDateTime").GetString());
        Assert.Contains("geoTargetConstants/2586", mutates[0].Body);
        Assert.Contains("\"ENABLED\"", mutates[1].Body);
    }

    [Fact]
    public async Task A_country_Google_does_not_return_stops_everything()
    {
        var server = new Server((_, _) => (HttpStatusCode.OK, Geo));
        var (ids, error) = await Api(server).CreateAppCampaignAsync(Request("PK", "AE"), default);
        Assert.Null(ids); Assert.Contains("AE", error);
        Assert.DoesNotContain(server.Calls, c => c.Url.EndsWith(":mutate"));
    }

    [Fact]
    public async Task The_reason_Google_gives_is_passed_on_and_figures_are_read_in_cents()
    {
        var refusal = new Server((_, _) => (HttpStatusCode.BadRequest, """{"error":{"message":"Request contains an invalid argument.","details":[{"errors":[{"message":"The customer has no billing."}]}]}}"""));
        Assert.Equal("The customer has no billing.", (await Api(refusal).GetAccountAsync("1234567890", default)).Error);

        var figures = new Server((_, _) => (HttpStatusCode.OK, """{"results":[{"metrics":{"costMicros":"12340000","impressions":"900","clicks":"40","conversions":6.0}}]}"""));
        Assert.Equal(new GoogleCampaignResult(1234, 900, 40, 6), (await Api(figures).GetResultAsync("1234567890", "55", default)).Result);
    }

    [Theory]
    [InlineData("123-456-7890", "1234567890")]
    [InlineData("12345", "")]
    public void Customer_ids_are_ten_digits(string raw, string expected) => Assert.Equal(expected, GoogleAdsApi.CleanCustomerId(raw));
}
