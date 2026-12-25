using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Plugins;

namespace Maieutics.Mcp;

/// <summary>Controls and inspects dynamic MCP servers hosted by the active plugin host.</summary>
internal sealed class McpController(PluginHostManager pluginHosts) : IMaieuticsMcpController
{
    public Task<bool> ReloadMcpServersAsync(CancellationToken cancellationToken) =>
        pluginHosts.RefreshDynamicMcpAsync(cancellationToken);

    public IReadOnlyList<MaieuticsMcpServerInfo> GetMcpServers(string? workspaceRoot = null) =>
        pluginHosts.ForWorkspace(workspaceRoot).GetDynamicMcpServerInfos();
}

/// <summary>Projects live MCP resource catalogs from the active plugin host.</summary>
internal sealed class McpResourceCatalogSource(
    PluginHostManager pluginHosts,
    SessionWorkspaceRouter workspaces) : IMcpResourceCatalogSource
{
    public async ValueTask EnsureWorkspaceAsync(AgentSessionId? sessionId, CancellationToken cancellationToken)
    {
        string? workspaceRoot;
        if (sessionId is { } addressed)
        {
            try
            {
                workspaceRoot = workspaces.TryResolveValidatedWorkspaceRoot(addressed);
            }
            catch (InvalidOperationException exception)
            {
                throw new ResourceException("workspace_unavailable", exception.Message);
            }
        }
        else
        {
            workspaceRoot = workspaces.TryResolve(null)?.RootPath;
        }

        await pluginHosts.ForWorkspace(workspaceRoot).EnsureDynamicMcpWorkspaceAsync(cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<McpResourceServerAccess> GetResourceServers(AgentSessionId? sessionId = null)
    {
        var workspaceRoot = sessionId is { } addressed
            ? workspaces.TryGetWorkspaceRoot(addressed)
            : workspaces.TryResolve(null)?.RootPath;
        return pluginHosts.ForWorkspace(workspaceRoot).SnapshotDynamicMcpGenerations()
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
    public IReadOnlyList<McpPromptServerAccess> GetPromptServers(string? workspaceRoot = null)
    {
        return pluginHosts.ForWorkspace(workspaceRoot).SnapshotDynamicMcpGenerations()
            .Select(static generation => new McpPromptServerAccess(
                generation.Id,
                generation.GetPromptCatalog(),
                generation))
            .ToArray();
    }
}
