namespace Maieutics.Frontend;

internal enum SearchTextProjectionQuality
{
    Exact,
    SourceFallback,
    Unavailable,
}

internal sealed record SearchTextProjection(string Text, SearchTextProjectionQuality Quality);

internal interface ISearchTextProjector
{
    Task<SearchTextProjection[]> ProjectAsync(IReadOnlyList<string> sources,
        CancellationToken cancellationToken);
}
