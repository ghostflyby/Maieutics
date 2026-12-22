namespace Maieutics.Frontend;

internal enum SearchTextProjectionQuality
{
    Exact,
    SourceFallback,
    Unavailable,
}

internal sealed record SearchTextProjection(string Text, SearchTextProjectionQuality Quality);

internal enum SearchMatchMode
{
    Projected,
    Source,
}

internal interface ISearchTextProjector
{
    Task<SearchTextProjection[]> ProjectAsync(IReadOnlyList<string> sources,
        CancellationToken cancellationToken);
}
