using System.Net;
using Microsoft.Extensions.Options;
using TriSoftic.GrowthEngine.Modules.Ai;

namespace TriSoftic.GrowthEngine.Tests.Unit;

/// <summary>Pictures from an OpenAI-compatible service: the right address and fields, a supported shape, and the picture read back.</summary>
public sealed class OpenAiImageProviderTests
{
    private sealed class Recorder : HttpMessageHandler, IHttpClientFactory
    {
        public string? Url, Body;
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Url = request.RequestUri!.ToString(); Body = await request.Content!.ReadAsStringAsync(ct);
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"b64_json":"AQID","media_type":"image/png"}],"usage":{"cost":0.03}}""") };
        }
    }

    private static OpenAiImageProvider Provider(Recorder http, string? model = "qwen/qwen-image-3")
        => new(http, Options.Create(new AiOptions { OpenAi = new ProviderOptions { ApiKey = "k", BaseUrl = "https://openrouter.ai/api", Models = new() { ["Draft"] = "m" } }, Images = new ImageOptions { OpenAiModel = model } }));

    [Fact]
    public async Task Asks_the_images_endpoint_for_the_configured_model_and_reads_the_picture()
    {
        var http = new Recorder(); var p = Provider(http);
        Assert.True(p.IsConfigured);
        var r = await p.GenerateAsync(new ImageProviderRequest("a board", "text, people", "21:9"), default);
        Assert.Equal("https://openrouter.ai/api/v1/images", http.Url);
        Assert.Contains("\"model\":\"qwen/qwen-image-3\"", http.Body);
        Assert.Contains("\"aspect_ratio\":\"16:9\"", http.Body);   // 21:9 is not offered
        Assert.Contains("Avoid: text, people.", http.Body);
        Assert.Equal([1, 2, 3], r.Bytes);
        Assert.Equal("image/png", r.ContentType);
    }

    [Fact]
    public void Is_not_set_up_without_a_picture_model()
        => Assert.False(Provider(new Recorder(), model: null).IsConfigured);
}
