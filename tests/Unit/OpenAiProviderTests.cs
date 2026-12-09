using System.Net;
using Microsoft.Extensions.Options;
using TriSoftic.GrowthEngine.Modules.Ai;

namespace TriSoftic.GrowthEngine.Tests.Unit;

/// <summary>An OpenAI-compatible service (OpenRouter) is reached at its own address, and only asked to skip hidden reasoning when configured to.</summary>
public sealed class OpenAiProviderTests
{
    private sealed class Recorder : HttpMessageHandler, IHttpClientFactory
    {
        public string? Url, Body;
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Url = request.RequestUri!.ToString(); Body = await request.Content!.ReadAsStringAsync(ct);
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"choices":[{"finish_reason":"stop","message":{"content":"{}"}}],"usage":{"prompt_tokens":3,"completion_tokens":2}}""") };
        }
    }

    private static async Task<Recorder> RunAsync(bool noReasoning)
    {
        var http = new Recorder();
        var o = new AiOptions { OpenAi = new ProviderOptions { ApiKey = "k", BaseUrl = "https://openrouter.ai/api", NoReasoning = noReasoning, Models = new() { ["Draft"] = "qwen/qwen3.7-plus" } } };
        var r = await new OpenAiProvider(http, Options.Create(o)).CompleteAsync("qwen/qwen3.7-plus", "s", "u", 100, default);
        Assert.Equal("{}", r.Text);
        return http;
    }

    [Fact]
    public async Task Goes_to_the_configured_address_and_asks_for_no_reasoning_only_when_told_to()
    {
        var on = await RunAsync(true);
        Assert.Equal("https://openrouter.ai/api/v1/chat/completions", on.Url);
        Assert.Contains("\"reasoning\":{\"enabled\":false}", on.Body);
        Assert.DoesNotContain("reasoning", (await RunAsync(false)).Body);
    }
}
