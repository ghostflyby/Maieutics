namespace Maieutics.Mcp;

internal interface IMaieuticsMcpController
{
    IReadOnlyList<MaieuticsMcpServerInfo> GetMcpServers();

    /// <summary>Re-runs plugin MCP discovery and reconnects every server. Returns whether the
    /// refresh applied; false when no plugin host serves MCP in this process.</summary>
    Task<bool> ReloadMcpServersAsync(CancellationToken cancellationToken);
}

/// <summary>Supplies registered workspace root paths to MCP servers that were granted the
/// roots capability (ADR 0029), read live on every server query.</summary>
internal interface IMcpWorkspaceRootsSource
{
    /// <summary>Gets the primary workspace root path, or null when no workspace is open.</summary>
    string? GetRootPath();

    /// <summary>Gets all known workspace root paths.</summary>
    IReadOnlyList<string> GetRootPaths() =>
        GetRootPath() is { Length: > 0 } single ? [single] : [];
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
