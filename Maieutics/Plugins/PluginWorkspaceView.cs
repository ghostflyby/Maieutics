using Maieutics.Agent;
using Maieutics.Control;
using Maieutics.Mcp;
using Maieutics.Plugins.Contributions;
using Maieutics.Processes;
using Maieutics.Prompts;
using Microsoft.Extensions.AI;

namespace Maieutics.Plugins;

/// <summary>Workspace-scoped projection over <see cref="PluginHostManager" />: binds one
/// canonical <c>workspaceRoot</c> (or <see langword="null" /> for host-only BuiltIn/User scope)
/// so every plugin snapshot, hook capture, MCP query, and surface read enforces the same
/// enablement and workspace isolation boundary.</summary>
internal readonly struct PluginWorkspaceView(PluginHostManager host, string? workspaceRoot)
{
    internal string? WorkspaceRoot { get; } = workspaceRoot;

    internal bool IsContributionsEnabled => host.IsContributionsEnabled(WorkspaceRoot);

    internal IReadOnlyList<AIFunction> SnapshotPluginTools() =>
        host.SnapshotPluginTools(WorkspaceRoot);

    internal AgentLifecycleHook? CaptureAgentHooks() =>
        host.CaptureAgentHooks(WorkspaceRoot);

    internal AgentToolPreInvokeHook? CaptureToolPreInvokeHook() =>
        host.CaptureToolPreInvokeHook(WorkspaceRoot);

    internal AgentTurnStopHook? CaptureTurnStopHook() =>
        host.CaptureTurnStopHook(WorkspaceRoot);

    internal AgentToolPostInvokeTransformHook? CaptureToolPostInvokeTransformHook() =>
        host.CaptureToolPostInvokeTransformHook(WorkspaceRoot);

    internal IReadOnlyList<PluginHostManager.Provider> Providers(string point) =>
        host.Providers(point, WorkspaceRoot);

    internal PluginHostManager.Provider? FindCommand(string text) =>
        host.FindCommand(text, WorkspaceRoot);

    internal IReadOnlyList<PluginPromptTemplateInfo> SnapshotPromptTemplates() =>
        host.SnapshotPromptTemplates(WorkspaceRoot);

    internal IReadOnlyList<PluginSubagentProfile> SnapshotSubagentProfiles() =>
        host.SnapshotSubagentProfiles(WorkspaceRoot);

    internal SandboxRoots[] SnapshotSandboxProfiles() =>
        host.SnapshotSandboxProfiles(WorkspaceRoot);

    internal IReadOnlyList<string> GetInstructionSurfacePatterns() =>
        host.GetInstructionSurfacePatterns(WorkspaceRoot);

    internal bool IsBuiltInPluginAvailable(string pluginId) =>
        host.IsBuiltInPluginAvailable(pluginId, WorkspaceRoot);

    internal IReadOnlyCollection<string> ActiveExtensionPoints() =>
        host.ActiveExtensionPoints(WorkspaceRoot);

    internal IReadOnlyList<SystemPromptProviderDescriptor> DescribeProviders() =>
        host.DescribeProviders(WorkspaceRoot);

    internal IReadOnlyList<PluginHostManager.PluginSurfaceInfo> GetPluginSurfaces(PluginHttpGatewayPayload? gateway) =>
        host.GetPluginSurfaces(gateway, WorkspaceRoot);

    internal PluginHostManager.PluginSurfaceInfo? TryGetPluginSurface(
        PluginHttpGatewayPayload? gateway,
        string pluginId) =>
        host.TryGetPluginSurface(gateway, pluginId, WorkspaceRoot);

    internal bool IsPluginEndpointAccessible(string pluginId) =>
        host.IsPluginEndpointAccessible(pluginId, WorkspaceRoot);

    internal IReadOnlyList<PluginApprovalInfo> ListPluginApprovals() =>
        host.ListPluginApprovals(WorkspaceRoot);

    internal PluginHostStatus GetStatus() =>
        host.GetStatus(WorkspaceRoot);

    internal Task EnsureDynamicMcpWorkspaceAsync(CancellationToken cancellationToken) =>
        host.EnsureDynamicMcpWorkspaceAsync(WorkspaceRoot, cancellationToken);

    internal Task<IReadOnlyList<McpServerGeneration.McpServerLease>> AcquireDynamicMcpLeasesAsync(
        CancellationToken cancellationToken) =>
        host.AcquireDynamicMcpLeasesAsync(WorkspaceRoot, cancellationToken);

    internal IReadOnlyList<MaieuticsMcpServerInfo> GetDynamicMcpServerInfos() =>
        host.GetDynamicMcpServerInfos(WorkspaceRoot);

    internal IReadOnlyList<McpServerGeneration> SnapshotDynamicMcpGenerations() =>
        host.SnapshotDynamicMcpGenerations(WorkspaceRoot);
}
