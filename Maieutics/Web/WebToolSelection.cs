using Microsoft.Extensions.AI;

namespace Maieutics.Web;

/// <summary>
///     Chooses the web surface a run exposes. Hosted web search is authoritative when the
///     endpoint provides it: a local <c>web_search</c> function from a plugin or MCP server is
///     suppressed so the model never sees two tools with the same name and the provider's
///     search is never duplicated. Without hosted search, the local <c>web_fetch</c> reader
///     joins the run and any producer-supplied <c>web_search</c> remains visible exactly while
///     that producer is available. No search stub is synthesized when neither source exists.
/// </summary>
internal static class WebToolSelection
{
    internal const string FetchToolName = "web_fetch";
    internal const string SearchToolName = "web_search";
    internal const string HostedSearchCapability = "WebSearch";

    internal static bool HasHostedSearch(IEnumerable<string> hostedCapabilities)
    {
        ArgumentNullException.ThrowIfNull(hostedCapabilities);
        return hostedCapabilities.Contains(HostedSearchCapability, StringComparer.OrdinalIgnoreCase);
    }

    internal static IReadOnlyList<AIFunction> Compose(
        IEnumerable<AIFunction> tools,
        bool hostedSearch,
        IEnumerable<AIFunction>? fetchTools, bool hostedFetch = false)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var selected = new List<AIFunction>();
        var searchAdded = hostedSearch;
        var fetchAdded = hostedFetch;
        foreach (var tool in tools)
        {
            if (tool.Name == SearchToolName)
            {
                if (searchAdded) continue;
                searchAdded = true;
            }
            if (tool.Name == FetchToolName)
            {
                if (fetchAdded) continue;
                fetchAdded = true;
            }
            selected.Add(tool);
        }

        if (hostedSearch || fetchAdded) return selected;
        if (fetchTools is not null) selected.AddRange(fetchTools);
        return selected;
    }
}
