using Maieutics.Agent;
using Maieutics.Control;
using Maieutics.Mcp;
using Maieutics.Plugins.Contributions;
using Microsoft.Extensions.AI;

namespace Maieutics.Plugins;

internal sealed partial class PluginHostManager
{
    /// <summary>Workspace-scoped projection over <see cref="PluginHostManager" />: binds one
    /// canonical <c>workspaceRoot</c> (or <see langword="null" /> for host-only BuiltIn/User scope)
    /// so every plugin snapshot, hook capture, MCP query, and surface read enforces the same
    /// enablement and workspace isolation boundary.</summary>
    internal readonly struct WorkspaceView(PluginHostManager host, string? workspaceRoot)
    {
        internal string? WorkspaceRoot { get; } = workspaceRoot;

        internal Task EnsureReadyAsync(CancellationToken cancellationToken) =>
            host.EnsureWorkspaceHostReadyAsync(WorkspaceRoot, cancellationToken);

        internal bool IsContributionsEnabled => host.IsContributionsEnabledCore(WorkspaceRoot);

        internal IReadOnlyList<AIFunction> SnapshotPluginTools() =>
            host.SnapshotPluginToolsCore(WorkspaceRoot);

        internal AgentLifecycleHook? CaptureAgentHooks() =>
            host.CaptureAgentHooksCore(WorkspaceRoot);

        internal AgentToolPreInvokeHook? CaptureToolPreInvokeHook() =>
            host.CaptureToolPreInvokeHookCore(WorkspaceRoot);

        internal AgentTurnStopHook? CaptureTurnStopHook() =>
            host.CaptureTurnStopHookCore(WorkspaceRoot);

        internal AgentToolPostInvokeTransformHook? CaptureToolPostInvokeTransformHook() =>
            host.CaptureToolPostInvokeTransformHookCore(WorkspaceRoot);

        internal IReadOnlyList<Provider> Providers(string point) =>
            host.ProvidersCore(point, WorkspaceRoot);

        internal Provider? FindCommand(string text) =>
            host.FindCommandCore(text, WorkspaceRoot);

        internal IReadOnlyList<PluginPromptTemplateInfo> SnapshotPromptTemplates() =>
            host.SnapshotPromptTemplatesCore(WorkspaceRoot);

        internal IReadOnlyList<PluginSubagentProfile> SnapshotSubagentProfiles() =>
            host.SnapshotSubagentProfilesCore(WorkspaceRoot);

        internal SandboxRoots[] SnapshotSandboxProfiles() =>
            host.SnapshotSandboxProfilesCore(WorkspaceRoot);

        internal IReadOnlyList<string> GetInstructionSurfacePatterns() =>
            host.GetInstructionSurfacePatternsCore(WorkspaceRoot);

        internal bool IsBuiltInPluginAvailable(string pluginId) =>
            host.IsBuiltInPluginAvailableCore(pluginId, WorkspaceRoot);

        internal IReadOnlyCollection<string> ActiveExtensionPoints() =>
            host.ActiveExtensionPointsCore(WorkspaceRoot);

        internal IReadOnlyList<SystemPromptProviderDescriptor> DescribeProviders() =>
            host.DescribeProvidersCore(WorkspaceRoot);

        internal IReadOnlyList<PluginSurfaceInfo> GetPluginSurfaces(PluginHttpGatewayPayload? gateway) =>
            host.GetPluginSurfacesCore(gateway, WorkspaceRoot);

        internal PluginSurfaceInfo? TryGetPluginSurface(
            PluginHttpGatewayPayload? gateway,
            string pluginId) =>
            host.TryGetPluginSurfaceCore(gateway, pluginId, WorkspaceRoot);

        internal bool IsPluginEndpointAccessible(string pluginId) =>
            host.IsPluginEndpointAccessibleCore(pluginId, WorkspaceRoot);

        internal IReadOnlyList<PluginApprovalInfo> ListPluginApprovals() =>
            host.ListPluginApprovalsCore(WorkspaceRoot);

        internal PluginHostStatus GetStatus() =>
            host.GetStatusCore(WorkspaceRoot);

        internal Task EnsureDynamicMcpWorkspaceAsync(CancellationToken cancellationToken) =>
            host.EnsureDynamicMcpWorkspaceCoreAsync(WorkspaceRoot, cancellationToken);

        internal Task<IReadOnlyList<McpServerGeneration.McpServerLease>> AcquireDynamicMcpLeasesAsync(
            CancellationToken cancellationToken) =>
            host.AcquireDynamicMcpLeasesCoreAsync(WorkspaceRoot, cancellationToken);

        internal IReadOnlyList<MaieuticsMcpServerInfo> GetDynamicMcpServerInfos() =>
            host.GetDynamicMcpServerInfosCore(WorkspaceRoot);

        internal IReadOnlyList<McpServerGeneration> SnapshotDynamicMcpGenerations() =>
            host.SnapshotDynamicMcpGenerationsCore(WorkspaceRoot);
    }
}
