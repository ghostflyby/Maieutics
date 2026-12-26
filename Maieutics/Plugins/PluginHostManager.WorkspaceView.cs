using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Control;
using Maieutics.Mcp;
using Maieutics.Plugins.Contributions;
using Microsoft.Extensions.AI;

namespace Maieutics.Plugins;

internal sealed partial class PluginHostManager
{
    /// <summary>Single workspace-scoped facade over <see cref="PluginHostManager" />: binds one
    /// canonical <c>workspaceRoot</c> (or <see langword="null" /> for host-only BuiltIn/User scope)
    /// and routes both synchronous snapshots (pure O(1) lookup against the active host) and
    /// asynchronous lifecycle/invocation operations (lazily materializing and awaiting workspace
    /// overlay host readiness internally).</summary>
    internal readonly struct WorkspaceView(PluginHostManager root, string? workspaceRoot)
    {
        private PluginHostManager ActiveHost => root.TryGetActiveOverlay(WorkspaceRoot);

        internal string? WorkspaceRoot { get; } = workspaceRoot;

        private Task<PluginHostManager> EnsureHostReadyAsync(CancellationToken cancellationToken) =>
            root.EnsureWorkspaceHostReadyAsync(WorkspaceRoot, cancellationToken);

        internal Task EnsureReadyAsync(CancellationToken cancellationToken) =>
            EnsureHostReadyAsync(cancellationToken);

        internal async Task EnsureSkillsReadyAsync(CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            await host.WaitForInitialRegistryAsync(cancellationToken).ConfigureAwait(false);
            await host.ContributionsIdle.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        internal long GenerationEpoch => root.GenerationEpoch;

        internal bool IsContributionsEnabled => ActiveHost.IsContributionsEnabledCore(WorkspaceRoot);

        internal void SetContributionsEnabled(bool enabled) =>
            root.SetContributionsEnabled(enabled, WorkspaceRoot);

        internal IReadOnlyList<AIFunction> SnapshotPluginTools() =>
            ActiveHost.SnapshotPluginToolsCore(WorkspaceRoot);

        internal AgentLifecycleHook? CaptureAgentHooks() =>
            ActiveHost.CaptureAgentHooksCore(WorkspaceRoot);

        internal AgentToolPreInvokeHook? CaptureToolPreInvokeHook() =>
            ActiveHost.CaptureToolPreInvokeHookCore(WorkspaceRoot);

        internal AgentTurnStopHook? CaptureTurnStopHook() =>
            ActiveHost.CaptureTurnStopHookCore(WorkspaceRoot);

        internal AgentToolPostInvokeTransformHook? CaptureToolPostInvokeTransformHook() =>
            ActiveHost.CaptureToolPostInvokeTransformHookCore(WorkspaceRoot);

        internal IReadOnlyList<Provider> Providers(string point) =>
            ActiveHost.ProvidersCore(point, WorkspaceRoot);

        internal async Task<IReadOnlyList<Provider>> ProvidersAsync(string point, CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return host.ProvidersCore(point, WorkspaceRoot);
        }

        internal Provider? FindCommand(string text) =>
            ActiveHost.FindCommandCore(text, WorkspaceRoot);

        internal async Task<Provider?> FindCommandAsync(string text, CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return host.FindCommandCore(text, WorkspaceRoot);
        }

        internal IReadOnlyList<PluginPromptTemplateInfo> SnapshotPromptTemplates() =>
            ActiveHost.SnapshotPromptTemplatesCore(WorkspaceRoot);

        internal IReadOnlyList<PluginSubagentProfile> SnapshotSubagentProfiles() =>
            ActiveHost.SnapshotSubagentProfilesCore(WorkspaceRoot);

        internal SandboxRoots[] SnapshotSandboxProfiles() =>
            ActiveHost.SnapshotSandboxProfilesCore(WorkspaceRoot);

        internal IReadOnlyList<string> GetInstructionSurfacePatterns() =>
            ActiveHost.GetInstructionSurfacePatternsCore(WorkspaceRoot);

        internal bool IsBuiltInPluginAvailable(string pluginId) =>
            ActiveHost.IsBuiltInPluginAvailableCore(pluginId, WorkspaceRoot);

        internal IReadOnlyCollection<string> ActiveExtensionPoints() =>
            ActiveHost.ActiveExtensionPointsCore(WorkspaceRoot);

        internal IReadOnlyList<SystemPromptProviderDescriptor> DescribeProviders() =>
            ActiveHost.DescribeProvidersCore(WorkspaceRoot);

        internal PluginHttpGatewayPayload? GetHttpGateway() =>
            ActiveHost.GetOwnHttpGateway(WorkspaceRoot);

        internal IReadOnlyList<PluginSurfaceInfo> GetPluginSurfaces(PluginHttpGatewayPayload? gateway) =>
            ActiveHost.GetPluginSurfacesCore(gateway, WorkspaceRoot);

        internal async Task<IReadOnlyList<PluginSurfaceInfo>> GetPluginSurfacesAsync(CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return host.GetPluginSurfacesCore(host.GetOwnHttpGateway(WorkspaceRoot), WorkspaceRoot);
        }

        internal PluginSurfaceInfo? TryGetPluginSurface(
            PluginHttpGatewayPayload? gateway,
            string pluginId) =>
            ActiveHost.TryGetPluginSurfaceCore(gateway, pluginId, WorkspaceRoot);

        internal async Task<PluginSurfaceInfo?> TryGetPluginSurfaceAsync(
            string pluginId,
            CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return host.TryGetPluginSurfaceCore(host.GetOwnHttpGateway(WorkspaceRoot), pluginId, WorkspaceRoot);
        }

        internal bool IsPluginEndpointAccessible(string pluginId) =>
            ActiveHost.IsPluginEndpointAccessibleCore(pluginId, WorkspaceRoot);

        internal async Task<bool> IsPluginEndpointAccessibleAsync(string pluginId, CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return host.IsPluginEndpointAccessibleCore(pluginId, WorkspaceRoot);
        }

        internal async Task<PluginViewContext?> GetViewContextAsync(string pluginId, CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return host.GetOwnViewContext(pluginId, WorkspaceRoot);
        }

        internal PluginUiFormDefinition? GetUiFormTemplate(string pluginId) =>
            ActiveHost.GetOwnUiFormTemplate(pluginId, WorkspaceRoot);

        internal async Task<PluginUiFormDefinition?> GetUiFormTemplateAsync(
            string pluginId,
            CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return host.GetOwnUiFormTemplate(pluginId, WorkspaceRoot);
        }

        internal async Task<PluginSsrFragmentSource?> GetSsrFragmentAsync(
            string pluginId,
            string fragmentName,
            CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return await host.GetOwnSsrFragmentAsync(pluginId, fragmentName, cancellationToken).ConfigureAwait(false);
        }

        internal async Task<PluginSsrFragmentGrant?> AcquireSsrFragmentGrantAsync(
            string pluginId,
            string fragmentName,
            CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return await host.AcquireOwnSsrFragmentGrantAsync(pluginId, fragmentName, cancellationToken)
                .ConfigureAwait(false);
        }

        internal async Task<ActorCallOutcome> InvokeActorAsync(
            string grantToken,
            string renderId,
            string routePluginId,
            string specifier,
            string actor,
            string method,
            int argumentCount,
            byte[] argumentsGraph,
            CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return await host.InvokeOwnActorAsync(
                grantToken, renderId, routePluginId, specifier, actor, method, argumentCount, argumentsGraph,
                cancellationToken).ConfigureAwait(false);
        }

        internal Task<JsonElement?> InvokeProviderAsync(
            Provider provider,
            PluginProviderRequest request,
            CancellationToken cancellationToken) =>
            root.InvokeProviderAsync(provider, request, cancellationToken, WorkspaceRoot);

        internal async Task InvokeUiEventAsync(
            string pluginId,
            JsonElement request,
            CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            var exportName = host.FindUiEventExport(pluginId);
            if (exportName is null) return;
            await host.InvokeExtensionPointAsync(
                pluginId,
                exportName,
                ReplExtensionPointName.UiEvent,
                request,
                cancellationToken).ConfigureAwait(false);
        }

        internal (JsonElement? Schema, JsonElement? Settings) DescribePluginSettings(string pluginId) =>
            ActiveHost.DescribeOwnPluginSettings(pluginId, WorkspaceRoot);

        internal IReadOnlyList<PluginApprovalInfo> ListPluginApprovals() =>
            ActiveHost.ListPluginApprovalsCore(WorkspaceRoot);

        internal async Task<IReadOnlyList<PluginApprovalInfo>> ListPluginApprovalsAsync(CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return host.ListPluginApprovalsCore(WorkspaceRoot);
        }

        internal PluginDeclarationReview? ReviewDeclaration(string pluginId) =>
            ActiveHost.ReviewOwnDeclaration(pluginId);

        internal async Task<PluginDeclarationReview?> ReviewDeclarationAsync(
            string pluginId,
            CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return host.ReviewOwnDeclaration(pluginId);
        }

        internal Task<string> ApproveAsync(
            string pluginId,
            CancellationToken cancellationToken,
            string? reviewedFingerprint = null) =>
            root.ApproveForWorkspaceAsync(pluginId, WorkspaceRoot, cancellationToken, reviewedFingerprint);

        internal Task<string> RevokeAsync(
            string pluginId,
            CancellationToken cancellationToken) =>
            root.RevokeForWorkspaceAsync(pluginId, WorkspaceRoot, cancellationToken);

        internal PluginHostStatus GetStatus() =>
            ActiveHost.GetStatusCore(WorkspaceRoot);

        internal async Task EnsureDynamicMcpWorkspaceAsync(CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            await host.EnsureDynamicMcpWorkspaceCoreAsync(WorkspaceRoot, cancellationToken).ConfigureAwait(false);
        }

        internal async Task<IReadOnlyList<McpServerGeneration.McpServerLease>> AcquireDynamicMcpLeasesAsync(
            CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return await host.AcquireDynamicMcpLeasesCoreAsync(WorkspaceRoot, cancellationToken).ConfigureAwait(false);
        }

        internal IReadOnlyList<MaieuticsMcpServerInfo> GetDynamicMcpServerInfos() =>
            ActiveHost.GetDynamicMcpServerInfosCore(WorkspaceRoot);

        internal IReadOnlyList<McpServerGeneration> SnapshotDynamicMcpGenerations() =>
            ActiveHost.SnapshotDynamicMcpGenerationsCore(WorkspaceRoot);
    }
}
