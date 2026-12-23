using Maieutics.Plugins;

namespace Maieutics.Mcp;

/// <summary>Projects live MCP server, resource, and prompt snapshots directly from the
/// active plugin host.</summary>
internal sealed class McpRuntimeState(PluginHostManager pluginHosts)
    : IMaieuticsMcpController, IMcpResourceCatalogSource, IMcpPromptServerSource
{
    public Task<bool> ReloadMcpServersAsync(CancellationToken cancellationToken) =>
        pluginHosts.RefreshDynamicMcpAsync(cancellationToken);

    public IReadOnlyList<MaieuticsMcpServerInfo> GetMcpServers() =>
        pluginHosts.GetDynamicMcpServerInfos();

    public IReadOnlyList<McpResourceServerAccess> GetResourceServers()
    {
        return pluginHosts.SnapshotDynamicMcpGenerations()
            .Select(static generation => new McpResourceServerAccess(
                generation.Id,
                generation.GetResourceCatalog(),
                generation))
            .ToArray();
    }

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
