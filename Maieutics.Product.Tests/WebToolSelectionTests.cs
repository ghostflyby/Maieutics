using Maieutics.Web;
using Microsoft.Extensions.AI;

namespace Maieutics.Product.Tests;

public sealed class WebToolSelectionTests
{
    [Fact]
    public void HostedFetchKeepsOnlyOneLocalSearchAndNoLocalFetch()
    {
        var search = Function("web_search");
        var fetch = Function("web_fetch");
        var tools = WebToolSelection.Compose([search, Function("web_search"), fetch], false, [fetch], true);
        Assert.Same(search, Assert.Single(tools));
    }

    [Fact]
    public void HostedSearchSuppressesLocalSearchAndFetch()
    {
        var localSearch = Function("web_search");
        var fetch = Function("web_fetch");

        var selected = WebToolSelection.Compose([localSearch], hostedSearch: true, [fetch]);

        Assert.Empty(selected);
        Assert.True(WebToolSelection.HasHostedSearch(["Shell", "WebSearch"]));
    }

    [Fact]
    public void MissingHostedSearchKeepsAProducerSuppliedSearchAndAddsFetch()
    {
        var localSearch = Function("web_search");
        var fetch = Function("web_fetch");

        var selected = WebToolSelection.Compose([localSearch], hostedSearch: false, [fetch]);

        Assert.Equal(["web_search", "web_fetch"], selected.Select(static tool => tool.Name));
        Assert.False(WebToolSelection.HasHostedSearch(["Shell"]));
    }

    [Fact]
    public void MissingHostedSearchWithoutASearchProducerExposesNoSearchStub()
    {
        var fetch = Function("web_fetch");

        var selected = WebToolSelection.Compose([], hostedSearch: false, [fetch]);

        Assert.Equal(["web_fetch"], selected.Select(static tool => tool.Name));
        Assert.DoesNotContain(selected, static tool => tool.Name == "web_search");
    }

    [Fact]
    public void ExistingFetchFromAnotherProducerIsNotDuplicated()
    {
        var producerFetch = Function("web_fetch");
        var builtInFetch = Function("web_fetch");

        var selected = WebToolSelection.Compose([producerFetch], hostedSearch: false, [builtInFetch]);

        Assert.Same(producerFetch, Assert.Single(selected));
    }

    private static AIFunction Function(string name) =>
        AIFunctionFactory.Create(static () => "ok", name);
}
