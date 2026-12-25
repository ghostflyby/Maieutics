using Maieutics.Agent;

namespace Maieutics.Mcp;

internal interface IMaieuticsMcpController
{
    IReadOnlyList<MaieuticsMcpServerInfo> GetMcpServers(string? workspaceRoot = null);

    /// <summary>Re-runs plugin MCP discovery and reconnects every server. Returns whether the
    /// refresh applied; false when no plugin host serves MCP in this process.</summary>
    Task<bool> ReloadMcpServersAsync(CancellationToken cancellationToken);
}

/// <summary>Supplies the active caller's workspace root path to MCP servers that were granted
/// the roots capability (ADR 0029), validated per invocation so a shared server never leaks
/// another workspace's root.</summary>
internal interface IMcpWorkspaceRootsSource
{
    /// <summary>Gets the fixed single-workspace root path, or null in multi-workspace hosts.</summary>
    string? GetRootPath();

    /// <summary>Gets the workspace root currently bound to <paramref name="sessionId" />, or null
    /// when unbound.</summary>
    string? GetRootPath(AgentSessionId sessionId) => GetRootPath();

    /// <summary>Resolves and validates the workspace root for an MCP call attributed to
    /// <paramref name="sessionId" />. Throws <see cref="InvalidOperationException" /> when the
    /// session's bound workspace is unavailable.</summary>
    string? ResolveRequiredRootPath(AgentSessionId sessionId) => GetRootPath(sessionId);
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
