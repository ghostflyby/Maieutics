namespace Maieutics.Frontend;

internal sealed class SearchTextProjector : ISearchTextProjector
{
    private readonly FrontendOutputRenderer? renderer;

    public SearchTextProjector(FrontendOutputRenderer renderer) => this.renderer = renderer;

    internal SearchTextProjector()
    {
    }
    private const int ProjectionCacheCharacters = 1_000_000;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SearchTextProjection> _cache = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private int _characters;

    public async Task<SearchTextProjection[]> ProjectAsync(IReadOnlyList<string> sources,
        CancellationToken cancellationToken)
    {
        if (sources.Count == 0) return [];
        var result = new SearchTextProjection[sources.Count];
        var missing = new List<string>();
        var positions = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        lock (_gate)
        {
            for (var index = 0; index < sources.Count; index++)
            {
                var source = sources[index];
                if (_cache.TryGetValue(source, out var cached))
                {
                    result[index] = cached;
                    continue;
                }
                if (!positions.TryGetValue(source, out var found))
                {
                    found = [];
                    positions[source] = found;
                    missing.Add(source);
                }
                found.Add(index);
            }
        }
        if (missing.Count == 0) return result;
        SearchTextProjection[] projected;
        if (renderer is null)
        {
            projected = missing.Select(text => new SearchTextProjection(text,
                SearchTextProjectionQuality.Unavailable)).ToArray();
        }
        else
        {
            try
            {
                projected = await renderer.ProjectSearchTextAsync(missing, cancellationToken)
                    .ConfigureAwait(false);
                if (projected.Length != missing.Count)
                    throw new FrontendFailureException("render_unavailable",
                        "The output renderer returned an incomplete Markdown projection.");
            }
            catch (FrontendFailureException)
            {
                projected = missing.Select(text => new SearchTextProjection(text,
                    SearchTextProjectionQuality.Unavailable)).ToArray();
            }
        }
        for (var index = 0; index < missing.Count; index++)
        {
            var source = missing[index];
            var projection = projected[index];
            foreach (var position in positions[source]) result[position] = projection;
            if (projection.Quality == SearchTextProjectionQuality.Exact) Cache(source, projection);
        }
        return result;
    }

    private void Cache(string source, SearchTextProjection projection)
    {
        var size = source.Length + projection.Text.Length;
        if (size > ProjectionCacheCharacters) return;
        lock (_gate)
        {
            if (_cache.ContainsKey(source)) return;
            while (_characters + size > ProjectionCacheCharacters &&
                _order.TryDequeue(out var oldest))
            {
                if (_cache.Remove(oldest, out var oldProjection))
                    _characters -= oldest.Length + oldProjection.Text.Length;
            }
            _cache[source] = projection;
            _order.Enqueue(source);
            _characters += size;
        }
    }
}
