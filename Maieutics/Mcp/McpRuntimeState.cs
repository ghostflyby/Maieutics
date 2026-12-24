using Maieutics.Plugins;

namespace Maieutics.Mcp;

/// <summary>Controls and inspects dynamic MCP servers hosted by the active plugin host.</summary>
internal sealed class McpController(PluginHostManager pluginHosts) : IMaieuticsMcpController
{
    public Task<bool> ReloadMcpServersAsync(CancellationToken cancellationToken) =>
        pluginHosts.RefreshDynamicMcpAsync(cancellationToken);

    public IReadOnlyList<MaieuticsMcpServerInfo> GetMcpServers() =>
        pluginHosts.GetDynamicMcpServerInfos();
}

/// <summary>Projects live MCP resource catalogs from the active plugin host.</summary>
internal sealed class McpResourceCatalogSource(PluginHostManager pluginHosts) : IMcpResourceCatalogSource
{
    public IReadOnlyList<McpResourceServerAccess> GetResourceServers()
    {
        return pluginHosts.SnapshotDynamicMcpGenerations()
            .Select(static generation => new McpResourceServerAccess(
                generation.Id,
                generation.GetResourceCatalog(),
                generation))
            .ToArray();
    }
}

/// <summary>Projects live MCP prompt catalogs from the active plugin host.</summary>
internal sealed class McpPromptServerSource(PluginHostManager pluginHosts) : IMcpPromptServerSource
{
    public IReadOnlyList<McpPromptServerAccess> GetPromptServers()
    {
        return pluginHosts.SnapshotDynamicMcpGenerations()
            .Select(static generation => new McpPromptServerAccess(
                generation.Id,
                generation.GetPromptCatalog(),
                generation))
            .ToArray();
    }
}
