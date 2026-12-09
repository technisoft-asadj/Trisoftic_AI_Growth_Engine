using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TriSoftic.GrowthEngine.Modules.Ai;

namespace TriSoftic.GrowthEngine.Tests.Integration;

/// <summary>The AI module really registers both picture services, so the setting that picks one can find it. (The test host swaps in a fake, so the module's own registrations are read here.)</summary>
public sealed class ImageProviderWiringTests
{
    [Fact]
    public void The_AI_module_registers_the_Bedrock_and_the_OpenAI_compatible_picture_services()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Default"] = "Host=localhost;Database=x" }).Build();
        var services = new ServiceCollection().AddAiModule(cfg);
        var types = services.Where(d => d.ServiceType == typeof(IImageProvider)).Select(d => d.ImplementationType).ToList();
        Assert.Contains(typeof(BedrockStabilityProvider), types);
        Assert.Contains(typeof(OpenAiImageProvider), types);
    }
}
