using Maieutics.Providers;
using Microsoft.Extensions.AI;

namespace Maieutics.Product.Tests;

public sealed class HostedToolCatalogTests
{
    [Fact]
    public void ExecutionFetchAndFileSearchRequireBothProfileAndEndpoint()
    {
        var settings = new ChatClientProfileSettings(EnableWebFetch: true,
            EnableCodeInterpreter: true, FileSearchVectorStoreId: "vs_fixture");
        Assert.Empty(HostedToolCatalog.Create([], settings));
        var tools = HostedToolCatalog.Create(
            ["WebFetch", "CodeInterpreter", "FileSearch", "webfetch", "FileSearch"], settings);
        Assert.Collection(tools,
            tool => Assert.IsType<HostedWebFetchTool>(tool),
            tool => Assert.IsType<HostedCodeInterpreterTool>(tool),
            tool => Assert.IsType<HostedFileSearchTool>(tool));
    }

    [Fact]
    public void OnlySearchIsEnabledWithoutProfileOptIns()
    {
        var tools = HostedToolCatalog.Create(["ApplyPatch", "WebSearch", "CodeInterpreter", "Shell"]);

        var item = Assert.Single(tools);
        Assert.IsType<HostedWebSearchTool>(item);
    }

    [Fact]
    public void CatalogIsEmptyForNoCapabilities() =>
        Assert.Empty(HostedToolCatalog.Create([]));

    [Fact]
    public void CatalogDeduplicatesRepeatedCapabilityNames()
    {
        var tools = HostedToolCatalog.Create(["WebSearch", "websearch"]);

        Assert.Single(tools);
    }
}
