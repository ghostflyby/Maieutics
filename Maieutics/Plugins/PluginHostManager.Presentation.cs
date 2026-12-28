using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.Control;
using Maieutics.Plugins.Contributions;
using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins;

internal sealed record ToolPresenterInvokeRequest(
    string ToolName,
    JsonElement Arguments,
    JsonElement Result,
    string SessionId,
    string CallId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ToolPresenterInvokeRequest))]
internal sealed partial class ToolPresenterInvokeJsonContext : JsonSerializerContext;

internal sealed record ActiveToolPresenter(
    string PluginId,
    PluginDescriptor Descriptor,
    PluginToolPresenterDescriptor Presenter);

internal sealed record ActiveArtifactPresenter(
    string PluginId,
    PluginDescriptor Descriptor,
    PluginArtifactPresenterDescriptor Presenter);

internal sealed partial class PluginHostManager
{
    internal static readonly TimeSpan PresentationInvokeTimeout = TimeSpan.FromSeconds(2);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _presenterDiagnosticsWarned = new(StringComparer.Ordinal);

    internal IReadOnlyList<ActiveToolPresenter> SnapshotToolPresenters() =>
        ForWorkspace(null).SnapshotToolPresenters();

    internal IReadOnlyList<ActiveToolPresenter> SnapshotToolPresenters(string? workspaceRoot) =>
        ForWorkspace(workspaceRoot).SnapshotToolPresenters();

    internal IReadOnlyList<ActiveToolPresenter> SnapshotToolPresentersCore(string? workspaceRoot)
    {
        if (!IsContributionsEnabledCore(workspaceRoot ?? _overlayWorkspaceRoot)) return [];
        lock (_gate)
        {
            List<ActiveToolPresenter> result = [];
            foreach (var descriptor in _descriptors)
            {
                if (!IsDescriptorScopedToWorkspace(descriptor, workspaceRoot) ||
                    !IsPluginActiveLock(descriptor.Id) ||
                    _approvals.StateLock(descriptor.Id) is not (PluginApprovalState.Approved or PluginApprovalState.BuiltIn))
                    continue;
                foreach (var presenter in descriptor.ToolPresenters)
                {
                    if (!descriptor.ContentAccess.CanReadToolContent)
                    {
                        var wildcard = presenter.Tools.Any(static pattern =>
                            pattern.Contains('*') || pattern.Contains('?'));
                        var coordinator = _toolCoordinator;
                        var hasToolExports = coordinator?.HasToolExports(descriptor.Id) == true;
                        var known = coordinator?.HasDefinitionsForPlugin(descriptor.Id) == true;
                        var onlyOwn = known && presenter.Tools.All(pattern =>
                            coordinator?.HasOwnToolMatching(descriptor.Id, [pattern]) == true);
                        if (wildcard || !hasToolExports || known && !onlyOwn)
                        {
                            if (_presenterDiagnosticsWarned.TryAdd($"{descriptor.Id}/{presenter.Name}", 0))
                                _logger.LogWarning(
                                    "ToolPresenter '{Presenter}' in plugin '{PluginId}' requires inspections.contentReadAll to read external tool results; the presenter is inactive.",
                                    presenter.Name, descriptor.Id);
                            continue;
                        }
                    }
                    result.Add(new ActiveToolPresenter(descriptor.Id, descriptor, presenter));
                }
            }
            return result.OrderBy(item => item.PluginId, StringComparer.Ordinal)
                .ThenBy(item => item.Presenter.Name, StringComparer.Ordinal)
                .ToArray();
        }
    }

    internal IReadOnlyList<ActiveArtifactPresenter> SnapshotArtifactPresenters() =>
        ForWorkspace(null).SnapshotArtifactPresenters();

    internal IReadOnlyList<ActiveArtifactPresenter> SnapshotArtifactPresenters(string? workspaceRoot) =>
        ForWorkspace(workspaceRoot).SnapshotArtifactPresenters();

    internal string? TryResolveSessionWorkspaceRoot(AgentSessionId sessionId) =>
        _sessionWorkspaceRootResolver?.Invoke(sessionId);

