using System.Collections.Frozen;
using System.Collections.Immutable;
using Maieutics.Agent;
using Maieutics.Mcp;
using Microsoft.Extensions.AI;

namespace Maieutics.Prompts;

/// <summary>Immutable per-run input to prompt composition. Host-only state stays in
/// <see cref="HostState" /> and is never serialized to a Deno worker.</summary>
internal sealed record PromptComposeContext(
    AgentSessionId? SessionId,
    AgentRunKind RunKind,
    string? WorkspaceRoot,
    ImmutableArray<AIFunction> Tools,
    IReadOnlySet<string> ToolNames,
    IReadOnlySet<string> McpServers,
    IReadOnlySet<string> ActiveExtensionPoints,
    AgentModelCapabilities Capabilities,
    IReadOnlySet<string> CapabilityNames,
    AgentOutputTarget? OutputTarget,
    string? TaskInstructions,
    IReadOnlyDictionary<string, object?> HostState,
    IReadOnlyCollection<string>? WorkspaceFilePaths = null)
{
    internal static PromptComposeContext Create(
        AgentPromptComposeRequest request,
        string? workspaceRoot,
        IReadOnlySet<string>? activeExtensionPoints = null,
        IReadOnlyDictionary<string, object?>? hostState = null,
        IReadOnlyCollection<string>? workspaceFilePaths = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var tools = request.Tools.ToImmutableArray();
        return new PromptComposeContext(
            request.SessionId,
            request.RunKind,
            workspaceRoot,
            tools,
            tools.Select(static tool => tool.Name).ToFrozenSet(StringComparer.Ordinal),
            tools.OfType<IMcpServerTool>()
                .Select(static tool => tool.ServerId)
                .ToFrozenSet(StringComparer.Ordinal),
            activeExtensionPoints ?? FrozenSet<string>.Empty,
            request.Capabilities,
            PromptCapabilityNames.From(request.Capabilities),
            request.OutputTarget,
            request.TaskInstructions,
            hostState ?? ImmutableDictionary<string, object?>.Empty,
            workspaceFilePaths ?? PathGlobMatcher.EnumerateWorkspacePathsIfRulesPresent(workspaceRoot));
    }
}

internal static class PromptHostStateKeys
{
    internal const string SessionTitle = "session-title";
}
