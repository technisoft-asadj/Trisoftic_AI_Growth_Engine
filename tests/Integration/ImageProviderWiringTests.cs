using Microsoft.Extensions.DependencyInjection;
using TriSoftic.GrowthEngine.Modules.Ai;

namespace TriSoftic.GrowthEngine.Tests.Integration;

/// <summary>Both picture services are really registered in the app, so the setting that picks one can find it.</summary>
[Collection("host")]
public sealed class ImageProviderWiringTests(TestHost host)
{
    [Fact]
    public void Bedrock_and_the_OpenAI_compatible_picture_services_are_both_registered()
    {
        using var scope = host.Services.CreateScope();
        var names = scope.ServiceProvider.GetServices<IImageProvider>().Select(p => p.Name).Order().ToList();
        Assert.Equal(["Bedrock", "OpenAi"], names);
    }
}
