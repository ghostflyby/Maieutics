using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Compatibility;
using Maieutics.Control;
using Maieutics.Execution;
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

        internal AgentToolPresentationHook? CaptureToolPresentationHook() =>
            ActiveHost.CaptureToolPresentationHookCore(WorkspaceRoot);

        internal IReadOnlyList<ActiveToolPresenter> SnapshotToolPresenters() =>
            ActiveHost.SnapshotToolPresentersCore(WorkspaceRoot);

        internal IReadOnlyList<ActiveArtifactPresenter> SnapshotArtifactPresenters() =>
            ActiveHost.SnapshotArtifactPresentersCore(WorkspaceRoot);

        internal Task<ExtensionCallOutcome> InvokeToolPresenterAsync(
            ActiveToolPresenter presenter, JsonElement request, CancellationToken cancellationToken) =>
            ActiveHost.InvokeToolPresenterCore(presenter, request, cancellationToken);

        internal Task<ExtensionCallOutcome> InvokeArtifactPresenterAsync(
            ActiveArtifactPresenter presenter, JsonElement request, CancellationToken cancellationToken) =>
            ActiveHost.InvokeArtifactPresenterCore(presenter, request, cancellationToken);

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

        internal WorkspaceCompatibilityAssetSet LoadWorkspaceCompatibilityAssets() =>
            WorkspaceCompatibilityAssets.Load(
                WorkspaceRoot,
                root._runtimeConfiguration?.CompatibilityOptions ?? new MaieuticsCompatibilityOptions());

        internal IReadOnlyList<PluginSubagentProfile> SnapshotSubagentProfiles() =>
            ActiveHost.SnapshotSubagentProfilesCore(WorkspaceRoot);

        internal IReadOnlyList<PluginSubagentProfile> SnapshotWorkspaceSubagentProfiles() =>
            LoadWorkspaceCompatibilityAssets().Descriptors
                .SelectMany(descriptor => descriptor.Extensions
                    .Where(static entry => entry.Kind == SubagentProfileContributionKind.ExtensionKind)
                    .Select(entry => new PluginSubagentProfile(
                        descriptor.Id,
                        false,
                        SubagentProfileContributionKind.Parse(entry.Data))))
                .ToArray();

        internal SandboxRoots[] SnapshotSandboxProfiles(IReadOnlyList<string>? projectRoots = null) =>
            ActiveHost.SnapshotSandboxProfilesCore(WorkspaceRoot, projectRoots);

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

        internal async Task<PluginComponentSource?> GetComponentSourceAsync(
            string pluginId,
            string componentName,
            CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return await host.GetComponentSourceCoreAsync(pluginId, componentName, cancellationToken)
                .ConfigureAwait(false);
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

        internal async Task<FrontendActorRelayTarget?> ResolveFrontendActorTargetAsync(
            string pluginId,
            string endpointName,
            CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return await host.ResolveOwnFrontendActorTargetAsync(
                pluginId, endpointName, WorkspaceRoot, cancellationToken).ConfigureAwait(false);
        }

        internal async Task<PluginPageLease?> AcquirePluginPageLeaseAsync(
            string pluginId,
            CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return host.AcquireOwnPluginPageLease(pluginId, WorkspaceRoot);
        }

        internal async Task<string?> GetApprovedFingerprintAsync(
            string pluginId,
            CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return host.GetOwnApprovedFingerprint(pluginId, WorkspaceRoot);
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
            AppendWorkspaceHooks(ActiveHost.ListPluginApprovalsCore(WorkspaceRoot));

        private IReadOnlyList<PluginApprovalInfo> AppendWorkspaceHooks(IReadOnlyList<PluginApprovalInfo> plugins)
        {
            if (root.WorkspaceHooksApprovalInfo(WorkspaceRoot) is not { } workspaceHooks) return plugins;
            return [.. plugins.Where(plugin => plugin.PluginId != workspaceHooks.PluginId), workspaceHooks];
        }

        internal IReadOnlyList<PluginRecommendation> GetPluginRecommendations()
        {
            var assets = LoadWorkspaceCompatibilityAssets();
            if (assets.Recommendations.Count == 0) return [];
            var approvals = ListPluginApprovals();
            var locked = root.ReadInstalledPluginLock().Plugins;
            var workspaceRoot = WorkspaceRoot;
            return assets.Recommendations
                .Select(recommendation =>
                {
                    var candidateId = recommendation.PluginId ?? recommendation.Name;
                    if (!locked.TryGetValue(candidateId, out var entry))
                        entry = locked.Values.FirstOrDefault(candidate =>
                            RecommendationSourceMatches(candidate, recommendation, workspaceRoot) &&
                            RecommendationRefMatches(candidate, recommendation.Ref));
                    if (entry is null ||
                        !RecommendationSourceMatches(entry, recommendation, workspaceRoot) ||
                        !RecommendationRefMatches(entry, recommendation.Ref))
                        return recommendation with { Installed = false, Approved = false };
                    var info = approvals.FirstOrDefault(item =>
                        string.Equals(item.PluginId, entry.PluginId, StringComparison.Ordinal) &&
                        item.Scope != PluginScope.Workspace);
                    return recommendation with
                    {
                        Installed = info is not null,
                        Approved = info?.State is PluginApprovalState.Approved or PluginApprovalState.BuiltIn
                    };
                })
                .ToArray();
        }

        private static bool RecommendationSourceMatches(
            CompatibilityLockedPlugin entry,
            PluginRecommendation recommendation,
            string? workspaceRoot)
        {
            if (string.Equals(entry.SourceUri, recommendation.Source, StringComparison.OrdinalIgnoreCase))
                return true;
            try
            {
                var entryPath = entry.SourceUri.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
                                Uri.TryCreate(entry.SourceUri, UriKind.Absolute, out var entryUri)
                    ? Path.GetFullPath(entryUri.LocalPath)
                    : Path.IsPathRooted(entry.SourceUri)
                        ? Path.GetFullPath(entry.SourceUri)
                        : null;
                var recommendationPath = Path.IsPathRooted(recommendation.Source)
                    ? Path.GetFullPath(recommendation.Source)
                    : !string.IsNullOrWhiteSpace(workspaceRoot) &&
                      recommendation.Source.StartsWith('.')
                        ? Path.GetFullPath(Path.Combine(workspaceRoot, recommendation.Source))
                        : null;
                return entryPath is not null && recommendationPath is not null &&
                       WorkspacePaths.Equals(entryPath, recommendationPath);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or
                PathTooLongException or UriFormatException)
            {
                return false;
            }
        }

        private static bool RecommendationRefMatches(CompatibilityLockedPlugin entry, string? requestedRef)
        {
            if (string.IsNullOrWhiteSpace(requestedRef)) return true;
            return (!string.IsNullOrWhiteSpace(entry.PinnedRef) &&
                    string.Equals(entry.PinnedRef, requestedRef, StringComparison.Ordinal)) ||
                   (!string.IsNullOrWhiteSpace(entry.ResolvedCommit) &&
                    entry.ResolvedCommit.StartsWith(requestedRef, StringComparison.OrdinalIgnoreCase));
        }

        internal async Task<IReadOnlyList<PluginApprovalInfo>> ListPluginApprovalsAsync(CancellationToken cancellationToken)
        {
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return AppendWorkspaceHooks(host.ListPluginApprovalsCore(WorkspaceRoot));
        }

        internal PluginDeclarationReview? ReviewDeclaration(string pluginId) =>
            string.Equals(pluginId, WorkspaceCompatibilityAssets.ClaudeWorkspaceHooksPluginId, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(WorkspaceRoot)
                ? root.WorkspaceHooksReview(WorkspaceRoot)
                : ActiveHost.ReviewOwnDeclaration(pluginId);

        internal async Task<PluginDeclarationReview?> ReviewDeclarationAsync(
            string pluginId,
            CancellationToken cancellationToken)
        {
            if (string.Equals(pluginId, WorkspaceCompatibilityAssets.ClaudeWorkspaceHooksPluginId, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(WorkspaceRoot))
                return root.WorkspaceHooksReview(WorkspaceRoot);
            var host = await EnsureHostReadyAsync(cancellationToken).ConfigureAwait(false);
            return host.ReviewOwnDeclaration(pluginId);
        }

        internal Task<string> ApproveAsync(
            string pluginId,
            CancellationToken cancellationToken,
            string? reviewedFingerprint = null) =>
            string.Equals(pluginId, WorkspaceCompatibilityAssets.ClaudeWorkspaceHooksPluginId, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(WorkspaceRoot)
                ? Task.FromResult(root.ApproveWorkspaceHooks(WorkspaceRoot, reviewedFingerprint))
                : root.ApproveForWorkspaceAsync(pluginId, WorkspaceRoot, cancellationToken, reviewedFingerprint);

        internal Task<string> RevokeAsync(
            string pluginId,
            CancellationToken cancellationToken) =>
            string.Equals(pluginId, WorkspaceCompatibilityAssets.ClaudeWorkspaceHooksPluginId, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(WorkspaceRoot)
                ? Task.FromResult(root.RevokeWorkspaceHooks(WorkspaceRoot))
                : root.RevokeForWorkspaceAsync(pluginId, WorkspaceRoot, cancellationToken);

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