    internal IReadOnlyList<ActiveArtifactPresenter> SnapshotArtifactPresentersCore(string? workspaceRoot)
    {
        if (!IsContributionsEnabledCore(workspaceRoot ?? _overlayWorkspaceRoot)) return [];
        lock (_gate)
        {
            List<ActiveArtifactPresenter> result = [];
            foreach (var descriptor in _descriptors)
            {
                if (!IsDescriptorScopedToWorkspace(descriptor, workspaceRoot) ||
                    !IsPluginActiveLock(descriptor.Id) ||
                    _approvals.StateLock(descriptor.Id) is not (PluginApprovalState.Approved or PluginApprovalState.BuiltIn) ||
                    !descriptor.ContentAccess.CanReadAssistantOutput)
                    continue;
                foreach (var presenter in descriptor.ArtifactPresenters)
                    result.Add(new ActiveArtifactPresenter(descriptor.Id, descriptor, presenter));
            }
            return result.OrderBy(item => item.PluginId, StringComparer.Ordinal)
                .ThenBy(item => item.Presenter.Name, StringComparer.Ordinal)
                .ToArray();
        }
    }

    internal Task<ExtensionCallOutcome> InvokeToolPresenterAsync(
        ActiveToolPresenter presenter,
        JsonElement request,
        string? workspaceRoot,
        CancellationToken cancellationToken) =>
        ForWorkspace(workspaceRoot).InvokeToolPresenterAsync(presenter, request, cancellationToken);

    internal Task<ExtensionCallOutcome> InvokeArtifactPresenterAsync(
        ActiveArtifactPresenter presenter,
        JsonElement request,
        string? workspaceRoot,
        CancellationToken cancellationToken) =>
        ForWorkspace(workspaceRoot).InvokeArtifactPresenterAsync(presenter, request, cancellationToken);

    private Task<ExtensionCallOutcome> InvokeToolPresenterCore(
        ActiveToolPresenter presenter,
        JsonElement request,
        CancellationToken cancellationToken) =>
        presenter.Presenter.Provider is { } provider
            ? InvokeExtensionPointAsync(
                presenter.PluginId,
                provider,
                ReplExtensionPointName.ToolPresenter,
                request,
                cancellationToken,
                PresentationInvokeTimeout)
            : Task.FromResult(ExtensionCallOutcome.Error(
                "tool_presenter_unavailable", "The tool presenter has no worker provider."));

    private Task<ExtensionCallOutcome> InvokeArtifactPresenterCore(
        ActiveArtifactPresenter presenter,
        JsonElement request,
        CancellationToken cancellationToken) =>
        presenter.Presenter.Provider is { } provider
            ? InvokeExtensionPointAsync(
                presenter.PluginId,
                provider,
                ReplExtensionPointName.ArtifactPresenter,
                request,
                cancellationToken,
                PresentationInvokeTimeout)
            : Task.FromResult(ExtensionCallOutcome.Error(
                "artifact_presenter_unavailable", "The artifact presenter has no worker provider."));

