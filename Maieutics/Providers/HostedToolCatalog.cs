using Microsoft.Extensions.AI;

namespace Maieutics.Providers;

internal sealed class HostedWebFetchTool : AITool
{
    public override string Name => "web_fetch";
}

/// <summary>Builds the hosted declarations supported by the endpoint and enabled by the profile.</summary>
internal static class HostedToolCatalog
{
    internal static IReadOnlyList<AITool> Create(
        IEnumerable<string> capabilityNames, ChatClientProfileSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(capabilityNames);
        var tools = new List<AITool>();
        foreach (var name in capabilityNames.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            switch (name.ToUpperInvariant())
            {
                case "WEBSEARCH":
                    tools.Add(new HostedWebSearchTool());
                    break;
                case "WEBFETCH" when settings?.EnableWebFetch == true:
                    tools.Add(new HostedWebFetchTool());
                    break;
                case "CODEINTERPRETER" when settings?.EnableCodeInterpreter == true:
                    tools.Add(new HostedCodeInterpreterTool());
                    break;
                case "FILESEARCH" when settings?.FileSearchVectorStoreId is { Length: > 0 } store:
                    tools.Add(new HostedFileSearchTool { Inputs = [new HostedVectorStoreContent(store)] });
                    break;
            }
        }

        return tools;
    }
}
