using Maieutics.Agent;
using Maieutics.Execution;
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
internal sealed class McpResourceCatalogSource(
    PluginHostManager pluginHosts,
    SessionWorkspaceRouter workspaces) : IMcpResourceCatalogSource
{
    public IReadOnlyList<McpResourceServerAccess> GetResourceServers() =>
        GetResourceServers(sessionId: null);

    public IReadOnlyList<McpResourceServerAccess> GetResourceServers(AgentSessionId? sessionId)
    {
        var workspaceRoot = sessionId is { } addressed
            ? workspaces.TryGetWorkspaceRoot(addressed)
            : workspaces.Registry.FixedWorkspace?.RootPath;
        return pluginHosts.SnapshotDynamicMcpGenerations(workspaceRoot)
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
    public IReadOnlyList<McpPromptServerAccess> GetPromptServers() =>
        GetPromptServers(workspaceRoot: null);

    public IReadOnlyList<McpPromptServerAccess> GetPromptServers(string? workspaceRoot)
    {
        return pluginHosts.SnapshotDynamicMcpGenerations(workspaceRoot)
            .Select(static generation => new McpPromptServerAccess(
                generation.Id,
                generation.GetPromptCatalog(),
                generation))
            .ToArray();
    }
}
