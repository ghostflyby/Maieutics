using Maieutics.Frontend;

namespace Maieutics.Product.Tests;

public sealed class SearchTextProjectorTests
{
    [Fact(Timeout = 60_000)]
    public async Task MissingRendererUsesUnavailableSourceFallback()
    {
        var projector = new SearchTextProjector();
        var result = await projector.ProjectAsync(["Hello **world**"],
            TestContext.Current.CancellationToken);
        var projection = Assert.Single(result);
        Assert.Equal("Hello **world**", projection.Text);
        Assert.Equal(SearchTextProjectionQuality.Unavailable, projection.Quality);
    }
}