    internal bool IsActiveComponentPresenter(string pluginId, string presenterName, string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(presenterName)) return false;
        var rendering = _runtimeConfiguration?.CurrentOptions.Plugins.Rendering;
        if (rendering?.Enabled == false || rendering?.InteractiveComponents == false) return false;
        return SnapshotToolPresenters(workspaceRoot).Any(item =>
                   item.PluginId == pluginId && item.Presenter.Name == presenterName &&
                   item.Presenter.Component is not null) ||
               SnapshotArtifactPresenters(workspaceRoot).Any(item =>
                   item.PluginId == pluginId && item.Presenter.Name == presenterName &&
                   item.Presenter.Mode == "component");
    }

    internal bool IsOwnTool(string pluginId, string toolName) =>
        _toolCoordinator?.IsOwnTool(pluginId, toolName) == true;

    internal static bool MatchesToolPattern(string pattern, string toolName)
    {
        if (pattern == "*") return true;
        var star = pattern.IndexOf('*');
        if (star < 0) return string.Equals(pattern, toolName, StringComparison.Ordinal);
        var prefix = pattern[..star];
        var suffix = pattern[(star + 1)..];
        return toolName.Length >= prefix.Length + suffix.Length &&
               toolName.StartsWith(prefix, StringComparison.Ordinal) &&
               toolName.EndsWith(suffix, StringComparison.Ordinal);
    }

    internal AgentToolPresentationHook? CaptureToolPresentationHook() =>
        ForWorkspace(null).CaptureToolPresentationHook();

    internal AgentToolPresentationHook? CaptureToolPresentationHookCore(string? workspaceRoot)
    {
        var presenters = SnapshotToolPresentersCore(workspaceRoot);
        if (presenters.Count == 0) return null;
        return async (request, cancellationToken) =>
        {
            var rendering = _runtimeConfiguration?.CurrentOptions.Plugins.Rendering;
            foreach (var presenter in presenters)
            {
                if (!presenter.Presenter.Tools.Any(pattern => MatchesToolPattern(pattern, request.Tool)))
                    continue;
                if (!presenter.Descriptor.ContentAccess.CanReadToolContent &&
                    !IsOwnTool(presenter.PluginId, request.Tool))
                    continue;
                if (presenter.Presenter.Provider is null && presenter.Presenter.Component is not null)
                {
                    if (rendering?.Enabled == false || rendering?.InteractiveComponents == false)
                        continue;
                    var props = JsonSerializer.SerializeToElement(
                        new ToolPresenterComponentProps(
                            request.Tool, request.Arguments.Clone(), request.Envelope.Clone()),
                        PluginToolJsonContext.Default.ToolPresenterComponentProps);
                    return PluginToolProtocol.SerializePresentation(new PluginToolPresentation(
                        Version: 1,
                        Component: PluginToolProtocol.SerializeComponent(
                            new PluginToolPresentationComponent(presenter.Presenter.Name, props)),
                        PluginId: presenter.PluginId,
                        MaxHeightPx: presenter.Presenter.MaxHeightPx));
                }
                var payload = JsonSerializer.SerializeToElement(
                    new ToolPresenterInvokeRequest(
                        request.Tool, request.Arguments, request.Envelope,
                        request.SessionId.ToString(), request.CallId.ToString()),
                    ToolPresenterInvokeJsonContext.Default.ToolPresenterInvokeRequest);
                try
                {
                    var outcome = await InvokeToolPresenterCore(presenter, payload, cancellationToken)
                        .ConfigureAwait(false);
                    if (outcome.IsError || outcome.Value is not { ValueKind: JsonValueKind.Object } value)
                        continue;
                    var normalized = PluginToolProtocol.NormalizePresentation(value);
                    if (normalized is not { } presentation) continue;
                    return PluginToolProtocol.BindToPresenter(
                        presentation, presenter.PluginId, presenter.Presenter.Name,
                        presenter.Presenter.Component, presenter.Presenter.MaxHeightPx);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Presentation failures degrade to the ordinary tool row.
                }
            }
            return null;
        };
    }
}

internal sealed record PluginComponentSource(
    string PluginId,
    string ComponentName,
    string Source,
    string SourceHash);

internal sealed partial class PluginHostManager
{
    internal Task<PluginComponentSource?> GetComponentSourceAsync(
        string pluginId,
        string componentName,
        string? workspaceRoot,
        CancellationToken cancellationToken) =>
        ForWorkspace(workspaceRoot).GetComponentSourceAsync(pluginId, componentName, cancellationToken);

    private async Task<PluginComponentSource?> GetComponentSourceCoreAsync(
        string pluginId,
        string componentName,
        CancellationToken cancellationToken)
    {
        PluginDescriptor? descriptor;
        lock (_gate)
        {
            if (!IsContributionsEnabledLock(_overlayWorkspaceRoot) || _lifetime.IsCancellationRequested)
                return null;
            descriptor = TryGetDescriptorLock(pluginId);
            if (descriptor is null || !IsPluginActiveLock(pluginId) ||
                _approvals.StateLock(pluginId) is not (PluginApprovalState.Approved or PluginApprovalState.BuiltIn))
                return null;
        }
        var component = descriptor.Components.FirstOrDefault(item => item.Name == componentName);
        if (component is null) return null;
        try
        {
            var uri = new Uri(component.EntryUrl, UriKind.Absolute);
            if (!uri.IsFile) return null;
            var bytes = await File.ReadAllBytesAsync(uri.LocalPath, cancellationToken).ConfigureAwait(false);
            var hash = Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(bytes));
            if (!string.Equals(hash, component.SourceHash, StringComparison.Ordinal)) return null;
            return new PluginComponentSource(pluginId, componentName,
                System.Text.Encoding.UTF8.GetString(bytes), hash);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or UriFormatException)
        {
            return null;
        }
    }
}
