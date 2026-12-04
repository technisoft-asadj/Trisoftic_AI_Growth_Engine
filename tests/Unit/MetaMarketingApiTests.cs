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
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"id":"1"}""") };
        }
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
    }
}
