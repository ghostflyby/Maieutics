using Maieutics.Plugins;

namespace Maieutics.Mcp;

/// <summary>Owns the live MCP server, resource, and prompt snapshots projected from the
/// active plugin host. Exists independently of the configuration reload object so the
/// resource provider injects it directly; before the plugin host binds, every projection
/// is empty.</summary>
internal sealed class McpRuntimeState : IMaieuticsMcpController, IMcpResourceCatalogSource, IMcpPromptServerSource
{
    private readonly Lock _gate = new();
    private PluginHostManager? _pluginHosts;

    internal void Bind(PluginHostManager pluginHosts)
    {
        ArgumentNullException.ThrowIfNull(pluginHosts);
        lock (_gate)
        {
            if (_pluginHosts is { } existing && !ReferenceEquals(existing, pluginHosts))
                throw new InvalidOperationException(
                    "The MCP runtime state is already bound to a different plugin host manager.");

            Volatile.Write(ref _pluginHosts, pluginHosts);
        }
    }

    public Task<bool> ReloadMcpServersAsync(CancellationToken cancellationToken) =>
        Volatile.Read(ref _pluginHosts)?.RefreshDynamicMcpAsync(cancellationToken) ??
        Task.FromResult(false);

    public IReadOnlyList<MaieuticsMcpServerInfo> GetMcpServers()
    {
        return Volatile.Read(ref _pluginHosts)?.GetDynamicMcpServerInfos() ?? [];
    }

    public IReadOnlyList<McpResourceServerAccess> GetResourceServers()
    {
        return Volatile.Read(ref _pluginHosts)?.SnapshotDynamicMcpGenerations()
            .Select(static generation => new McpResourceServerAccess(
                generation.Id,
                generation.GetResourceCatalog(),
                generation))
            .ToArray() ?? [];
    }

    public IReadOnlyList<McpPromptServerAccess> GetPromptServers()
    {
        return Volatile.Read(ref _pluginHosts)?.SnapshotDynamicMcpGenerations()
            .Select(static generation => new McpPromptServerAccess(
                generation.Id,
                generation.GetPromptCatalog(),
                generation))
            .ToArray() ?? [];
    }
}
