using System.Net;
using Microsoft.Extensions.Configuration;
using TriSoftic.GrowthEngine.Modules.Publishing;

namespace TriSoftic.GrowthEngine.Tests.Unit;

/// <summary>What is actually sent to Meta for a boost: the total is capped by the ad set's lifetime budget.</summary>
public sealed class MetaMarketingApiTests
{
    private sealed class Recorder : HttpMessageHandler, IHttpClientFactory
    {
        public List<(string Path, string Form)> Calls { get; } = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request.RequestUri!.AbsolutePath, Uri.UnescapeDataString((await request.Content!.ReadAsStringAsync(ct)).Replace('+', ' '))));
            var answer = request.RequestUri.AbsolutePath.EndsWith("/adimages") ? """{"images":{"bytes":{"hash":"h1"}}}""" : """{"id":"1"}""";
            return new(HttpStatusCode.OK) { Content = new StringContent(answer) };
        }
    }

    [Fact]
    public async Task A_campaign_asks_for_link_clicks_on_Android_with_a_lifetime_budget_and_switches_on_last()
    {
        var meta = new Recorder();
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Boost:Meta:AccessToken"] = "t" }).Build();
        var now = DateTimeOffset.UtcNow;
        var ad = new CampaignCreative(1, "Play Ludo", "Pass one phone around and play.", "Free with ads", "https://play.google.com/store/apps/details?id=a.b", [1, 2, 3]);
        var (ids, error) = await new MetaMarketingApi(meta, cfg).CreateCampaignAsync(new CampaignRequest("12345", "9", "77", "n", 210000, now, now.AddDays(7), ["PK"], "INSTALL_MOBILE_APP", [ad], new MetaApp("555", "http://play.google.com/store/apps/details?id=com.example.game")), default);

        Assert.Null(error); Assert.Equal("1", ids!.AdIds[1]);
        Assert.Contains("objective=OUTCOME_APP_PROMOTION", meta.Calls[0].Form); Assert.Contains("status=PAUSED", meta.Calls[0].Form);
        var adSet = meta.Calls[1].Form;
        Assert.Contains("lifetime_budget=210000", adSet); Assert.Contains("optimization_goal=LINK_CLICKS", adSet); Assert.Contains("\"user_os\":[\"Android\"]", adSet); Assert.Contains("status=PAUSED", adSet);
        var creative = meta.Calls.Single(c => c.Path.EndsWith("/adcreatives")).Form;
        Assert.Contains("\"image_hash\":\"h1\"", creative); Assert.Contains("\"instagram_user_id\":\"77\"", creative); Assert.Contains("INSTALL_MOBILE_APP", creative);
        Assert.Contains("\"application_id\":\"555\"", adSet);
        Assert.Contains("status=ACTIVE", meta.Calls[^1].Form);   // the campaign is switched on only after everything exists
    }

    [Fact]
    public async Task A_small_boost_is_capped_by_a_lifetime_budget_and_no_campaign_spend_cap_is_sent()
    {
        var meta = new Recorder();
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Boost:Meta:AccessToken"] = "t" }).Build();
        var now = DateTimeOffset.UtcNow;
        var (ids, error) = await new MetaMarketingApi(meta, cfg).CreateBoostAsync(new BoostRequest("12345", "9", "9_8", "n", 300, 600, now, now.AddDays(2), ["US"]), default);

        Assert.Null(error); Assert.NotNull(ids);
        var campaign = meta.Calls[0].Form; var adSet = meta.Calls[1].Form;
        Assert.DoesNotContain("spend_cap", campaign);
        Assert.Contains("is_adset_budget_sharing_enabled=false", campaign);
        Assert.Contains("lifetime_budget=600", adSet);
        Assert.DoesNotContain("daily_budget", adSet);
        Assert.Contains("end_time=", adSet);
        Assert.Contains("\"advantage_audience\":0", adSet);
        Assert.Contains("billing_event=IMPRESSIONS", adSet);
        Assert.Contains("optimization_goal=POST_ENGAGEMENT", adSet);
    }
}
