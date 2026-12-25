namespace Maieutics.Mcp;

internal interface IMaieuticsMcpController
{
    IReadOnlyList<MaieuticsMcpServerInfo> GetMcpServers(string? workspaceRoot = null);

    /// <summary>Re-runs plugin MCP discovery and reconnects every server. Returns whether the
    /// refresh applied; false when no plugin host serves MCP in this process.</summary>
    Task<bool> ReloadMcpServersAsync(CancellationToken cancellationToken);
}

/// <summary>Supplies the workspace root path exposed to one MCP client connection granted the
/// roots capability (ADR 0029): one fixed root per workspace-bound connection.</summary>
internal interface IMcpWorkspaceRootsSource
{
    /// <summary>Gets the workspace root path exposed by this MCP connection, or null when no
    /// workspace root applies.</summary>
    string? GetRootPath();
}

/// <summary>Constant single-root source bound to one per-workspace MCP connection.</summary>
internal sealed class FixedMcpWorkspaceRootsSource(string rootPath) : IMcpWorkspaceRootsSource
{
    public string? GetRootPath() => rootPath;
}

internal sealed record MaieuticsMcpServerInfo(
    string Id,
    string Transport,
    MaieuticsMcpServerState State,
    TimeSpan? NextReconnectDelay,
    IReadOnlyList<MaieuticsMcpToolInfo> Tools);

internal sealed record MaieuticsMcpToolInfo(
    string RemoteName,
    string ExposedName,
    bool Available);

internal enum MaieuticsMcpServerState
{
    Connected,
    Degraded,
    Reconnecting
}
